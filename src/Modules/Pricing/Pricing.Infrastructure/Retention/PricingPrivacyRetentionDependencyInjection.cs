using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Paqueteria.Application.Privacy.Retention;
using Paqueteria.Infrastructure.Database.Pooling;
using Paqueteria.Infrastructure.Tenancy;
using Pricing.Infrastructure.Persistence;

namespace Pricing.Infrastructure.Retention;

public static class PricingPrivacyRetentionDependencyInjection
{
    /// <summary>
    /// RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006 part C): the Worker's <c>pricing_quote_fingerprints</c> retention
    /// step, on the Worker's own <c>paqueteria_worker</c> pool and tenant transactions. It registers no quote service or
    /// endpoint of the Pricing module and writes no audit row; the <c>privacy.retention</c> job of
    /// <c>AddPrivacyRetention</c> runs it.
    /// </summary>
    public static IServiceCollection AddPricingPrivacyRetention(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // SCL-007: the Worker's one paqueteria_worker pool, shared with every other Worker module.
        services.AddRuntimeDataSource(configuration, RuntimeDatabaseRole.Worker);
        services.TryAddSingleton<PricingWorkerDataSource>();
        services.TryAddScoped<TenantDatabaseExecutionState>();
        services.TryAddScoped<TenantTransactionGuardInterceptor>();
        services.TryAddScoped<TenantSaveChangesGuardInterceptor>();
        services.AddDbContext<PricingDbContext>((serviceProvider, options) =>
        {
            options.UseNpgsql(
                    serviceProvider.GetRequiredService<PricingWorkerDataSource>().DataSource,
                    postgres => postgres.EnableRetryOnFailure())
                .AddInterceptors(
                    serviceProvider.GetRequiredService<TenantTransactionGuardInterceptor>(),
                    serviceProvider.GetRequiredService<TenantSaveChangesGuardInterceptor>());
        });
        services.TryAddScoped<WorkerTenantTransactionContext<PricingDbContext>>();
        services.TryAddScoped<ITenantTransactionRunner<PricingDbContext>>(serviceProvider =>
            serviceProvider.GetRequiredService<WorkerTenantTransactionContext<PricingDbContext>>());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IPrivacyRetentionStep, QuoteFingerprintRetentionStep>());
        return services;
    }
}
