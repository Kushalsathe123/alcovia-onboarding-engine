using System.Security.Cryptography;
using Alcovia.Api.Infrastructure;
using System.Text;
using System.Text.Json;
using Alcovia.Domain;
using Alcovia.Infrastructure.Data;
using Alcovia.Infrastructure.Providers;
using Alcovia.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Alcovia.Api.Controllers;

[ApiController]
[Route("api/v1/webhooks")]
public class WebhooksController(
    AppDbContext db, RazorpayWebhookHandler razorpay, IClock clock, Outbox outbox, SettingsService settings,
    ProviderSettings providerSettings, IConfiguration config) : ApiController
{
    /// <summary>Razorpay payment.captured. Signature first, then idempotent enrollment. Duplicates return 200.</summary>
    [HttpPost("razorpay")]
    public async Task<IActionResult> Razorpay()
    {
        using var reader = new StreamReader(Request.Body, Encoding.UTF8);
        var body = await reader.ReadToEndAsync();
        var signature = Request.Headers["X-Razorpay-Signature"].ToString();
        var result = await razorpay.HandleAsync(db, body, signature);
        return Ok(result);
    }

    public record DeliveryReceipt(string ProviderMessageId, string Status, string? Error);

    /// <summary>Delivery receipts from WhatsApp/SMS/email providers: delivered, failed, bounced.</summary>
    [HttpPost("notifications/{provider}")]
    public async Task<IActionResult> Receipt(string provider, DeliveryReceipt receipt)
    {
        // Real providers sign receipts too; verification would go here per provider.
        var updated = await ApplyReceiptAsync(receipt.ProviderMessageId, receipt.Status.ToLowerInvariant(), receipt.Error);
        return Ok(new { updated });   // 200 even when unknown, so the provider stops retrying
    }

    /// <summary>
    /// Twilio SMS status callback (form-encoded). Verified with X-Twilio-Signature against the public URL
    /// we gave Twilio. undelivered/failed falls back to the next channel, or shows in Needs attention.
    /// </summary>
    [HttpPost("twilio")]
    [Consumes("application/x-www-form-urlencoded")]
    public async Task<IActionResult> Twilio()
    {
        var form = await Request.ReadFormAsync();
        var url = $"{(config["App:ApiBaseUrl"] ?? "").TrimEnd('/')}/api/v1/webhooks/twilio";
        if (!TwilioSignature.IsValid(providerSettings.Twilio.AuthToken, url,
                form.ToDictionary(kv => kv.Key, kv => kv.Value.ToString()), Request.Headers["X-Twilio-Signature"].ToString()))
            throw new AppException(401, "Invalid signature");

        var sid = form["MessageSid"].ToString();
        var status = form["MessageStatus"].ToString().ToLowerInvariant();
        var errorCode = form["ErrorCode"].ToString();
        var mapped = status switch { "delivered" => "delivered", "undelivered" or "failed" => "failed", _ => null };
        if (mapped is null || string.IsNullOrEmpty(sid)) return Ok(new { ignored = true });   // queued/sent: nothing to record
        var updated = await ApplyReceiptAsync(sid, mapped, mapped == "failed" ? $"Twilio {status}{(errorCode.Length > 0 ? $" (error {errorCode})" : "")}" : null);
        return Ok(new { updated });
    }

    private async Task<bool> ApplyReceiptAsync(string providerMessageId, string status, string? error)
    {
        var n = await db.Notifications.FirstOrDefaultAsync(x => x.ProviderMessageId == providerMessageId);
        if (n is null) return false;
        var student = await db.Students.Include(s => s.Parent).Include(s => s.Cro).FirstAsync(s => s.Id == n.StudentId);

        var now = clock.UtcNow;
        switch (status)
        {
            case "delivered":
                if (n.Status is NotificationStatus.Sent) { n.Status = NotificationStatus.Delivered; n.DeliveredAt = now; }
                break;
            case "failed":
            case "bounced":
                if (n.Status is not (NotificationStatus.Sent or NotificationStatus.Delivered)) break;   // already handled
                n.LastError = error ?? $"Provider reported {status}";
                if (status == "bounced" && n.Recipient == Recipient.Parent && student.Parent is { } p)
                    p.EmailStatus = ContactStatus.Bounced;
                var (cfg, _) = await settings.GetAsync(db);
                var fallback = await outbox.CreateFallbackAsync(db, n, student, cfg);
                n.Status = fallback is null ? NotificationStatus.Dead : NotificationStatus.Failed;
                if (fallback is null) n.LastError += " No other channel left.";
                break;
        }
        db.NotificationAttempts.Add(new NotificationAttempt
        {
            NotificationId = n.Id, AttemptNo = n.Attempts, At = now, Outcome = $"receipt_{status}", ErrorMessage = error
        });
        await db.SaveChangesAsync();
        return true;
    }
}

public sealed class RazorpayWebhookHandler(IConfiguration config, EnrollmentService enrollment)
{
    public async Task<object> HandleAsync(AppDbContext db, string body, string signature)
    {
        if (!Verify(body, signature)) throw new AppException(401, "Invalid signature");

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var evt = root.GetProperty("event").GetString();
        if (evt != "payment.captured") return new { ignored = true, reason = $"event {evt} not handled" };

        var payment = root.GetProperty("payload").GetProperty("payment").GetProperty("entity");
        var paymentId = payment.GetProperty("id").GetString()!;
        // Checkout puts our enrollment fields in payment notes.
        var notes = payment.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.Object ? n : default;
        string? Note(string key) => notes.ValueKind == JsonValueKind.Object && notes.TryGetProperty(key, out var v) ? v.GetString() : null;

        var input = new EnrollInput(
            StudentName: Note("student_name") ?? "",
            ParentName: Note("parent_name") ?? "",
            ParentPhone: Note("parent_phone") ?? "",
            ParentEmail: Note("parent_email") ?? (payment.TryGetProperty("email", out var e) ? e.GetString() ?? "" : ""),
            StudentPhone: Note("student_phone"));

        var result = await enrollment.EnrollAsync(db, TriggerSource.Razorpay, paymentId, input, body, "razorpay");
        return new { result.StudentId, result.Created, result.Duplicate, result.Message };
    }

    public string Sign(string body)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(config["Razorpay:WebhookSecret"]!));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
    }

    private bool Verify(string body, string signature)
    {
        if (string.IsNullOrWhiteSpace(signature)) return false;
        var expected = Encoding.UTF8.GetBytes(Sign(body));
        var actual = Encoding.UTF8.GetBytes(signature.Trim().ToLowerInvariant());
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }
}
