using Drivers.Application.Eligibility;

namespace Drivers.Infrastructure;

public enum DriversProviderKind
{
    Disabled,
    PostgreSql,
}

public sealed class DriversOptions
{
    public const string SectionName = "Drivers";

    public DriversProviderKind Provider { get; set; } = DriversProviderKind.Disabled;
    public int CommandTimeoutSeconds { get; set; } = 30;
    public DriverEligibilityOptions Eligibility { get; set; } = new();
    public DriverLocationTelemetryOptions LocationTelemetry { get; set; } = new();

    /// <summary>VOICE-001-MASKED-CALLS-2026-10-11: rate limits and idempotency of recipient calls.</summary>
    public RecipientCallOptions RecipientCalls { get; set; } = new();

    /// <summary>
    /// DRV-DISPATCH-CONTACT-2026-10-12: <c>Drivers:DispatchContacts</c>, at most one dispatch number per organization
    /// (the driver app's "Llamar a despacho"). Empty by default: then no organization has one and the app shows no
    /// button. Read by the API only, from configuration; it does not depend on <see cref="Provider"/>.
    /// </summary>
    public List<DriverDispatchContactOptions> DispatchContacts { get; set; } = [];

    /// <summary>
    /// DRV-DOC-001-IN-PERSON-2026-11-02 (Y2 "Ya, apagado"): <c>Drivers:Documents</c>, the in-person driver documents
    /// dispatch records in the panel. Off by default and off in the pilot until a GATE-007 row of a privacy-notice version
    /// that covers driver documents is registered (the 2026-12-11 notice leaves them out).
    /// </summary>
    public DriverDocumentsOptions Documents { get; set; } = new();
}

/// <summary>
/// <c>Drivers:Documents</c>. While <see cref="Enabled"/> is false nothing is recorded or read: the dispatcher list and the
/// driver's list answer <c>documents_enabled=false</c> and recording or revoking answers 503. Enabling it outside
/// Development, Testing and DEV_SYNTHETIC (in particular under <c>PAQUETERIA_DEPLOYMENT_CLASS=PILOT_REAL_PEOPLE</c>)
/// requires <see cref="Gate007DecisionId"/> to name the GATE-007 decision-log row of a privacy-notice version that covers
/// driver documents, like <c>Voice:Twilio:Gate007DecisionId</c> and <c>Notifications:RecipientNotices:Gate007DecisionId</c>
/// (PRIVACY-NOTICE-VERSION-GUARD-2026-12-25); in the pilot
/// <c>Drivers__Documents__</c> is platform-managed by apps.bicep, so the settings file cannot turn it on.
/// </summary>
public sealed class DriverDocumentsOptions
{
    public bool Enabled { get; set; }

    /// <summary>
    /// The GATE-007 decision-log row of a privacy-notice version that covers driver documents (<c>GATE-007-...</c>, never a
    /// row of <c>PrivacyNoticeCoverage.RowsThatLeaveTheFeaturesOut</c>); never logged.
    /// </summary>
    public string Gate007DecisionId { get; set; } = string.Empty;
}

/// <summary>
/// One entry of <c>Drivers:DispatchContacts</c> (<c>Drivers__DispatchContacts__0__OrganizationId</c> and
/// <c>Drivers__DispatchContacts__0__PhoneE164</c> as environment variables). Both are required; see
/// <see cref="Drivers.Application.DispatchContacts.DriverDispatchContactPolicy"/> for their form.
/// </summary>
public sealed class DriverDispatchContactOptions
{
    /// <summary>The organization, as a canonical lowercase UUID.</summary>
    public string? OrganizationId { get; set; }

    /// <summary>The dispatch number, <c>+52</c> and ten digits; never logged or printed.</summary>
    public string? PhoneE164 { get; set; }

    public override string ToString() =>
        $"DriverDispatchContactOptions {{ OrganizationId = {OrganizationId}, PhoneE164 = [redacted] }}";
}

/// <summary>
/// <c>Drivers:RecipientCalls</c>. Only requests that may have placed a call count (REQUESTED, PLACED, UNCONFIRMED).
/// </summary>
public sealed class RecipientCallOptions
{
    /// <summary>Calls one driver may request for one order inside <see cref="OrderWindowMinutes"/>.</summary>
    public int MaximumPerOrder { get; set; } = 3;

    public int OrderWindowMinutes { get; set; } = 15;

    /// <summary>Calls one driver may request in any hour, every order together (bounds the cost of one driver).</summary>
    public int MaximumPerDriverPerHour { get; set; } = 20;

