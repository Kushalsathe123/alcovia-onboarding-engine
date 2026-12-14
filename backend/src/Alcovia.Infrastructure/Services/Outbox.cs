using Alcovia.Domain;
using Alcovia.Infrastructure.Data;
using Alcovia.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;

namespace Alcovia.Infrastructure.Services;

public sealed record OutboxRequest(
    Student Student,
    Recipient Recipient,
    string TemplateKey,
    string DedupeBase,
    EngineSettings Settings,
    IReadOnlyDictionary<string, string>? Model = null,
    bool AlsoEmail = false,
    bool IsOverride = false);

/// <summary>
/// Writes messages to the notifications table (the transactional outbox). Nothing is sent here: the
/// caller's SaveChanges commits the messages together with the state change that caused them, and the
/// Dispatcher sends them later. A deterministic DedupeKey + UNIQUE index means a message can't be queued twice.
/// </summary>
public sealed class Outbox(IClock clock, ProviderRegistry providers)
{
    public async Task<List<Notification>> EnqueueAsync(AppDbContext db, OutboxRequest r)
    {
        var template = await db.MessageTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.Key == r.TemplateKey)
                       ?? throw new InvalidOperationException($"Message template '{r.TemplateKey}' is missing.");

        var model = BaseModel(r.Student);
        if (r.Model is not null) foreach (var (k, v) in r.Model) model[k] = v;

        var subject = template.Subject is null ? null : TemplateRenderer.Render(template.Subject, model);
        var body = TemplateRenderer.Render(template.Body, model);
        var now = clock.UtcNow;
        var window = r.Settings.Window();

        var channels = PickChannels(r.Student, r.Recipient, r.Settings, r.AlsoEmail);
        var created = new List<Notification>();

        if (channels.Count == 0)
        {
            // Nothing fails silently: no usable contact still produces a visible, dead message.
            var key = DedupeKey(r.DedupeBase, r.Recipient, null);
            if (await ExistsAsync(db, key)) return created;
            var dead = new Notification
            {
                StudentId = r.Student.Id, Recipient = r.Recipient, Channel = DefaultChannel(r.Recipient, r.Settings),
                ToAddress = "", TemplateKey = r.TemplateKey, Subject = subject, Body = body,
                DedupeBase = r.DedupeBase, DedupeKey = key, Status = NotificationStatus.Dead,
                LastError = $"No valid {r.Recipient.ToString().ToLowerInvariant()} contact on file.",
                CreatedAt = now, NextAttemptAt = now, IsOverride = r.IsOverride
            };
            db.Notifications.Add(dead);
            created.Add(dead);
            return created;
        }

