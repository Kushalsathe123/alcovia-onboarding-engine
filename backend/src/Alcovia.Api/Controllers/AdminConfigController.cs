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

[ApiController]
[Route("api/v1/admin/notifications")]
[Authorize(Policy = Policies.Staff)]
public class AdminNotificationsController(AppDbContext db, AdminOpsService ops) : ApiController
{
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] NotificationStatus? status, [FromQuery] Channel? channel, [FromQuery] Recipient? recipient,
        [FromQuery] Guid? studentId, [FromQuery] DateTime? from, [FromQuery] DateTime? to,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var q = db.Notifications.AsNoTracking().Include(n => n.Student).AsQueryable();
        if (status is { } s) q = q.Where(n => n.Status == s);
        if (channel is { } c) q = q.Where(n => n.Channel == c);
        if (recipient is { } r) q = q.Where(n => n.Recipient == r);
        if (studentId is { } id) q = q.Where(n => n.StudentId == id);
        if (from is { } f) { var fu = DateTime.SpecifyKind(f, DateTimeKind.Utc); q = q.Where(n => n.CreatedAt >= fu); }
        if (to is { } t) { var tu = DateTime.SpecifyKind(t, DateTimeKind.Utc); q = q.Where(n => n.CreatedAt <= tu); }

        var total = await q.CountAsync();
        var items = await q.OrderByDescending(n => n.CreatedAt).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
        return Ok(new PageResult<NotificationDto>(items.Select(n => NotificationDto.From(n)).ToList(), page, pageSize, total));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id)
    {
        var n = await db.Notifications.AsNoTracking().Include(x => x.Student).Include(x => x.AttemptLog).FirstOrDefaultAsync(x => x.Id == id)
                ?? throw new AppException(404, "Message not found");
        var chain = await db.Notifications.AsNoTracking().Where(x => x.DedupeBase == n.DedupeBase && x.Recipient == n.Recipient)
            .OrderBy(x => x.CreatedAt).Select(x => new { x.Id, x.Channel, x.Status, x.CreatedAt, x.FallbackOfId }).ToListAsync();
        return Ok(new { message = NotificationDto.From(n, withAttempts: true), chain });
    }

    [HttpPost("{id:guid}/retry")]
    public async Task<IActionResult> Retry(Guid id)
    {
        await ops.RetryNotificationAsync(db, id, Actor);
        return Ok(new { queued = true });
    }
}

[ApiController]
[Route("api/v1/admin")]
[Authorize(Policy = Policies.Staff)]
public class AdminConfigController(AppDbContext db, SettingsService settings, IClock clock) : ApiController
{
    // ---------------- Settings ----------------

    [HttpGet("settings")]
    public async Task<IActionResult> GetSettings()
    {
        var (cfg, version) = await settings.GetAsync(db);
        return Ok(new { version, settings = cfg });
    }

