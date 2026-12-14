using System.Collections.Concurrent;
using Alcovia.Domain;

namespace Alcovia.Infrastructure.Providers;

public sealed record OutgoingMessage(Guid IdempotencyKey, Channel Channel, string To, string? Subject, string Body);

public enum SendOutcome { Delivered, Accepted, TransientError, PermanentError }

public sealed record ProviderResult(SendOutcome Outcome, string? ProviderMessageId = null, string? ErrorCode = null, string? Error = null)
{
    public bool Ok => Outcome is SendOutcome.Delivered or SendOutcome.Accepted;
}

/// <summary>
/// One per channel. Real implementations (Gupshup/Twilio WhatsApp, MSG91 SMS, SES email) pass the
/// notification id as the provider's idempotency key, so a retry after a crash is dropped by the provider.
/// </summary>
public interface IMessageProvider
{
    Channel Channel { get; }
    Task<ProviderResult> SendAsync(OutgoingMessage message, CancellationToken ct);
}

public enum FailureMode { None, Transient, Permanent }

/// <summary>Demo controls for the mock providers (PUT /api/v1/dev/providers/{channel}/failure-mode).</summary>
public sealed class MockProviderState
{
    private readonly ConcurrentDictionary<Channel, FailureMode> _modes = new();
    private readonly ConcurrentDictionary<Guid, string> _accepted = new();

    public FailureMode Get(Channel c) => _modes.GetValueOrDefault(c, FailureMode.None);
    public void Set(Channel c, FailureMode m) => _modes[c] = m;
    public IReadOnlyDictionary<Channel, FailureMode> All() =>
        Enum.GetValues<Channel>().ToDictionary(c => c, Get);

    internal bool TryGetAccepted(Guid key, out string id) => _accepted.TryGetValue(key, out id!);
    internal void Accept(Guid key, string id) => _accepted.TryAdd(key, id);
}

/// <summary>
/// Pretends to be a provider. Built-in demo addresses:
///   phone numbers starting +91000 -> permanent "invalid number"
///   emails containing "bounce"    -> permanent "hard bounce"
/// Everything that "sends" shows in the admin Outbox with its rendered text.
/// </summary>
public sealed class MockMessageProvider(Channel channel, MockProviderState state) : IMessageProvider
{
    public Channel Channel { get; } = channel;

    public Task<ProviderResult> SendAsync(OutgoingMessage m, CancellationToken ct)
    {
        // Provider-side idempotency: the same key never sends twice.
        if (state.TryGetAccepted(m.IdempotencyKey, out var existing))
            return Task.FromResult(new ProviderResult(SendOutcome.Delivered, existing));

        if (Channel != Channel.Email && m.To.StartsWith("+91000"))
            return Task.FromResult(new ProviderResult(SendOutcome.PermanentError, null, "invalid_number", "Number is not on WhatsApp / not a valid mobile (simulated)."));
        if (Channel == Channel.Email && m.To.Contains("bounce", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(new ProviderResult(SendOutcome.PermanentError, null, "hard_bounce", "Mailbox does not exist (simulated)."));

        switch (state.Get(Channel))
        {
            case FailureMode.Transient:
                return Task.FromResult(new ProviderResult(SendOutcome.TransientError, null, "timeout", "Provider timed out (simulated)."));
            case FailureMode.Permanent:
                return Task.FromResult(new ProviderResult(SendOutcome.PermanentError, null, "rejected", "Provider rejected the message (simulated)."));
        }

        var id = $"mock_{Channel.ToString().ToLowerInvariant()}_{m.IdempotencyKey.ToString("N")[..10]}";
        state.Accept(m.IdempotencyKey, id);
        return Task.FromResult(new ProviderResult(SendOutcome.Delivered, id));
    }
}

/// <summary>A channel with no provider is switched off: the outbox skips it and moves to the next channel.</summary>
public sealed class ProviderRegistry(IEnumerable<IMessageProvider> providers)
{
    private readonly Dictionary<Channel, IMessageProvider> _byChannel = providers.ToDictionary(p => p.Channel);

    public bool IsEnabled(Channel c) => _byChannel.ContainsKey(c);

    public IMessageProvider For(Channel c) =>
        _byChannel.TryGetValue(c, out var p) ? p : throw new InvalidOperationException($"No provider registered for {c}.");

    public IReadOnlyDictionary<Channel, string> Describe() =>
        Enum.GetValues<Channel>().ToDictionary(c => c, c => _byChannel.TryGetValue(c, out var p) ? p.GetType().Name.Replace("Provider", "") : "Off");
}
