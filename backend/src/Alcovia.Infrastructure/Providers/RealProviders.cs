using System.Net;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Alcovia.Domain;
using Microsoft.Extensions.Configuration;

namespace Alcovia.Infrastructure.Providers;

/// <summary>Which provider each channel uses. Real ones switch on when their credentials are configured.</summary>
public sealed record ProviderSettings(string EmailMode, string SmsMode, string WhatsAppMode, SmtpSettings Smtp, TwilioSettings Twilio)
{
    public static ProviderSettings From(IConfiguration config)
    {
        var smtp = new SmtpSettings(
            config["Providers:Smtp:Host"] ?? "smtp.gmail.com",
            int.TryParse(config["Providers:Smtp:Port"], out var port) ? port : 587,
            config["Providers:Smtp:Username"] ?? "",
            config["Providers:Smtp:Password"] ?? "",
            config["Providers:Smtp:From"] is { Length: > 0 } from ? from : config["Providers:Smtp:Username"] ?? "",
            config["Providers:Smtp:FromName"] ?? "Alcovia");
        var twilio = new TwilioSettings(
            config["Providers:Twilio:AccountSid"] ?? "",
            config["Providers:Twilio:AuthToken"] ?? "",
            config["Providers:Twilio:From"] ?? "",
            config["Providers:Twilio:MessagingServiceSid"] ?? "");

        var email = Mode(config["Providers:Email:Mode"], smtp.IsConfigured ? "Smtp" : "Mock");
        var sms = Mode(config["Providers:Sms:Mode"], twilio.IsConfigured ? "Twilio" : "Mock");
        // With real SMS and no real WhatsApp, a mock WhatsApp would "succeed" and real SMS would never go out.
        var whatsApp = Mode(config["Providers:WhatsApp:Mode"], sms == "Twilio" ? "Off" : "Mock");
        return new ProviderSettings(email, sms, whatsApp, smtp, twilio);
    }

    private static string Mode(string? configured, string fallback) =>
        string.IsNullOrWhiteSpace(configured) ? fallback : configured.Trim();
}

public sealed record SmtpSettings(string Host, int Port, string Username, string Password, string From, string FromName)
{
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrWhiteSpace(Password);
}

public sealed record TwilioSettings(string AccountSid, string AuthToken, string From, string MessagingServiceSid)
{
    public bool IsConfigured => !string.IsNullOrWhiteSpace(AccountSid) && !string.IsNullOrWhiteSpace(AuthToken) &&
                                (!string.IsNullOrWhiteSpace(From) || !string.IsNullOrWhiteSpace(MessagingServiceSid));
}

/// <summary>
/// Email over SMTP (Gmail with an app password by default). SMTP has no idempotency key, so a crash between
/// the send and the database write can repeat one email; the lease and attempt log keep that to one retry.
/// Bounces that Gmail reports later by email are not read back; rejections at send time are.
/// </summary>
public sealed class SmtpEmailProvider(SmtpSettings settings) : IMessageProvider
{
    public Channel Channel => Channel.Email;

    public async Task<ProviderResult> SendAsync(OutgoingMessage m, CancellationToken ct)
    {
        using var mail = new MailMessage
        {
            From = new MailAddress(settings.From, settings.FromName),
            Subject = string.IsNullOrWhiteSpace(m.Subject) ? "Alcovia" : m.Subject,
            Body = m.Body,
            IsBodyHtml = false,
            BodyEncoding = Encoding.UTF8,
            SubjectEncoding = Encoding.UTF8
        };
        try
        {
            mail.To.Add(new MailAddress(m.To));
        }
        catch (FormatException)
        {
            return new ProviderResult(SendOutcome.PermanentError, null, "hard_bounce", $"'{m.To}' is not a valid email address.");
        }
        mail.Headers.Add("X-Alcovia-Message-Id", m.IdempotencyKey.ToString());

        using var client = new SmtpClient(settings.Host, settings.Port)
        {
            EnableSsl = true,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            Credentials = new NetworkCredential(settings.Username, settings.Password),
            Timeout = 20_000
        };
        try
        {
            await client.SendMailAsync(mail, ct);
            return new ProviderResult(SendOutcome.Accepted, $"smtp_{m.IdempotencyKey:N}");
        }
        catch (SmtpFailedRecipientException ex) when (ex.StatusCode is SmtpStatusCode.MailboxUnavailable or SmtpStatusCode.MailboxNameNotAllowed or SmtpStatusCode.UserNotLocalTryAlternatePath)
        {
            return new ProviderResult(SendOutcome.PermanentError, null, "hard_bounce", $"Mailbox rejected: {ex.Message}");
        }
        catch (SmtpException ex)
        {
            // Login failures, throttling and outages are not the parent's fault: retry, then fall back.
            return new ProviderResult(SendOutcome.TransientError, null, "provider_unavailable", $"SMTP {ex.StatusCode}: {ex.Message}");
        }
    }
}

