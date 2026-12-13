using System.Text.Json;
using Alcovia.Api.Infrastructure;
using Alcovia.Domain;
using Alcovia.Infrastructure.Data;
using Alcovia.Infrastructure.Providers;
using Alcovia.Infrastructure.Services;
using Alcovia.Infrastructure.Workers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Alcovia.Api.Controllers;

/// <summary>Demo tools. Only mapped when App:DemoMode is true.</summary>
[ApiController]
[Route("api/v1/dev")]
[DemoOnly]
[Authorize(Policy = Policies.Staff)]
public class DevController(
    AppDbContext db, SimulatedClock clock, SettingsService settings, IServiceScopeFactory scopes,
    Scheduler scheduler, Dispatcher dispatcher, MockProviderState providers, WorkerSignal signal,
    RazorpayWebhookHandler razorpay) : ApiController
{
    [AllowAnonymous]
    [HttpGet("clock")]
    public async Task<IActionResult> Clock()
    {
        var (cfg, _) = await settings.GetAsync(db);
        var w = cfg.Window();
        var now = clock.UtcNow;
        return Ok(new
        {
            realUtc = DateTime.UtcNow,
            simulatedUtc = now,
            simulatedIst = w.ToLocal(now).ToString("yyyy-MM-dd'T'HH:mm:ss"),
            offsetHours = Math.Round(clock.Offset.TotalHours, 2),
            inSendWindow = w.IsAllowed(now),
            window = $"{cfg.SendWindowStart}–{cfg.SendWindowEnd} {cfg.TimeZone}"
        });
    }

    public record AdvanceRequest(double Minutes);

    /// <summary>
    /// Fast-forward. Time moves event by event: the clock stops at each due job, message and daily-log
    /// check, the workers run, then it moves on. So "advance 24 h" behaves exactly like waiting 24 h.
    /// </summary>
    [HttpPost("clock/advance")]
    public async Task<IActionResult> Advance(AdvanceRequest req)
    {
        if (req.Minutes is <= 0 or > 60 * 24 * 14) throw new AppException(400, "Advance 1 minute to 14 days at a time");
        return Ok(await StepToAsync(clock.UtcNow.AddMinutes(req.Minutes)));
    }

    public record SetRequest(DateTime IstDateTime);

    [HttpPost("clock/set")]
    public async Task<IActionResult> Set(SetRequest req)
    {
        var (cfg, _) = await settings.GetAsync(db);
        var w = cfg.Window();
        var local = DateTime.SpecifyKind(req.IstDateTime, DateTimeKind.Unspecified);
        var target = TimeZoneInfo.ConvertTimeToUtc(local, w.Zone);
        if (target <= clock.UtcNow) throw new AppException(422, "Time can't go backwards", "Pick a time after the current simulated time.");
        return Ok(await StepToAsync(target));
    }

    [HttpPost("clock/reset")]
    public async Task<IActionResult> Reset()
    {
        await clock.SetOffsetAsync(db, TimeSpan.Zero);
        signal.Pulse();
        return Ok(new { reset = true, note = "Jobs scheduled in the simulated future will run when real time catches up." });
    }

    private async Task<object> StepToAsync(DateTime targetUtc)
    {
        var steps = new List<object>();
        var work = await DrainAsync();   // anything already due
        if (work > 0) steps.Add(new { at = clock.UtcNow, actions = work });

        for (var i = 0; i < 500; i++)
        {
            var next = await NextEventAsync(targetUtc);
            if (next is null) break;
            await clock.SetOffsetAsync(db, next.Value - DateTime.UtcNow + TimeSpan.FromSeconds(1));
            work = await DrainAsync();
            if (work > 0) steps.Add(new { at = clock.UtcNow, actions = work });
        }
        if (targetUtc > clock.UtcNow) await clock.SetOffsetAsync(db, targetUtc - DateTime.UtcNow);
        await DrainAsync();
        signal.Pulse();
        return new { simulatedUtc = clock.UtcNow, steps };
    }

    /// <summary>The earliest thing due after now and before the target: a job, a queued message, or a daily-log check time.</summary>
    private async Task<DateTime?> NextEventAsync(DateTime targetUtc)
    {
        var now = clock.UtcNow;
        var job = await db.Jobs
            .Where(j => j.Status == JobStatus.Pending && !j.Student!.AutomationPaused && j.RunAt > now && j.RunAt <= targetUtc)
            .OrderBy(j => j.RunAt).Select(j => (DateTime?)j.RunAt).FirstOrDefaultAsync();
        var msg = await db.Notifications
            .Where(n => n.Status == NotificationStatus.Queued && (n.IsOverride || !n.Student!.AutomationPaused) && n.NextAttemptAt > now && n.NextAttemptAt <= targetUtc)
            .OrderBy(n => n.NextAttemptAt).Select(n => (DateTime?)n.NextAttemptAt).FirstOrDefaultAsync();

        DateTime? check = null;
        if (await db.Students.AnyAsync(s => s.Stage == Stage.Active && !s.AutomationPaused))
        {
            var (cfg, _) = await settings.GetAsync(db);
            var w = cfg.Window();
            var today = w.LocalDate(now);
            foreach (var d in new[] { today, today.AddDays(1) })
            foreach (var t in new[] { cfg.DailyLogStudentNudgeAt, cfg.DailyLogParentNudgeAt })
            {
                var at = w.LocalToUtc(d, TimeOnly.Parse(t));
                if (at > now && at <= targetUtc && (check is null || at < check)) check = at;
            }
        }

        var candidates = new[] { job, msg, check }.Where(x => x is not null).Select(x => x!.Value).ToList();
        return candidates.Count == 0 ? null : candidates.Min();
    }

    private async Task<int> DrainAsync()
    {
        var total = 0;
        for (var round = 0; round < 20; round++)
        {
            var n = await scheduler.RunOnceAsync(HttpContext.RequestAborted);
            using (var scope = scopes.CreateScope())
            {
                var rules = scope.ServiceProvider.GetRequiredService<EngagementRules>();
                n += await rules.EvaluateAllAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), HttpContext.RequestAborted);
            }
            n += await dispatcher.RunOnceAsync(HttpContext.RequestAborted);
            total += n;
            if (n == 0) break;
        }
        return total;
    }

    public record SimulatePaymentRequest(
        string StudentName, string ParentName, string ParentPhone, string ParentEmail, string? StudentPhone,
        string? PaymentId, int Amount = 2500000, int DuplicateCount = 1);

    /// <summary>Builds a signed Razorpay payment.captured payload and delivers it, optionally several times at once.</summary>
    [HttpPost("payments/simulate")]
    public async Task<IActionResult> SimulatePayment(SimulatePaymentRequest req)
    {
        var paymentId = string.IsNullOrWhiteSpace(req.PaymentId) ? $"pay_{Guid.NewGuid():N}"[..18] : req.PaymentId;
        var body = JsonSerializer.Serialize(new
        {
            entity = "event",
            @event = "payment.captured",
            payload = new
            {
                payment = new
                {
                    entity = new
                    {
                        id = paymentId, amount = req.Amount, currency = "INR", status = "captured", email = req.ParentEmail,
                        notes = new
                        {
                            student_name = req.StudentName, parent_name = req.ParentName, parent_phone = req.ParentPhone,
                            parent_email = req.ParentEmail, student_phone = req.StudentPhone
                        }
                    }
                }
            },
            created_at = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        });
        var signature = razorpay.Sign(body);
        var copies = Math.Clamp(req.DuplicateCount, 1, 10);

        // Deliver the copies concurrently, each in its own scope, like a provider retrying aggressively.
        var results = await Task.WhenAll(Enumerable.Range(0, copies).Select(async _ =>
        {
            using var scope = scopes.CreateScope();
            var handler = scope.ServiceProvider.GetRequiredService<RazorpayWebhookHandler>();
            var sdb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            try { return await handler.HandleAsync(sdb, body, signature); }
            catch (AppException ex) { return new { error = ex.Title, detail = ex.Detail }; }
        }));
        signal.Pulse();
        return Ok(new { paymentId, deliveries = copies, results });
    }

    public record FailureModeRequest(FailureMode Mode);

    [HttpGet("providers")]
    public IActionResult Providers() => Ok(providers.All());

    [HttpPut("providers/{channel}/failure-mode")]
    public IActionResult SetFailureMode(Channel channel, FailureModeRequest req)
    {
        providers.Set(channel, req.Mode);
        return Ok(providers.All());
    }

    [HttpPost("seed")]
    public async Task<IActionResult> Seed()
    {
        await Seeder.SeedAsync(db, clock);
        return Ok(new { seeded = true });
    }

    public record SessionRequest(Guid StudentId, SessionKind Kind, string Title, DateTime ScheduledAtUtc);

    [HttpPost("sessions")]
    public async Task<IActionResult> CreateSession(SessionRequest req)
    {
        if (!await db.Students.AnyAsync(s => s.Id == req.StudentId)) throw new AppException(404, "Student not found");
        var s = new Session { StudentId = req.StudentId, Kind = req.Kind, Title = req.Title, ScheduledAt = DateTime.SpecifyKind(req.ScheduledAtUtc, DateTimeKind.Utc) };
        db.Sessions.Add(s);
        await db.SaveChangesAsync();
        return Ok(s);
    }
}
