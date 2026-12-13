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

        // Swap these for real providers; nothing else changes.
        services.AddSingleton<MockProviderState>();
        foreach (var channel in Enum.GetValues<Channel>())
        {
            var c = channel;
            services.AddSingleton<IMessageProvider>(sp => new MockMessageProvider(c, sp.GetRequiredService<MockProviderState>()));
        }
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
}
