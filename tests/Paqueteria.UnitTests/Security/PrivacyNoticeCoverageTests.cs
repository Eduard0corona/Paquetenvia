using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Paqueteria.Infrastructure.Security;

namespace Paqueteria.UnitTests.Security;

/// <summary>
/// PRIVACY-NOTICE-VERSION-GUARD-2026-12-25: the shared list of GATE-007 rows that leave driver location, driver
/// documents, the masked call bridge, recipient notices and provider geocoding out, and the "people are real" rule the
/// gated settings share.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class PrivacyNoticeCoverageTests
{
    public static TheoryData<string> LeftOutRows => new(PrivacyNoticeCoverage.RowsThatLeaveTheFeaturesOut);

    [Fact]
    public void The_lists_hold_the_three_existing_rows_and_no_covering_row_yet()
    {
        Assert.Equal(
            ["GATE-007-PRIVACY-DRAFT", "GATE-007-PRIVACY-NOTICE-2026-12-11", "GATE-007-DRIVER-PROFILES-2026-12-24"],
            PrivacyNoticeCoverage.RowsThatLeaveTheFeaturesOut);
        Assert.Empty(PrivacyNoticeCoverage.RowsThatCoverTheFeatures);
        Assert.Equal("PRIVACY-NOTICE-VERSION-GUARD-2026-12-25", PrivacyNoticeCoverage.DecisionId);
    }

    [Theory]
    [MemberData(nameof(LeftOutRows))]
    public void A_left_out_row_has_the_format_but_does_not_cover_the_features(string row)
    {
        Assert.True(PrivacyNoticeCoverage.IsGate007Id(row));
        Assert.True(PrivacyNoticeCoverage.LeavesTheFeaturesOut(row));
        Assert.False(PrivacyNoticeCoverage.Covers(row));
    }

    [Theory]
    [InlineData("GATE-007-PRIVACY-NOTICE-2027-01-15", true)]
    [InlineData("GATE-007-NEW-NOTICE-VERSION", true)]
    [InlineData("gate-007-privacy-notice-2026-12-11", false)]
    [InlineData("GATE-007-PRIVACY-NOTICE-2026-12-11 ", false)]
    [InlineData("GATE-004-PILOT-MANUAL-SHARE-2026-12-11", false)]
    [InlineData("GATE-007", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_a_well_formed_row_off_the_list_covers_the_features(string? decisionId, bool covers)
    {
        Assert.Equal(covers, PrivacyNoticeCoverage.Covers(decisionId));
        Assert.False(PrivacyNoticeCoverage.LeavesTheFeaturesOut(decisionId));
    }

    [Fact]
    public void The_failure_names_the_setting_the_rule_and_the_decision_but_no_row()
    {
        var failure = PrivacyNoticeCoverage.LeftOutFailure("Voice:Twilio:Gate007DecisionId", "the masked call bridge");
        Assert.StartsWith("Voice:Twilio:Gate007DecisionId names a GATE-007 row that leaves the masked call bridge out", failure,
            StringComparison.Ordinal);
        Assert.Contains("new privacy-notice version", failure, StringComparison.Ordinal);
        Assert.Contains(PrivacyNoticeCoverage.DecisionId, failure, StringComparison.Ordinal);
        Assert.All(PrivacyNoticeCoverage.RowsThatLeaveTheFeaturesOut,
            row => Assert.DoesNotContain(row, failure, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Production", null, true)]
    [InlineData("Staging", null, true)]
    [InlineData("Production", "PILOT_REAL_PEOPLE", true)]
    [InlineData("Development", "PILOT_REAL_PEOPLE", true)]
    [InlineData("Testing", "PILOT_REAL_PEOPLE", true)]
    [InlineData("Production", "DEV_SYNTHETIC", false)]
    [InlineData("Development", null, false)]
    [InlineData("Testing", null, false)]
    [InlineData("DevSynthetic", null, false)]
    public void People_are_real_except_where_the_data_is_synthetic_for_sure(string environment, string? deployment, bool real)
    {
        using var deploymentClass = new ProcessEnvironmentVariable("PAQUETERIA_DEPLOYMENT_CLASS", deployment);
        Assert.Equal(real, PrivacyNoticeCoverage.PeopleAreReal(new Host(environment)));
    }

    [Fact]
    public void A_host_without_a_known_environment_is_treated_as_real()
    {
        using var deploymentClass = new ProcessEnvironmentVariable("PAQUETERIA_DEPLOYMENT_CLASS", null);
        Assert.True(PrivacyNoticeCoverage.PeopleAreReal(null));
    }

    private sealed class Host(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = nameof(PrivacyNoticeCoverageTests);
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
