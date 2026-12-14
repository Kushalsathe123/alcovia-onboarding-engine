using Alcovia.Domain;
using Alcovia.Infrastructure.Data;
using Alcovia.Infrastructure.Providers;
using Alcovia.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Alcovia.Infrastructure.Workers;

/// <summary>
/// Sends queued messages. Claims each row with a conditional UPDATE (works on SQLite and Postgres; on
/// Postgres it can be swapped for FOR UPDATE SKIP LOCKED for multi-node throughput). A crashed send leaves
/// the row in Sending with an expired lease, so it is picked up again and re-sent with the same provider
/// idempotency key.
/// </summary>
public sealed class Dispatcher(IServiceScopeFactory scopes, IClock clock, WorkerSignal signal, ILogger<Dispatcher> log) : BackgroundService
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var processed = await RunOnceAsync(ct);
                if (processed > 0) continue;   // drain the backlog before sleeping
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogError(ex, "Dispatcher loop failed; retrying");
            }
            await signal.WaitAsync(TimeSpan.FromSeconds(3), ct);
        }
    }

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        List<Guid> due;
        var now = clock.UtcNow;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            due = await db.Notifications
                .Where(n => (n.Status == NotificationStatus.Queued && n.NextAttemptAt <= now) ||
                            (n.Status == NotificationStatus.Sending && n.LockedUntil < now))
                .Where(n => n.IsOverride || !n.Student!.AutomationPaused)
                .OrderBy(n => n.NextAttemptAt)
                .Select(n => n.Id)
                .Take(50)
                .ToListAsync(ct);
        }

        var count = 0;
        foreach (var id in due)
        {
            if (ct.IsCancellationRequested) break;
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (!await ClaimAsync(db, id)) continue;
            try
            {
                await ProcessAsync(scope.ServiceProvider, db, id, ct);
                count++;
            }
            catch (Exception ex)
            {
                // Leave the lease to expire; the row will be retried. Never swallow silently.
                log.LogError(ex, "Failed processing notification {Id}", id);
            }
        }
        return count;
    }

    private async Task<bool> ClaimAsync(AppDbContext db, Guid id)
    {
        var now = clock.UtcNow;
        DateTime? until = now.Add(Lease);
        var rows = await db.Notifications
            .Where(n => n.Id == id &&
                        ((n.Status == NotificationStatus.Queued && n.NextAttemptAt <= now) ||
                         (n.Status == NotificationStatus.Sending && n.LockedUntil < now)))
            .ExecuteUpdateAsync(s => s
                .SetProperty(n => n.Status, NotificationStatus.Sending)
                .SetProperty(n => n.LockedUntil, until));
        return rows == 1;
    }

    private async Task ProcessAsync(IServiceProvider sp, AppDbContext db, Guid id, CancellationToken ct)
    {
        var settings = sp.GetRequiredService<SettingsService>();
        var outbox = sp.GetRequiredService<Outbox>();
        var providers = sp.GetRequiredService<ProviderRegistry>();
        var (cfg, _) = await settings.GetAsync(db, ct);
        var window = cfg.Window();

        var n = await db.Notifications.FirstAsync(x => x.Id == id, ct);
        var student = await db.Students.Include(s => s.Parent).Include(s => s.Cro).FirstAsync(s => s.Id == n.StudentId, ct);
        var now = clock.UtcNow;

        // Quiet hours are checked again at send time: a retry that slipped past 20:00 waits for 08:00.
        if (!window.IsAllowed(now))
        {
            n.Status = NotificationStatus.Queued;
            n.LockedUntil = null;
            n.NextAttemptAt = window.Defer(now, cfg.DeferredJitterMinutes, n.DedupeKey);
            AddAttempt(db, n, now, "deferred_quiet_hours", null, $"Outside send window; moved to {window.ToLocal(n.NextAttemptAt):dd MMM HH:mm} IST");
            await db.SaveChangesAsync(ct);
            return;
        }

        ProviderResult result;
        if (n.Recipient == Recipient.Parent && n.Channel != Channel.Email && student.Parent?.PhoneStatus != ContactStatus.Ok)
            result = new ProviderResult(SendOutcome.PermanentError, null, "invalid_number", "Parent phone is marked invalid.");
        else if (n.Recipient == Recipient.Parent && n.Channel == Channel.Email && student.Parent?.EmailStatus != ContactStatus.Ok)
            result = new ProviderResult(SendOutcome.PermanentError, null, "hard_bounce", "Parent email is marked bounced.");
        else
        {
            try
            {
                result = await providers.For(n.Channel).SendAsync(new OutgoingMessage(n.Id, n.Channel, n.ToAddress, n.Subject, n.Body), ct);
            }
            catch (Exception ex)
            {
                result = new ProviderResult(SendOutcome.TransientError, null, "exception", ex.Message);
            }
        }

        n.Attempts++;
        n.LockedUntil = null;
        switch (result.Outcome)
        {
            case SendOutcome.Delivered:
            case SendOutcome.Accepted:
                n.Status = result.Outcome == SendOutcome.Delivered ? NotificationStatus.Delivered : NotificationStatus.Sent;
                n.SentAt = now;
                if (result.Outcome == SendOutcome.Delivered) n.DeliveredAt = now;
                n.ProviderMessageId = result.ProviderMessageId;
                n.LastError = null;
                AddAttempt(db, n, now, result.Outcome == SendOutcome.Delivered ? "delivered" : "sent", null, null);
                break;

            case SendOutcome.TransientError when n.Attempts <= cfg.RetryDelaysMinutes.Count:
                n.Status = NotificationStatus.Queued;
                n.LastError = result.Error;
                n.NextAttemptAt = window.Defer(now.AddMinutes(cfg.RetryDelaysMinutes[n.Attempts - 1]), cfg.DeferredJitterMinutes, n.DedupeKey + n.Attempts);
                AddAttempt(db, n, now, "transient_error", result.ErrorCode, result.Error);
                break;

            default:
                // Permanent error, or transient retries exhausted: give up on this channel and fall back.
                AddAttempt(db, n, now, result.Outcome == SendOutcome.PermanentError ? "permanent_error" : "retries_exhausted", result.ErrorCode, result.Error);
                n.LastError = result.Error;
                if (result.Outcome == SendOutcome.PermanentError && n.Recipient == Recipient.Parent && student.Parent is not null)
                {
                    if (n.Channel == Channel.Email && result.ErrorCode == "hard_bounce") student.Parent.EmailStatus = ContactStatus.Bounced;
                    else if (result.ErrorCode == "invalid_number") student.Parent.PhoneStatus = ContactStatus.Invalid;
                }
                var fallback = await outbox.CreateFallbackAsync(db, n, student, cfg);
                n.Status = fallback is null ? NotificationStatus.Dead : NotificationStatus.Failed;
                if (fallback is null) n.LastError = $"{result.Error} No other channel left.";
                break;
        }
        await db.SaveChangesAsync(ct);
        if (n.Status == NotificationStatus.Dead) log.LogWarning("Notification {Id} is dead: {Error}", n.Id, n.LastError);
    }

    private static void AddAttempt(AppDbContext db, Notification n, DateTime at, string outcome, string? code, string? message) =>
        db.NotificationAttempts.Add(new NotificationAttempt
        {
            NotificationId = n.Id, AttemptNo = n.Attempts, At = at, Outcome = outcome, ErrorCode = code, ErrorMessage = message
        });
}
