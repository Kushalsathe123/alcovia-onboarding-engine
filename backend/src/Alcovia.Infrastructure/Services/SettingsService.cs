using System.Text.Json;
using Alcovia.Domain;
using Alcovia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Alcovia.Infrastructure.Services;

/// <summary>Everything an ops person can tune from the admin panel. Defaults are the product decisions in the spec.</summary>
public sealed class EngineSettings
{
    // Reminder ladder (Stages 3 and 4)
    public double ParentFormReminderIntervalHours { get; set; } = 4;
    public double AppLoginReminderIntervalHours { get; set; } = 4;
    public int MaxReminders { get; set; } = 6;
    public int CroCallAtReminder { get; set; } = 3;

    // Quiet hours
    public string TimeZone { get; set; } = "Asia/Kolkata";
    public string SendWindowStart { get; set; } = "08:00";
    public string SendWindowEnd { get; set; } = "20:00";
    public int DeferredJitterMinutes { get; set; } = 20;

    // Delivery
    public List<int> RetryDelaysMinutes { get; set; } = new() { 1, 5, 15 };
    public List<Channel> ParentChannelOrder { get; set; } = new() { Channel.WhatsApp, Channel.Sms, Channel.Email };
    public List<Channel> StudentChannelOrder { get; set; } = new() { Channel.Sms, Channel.WhatsApp };

    // Links
    public int ParentFormLinkDays { get; set; } = 7;
    public int AppLinkDays { get; set; } = 14;

    // Admin panel
    public double StuckAfterHours { get; set; } = 24;

    // Stage 6: daily log rules
    public bool DailyLogRulesEnabled { get; set; } = true;
    public string DailyLogStudentNudgeAt { get; set; } = "19:00";
    public string DailyLogParentNudgeAt { get; set; } = "09:00";
    public int DailyLogEscalateAfterMissedDays { get; set; } = 3;

    // Stage 6: class and mentor sessions
    public bool SessionRulesEnabled { get; set; } = true;
    public double SessionReminderHoursBefore { get; set; } = 2;
    public int SessionMissedGraceMinutes { get; set; } = 30;

    public QuietHoursWindow Window() => QuietHoursWindow.Create(TimeZone, SendWindowStart, SendWindowEnd);

    public double IntervalHoursFor(Stage stage) =>
        stage == Stage.AwaitingAppLogin ? AppLoginReminderIntervalHours : ParentFormReminderIntervalHours;

    public List<string> Validate()
    {
        var e = new List<string>();
        if (ParentFormReminderIntervalHours is < 0.25 or > 72) e.Add("Parent form reminder interval must be between 0.25 and 72 hours.");
        if (AppLoginReminderIntervalHours is < 0.25 or > 72) e.Add("App login reminder interval must be between 0.25 and 72 hours.");
        if (MaxReminders is < 1 or > 30) e.Add("Max reminders must be between 1 and 30.");
        if (CroCallAtReminder < 1 || CroCallAtReminder > MaxReminders) e.Add("CRO call reminder must be between 1 and max reminders.");
        try { Window(); } catch (Exception ex) { e.Add($"Send window: {ex.Message}"); }
        if (!TimeOnly.TryParse(DailyLogStudentNudgeAt, out _) || !TimeOnly.TryParse(DailyLogParentNudgeAt, out _)) e.Add("Daily log nudge times must be HH:mm.");
        if (RetryDelaysMinutes.Count is < 0 or > 10 || RetryDelaysMinutes.Any(d => d is < 0 or > 1440)) e.Add("Retry delays must be 0 to 10 values of 0 to 1440 minutes.");
        if (ParentChannelOrder.Count == 0 || ParentChannelOrder.Distinct().Count() != ParentChannelOrder.Count) e.Add("Parent channel order needs at least one channel and no repeats.");
        if (ParentFormLinkDays is < 1 or > 60 || AppLinkDays is < 1 or > 60) e.Add("Link expiry must be 1 to 60 days.");
        if (DeferredJitterMinutes is < 0 or > 120) e.Add("Jitter must be 0 to 120 minutes.");
        if (DailyLogEscalateAfterMissedDays is < 1 or > 30) e.Add("Missed-days escalation must be 1 to 30.");
        if (SessionReminderHoursBefore is < 0.25 or > 48) e.Add("Session reminder must be 0.25 to 48 hours before.");
        if (SessionMissedGraceMinutes is < 0 or > 240) e.Add("Session missed grace must be 0 to 240 minutes.");
        return e;
    }
}

public sealed class SettingsService(IClock clock)
{
    public const string Key = "engine";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    public async Task<(EngineSettings Settings, int Version)> GetAsync(AppDbContext db, CancellationToken ct = default)
    {
        var row = await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == Key, ct);
        if (row is null) return (new EngineSettings(), 0);
        return (JsonSerializer.Deserialize<EngineSettings>(row.ValueJson, Json) ?? new EngineSettings(), row.Version);
    }

    public async Task<int> SaveAsync(AppDbContext db, EngineSettings settings, int expectedVersion, string actor)
    {
        var errors = settings.Validate();
        if (errors.Count > 0) throw new AppException(400, "Invalid settings", string.Join(" ", errors));

        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == Key);
        if (row is null) db.Settings.Add(row = new Setting { Key = Key, Version = 0 });
        if (row.Version != expectedVersion)
            throw new AppException(409, "Settings changed", "Someone else saved settings since you loaded them. Reload and try again.");

        row.ValueJson = JsonSerializer.Serialize(settings, Json);
        row.Version++;
        row.UpdatedBy = actor;
        row.UpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync();
        return row.Version;
    }
}
