using Alcovia.Domain;
using Alcovia.Infrastructure;
using Alcovia.Infrastructure.Data;
using Alcovia.Infrastructure.Providers;
using Alcovia.Infrastructure.Services;
using Alcovia.Infrastructure.Workers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Alcovia.Tests;

/// <summary>The real engine (services, workers, outbox) on a shared in-memory SQLite database.</summary>
public sealed class EngineFixture : IAsyncDisposable
{
    private readonly SqliteConnection _keepAlive;
    public ServiceProvider Services { get; }

    public EngineFixture(Dictionary<string, string?>? extraConfig = null)
    {
        var cs = $"Data Source=file:test-{Guid.NewGuid():N}?mode=memory&cache=shared";
        _keepAlive = new SqliteConnection(cs);
        _keepAlive.Open();

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Provider"] = "Sqlite",
            ["ConnectionStrings:Default"] = cs,
            ["App:WebBaseUrl"] = "http://web.test",
            ["App:ApiBaseUrl"] = "http://api.test"
        }).AddInMemoryCollection(extraConfig ?? new()).Build();

        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddDataProtection();
        services.AddAlcoviaEngine(config, runWorkers: false);
        Services = services.BuildServiceProvider();

        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        Seeder.SeedAsync(db, Services.GetRequiredService<IClock>()).GetAwaiter().GetResult();
    }

    public async Task<T> WithDb<T>(Func<AppDbContext, IServiceProvider, Task<T>> f)
    {
        using var scope = Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<AppDbContext>(), scope.ServiceProvider);
    }

    /// <summary>Puts the simulated clock at an IST wall time (always forward from real now in these tests).</summary>
    public Task SetIstAsync(DateTime ist) => WithDb(async (db, sp) =>
    {
        var w = QuietHoursWindow.Create("Asia/Kolkata", "08:00", "20:00");
        var utc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(ist, DateTimeKind.Unspecified), w.Zone);
        await sp.GetRequiredService<SimulatedClock>().SetOffsetAsync(db, utc - DateTime.UtcNow);
        return true;
    });

    public Task<int> RunSchedulerAsync() => Services.GetRequiredService<Scheduler>().RunOnceAsync(CancellationToken.None);
    public Task<int> RunDispatcherAsync() => Services.GetRequiredService<Dispatcher>().RunOnceAsync(CancellationToken.None);

    public Task<EnrollResult> EnrollAsync(string reference, string parentPhone = "9876543210", string name = "Aarav Gupta") =>
        WithDb((db, sp) => sp.GetRequiredService<EnrollmentService>().EnrollAsync(db, TriggerSource.Razorpay, reference,
            new EnrollInput(name, "Neha Gupta", parentPhone, "neha@example.com"), "{}", "test"));

    public async ValueTask DisposeAsync()
    {
        await Services.DisposeAsync();
        await _keepAlive.DisposeAsync();
    }
}

public class EngineTests
{
    // A fixed future date so the simulated clock only moves forward.
    private static DateTime Ist(int day, int hour, int minute = 0) => new(DateTime.UtcNow.Year + 1, 3, day, hour, minute, 0);

