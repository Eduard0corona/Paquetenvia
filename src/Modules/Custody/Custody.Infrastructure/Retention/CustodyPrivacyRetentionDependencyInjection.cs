using Custody.Infrastructure.Persistence;
using Custody.Infrastructure.Proofs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Paqueteria.Application.Privacy.Retention;
using Paqueteria.Infrastructure.Tenancy;

namespace Custody.Infrastructure.Retention;

public static class CustodyPrivacyRetentionDependencyInjection
{
    /// <summary>
    /// RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006 part D): the Worker's <c>custody_proof_objects</c> retention step.
    /// It reuses the Worker's Custody composition (<c>AddCustodyInfrastructure(addValidationWorker: true)</c>): the Custody
    /// context on the <c>paqueteria_worker</c> pool, its Worker tenant transactions, the proof store the validation pass
    /// uses (which never signs a URL in the Worker) and the audit writer; the <c>privacy.retention</c> job of
    /// <c>AddPrivacyRetention</c> runs it. The 7-day quarantine deletion lives in that validation pass, so the step is
    /// refused on any composition without it.
    /// </summary>
    public static IServiceCollection AddCustodyPrivacyRetention(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        if (!services.Any(descriptor =>
                descriptor.ServiceType == typeof(IHostedService) &&
                descriptor.ImplementationType == typeof(ProofValidationWorker)) ||
            !services.Any(descriptor => descriptor.ServiceType == typeof(WorkerTenantTransactionContext<CustodyDbContext>)))
        {
            throw new InvalidOperationException(
                "AddCustodyPrivacyRetention requires AddCustodyInfrastructure(addValidationWorker: true) first.");
        }

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPrivacyRetentionStep, ProofObjectRetentionStep>());
        return services;
    }
}
