using Alcovia.Domain;
using Alcovia.Infrastructure.Data;
using Alcovia.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Alcovia.Infrastructure.Workers;

/// <summary>
/// Stage 6. Re-evaluates engagement rules for active students. Every action has a per-day dedupe key,
/// so the rules can run every minute and still send each nudge once. Messages go through the outbox,
/// so quiet hours, retries and fallback apply as everywhere else.
///
/// Built rules:  daily log missing -> student at 19:00 IST; still missing next day -> parent at 09:00;
///               N consecutive missed days -> CRO escalation with context.
///               Class/mentor session upcoming -> student + parent; not attended after grace -> student, parent, CRO.
/// </summary>
public sealed class EngagementMonitor(IServiceScopeFactory scopes, WorkerSignal signal, ILogger<EngagementMonitor> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var rules = scope.ServiceProvider.GetRequiredService<EngagementRules>();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                if (await rules.EvaluateAllAsync(db, ct) > 0) signal.Pulse();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogError(ex, "Engagement monitor failed; retrying");
            }
            await signal.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
    }
}

public sealed class EngagementRules(IClock clock, SettingsService settings, PipelineService pipeline, Outbox outbox)
{
    public async Task<int> EvaluateAllAsync(AppDbContext db, CancellationToken ct)
    {
        var (cfg, _) = await settings.GetAsync(db, ct);
        var created = 0;

        if (cfg.DailyLogRulesEnabled)
        {
            var students = await db.Students.Include(s => s.Parent).Include(s => s.Cro)
                .Where(s => s.Stage == Stage.Active && !s.AutomationPaused && s.ActivatedAt != null)
                .ToListAsync(ct);
            foreach (var s in students)
                created += await EvaluateDailyLogAsync(db, s, cfg, ct);
        }

        if (cfg.SessionRulesEnabled) created += await EvaluateSessionsAsync(db, cfg, ct);

        if (db.ChangeTracker.HasChanges()) await db.SaveChangesAsync(ct);
        return created;
    }

    /// <summary>
    /// Class / mentor sessions. Upcoming within the reminder window -> remind student and parent (once).
    /// Still not marked attended after the grace period -> mark Missed, notify student, parent and CRO (once).
    /// </summary>
    private async Task<int> EvaluateSessionsAsync(AppDbContext db, EngineSettings cfg, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var window = cfg.Window();
        var remindFrom = now.AddHours(cfg.SessionReminderHoursBefore);
        var missedBefore = now.AddMinutes(-cfg.SessionMissedGraceMinutes);

        var sessions = await db.Sessions
            .Where(x => x.Status == SessionStatus.Scheduled && x.ScheduledAt <= remindFrom)
            .Join(db.Students.Where(s => s.Stage == Stage.Active && !s.AutomationPaused), x => x.StudentId, s => s.Id, (x, s) => x)
            .ToListAsync(ct);
        if (sessions.Count == 0) return 0;

        var ids = sessions.Select(x => x.StudentId).Distinct().ToList();
        var students = await db.Students.Include(s => s.Parent).Include(s => s.Cro)
            .Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);