        foreach (var channel in channels)
        {
            var key = DedupeKey(r.DedupeBase, r.Recipient, channel);
            if (await ExistsAsync(db, key)) continue;
            var n = new Notification
            {
                StudentId = r.Student.Id,
                Recipient = r.Recipient,
                Channel = channel,
                ToAddress = Address(r.Student, r.Recipient, channel),
                TemplateKey = r.TemplateKey,
                Subject = subject,
                Body = body,
                DedupeBase = r.DedupeBase,
                DedupeKey = key,
                Status = NotificationStatus.Queued,
                CreatedAt = now,
                NextAttemptAt = window.Defer(now, r.Settings.DeferredJitterMinutes, key),
                IsOverride = r.IsOverride
            };
            db.Notifications.Add(n);
            created.Add(n);
        }
        return created;
    }

    /// <summary>Queues the same message on the next channel in the configured order, or returns null if none is left.</summary>
    public async Task<Notification?> CreateFallbackAsync(AppDbContext db, Notification failed, Student student, EngineSettings cfg)
    {
        var order = failed.Recipient switch
        {
            Recipient.Parent => cfg.ParentChannelOrder,
            Recipient.Student => cfg.StudentChannelOrder,
            _ => new List<Channel>()
        };
        var idx = order.IndexOf(failed.Channel);
        foreach (var channel in order.Skip(idx + 1))
        {
            if (!Usable(student, failed.Recipient, channel)) continue;
            var key = DedupeKey(failed.DedupeBase, failed.Recipient, channel);
            if (await ExistsAsync(db, key)) continue;   // e.g. email already went out alongside WhatsApp
            var now = clock.UtcNow;
            var n = new Notification
            {
                StudentId = failed.StudentId,
                Recipient = failed.Recipient,
                Channel = channel,
                ToAddress = Address(student, failed.Recipient, channel),
                TemplateKey = failed.TemplateKey,
                Subject = failed.Subject,
                Body = failed.Body,
                DedupeBase = failed.DedupeBase,
                DedupeKey = key,
                Status = NotificationStatus.Queued,
                CreatedAt = now,
                NextAttemptAt = cfg.Window().Defer(now, cfg.DeferredJitterMinutes, key),
                FallbackOfId = failed.Id,
                IsOverride = failed.IsOverride
            };
            db.Notifications.Add(n);
            return n;
        }
        return null;
    }

    public static Dictionary<string, string> BaseModel(Student s) => new()
    {
        ["student_name"] = s.Name,
        ["student_first_name"] = s.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? s.Name,
        ["parent_name"] = s.Parent?.Name ?? "Parent",
        ["parent_phone"] = s.Parent?.Phone ?? "",
        ["parent_email"] = s.Parent?.Email ?? "",
        ["cro_name"] = s.Cro?.Name ?? "your Alcovia counsellor",
        ["stage"] = StageRules.Describe(s.Stage)
    };

    private List<Channel> PickChannels(Student s, Recipient r, EngineSettings cfg, bool alsoEmail)
    {
        switch (r)
        {
            case Recipient.Parent:
            {
                var usable = cfg.ParentChannelOrder.Where(c => Usable(s, r, c)).ToList();
                if (usable.Count == 0) return usable;
                var list = new List<Channel> { usable[0] };
                if (alsoEmail && usable[0] != Channel.Email && Usable(s, r, Channel.Email)) list.Add(Channel.Email);
                return list;
            }
            case Recipient.Student:
                return cfg.StudentChannelOrder.Where(c => Usable(s, r, c)).Take(1).ToList();
            case Recipient.Cro:
                return Usable(s, r, Channel.Email) ? new List<Channel> { Channel.Email } : new List<Channel>();
            default:
                return new List<Channel>();
        }
    }

    private bool Usable(Student s, Recipient r, Channel c) => providers.IsEnabled(c) && r switch
    {
        Recipient.Parent when s.Parent is null => false,
        Recipient.Parent => c == Channel.Email
            ? s.Parent.EmailStatus == ContactStatus.Ok && !string.IsNullOrWhiteSpace(s.Parent.Email)
            : s.Parent.PhoneStatus == ContactStatus.Ok && !string.IsNullOrWhiteSpace(s.Parent.Phone),
        Recipient.Student => c != Channel.Email && !string.IsNullOrWhiteSpace(s.Phone),
        Recipient.Cro => c == Channel.Email && !string.IsNullOrWhiteSpace(s.Cro?.Email),
        _ => false
    };

    private static string Address(Student s, Recipient r, Channel c) => r switch
    {
        Recipient.Parent => c == Channel.Email ? s.Parent!.Email : s.Parent!.Phone,
        Recipient.Student => s.Phone ?? "",
        Recipient.Cro => s.Cro?.Email ?? "",
        _ => ""
    };

    private Channel DefaultChannel(Recipient r, EngineSettings cfg) => r switch
    {
        Recipient.Parent => cfg.ParentChannelOrder.Where(providers.IsEnabled).DefaultIfEmpty(cfg.ParentChannelOrder.FirstOrDefault()).First(),
        Recipient.Student => cfg.StudentChannelOrder.Where(providers.IsEnabled).DefaultIfEmpty(cfg.StudentChannelOrder.FirstOrDefault()).First(),
        _ => Channel.Email
    };

    public static string DedupeKey(string dedupeBase, Recipient r, Channel? c) =>
        $"{dedupeBase}:{r}:{(c?.ToString() ?? "none")}".ToLowerInvariant();

    private static async Task<bool> ExistsAsync(AppDbContext db, string key) =>
        db.Notifications.Local.Any(n => n.DedupeKey == key) || await db.Notifications.AnyAsync(n => n.DedupeKey == key);
}
