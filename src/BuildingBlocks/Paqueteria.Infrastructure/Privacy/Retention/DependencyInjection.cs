using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Paqueteria.Application.Privacy.Retention;
using Paqueteria.Application.Scheduling;
using Paqueteria.Infrastructure.Database.Pooling;
using Paqueteria.Infrastructure.Scheduling;

namespace Paqueteria.Infrastructure.Privacy.Retention;

public static class DependencyInjection
{
    /// <summary>
    /// RETENTION-DELETIONS-2026-12-26 Worker composition (AI-08 OPS-006): the <c>privacy.retention</c> job behind
    /// <see cref="IJobScheduler"/>, its organization discovery and its readiness check. Each module adds its own
    /// <see cref="IPrivacyRetentionStep"/>. The job stays idle unless <c>PrivacyRetention:Enabled</c>, and it only counts
    /// while <c>PrivacyRetention:DryRun</c> is on (the default).
    /// </summary>
    public static IServiceCollection AddPrivacyRetention(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<PrivacyRetentionOptions>()
            .Bind(configuration.GetSection(PrivacyRetentionOptions.SectionName))
            .Validate(PrivacyRetentionOptions.IsValid, "PrivacyRetention contains an invalid bounded option.")
            .Validate(options => !options.Enabled ||
                    !string.IsNullOrWhiteSpace(configuration.GetConnectionString(
                        PrivacyRetentionOptions.WorkerConnectionStringName)),
                "PrivacyRetention:Enabled requires ConnectionStrings:PaqueteriaWorker.")
            .ValidateOnStart();

        // SCL-007: the Worker's one paqueteria_worker pool, shared with every other Worker module.
        services.AddRuntimeDataSource(configuration, RuntimeDatabaseRole.Worker);
        services.TryAddSingleton<PrivacyRetentionWorkerDataSource>();
        services.AddSingleton<IPrivacyRetentionOrganizationDiscovery>(serviceProvider =>
        {
            var worker = serviceProvider.GetRequiredService<PrivacyRetentionWorkerDataSource>();
            return new PostgreSqlPrivacyRetentionOrganizationDiscovery(() => worker.DataSource);
        });
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(serviceProvider => new PrivacyRetentionCycle(
            serviceProvider.GetRequiredService<IPrivacyRetentionOrganizationDiscovery>(),
            serviceProvider.GetServices<IPrivacyRetentionStep>(),
            serviceProvider.GetRequiredService<TimeProvider>()));
        services.AddSingleton<PrivacyRetentionTelemetry>();
        services.AddSingleton<PrivacyRetentionJob>();
        services.TryAddSingleton<IJobScheduler, PeriodicJobScheduler>();
        services.AddHostedService<PrivacyRetentionHostedService>();
        services.AddHealthChecks().AddCheck<PrivacyRetentionHealthCheck>(
            "privacy_retention",
            tags: ["ready"]);
        return services;
    }
}
