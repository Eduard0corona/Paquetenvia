using System.Text.RegularExpressions;
using Custody.Infrastructure.Persistence.Migrations;
using Paqueteria.Application.Privacy.Retention;
using Paqueteria.ArchitectureTests.Architecture;
using Paqueteria.Infrastructure.Database.Baseline;

namespace Paqueteria.ArchitectureTests;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006 part D): AI-06 and AI-18 carry the Custody lane step's DDL and grants
/// byte for byte (declared, commented: the lane installs them), with deployment assertion 45; the baseline assertions
/// expect its policy; the migrator points the Custody lane at the step and still checks the BFF purge step; only the
/// photo step writes a record and nobody changes one; the step deletes before it records; the Worker composes it on
/// the Custody composition with the validation pass; and the photo term leaves room for the pilot's Blob soft delete,
/// pinned to platform.bicep so a change there fails here first (AI-24 <c>photo_term_guard</c>).
/// </summary>
public sealed partial class ProofObjectErasureArchitectureTests
{
    private const string StepPath = "src/Modules/Custody/Custody.Infrastructure/Retention/ProofObjectRetentionStep.cs";

    [Fact]
    public void AI06_and_AI18_declare_the_lane_step_byte_for_byte_and_only_in_comments()
    {
        var schema = File.ReadAllText(TestRepository.GetPath("docs/normative/v0.6/database/AI-06_SCHEMA.sql"));
        var table = Prefixed(AddProofObjectErasures.TableDdl, "--   ");
        Assert.Equal(1, Count(schema, table));
        var declared = schema.IndexOf(table, StringComparison.Ordinal);
        Assert.True(schema.IndexOf("CREATE INDEX proofs_tenant_order_idx", StringComparison.Ordinal) < declared);
        Assert.True(declared < schema.IndexOf("CREATE TABLE incidents.incidents", StringComparison.Ordinal));
        Assert.DoesNotMatch(UncommentedErasureDdl(), schema);
        Assert.Contains(AddProofObjectErasures.MigrationId, schema, StringComparison.Ordinal);

        var roles = File.ReadAllText(TestRepository.GetPath("docs/normative/v0.6/database/AI-18_DATABASE_ROLE_MODEL.sql"));
        Assert.Equal(1, Count(roles, Prefixed(AddProofObjectErasures.GrantsDdl, "--      ")));
        Assert.DoesNotMatch(UncommentedErasureDdl(), roles);
        Assert.Contains(
            "\n-- 45. once the Custody lane step 20261226000300_AddProofObjectErasures (RETENTION-DELETIONS-2026-12-26) is recorded, custody.proof_object_erasures is owned by paqueteria_migrator,",
            roles.ReplaceLineEndings("\n"),
            StringComparison.Ordinal);

        var up = AddProofObjectErasures.RenderUpSql();
        Assert.Contains(AddProofObjectErasures.TableDdl.TrimEnd('\n'), up, StringComparison.Ordinal);
        Assert.Contains(AddProofObjectErasures.GrantsDdl.TrimEnd('\n'), up, StringComparison.Ordinal);
        Assert.Contains(AddProofObjectErasures.DowngradeBlockedMessage, AddProofObjectErasures.DownSql, StringComparison.Ordinal);
        Assert.Equal("RETENTION-DELETIONS-2026-12-26", AddProofObjectErasures.DecisionId);
    }

