using System.Text.RegularExpressions;
using Paqueteria.ContractTests.Support;
using Paqueteria.Infrastructure.Security;
using YamlDotNet.RepresentationModel;

namespace Paqueteria.ContractTests.Normative;

/// <summary>
/// PRIVACY-NOTICE-VERSION-GUARD-2026-12-25: the GATE-007 rows that leave driver location, driver documents, the masked
/// call bridge, recipient notices and provider geocoding out, and the rows that cover them, are the same in
/// <see cref="PrivacyNoticeCoverage"/>, AI-24 <c>privacy_notice_coverage</c> and <c>tools/rel-001/rel001.py</c>; every
/// GATE-007 row of the decision log is on exactly one list, and the decision-log row of this guard has six columns.
/// </summary>
public sealed partial class PrivacyNoticeCoverageContractTests
{
    private static readonly YamlMappingNode Coverage =
        YamlNodes.LoadMapping(RepositoryPaths.Normative("specs", "AI-24_RUNTIME_HARDENING_CONTRACT.yaml"))
            .Mapping("privacy_notice_coverage");

    [Fact]
    public void AI24_holds_the_same_lists_as_the_code()
    {
        Assert.Equal(PrivacyNoticeCoverage.RowsThatLeaveTheFeaturesOut, Strings(Coverage.Sequence("rows_that_leave_the_features_out")));
        Assert.Equal(PrivacyNoticeCoverage.RowsThatCoverTheFeatures, Strings(Coverage.Sequence("rows_that_cover_the_features")));
        Assert.Equal(
            ["GATE-007-PRIVACY-NOTICE-2026-12-11", PrivacyNoticeCoverage.DecisionId],
            Strings(Coverage.Sequence("decisions")));
        var features = Coverage.Mapping("features");
        Assert.Equal(
            ["recipient_notices", "masked_call_bridge", "driver_documents", "driver_location", "provider_geocoding"],
            features.Children.Keys.Cast<YamlScalarNode>().Select(key => key.Value!));
        Assert.StartsWith("Drivers:LocationTelemetry:Gate007DecisionId", features.Scalar("driver_location"), StringComparison.Ordinal);
        Assert.StartsWith("Locations:GoogleMaps:Gate007DecisionId", features.Scalar("provider_geocoding"), StringComparison.Ordinal);
    }

    [Fact]
    public void Rel001_holds_the_same_lists_as_the_code()
    {
        var rel001 = File.ReadAllText(Path.Combine(RepositoryPaths.Root, "tools", "rel-001", "rel001.py"));
        Assert.Equal(PrivacyNoticeCoverage.RowsThatLeaveTheFeaturesOut, PythonTuple(rel001, "GATE_007_ROWS_THAT_LEAVE_THE_FEATURES_OUT"));
        Assert.Equal(PrivacyNoticeCoverage.RowsThatCoverTheFeatures, PythonTuple(rel001, "GATE_007_ROWS_THAT_COVER_THE_FEATURES"));
    }

    [Fact]
    public void Every_GATE_007_row_of_the_decision_log_is_on_exactly_one_list()
    {
        var logged = DecisionLogIds().Where(id => Gate007Row().IsMatch(id)).ToList();
        Assert.Equal(logged.Count, logged.Distinct(StringComparer.Ordinal).Count());
        var leaveOut = PrivacyNoticeCoverage.RowsThatLeaveTheFeaturesOut;
        var cover = PrivacyNoticeCoverage.RowsThatCoverTheFeatures;
        Assert.Empty(leaveOut.Intersect(cover, StringComparer.Ordinal));
        Assert.Empty(logged.Except(leaveOut, StringComparer.Ordinal).Except(cover, StringComparer.Ordinal));
        Assert.Empty(leaveOut.Concat(cover).Except(logged, StringComparer.Ordinal));
    }

    [Fact]
    public void The_decision_log_records_the_guard_in_one_six_column_row()
    {
        var log = File.ReadAllText(RepositoryPaths.Normative("decision-log.md"));
        var row = Assert.Single(log.Split('\n'), line => line.StartsWith($"| 2026-12-25 | {PrivacyNoticeCoverage.DecisionId} | Security decision |", StringComparison.Ordinal));
        Assert.Equal(7, row.Replace("\\|", string.Empty, StringComparison.Ordinal).Count(character => character == '|'));
        Assert.EndsWith("| Project owner (2026-12-25, AskUserQuestion Y1) |", row, StringComparison.Ordinal);
        Assert.Contains("Drivers:LocationTelemetry:Gate007DecisionId", row, StringComparison.Ordinal);
        Assert.Contains("Locations:GoogleMaps:Gate007DecisionId", row, StringComparison.Ordinal);
        Assert.Contains(PrivacyNoticeCoverage.DecisionId, File.ReadAllText(RepositoryPaths.Normative("CHANGELOG.md")), StringComparison.Ordinal);
    }

    private static IEnumerable<string> DecisionLogIds()
    {
        var header = false;
        foreach (var line in File.ReadAllLines(RepositoryPaths.Normative("decision-log.md")))
        {
            if (line.StartsWith("| Date | ID | Type | Decision | Impacted files | Approved by |", StringComparison.Ordinal))
            {
                header = true;
                continue;
            }

            if (header && line.StartsWith("| 20", StringComparison.Ordinal))
            {
                yield return line.Split('|')[2].Trim();
            }
        }
    }

    private static string[] PythonTuple(string source, string name)
    {
        var match = Regex.Match(source, $@"^{name}(?:: [^=]+)? = \((.*?)\)$", RegexOptions.Multiline | RegexOptions.Singleline);
        Assert.True(match.Success, $"rel001.py has no {name}");
        return Regex.Matches(match.Groups[1].Value, "\"([^\"]+)\"").Select(item => item.Groups[1].Value).ToArray();
    }

    private static string[] Strings(YamlSequenceNode sequence) =>
        sequence.Children.Cast<YamlScalarNode>().Select(node => node.Value!).ToArray();

    [GeneratedRegex("^GATE-007(?:-|$)", RegexOptions.CultureInvariant)]
    private static partial Regex Gate007Row();
}