    public int IdempotencyLifetimeMinutes { get; set; } = 1440;

    /// <summary>
    /// A request still REQUESTED this long after it was made was abandoned between its two transactions (for example a
    /// process restart): a replay of its key ends it UNCONFIRMED (the call may have rung) instead of answering
    /// REQUESTED forever. Well above the provider timeout.
    /// </summary>
    public int StaleRequestSeconds { get; set; } = 300;

    public bool IsValid() =>
        MaximumPerOrder is >= 1 and <= 20 &&
        OrderWindowMinutes is >= 1 and <= 60 &&
        MaximumPerDriverPerHour is >= 1 and <= 200 &&
        MaximumPerDriverPerHour >= MaximumPerOrder &&
        IdempotencyLifetimeMinutes is >= 60 and <= 10_080 &&
        StaleRequestSeconds is >= 60 and <= 3600;
}

public sealed class DriverLocationTelemetryOptions
{
    /// <summary>
    /// PRIVACY-NOTICE-VERSION-GUARD-2026-12-25: where people are real the location lane answers 503 unless this names the
    /// GATE-007 decision-log row of a privacy-notice version that covers driver location (see
    /// <see cref="Locations.DriverLocationGate"/>); empty by default, never logged.
    /// </summary>
    public string Gate007DecisionId { get; set; } = string.Empty;

    public int MinimumPublishIntervalSeconds { get; set; } = 10;
    public double MinimumPublishDistanceMeters { get; set; } = 25d;
    public int MaximumSilenceSeconds { get; set; } = 60;

    internal Drivers.Domain.Location.DriverLocationPublicationOptions ToPolicy() => new(
        TimeSpan.FromSeconds(MinimumPublishIntervalSeconds),
        MinimumPublishDistanceMeters,
        TimeSpan.FromSeconds(MaximumSilenceSeconds));

    public bool IsValid() =>
        MinimumPublishIntervalSeconds is >= 1 and <= 300 &&
        double.IsFinite(MinimumPublishDistanceMeters) &&
        MinimumPublishDistanceMeters is > 0d and <= 1000d &&
        MaximumSilenceSeconds >= MinimumPublishIntervalSeconds &&
        MaximumSilenceSeconds <= 3600;
}

public sealed class DriverEligibilityOptions
{
    // POLICY-VERSIONS-PER-ORG-2026-10-02: there is no global eligibility policy version any more; each
    // organization versions its own policy (organizations.organizations.driver_eligibility_policy_version)
    // and it arrives with the driver snapshot.
    public Dictionary<string, List<string>> RequiredDocumentTypesByVehicleType { get; set; } =
        new(StringComparer.Ordinal);
    public List<string> NonExpiringDocumentTypes { get; set; } = [];
    public Dictionary<string, VehicleCapacityOptions> VehicleCapacity { get; set; } =
        new(StringComparer.Ordinal);

    /// <summary>
    /// DRV-DOC-PILOT-OWN-DRIVERS-2026-12-24: <c>Drivers:Eligibility:WaiveDocumentsForBusinessOwnDrivers</c>, off by default.
    /// While on, an OWN driver of a <c>BUSINESS</c> organization is evaluated without the document checks; the
    /// required document lists above stay and still apply to every other driver. The Drivers start validation
    /// refuses it with <c>Drivers:Documents:Enabled</c> and on any host that is neither the pilot
    /// (<c>PAQUETERIA_DEPLOYMENT_CLASS=PILOT_REAL_PEOPLE</c>) nor synthetic.
    /// </summary>
    public bool WaiveDocumentsForBusinessOwnDrivers { get; set; }

    internal DriverEligibilityPolicyConfiguration ToPolicy() => new(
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

public sealed class VehicleCapacityOptions
{
    public int MaximumPackageCount { get; set; }
    public long MaximumTotalWeightGrams { get; set; }
    public long MaximumSinglePackageWeightGrams { get; set; }
    public int MaximumLengthMillimeters { get; set; }
    public int MaximumWidthMillimeters { get; set; }
    public int MaximumHeightMillimeters { get; set; }
    public bool RequireDimensions { get; set; }

    internal VehicleCapacityLimits ToLimits() => new(
        MaximumPackageCount,
        MaximumTotalWeightGrams,
        MaximumSinglePackageWeightGrams,
        MaximumLengthMillimeters,
        MaximumWidthMillimeters,
        MaximumHeightMillimeters,
        RequireDimensions);
}
