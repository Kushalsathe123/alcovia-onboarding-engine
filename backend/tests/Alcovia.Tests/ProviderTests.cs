using System.Net;
using System.Text;
using Alcovia.Domain;
using Alcovia.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Alcovia.Tests;

public class ProviderTests
{
    private static ProviderSettings Settings(Dictionary<string, string?> values) =>
        ProviderSettings.From(new ConfigurationBuilder().AddInMemoryCollection(values).Build());

    private static readonly Dictionary<string, string?> TwilioConfig = new()
    {
        ["Providers:Twilio:AccountSid"] = "AC_test",
        ["Providers:Twilio:AuthToken"] = "token",
        ["Providers:Twilio:From"] = "+15005550006"
    };

    [Fact]
    public void Nothing_configured_means_every_channel_is_mocked()
    {
        var s = Settings(new());
        Assert.Equal(("Mock", "Mock", "Mock"), (s.EmailMode, s.SmsMode, s.WhatsAppMode));
    }

    [Fact]
    public void Credentials_switch_on_real_providers_and_whatsapp_goes_off_behind_real_sms()
    {
        var s = Settings(new(TwilioConfig)
        {
            ["Providers:Smtp:Username"] = "me@gmail.com",
            ["Providers:Smtp:Password"] = "app-password"
        });
        Assert.Equal(("Smtp", "Twilio", "Off"), (s.EmailMode, s.SmsMode, s.WhatsAppMode));
        Assert.Equal("me@gmail.com", s.Smtp.From);
    }

    [Fact]
    public async Task With_whatsapp_off_the_parent_gets_real_sms_and_email()
    {
        var config = new Dictionary<string, string?>(TwilioConfig) { ["Providers:Sms:Mode"] = "Mock" };
        config["Providers:WhatsApp:Mode"] = "Off";
        await using var f = new EngineFixture(config);
        var r = await f.EnrollAsync("pay_off");
        var channels = await f.WithDb((db, _) => db.Notifications
            .Where(n => n.StudentId == r.StudentId && n.TemplateKey == "parent_form_link")
            .Select(n => n.Channel).ToListAsync());
        Assert.Equal(new[] { Channel.Email, Channel.Sms }, channels.OrderBy(c => c.ToString()).ToArray());
    }

    private sealed class FakeHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Request;
        public string? Form;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request;
            Form = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static readonly TwilioSettings Twilio = new("AC_test", "token", "+15005550006", "");

    [Fact]
    public async Task Twilio_accepted_message_returns_its_sid_and_sends_the_right_request()
    {
        var h = new FakeHandler(HttpStatusCode.Created, """{"sid":"SM123","status":"queued"}""");
        var p = new TwilioSmsProvider(Twilio, new HttpClient(h), "https://api.example.com/api/v1/webhooks/twilio");
        var r = await p.SendAsync(new OutgoingMessage(Guid.NewGuid(), Channel.Sms, "+919876543210", null, "Hello"), default);

        Assert.Equal(SendOutcome.Accepted, r.Outcome);
        Assert.Equal("SM123", r.ProviderMessageId);
        Assert.Equal("https://api.twilio.com/2010-04-01/Accounts/AC_test/Messages.json", h.Request!.RequestUri!.ToString());
        Assert.Equal("Basic", h.Request.Headers.Authorization!.Scheme);
        Assert.Contains("To=%2B919876543210", h.Form);
        Assert.Contains("From=%2B15005550006", h.Form);
        Assert.Contains("StatusCallback=", h.Form);
    }

    [Theory]
    [InlineData(400, 21211, SendOutcome.PermanentError, "invalid_number")]
    [InlineData(400, 21608, SendOutcome.PermanentError, "unverified_number")]
    [InlineData(400, 21610, SendOutcome.PermanentError, "opted_out")]
    [InlineData(401, 20003, SendOutcome.TransientError, "provider_unavailable")]
    [InlineData(503, 0, SendOutcome.TransientError, "provider_unavailable")]
    [InlineData(429, 20429, SendOutcome.TransientError, "provider_unavailable")]
    public async Task Twilio_errors_are_classified(int status, int code, SendOutcome outcome, string errorCode)
    {
        var body = code == 0 ? "Service Unavailable" : $$"""{"code":{{code}},"message":"nope","status":{{status}}}""";
        var p = new TwilioSmsProvider(Twilio, new HttpClient(new FakeHandler((HttpStatusCode)status, body)), null);
        var r = await p.SendAsync(new OutgoingMessage(Guid.NewGuid(), Channel.Sms, "+919876543210", null, "Hi"), default);
        Assert.Equal(outcome, r.Outcome);
        Assert.Equal(errorCode, r.ErrorCode);
    }

    [Fact]
    public void Twilio_signature_matches_an_independently_computed_value()
    {
        var form = new Dictionary<string, string>
        {
            ["MessageSid"] = "SM123", ["MessageStatus"] = "undelivered", ["ErrorCode"] = "30003", ["AccountSid"] = "AC1"
        };
        const string url = "https://api.example.com/api/v1/webhooks/twilio";
        // Computed separately with Python's hmac/hashlib (HMAC-SHA1 of url + sorted key/value pairs, base64).
        Assert.True(TwilioSignature.IsValid("test-token", url, form, "VSOLxqBc99KP9ncC3i7EjXAJAMY="));
        Assert.False(TwilioSignature.IsValid("wrong-token", url, form, "VSOLxqBc99KP9ncC3i7EjXAJAMY="));
        form["MessageStatus"] = "delivered";
        Assert.False(TwilioSignature.IsValid("test-token", url, form, "VSOLxqBc99KP9ncC3i7EjXAJAMY="));
    }

    [Fact]
    public async Task Smtp_rejects_a_malformed_address_as_a_bounce_without_connecting()
    {
        var p = new SmtpEmailProvider(new SmtpSettings("smtp.invalid", 587, "u", "p", "from@example.com", "Alcovia"));
        var r = await p.SendAsync(new OutgoingMessage(Guid.NewGuid(), Channel.Email, "not-an-email", "S", "B"), default);
        Assert.Equal(SendOutcome.PermanentError, r.Outcome);
        Assert.Equal("hard_bounce", r.ErrorCode);
    }
}
