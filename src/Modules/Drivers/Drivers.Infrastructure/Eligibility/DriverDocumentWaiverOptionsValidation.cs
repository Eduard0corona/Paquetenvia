using Drivers.Infrastructure.Documents;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Paqueteria.Application.Security;

namespace Drivers.Infrastructure.Eligibility;

/// <summary>
/// Start validation of <c>Drivers:Eligibility:WaiveDocumentsForBusinessOwnDrivers</c>
/// (DRV-DOC-PILOT-OWN-DRIVERS-2026-12-24, owner answer U1 "Sin documentos en piloto"): in the own-driver pilot the
/// platform neither requires nor records driver documents, so the waiver is refused
/// <list type="bullet">
/// <item>with <c>Drivers:Documents:Enabled</c> (recording documents is the other answer, DRV-DOC-001, and needs a new
/// privacy notice version);</item>
/// <item>on any host that is neither the pilot (<c>PAQUETERIA_DEPLOYMENT_CLASS=PILOT_REAL_PEOPLE</c>) nor synthetic
/// (<c>DEV_SYNTHETIC</c>, or the Development, Testing and DevSynthetic environments); a host without a known
/// environment is treated as real and outside the pilot.</item>
/// </list>
/// EXT-001 has no switch: external offers never apply the waiver (<c>DriverEligibilityPolicy.EvaluateExternal</c>), so
/// no setting can carry it to an EXTERNAL driver. The deployment class is read from the host configuration, which holds
/// the process environment variables; in the pilot <c>PAQUETERIA_</c> is platform-managed by apps.bicep. No failure
/// message carries a configured value.
/// </summary>
internal sealed class DriverDocumentWaiverOptionsValidation(IServiceProvider services) : IValidateOptions<DriversOptions>
{
    public const string SettingName = "Drivers:Eligibility:WaiveDocumentsForBusinessOwnDrivers";

    public ValidateOptionsResult Validate(string? name, DriversOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Eligibility is not { WaiveDocumentsForBusinessOwnDrivers: true })
        {
            return ValidateOptionsResult.Success;
        }

        var failures = new List<string>();
        if (options.Documents is { Enabled: true })
        {
            failures.Add(
                SettingName + " requires Drivers:Documents:Enabled=false: in the own-driver pilot the platform neither " +
                "requires nor records driver documents (DRV-DOC-PILOT-OWN-DRIVERS-2026-12-24).");
        }

        if (!PilotOrSynthetic(services.GetService<IConfiguration>(), services.GetService<IHostEnvironment>()))
        {
            failures.Add(
                SettingName + " is accepted only under PAQUETERIA_DEPLOYMENT_CLASS=PILOT_REAL_PEOPLE (the own-driver " +
                "pilot) or on a synthetic host (DEV_SYNTHETIC, or the Development, Testing or DevSynthetic " +
                "environment) " +
                "(DRV-DOC-PILOT-OWN-DRIVERS-2026-12-24).");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>
    /// PILOT_REAL_PEOPLE and DEV_SYNTHETIC are accepted whatever the environment name; any other declared class is not;
    /// without a class only Development, Testing and DevSynthetic are.
    /// </summary>
    internal static bool PilotOrSynthetic(IConfiguration? configuration, IHostEnvironment? environment)
    {
        var deploymentClass = configuration?[SyntheticEnvironmentPolicy.DeploymentClassVariable];
        if (string.Equals(deploymentClass, DriverDocumentsOptionsValidation.PilotRealPeopleClass, StringComparison.Ordinal) ||
            string.Equals(deploymentClass, SyntheticEnvironmentPolicy.DeploymentClass, StringComparison.Ordinal))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(deploymentClass))
        {
            return false;
        }

        return environment is not null &&
            (environment.IsDevelopment() ||
             environment.IsEnvironment("Testing") ||
             environment.IsEnvironment(SyntheticEnvironmentPolicy.EnvironmentName));
    }
}