        var before = db.Notifications.Local.Count;
        foreach (var x in sessions)
        {
            var s = students[x.StudentId];
            var model = new Dictionary<string, string>
            {
                ["session_kind"] = x.Kind == SessionKind.Mentor ? "mentor session" : "class",
                ["session_title"] = x.Title,
                ["session_time"] = window.ToLocal(x.ScheduledAt).ToString("dd MMM, hh:mm tt") + " IST"
            };

            if (x.ScheduledAt <= missedBefore)
            {
                x.Status = SessionStatus.Missed;
                var key = $"{x.Id}:session_missed";
                await outbox.EnqueueAsync(db, new OutboxRequest(s, Recipient.Student, "session_missed_student", key, cfg, model));
                await outbox.EnqueueAsync(db, new OutboxRequest(s, Recipient.Parent, "session_missed_parent", key, cfg, model));
                await outbox.EnqueueAsync(db, new OutboxRequest(s, Recipient.Cro, "cro_session_missed", key, cfg, model));
                pipeline.Audit(db, s.Id, "system", "session_missed", $"{model["session_kind"]} '{x.Title}' at {model["session_time"]}");
            }
            else if (now < x.ScheduledAt)
            {
                var key = $"{x.Id}:session_reminder";
                await outbox.EnqueueAsync(db, new OutboxRequest(s, Recipient.Student, "session_reminder_student", key, cfg, model));
                await outbox.EnqueueAsync(db, new OutboxRequest(s, Recipient.Parent, "session_reminder_parent", key, cfg, model));
            }
        }
        return db.Notifications.Local.Count - before;
    }

    private async Task<int> EvaluateDailyLogAsync(AppDbContext db, Student s, EngineSettings cfg, CancellationToken ct)
    {
        var window = cfg.Window();
        var now = clock.UtcNow;
        var today = window.LocalDate(now);
        var yesterday = today.AddDays(-1);
        var activatedOn = window.LocalDate(s.ActivatedAt!.Value);
        var studentNudgeAt = window.LocalToUtc(today, TimeOnly.Parse(cfg.DailyLogStudentNudgeAt));
        var parentNudgeAt = window.LocalToUtc(today, TimeOnly.Parse(cfg.DailyLogParentNudgeAt));

        var since = today.AddDays(-(cfg.DailyLogEscalateAfterMissedDays + 1));
        var logged = (await db.DailyLogs.Where(l => l.StudentId == s.Id && l.LogDate >= since)
            .Select(l => l.LogDate).ToListAsync(ct)).ToHashSet();
        var lastLog = await db.DailyLogs.Where(l => l.StudentId == s.Id).OrderByDescending(l => l.LogDate)
            .Select(l => (DateOnly?)l.LogDate).FirstOrDefaultAsync(ct);

        var before = db.Notifications.Local.Count;

        // 1. Today not logged by 19:00 -> nudge the student (if activated before the nudge time).
        if (now >= studentNudgeAt && s.ActivatedAt < studentNudgeAt && !logged.Contains(today))
        {
            await outbox.EnqueueAsync(db, new OutboxRequest(s, Recipient.Student, "daily_log_student",
                $"{s.Id}:dailylog:{today:yyyy-MM-dd}", cfg, new Dictionary<string, string> { ["date"] = today.ToString("dd MMM") }));
        }

        // 2. Yesterday still not logged by 09:00 today -> nudge the parent.
        if (now >= parentNudgeAt && activatedOn <= yesterday && !logged.Contains(yesterday))
        {
            await outbox.EnqueueAsync(db, new OutboxRequest(s, Recipient.Parent, "daily_log_parent",
                $"{s.Id}:dailylog:{yesterday:yyyy-MM-dd}", cfg, new Dictionary<string, string> { ["date"] = yesterday.ToString("dd MMM") }));
        }

        // 3. N consecutive completed days without a log -> escalate to the CRO with context.
        var missed = 0;
        for (var d = yesterday; d >= activatedOn && !logged.Contains(d) && missed < 60; d = d.AddDays(-1)) missed++;
        // One escalation per streak: the key is the streak's first missed day, so resolving it doesn't re-fire.
        var streakStart = yesterday.AddDays(-(missed - 1));
        var escalationBase = $"{s.Id}:dailylog-escalation:{streakStart:yyyy-MM-dd}";
        if (missed >= cfg.DailyLogEscalateAfterMissedDays && s.EscalatedAt is null &&
            !await db.Notifications.AnyAsync(n => n.DedupeBase == escalationBase, ct))
        {
            s.EscalatedAt = now;
            s.EscalationReason = $"No daily log for {missed} days in a row.";
            await outbox.EnqueueAsync(db, new OutboxRequest(s, Recipient.Cro, "cro_engagement_escalation",
                escalationBase, cfg, new Dictionary<string, string>
                {
                    ["reason"] = s.EscalationReason,
                    ["missed_days"] = missed.ToString(),
                    ["last_log"] = lastLog?.ToString("dd MMM yyyy") ?? "never"
                }));
            pipeline.Audit(db, s.Id, "system", "escalated", s.EscalationReason);
        }

        return db.Notifications.Local.Count - before;
    }
}
