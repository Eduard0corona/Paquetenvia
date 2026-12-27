using System.Text.RegularExpressions;
using Orders.Application.Orders;
using Orders.Domain;
using Orders.Infrastructure.Persistence.Migrations;
using Paqueteria.ArchitectureTests.Architecture;
using Paqueteria.Infrastructure.Database.Baseline;

namespace Paqueteria.ArchitectureTests;

/// <summary>
/// ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 (AI-08 OPS-006 part G): AI-06 and AI-18 carry the Orders lane step's DDL
/// and grants byte for byte (declared, commented: the lane installs them), with deployment assertion 46; the baseline
/// assertions expect its policy, triggers and privileges; the migrator points the Orders lane at the step and still
/// checks the consent step; only the ORD-002 transition service writes a row, only the OPS-006 retention step of part H
/// reads (the order and owner ids) and deletes, and no runtime code reads the ciphertext or changes a row; the Worker
/// composes that step after the Orders composition it reuses; the Key Vault call is made between the two passes, never
/// inside one; and the DRIVER codes are the AI-04 ones.
/// </summary>
public sealed partial class OrderTransitionReasonArchitectureTests
{
    private const string ServicePath = "src/Modules/Orders/Orders.Infrastructure/Orders/PostgreSqlOrderTransitionService.cs";
    private const string RetentionStepPath =
        "src/Modules/Orders/Orders.Infrastructure/Retention/OrderTransitionReasonRetentionStep.cs";

    [Fact]
    public void AI06_and_AI18_declare_the_lane_step_byte_for_byte_and_only_in_comments()
    {
        var schema = File.ReadAllText(TestRepository.GetPath("docs/normative/v0.6/database/AI-06_SCHEMA.sql"));
        var table = Prefixed(AddOrderTransitionReasons.TableDdl, "--   ");
        Assert.Equal(1, Count(schema, table));
        var declared = schema.IndexOf(table, StringComparison.Ordinal);
        Assert.True(schema.IndexOf("CREATE INDEX order_events_actor_status_time_idx", StringComparison.Ordinal) < declared);
        Assert.True(declared < schema.IndexOf("-- TRK-002-AUTO-LINK: a link is derived", StringComparison.Ordinal));
        Assert.DoesNotMatch(UncommentedReasonDdl(), schema);
        Assert.Contains(AddOrderTransitionReasons.MigrationId, schema, StringComparison.Ordinal);

        var roles = File.ReadAllText(TestRepository.GetPath("docs/normative/v0.6/database/AI-18_DATABASE_ROLE_MODEL.sql"));
        Assert.Equal(1, Count(roles, Prefixed(AddOrderTransitionReasons.GrantsDdl, "--      ")));
        Assert.DoesNotMatch(UncommentedReasonDdl(), roles);
        Assert.Contains(
            "\n-- 46. once the Orders lane step 20261226000500_AddOrderTransitionReasons (ORDER-TRANSITION-REASON-ERASABLE-2026-12-26) is recorded, orders.order_transition_reasons is owned by paqueteria_migrator,",
            roles.ReplaceLineEndings("\n"),
            StringComparison.Ordinal);

        var up = AddOrderTransitionReasons.RenderUpSql();
        Assert.Contains(AddOrderTransitionReasons.TableDdl.TrimEnd('\n'), up, StringComparison.Ordinal);
        Assert.Contains(AddOrderTransitionReasons.GrantsDdl.TrimEnd('\n'), up, StringComparison.Ordinal);
        Assert.DoesNotContain("{{", up, StringComparison.Ordinal);
        Assert.Contains(AddOrderTransitionReasons.DowngradeBlockedMessage, AddOrderTransitionReasons.DownSql, StringComparison.Ordinal);
        Assert.Equal("ORDER-TRANSITION-REASON-ERASABLE-2026-12-26", AddOrderTransitionReasons.DecisionId);
    }

