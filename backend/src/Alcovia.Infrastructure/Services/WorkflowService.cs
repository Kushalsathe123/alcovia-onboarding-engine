using System.Text.Json.Nodes;
using Alcovia.Domain;
using Alcovia.Domain.Onboarding;
using Alcovia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Alcovia.Infrastructure.Services;

public sealed record ParentFormInput(
    string ParentName,
    string ParentEmail,
    string StudentName,
    DateOnly? StudentDob,
    string? StudentPhone,
    string School,
    string Grade,
    string? City,
    bool Consent);

public sealed record OnboardingState(
    FlowQuestion? Next,
    IReadOnlyList<FlowContent> Content,
    bool Complete,
    int Answered,
    Dictionary<string, JsonNode?> Answers);

/// <summary>Stages 4 and 5: the events that move a student forward, each in one transaction.</summary>
public sealed class WorkflowService(IClock clock, SettingsService settings, PipelineService pipeline, Outbox outbox, LinkService links, WorkerSignal signal)
{
    public const string MockOtp = "123456";

    // ---------- Stage 4: parent form submitted ----------

    public async Task<(string StudentFirstName, string ParentName, DateTime ExpiresAt)> GetParentFormAsync(AppDbContext db, string token)
    {
        var link = await links.ResolveAsync(db, token, LinkPurpose.ParentForm);
        var s = await db.Students.Include(x => x.Parent).AsNoTracking().FirstAsync(x => x.Id == link.StudentId);
        // Only what the form needs. No ids, phone numbers or other students' data.
        return (s.Name.Split(' ')[0], s.Parent?.Name ?? "", link.ExpiresAt);
    }