    [Fact]
    public void The_baseline_assertions_expect_exactly_the_policy_triggers_and_grants_of_the_lane_step()
    {
        var sql = DatabaseBaselineAssertions.ProofObjectErasuresAssertionSql;
        Assert.Contains(AddProofObjectErasures.PolicyReadExpression, sql, StringComparison.Ordinal);
        Assert.Contains(AddProofObjectErasures.PolicyWriteExpression, sql, StringComparison.Ordinal);
        Assert.Contains("proof_object_erasures_append_only", sql, StringComparison.Ordinal);
        Assert.Contains("proof_object_erasures_match_proof", sql, StringComparison.Ordinal);
        Assert.Contains("to_regclass('custody.proof_object_erasures')", sql, StringComparison.Ordinal);
        var assertions = File.ReadAllText(TestRepository.GetPath(
            "src/BuildingBlocks/Paqueteria.Infrastructure/Database/Baseline/DatabaseBaselineAssertions.cs"));
        Assert.Contains(
            "activeTransaction,\n                ProofObjectErasuresAssertionSql,\n                cancellationToken)",
            assertions.ReplaceLineEndings("\n"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void The_migrator_points_the_custody_lane_at_the_step_and_still_checks_the_bff_purge_step()
    {
        var coordinator = File.ReadAllText(TestRepository.GetPath("tools/Paqueteria.DatabaseMigrator/ModuleMigrationCoordinator.cs"))
            .ReplaceLineEndings("\n");
        Assert.Contains(
            "(\"Custody\", \"__ef_migrations_history_custody\", AddProofObjectErasures.MigrationId,",
            coordinator,
            StringComparison.Ordinal);
        Assert.Contains("\"Custody\" => IsProofObjectErasuresSource(source)", coordinator, StringComparison.Ordinal);
        Assert.Contains(
            "\"src/Modules/Custody/Custody.Infrastructure/Persistence/Migrations/20260927000400_AddBffSessionPurge.cs\",\n            IsBffSessionPurgeSource);",
            coordinator,
            StringComparison.Ordinal);
        Assert.True(File.Exists(TestRepository.GetPath(
            "src/Modules/Custody/Custody.Infrastructure/Persistence/Migrations/20261226000300_AddProofObjectErasures.cs")));
    }

    [Fact]
    public void Only_the_photo_step_writes_a_record_and_no_runtime_code_changes_or_removes_one()
    {
        var runtime = SourceFiles("src")
            .Where(file => !file.Path.Contains("/Migrations/", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(
            [StepPath],
            runtime.Where(file => file.Text.Contains("INSERT INTO custody.proof_object_erasures", StringComparison.OrdinalIgnoreCase))
                .Select(file => file.Path));
        Assert.Empty(runtime.Where(file =>
            ErasureMutation().IsMatch(file.Text)).Select(file => file.Path));
        // Readers: the step itself, and the API's internal download, which treats a recorded proof as missing.
        Assert.Equal(
            [
                "src/Modules/Custody/Custody.Infrastructure/Proofs/PostgreSqlProofDownloadService.cs",
                StepPath,
            ],
            runtime.Where(file => file.Text.Contains("custody.proof_object_erasures", StringComparison.Ordinal) &&
                                  file.Path.EndsWith(".cs", StringComparison.Ordinal) &&
                                  !file.Path.Contains("/Database/Baseline/", StringComparison.Ordinal))
                .Select(file => file.Path)
                .Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_step_deletes_every_object_before_it_records_and_audits_and_never_logs_a_key()
    {
        var step = File.ReadAllText(TestRepository.GetPath(StepPath));
        var delete = step.IndexOf("storage.DeleteOrderObjectAsync(", StringComparison.Ordinal);
        var list = step.IndexOf("storage.ListOrderObjectKeysAsync(", StringComparison.Ordinal);
        var record = step.IndexOf("InsertRecordsSql", step.IndexOf("RunAsync(", StringComparison.Ordinal), StringComparison.Ordinal);
        var audit = step.IndexOf("PrivacyRetentionAuditActions.PhotosErased", StringComparison.Ordinal);
        Assert.True(list > 0 && delete > list, "The step lists the order's objects, then deletes them.");
        Assert.True(record > delete, "The records are inserted only after every deletion.");
        Assert.True(audit > record, "The audit row follows the records.");
        Assert.Equal(1, Count(step, "storage.DeleteOrderObjectAsync("));
        Assert.DoesNotContain("Log", step, StringComparison.Ordinal);
        Assert.DoesNotContain("OpenReadAsync", step, StringComparison.Ordinal);
        Assert.DoesNotContain("DeleteQuarantineAsync", step, StringComparison.Ordinal);
    }

    [Fact]
    public void The_photo_term_leaves_room_for_the_pilot_blob_soft_delete_pinned_to_platform_bicep()
    {
        // AI-24 photo_term_guard: 330 + 30 + 5 <= 365.
        Assert.Equal(330, PrivacyRetentionTerms.PhotoDays);
        Assert.Equal(30, PrivacyRetentionTerms.PhotoSoftDeleteDays);
        Assert.Equal(5, PrivacyRetentionTerms.PhotoTermMarginDays);
        Assert.True(
            PrivacyRetentionTerms.PhotoDays + PrivacyRetentionTerms.PhotoSoftDeleteDays + PrivacyRetentionTerms.PhotoTermMarginDays <= 365);

        // The guard assumes the pilot's soft delete: a deleted photo stays recoverable PhotoSoftDeleteDays more, and
        // versioning (which would keep earlier versions without that bound) stays off. Changing platform.bicep fails here.
        var bicep = File.ReadAllText(TestRepository.GetPath("deploy/azure/pilot/platform.bicep")).ReplaceLineEndings("\n");
        var service = bicep[bicep.IndexOf("resource blobService 'Microsoft.Storage/storageAccounts/blobServices@", StringComparison.Ordinal)..];
        service = service[..service.IndexOf("\n}\n", StringComparison.Ordinal)];
        Assert.Matches(@"\n    isVersioningEnabled: false\n", service);
        foreach (var policy in new[] { "deleteRetentionPolicy", "containerDeleteRetentionPolicy" })
        {
            var match = Regex.Match(service, $@"\n    {policy}: \{{\n      enabled: (?<enabled>\w+)\n      days: (?<days>\d+)\n    \}}\n");
            Assert.True(match.Success, $"{policy} is not the fixed block the photo term guard reads.");
            Assert.Equal("true", match.Groups["enabled"].Value);
            Assert.Equal(PrivacyRetentionTerms.PhotoSoftDeleteDays, int.Parse(match.Groups["days"].Value, System.Globalization.CultureInfo.InvariantCulture));
        }

        Assert.Equal(1, Count(bicep, "resource blobService 'Microsoft.Storage/storageAccounts/blobServices@"));
        Assert.DoesNotContain("allowPermanentDelete: true", bicep, StringComparison.Ordinal);
    }

    [Fact]
    public void The_worker_composes_the_step_after_the_custody_composition_with_the_validation_pass_and_the_api_never_does()
    {
        var worker = File.ReadAllText(TestRepository.GetPath("src/Paqueteria.Worker/Program.cs")).ReplaceLineEndings("\n");
        var custody = worker.IndexOf("builder.Services.AddCustodyInfrastructure(\n    builder.Configuration,\n    builder.Environment,\n    addValidationWorker: true);", StringComparison.Ordinal);
        var job = worker.IndexOf("builder.Services.AddPrivacyRetention(builder.Configuration);", StringComparison.Ordinal);
        var step = worker.IndexOf("builder.Services.AddCustodyPrivacyRetention(builder.Configuration);", StringComparison.Ordinal);
        Assert.True(custody > 0 && job > custody && step > job);
        Assert.Equal(1, Count(worker, "AddCustodyPrivacyRetention("));
        foreach (var path in new[] { "src/Paqueteria.Api/Program.cs" })
        {
            Assert.DoesNotContain("AddCustodyPrivacyRetention", File.ReadAllText(TestRepository.GetPath(path)), StringComparison.Ordinal);
        }
    }

    private static string Prefixed(string text, string prefix) =>
        string.Concat(text.TrimEnd('\n').Split('\n').Select(line => prefix + line + "\n"));

    private static int Count(string value, string fragment) => value.Split(fragment, StringSplitOptions.None).Length - 1;

    private static IEnumerable<(string Path, string Text)> SourceFiles(string relativeRoot) =>
        Directory.EnumerateFiles(TestRepository.GetPath(relativeRoot), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                           !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(path => (Path.GetRelativePath(TestRepository.GetPath("."), path).Replace('\\', '/'), File.ReadAllText(path)));

    /// <summary>A statement on the table at the start of a line, outside a <c>--</c> comment.</summary>
    [GeneratedRegex(@"(?m)^(?:CREATE TABLE custody\.proof_object_erasures|GRANT [A-Z, ]+ ON custody\.proof_object_erasures|REVOKE ALL ON custody\.proof_object_erasures|CREATE TRIGGER proof_object_erasures_)")]
    private static partial Regex UncommentedErasureDdl();

    [GeneratedRegex(@"(?i)(UPDATE\s+custody\.proof_object_erasures|DELETE\s+FROM\s+custody\.proof_object_erasures|TRUNCATE\s+(TABLE\s+)?custody\.proof_object_erasures)")]
    private static partial Regex ErasureMutation();
}
