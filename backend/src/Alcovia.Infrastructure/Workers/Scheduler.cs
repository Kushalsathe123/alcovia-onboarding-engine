using Alcovia.Domain;
using Alcovia.Infrastructure.Data;
using Alcovia.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Alcovia.Infrastructure.Workers;

/// <summary>
/// Runs due jobs (reminders, escalations). Jobs live in the DB, so nothing is lost on restart: a job that
/// was running when the process died is reclaimed after its lease expires, and its messages are deduped.
/// </summary>
public sealed class Scheduler(IServiceScopeFactory scopes, IClock clock, WorkerSignal signal, ILogger<Scheduler> log) : BackgroundService
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (await RunOnceAsync(ct) > 0)
                {
                    signal.Pulse();   // new messages are waiting for the dispatcher
                    continue;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogError(ex, "Scheduler loop failed; retrying");
            }
            await signal.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
    }

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        List<Guid> due;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            due = await db.Jobs
                .Where(j => (j.Status == JobStatus.Pending && j.RunAt <= now) || (j.Status == JobStatus.Running && j.LockedUntil < now))
                .Where(j => !j.Student!.AutomationPaused)
                .OrderBy(j => j.RunAt)
                .Select(j => j.Id)
                .Take(50)
                .ToListAsync(ct);
        }

        var count = 0;
        foreach (var id in due)
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (!await ClaimAsync(db, id)) continue;
            try
            {
                await scope.ServiceProvider.GetRequiredService<JobHandler>().HandleAsync(db, id, ct);
                count++;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Job {Id} failed", id);
                await MarkFailedAttemptAsync(id, ex.Message);
            }
        }
        return count;
    }

    private async Task<bool> ClaimAsync(AppDbContext db, Guid id)
    {
        var now = clock.UtcNow;
        DateTime? until = now.Add(Lease);
        var rows = await db.Jobs
            .Where(j => j.Id == id && ((j.Status == JobStatus.Pending && j.RunAt <= now) || (j.Status == JobStatus.Running && j.LockedUntil < now)))
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.Running).SetProperty(j => j.LockedUntil, until));
        return rows == 1;
    }

    private async Task MarkFailedAttemptAsync(Guid id, string error)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var job = await db.Jobs.FirstAsync(j => j.Id == id);
        job.Attempts++;
        job.LastError = error;
        job.LockedUntil = null;
        // Back off and retry; after 5 tries the job is Failed and shows in Needs attention.
        job.Status = job.Attempts >= 5 ? JobStatus.Failed : JobStatus.Pending;
        job.RunAt = clock.UtcNow.AddMinutes(job.Attempts * 2);
        await db.SaveChangesAsync();
    }
}

/// <summary>What each job type does. Kept separate from the polling loop so it can be unit-tested.</summary>
public sealed class JobHandler(IClock clock, SettingsService settings, PipelineService pipeline, Outbox outbox, LinkService links)
{
    public async Task HandleAsync(AppDbContext db, Guid jobId, CancellationToken ct)
    {
        var job = await db.Jobs.FirstAsync(j => j.Id == jobId, ct);
        var student = await db.Students.Include(s => s.Parent).Include(s => s.Cro).FirstAsync(s => s.Id == job.StudentId, ct);
        var now = clock.UtcNow;

        // A job belongs to one stage and one reminder cycle. If the student has moved on, it is stale.
        if (job.Stage != student.Stage || job.Cycle != student.ReminderCycle)
        {
            Complete(job, JobStatus.Cancelled, "Stale: student moved on");
            await db.SaveChangesAsync(ct);
            return;
        }

        var (cfg, _) = await settings.GetAsync(db, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        switch (job.Type)
        {
            case JobType.ParentFormReminder:
            case JobType.AppLoginReminder:
                await SendReminderAsync(db, job, student, cfg, now);
                break;
            case JobType.Escalate:
                student.EscalatedAt = now;
                student.EscalationReason = $"No response after {cfg.MaxReminders} reminders while {StageRules.Describe(student.Stage)}.";
                await outbox.EnqueueAsync(db, new OutboxRequest(student, Recipient.Cro, "cro_escalation",
                    $"{student.Id}:{student.Stage}:c{student.ReminderCycle}:escalation", cfg,
                    new Dictionary<string, string>
                    {
                        ["reason"] = student.EscalationReason,
                        ["days_in_stage"] = Math.Round((now - student.StageEnteredAt).TotalDays, 1).ToString("0.#")
                    }));
                pipeline.Audit(db, student.Id, "system", "escalated", student.EscalationReason);
                break;
        }

        Complete(job, JobStatus.Done, null);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task SendReminderAsync(AppDbContext db, Job job, Student student, EngineSettings cfg, DateTime now)
    {
        var n = job.ReminderNumber;
        var isForm = job.Type == JobType.ParentFormReminder;
        var purpose = isForm ? LinkPurpose.ParentForm : LinkPurpose.AppDownload;
        var url = await links.CurrentUrlAsync(db, student.Id, purpose, isForm ? cfg.ParentFormLinkDays : cfg.AppLinkDays);
        var model = new Dictionary<string, string>
        {
            ["link"] = url,
            ["reminder_number"] = n.ToString(),
            ["max_reminders"] = cfg.MaxReminders.ToString(),
            ["hours_waiting"] = Math.Round((now - student.StageEnteredAt).TotalHours).ToString("0"),
            ["otp_hint"] = "the parent's or student's mobile number"
        };
        var dedupe = $"{student.Id}:{student.Stage}:c{student.ReminderCycle}:r{n}";

        await outbox.EnqueueAsync(db, new OutboxRequest(student, Recipient.Parent,
            isForm ? "parent_form_reminder" : "app_link_reminder", dedupe, cfg, model, AlsoEmail: true));
        if (!isForm && student.Phone is not null)
            await outbox.EnqueueAsync(db, new OutboxRequest(student, Recipient.Student, "app_link_reminder_student", dedupe, cfg, model));

        // CRO hears about every reminder; at the configured reminder the ask changes to "call the parent".
        await outbox.EnqueueAsync(db, new OutboxRequest(student, Recipient.Cro,
            n == cfg.CroCallAtReminder ? "cro_call_parent" : "cro_reminder_sent", dedupe, cfg, model));

        if (n < cfg.MaxReminders) await pipeline.ScheduleReminderAsync(db, student, n + 1, cfg, now);
        else await pipeline.ScheduleEscalationAsync(db, student, cfg, now);
    }

    private void Complete(Job job, JobStatus status, string? note)
    {
        job.Status = status;
        job.CompletedAt = clock.UtcNow;
        job.LockedUntil = null;
        job.LastError = note;
    }
}