/// <summary>
/// SMS through Twilio's REST API. "Accepted" means Twilio queued it; the delivery receipt arrives at
/// POST /api/v1/webhooks/twilio when the API has a public https URL.
/// </summary>
public sealed class TwilioSmsProvider(TwilioSettings settings, HttpClient http, string? statusCallbackUrl) : IMessageProvider
{
    public Channel Channel => Channel.Sms;

    public async Task<ProviderResult> SendAsync(OutgoingMessage m, CancellationToken ct)
    {
        var form = new List<KeyValuePair<string, string>> { new("To", m.To), new("Body", m.Body) };
        form.Add(string.IsNullOrWhiteSpace(settings.MessagingServiceSid)
            ? new("From", settings.From)
            : new("MessagingServiceSid", settings.MessagingServiceSid));
        if (statusCallbackUrl is not null) form.Add(new("StatusCallback", statusCallbackUrl));

        using var req = new HttpRequestMessage(HttpMethod.Post, $"https://api.twilio.com/2010-04-01/Accounts/{settings.AccountSid}/Messages.json")
        {
            Content = new FormUrlEncodedContent(form)
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{settings.AccountSid}:{settings.AuthToken}")));

        using var res = await http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        string? sid = null, message = null;
        int? code = null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.TryGetProperty("sid", out var s)) sid = s.GetString();
            if (root.TryGetProperty("message", out var msg)) message = msg.GetString();
            if (root.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number) code = c.GetInt32();
        }
        catch (JsonException) { message = text.Length > 200 ? text[..200] : text; }

        if (res.IsSuccessStatusCode && sid is not null) return new ProviderResult(SendOutcome.Accepted, sid);
        return Classify((int)res.StatusCode, code, message ?? res.ReasonPhrase ?? "Twilio error");
    }

    /// <summary>Twilio error codes: https://www.twilio.com/docs/api/errors</summary>
    public static ProviderResult Classify(int httpStatus, int? code, string message)
    {
        var detail = code is null ? message : $"Twilio {code}: {message}";
        return code switch
        {
            21211 or 21614 or 21612 => new(SendOutcome.PermanentError, null, "invalid_number", detail),
            21610 => new(SendOutcome.PermanentError, null, "opted_out", detail),
            21608 => new(SendOutcome.PermanentError, null, "unverified_number", detail + " (trial accounts only text verified numbers)"),
            _ when httpStatus == 429 || httpStatus >= 500 || httpStatus == 401 || code == 20003 =>
                new(SendOutcome.TransientError, null, "provider_unavailable", detail),
            _ => new(SendOutcome.PermanentError, null, "rejected", detail)
        };
    }
}

/// <summary>https://www.twilio.com/docs/usage/security#validating-requests</summary>
public static class TwilioSignature
{
    public static bool IsValid(string authToken, string url, IDictionary<string, string> form, string signature)
    {
        if (string.IsNullOrEmpty(authToken) || string.IsNullOrEmpty(signature)) return false;
        var data = new StringBuilder(url);
        foreach (var key in form.Keys.OrderBy(k => k, StringComparer.Ordinal)) data.Append(key).Append(form[key]);
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(authToken));
        var expected = Encoding.UTF8.GetBytes(Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(data.ToString()))));
        return CryptographicOperations.FixedTimeEquals(expected, Encoding.UTF8.GetBytes(signature));
    }
}
