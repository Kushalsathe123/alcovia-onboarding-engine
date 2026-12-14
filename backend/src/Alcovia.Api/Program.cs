using System.Text;
using System.Text.Json.Serialization;
using Alcovia.Api.Controllers;
using Alcovia.Api.Infrastructure;
using Alcovia.Infrastructure;
using Alcovia.Infrastructure.Data;
using Alcovia.Infrastructure.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

// Hosts such as Railway, Render and Fly say which port to listen on through PORT.
if (Environment.GetEnvironmentVariable("PORT") is { Length: > 0 } port)
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

Directory.CreateDirectory(Path.Combine(builder.Environment.ContentRootPath, "Data"));

builder.Services.AddAlcoviaEngine(config, runWorkers: config.GetValue("App:RunWorkers", true));

builder.Services.AddDataProtection()
    .SetApplicationName("alcovia")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(builder.Environment.ContentRootPath, config["App:DataProtectionKeysPath"] ?? "Data/keys")));

builder.Services.AddSingleton<JwtTokens>();
builder.Services.AddScoped<IdempotencyStore>();
builder.Services.AddScoped<RazorpayWebhookHandler>();

builder.Services
    .AddControllers(o =>
    {
        o.Filters.Add<DemoModeFilter>();
        // Services validate input and return readable messages; don't let MVC reject empty optional strings first.
        o.SuppressImplicitRequiredAttributeForNonNullableReferenceTypes = true;
    })
    .AddJsonOptions(o =>
    {
        o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
        o.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
    });
builder.Services.AddProblemDetails();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o =>
{
    o.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo { Title = "Alcovia API", Version = "v1" });
    o.CustomSchemaIds(t => t.FullName?.Replace('+', '.'));
    var bearer = new Microsoft.OpenApi.Models.OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = Microsoft.OpenApi.Models.SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = Microsoft.OpenApi.Models.ParameterLocation.Header,
        Reference = new Microsoft.OpenApi.Models.OpenApiReference { Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme, Id = "Bearer" }
    };
    o.AddSecurityDefinition("Bearer", bearer);
    o.AddSecurityRequirement(new Microsoft.OpenApi.Models.OpenApiSecurityRequirement { [bearer] = Array.Empty<string>() });
});

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.MapInboundClaims = false;
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = config["Jwt:Issuer"],
            ValidAudience = config["Jwt:Audience"],
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(config["Jwt:SigningKey"]!)),
            RoleClaimType = "role",
            NameClaimType = "name",
            ClockSkew = TimeSpan.FromMinutes(1)
        };
    });
builder.Services.AddAuthorizationBuilder()
    .AddPolicy(Policies.Staff, p => p.RequireRole("admin", "cro"))
    .AddPolicy(Policies.Admin, p => p.RequireRole("admin"))
    .AddPolicy(Policies.Student, p => p.RequireRole("student"));

builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
    .WithOrigins((config["App:WebBaseUrl"] ?? "http://localhost:5173").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    .AllowAnyHeader()
    .AllowAnyMethod()));

var app = builder.Build();

app.Logger.LogWarning("Message providers: {Providers}", string.Join(", ",
    app.Services.GetRequiredService<Alcovia.Infrastructure.Providers.ProviderRegistry>().Describe().Select(kv => $"{kv.Key}={kv.Value}")));

// Create or migrate the schema, seed defaults, and restore the demo clock before workers start.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await Database.InitializeAsync(db);
    var clock = scope.ServiceProvider.GetRequiredService<SimulatedClock>();
    await clock.LoadAsync(db);
    await Seeder.SeedAsync(db, clock);
}

// The API serves no pages of its own: / goes to the Swagger UI (the web app runs on :5173).
app.UseSwagger();
app.UseSwaggerUI(o => o.SwaggerEndpoint("/swagger/v1/swagger.json", "Alcovia API v1"));
app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();

app.UseMiddleware<ErrorHandlingMiddleware>();
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();

app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
app.MapGet("/health/ready", async (AppDbContext db) =>
    await db.Database.CanConnectAsync() ? Results.Ok(new { status = "ready" }) : Results.StatusCode(503));

app.Run();

public partial class Program { }
