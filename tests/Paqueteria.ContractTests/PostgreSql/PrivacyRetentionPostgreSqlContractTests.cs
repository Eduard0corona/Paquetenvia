using System.Text.Json;
using Incidents.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using NpgsqlTypes;
using Organizations.Infrastructure.Persistence;
using Organizations.Infrastructure.Persistence.Migrations;
using Paqueteria.Application.Auditing;
using Paqueteria.Application.Privacy.Retention;
using Paqueteria.ContractTests.PostgreSql.Fixtures;
using Paqueteria.Infrastructure.Database;
using Paqueteria.Infrastructure.Database.Baseline;
using Paqueteria.Infrastructure.Privacy.Retention;
using Paqueteria.Infrastructure.Tenancy;

namespace Paqueteria.ContractTests.PostgreSql;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006) against real PostgreSQL: the Organizations lane step that installs
/// <c>security.list_retention_organizations(uuid, integer)</c>, and the Worker composition of the <c>privacy.retention</c>
/// job with its <c>incidents_descriptions</c> step (<c>AddPrivacyRetention</c> and <c>AddIncidentsPrivacyRetention</c>
/// with the least-privilege Worker login). Every step test calls the step for its own organizations only, with an
/// explicit clock, so other tests' rows never change its counts.
/// </summary>
[Collection(PostgreSqlContractCollection.Name)]
[Trait("Category", "PostgreSqlContract")]
public sealed class PrivacyRetentionPostgreSqlContractTests(PostgreSqlContractFixture fixture)
{
    private const string Function = AddPrivacyRetentionDiscovery.FunctionSignature;
    private const string Executor = AddPrivacyRetentionDiscovery.ExecutorRole;
    private const string HealthCheckName = "privacy_retention";
    private const string AuditAction = "privacy.retention.incident_descriptions_erased";
    private static readonly DateTimeOffset AsOf = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    [PostgreSqlContractFact]
    public async Task The_discovery_function_is_owned_by_the_retention_executor_and_executable_only_by_the_worker()
    {
        Assert.Equal(
            $"{Executor}|t|s|search_path=pg_catalog, organizations, pg_temp|" +
            $"{Executor}=X/{Executor},paqueteria_worker=X/{Executor}|SETOF uuid",
            await ScalarAsync<string>($"""
                SELECT concat_ws('|',pg_get_userbyid(p.proowner),p.prosecdef,p.provolatile,array_to_string(p.proconfig,','),
                  array_to_string(p.proacl,','),pg_get_function_result(p.oid))
                FROM pg_proc p WHERE p.oid='{Function}'::regprocedure
                """));
        Assert.Equal(
            "f|f|t|t|f",
            await ScalarAsync<string>($"""
                SELECT concat_ws('|',r.rolcanlogin,r.rolsuper,r.rolbypassrls,
                  has_function_privilege('paqueteria_worker','{Function}','EXECUTE'),
                  has_function_privilege('paqueteria_app','{Function}','EXECUTE'))
                FROM pg_roles r WHERE r.rolname='{Executor}'
                """));
        Assert.False(await ScalarAsync<bool>($"SELECT has_function_privilege('paqueteria_realtime','{Function}','EXECUTE')"));
        Assert.False(await ScalarAsync<bool>($"SELECT pg_has_role('paqueteria_worker','{Executor}','MEMBER')"));
        Assert.False(await ScalarAsync<bool>($"SELECT pg_has_role('paqueteria_app','{Executor}','MEMBER')"));
        Assert.Equal(
            "organizations.organizations.id:SELECT",
            await ScalarAsync<string>($"""
                SELECT string_agg(n.nspname || '.' || c.relname || '.' || a.attname || ':' || acl.privilege_type, ',')
                FROM pg_attribute a
                JOIN pg_class c ON c.oid=a.attrelid
                JOIN pg_namespace n ON n.oid=c.relnamespace
                CROSS JOIN LATERAL aclexplode(a.attacl) acl
                WHERE a.attacl IS NOT NULL AND acl.grantee='{Executor}'::regrole
                """));

        // The API runtime role cannot call it.
        await using (var connection = await fixture.AppDataSource.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await ExecuteAsync(connection, transaction, "SET LOCAL ROLE paqueteria_app;");
            var denied = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connection, transaction, $"SELECT * FROM security.list_retention_organizations(NULL,1)"));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }
    }

    [PostgreSqlContractFact]
    public async Task The_discovery_lists_every_organization_id_in_order_strictly_after_the_cursor_and_bounds_the_limit()
    {
        await using var first = new SyntheticOrderScenario(fixture);
        await first.InitializeAsync(createOrder: false);
        await using var second = new SyntheticOrderScenario(fixture);
        await second.InitializeAsync(createOrder: false);
        await ExecuteAdminAsync(
            "UPDATE organizations.organizations SET status='SUSPENDED' WHERE id=@org",
            ("org", second.OrganizationId));

        var all = await DiscoverAsWorkerAsync(null, AddPrivacyRetentionDiscovery.MaximumLimit);
        var expected = await AdminOrganizationIdsAsync(AddPrivacyRetentionDiscovery.MaximumLimit);
        Assert.Equal(expected, all);
        if (all.Count < AddPrivacyRetentionDiscovery.MaximumLimit)
        {
            // Whatever their status: a suspended organization still holds data whose term runs.
            Assert.Contains(first.OrganizationId, all);
            Assert.Contains(second.OrganizationId, all);
        }

        var cursor = all[0];
        var after = await DiscoverAsWorkerAsync(cursor, 1);
        Assert.Equal(all.Skip(1).Take(1), after);
        Assert.DoesNotContain(cursor, after);

        foreach (var limit in new int?[] { 0, -1, AddPrivacyRetentionDiscovery.MaximumLimit + 1, null })
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => DiscoverAsWorkerAsync(null, limit));
            Assert.Equal("22023", refused.SqlState);
            Assert.Equal(AddPrivacyRetentionDiscovery.LimitOutOfRange, refused.MessageText);
        }

        // Through the job's adapter, the same identifiers.
        await using var worker = CreateWorker();
        var discovery = worker.GetRequiredService<IPrivacyRetentionOrganizationDiscovery>();
        Assert.Equal(all.Take(5), await discovery.ListAsync(null, 5, CancellationToken.None));
    }

    [PostgreSqlContractFact]
    public async Task The_organizations_retention_step_goes_down_and_up_again_and_drops_only_its_function()
    {
        var connectionString = await fixture.CreateIsolatedDatabaseAsync("privretention");
        try
        {
            var baseline = await new DatabaseBaselineVerifier().VerifyAsync();
            await new DatabaseBaselineDeployer().ApplyAsync(baseline, connectionString);
            var coordinator = new ModuleMigrationCoordinator();
            await coordinator.ApplyAsync(connectionString, CancellationToken.None);
            Assert.True(await IsolatedScalarAsync<bool>(connectionString, $"SELECT to_regprocedure('{Function}') IS NOT NULL"));
            await AssertInstalledAsync(connectionString);

            await MigrateOrganizationsAsync(connectionString, VersionDispatchPoliciesPerOrganization.MigrationId);
            Assert.True(await IsolatedScalarAsync<bool>(connectionString, $"SELECT to_regprocedure('{Function}') IS NULL"));
            // The role and its AI-18 grant stay, inert without the function.
            Assert.True(await IsolatedScalarAsync<bool>(connectionString, $"""
                SELECT to_regrole('{Executor}') IS NOT NULL
                  AND has_column_privilege('{Executor}','organizations.organizations','id','SELECT')
                """));
            Assert.Equal("PENDING", (await coordinator.PlanAsync(connectionString, CancellationToken.None))
                .Single(state => state.Module == "Organizations").Status);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                Assert.False(await E002PrivacyRetentionStateReader.IsAppliedAsync(connection));
            }

            await coordinator.ApplyAsync(connectionString, CancellationToken.None);
            Assert.All(await coordinator.AssertAsync(connectionString, CancellationToken.None),
                state => Assert.Equal("APPLIED", state.Status));
            await AssertInstalledAsync(connectionString);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                Assert.True(await E002PrivacyRetentionStateReader.IsAppliedAsync(connection));
            }

            // The lane SQL refuses a pre-existing role that differs from the contract and changes nothing.
            await ExecuteIsolatedAsync(connectionString, $"ALTER ROLE {Executor} NOBYPASSRLS");
            var drifted = await Assert.ThrowsAsync<PostgresException>(
                () => ExecuteIsolatedAsync(connectionString, AddPrivacyRetentionDiscovery.UpSql));
            Assert.Contains("retention", drifted.MessageText, StringComparison.OrdinalIgnoreCase);
            await ExecuteIsolatedAsync(connectionString, $"ALTER ROLE {Executor} BYPASSRLS");
            await AssertInstalledAsync(connectionString);
        }
        finally
        {
            await fixture.DropIsolatedDatabaseAsync(connectionString);
        }
    }

    [PostgreSqlContractFact]
    public async Task The_health_check_is_healthy_when_disabled_and_when_the_worker_can_execute_the_discovery()
    {
        await using (var disabled = CreateWorker(enabled: false))
        {
            var report = await disabled.GetRequiredService<HealthCheckService>()
                .CheckHealthAsync(candidate => candidate.Name == HealthCheckName);
            Assert.Equal(HealthStatus.Healthy, report.Status);
        }

        await using var worker = CreateWorker();
        var ready = await worker.GetRequiredService<HealthCheckService>()
            .CheckHealthAsync(candidate => candidate.Name == HealthCheckName);
        Assert.Equal(HealthStatus.Healthy, ready.Status);
    }

    [PostgreSqlContractFact]
    public async Task Incident_descriptions_are_erased_from_the_ninetieth_day_counted_first_and_audited_once_per_order()
    {
        await using var scenario = await OrderAsync();
        var day89 = await InsertIncidentAsync(scenario, scenario.OrderId, "RESOLVED", AsOf.AddDays(-89));
        var day90 = await InsertIncidentAsync(scenario, scenario.OrderId, "REJECTED", AsOf.AddDays(-90));
        var day91 = await InsertIncidentAsync(scenario, scenario.OrderId, "RESOLVED", AsOf.AddDays(-91).AddTicks(-10));
        var day70 = await InsertIncidentAsync(scenario, scenario.OrderId, "RESOLVED", AsOf.AddDays(-70));
        var before = await IncidentRowsAsync(scenario.OrganizationId);
        await using var worker = CreateWorker();
        var step = Step(worker);

        // The dry run counts what is due and what comes due within 14 days, and changes and audits nothing.
        var dry = await step.RunAsync(Request(scenario.OrganizationId, dryRun: true), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(2, 1, 0, 0), Counts(dry));
        Assert.False(dry.Capped);
        Assert.Equal(before, await IncidentRowsAsync(scenario.OrganizationId));
        Assert.Equal(0L, await AuditCountAsync(scenario.OrganizationId));

        var erased = await step.RunAsync(Request(scenario.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(2, 1, 2, 0), Counts(erased));
        Assert.False(erased.Capped);
        Assert.Equal((false, false), await DescriptionAsync(day90));
        Assert.Equal((false, false), await DescriptionAsync(day91));
        Assert.Equal((true, true), await DescriptionAsync(day89));
        Assert.Equal((true, true), await DescriptionAsync(day70));

        // Only the description and its key changed.
        Assert.Equal(
            Without(before, day90, day91),
            Without(await IncidentRowsAsync(scenario.OrganizationId), day90, day91));
        Assert.Equal(
            Masked(before, day90, day91),
            Masked(await IncidentRowsAsync(scenario.OrganizationId), day90, day91));

        // One audit row for the order, no actor, codes and counts only.
        var audit = Assert.Single(await AuditRowsAsync(scenario.OrganizationId));
        Assert.Equal(("order", scenario.OrderId, (Guid?)null, (string?)null), (audit.EntityType, audit.EntityId, audit.ActorId, audit.RequestId));
        using (var payload = JsonDocument.Parse(audit.Payload))
        {
            Assert.Equal(
                new Dictionary<string, string>
                {
                    ["clock_at"] = AsOf.AddDays(-90).UtcDateTime.ToString(
                        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", System.Globalization.CultureInfo.InvariantCulture),
                    ["decision"] = "RETENTION-DELETIONS",
                    ["decision_date"] = "2026-12-26",
                    ["erased"] = "[\"INCIDENT_DESCRIPTION\"]",
                    ["incident_count"] = "2",
                    ["rule"] = "INCIDENT_CLOSED",
                    ["term_days"] = "90",
                },
                payload.RootElement.EnumerateObject().ToDictionary(
                    property => property.Name,
                    property => property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString()!
                        : property.Value.GetRawText()));
        }

        Assert.DoesNotContain(AuditPayloadRedactor.Replacement, audit.Payload, StringComparison.Ordinal);

        // A second run changes and audits nothing more; the 89th day comes the next day.
        var again = await step.RunAsync(Request(scenario.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(0, 1, 0, 0), Counts(again));
        Assert.Single(await AuditRowsAsync(scenario.OrganizationId));
        var nextDay = await step.RunAsync(Request(scenario.OrganizationId, asOf: AsOf.AddDays(1)), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(1, 0, 1, 0), Counts(nextDay));
        Assert.Equal((false, false), await DescriptionAsync(day89));
        Assert.Equal(2, (await AuditRowsAsync(scenario.OrganizationId)).Count);
    }

    [PostgreSqlContractFact]
    public async Task Resolution_reasons_are_erased_with_the_description_and_named_in_the_audit_only_when_held()
    {
        // INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26: the reason is erased by the same statement as the description,
        // and the audit names it only for the orders whose erased incidents held one.
        await using var scenario = await OrderAsync();
        var orders = await CloneOrdersAsync(scenario, 2);
        var withBoth = await InsertIncidentAsync(scenario, scenario.OrderId, "RESOLVED", AsOf.AddDays(-91), withReason: true);
        var preChange = await InsertIncidentAsync(scenario, scenario.OrderId, "REJECTED", AsOf.AddDays(-95));
        var descriptionOnly = await InsertIncidentAsync(scenario, orders[0], "RESOLVED", AsOf.AddDays(-92));
        var reasonOnly = await InsertIncidentAsync(
            scenario, orders[1], "REJECTED", AsOf.AddDays(-93), withDescription: false, withReason: true);
        var notDue = await InsertIncidentAsync(scenario, orders[1], "RESOLVED", AsOf.AddDays(-30), withReason: true);
        var erasedIds = new[] { withBoth, preChange, descriptionOnly, reasonOnly };
        var before = await IncidentRowsAsync(scenario.OrganizationId);
        Assert.Equal((true, true), await ReasonAsync(withBoth));
        Assert.Equal((false, false), await ReasonAsync(preChange));
        Assert.Equal((false, false), await DescriptionAsync(reasonOnly));
        await using var worker = CreateWorker();
        var step = Step(worker);

        var dry = await step.RunAsync(Request(scenario.OrganizationId, dryRun: true), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(4, 0, 0, 0), Counts(dry));
        Assert.Equal(before, await IncidentRowsAsync(scenario.OrganizationId));
        Assert.Equal(0L, await AuditCountAsync(scenario.OrganizationId));

        var erased = await step.RunAsync(Request(scenario.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(4, 0, 4, 0), Counts(erased));
        foreach (var incident in erasedIds)
        {
            Assert.Equal((false, false), await DescriptionAsync(incident));
            Assert.Equal((false, false), await ReasonAsync(incident));
        }

        Assert.Equal((true, true), await DescriptionAsync(notDue));
        Assert.Equal((true, true), await ReasonAsync(notDue));

        // Only the description, the reason and their keys changed.
        Assert.Equal(Without(before, erasedIds), Without(await IncidentRowsAsync(scenario.OrganizationId), erasedIds));
        Assert.Equal(Masked(before, erasedIds), Masked(await IncidentRowsAsync(scenario.OrganizationId), erasedIds));

        var audits = (await AuditRowsAsync(scenario.OrganizationId)).ToDictionary(row => row.EntityId);
        Assert.Equal(3, audits.Count);
        foreach (var (order, codes, count) in new[]
                 {
                     (scenario.OrderId, new[] { "INCIDENT_DESCRIPTION", "INCIDENT_RESOLUTION_REASON" }, 2),
                     (orders[0], new[] { "INCIDENT_DESCRIPTION" }, 1),
                     (orders[1], new[] { "INCIDENT_RESOLUTION_REASON" }, 1),
                 })
        {
            var audit = audits[order];
            Assert.Equal(("order", (Guid?)null), (audit.EntityType, audit.ActorId));
            using var payload = JsonDocument.Parse(audit.Payload);
            Assert.Equal(codes, payload.RootElement.GetProperty("erased").EnumerateArray().Select(code => code.GetString()!));
            Assert.Equal(count, payload.RootElement.GetProperty("incident_count").GetInt32());
            Assert.Equal("INCIDENT_CLOSED", payload.RootElement.GetProperty("rule").GetString());
            Assert.DoesNotContain("resolution_reason", audit.Payload, StringComparison.Ordinal);
            Assert.DoesNotContain(AuditPayloadRedactor.Replacement, audit.Payload, StringComparison.Ordinal);
        }

        // A second run changes and audits nothing more.
        var again = await step.RunAsync(Request(scenario.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(0, 0, 0, 0), Counts(again));
        Assert.Equal(3, (await AuditRowsAsync(scenario.OrganizationId)).Count);
    }

    [PostgreSqlContractFact]
    public async Task An_open_claim_or_an_open_or_investigating_incident_holds_the_erasure_until_it_ends()
    {
        // The closed incidents also hold a resolution reason (INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26): a hold
        // keeps it exactly as it keeps the description.
        await using var claim = await OrderAsync("CLAIM_OPEN");
        var claimed = await InsertIncidentAsync(claim, claim.OrderId, "RESOLVED", AsOf.AddDays(-200), withReason: true);
        await using var open = await OrderAsync();
        var openResolved = await InsertIncidentAsync(open, open.OrderId, "RESOLVED", AsOf.AddDays(-200), withReason: true);
        var stillOpen = await InsertIncidentAsync(open, open.OrderId, "OPEN", null);
        await using var investigating = await OrderAsync();
        var investigatingResolved = await InsertIncidentAsync(
            investigating, investigating.OrderId, "REJECTED", AsOf.AddDays(-200), withReason: true);
        var underInvestigation = await InsertIncidentAsync(investigating, investigating.OrderId, "INVESTIGATING", null);
        await using var worker = CreateWorker();
        var step = Step(worker);

        foreach (var held in new[] { claim, open, investigating })
        {
            var result = await step.RunAsync(Request(held.OrganizationId), CancellationToken.None);
            Assert.Equal(PrivacyRetentionCounts.None, Counts(result));
            Assert.Equal(0L, await AuditCountAsync(held.OrganizationId));
        }

        Assert.Equal((true, true), await DescriptionAsync(claimed));
        Assert.Equal((true, true), await DescriptionAsync(openResolved));
        Assert.Equal((true, true), await DescriptionAsync(investigatingResolved));
        Assert.Equal((true, true), await DescriptionAsync(stillOpen));
        Assert.Equal((true, true), await DescriptionAsync(underInvestigation));
        foreach (var heldReason in new[] { claimed, openResolved, investigatingResolved })
        {
            Assert.Equal((true, true), await ReasonAsync(heldReason));
        }

        // The holds end: the claim is resolved and the open incidents are decided today. The erasure runs at the first
        // cycle after, adding no time; the incidents decided today are not due.
        await ExecuteAdminAsync("UPDATE orders.orders SET status='CLAIM_RESOLVED' WHERE id=@order", ("order", claim.OrderId));
        await ExecuteAdminAsync(
            "UPDATE incidents.incidents SET status='RESOLVED',resolved_at=@at WHERE id = ANY(@ids)",
            ("at", AsOf.AddHours(-1)),
            ("ids", new[] { stillOpen, underInvestigation }));
        foreach (var released in new[] { claim, open, investigating })
        {
            var result = await step.RunAsync(Request(released.OrganizationId), CancellationToken.None);
            Assert.Equal(new PrivacyRetentionCounts(1, 0, 1, 0), Counts(result));
            Assert.Equal(1L, await AuditCountAsync(released.OrganizationId));
        }

        Assert.Equal((false, false), await DescriptionAsync(claimed));
        Assert.Equal((false, false), await DescriptionAsync(openResolved));
        Assert.Equal((false, false), await DescriptionAsync(investigatingResolved));
        Assert.Equal((true, true), await DescriptionAsync(stillOpen));
        Assert.Equal((true, true), await DescriptionAsync(underInvestigation));
        foreach (var releasedReason in new[] { claimed, openResolved, investigatingResolved })
        {
            Assert.Equal((false, false), await ReasonAsync(releasedReason));
        }
    }

    [PostgreSqlContractFact]
    public async Task Each_organization_erases_only_the_incidents_it_owns_in_its_own_tenant_transaction()
    {
        // Disposed in reverse: the owner's order, which the other organization operates, goes first.
        await using var other = await OrderAsync();
        await using var owner = await OrderAsync();
        // The other organization operates an order of the owner: its incident belongs to the owner's pass only.
        await ExecuteAdminAsync("UPDATE orders.orders SET operator_org_id=@operator WHERE id=@order",
            ("operator", other.OrganizationId), ("order", owner.OrderId));
        var operated = await InsertIncidentAsync(owner, owner.OrderId, "RESOLVED", AsOf.AddDays(-120), other.OrganizationId);
        var foreign = await InsertIncidentAsync(other, other.OrderId, "RESOLVED", AsOf.AddDays(-120));
        await using var worker = CreateWorker();
        var step = Step(worker);

        var asOperator = await step.RunAsync(Request(other.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(1, 0, 1, 0), Counts(asOperator));
        Assert.Equal((true, true), await DescriptionAsync(operated));
        Assert.Equal((false, false), await DescriptionAsync(foreign));
        Assert.Equal(other.OrderId, Assert.Single(await AuditRowsAsync(other.OrganizationId)).EntityId);
        Assert.Equal(0L, await AuditCountAsync(owner.OrganizationId));

        var asOwner = await step.RunAsync(Request(owner.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(1, 0, 1, 0), Counts(asOwner));
        Assert.Equal((false, false), await DescriptionAsync(operated));
        Assert.Equal(owner.OrderId, Assert.Single(await AuditRowsAsync(owner.OrganizationId)).EntityId);
    }

    [PostgreSqlContractFact]
    public async Task The_step_works_in_bounded_batches_of_orders_and_reports_the_work_it_left()
    {
        await using var scenario = await OrderAsync();
        var orders = new[] { scenario.OrderId }.Concat(await CloneOrdersAsync(scenario, 2)).Order().ToArray();
        var incidents = new List<Guid>();
        foreach (var order in orders)
        {
            incidents.Add(await InsertIncidentAsync(scenario, order, "RESOLVED", AsOf.AddDays(-100)));
        }

        await using var worker = CreateWorker();
        var step = Step(worker);
        var capped = await step.RunAsync(Request(scenario.OrganizationId, batchSize: 1, maxBatches: 2), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(3, 0, 2, 0), Counts(capped));
        Assert.True(capped.Capped);
        Assert.Equal(
            orders.Take(2).Order(),
            (await AuditRowsAsync(scenario.OrganizationId)).Select(row => row.EntityId).Order());

        var drained = await step.RunAsync(Request(scenario.OrganizationId, batchSize: 1, maxBatches: 2), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(1, 0, 1, 0), Counts(drained));
        Assert.False(drained.Capped);
        foreach (var incident in incidents)
        {
            Assert.Equal((false, false), await DescriptionAsync(incident));
        }

        Assert.Equal(3, (await AuditRowsAsync(scenario.OrganizationId)).Count);
    }

    [PostgreSqlContractFact]
    public async Task A_failed_audit_write_rolls_the_erasure_back()
    {
        await using var scenario = await OrderAsync();
        var incident = await InsertIncidentAsync(scenario, scenario.OrderId, "RESOLVED", AsOf.AddDays(-100));
        await using var worker = CreateWorker(services => services.AddScoped<IAppendOnlyAuditWriter, FailingAuditWriter>());
        var step = Step(worker);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => step.RunAsync(Request(scenario.OrganizationId), CancellationToken.None));

        Assert.Equal((true, true), await DescriptionAsync(incident));
        Assert.Equal(0L, await AuditCountAsync(scenario.OrganizationId));
    }

    [PostgreSqlContractFact]
    public async Task The_dry_run_cycle_ends_failed_while_records_are_due_and_changes_nothing()
    {
        await using var scenario = await OrderAsync();
        var incident = await InsertIncidentAsync(scenario, scenario.OrderId, "RESOLVED", DateTimeOffset.UtcNow.AddDays(-100));
        await using var worker = CreateWorker();
        var job = worker.GetRequiredService<PrivacyRetentionJob>();

        var failed = await Assert.ThrowsAsync<PrivacyRetentionCycleException>(() => job.RunOnceAsync(CancellationToken.None));
        Assert.StartsWith("DRY_RUN_RECORDS_DUE: ", failed.Message, StringComparison.Ordinal);
        Assert.Equal((true, true), await DescriptionAsync(incident));
        Assert.Equal(0L, await AuditCountAsync(scenario.OrganizationId));
    }

    private ServiceProvider CreateWorker(Action<IServiceCollection>? configure = null, bool enabled = true)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:PaqueteriaWorker"] = fixture.WorkerConnectionString,
                ["PrivacyRetention:Enabled"] = enabled ? "true" : "false",
                ["PrivacyRetention:OrganizationPageSize"] = "1000",
            })
            .Build();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration);
        configure?.Invoke(services);
        services.AddPrivacyRetention(configuration);
        services.AddIncidentsPrivacyRetention(configuration);
        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true,
        });
    }

    private static IPrivacyRetentionStep Step(IServiceProvider worker)
    {
        var step = Assert.Single(worker.GetServices<IPrivacyRetentionStep>());
        Assert.Equal("incidents_descriptions", step.Name);
        Assert.Equal([PrivacyRetentionRules.IncidentClosed], step.Rules);
        return step;
    }

    private static PrivacyRetentionStepRequest Request(
        Guid organizationId,
        bool dryRun = false,
        DateTimeOffset? asOf = null,
        int batchSize = 200,
        int maxBatches = 10) =>
        new(organizationId, asOf ?? AsOf, dryRun, batchSize, 20, maxBatches);

    private static PrivacyRetentionCounts Counts(PrivacyRetentionStepResult result) =>
        Assert.Single(result.ByRule, pair => pair.Key == PrivacyRetentionRules.IncidentClosed).Value;

    private async Task<SyntheticOrderScenario> OrderAsync(string status = "CLOSED")
    {
        var scenario = new SyntheticOrderScenario(fixture);
        try
        {
            await scenario.InitializeAsync(status);
            return scenario;
        }
        catch
        {
            await scenario.DisposeAsync();
            throw;
        }
    }

    private static async Task<Guid[]> CloneOrdersAsync(SyntheticOrderScenario scenario, int count)
    {
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        await scenario.ExecuteAdminAsync(
            """
            WITH source AS (
              SELECT o.*, q.request_snapshot_redacted, q.breakdown, q.input_hash, q.expires_at
              FROM orders.orders o JOIN pricing.quotes q ON q.id=o.quote_id WHERE o.id=@order
            ), wanted AS (
              SELECT id, gen_random_uuid() AS quote_id FROM unnest(@ids::uuid[]) AS t(id)
            ), quotes AS (
              INSERT INTO pricing.quotes(
                id,owner_org_id,city_id,origin_location_id,destination_location_id,service_type,pricing_tier,consolidated_route,
                subtotal_cents,discount_cents,tax_cents,total_cents,minimum_total_cents_snapshot,currency,pricing_policy_version,
                request_snapshot_redacted,package_snapshot,breakdown,input_hash,status,expires_at)
              SELECT w.quote_id,s.owner_org_id,s.city_id,s.origin_location_id,s.destination_location_id,s.service_type,s.pricing_tier,
                s.consolidated_route,s.subtotal_cents,s.discount_cents,s.tax_cents,s.total_cents,s.minimum_total_cents_snapshot,
                s.currency,s.pricing_policy_version,s.request_snapshot_redacted,s.package_snapshot,s.breakdown,s.input_hash,
                'ACTIVE',s.expires_at
              FROM wanted w CROSS JOIN source s
              RETURNING id
            )
            INSERT INTO orders.orders(
              id,public_id,quote_id,owner_org_id,operator_org_id,city_id,origin_location_id,destination_location_id,service_type,
              pricing_tier,consolidated_route,payer_type,status,subtotal_cents,discount_cents,tax_cents,total_cents,
              minimum_total_cents_snapshot,currency,pricing_policy_version,package_snapshot,cod_expected_cents,version)
            SELECT w.id,'PRIVRET-' || replace(w.id::text,'-',''),w.quote_id,s.owner_org_id,s.operator_org_id,s.city_id,
              s.origin_location_id,s.destination_location_id,s.service_type,s.pricing_tier,s.consolidated_route,s.payer_type,
              s.status,s.subtotal_cents,s.discount_cents,s.tax_cents,s.total_cents,s.minimum_total_cents_snapshot,s.currency,
              s.pricing_policy_version,s.package_snapshot,s.cod_expected_cents,1
            FROM wanted w CROSS JOIN source s
            WHERE EXISTS (SELECT 1 FROM quotes q WHERE q.id=w.quote_id);
            """,
            SyntheticOrderScenario.P("order", scenario.OrderId),
            new NpgsqlParameter<Guid[]>("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { TypedValue = ids });
        return ids;
    }

    /// <summary>
    /// An incident with a synthetic description ciphertext and key version (unless <paramref name="withDescription"/> is
    /// false), a synthetic resolution reason and its key version when <paramref name="withReason"/> is true (a closed
    /// incident only), and the evidence INC-001 requires.
    /// </summary>
    private static async Task<Guid> InsertIncidentAsync(
        SyntheticOrderScenario scenario,
        Guid orderId,
        string status,
        DateTimeOffset? resolvedAt,
        Guid? operatorOrganizationId = null,
        bool withDescription = true,
        bool withReason = false)
    {
        var incidentId = Guid.NewGuid();
        var uploadId = Guid.NewGuid();
        var proofId = Guid.NewGuid();
        await scenario.ExecuteAdminAsync(
            """
            INSERT INTO custody.proof_upload_sessions(
              id,order_id,owner_org_id,requested_by,object_key_quarantine,
              expected_content_type,maximum_bytes,status,expires_at)
            VALUES (
              @upload,@order,@org,@user,@quarantine,'image/jpeg',1024,'READY',clock_timestamp()+interval '1 day');
            INSERT INTO custody.proofs(
              id,order_id,owner_org_id,operator_org_id,upload_session_id,proof_type,object_key,sha256,
              content_type,size_bytes,captured_at,created_by)
            VALUES (
              @proof,@order,@org,@operator,@upload,'DELIVERY_PHOTO',@object_key,
              decode(repeat('04',32),'hex'),'image/jpeg',100,clock_timestamp(),@user);
            INSERT INTO incidents.incidents(
              id,order_id,owner_org_id,operator_org_id,incident_type,severity,status,custody_acquired,
              description_ciphertext,pii_key_version,reason_code,next_action,occurred_at,sla_due_at,created_by,created_at,
              resolved_at,resolution_reason_ciphertext,resolution_reason_pii_key_version)
            VALUES (
              @incident,@order,@org,@operator,'SYNTHETIC','LOW',@status,false,
              CASE WHEN @with_description THEN decode('0a0b0c','hex') END,
              CASE WHEN @with_description THEN 'synthetic-v1' END,'RECIPIENT_ABSENT','RESCHEDULED',
              COALESCE(@resolved_at,clock_timestamp()) - interval '1 day',COALESCE(@resolved_at,clock_timestamp()) + interval '2 days',
              @user,COALESCE(@resolved_at,clock_timestamp()) - interval '1 day',@resolved_at,
              CASE WHEN @with_reason THEN decode(repeat('0d',16),'hex') END,
              CASE WHEN @with_reason THEN 'synthetic-reason-v1' END);
            INSERT INTO incidents.incident_evidence(
              id,incident_id,order_id,owner_org_id,operator_org_id,proof_id,created_by)
            VALUES (gen_random_uuid(),@incident,@order,@org,@operator,@proof,@user);
            """,
            SyntheticOrderScenario.P("incident", incidentId),
            SyntheticOrderScenario.P("upload", uploadId),
            SyntheticOrderScenario.P("proof", proofId),
            SyntheticOrderScenario.P("quarantine", $"quarantine/privret/{uploadId:N}"),
            SyntheticOrderScenario.P("object_key", $"proofs/privret/{uploadId:N}"),
            SyntheticOrderScenario.P("order", orderId),
            SyntheticOrderScenario.P("org", scenario.OrganizationId),
            SyntheticOrderScenario.P("user", scenario.UserId),
            SyntheticOrderScenario.P("status", status),
            new NpgsqlParameter<Guid?>("operator", NpgsqlDbType.Uuid) { TypedValue = operatorOrganizationId },
            new NpgsqlParameter<DateTimeOffset?>("resolved_at", NpgsqlDbType.TimestampTz) { TypedValue = resolvedAt },
            new NpgsqlParameter<bool>("with_description", NpgsqlDbType.Boolean) { TypedValue = withDescription },
            new NpgsqlParameter<bool>("with_reason", NpgsqlDbType.Boolean) { TypedValue = withReason });
        return incidentId;
    }

    private async Task<(bool Reason, bool Key)> ReasonAsync(Guid incidentId)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            """
            SELECT resolution_reason_ciphertext IS NOT NULL, resolution_reason_pii_key_version IS NOT NULL
            FROM incidents.incidents WHERE id=@id
            """);
        command.Parameters.AddWithValue("id", incidentId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetBoolean(0), reader.GetBoolean(1));
    }

    private async Task<(bool Description, bool Key)> DescriptionAsync(Guid incidentId)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            "SELECT description_ciphertext IS NOT NULL, pii_key_version IS NOT NULL FROM incidents.incidents WHERE id=@id");
        command.Parameters.AddWithValue("id", incidentId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetBoolean(0), reader.GetBoolean(1));
    }

    /// <summary>Every column of the organization's incidents, one text per row, ordered by id.</summary>
    private async Task<List<(Guid Id, string Row)>> IncidentRowsAsync(Guid organizationId)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            "SELECT i.id, to_jsonb(i)::text FROM incidents.incidents i WHERE i.owner_org_id=@org ORDER BY i.id");
        command.Parameters.AddWithValue("org", organizationId);
        var rows = new List<(Guid, string)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetGuid(0), reader.GetString(1)));
        }

        return rows;
    }

    private static List<(Guid Id, string Row)> Without(List<(Guid Id, string Row)> rows, params Guid[] ids) =>
        rows.Where(row => !ids.Contains(row.Id)).ToList();

    /// <summary>The rows of <paramref name="ids"/> without their description, resolution reason and keys.</summary>
    private static List<string> Masked(List<(Guid Id, string Row)> rows, params Guid[] ids) =>
        rows.Where(row => ids.Contains(row.Id))
            .Select(row =>
            {
                var document = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(row.Row)!;
                document.Remove("description_ciphertext");
                document.Remove("pii_key_version");
                document.Remove("resolution_reason_ciphertext");
                document.Remove("resolution_reason_pii_key_version");
                return JsonSerializer.Serialize(document.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .ToDictionary(pair => pair.Key, pair => pair.Value));
            })
            .ToList();

    private async Task<List<(string EntityType, Guid EntityId, Guid? ActorId, string? RequestId, string Payload)>> AuditRowsAsync(
        Guid organizationId)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            """
            SELECT entity_type, entity_id, actor_id, request_id, payload_redacted::text
            FROM platform.audit_logs WHERE org_id=@org AND action=@action ORDER BY occurred_at, entity_id
            """);
        command.Parameters.AddWithValue("org", organizationId);
        command.Parameters.AddWithValue("action", AuditAction);
        var rows = new List<(string, Guid, Guid?, string?, string)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((
                reader.GetString(0),
                reader.GetGuid(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4)));
        }

        return rows;
    }

    private Task<long> AuditCountAsync(Guid organizationId) =>
        ScalarAsync<long>(
            "SELECT count(*) FROM platform.audit_logs WHERE org_id=@org AND action LIKE 'privacy.retention.%'",
            ("org", organizationId));

    private async Task<List<Guid>> DiscoverAsWorkerAsync(Guid? after, int? limit)
    {
        await using var connection = await fixture.WorkerDataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, transaction, "SET LOCAL ROLE paqueteria_worker;");
        await using var command = new NpgsqlCommand(
            "SELECT organizations.id FROM security.list_retention_organizations(@after,@limit) AS organizations(id);",
            connection,
            transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid?>("after", NpgsqlDbType.Uuid) { TypedValue = after });
        command.Parameters.Add(new NpgsqlParameter<int?>("limit", NpgsqlDbType.Integer) { TypedValue = limit });
        var organizations = new List<Guid>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                organizations.Add(reader.GetGuid(0));
            }
        }

        await transaction.RollbackAsync();
        return organizations;
    }

    private async Task<List<Guid>> AdminOrganizationIdsAsync(int limit)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            "SELECT id FROM organizations.organizations ORDER BY id LIMIT @limit");
        command.Parameters.AddWithValue("limit", limit);
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    private async Task ExecuteAdminAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var result = await command.ExecuteScalarAsync();
        return (T)Convert.ChangeType(result!, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task AssertInstalledAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await DatabaseBaselineAssertions.AssertRetentionExecutorInstalledAsync(connection, transaction);
        await new DatabaseBaselineAssertions().AssertAsync(connection, transaction);
        await transaction.RollbackAsync();
    }

    private static async Task<T> IsolatedScalarAsync<T>(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteIsolatedAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            await command.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }

    private static async Task MigrateOrganizationsAsync(string connectionString, string? target)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var role = new NpgsqlCommand("SET ROLE paqueteria_migrator;", connection))
        {
            await role.ExecuteNonQueryAsync();
        }

        var options = new DbContextOptionsBuilder<OrganizationsDbContext>()
            .UseNpgsql(connection, postgres =>
            {
                postgres.MigrationsAssembly(typeof(OrganizationsDbContext).Assembly.FullName);
                postgres.MigrationsHistoryTable("__ef_migrations_history_organizations", "platform");
            })
            .Options;
        await using var context = new OrganizationsDbContext(options, new TenantDatabaseExecutionState());
        await context.GetService<IMigrator>().MigrateAsync(target);
    }

    private sealed class FailingAuditWriter : IAppendOnlyAuditWriter
    {
        public Task WriteAsync(
            System.Data.Common.DbConnection connection,
            System.Data.Common.DbTransaction transaction,
            AuditEntry entry,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("synthetic audit failure");
    }
}
