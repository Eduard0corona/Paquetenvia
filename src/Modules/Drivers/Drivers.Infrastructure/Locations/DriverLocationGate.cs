using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Paqueteria.Infrastructure.Security;

namespace Drivers.Infrastructure.Locations;

/// <summary>
/// PRIVACY-NOTICE-VERSION-GUARD-2026-12-25 (AI-24 <c>privacy_notice_coverage.features.driver_location</c>): the privacy
/// notice of GATE-007-PRIVACY-NOTICE-2026-12-11 keeps driver location (DRV-003) off. The location lane runs only with
/// <c>Drivers:Provider=PostgreSql</c> and, where people are real (<see cref="PrivacyNoticeCoverage.PeopleAreReal"/>),
/// only while <c>Drivers:LocationTelemetry:Gate007DecisionId</c> names the GATE-007 row of a privacy-notice version that
/// covers driver location. Otherwise the endpoint takes the existing Disabled path (503, nothing read or written, no log).
/// Development, Testing and DEV_SYNTHETIC need no id.
/// </summary>
public static class DriverLocationGate
{
    public const string SettingName = "Drivers:LocationTelemetry:Gate007DecisionId";

    public static bool IsOpen(DriversOptions options, IHostEnvironment? environment)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.Provider == DriversProviderKind.PostgreSql &&
            (!PrivacyNoticeCoverage.PeopleAreReal(environment) ||
             PrivacyNoticeCoverage.Covers(options.LocationTelemetry?.Gate007DecisionId));
    }
}

/// <summary>
/// Start validation of <see cref="DriverLocationGate.SettingName"/>: empty, or a GATE-007 id that is not a row that leaves
/// driver location out, on every host. No failure message carries a configured value.
/// </summary>
internal sealed class DriverLocationGateOptionsValidation : IValidateOptions<DriversOptions>
{
    public ValidateOptionsResult Validate(string? name, DriversOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var gate = options.LocationTelemetry?.Gate007DecisionId ?? string.Empty;
        if (gate.Length == 0)
        {
            return ValidateOptionsResult.Success;
        }

        if (!PrivacyNoticeCoverage.IsGate007Id(gate))
        {
            return ValidateOptionsResult.Fail(
                DriverLocationGate.SettingName + " must name the decision-log row of a privacy-notice version that " +
                "covers driver location (GATE-007-...).");
        }

        return PrivacyNoticeCoverage.LeavesTheFeaturesOut(gate)
            ? ValidateOptionsResult.Fail(PrivacyNoticeCoverage.LeftOutFailure(DriverLocationGate.SettingName, "driver location"))
            : ValidateOptionsResult.Success;
    }
}
