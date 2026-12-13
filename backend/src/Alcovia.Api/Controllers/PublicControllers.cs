using System.Text.Json.Nodes;
using Alcovia.Api.Infrastructure;
using Alcovia.Domain;
using Alcovia.Domain.Onboarding;
using Alcovia.Infrastructure.Data;
using Alcovia.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Alcovia.Api.Controllers;

/// <summary>Parent onboarding form. The token in the URL is the only credential.</summary>
[ApiController]
[Route("api/v1")]
public class ParentFormsController(AppDbContext db, WorkflowService workflow) : ApiController
{
    [HttpGet("parent-forms/{token}")]
    public async Task<IActionResult> Get(string token)
    {
        var (first, parent, expires) = await workflow.GetParentFormAsync(db, token);
        return Ok(new { studentFirstName = first, parentName = parent, expiresAt = expires });
    }

    [HttpPost("parent-forms/{token}")]
    public async Task<IActionResult> Submit(string token, ParentFormInput input)
    {
        await workflow.SubmitParentFormAsync(db, token, input);
        return Ok(new { submitted = true });
    }

    /// <summary>Tracked APK link. Records the click, then redirects (in the demo, to the app simulator).</summary>
    [HttpGet("app-links/{token}")]
    public async Task<IActionResult> AppLink(string token) =>
        Redirect(await workflow.RecordAppLinkClickAsync(db, token));
}

/// <summary>Student app API (the web simulator stands in for the APK).</summary>
[ApiController]
[Route("api/v1/app")]
public class StudentAppController(AppDbContext db, WorkflowService workflow, JwtTokens tokens, SettingsService settings, IClock clock) : ApiController
{
    public record OtpRequest(string Phone);
    public record VerifyRequest(string Phone, string Otp, string? DeviceId, string? AppVersion);
    public record AnswerRequest(string QuestionKey, JsonNode? Value);
    public record DailyLogRequest(DateOnly? Date, int Minutes, string? Subjects, string? Notes);

    [HttpPost("auth/request-otp")]
    public async Task<IActionResult> RequestOtp(OtpRequest req)
    {
        await workflow.RequestOtpAsync(db, req.Phone);
        return Ok(new { sent = true, demoCode = WorkflowService.MockOtp });
    }

    [HttpPost("auth/verify-otp")]
    public async Task<IActionResult> VerifyOtp(VerifyRequest req)
    {
        var (student, first) = await workflow.LoginAsync(db, req.Phone, req.Otp, req.DeviceId ?? "web-simulator", req.AppVersion ?? "sim-1.0");
        return Ok(new { token = tokens.ForStudent(student), firstLogin = first, student = new { student.Id, student.Name, student.Stage } });
    }

    [Authorize(Policy = Policies.Student)]
    [HttpGet("me")]
    public async Task<IActionResult> Me()
    {
        var s = await db.Students.Include(x => x.Cro).AsNoTracking().FirstAsync(x => x.Id == SubjectId);
        return Ok(new { s.Id, s.Name, s.Stage, s.Grade, s.School, croName = s.Cro?.Name, s.ActivatedAt });
    }

    [Authorize(Policy = Policies.Student)]
    [HttpGet("onboarding/next")]
    public async Task<IActionResult> Next() => Ok(ToDto(await workflow.GetOnboardingAsync(db, SubjectId)));

    [Authorize(Policy = Policies.Student)]
    [HttpPost("onboarding/answers")]
    public async Task<IActionResult> Answer(AnswerRequest req) =>
        Ok(ToDto(await workflow.AnswerAsync(db, SubjectId, req.QuestionKey, req.Value)));

    [Authorize(Policy = Policies.Student)]
    [HttpGet("onboarding/answers")]
    public async Task<IActionResult> Answers()
    {
        var state = await workflow.GetOnboardingAsync(db, SubjectId);
        return Ok(state.Answers);
    }

    [Authorize(Policy = Policies.Student)]
    [HttpPost("daily-logs")]
    public async Task<IActionResult> Log(DailyLogRequest req)
    {
        var log = await workflow.SubmitDailyLogAsync(db, SubjectId, req.Date, req.Minutes, req.Subjects ?? "", req.Notes);
        return Ok(new { log.Id, log.LogDate, log.Minutes, log.Subjects, log.Notes, log.SubmittedAt });
    }

    [Authorize(Policy = Policies.Student)]
    [HttpGet("daily-logs")]
    public async Task<IActionResult> Logs([FromQuery] DateOnly? from, [FromQuery] DateOnly? to)
    {
        var (cfg, _) = await settings.GetAsync(db);
        var today = cfg.Window().LocalDate(clock.UtcNow);
        var f = from ?? today.AddDays(-13);
        var t = to ?? today;
        var logs = await db.DailyLogs.AsNoTracking()
            .Where(l => l.StudentId == SubjectId && l.LogDate >= f && l.LogDate <= t)
            .OrderByDescending(l => l.LogDate)
            .Select(l => new { l.Id, l.LogDate, l.Minutes, l.Subjects, l.Notes, l.SubmittedAt })
            .ToListAsync();
        return Ok(new { today, items = logs });
    }

    [Authorize(Policy = Policies.Student)]
    [HttpGet("sessions")]
    public async Task<IActionResult> Sessions()
    {
        var items = await db.Sessions.AsNoTracking().Where(s => s.StudentId == SubjectId)
            .OrderBy(s => s.ScheduledAt).ToListAsync();
        return Ok(items);
    }

    private static object ToDto(OnboardingState s) => new
    {
        next = s.Next is null ? null : new { s.Next.Key, s.Next.Text, s.Next.Type, s.Next.Options, s.Next.HelpText },
        content = s.Content.Select(c => new { c.Key, c.Title, c.Body }),
        complete = s.Complete,
        answered = s.Answered,
        answers = s.Answers
    };
}
