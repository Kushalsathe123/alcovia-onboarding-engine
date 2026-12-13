using System.Security.Cryptography;
using Alcovia.Api.Infrastructure;
using System.Text;
using System.Text.Json;
using Alcovia.Domain;
using Alcovia.Infrastructure.Data;
using Alcovia.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Alcovia.Api.Controllers;

[ApiController]
[Route("api/v1/webhooks")]
public class WebhooksController(AppDbContext db, RazorpayWebhookHandler razorpay, IClock clock) : ApiController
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
        var n = await db.Notifications.Include(x => x.Student).ThenInclude(s => s!.Parent)
                    .FirstOrDefaultAsync(x => x.ProviderMessageId == receipt.ProviderMessageId);
        if (n is null) return Ok(new { ignored = true });   // 200 so the provider stops retrying

        var now = clock.UtcNow;
        switch (receipt.Status.ToLowerInvariant())
        {
            case "delivered":
                if (n.Status is NotificationStatus.Sent) { n.Status = NotificationStatus.Delivered; n.DeliveredAt = now; }
                break;
            case "failed":
            case "bounced":
                n.Status = NotificationStatus.Dead;
                n.LastError = receipt.Error ?? $"Provider reported {receipt.Status}";
                if (receipt.Status.Equals("bounced", StringComparison.OrdinalIgnoreCase) && n.Recipient == Recipient.Parent && n.Student?.Parent is { } p)
                    p.EmailStatus = ContactStatus.Bounced;
                break;
        }
        db.NotificationAttempts.Add(new NotificationAttempt
        {
            NotificationId = n.Id, AttemptNo = n.Attempts, At = now, Outcome = $"receipt_{receipt.Status.ToLowerInvariant()}",
            ErrorMessage = receipt.Error
        });
        await db.SaveChangesAsync();
        return Ok(new { updated = true });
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
