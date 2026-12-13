using Alcovia.Api.Infrastructure;
using Alcovia.Domain;
using Alcovia.Infrastructure.Data;
using Alcovia.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Alcovia.Api.Controllers;

[ApiController]
[Route("api/v1/admin")]
[Authorize(Policy = Policies.Staff)]
public class AdminStudentsController(
    AppDbContext db, IClock clock, SettingsService settings, EnrollmentService enrollment,
    AdminOpsService ops, IdempotencyStore idempotency) : ApiController
{
    // ---------------- Pipeline ----------------

    [HttpGet("pipeline/summary")]
    public async Task<IActionResult> Summary()
    {
        var (cfg, _) = await settings.GetAsync(db);
        var now = clock.UtcNow;
        var stuckBefore = now.AddHours(-cfg.StuckAfterHours);
        var rows = await db.Students.AsNoTracking()
            .Select(s => new { s.Stage, s.StageEnteredAt, s.AutomationPaused, Escalated = s.EscalatedAt != null })
            .ToListAsync();

        var stages = Enum.GetValues<Stage>().Select(stage =>
        {
            var inStage = rows.Where(r => r.Stage == stage).ToList();
            return new
            {
                stage,
                count = inStage.Count,
                stuck = stage == Stage.Active ? 0 : inStage.Count(r => r.StageEnteredAt < stuckBefore && !r.AutomationPaused),
                paused = inStage.Count(r => r.AutomationPaused),
                escalated = inStage.Count(r => r.Escalated)
            };
        });
        var deadMessages = await db.Notifications.CountAsync(n => n.Status == NotificationStatus.Dead);
        var queued = await db.Notifications.CountAsync(n => n.Status == NotificationStatus.Queued || n.Status == NotificationStatus.Sending);
        return Ok(new { serverNow = now, stuckAfterHours = cfg.StuckAfterHours, total = rows.Count, stages, deadMessages, queuedMessages = queued });
    }

    [HttpGet("students")]
    public async Task<IActionResult> List(
        [FromQuery] Stage? stage, [FromQuery] string? status, [FromQuery] Guid? croId, [FromQuery] string? q,
        [FromQuery] double? stuckOverHours, [FromQuery] int page = 1, [FromQuery] int pageSize = 25)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var (cfg, _) = await settings.GetAsync(db);
        var now = clock.UtcNow;

        var query = db.Students.AsNoTracking().Include(s => s.Parent).Include(s => s.Cro).AsQueryable();
        if (stage is { } st) query = query.Where(s => s.Stage == st);
        if (croId is { } c) query = query.Where(s => s.CroId == c);
        switch (status)
        {
            case "paused": query = query.Where(s => s.AutomationPaused); break;
            case "escalated": query = query.Where(s => s.EscalatedAt != null); break;
            case "active": query = query.Where(s => !s.AutomationPaused && s.EscalatedAt == null); break;
        }
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim().ToLower();
            query = query.Where(s => s.Name.ToLower().Contains(term) ||
                                     (s.Parent != null && (s.Parent.Name.ToLower().Contains(term) || s.Parent.Phone.Contains(term) || s.Parent.Email.Contains(term))));
        }
        if (stuckOverHours is { } h)
        {
            var before = now.AddHours(-h);
            query = query.Where(s => s.Stage != Stage.Active && s.StageEnteredAt < before);
        }

        var total = await query.CountAsync();
        var students = await query.OrderBy(s => s.StageEnteredAt).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
        var ids = students.Select(s => s.Id).ToList();

        var jobs = await db.Jobs.AsNoTracking().Where(j => ids.Contains(j.StudentId) && j.Status == JobStatus.Pending)
            .Select(j => new { j.StudentId, j.RunAt, j.Type, j.ReminderNumber }).ToListAsync();
        var messages = await db.Notifications.AsNoTracking().Where(n => ids.Contains(n.StudentId))
            .Select(n => new { n.StudentId, n.CreatedAt }).ToListAsync();

        var items = students.Select(s =>
        {
            var next = jobs.Where(j => j.StudentId == s.Id).MinBy(j => j.RunAt);
            var hours = (now - s.StageEnteredAt).TotalHours;
            return new StudentRowDto(
                s.Id, s.Name, s.Stage, s.StageEnteredAt, Math.Round(hours, 1),
                s.Stage != Stage.Active && hours > cfg.StuckAfterHours,
                s.AutomationPaused, s.EscalatedAt != null, s.EscalationReason, s.Source, s.Cro?.Name,
                s.Parent?.Name, s.Parent?.Phone, s.Parent?.PhoneStatus, s.Parent?.EmailStatus,
                next?.RunAt, next is null ? null : next.Type == JobType.Escalate ? "Escalate to CRO" : $"Reminder #{next.ReminderNumber}",
                messages.Where(m => m.StudentId == s.Id).Select(m => (DateTime?)m.CreatedAt).Max(),
                s.CreatedAt);
        }).ToList();

        return Ok(new { serverNow = now, result = new PageResult<StudentRowDto>(items, page, pageSize, total) });
    }

    [HttpGet("students/{id:guid}")]
    public async Task<IActionResult> Detail(Guid id)
    {
        var s = await db.Students.AsNoTracking().Include(x => x.Parent).Include(x => x.Cro).FirstOrDefaultAsync(x => x.Id == id)
                ?? throw new AppException(404, "Student not found");
        var now = clock.UtcNow;
        var upcoming = await db.Jobs.AsNoTracking().Where(j => j.StudentId == id && (j.Status == JobStatus.Pending || j.Status == JobStatus.Running))
            .OrderBy(j => j.RunAt).ToListAsync();
        var sent = await db.Jobs.CountAsync(j => j.StudentId == id && j.Stage == s.Stage && j.Cycle == s.ReminderCycle &&
                                                 j.Status == JobStatus.Done && j.Type != JobType.Escalate);
        var appLink = await db.AccessLinks.AsNoTracking().Where(l => l.StudentId == id && l.Purpose == LinkPurpose.AppDownload)
            .OrderByDescending(l => l.CreatedAt).FirstOrDefaultAsync();

        return Ok(new
        {
            serverNow = now,
            student = new StudentDetailDto(
                s.Id, s.Name, s.Phone, s.Stage, s.StageEnteredAt, Math.Round((now - s.StageEnteredAt).TotalHours, 1), s.Source,
                s.AutomationPaused, s.PauseReason, s.EscalatedAt, s.EscalationReason, s.ReminderCycle,
                s.CroId, s.Cro?.Name,
                s.Parent is null ? null : new ParentDto(s.Parent.Id, s.Parent.Name, s.Parent.Phone, s.Parent.Email, s.Parent.PhoneStatus, s.Parent.EmailStatus),
                s.School, s.Grade, s.City, s.DateOfBirth, s.CreatedAt, s.FormCompletedAt, s.FirstLoginAt, s.ActivatedAt,
                upcoming.Select(JobDto.From).ToList(), sent,
                appLink is null ? null : new AppLinkInfo(appLink.FirstClickedAt, appLink.ClickCount, appLink.ExpiresAt))
        });
    }

    [HttpGet("students/{id:guid}/timeline")]
    public async Task<IActionResult> Timeline(Guid id)
    {
        var events = await db.StageEvents.AsNoTracking().Where(e => e.StudentId == id).ToListAsync();
        var audits = await db.AuditEntries.AsNoTracking().Where(a => a.StudentId == id).ToListAsync();
        var messages = await db.Notifications.AsNoTracking().Where(n => n.StudentId == id).ToListAsync();

        var items = new List<TimelineItem>();
        items.AddRange(events.Select(e => new TimelineItem(e.OccurredAt, "stage",
            e.FromStage is null ? $"Entered {e.ToStage}" : $"{e.FromStage} → {e.ToStage}", $"{e.Reason} ({e.Actor})", null, null)));
        items.AddRange(audits.Select(a => new TimelineItem(a.At, "action", a.Action.Replace('_', ' '), $"{a.Detail} ({a.Actor})".Trim(), null, null)));
        items.AddRange(messages.Select(n => new TimelineItem(n.SentAt ?? n.CreatedAt, "message",
            $"{n.TemplateKey} → {n.Recipient} via {n.Channel}", n.LastError ?? n.ToAddress, n.Status.ToString(), n.Id)));
        return Ok(items.OrderByDescending(i => i.At).ToList());
    }

    [HttpGet("students/{id:guid}/notifications")]
    public async Task<IActionResult> StudentNotifications(Guid id)
    {
        var list = await db.Notifications.AsNoTracking().Include(n => n.AttemptLog).Include(n => n.Student)
            .Where(n => n.StudentId == id).OrderByDescending(n => n.CreatedAt).ToListAsync();
        return Ok(list.Select(n => NotificationDto.From(n, withAttempts: true)));
    }

    [HttpGet("students/{id:guid}/answers")]
    public async Task<IActionResult> StudentAnswers(Guid id)
    {
        var rows = await db.OnboardingAnswers.AsNoTracking().Where(a => a.StudentId == id).OrderBy(a => a.AnsweredAt).ToListAsync();
        return Ok(rows.Select(a => new { a.QuestionKey, value = System.Text.Json.Nodes.JsonNode.Parse(a.ValueJson), a.AnsweredAt }));
    }

    // ---------------- Actions ----------------

    public record TrialRequest(string StudentName, string ParentName, string ParentPhone, string ParentEmail, string? StudentPhone, Guid? CroId, int TrialDays = 7);

    /// <summary>Grant a trial. Same pipeline as a payment. Idempotency-Key makes double clicks harmless.</summary>
    [HttpPost("trials")]
    public Task<IActionResult> GrantTrial(TrialRequest req, [FromHeader(Name = "Idempotency-Key")] string? key) =>
        idempotency.RunAsync("trial", key, async () =>
        {
            var payload = System.Text.Json.JsonSerializer.Serialize(req);
            var r = await enrollment.EnrollAsync(db, TriggerSource.Trial, key!, new EnrollInput(req.StudentName, req.ParentName, req.ParentPhone, req.ParentEmail, req.StudentPhone, req.CroId), payload, Actor);
            return new { r.StudentId, r.Created, r.Duplicate, r.Message };
        }, 201);

    public record ReasonRequest(string? Reason);

    [HttpPost("students/{id:guid}/pause")]
    public async Task<IActionResult> Pause(Guid id, ReasonRequest? req)
    {
        await ops.PauseAsync(db, id, req?.Reason ?? "", Actor);
        return Ok(new { paused = true });
    }

    [HttpPost("students/{id:guid}/resume")]
    public async Task<IActionResult> Resume(Guid id)
    {
        await ops.ResumeAsync(db, id, Actor);
        return Ok(new { paused = false });
    }

    public record ResendRequest(string Step);

    [HttpPost("students/{id:guid}/resend")]
    public Task<IActionResult> Resend(Guid id, ResendRequest req, [FromHeader(Name = "Idempotency-Key")] string? key) =>
        idempotency.RunAsync($"resend:{id}", key, async () => new { message = await ops.ResendAsync(db, id, req.Step, Actor) }, 202);

    public record ContactRequest(string? ParentPhone, string? ParentEmail, string? StudentPhone);

    [HttpPatch("students/{id:guid}/contact")]
    public async Task<IActionResult> Contact(Guid id, ContactRequest req)
    {
        await ops.UpdateContactAsync(db, id, req.ParentPhone, req.ParentEmail, req.StudentPhone, Actor);
        return Ok(new { updated = true });
    }

    public record CroRequest(Guid CroId);

    [HttpPatch("students/{id:guid}/cro")]
    public async Task<IActionResult> Cro(Guid id, CroRequest req)
    {
        await ops.ReassignCroAsync(db, id, req.CroId, Actor);
        return Ok(new { updated = true });
    }

    public record ResolveRequest(string? Note, bool RestartReminders = true);

    [HttpPost("students/{id:guid}/escalation/resolve")]
    public async Task<IActionResult> Resolve(Guid id, ResolveRequest req)
    {
        await ops.ResolveEscalationAsync(db, id, req.Note ?? "", req.RestartReminders, Actor);
        return Ok(new { resolved = true });
    }

    // ---------------- Sessions (Stage 6) ----------------

    [HttpGet("students/{id:guid}/sessions")]
    public async Task<IActionResult> Sessions(Guid id)
    {
        var items = await db.Sessions.AsNoTracking().Where(x => x.StudentId == id).OrderByDescending(x => x.ScheduledAt).ToListAsync();
        return Ok(items);
    }

    public record ScheduleSessionRequest(SessionKind Kind, string Title, DateTime ScheduledAtUtc);

    /// <summary>In production sessions come from the class/mentor calendar; this lets ops add one by hand.</summary>
    [HttpPost("students/{id:guid}/sessions")]
    public async Task<IActionResult> ScheduleSession(Guid id, ScheduleSessionRequest req)
    {
        var student = await db.Students.FirstOrDefaultAsync(s => s.Id == id) ?? throw new AppException(404, "Student not found");
        if (string.IsNullOrWhiteSpace(req.Title)) throw new AppException(400, "Title is required");
        var at = DateTime.SpecifyKind(req.ScheduledAtUtc.ToUniversalTime(), DateTimeKind.Utc);
        var session = new Session { StudentId = student.Id, Kind = req.Kind, Title = req.Title.Trim(), ScheduledAt = at };
        db.Sessions.Add(session);
        db.AuditEntries.Add(new AuditEntry { StudentId = id, Actor = Actor, Action = "session_scheduled", Detail = $"{req.Kind} '{session.Title}'", At = clock.UtcNow });
        await db.SaveChangesAsync();
        return Ok(session);
    }

    public record SessionStatusRequest(SessionStatus Status);

    [HttpPost("sessions/{sessionId:guid}/status")]
    public async Task<IActionResult> SetSessionStatus(Guid sessionId, SessionStatusRequest req)
    {
        // "Missed" is decided by the engagement monitor, which also notifies everyone; ops only confirm attendance.
        if (req.Status == SessionStatus.Missed)
            throw new AppException(400, "Not allowed", "Sessions are marked missed automatically after the grace period.");
        var session = await db.Sessions.FirstOrDefaultAsync(x => x.Id == sessionId) ?? throw new AppException(404, "Session not found");
        session.Status = req.Status;
        db.AuditEntries.Add(new AuditEntry { StudentId = session.StudentId, Actor = Actor, Action = $"session_marked_{req.Status.ToString().ToLowerInvariant()}", Detail = session.Title, At = clock.UtcNow });
        await db.SaveChangesAsync();
        return Ok(session);
    }

    // ---------------- Needs attention ----------------

    [HttpGet("needs-attention")]
    public async Task<IActionResult> NeedsAttention([FromQuery] string? type)
    {
        var (cfg, _) = await settings.GetAsync(db);
        var now = clock.UtcNow;
        var items = new List<NeedsAttentionItem>();
        bool Want(string t) => string.IsNullOrEmpty(type) || type == t;

        if (Want("dead_letter") || Want("failed_send"))
        {
            var since = now.AddHours(-48);
            var bad = await db.Notifications.AsNoTracking().Include(n => n.Student)
                .Where(n => n.Status == NotificationStatus.Dead || (n.Status == NotificationStatus.Failed && n.CreatedAt > since))
                .OrderByDescending(n => n.CreatedAt).Take(200).ToListAsync();
            foreach (var n in bad)
            {
                var t = n.Status == NotificationStatus.Dead ? "dead_letter" : "failed_send";
                if (!Want(t)) continue;
                items.Add(new NeedsAttentionItem(t, n.StudentId, n.Student!.Name, n.Student.Stage,
                    $"{n.TemplateKey} to {n.Recipient} via {n.Channel}: {n.LastError}", n.CreatedAt,
                    t == "dead_letter" ? "Fix the contact, then retry the message." : "A fallback channel was tried; check it was delivered.", n.Id));
            }
        }

        if (Want("invalid_phone") || Want("bounced_email"))
        {
            var bad = await db.Students.AsNoTracking().Include(s => s.Parent)
                .Where(s => s.Parent != null && (s.Parent.PhoneStatus != ContactStatus.Ok || s.Parent.EmailStatus != ContactStatus.Ok))
                .ToListAsync();
            foreach (var s in bad)
            {
                if (s.Parent!.PhoneStatus != ContactStatus.Ok && Want("invalid_phone"))
                    items.Add(new NeedsAttentionItem("invalid_phone", s.Id, s.Name, s.Stage, $"Parent phone {s.Parent.Phone} is invalid.", s.StageEnteredAt, "Get a correct number and update the contact.", null));
                if (s.Parent.EmailStatus != ContactStatus.Ok && Want("bounced_email"))
                    items.Add(new NeedsAttentionItem("bounced_email", s.Id, s.Name, s.Stage, $"Parent email {s.Parent.Email} bounced.", s.StageEnteredAt, "Confirm the email address and update the contact.", null));
            }
        }

        if (Want("stuck"))
        {
            var before = now.AddHours(-cfg.StuckAfterHours);
            var stuck = await db.Students.AsNoTracking()
                .Where(s => s.Stage != Stage.Active && !s.AutomationPaused && s.EscalatedAt == null && s.StageEnteredAt < before)
                .ToListAsync();
            items.AddRange(stuck.Select(s => new NeedsAttentionItem("stuck", s.Id, s.Name, s.Stage,
                $"In {s.Stage} for {(now - s.StageEnteredAt).TotalHours:0} h.", s.StageEnteredAt, "Reminders are running; consider a call or a manual resend.", null)));
        }

        if (Want("escalated"))
        {
            var esc = await db.Students.AsNoTracking().Where(s => s.EscalatedAt != null).ToListAsync();
            items.AddRange(esc.Select(s => new NeedsAttentionItem("escalated", s.Id, s.Name, s.Stage,
                s.EscalationReason ?? "Escalated", s.EscalatedAt!.Value, "CRO to call the family, then resolve the escalation.", null)));
        }

        if (Want("job_failed"))
        {
            var failedJobs = await db.Jobs.AsNoTracking().Include(j => j.Student).Where(j => j.Status == JobStatus.Failed).ToListAsync();
            items.AddRange(failedJobs.Select(j => new NeedsAttentionItem("job_failed", j.StudentId, j.Student!.Name, j.Student.Stage,
                $"{j.Type} #{j.ReminderNumber} failed {j.Attempts} times: {j.LastError}", j.RunAt, "Check the error; a manual resend restarts the ladder.", null)));
        }

        if (Want("paused"))
        {
            var paused = await db.Students.AsNoTracking().Where(s => s.AutomationPaused).ToListAsync();
            items.AddRange(paused.Select(s => new NeedsAttentionItem("paused", s.Id, s.Name, s.Stage,
                s.PauseReason ?? "Paused", s.StageEnteredAt, "Resume when ready; nothing is sent while paused.", null)));
        }

        return Ok(new { serverNow = now, items = items.OrderByDescending(i => i.At).ToList() });
    }

    [HttpGet("cros")]
    public async Task<IActionResult> Cros()
    {
        var cros = await db.AdminUsers.AsNoTracking().Where(u => u.Role == AdminRole.Cro && u.Active).OrderBy(u => u.Name)
            .Select(u => new { u.Id, u.Name, u.Email, u.Phone }).ToListAsync();
        return Ok(cros);
    }
}
