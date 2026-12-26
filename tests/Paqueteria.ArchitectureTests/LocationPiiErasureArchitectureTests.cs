using Locations.Infrastructure.Persistence.Migrations;
using Paqueteria.ArchitectureTests.Architecture;
using Paqueteria.Infrastructure.Database.Baseline;

namespace Paqueteria.ArchitectureTests;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006 part C): AI-06 carries the Locations lane erasure step byte for byte,
/// after the NTF-002 columns its check names; the baseline assertions expect exactly its catalog; AI-04 no longer
/// requires the address and its key version of an erased location; the migrator points the Locations lane at the step;
/// and only the retention step ever rewrites a location row at runtime.
/// </summary>
public sealed class LocationPiiErasureArchitectureTests
{
    [Fact]
    public void AI06_carries_the_lane_step_ddl_byte_for_byte_after_the_recipient_contact_columns()
    {
        var schema = File.ReadAllText(TestRepository.GetPath("docs/normative/v0.6/database/AI-06_SCHEMA.sql"));
        Assert.Equal(1, Count(schema, AddLocationPiiErasure.CanonicalDdl));
        var erasure = schema.IndexOf(AddLocationPiiErasure.CanonicalDdl, StringComparison.Ordinal);
        Assert.True(schema.IndexOf(AddRecipientNoticeContact.CanonicalDdl, StringComparison.Ordinal) < erasure);
        Assert.True(erasure < schema.IndexOf("FORCE ROW LEVEL SECURITY', item", StringComparison.Ordinal));
        Assert.Equal(1, Count(schema, "CREATE INDEX locations_owner_unerased_idx"));
        Assert.Contains(AddLocationPiiErasure.CanonicalDdl.TrimEnd('\n'), AddLocationPiiErasure.RenderUpSql(), StringComparison.Ordinal);
        Assert.Contains(AddLocationPiiErasure.DowngradeBlockedMessage, AddLocationPiiErasure.DownSql, StringComparison.Ordinal);
    }

    [Fact]
    public void The_baseline_assertions_expect_exactly_the_catalog_of_the_lane_step()
    {
        Assert.Equal(AddLocationPiiErasure.MigrationId, DatabaseBaselineAssertions.LocationPiiErasureMigrationId);
        Assert.Equal(AddLocationPiiErasure.ContractColumns, DatabaseBaselineAssertions.LocationPiiErasureColumns);
        Assert.Equal(AddLocationPiiErasure.PreviousColumns, DatabaseBaselineAssertions.PreLocationPiiErasureColumns);
        Assert.Equal(
            [$"{AddLocationPiiErasure.ErasedCheckName}:{AddLocationPiiErasure.ErasedCheckDefinition}:true"],
            DatabaseBaselineAssertions.LocationPiiErasureChecks);
        Assert.Equal(
            [$"{AddLocationPiiErasure.UnerasedIndexDefinition}:true"],
            DatabaseBaselineAssertions.LocationPiiErasureIndexes);
    }

    [Fact]
    public void AI04_requires_the_address_and_its_key_version_only_on_a_location_that_is_not_erased()
    {
        var model = File.ReadAllText(TestRepository.GetPath("docs/normative/v0.6/specs/AI-04_DOMAIN_MODEL.yaml"));
        var location = model[model.IndexOf("\n  Location:\n", StringComparison.Ordinal)..];
        location = location[..location.IndexOf("\n  TariffRule:\n", StringComparison.Ordinal)];
        var required = location[location.IndexOf("required:", StringComparison.Ordinal)..location.IndexOf("sensitive:", StringComparison.Ordinal)];
        Assert.DoesNotContain("address_ciphertext", required, StringComparison.Ordinal);
        Assert.DoesNotContain("pii_key_version", required, StringComparison.Ordinal);
        Assert.Contains("address_summary", required, StringComparison.Ordinal);
        Assert.Contains(AddLocationPiiErasure.ErasedCheckName, location, StringComparison.Ordinal);
        Assert.Contains(AddLocationPiiErasure.MigrationId, location, StringComparison.Ordinal);
    }

    [Fact]
    public void The_migrator_points_the_locations_lane_at_the_erasure_step_and_still_checks_the_recipient_contact_step()
    {
        var coordinator = File.ReadAllText(TestRepository.GetPath("tools/Paqueteria.DatabaseMigrator/ModuleMigrationCoordinator.cs"));
        Assert.Contains(
            "(\"Locations\", \"__ef_migrations_history_locations\", AddLocationPiiErasure.MigrationId,",
            coordinator,
            StringComparison.Ordinal);
        Assert.Contains("\"Locations\" => IsLocationPiiErasureSource(source)", coordinator, StringComparison.Ordinal);
        Assert.Contains(
            "\"src/Modules/Locations/Locations.Infrastructure/Persistence/Migrations/20261020000100_AddRecipientNoticeContact.cs\",\n            IsRecipientNoticeContactSource);",
            coordinator.ReplaceLineEndings("\n"),
            StringComparison.Ordinal);
        Assert.True(File.Exists(TestRepository.GetPath(
            "src/Modules/Locations/Locations.Infrastructure/Persistence/Migrations/20261226000200_AddLocationPiiErasure.cs")));
    }

    [Fact]
    public void Only_the_retention_step_rewrites_a_location_row_at_runtime()
    {
        var writers = SourceFiles("src")
            .Where(file => !file.Path.Contains("/Migrations/", StringComparison.Ordinal) &&
                           file.Text.Contains("UPDATE locations.locations", StringComparison.OrdinalIgnoreCase))
            .Select(file => file.Path)
            .ToArray();
        Assert.Equal(["src/Modules/Locations/Locations.Infrastructure/Retention/LocationContactRetentionStep.cs"], writers);
    }

    private static int Count(string value, string fragment) => value.Split(fragment, StringSplitOptions.None).Length - 1;

    private static IEnumerable<(string Path, string Text)> SourceFiles(string relativeRoot) =>
        Directory.EnumerateFiles(TestRepository.GetPath(relativeRoot), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                           !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(path => (Path.GetRelativePath(TestRepository.GetPath("."), path).Replace('\\', '/'), File.ReadAllText(path)));
}
