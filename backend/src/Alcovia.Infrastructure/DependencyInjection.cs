using Alcovia.Domain;
using Alcovia.Infrastructure.Data;
using Alcovia.Infrastructure.Providers;
using Alcovia.Infrastructure.Services;
using Alcovia.Infrastructure.Workers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Alcovia.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddAlcoviaEngine(this IServiceCollection services, IConfiguration config, bool runWorkers = true)
    {
        services.AddAppDatabase(config);

        services.AddSingleton<SimulatedClock>();
        services.AddSingleton<IClock>(sp => sp.GetRequiredService<SimulatedClock>());
        services.AddSingleton<WorkerSignal>();
        services.AddSingleton(new AppUrls(
            config["App:WebBaseUrl"] ?? "http://localhost:5173",
            config["App:ApiBaseUrl"] ?? "http://localhost:5080"));

        services.AddScoped<SettingsService>();
        services.AddScoped<Outbox>();
        services.AddScoped<LinkService>();
        services.AddScoped<PipelineService>();
        services.AddScoped<EnrollmentService>();
        services.AddScoped<WorkflowService>();
        services.AddScoped<AdminOpsService>();
        services.AddScoped<JobHandler>();
        services.AddScoped<EngagementRules>();

        // Each channel is Mock (default), a real provider when its credentials are set, or Off.
        var providerSettings = ProviderSettings.From(config);
        services.AddSingleton(providerSettings);
        services.AddSingleton<MockProviderState>();
        services.AddHttpClient("twilio", c => c.Timeout = TimeSpan.FromSeconds(20));
        AddProvider(services, Channel.Email, providerSettings.EmailMode, "Smtp",
            _ => new SmtpEmailProvider(providerSettings.Smtp));
        AddProvider(services, Channel.Sms, providerSettings.SmsMode, "Twilio",
            sp => new TwilioSmsProvider(providerSettings.Twilio, sp.GetRequiredService<IHttpClientFactory>().CreateClient("twilio"),
                TwilioCallbackUrl(config["App:ApiBaseUrl"])));
        AddProvider(services, Channel.WhatsApp, providerSettings.WhatsAppMode, null, null);
        services.AddSingleton<ProviderRegistry>();

        services.AddSingleton<Scheduler>();
        services.AddSingleton<Dispatcher>();
        services.AddSingleton<EngagementMonitor>();
        if (runWorkers)
        {
            services.AddHostedService(sp => sp.GetRequiredService<Scheduler>());
            services.AddHostedService(sp => sp.GetRequiredService<Dispatcher>());
            services.AddHostedService(sp => sp.GetRequiredService<EngagementMonitor>());
        }
        return services;
    }

    private static void AddProvider(IServiceCollection services, Channel channel, string mode, string? realName, Func<IServiceProvider, IMessageProvider>? real)
    {
        if (mode.Equals("Off", StringComparison.OrdinalIgnoreCase)) return;
        if (mode.Equals("Mock", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<IMessageProvider>(sp => new MockMessageProvider(channel, sp.GetRequiredService<MockProviderState>()));
            return;
        }
        if (real is null || !mode.Equals(realName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Providers:{channel}:Mode '{mode}' is not supported. Use Mock, Off{(realName is null ? "" : $" or {realName}")}.");
        services.AddSingleton(real);
    }

    /// <summary>Twilio can only post receipts to a public https URL.</summary>
    private static string? TwilioCallbackUrl(string? apiBaseUrl) =>
        apiBaseUrl is { } u && u.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !u.Contains("localhost")
            ? $"{u.TrimEnd('/')}/api/v1/webhooks/twilio"
            : null;
}
