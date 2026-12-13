using Alcovia.Domain;
using Alcovia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Alcovia.Infrastructure.Services;

/// <summary>Admin overrides. Each one is audited and goes through the same outbox and stage rules as automation.</summary>
public sealed class AdminOpsService(IClock clock, SettingsService settings, PipelineService pipeline, Outbox outbox, LinkService links, WorkerSignal signal)
{
    public async Task PauseAsync(AppDbContext db, Guid studentId, string reason, string actor)
    {
        var s = await LoadAsync(db, studentId);
        if (s.AutomationPaused) return;
        s.AutomationPaused = true;
        s.PauseReason = string.IsNullOrWhiteSpace(reason) ? "Paused by admin" : reason.Trim();
        pipeline.Audit(db, s.Id, actor, "automation_paused", s.PauseReason);
        await db.SaveChangesAsync();
    }

    /// <summary>Resumes automation. Anything that fell due while paused is moved to the next allowed time from now.</summary>
    public async Task ResumeAsync(AppDbContext db, Guid studentId, string actor)
    {
        var s = await LoadAsync(db, studentId);
        if (!s.AutomationPaused) return;
        var (cfg, _) = await settings.GetAsync(db);
        var now = clock.UtcNow;
        var next = cfg.Window().NextAllowedUtc(now);

        s.AutomationPaused = false;
        s.PauseReason = null;
        var overdue = await db.Jobs.Where(j => j.StudentId == s.Id && j.Status == JobStatus.Pending && j.RunAt < next).ToListAsync();
        foreach (var j in overdue) j.RunAt = next;
        var overdueMessages = await db.Notifications.Where(n => n.StudentId == s.Id && n.Status == NotificationStatus.Queued && n.NextAttemptAt < next).ToListAsync();
        foreach (var n in overdueMessages) n.NextAttemptAt = next;

        pipeline.Audit(db, s.Id, actor, "automation_resumed", $"{overdue.Count} job(s) and {overdueMessages.Count} message(s) rescheduled");
        await db.SaveChangesAsync();
        signal.Pulse();
    }

    /// <summary>
    /// Manual resend (an override, not the normal path). Rotates the link, sends now (or at 08:00 IST),
    /// and restarts the reminder ladder from #1. Works even while automation is paused.
    /// </summary>
    public async Task<string> ResendAsync(AppDbContext db, Guid studentId, string step, string actor)
    {
        var s = await LoadAsync(db, studentId);
        var (cfg, _) = await settings.GetAsync(db);
        var stamp = clock.UtcNow.ToString("yyyyMMddHHmmss");
        await using var tx = await db.Database.BeginTransactionAsync();
        string result;

        switch (step)
        {
            case "parent_form_link":
            {
                if (s.Stage != Stage.AwaitingParentForm)
                    throw new AppException(422, "Wrong stage", "The parent form is already completed.");
                await links.RevokeActiveAsync(db, s.Id, LinkPurpose.ParentForm);
                var (_, raw) = links.Create(db, s.Id, LinkPurpose.ParentForm, cfg.ParentFormLinkDays);
                var model = new Dictionary<string, string> { ["link"] = links.Url(LinkPurpose.ParentForm, raw) };
                await outbox.EnqueueAsync(db, new OutboxRequest(s, Recipient.Parent, "parent_form_link", $"{s.Id}:resend:{stamp}:parent_form_link", cfg, model, AlsoEmail: true, IsOverride: true));
                await pipeline.RestartLadderAsync(db, s, cfg);
                result = "New parent form link queued; reminders restarted from #1.";
                break;
            }
            case "app_link":
            {
                if (s.Stage != Stage.AwaitingAppLogin)
                    throw new AppException(422, "Wrong stage", "The app link only applies while waiting for the first login.");
                await links.RevokeActiveAsync(db, s.Id, LinkPurpose.AppDownload);
                var (_, raw) = links.Create(db, s.Id, LinkPurpose.AppDownload, cfg.AppLinkDays);
                var model = new Dictionary<string, string> { ["link"] = links.Url(LinkPurpose.AppDownload, raw), ["otp_hint"] = "the parent's or student's mobile number" };
                await outbox.EnqueueAsync(db, new OutboxRequest(s, Recipient.Parent, "app_link", $"{s.Id}:resend:{stamp}:app_link", cfg, model, AlsoEmail: true, IsOverride: true));
                if (s.Phone is not null)
                    await outbox.EnqueueAsync(db, new OutboxRequest(s, Recipient.Student, "app_link_student", $"{s.Id}:resend:{stamp}:app_link_student", cfg, model, IsOverride: true));
                await pipeline.RestartLadderAsync(db, s, cfg);
                result = "New app link queued; reminders restarted from #1.";
                break;
            }
            case "cro_alert":
                await outbox.EnqueueAsync(db, new OutboxRequest(s, Recipient.Cro, "cro_manual_alert", $"{s.Id}:resend:{stamp}:cro_alert", cfg, IsOverride: true));
                result = "CRO alert queued.";
                break;
            default:
                throw new AppException(400, "Unknown step", "Step must be parent_form_link, app_link or cro_alert.");
        }

        pipeline.Audit(db, s.Id, actor, "manual_resend", step);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        signal.Pulse();
        return result;
    }

