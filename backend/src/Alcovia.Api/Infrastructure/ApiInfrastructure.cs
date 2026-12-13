using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Alcovia.Domain;
using Alcovia.Infrastructure.Data;
using Alcovia.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace Alcovia.Api.Infrastructure;

public static class Policies
{
    public const string Staff = "staff";
    public const string Admin = "admin";
    public const string Student = "student";
}

public sealed class JwtTokens(IConfiguration config)
{
    public string ForStaff(AdminUser u) => Create(new[]
    {
        new Claim("sub", u.Id.ToString()),
        new Claim("name", u.Name),
        new Claim("email", u.Email),
        new Claim("role", u.Role == AdminRole.Admin ? "admin" : "cro")
    }, TimeSpan.FromHours(8));

    public string ForStudent(Student s) => Create(new[]
    {
        new Claim("sub", s.Id.ToString()),
        new Claim("name", s.Name),
        new Claim("role", "student")
    }, TimeSpan.FromDays(30));

    private string Create(IEnumerable<Claim> claims, TimeSpan lifetime)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(config["Jwt:SigningKey"]!));
        var token = new JwtSecurityToken(
            issuer: config["Jwt:Issuer"],
            audience: config["Jwt:Audience"],
            claims: claims,
            expires: DateTime.UtcNow.Add(lifetime),   // real time on purpose: demo time travel must not expire sessions
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}

/// <summary>Maps AppException and common failures to RFC 7807 problem details.</summary>
public sealed class ErrorHandlingMiddleware(RequestDelegate next, ILogger<ErrorHandlingMiddleware> log)
{
    public async Task InvokeAsync(HttpContext ctx)
    {
        try
        {
            await next(ctx);
        }
        catch (AppException ex)
        {
            await Write(ctx, ex.Status, ex.Title, ex.Detail);
        }
        catch (DbUpdateConcurrencyException)
        {
            await Write(ctx, 409, "Changed by someone else", "This record changed while you were working on it. Reload and try again.");
        }
        catch (Alcovia.Domain.Onboarding.FlowException ex)
        {
            await Write(ctx, 400, "Invalid onboarding flow", ex.Message);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Unhandled error on {Path}", ctx.Request.Path);
            await Write(ctx, 500, "Something went wrong", "The error was logged. Please try again.");
        }
    }

    private static async Task Write(HttpContext ctx, int status, string title, string? detail)
    {
        if (ctx.Response.HasStarted) return;
        ctx.Response.Clear();
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/problem+json";
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            type = $"https://httpstatuses.io/{status}",
            title,
            status,
            detail
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }
}

/// <summary>Controllers marked [DemoOnly] return 404 unless App:DemoMode is true.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class DemoOnlyAttribute : Attribute;

public sealed class DemoModeFilter(IConfiguration config) : IActionFilter
{
    public void OnActionExecuting(ActionExecutingContext context)
    {
        var demoOnly = context.ActionDescriptor.EndpointMetadata.OfType<DemoOnlyAttribute>().Any();
        if (demoOnly && !config.GetValue("App:DemoMode", false)) context.Result = new NotFoundResult();
    }

    public void OnActionExecuted(ActionExecutedContext context) { }
}

/// <summary>Stores the first response for an Idempotency-Key so a retry or double click returns the same result.</summary>
public sealed class IdempotencyStore(AppDbContext db, IClock clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    public async Task<IActionResult> RunAsync<T>(string scope, string? key, Func<Task<T>> action, int successStatus = 200)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 100)
            throw new AppException(400, "Idempotency-Key required", "Send an Idempotency-Key header (a UUID created when the form opened).");

        var existing = await db.IdempotencyRecords.AsNoTracking().FirstOrDefaultAsync(r => r.Scope == scope && r.Key == key);
        if (existing is not null)
            return new ContentResult { StatusCode = existing.StatusCode, Content = existing.ResponseJson, ContentType = "application/json" };

        var result = await action();
        var json = JsonSerializer.Serialize(result, Json);
        db.ChangeTracker.Clear();
        db.IdempotencyRecords.Add(new IdempotencyRecord { Scope = scope, Key = key, StatusCode = successStatus, ResponseJson = json, CreatedAt = clock.UtcNow });
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException ex) when (Database.IsUniqueViolation(ex)) { /* a parallel duplicate stored it first */ }
        return new ContentResult { StatusCode = successStatus, Content = json, ContentType = "application/json" };
    }
}

public abstract class ApiController : ControllerBase
{
    protected string Actor => User.FindFirst("email")?.Value ?? User.FindFirst("name")?.Value ?? "unknown";

    protected Guid SubjectId => Guid.TryParse(User.FindFirst("sub")?.Value, out var id) ? id : throw new AppException(401, "Not signed in");
}