    [Fact]
    public async Task Duplicate_webhooks_start_onboarding_once()
    {
        await using var f = new EngineFixture();
        await f.SetIstAsync(Ist(10, 10));

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => f.EnrollAsync("pay_dup_1")));

        Assert.Single(results, r => r.Created);
        var (students, messages) = await f.WithDb(async (db, _) =>
            (await db.Students.CountAsync(), await db.Notifications.CountAsync(n => n.TemplateKey == "parent_form_link")));
        Assert.Equal(1, students);
        Assert.Equal(2, messages);   // WhatsApp + email, once
    }

    [Fact]
    public async Task Reminder_due_at_night_is_moved_to_eight_am_ist()
    {
        await using var f = new EngineFixture();
        await f.SetIstAsync(Ist(10, 17));                 // 17:00 IST -> +4 h = 21:00, inside quiet hours
        var r = await f.EnrollAsync("pay_night");

        var runAt = await f.WithDb((db, _) => db.Jobs.Where(j => j.StudentId == r.StudentId && j.Status == JobStatus.Pending)
            .Select(j => j.RunAt).SingleAsync());
        var local = QuietHoursWindow.Create("Asia/Kolkata", "08:00", "20:00").ToLocal(runAt);
        Assert.Equal(11, local.Day);
        Assert.Equal(8, local.Hour);
        Assert.InRange(local.Minute, 0, 20);              // jitter
    }

    [Fact]
    public async Task Reminders_run_every_four_hours_and_stop_when_the_form_is_done()
    {
        await using var f = new EngineFixture();
        await f.SetIstAsync(Ist(10, 9));
        var r = await f.EnrollAsync("pay_ladder");
        await f.RunDispatcherAsync();

        await f.SetIstAsync(Ist(10, 13, 1));
        Assert.Equal(1, await f.RunSchedulerAsync());     // reminder #1
        await f.RunDispatcherAsync();

        var (reminders, nextJob) = await f.WithDb(async (db, _) => (
            await db.Notifications.CountAsync(n => n.StudentId == r.StudentId && n.TemplateKey == "parent_form_reminder"),
            await db.Jobs.Where(j => j.StudentId == r.StudentId && j.Status == JobStatus.Pending).SingleAsync()));
        Assert.Equal(2, reminders);                        // WhatsApp + email
        Assert.Equal(2, nextJob.ReminderNumber);

        // Parent submits: the stage moves and the pending reminder is cancelled.
        var token = await f.WithDb(async (db, sp) =>
        {
            var links = sp.GetRequiredService<LinkService>();
            var url = await links.CurrentUrlAsync(db, r.StudentId, LinkPurpose.ParentForm, 7);
            await db.SaveChangesAsync();
            return url.Split('/').Last();
        });
        await f.WithDb(async (db, sp) =>
        {
            await sp.GetRequiredService<WorkflowService>().SubmitParentFormAsync(db, token,
                new ParentFormInput("Neha Gupta", "neha@example.com", "Aarav Gupta", null, "9811111111", "DPS", "10", "Delhi", true));
            return true;
        });

        var (stage, oldJob) = await f.WithDb(async (db, _) => (
            (await db.Students.SingleAsync(s => s.Id == r.StudentId)).Stage,
            await db.Jobs.SingleAsync(j => j.Id == nextJob.Id)));
        Assert.Equal(Stage.AwaitingAppLogin, stage);
        Assert.Equal(JobStatus.Cancelled, oldJob.Status);
    }

    [Fact]
    public async Task Permanent_whatsapp_failure_falls_back_to_sms_and_is_visible()
    {
        await using var f = new EngineFixture();
        await f.SetIstAsync(Ist(10, 10));
        f.Services.GetRequiredService<MockProviderState>().Set(Channel.WhatsApp, FailureMode.Permanent);
        var r = await f.EnrollAsync("pay_fallback");

        await f.RunDispatcherAsync();
        await f.RunDispatcherAsync();

        var msgs = await f.WithDb((db, _) => db.Notifications.Where(n => n.StudentId == r.StudentId && n.Recipient == Recipient.Parent).ToListAsync());
        Assert.Contains(msgs, n => n.Channel == Channel.WhatsApp && n.Status == NotificationStatus.Failed);
        Assert.Contains(msgs, n => n.Channel == Channel.Sms && n.Status == NotificationStatus.Delivered && n.FallbackOfId != null);
    }

    [Fact]
    public async Task Crash_mid_send_is_retried_once_without_a_duplicate()
    {
        await using var f = new EngineFixture();
        await f.SetIstAsync(Ist(10, 10));
        var r = await f.EnrollAsync("pay_crash");

        // Simulate a process that claimed a message and died: Sending with an expired lease.
        var id = await f.WithDb(async (db, sp) =>
        {
            var n = await db.Notifications.FirstAsync(x => x.StudentId == r.StudentId);
            n.Status = NotificationStatus.Sending;
            n.LockedUntil = sp.GetRequiredService<IClock>().UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
            return n.Id;
        });

        await f.RunDispatcherAsync();
        var n = await f.WithDb((db, _) => db.Notifications.Include(x => x.AttemptLog).SingleAsync(x => x.Id == id));
        Assert.Equal(NotificationStatus.Delivered, n.Status);
        Assert.Single(n.AttemptLog);
    }

    [Fact]
    public async Task Session_is_reminded_once_then_marked_missed_and_cro_told_once()
    {
        await using var f = new EngineFixture();
        await f.SetIstAsync(Ist(12, 9));
        var r = await f.EnrollAsync("pay_session");
        var sessionAt = await f.WithDb(async (db, sp) =>
        {
            var s = await db.Students.SingleAsync(x => x.Id == r.StudentId);
            s.Stage = Stage.Active;
            s.ActivatedAt = sp.GetRequiredService<IClock>().UtcNow;
            var w = QuietHoursWindow.Create("Asia/Kolkata", "08:00", "20:00");
            var at = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(Ist(12, 15), DateTimeKind.Unspecified), w.Zone);
            db.Sessions.Add(new Session { StudentId = s.Id, Kind = SessionKind.Mentor, Title = "Check-in", ScheduledAt = at });
            await db.SaveChangesAsync();
            return at;
        });

        Task<int> Evaluate() => f.WithDb((db, sp) => sp.GetRequiredService<EngagementRules>().EvaluateAllAsync(db, CancellationToken.None));
        Task<List<string>> Keys(string template) => f.WithDb((db, _) =>
            db.Notifications.Where(n => n.StudentId == r.StudentId && n.TemplateKey == template).Select(n => n.DedupeKey).ToListAsync());

        await f.SetIstAsync(Ist(12, 12));   // 3 h before: too early
        await Evaluate();
        Assert.Empty(await Keys("session_reminder_parent"));

        await f.SetIstAsync(Ist(12, 13, 30));   // inside the 2 h reminder window
        await Evaluate();
        await Evaluate();
        Assert.Single(await Keys("session_reminder_parent"));

        await f.SetIstAsync(Ist(12, 15, 31));   // past start + 30 min grace, never marked attended
        await Evaluate();
        await Evaluate();
        Assert.Single(await Keys("cro_session_missed"));
        Assert.Single(await Keys("session_missed_parent"));
        var status = await f.WithDb((db, _) => db.Sessions.Where(x => x.StudentId == r.StudentId).Select(x => x.Status).SingleAsync());
        Assert.Equal(SessionStatus.Missed, status);
    }

    [Fact]
    public async Task Attended_session_is_not_marked_missed()
    {
        await using var f = new EngineFixture();
        await f.SetIstAsync(Ist(14, 9));
        var r = await f.EnrollAsync("pay_attended");
        await f.WithDb(async (db, sp) =>
        {
            var s = await db.Students.SingleAsync(x => x.Id == r.StudentId);
            s.Stage = Stage.Active;
            s.ActivatedAt = sp.GetRequiredService<IClock>().UtcNow;
            db.Sessions.Add(new Session { StudentId = s.Id, Kind = SessionKind.Class, Title = "Maths", Status = SessionStatus.Attended,
                ScheduledAt = sp.GetRequiredService<IClock>().UtcNow.AddHours(1) });
            await db.SaveChangesAsync();
            return true;
        });
        await f.SetIstAsync(Ist(14, 12));
        await f.WithDb((db, sp) => sp.GetRequiredService<EngagementRules>().EvaluateAllAsync(db, CancellationToken.None));
        var missed = await f.WithDb((db, _) => db.Notifications.CountAsync(n => n.StudentId == r.StudentId && n.TemplateKey.StartsWith("session_")));
        Assert.Equal(0, missed);
    }
}
