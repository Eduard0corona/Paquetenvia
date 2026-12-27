using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orders.Infrastructure.Persistence;
using Paqueteria.Application.Auditing;
using Paqueteria.Application.Privacy.Retention;
using Paqueteria.Infrastructure.Auditing;
using Paqueteria.Infrastructure.Tenancy;

namespace Orders.Infrastructure.Retention;

public static class OrdersPrivacyRetentionDependencyInjection
{
    /// <summary>
    /// ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 (AI-08 OPS-006 part H): the Worker's <c>orders_transition_reasons</c>
    /// retention step. It reuses the Worker's Orders composition (<c>AddOrdersAutoClose</c>): the Orders context on the
    /// <c>paqueteria_worker</c> pool and its Worker tenant transactions, so the Worker keeps one Orders context
    /// registration; it is refused on any composition without it. It never reads a reason and registers no protector;
    /// the <c>privacy.retention</c> job of <c>AddPrivacyRetention</c> runs it.
    /// </summary>
    public static IServiceCollection AddOrdersPrivacyRetention(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        if (!services.Any(descriptor =>
                descriptor.ServiceType == typeof(WorkerTenantTransactionContext<OrdersDbContext>)))
        {
            throw new InvalidOperationException("AddOrdersPrivacyRetention requires AddOrdersAutoClose first.");
        }

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IAuditPayloadRedactor, AuditPayloadRedactor>();
        services.TryAddScoped<IAppendOnlyAuditWriter, PostgreSqlAppendOnlyAuditWriter>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IPrivacyRetentionStep, OrderTransitionReasonRetentionStep>());
        return services;
    }
}
