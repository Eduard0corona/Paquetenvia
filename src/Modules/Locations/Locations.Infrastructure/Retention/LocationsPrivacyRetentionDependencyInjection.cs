using Locations.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Paqueteria.Application.Auditing;
using Paqueteria.Application.Privacy.Retention;
using Paqueteria.Infrastructure.Auditing;
using Paqueteria.Infrastructure.Database.Pooling;
using Paqueteria.Infrastructure.Tenancy;

namespace Locations.Infrastructure.Retention;

public static class LocationsPrivacyRetentionDependencyInjection
{
    /// <summary>
    /// RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006 part C): the Worker's <c>locations_contacts</c> retention step, on the
    /// Worker's own <c>paqueteria_worker</c> pool and tenant transactions. It never reads a contact value and registers
    /// no PII key, sealer, service or endpoint of the Locations module; the <c>privacy.retention</c> job of
    /// <c>AddPrivacyRetention</c> runs it. The Locations model maps PostGIS columns, so the Worker pool and the context
    /// both carry the NetTopologySuite types.
    /// </summary>
    public static IServiceCollection AddLocationsPrivacyRetention(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // SCL-007: the Worker's one paqueteria_worker pool, shared with every other Worker module; PostGIS types on it.
        services.AddRuntimeDataSource(configuration, RuntimeDatabaseRole.Worker);
        services.AddRuntimeDataSourcePlugin(
            RuntimeDatabaseRole.Worker,
            RuntimeDataSourcePlugin.NetTopologySuite,
            static builder => builder.UseNetTopologySuite());
        services.TryAddSingleton<LocationsWorkerDataSource>();
        services.TryAddScoped<TenantDatabaseExecutionState>();
        services.TryAddScoped<TenantTransactionGuardInterceptor>();
        services.TryAddScoped<TenantSaveChangesGuardInterceptor>();
        services.AddDbContext<LocationsDbContext>((serviceProvider, options) =>
        {
            options.UseNpgsql(
                    serviceProvider.GetRequiredService<LocationsWorkerDataSource>().DataSource,
                    postgres =>
                    {
                        postgres.UseNetTopologySuite();
                        postgres.EnableRetryOnFailure();
                    })
                .AddInterceptors(
                    serviceProvider.GetRequiredService<TenantTransactionGuardInterceptor>(),
                    serviceProvider.GetRequiredService<TenantSaveChangesGuardInterceptor>());
        });
        services.TryAddScoped<WorkerTenantTransactionContext<LocationsDbContext>>();
        services.TryAddScoped<ITenantTransactionRunner<LocationsDbContext>>(serviceProvider =>
            serviceProvider.GetRequiredService<WorkerTenantTransactionContext<LocationsDbContext>>());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IAuditPayloadRedactor, AuditPayloadRedactor>();
        services.TryAddScoped<IAppendOnlyAuditWriter, PostgreSqlAppendOnlyAuditWriter>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IPrivacyRetentionStep, LocationContactRetentionStep>());
        return services;
    }
}