    public async Task SubmitParentFormAsync(AppDbContext db, string token, ParentFormInput input)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(input.ParentName)) errors.Add("Parent name is required.");
        if (string.IsNullOrWhiteSpace(input.ParentEmail) || !input.ParentEmail.Contains('@')) errors.Add("A valid email is required.");
        if (string.IsNullOrWhiteSpace(input.StudentName)) errors.Add("Student name is required.");
        if (string.IsNullOrWhiteSpace(input.School)) errors.Add("School is required.");
        if (string.IsNullOrWhiteSpace(input.Grade)) errors.Add("Grade is required.");
        if (!string.IsNullOrWhiteSpace(input.StudentPhone) && !Phone.LooksValid(input.StudentPhone)) errors.Add("Student phone is not valid.");
        if (!input.Consent) errors.Add("Consent is required to continue.");
        if (errors.Count > 0) throw new AppException(400, "Please check the form", string.Join(" ", errors));

        var (cfg, _) = await settings.GetAsync(db);
        await using var tx = await db.Database.BeginTransactionAsync();

        var link = await links.ResolveAsync(db, token, LinkPurpose.ParentForm);
        var student = await db.Students.Include(s => s.Parent).Include(s => s.Cro).FirstAsync(s => s.Id == link.StudentId);
        if (student.Stage != Stage.AwaitingParentForm)
            throw new AppException(409, "Already submitted", "This form has already been completed.");

        var now = clock.UtcNow;
        link.UsedAt = now;
        student.Name = input.StudentName.Trim();
        student.DateOfBirth = input.StudentDob;
        student.School = input.School.Trim();
        student.Grade = input.Grade.Trim();
        student.City = input.City?.Trim();
        student.FormCompletedAt = now;
        if (!string.IsNullOrWhiteSpace(input.StudentPhone)) student.Phone = Phone.Normalize(input.StudentPhone);
        student.Parent!.Name = input.ParentName.Trim();
        var email = input.ParentEmail.Trim().ToLowerInvariant();
        if (email != student.Parent.Email) { student.Parent.Email = email; student.Parent.EmailStatus = ContactStatus.Ok; }

        await pipeline.TransitionAsync(db, student, Stage.AwaitingAppLogin, "Parent form submitted", "parent");

        // App download link to the parent and, if we have a number, the student.
        var (_, raw) = links.Create(db, student.Id, LinkPurpose.AppDownload, cfg.AppLinkDays);
        var model = new Dictionary<string, string> { ["link"] = links.Url(LinkPurpose.AppDownload, raw), ["otp_hint"] = "the parent's or student's mobile number" };
        var dedupe = $"{student.Id}:form_done:c{student.ReminderCycle}";
        await outbox.EnqueueAsync(db, new OutboxRequest(student, Recipient.Parent, "app_link", $"{dedupe}:app_link", cfg, model, AlsoEmail: true));
        if (student.Phone is not null)
            await outbox.EnqueueAsync(db, new OutboxRequest(student, Recipient.Student, "app_link_student", $"{dedupe}:app_link_student", cfg, model));
        await outbox.EnqueueAsync(db, new OutboxRequest(student, Recipient.Cro, "cro_form_completed", $"{dedupe}:cro", cfg));

        await pipeline.ScheduleReminderAsync(db, student, 1, cfg, now);

        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new AppException(409, "Already submitted", "This form was just submitted from another tab.");
        }
        await tx.CommitAsync();
        signal.Pulse();
    }

    /// <summary>Tracked APK link: records the click (a signal, not proof of install) and returns where to redirect.</summary>
    public async Task<string> RecordAppLinkClickAsync(AppDbContext db, string token)
    {
        try
        {
            var link = await links.ResolveAsync(db, token, LinkPurpose.AppDownload);
            link.ClickCount++;
            link.FirstClickedAt ??= clock.UtcNow;
            if (link.ClickCount == 1) pipeline.Audit(db, link.StudentId, "parent", "app_link_clicked");
            await db.SaveChangesAsync();
            return links.AppDownloadPage(token);
        }
        catch (AppException ex) when (ex.Status is 404 or 410)
        {
            return links.AppDownloadPage(token, expired: true);
        }
    }

    // ---------- Stage 4 -> 5: first login is the "installed and logged in" signal ----------

    public async Task<(Student Student, bool FirstLogin)> LoginAsync(AppDbContext db, string phone, string otp, string deviceId, string appVersion)
    {
        if (otp != MockOtp) throw new AppException(401, "Wrong code", "That code is not right. (Demo code: 123456)");
        var student = await FindByPhoneAsync(db, phone)
                      ?? throw new AppException(404, "Number not found", "We couldn't find a student with this number. Use the number your parent gave us.");
        if (student.Stage == Stage.AwaitingParentForm)
            throw new AppException(422, "Not ready yet", "Your parent needs to complete the onboarding form first.");

        var now = clock.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync();
        var login = await db.AppLogins.FirstOrDefaultAsync(l => l.StudentId == student.Id);
        var first = login is null;
        if (login is null)
            db.AppLogins.Add(new AppLogin { StudentId = student.Id, FirstLoginAt = now, LastSeenAt = now, DeviceId = deviceId, AppVersion = appVersion });
        else
            login.LastSeenAt = now;

        if (student.Stage == Stage.AwaitingAppLogin)
        {
            student.FirstLoginAt = now;
            await pipeline.TransitionAsync(db, student, Stage.InAppOnboarding, "First app login", "student");
            student.FlowId = await LatestPublishedFlowIdAsync(db);
        }
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return (student, first);
    }

    public async Task RequestOtpAsync(AppDbContext db, string phone)
    {
        _ = await FindByPhoneAsync(db, phone)
            ?? throw new AppException(404, "Number not found", "We couldn't find a student with this number.");
        // A real OTP SMS would be queued here. The demo code is always 123456.
    }

    private static async Task<Student?> FindByPhoneAsync(AppDbContext db, string phone)
    {
        if (!Phone.LooksValid(phone)) throw new AppException(400, "Invalid number", "Enter a 10-digit mobile number.");
        var p = Phone.Normalize(phone);
        return await db.Students.Include(s => s.Parent).Include(s => s.Cro)
            .Where(s => s.Phone == p || (s.Parent != null && s.Parent.Phone == p))
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefaultAsync();
    }

    // ---------- Stage 5: adaptive onboarding ----------

    public async Task<OnboardingState> GetOnboardingAsync(AppDbContext db, Guid studentId)
    {
        var student = await db.Students.FirstAsync(s => s.Id == studentId);
        var flow = await FlowForAsync(db, student);
        var answers = await LoadAnswersAsync(db, studentId);
        var next = student.Stage == Stage.InAppOnboarding ? DecisionEngine.Next(flow, answers) : null;
        return new OnboardingState(next, DecisionEngine.VisibleContent(flow, answers), next is null, answers.Count, answers);
    }

    public async Task<OnboardingState> AnswerAsync(AppDbContext db, Guid studentId, string questionKey, JsonNode? value)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var student = await db.Students.FirstAsync(s => s.Id == studentId);
        if (student.Stage != Stage.InAppOnboarding)
            throw new AppException(422, "Onboarding finished", "Onboarding is already complete.");

        var flow = await FlowForAsync(db, student);
        var rows = await db.OnboardingAnswers.Where(a => a.StudentId == studentId).ToListAsync();
        var answers = rows.ToDictionary(r => r.QuestionKey, r => JsonNode.Parse(r.ValueJson));

        var question = flow.Questions.FirstOrDefault(q => q.Key == questionKey)
                       ?? throw new AppException(404, "Unknown question");
        // Server-side guard: a tampered or stale client can't answer its way into a branch that contradicts earlier answers.
        if (!DecisionEngine.IsAllowed(flow, questionKey, answers))
            throw new AppException(422, "Question not applicable", "This question doesn't apply based on your earlier answers.");
        var error = DecisionEngine.ValidateAnswer(question, value);
        if (error is not null) throw new AppException(400, "Invalid answer", error);

        var now = clock.UtcNow;
        var row = rows.FirstOrDefault(r => r.QuestionKey == questionKey);
        if (row is null) db.OnboardingAnswers.Add(row = new OnboardingAnswer { StudentId = studentId, QuestionKey = questionKey });
        row.ValueJson = value?.ToJsonString() ?? "null";
        row.AnsweredAt = now;
        answers[questionKey] = value?.DeepClone();

        // Changing an earlier answer drops later answers that no longer apply.
        foreach (var key in DecisionEngine.AnswersToDrop(flow, answers))
        {
            var drop = rows.FirstOrDefault(r => r.QuestionKey == key);
            if (drop is not null) db.OnboardingAnswers.Remove(drop);
            answers.Remove(key);
        }

        var next = DecisionEngine.Next(flow, answers);
        if (next is null)
        {
            await pipeline.TransitionAsync(db, student, Stage.Active, "In-app onboarding completed", "student");
            student.ActivatedAt = now;
        }
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return new OnboardingState(next, DecisionEngine.VisibleContent(flow, answers), next is null, answers.Count, answers);
    }

    private static async Task<Dictionary<string, JsonNode?>> LoadAnswersAsync(AppDbContext db, Guid studentId) =>
        (await db.OnboardingAnswers.AsNoTracking().Where(a => a.StudentId == studentId).ToListAsync())
        .ToDictionary(r => r.QuestionKey, r => JsonNode.Parse(r.ValueJson));

    /// <summary>Students stay on the flow version they started, so admin edits never reshuffle a path mid-way.</summary>
    private static async Task<FlowDefinition> FlowForAsync(AppDbContext db, Student student)
    {
        student.FlowId ??= await LatestPublishedFlowIdAsync(db);
        var flow = await db.OnboardingFlows.AsNoTracking().FirstOrDefaultAsync(f => f.Id == student.FlowId)
                   ?? throw new AppException(500, "No onboarding flow published");
        return FlowDefinition.Parse(flow.DefinitionJson);
    }

    private static async Task<Guid?> LatestPublishedFlowIdAsync(AppDbContext db) =>
        await db.OnboardingFlows.Where(f => f.Status == FlowStatus.Published)
            .OrderByDescending(f => f.Version).Select(f => (Guid?)f.Id).FirstOrDefaultAsync();

    // ---------- Stage 6 input: daily log ----------

    public async Task<DailyLog> SubmitDailyLogAsync(AppDbContext db, Guid studentId, DateOnly? date, int minutes, string subjects, string? notes)
    {
        var (cfg, _) = await settings.GetAsync(db);
        var today = cfg.Window().LocalDate(clock.UtcNow);
        var logDate = date ?? today;
        if (logDate > today) throw new AppException(400, "Future date", "You can't log a future day.");
        if (logDate < today.AddDays(-7)) throw new AppException(400, "Too old", "You can only log the last 7 days.");
        if (minutes is < 0 or > 24 * 60) throw new AppException(400, "Invalid minutes", "Minutes must be between 0 and 1440.");

        var student = await db.Students.FirstAsync(s => s.Id == studentId);
        if (student.Stage != Stage.Active) throw new AppException(422, "Finish onboarding first");

        var log = await db.DailyLogs.FirstOrDefaultAsync(l => l.StudentId == studentId && l.LogDate == logDate);
        if (log is null) db.DailyLogs.Add(log = new DailyLog { StudentId = studentId, LogDate = logDate });
        log.Minutes = minutes;
        log.Subjects = subjects.Trim();
        log.Notes = notes?.Trim();
        log.SubmittedAt = clock.UtcNow;
        await db.SaveChangesAsync();
        return log;
    }
}
