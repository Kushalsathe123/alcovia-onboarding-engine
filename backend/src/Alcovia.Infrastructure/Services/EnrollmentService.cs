using Alcovia.Domain;
using Alcovia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Alcovia.Infrastructure.Services;

public sealed record EnrollInput(
    string StudentName,
    string ParentName,
    string ParentPhone,
    string ParentEmail,
    string? StudentPhone = null,
    Guid? CroId = null);

public sealed record EnrollResult(Guid StudentId, bool Created, bool Duplicate, string Message);

/// <summary>
/// Stage 1. Payment webhooks and admin trial grants both end up here, so both paths behave the same.
/// One transaction writes: trigger row (UNIQUE source + external ref), student, parent, stage event,
/// parent form link, the first messages, and reminder #1.
/// </summary>
public sealed class EnrollmentService(IClock clock, SettingsService settings, PipelineService pipeline, Outbox outbox, LinkService links, WorkerSignal signal)
{
    public async Task<EnrollResult> EnrollAsync(AppDbContext db, TriggerSource source, string externalRef, EnrollInput input, string payloadJson, string actor)
    {
        if (string.IsNullOrWhiteSpace(externalRef)) throw new AppException(400, "Missing reference", "A payment id or idempotency key is required.");
        Validate(input);

        var existing = await FindTriggerAsync(db, source, externalRef);
        if (existing is not null)
            return new EnrollResult(existing.StudentId, false, true, "Already received; nothing was started again.");

        var (cfg, _) = await settings.GetAsync(db);
        var now = clock.UtcNow;
        var parentPhone = Phone.Normalize(input.ParentPhone);
        var studentPhone = string.IsNullOrWhiteSpace(input.StudentPhone) ? null : Phone.Normalize(input.StudentPhone);

        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            // Same family already in the pipeline (e.g. paid after a trial): record it, don't restart onboarding.
            var sameFamily = await db.Students.Include(s => s.Parent)
                .Where(s => s.Parent != null && s.Parent.Phone == parentPhone && s.Name == input.StudentName.Trim())
                .FirstOrDefaultAsync();
            if (sameFamily is not null)
            {
                db.EnrollmentTriggers.Add(new EnrollmentTrigger
                {
                    Source = source, ExternalRef = externalRef, StudentId = sameFamily.Id, PayloadJson = payloadJson,
                    StartedOnboarding = false, ReceivedAt = now
                });
                pipeline.Audit(db, sameFamily.Id, actor, source == TriggerSource.Razorpay ? "payment_received" : "trial_regranted",
                    $"{source} {externalRef} for a student already in the pipeline; onboarding not restarted.");
                await db.SaveChangesAsync();
                await tx.CommitAsync();
                return new EnrollResult(sameFamily.Id, false, false, "Student already in the pipeline; recorded as a conversion.");
            }

            var cro = await PickCroAsync(db, input.CroId);
            var student = new Student
            {
                Name = input.StudentName.Trim(),
                Phone = studentPhone,
                CroId = cro?.Id,
                Cro = cro,
                Stage = Stage.AwaitingParentForm,
                StageEnteredAt = now,
                Source = source,
                ReminderCycle = 1,
                CreatedAt = now
            };
            student.Parent = new Parent
            {
                StudentId = student.Id,
                Name = input.ParentName.Trim(),
                Phone = parentPhone,
                Email = input.ParentEmail.Trim().ToLowerInvariant()
            };
            db.Students.Add(student);

            db.EnrollmentTriggers.Add(new EnrollmentTrigger
            {
                Source = source, ExternalRef = externalRef, StudentId = student.Id, PayloadJson = payloadJson,
                StartedOnboarding = true, ReceivedAt = now
            });
            db.StageEvents.Add(new StageEvent
            {
                StudentId = student.Id, FromStage = null, ToStage = Stage.AwaitingParentForm,
                Reason = source == TriggerSource.Razorpay ? $"Payment {externalRef} captured" : "Trial granted",
                Actor = actor, OccurredAt = now
            });

            // Stage 2: unique link to the parent (WhatsApp/SMS + email) and an alert to the CRO.
            var (_, raw) = links.Create(db, student.Id, LinkPurpose.ParentForm, cfg.ParentFormLinkDays);
            var model = new Dictionary<string, string> { ["link"] = links.Url(LinkPurpose.ParentForm, raw) };
            await outbox.EnqueueAsync(db, new OutboxRequest(student, Recipient.Parent, "parent_form_link",
                $"{student.Id}:enroll:parent_form_link", cfg, model, AlsoEmail: true));
            await outbox.EnqueueAsync(db, new OutboxRequest(student, Recipient.Cro, "cro_new_student",
                $"{student.Id}:enroll:cro_new_student", cfg,
                new Dictionary<string, string> { ["source"] = source == TriggerSource.Razorpay ? "payment" : "trial" }));

            // Stage 3: first reminder, 4 h from now, moved into the IST send window if needed.
            await pipeline.ScheduleReminderAsync(db, student, 1, cfg, now);

            await db.SaveChangesAsync();
            await tx.CommitAsync();
            signal.Pulse();
            return new EnrollResult(student.Id, true, false, "Onboarding started.");
        }
        catch (DbUpdateException ex) when (Database.IsUniqueViolation(ex))
        {
            // A concurrent duplicate (two webhooks in the same millisecond) won the race. Report the winner.
            await tx.RollbackAsync();
            db.ChangeTracker.Clear();
            var winner = await FindTriggerAsync(db, source, externalRef)
                         ?? throw new AppException(409, "Duplicate", "A duplicate request was rejected. Please retry.");
            return new EnrollResult(winner.StudentId, false, true, "Already received; nothing was started again.");
        }
    }

    private static Task<EnrollmentTrigger?> FindTriggerAsync(AppDbContext db, TriggerSource source, string externalRef) =>
        db.EnrollmentTriggers.AsNoTracking().FirstOrDefaultAsync(t => t.Source == source && t.ExternalRef == externalRef);

    /// <summary>Uses the requested CRO, else the active CRO with the fewest students not yet active.</summary>
    private static async Task<AdminUser?> PickCroAsync(AppDbContext db, Guid? croId)
    {
        if (croId is { } id)
            return await db.AdminUsers.FirstOrDefaultAsync(u => u.Id == id && u.Role == AdminRole.Cro && u.Active)
                   ?? throw new AppException(400, "Unknown CRO", "The selected CRO does not exist or is inactive.");

        var cros = await db.AdminUsers.Where(u => u.Role == AdminRole.Cro && u.Active).ToListAsync();
        if (cros.Count == 0) return null;
        var load = await db.Students.Where(s => s.CroId != null && s.Stage != Stage.Active)
            .GroupBy(s => s.CroId).Select(g => new { CroId = g.Key, Count = g.Count() }).ToListAsync();
        return cros.OrderBy(c => load.FirstOrDefault(l => l.CroId == c.Id)?.Count ?? 0).ThenBy(c => c.Name).First();
    }

    private static void Validate(EnrollInput i)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(i.StudentName)) errors.Add("Student name is required.");
        if (string.IsNullOrWhiteSpace(i.ParentName)) errors.Add("Parent name is required.");
        if (!Phone.LooksValid(i.ParentPhone)) errors.Add("Parent phone must be a valid mobile number.");
        if (string.IsNullOrWhiteSpace(i.ParentEmail) || !i.ParentEmail.Contains('@')) errors.Add("Parent email is required.");
        if (!string.IsNullOrWhiteSpace(i.StudentPhone) && !Phone.LooksValid(i.StudentPhone)) errors.Add("Student phone is not a valid mobile number.");
        if (errors.Count > 0) throw new AppException(400, "Invalid enrollment", string.Join(" ", errors));
    }
}

public static class Phone
{
    /// <summary>"98765 43210" -> "+919876543210". Numbers with a country code are kept as given.</summary>
    public static string Normalize(string raw)
    {
        var trimmed = raw.Trim();
        var digits = new string(trimmed.Where(char.IsDigit).ToArray());
        if (trimmed.StartsWith('+')) return "+" + digits;
        if (digits.Length == 10) return "+91" + digits;
        if (digits.Length == 12 && digits.StartsWith("91")) return "+" + digits;
        return "+" + digits;
    }

    public static bool LooksValid(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var digits = raw.Count(char.IsDigit);
        return digits is >= 10 and <= 15;
    }
}
