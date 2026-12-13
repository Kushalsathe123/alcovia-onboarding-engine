using Alcovia.Domain;
using Alcovia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Alcovia.Infrastructure.Services;

/// <summary>
/// The only code that writes Student.Stage. A transition validates the move, records a StageEvent, cancels
/// the old stage's jobs and starts a fresh reminder cycle, all inside the caller's transaction.
/// </summary>
public sealed class PipelineService(IClock clock)
{
    public async Task TransitionAsync(AppDbContext db, Student student, Stage to, string reason, string actor)
    {
        var from = student.Stage;
        if (!StageRules.CanTransition(from, to))
            throw new AppException(409, "Illegal stage change", $"A student can't move from {from} to {to}.");

        var now = clock.UtcNow;
        student.Stage = to;
        student.StageEnteredAt = now;
        student.EscalatedAt = null;
        student.EscalationReason = null;
        student.ReminderCycle++;

        await CancelPendingJobsAsync(db, student.Id);

        db.StageEvents.Add(new StageEvent
        {
            StudentId = student.Id, FromStage = from, ToStage = to, Reason = reason, Actor = actor, OccurredAt = now
        });
    }

    public async Task CancelPendingJobsAsync(AppDbContext db, Guid studentId)
    {
        DateTime? now = clock.UtcNow;
        await db.Jobs
            .Where(j => j.StudentId == studentId && j.Status == JobStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, JobStatus.Cancelled)
                .SetProperty(j => j.CompletedAt, now));
        // Also cancel any pending jobs added in this unit of work but not saved yet.
        foreach (var j in db.Jobs.Local.Where(j => j.StudentId == studentId && j.Status == JobStatus.Pending))
            j.Status = JobStatus.Cancelled;
    }

    /// <summary>
    /// Schedules reminder number <paramref name="number"/> for the student's current stage and cycle.
    /// Run time = from + interval, moved into the IST send window if needed. The dedupe key makes this idempotent.
    /// </summary>
    public async Task<Job?> ScheduleReminderAsync(AppDbContext db, Student student, int number, EngineSettings cfg, DateTime fromUtc)
    {
        if (!StageRules.HasReminderLadder(student.Stage)) return null;
        var type = student.Stage == Stage.AwaitingParentForm ? JobType.ParentFormReminder : JobType.AppLoginReminder;
        var key = $"{student.Id}:{student.Stage}:c{student.ReminderCycle}:r{number}";
        var desired = fromUtc.AddHours(cfg.IntervalHoursFor(student.Stage));
        return await AddJobAsync(db, student, type, number, key, cfg.Window().Defer(desired, cfg.DeferredJitterMinutes, key));
    }

    public async Task<Job?> ScheduleEscalationAsync(AppDbContext db, Student student, EngineSettings cfg, DateTime fromUtc)
    {
        var key = $"{student.Id}:{student.Stage}:c{student.ReminderCycle}:escalate";
        var desired = fromUtc.AddHours(cfg.IntervalHoursFor(student.Stage));
        return await AddJobAsync(db, student, JobType.Escalate, 0, key, cfg.Window().Defer(desired, cfg.DeferredJitterMinutes, key));
    }

    /// <summary>Starts the ladder again from reminder 1 (after an admin resend, or resolving an escalation).</summary>
    public async Task RestartLadderAsync(AppDbContext db, Student student, EngineSettings cfg)
    {
        await CancelPendingJobsAsync(db, student.Id);
        student.ReminderCycle++;
        student.EscalatedAt = null;
        student.EscalationReason = null;
        await ScheduleReminderAsync(db, student, 1, cfg, clock.UtcNow);
    }

    public void Audit(AppDbContext db, Guid studentId, string actor, string action, string? detail = null) =>
        db.AuditEntries.Add(new AuditEntry { StudentId = studentId, Actor = actor, Action = action, Detail = detail, At = clock.UtcNow });

    private async Task<Job?> AddJobAsync(AppDbContext db, Student student, JobType type, int number, string key, DateTime runAt)
    {
        if (db.Jobs.Local.Any(j => j.DedupeKey == key) || await db.Jobs.AnyAsync(j => j.DedupeKey == key)) return null;
        var job = new Job
        {
            StudentId = student.Id, Type = type, Stage = student.Stage, Cycle = student.ReminderCycle,
            ReminderNumber = number, DedupeKey = key, RunAt = runAt, CreatedAt = clock.UtcNow
        };
        db.Jobs.Add(job);
        return job;
    }
}
