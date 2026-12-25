using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Paqueteria.Application.Security;

namespace Paqueteria.Infrastructure.Security;

/// <summary>
/// PRIVACY-NOTICE-VERSION-GUARD-2026-12-25 (AI-24 <c>privacy_notice_coverage</c>). The privacy notice approved in
/// GATE-007-PRIVACY-NOTICE-2026-12-11 keeps driver location (DRV-003), driver documents (DRV-DOC-001), the masked call
/// bridge (VOICE-001), recipient notices (NTF) and provider geocoding off: turning any of them on requires a new
/// privacy-notice version with its own GATE-007 decision-log row. A GATE-007 decision id in a setting of those five
/// features is accepted only with the GATE-007 format and only if it is not on <see cref="RowsThatLeaveTheFeaturesOut"/>.
/// Every GATE-007 row of the decision log is on exactly one of the two lists; the contract tests and the REL-001 tests
/// pin both to the decision log, to AI-24 and to <c>tools/rel-001/rel001.py</c>.
/// </summary>
public static partial class PrivacyNoticeCoverage
{
    public const string DecisionId = "PRIVACY-NOTICE-VERSION-GUARD-2026-12-25";

    /// <summary>The deployment class of the own-driver pilot, where people are always real.</summary>
    public const string PilotRealPeopleClass = "PILOT_REAL_PEOPLE";

    /// <summary>The GATE-007 rows that do not cover the five features (history, the 2026-12-11 notice, driver profiles).</summary>
    public static IReadOnlyList<string> RowsThatLeaveTheFeaturesOut { get; } =
    [
        "GATE-007-PRIVACY-DRAFT",
        "GATE-007-PRIVACY-NOTICE-2026-12-11",
        "GATE-007-DRIVER-PROFILES-2026-12-24",
    ];

    /// <summary>The GATE-007 rows of a privacy-notice version that covers one of the five features; none yet.</summary>
    public static IReadOnlyList<string> RowsThatCoverTheFeatures { get; } = [];

    /// <summary>The GATE-007 decision id format (<c>^GATE-007-[A-Z0-9][A-Z0-9-]{2,76}$</c>).</summary>
    public static bool IsGate007Id(string? decisionId) => Gate007Pattern().IsMatch(decisionId ?? string.Empty);

    public static bool LeavesTheFeaturesOut(string? decisionId) =>
        RowsThatLeaveTheFeaturesOut.Contains(decisionId ?? string.Empty, StringComparer.Ordinal);

    /// <summary>A GATE-007 id that may turn one of the five features on: the right format and not left out.</summary>
    public static bool Covers(string? decisionId) => IsGate007Id(decisionId) && !LeavesTheFeaturesOut(decisionId);

    /// <summary>The start failure for a left-out row; it never repeats the configured value.</summary>
    public static string LeftOutFailure(string setting, string feature) =>
        $"{setting} names a GATE-007 row that leaves {feature} out: the privacy notice of 2026-12-11 keeps driver " +
        "location, driver documents, the masked call bridge, recipient notices and provider geocoding off, so turning " +
        $"{feature} on requires the decision-log row of a new privacy-notice version ({DecisionId}).";

    /// <summary>
    /// Whether people may be real on this host: PILOT_REAL_PEOPLE always, DEV_SYNTHETIC never, and otherwise every
    /// environment except Development, Testing and DevSynthetic. A host without a known environment is treated as real.
    /// </summary>
    public static bool PeopleAreReal(IHostEnvironment? environment)
    {
        var deploymentClass = Environment.GetEnvironmentVariable(SyntheticEnvironmentPolicy.DeploymentClassVariable);
        if (string.Equals(deploymentClass, PilotRealPeopleClass, StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(deploymentClass, SyntheticEnvironmentPolicy.DeploymentClass, StringComparison.Ordinal))
        {
            return false;
        }

        return environment is null ||
            !(environment.IsDevelopment() ||
              environment.IsEnvironment("Testing") ||
              environment.IsEnvironment(SyntheticEnvironmentPolicy.EnvironmentName));
    }

    [GeneratedRegex("^GATE-007-[A-Z0-9][A-Z0-9-]{2,76}$", RegexOptions.CultureInvariant)]
    private static partial Regex Gate007Pattern();
}