    public async Task UpdateContactAsync(AppDbContext db, Guid studentId, string? parentPhone, string? parentEmail, string? studentPhone, string actor)
    {
        var s = await LoadAsync(db, studentId);
        var changes = new List<string>();
        if (!string.IsNullOrWhiteSpace(parentPhone))
        {
            if (!Phone.LooksValid(parentPhone)) throw new AppException(400, "Invalid phone");
            s.Parent!.Phone = Phone.Normalize(parentPhone);
            s.Parent.PhoneStatus = ContactStatus.Ok;
            changes.Add("parent phone");
        }
        if (!string.IsNullOrWhiteSpace(parentEmail))
        {
            if (!parentEmail.Contains('@')) throw new AppException(400, "Invalid email");
            s.Parent!.Email = parentEmail.Trim().ToLowerInvariant();
            s.Parent.EmailStatus = ContactStatus.Ok;
            changes.Add("parent email");
        }
        if (!string.IsNullOrWhiteSpace(studentPhone))
        {
            if (!Phone.LooksValid(studentPhone)) throw new AppException(400, "Invalid student phone");
            s.Phone = Phone.Normalize(studentPhone);
            changes.Add("student phone");
        }
        if (changes.Count == 0) throw new AppException(400, "Nothing to update");
        pipeline.Audit(db, s.Id, actor, "contact_updated", string.Join(", ", changes));
        await db.SaveChangesAsync();
    }

    public async Task ReassignCroAsync(AppDbContext db, Guid studentId, Guid croId, string actor)
    {
        var s = await LoadAsync(db, studentId);
        var cro = await db.AdminUsers.FirstOrDefaultAsync(u => u.Id == croId && u.Role == AdminRole.Cro && u.Active)
                  ?? throw new AppException(400, "Unknown CRO");
        s.CroId = cro.Id;
        pipeline.Audit(db, s.Id, actor, "cro_reassigned", cro.Name);
        await db.SaveChangesAsync();
    }

    public async Task ResolveEscalationAsync(AppDbContext db, Guid studentId, string note, bool restartReminders, string actor)
    {
        var s = await LoadAsync(db, studentId);
        if (s.EscalatedAt is null) throw new AppException(422, "Not escalated");
        var (cfg, _) = await settings.GetAsync(db);
        s.EscalatedAt = null;
        s.EscalationReason = null;
        if (restartReminders && StageRules.HasReminderLadder(s.Stage)) await pipeline.RestartLadderAsync(db, s, cfg);
        pipeline.Audit(db, s.Id, actor, "escalation_resolved", string.IsNullOrWhiteSpace(note) ? null : note.Trim());
        await db.SaveChangesAsync();
        signal.Pulse();
    }

    public async Task RetryNotificationAsync(AppDbContext db, Guid notificationId, string actor)
    {
        var n = await db.Notifications.FirstOrDefaultAsync(x => x.Id == notificationId) ?? throw new AppException(404, "Message not found");
        if (n.Status is not (NotificationStatus.Failed or NotificationStatus.Dead))
            throw new AppException(422, "Not retryable", "Only failed or dead messages can be retried.");
        var s = await LoadAsync(db, n.StudentId);
        if (string.IsNullOrWhiteSpace(n.ToAddress))
        {
            // Dead because there was no contact: re-resolve the address now that it may have been fixed.
            n.ToAddress = n.Recipient switch
            {
                Recipient.Parent => n.Channel == Channel.Email ? s.Parent?.Email ?? "" : s.Parent?.Phone ?? "",
                Recipient.Student => s.Phone ?? "",
                _ => s.Cro?.Email ?? ""
            };
        }
        var (cfg, _) = await settings.GetAsync(db);
        n.Status = NotificationStatus.Queued;
        n.Attempts = 0;
        n.LastError = null;
        n.IsOverride = true;
        n.NextAttemptAt = cfg.Window().NextAllowedUtc(clock.UtcNow);
        pipeline.Audit(db, n.StudentId, actor, "message_retried", $"{n.TemplateKey} via {n.Channel}");
        await db.SaveChangesAsync();
        signal.Pulse();
    }

    private static async Task<Student> LoadAsync(AppDbContext db, Guid id) =>
        await db.Students.Include(s => s.Parent).Include(s => s.Cro).FirstOrDefaultAsync(s => s.Id == id)
        ?? throw new AppException(404, "Student not found");
}