    public record SettingsUpdate(int Version, EngineSettings Settings);

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("settings")]
    public async Task<IActionResult> PutSettings(SettingsUpdate req)
    {
        var version = await settings.SaveAsync(db, req.Settings, req.Version, Actor);
        return Ok(new { version, settings = req.Settings });
    }

    // ---------------- Templates ----------------

    [HttpGet("templates")]
    public async Task<IActionResult> Templates() =>
        Ok(await db.MessageTemplates.AsNoTracking().OrderBy(t => t.Key).ToListAsync());

    [HttpGet("templates/{key}")]
    public async Task<IActionResult> Template(string key) =>
        Ok(await db.MessageTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.Key == key) ?? throw new AppException(404, "Template not found"));

    public record TemplateUpdate(int Version, string? Subject, string Body);

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("templates/{key}")]
    public async Task<IActionResult> PutTemplate(string key, TemplateUpdate req)
    {
        var t = await db.MessageTemplates.FirstOrDefaultAsync(x => x.Key == key) ?? throw new AppException(404, "Template not found");
        if (t.Version != req.Version) throw new AppException(409, "Template changed", "Someone else edited this template. Reload and try again.");
        if (string.IsNullOrWhiteSpace(req.Body)) throw new AppException(400, "Body is required");
        if (key.Contains("link") && !req.Body.Contains("{{link}}"))
            throw new AppException(400, "Missing {{link}}", "This message must include {{link}} or the recipient can't act on it.");
        t.Subject = string.IsNullOrWhiteSpace(req.Subject) ? null : req.Subject;
        t.Body = req.Body;
        t.Version++;
        t.UpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync();
        return Ok(t);
    }

    public record PreviewRequest(string? Subject, string? Body, Guid? StudentId);

    [HttpPost("templates/{key}/preview")]
    public async Task<IActionResult> Preview(string key, PreviewRequest req)
    {
        var t = await db.MessageTemplates.AsNoTracking().FirstOrDefaultAsync(x => x.Key == key) ?? throw new AppException(404, "Template not found");
        Dictionary<string, string> model;
        if (req.StudentId is { } sid)
        {
            var s = await db.Students.AsNoTracking().Include(x => x.Parent).Include(x => x.Cro).FirstOrDefaultAsync(x => x.Id == sid)
                    ?? throw new AppException(404, "Student not found");
            model = Outbox.BaseModel(s);
        }
        else
        {
            model = Outbox.BaseModel(new Student
            {
                Name = "Aarav Gupta", Stage = Stage.AwaitingParentForm,
                Parent = new Parent { Name = "Neha Gupta", Phone = "+919812345678", Email = "neha@example.com" },
                Cro = new AdminUser { Name = "Priya Sharma" }
            });
        }
        foreach (var (k, v) in SampleExtras) model.TryAdd(k, v);
        var subject = req.Subject ?? t.Subject;
        var body = req.Body ?? t.Body;
        return Ok(new
        {
            subject = subject is null ? null : TemplateRenderer.Render(subject, model),
            body = TemplateRenderer.Render(body, model),
            placeholders = TemplateRenderer.Placeholders((subject ?? "") + body),
            available = model.Keys.OrderBy(k => k)
        });
    }

    private static readonly Dictionary<string, string> SampleExtras = new()
    {
        ["link"] = "https://app.alcovia.example/onboard/sample-token",
        ["reminder_number"] = "2", ["max_reminders"] = "6", ["hours_waiting"] = "8",
        ["source"] = "payment", ["reason"] = "No response after 6 reminders.", ["days_in_stage"] = "2",
        ["date"] = "14 Dec", ["missed_days"] = "3", ["last_log"] = "10 Dec 2026", ["otp_hint"] = "the parent's or student's mobile number"
    };

    // ---------------- Onboarding flow ----------------

    [HttpGet("onboarding-flows")]
    public async Task<IActionResult> Flows() =>
        Ok(await db.OnboardingFlows.AsNoTracking().OrderByDescending(f => f.Version)
            .Select(f => new { f.Id, f.Version, f.Status, f.PublishedAt, f.UpdatedAt }).ToListAsync());

    [HttpGet("onboarding-flows/draft")]
    public async Task<IActionResult> Draft()
    {
        var d = await DraftAsync();
        return Ok(new { d.Id, editVersion = d.EditVersion, d.UpdatedAt, definition = JsonNode.Parse(d.DefinitionJson) });
    }

    public record DraftUpdate(int EditVersion, FlowDefinition Definition);

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("onboarding-flows/draft")]
    public async Task<IActionResult> SaveDraft(DraftUpdate req)
    {
        var d = await DraftAsync();
        if (d.EditVersion != req.EditVersion) throw new AppException(409, "Draft changed", "Someone else saved the draft. Reload and try again.");
        d.DefinitionJson = req.Definition.ToJson();
        d.EditVersion++;
        d.UpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync();
        return Ok(new { editVersion = d.EditVersion, errors = DecisionEngine.Validate(req.Definition) });
    }

    [HttpPost("onboarding-flows/draft/validate")]
    public async Task<IActionResult> Validate([FromBody] FlowDefinition? definition)
    {
        var flow = definition ?? FlowDefinition.Parse((await DraftAsync()).DefinitionJson);
        var errors = DecisionEngine.Validate(flow);
        return Ok(new { valid = errors.Count == 0, errors });
    }

    public record SimulateRequest(Dictionary<string, JsonNode?> Answers, FlowDefinition? Definition);

    [HttpPost("onboarding-flows/draft/simulate")]
    public async Task<IActionResult> Simulate(SimulateRequest req)
    {
        var flow = req.Definition ?? FlowDefinition.Parse((await DraftAsync()).DefinitionJson);
        var result = DecisionEngine.Simulate(flow, req.Answers ?? new());
        return Ok(new
        {
            path = result.Path,
            next = result.Next is null ? null : new { result.Next.Key, result.Next.Text, result.Next.Type, result.Next.Options },
            complete = result.Complete,
            visibleContent = result.VisibleContent
        });
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("onboarding-flows/draft/publish")]
    public async Task<IActionResult> Publish()
    {
        var d = await DraftAsync();
        var flow = FlowDefinition.Parse(d.DefinitionJson);
        var errors = DecisionEngine.Validate(flow);
        if (errors.Count > 0) throw new AppException(422, "Flow has errors", string.Join(" ", errors));

        var now = clock.UtcNow;
        var current = await db.OnboardingFlows.Where(f => f.Status == FlowStatus.Published).ToListAsync();
        foreach (var f in current) f.Status = FlowStatus.Archived;   // students pinned to them keep using them
        var nextVersion = (await db.OnboardingFlows.MaxAsync(f => (int?)f.Version) ?? 0) + 1;
        db.OnboardingFlows.Add(new OnboardingFlow
        {
            Version = nextVersion, Status = FlowStatus.Published, DefinitionJson = d.DefinitionJson,
            PublishedAt = now, UpdatedAt = now, EditVersion = d.EditVersion
        });
        await db.SaveChangesAsync();
        return Ok(new { version = nextVersion });
    }

    private async Task<OnboardingFlow> DraftAsync() =>
        await db.OnboardingFlows.FirstOrDefaultAsync(f => f.Status == FlowStatus.Draft)
        ?? throw new AppException(500, "Draft flow missing");
}