    [Fact]
    public void The_baseline_assertions_expect_exactly_the_policy_triggers_and_grants_of_the_lane_step()
    {
        var sql = DatabaseBaselineAssertions.OrderTransitionReasonsAssertionSql;
        Assert.Contains(AddOrderTransitionReasons.PolicyExpression, sql, StringComparison.Ordinal);
        Assert.Contains("order_transition_reasons_no_update", sql, StringComparison.Ordinal);
        Assert.Contains("order_transition_reasons_match_event", sql, StringComparison.Ordinal);
        Assert.Contains("to_regclass('orders.order_transition_reasons')", sql, StringComparison.Ordinal);
        Assert.Contains("'paqueteria_retention_executor'", sql, StringComparison.Ordinal);
        Assert.Contains("a.attname IN ('order_event_id','order_id','owner_org_id')", sql, StringComparison.Ordinal);
        var assertions = File.ReadAllText(TestRepository.GetPath(
            "src/BuildingBlocks/Paqueteria.Infrastructure/Database/Baseline/DatabaseBaselineAssertions.cs"));
        Assert.Contains(
            "activeTransaction,\n                OrderTransitionReasonsAssertionSql,\n                cancellationToken)",
            assertions.ReplaceLineEndings("\n"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void The_migrator_points_the_orders_lane_at_the_step_and_still_checks_the_consent_and_read_index_steps()
    {
        var coordinator = File.ReadAllText(TestRepository.GetPath("tools/Paqueteria.DatabaseMigrator/ModuleMigrationCoordinator.cs"))
            .ReplaceLineEndings("\n");
        Assert.Contains(
            "(\"Orders\", \"__ef_migrations_history_orders\", AddOrderTransitionReasons.MigrationId,",
            coordinator,
            StringComparison.Ordinal);
        Assert.Contains("\"Orders\" => IsOrderTransitionReasonsSource(source)", coordinator, StringComparison.Ordinal);
        Assert.Contains(
            "\"src/Modules/Orders/Orders.Infrastructure/Persistence/Migrations/20261023000200_AddRecipientNoticeConsents.cs\",\n            IsRecipientNoticeConsentsSource);",
            coordinator,
            StringComparison.Ordinal);
        Assert.Contains("AddOrderReadIndexes.MigrationId", coordinator, StringComparison.Ordinal);
        Assert.True(File.Exists(TestRepository.GetPath(
            "src/Modules/Orders/Orders.Infrastructure/Persistence/Migrations/20261226000500_AddOrderTransitionReasons.cs")));
    }

    [Fact]
    public void Only_the_transition_service_writes_a_row_only_the_retention_step_deletes_and_none_reads_the_ciphertext()
    {
        var runtime = SourceFiles("src")
            .Where(file => !file.Path.Contains("/Migrations/", StringComparison.Ordinal) &&
                           !file.Path.Contains("/Database/Baseline/", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(
            [ServicePath],
            runtime.Where(file => file.Text.Contains("INSERT INTO orders.order_transition_reasons", StringComparison.OrdinalIgnoreCase))
                .Select(file => file.Path));
        // AI-08 OPS-006 part H: the one statement that removes rows and the one that reads them are the retention step's.
        Assert.Equal([RetentionStepPath], runtime.Where(file => ReasonMutation().IsMatch(file.Text)).Select(file => file.Path));
        Assert.Equal([RetentionStepPath], runtime.Where(file => ReasonRead().IsMatch(file.Text)).Select(file => file.Path));
        var step = File.ReadAllText(TestRepository.GetPath(RetentionStepPath));
        Assert.Equal(
            ["DELETE FROM orders.order_transition_reasons"],
            ReasonMutation().Matches(step).Select(match => match.Value));
        Assert.Single(ReasonRead().Matches(step));
        // The Worker holds SELECT on order_event_id, order_id and owner_org_id only: the step never names another column.
        Assert.DoesNotContain("reason_ciphertext", step, StringComparison.Ordinal);
        Assert.DoesNotContain("pii_key_version", step, StringComparison.Ordinal);
        Assert.DoesNotContain("r.*", step, StringComparison.Ordinal);
        Assert.All(
            Regex.Matches(step, @"\br\.([a-z_]+)").Select(match => match.Groups[1].Value),
            column => Assert.Contains(column, new[] { "order_event_id", "order_id", "owner_org_id" }));
        Assert.DoesNotContain("pg_advisory", step, StringComparison.Ordinal);
        // The one INSERT names every value and returns nothing: paqueteria_app holds INSERT only.
        var service = File.ReadAllText(TestRepository.GetPath(ServicePath));
        var insert = service[service.IndexOf("INSERT INTO orders.order_transition_reasons", StringComparison.Ordinal)..];
        insert = string.Concat(insert[..insert.IndexOf("\"\"\"", StringComparison.Ordinal)].Where(c => !char.IsWhiteSpace(c)));
        Assert.Contains("(order_event_id,order_id,owner_org_id,reason_ciphertext,pii_key_version)", insert, StringComparison.Ordinal);
        Assert.DoesNotContain("RETURNING", insert, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_worker_composes_the_retention_step_once_after_the_orders_composition_it_reuses()
    {
        var worker = File.ReadAllText(TestRepository.GetPath("src/Paqueteria.Worker/Program.cs")).ReplaceLineEndings("\n");
        Assert.Equal(1, Count(worker, "AddOrdersPrivacyRetention("));
        var orders = worker.IndexOf("builder.Services.AddOrdersAutoClose(builder.Configuration);", StringComparison.Ordinal);
        var job = worker.IndexOf("builder.Services.AddPrivacyRetention(builder.Configuration);", StringComparison.Ordinal);
        var step = worker.IndexOf("builder.Services.AddOrdersPrivacyRetention(builder.Configuration);", StringComparison.Ordinal);
        Assert.True(orders > 0 && job > 0 && step > orders && step > job, "The step follows the Orders composition and the job.");
        Assert.DoesNotContain(
            "AddOrdersPrivacyRetention",
            File.ReadAllText(TestRepository.GetPath("src/Paqueteria.Api/Program.cs")),
            StringComparison.Ordinal);
    }

    [Fact]
    public void The_reason_is_protected_between_the_two_passes_never_inside_one_and_never_logged()
    {
        var service = File.ReadAllText(TestRepository.GetPath(ServicePath)).ReplaceLineEndings("\n");
        Assert.Equal(1, Count(service, "reasonProtector.ProtectAsync("));
        var entry = service[service.IndexOf("private async Task<OrderResult> TransitionAsActorAsync(", StringComparison.Ordinal)..];
        entry = entry[..entry.IndexOf("private Task<TransitionPassOutcome> RunPassAsync(", StringComparison.Ordinal)];
        var check = entry.IndexOf("TransitionPass.Check", StringComparison.Ordinal);
        var protect = entry.IndexOf("await ProtectReasonAsync(", StringComparison.Ordinal);
        var write = entry.IndexOf("TransitionPass.Write,\n                    command,", StringComparison.Ordinal);
        Assert.True(check > 0 && protect > check && write > protect, "First pass, protection, writing pass, in that order.");
        Assert.Contains("commits, releasing both", entry, StringComparison.Ordinal);

        // Inside a pass (the transaction body) nothing protects; the pass only receives what was protected.
        var pass = service[service.IndexOf("private async Task<TransitionPassOutcome> TransitionWithinTransactionAsync(", StringComparison.Ordinal)..];
        Assert.DoesNotContain("ProtectReasonAsync(", pass, StringComparison.Ordinal);
        Assert.DoesNotContain("reasonProtector", pass, StringComparison.Ordinal);
        Assert.DoesNotContain("ILogger", service, StringComparison.Ordinal);
        // The typed reason never reaches a payload: reason_redacted is written only for a fixed text.
        Assert.Contains("reasonHandling == OrderTransitionReasonHandling.FixedText", service, StringComparison.Ordinal);
    }

    [Fact]
    public void The_driver_codes_are_exactly_the_AI04_driver_reason_codes_of_the_fourteen_driver_edges()
    {
        var domain = File.ReadAllText(TestRepository.GetPath("docs/normative/v0.6/specs/AI-04_DOMAIN_MODEL.yaml"))
            .ReplaceLineEndings("\n");
        var block = domain[domain.IndexOf("  driver_reason_codes:\n", StringComparison.Ordinal)..];
        block = block[block.IndexOf("    codes:\n", StringComparison.Ordinal)..];
        var declared = new Dictionary<(string, string), string>();
        var source = string.Empty;
        foreach (var line in block.Split('\n').Skip(1))
        {
            var sourceMatch = Regex.Match(line, "^ {6}([A-Z_]+):$");
            var edgeMatch = Regex.Match(line, "^ {8}([A-Z_]+): ([A-Z_]+)$");
            if (sourceMatch.Success)
            {
                source = sourceMatch.Groups[1].Value;
            }
            else if (edgeMatch.Success)
            {
                declared[(source, edgeMatch.Groups[1].Value)] = edgeMatch.Groups[2].Value;
            }
            else if (line.Length > 0 && !line.StartsWith("      ", StringComparison.Ordinal))
            {
                break;
            }
        }

        Assert.Equal(14, declared.Count);
        Assert.Equal(
            declared.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key.Item1}->{pair.Key.Item2}={pair.Value}"),
            OrderTransitionDriverReasonCodes.Codes
                .Select(pair => (Source: pair.Key.Source.ToContractValue(), Target: pair.Key.Target.ToContractValue(), pair.Value))
                .OrderBy(edge => (edge.Source, edge.Target))
                .Select(edge => $"{edge.Source}->{edge.Target}={edge.Value}"));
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
    [GeneratedRegex(@"(?m)^(?:CREATE TABLE orders\.order_transition_reasons|GRANT [A-Z, ()_]+ ON orders\.order_transition_reasons|REVOKE ALL ON orders\.order_transition_reasons|CREATE TRIGGER order_transition_reasons_)")]
    private static partial Regex UncommentedReasonDdl();

    [GeneratedRegex(@"(?i)(UPDATE\s+orders\.order_transition_reasons|DELETE\s+FROM\s+orders\.order_transition_reasons|TRUNCATE\s+(TABLE\s+)?orders\.order_transition_reasons)")]
    private static partial Regex ReasonMutation();

    [GeneratedRegex(@"(?is)SELECT[^;]{0,400}?FROM\s+orders\.order_transition_reasons")]
    private static partial Regex ReasonRead();
}
