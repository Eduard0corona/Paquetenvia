using Drivers.Application.Eligibility;

namespace Dispatch.Infrastructure;

public enum DispatchProviderKind
{
    Disabled,
    PostgreSql,
}

public sealed class DispatchOptions
{
    public const string SectionName = "Dispatch";

    public DispatchProviderKind Provider { get; set; } = DispatchProviderKind.Disabled;
    // POLICY-VERSIONS-PER-ORG-2026-10-02: there is no global assignment policy version any more; each
    // organization versions its own (organizations.organizations.assignment_policy_version).
    public int CommandTimeoutSeconds { get; set; } = 30;
    public int IdempotencyLifetimeMinutes { get; set; } = 1440;
}

public sealed class DispatchDriverEligibilityOptions
{
    // POLICY-VERSIONS-PER-ORG-2026-10-02: there is no global eligibility policy version any more; each
    // organization versions its own policy (organizations.organizations.driver_eligibility_policy_version)
    // and it arrives with the driver snapshot.
    public Dictionary<string, List<string>> RequiredDocumentTypesByVehicleType { get; set; } =
        new(StringComparer.Ordinal);
    public List<string> NonExpiringDocumentTypes { get; set; } = [];
    public Dictionary<string, DispatchVehicleCapacityOptions> VehicleCapacity { get; set; } =
        new(StringComparer.Ordinal);

    /// <summary>
    /// DRV-DOC-PILOT-OWN-DRIVERS-2026-12-24: <c>Drivers:Eligibility:WaiveDocumentsForBusinessOwnDrivers</c>, off by default.
    /// While on, an OWN driver of a <c>BUSINESS</c> organization is evaluated without the document checks; the
    /// required document lists above stay and still apply to every other driver. The Drivers start validation
    /// refuses it with <c>Drivers:Documents:Enabled</c> and on any host that is neither the pilot
    /// (<c>PAQUETERIA_DEPLOYMENT_CLASS=PILOT_REAL_PEOPLE</c>) nor synthetic.
    /// </summary>
    public bool WaiveDocumentsForBusinessOwnDrivers { get; set; }

    public DriverEligibilityPolicyConfiguration ToPolicy() => new(
        RequiredDocumentTypesByVehicleType.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<string>)pair.Value.ToArray(),
            StringComparer.Ordinal),
        NonExpiringDocumentTypes.ToHashSet(StringComparer.Ordinal),
        VehicleCapacity.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.ToLimits(),
            StringComparer.Ordinal),
        WaiveDocumentsForBusinessOwnDrivers);
}

public sealed class DispatchVehicleCapacityOptions
{
    public int MaximumPackageCount { get; set; }
    public long MaximumTotalWeightGrams { get; set; }
    public long MaximumSinglePackageWeightGrams { get; set; }
    public int MaximumLengthMillimeters { get; set; }
    public int MaximumWidthMillimeters { get; set; }
    public int MaximumHeightMillimeters { get; set; }
    public bool RequireDimensions { get; set; }

    public VehicleCapacityLimits ToLimits() => new(
        MaximumPackageCount,
        MaximumTotalWeightGrams,
        MaximumSinglePackageWeightGrams,
        MaximumLengthMillimeters,
        MaximumWidthMillimeters,
        MaximumHeightMillimeters,
        RequireDimensions);
}
