using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Orders.Infrastructure;
using Orders.Infrastructure.Retention;
using Paqueteria.Application.Auditing;
using Paqueteria.Application.Privacy.Retention;
using Paqueteria.ContractTests.PostgreSql.Fixtures;
using Paqueteria.Infrastructure.Privacy.Retention;

namespace Paqueteria.ContractTests.PostgreSql;

/// <summary>
/// ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 (AI-08 OPS-006 part H) against real PostgreSQL: the Worker composition of
/// the <c>orders_transition_reasons</c> step (<c>AddOrdersAutoClose</c>, <c>AddPrivacyRetention</c> and
/// <c>AddOrdersPrivacyRetention</c> with the least-privilege Worker login, which holds only SELECT on the three ids and
/// DELETE on <c>orders.order_transition_reasons</c>). Every step test calls the step for its own organizations only, with
/// an explicit clock, so other tests' rows never change its counts. The incident boundary is tested with two live
/// transactions, never in sequence.
/// </summary>
[Collection(PostgreSqlContractCollection.Name)]
[Trait("Category", "PostgreSqlContract")]
public sealed class PrivacyRetentionTransitionReasonsPostgreSqlContractTests(PostgreSqlContractFixture fixture)
{
    private const string StepName = "orders_transition_reasons";
    private static readonly DateTimeOffset AsOf = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan ConcurrencyTimeout = TimeSpan.FromSeconds(60);

    [PostgreSqlContractFact]
    public async Task Reasons_are_deleted_from_the_ninetieth_day_after_the_order_stops_changing_counted_first_and_audited_once_per_order()
    {
        await using var scenario = await OrderAsync();
        var clones = await CloneOrdersAsync(scenario, 3);
        var (day89, day90, day91, stalled) = (scenario.OrderId, clones[0], clones[1], clones[2]);
        await EndOrderAsync(day89, AsOf.AddDays(-89));
        await EndOrderAsync(day90, AsOf.AddDays(-90));
        await EndOrderAsync(day91, AsOf.AddDays(-91).AddTicks(-10));
        // X6: an order that never ended is deleted 90 days after its last activity, under NO_ACTIVITY.
        await TouchOrderAsync(stalled, "FAILED_ATTEMPT", AsOf.AddDays(-95));
        await InsertReasonsAsync(scenario, day89, 2);
        await InsertReasonsAsync(scenario, day90, 2);
        await InsertReasonsAsync(scenario, day91, 1);
        await InsertReasonsAsync(scenario, stalled, 1);
        var orders = await OrderRowsAsync(scenario.OrganizationId);
        var events = await EventCountAsync(scenario.OrganizationId);
        var kept = await ReasonRowsAsync(day89);
        await using var worker = CreateWorker();
        var step = Step(worker);

        // The dry run counts the rows due and the rows coming due within 14 days, and changes and audits nothing.
        var dry = await step.RunAsync(Request(scenario.OrganizationId, dryRun: true), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(3, 2, 0, 0), Counts(dry, PrivacyRetentionRules.ShipmentEnded));
        Assert.Equal(new PrivacyRetentionCounts(1, 0, 0, 0), Counts(dry, PrivacyRetentionRules.NoActivity));
        Assert.False(dry.Capped);
        Assert.Equal(6L, await ReasonCountAsync(scenario.OrganizationId));
        Assert.Equal(0L, await AuditCountAsync(scenario.OrganizationId));

        var deleted = await step.RunAsync(Request(scenario.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(3, 2, 3, 0), Counts(deleted, PrivacyRetentionRules.ShipmentEnded));
        Assert.Equal(new PrivacyRetentionCounts(1, 0, 1, 0), Counts(deleted, PrivacyRetentionRules.NoActivity));
        Assert.False(deleted.Capped);
        Assert.Equal(0L, await OrderReasonCountAsync(day90));
        Assert.Equal(0L, await OrderReasonCountAsync(day91));
        Assert.Equal(0L, await OrderReasonCountAsync(stalled));
        // The 89th day keeps its rows exactly; the orders and their history did not change.
        Assert.Equal(kept, await ReasonRowsAsync(day89));
        Assert.Equal(orders, await OrderRowsAsync(scenario.OrganizationId));
        Assert.Equal(events, await EventCountAsync(scenario.OrganizationId));

        // One audit row per order, no actor, codes and counts only, the order's own rule and contact clock.
        var audits = (await AuditRowsAsync(scenario.OrganizationId)).ToDictionary(row => row.EntityId);
        Assert.Equal(new[] { day90, day91, stalled }.Order(), audits.Keys.Order());
        foreach (var (order, rule, clock, count) in new[]
                 {
                     (day90, PrivacyRetentionRules.ShipmentEnded, AsOf.AddDays(-90), 2),
                     (day91, PrivacyRetentionRules.ShipmentEnded, AsOf.AddDays(-91).AddTicks(-10), 1),
                     (stalled, PrivacyRetentionRules.NoActivity, AsOf.AddDays(-95), 1),
                 })
        {
            var audit = audits[order];
            Assert.Equal(("order", (Guid?)null, (string?)null), (audit.EntityType, audit.ActorId, audit.RequestId));
            Assert.Equal(Payload(rule, clock, count), Properties(audit.Payload));
            Assert.DoesNotContain(AuditPayloadRedactor.Replacement, audit.Payload, StringComparison.Ordinal);
        }

        // A second run deletes and audits nothing more; the 89th day comes the next day.
        var again = await step.RunAsync(Request(scenario.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(0, 2, 0, 0), Counts(again, PrivacyRetentionRules.ShipmentEnded));
        Assert.Equal(PrivacyRetentionCounts.None, Counts(again, PrivacyRetentionRules.NoActivity));
        Assert.Equal(3, (await AuditRowsAsync(scenario.OrganizationId)).Count);
        var nextDay = await step.RunAsync(Request(scenario.OrganizationId, asOf: AsOf.AddDays(1)), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(2, 0, 2, 0), Counts(nextDay, PrivacyRetentionRules.ShipmentEnded));
        Assert.Equal(0L, await ReasonCountAsync(scenario.OrganizationId));
        Assert.Equal(4, (await AuditRowsAsync(scenario.OrganizationId)).Count);
    }

    [PostgreSqlContractFact]
    public async Task An_open_claim_or_an_open_or_investigating_incident_holds_the_deletion_until_it_ends()
    {
        await using var claim = await OrderAsync("CLAIM_OPEN");
        await ExecuteAdminAsync("UPDATE orders.orders SET updated_at=@at WHERE id=@id",
            ("at", AsOf.AddDays(-200)), ("id", claim.OrderId));
        await using var open = await OrderAsync();
        await EndOrderAsync(open.OrderId, AsOf.AddDays(-200));
        var stillOpen = await InsertIncidentAsync(open, "OPEN", AsOf.AddDays(-150), resolvedAt: null);
        await using var investigating = await OrderAsync();
        await EndOrderAsync(investigating.OrderId, AsOf.AddDays(-200));
        var underInvestigation = await InsertIncidentAsync(investigating, "INVESTIGATING", AsOf.AddDays(-150), resolvedAt: null);
        foreach (var held in new[] { claim, open, investigating })
        {
            await InsertReasonsAsync(held, held.OrderId, 2);
        }

        await using var worker = CreateWorker();
        var step = Step(worker);

        // Held, the rows are neither due nor coming due, whatever their age.
        foreach (var held in new[] { claim, open, investigating })
        {
            var result = await step.RunAsync(Request(held.OrganizationId), CancellationToken.None);
            Assert.All(result.ByRule.Values, counts => Assert.Equal(PrivacyRetentionCounts.None, counts));
            Assert.Equal(2L, await ReasonCountAsync(held.OrganizationId));
            Assert.Equal(0L, await AuditCountAsync(held.OrganizationId));
        }

        // The holds end: the claim is resolved and the incidents are decided. Each end changes the order (a status
        // change moves updated_at, a decided incident its resolved_at), so the term counts from it and the rows go at
        // the first cycle 90 days later; nothing else is kept.
        var released = AsOf.AddHours(-1);
        await ExecuteAdminAsync(
            "UPDATE orders.orders SET status='CLAIM_RESOLVED',finalized_at=@at,updated_at=@at WHERE id=@id",
            ("at", released), ("id", claim.OrderId));
        await ExecuteAdminAsync(
            "UPDATE incidents.incidents SET status='RESOLVED',resolved_at=@at WHERE id = ANY(@ids)",
            ("at", released), ("ids", new[] { stillOpen, underInvestigation }));
        foreach (var ended in new[] { claim, open, investigating })
        {
            var early = await step.RunAsync(
                Request(ended.OrganizationId, asOf: released.AddDays(90).AddTicks(-1)), CancellationToken.None);
            Assert.Equal(new PrivacyRetentionCounts(0, 2, 0, 0), Counts(early, PrivacyRetentionRules.ShipmentEnded));
            var result = await step.RunAsync(Request(ended.OrganizationId, asOf: released.AddDays(90)), CancellationToken.None);
            Assert.Equal(new PrivacyRetentionCounts(2, 0, 2, 0), Counts(result, PrivacyRetentionRules.ShipmentEnded));
            Assert.Equal(0L, await ReasonCountAsync(ended.OrganizationId));
            var audit = Assert.Single(await AuditRowsAsync(ended.OrganizationId));
            Assert.Equal(Payload(PrivacyRetentionRules.ShipmentEnded, released, 2), Properties(audit.Payload));
        }
    }

    [PostgreSqlContractFact]
    public async Task Each_organization_deletes_only_the_rows_of_the_orders_it_owns_in_its_own_tenant_transaction()
    {
        // Disposed in reverse: the owner's order, which the other organization operates, goes first.
        await using var other = await OrderAsync();
        await using var owner = await OrderAsync();
        await ExecuteAdminAsync("UPDATE orders.orders SET operator_org_id=@operator WHERE id=@order",
            ("operator", other.OrganizationId), ("order", owner.OrderId));
        await EndOrderAsync(owner.OrderId, AsOf.AddDays(-120));
        await EndOrderAsync(other.OrderId, AsOf.AddDays(-120));
        await InsertReasonsAsync(owner, owner.OrderId, 2);
        await InsertReasonsAsync(other, other.OrderId, 1);
        await using var worker = CreateWorker();
        var step = Step(worker);

        // The operator's pass sees and deletes only its own order's rows: the table admits the owner only.
        var asOperator = await step.RunAsync(Request(other.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(1, 0, 1, 0), Counts(asOperator, PrivacyRetentionRules.ShipmentEnded));
        Assert.Equal(2L, await OrderReasonCountAsync(owner.OrderId));
        Assert.Equal(0L, await OrderReasonCountAsync(other.OrderId));
        Assert.Equal(other.OrderId, Assert.Single(await AuditRowsAsync(other.OrganizationId)).EntityId);
        Assert.Equal(0L, await AuditCountAsync(owner.OrganizationId));

        var asOwner = await step.RunAsync(Request(owner.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(2, 0, 2, 0), Counts(asOwner, PrivacyRetentionRules.ShipmentEnded));
        Assert.Equal(0L, await OrderReasonCountAsync(owner.OrderId));
        Assert.Equal(owner.OrderId, Assert.Single(await AuditRowsAsync(owner.OrganizationId)).EntityId);
        Assert.Single(await AuditRowsAsync(other.OrganizationId));
    }

    [PostgreSqlContractFact]
    public async Task The_step_works_in_bounded_batches_and_two_concurrent_runs_delete_and_audit_each_order_once()
    {
        await using var scenario = await OrderAsync();
        var batched = new[] { scenario.OrderId }.Concat(await CloneOrdersAsync(scenario, 2)).Order().ToArray();
        foreach (var order in batched)
        {
            await EndOrderAsync(order, AsOf.AddDays(-100));
            await InsertReasonsAsync(scenario, order, 2);
        }

        await using var worker = CreateWorker();
        var step = Step(worker);
        var capped = await step.RunAsync(Request(scenario.OrganizationId, batchSize: 1, maxBatches: 2), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(6, 0, 4, 0), Counts(capped, PrivacyRetentionRules.ShipmentEnded));
        Assert.True(capped.Capped);
        Assert.Equal(batched.Take(2), (await AuditRowsAsync(scenario.OrganizationId)).Select(row => row.EntityId).Order());
        var drained = await step.RunAsync(Request(scenario.OrganizationId, batchSize: 1, maxBatches: 2), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(2, 0, 2, 0), Counts(drained, PrivacyRetentionRules.ShipmentEnded));
        Assert.False(drained.Capped);

        var concurrent = await CloneOrdersAsync(scenario, 4);
        foreach (var order in concurrent)
        {
            await EndOrderAsync(order, AsOf.AddDays(-100));
            await InsertReasonsAsync(scenario, order, 3);
        }

        // Two Workers at once: the second delete waits on the rows the first deleted and then finds them gone.
        var results = await Task.WhenAll(
            step.RunAsync(Request(scenario.OrganizationId, batchSize: 2), CancellationToken.None),
            step.RunAsync(Request(scenario.OrganizationId, batchSize: 2), CancellationToken.None));
        Assert.Equal(12, results.Sum(result => Counts(result, PrivacyRetentionRules.ShipmentEnded).Erased));
        Assert.Equal(0L, await ReasonCountAsync(scenario.OrganizationId));
        var audits = await AuditRowsAsync(scenario.OrganizationId);
        Assert.Equal(batched.Concat(concurrent).Order(), audits.Select(row => row.EntityId).Order());
        Assert.All(
            audits.Where(row => concurrent.Contains(row.EntityId)),
            row => Assert.Equal("3", Properties(row.Payload)["reason_count"]));
    }

    [PostgreSqlContractFact]
    public async Task An_incident_committed_before_the_delete_statement_stops_the_deletion_of_its_order()
    {
        await using var scenario = await OrderAsync();
        await EndOrderAsync(scenario.OrderId, AsOf.AddDays(-120));
        await InsertReasonsAsync(scenario, scenario.OrderId, 2);
        await using var worker = CreateWorker();
        var step = Step(worker);

        // A writer holds the order FOR UPDATE, as an ORD-002 status change does, so the batch that already chose the
        // order waits in its lock statement. While it waits, the writer opens an incident (created 100 days ago, so the
        // clock alone would still let the order go) and commits.
        await using var writer = await fixture.AdminDataSource.OpenConnectionAsync();
        await using var writing = await writer.BeginTransactionAsync();
        await ExecuteAsync(writer, writing, "SELECT 1 FROM orders.orders WHERE id=@order FOR UPDATE",
            ("order", scenario.OrderId));
        var writerPid = await ScalarAsync<int>(writer, writing, "SELECT pg_backend_pid()");
        var running = step.RunAsync(Request(scenario.OrganizationId), CancellationToken.None);
        await WaitUntilBlockedByAsync(writerPid, running);
        var incident = await InsertIncidentAsync(scenario, "OPEN", AsOf.AddDays(-100), resolvedAt: null, writer, writing);
        await writing.CommitAsync();

        // The delete statement's snapshot holds the incident: the order is held and nothing is deleted or audited.
        var result = await running.WaitAsync(ConcurrencyTimeout);
        Assert.Equal(new PrivacyRetentionCounts(2, 0, 0, 0), Counts(result, PrivacyRetentionRules.ShipmentEnded));
        Assert.False(result.Capped);
        Assert.Equal(2L, await OrderReasonCountAsync(scenario.OrderId));
        Assert.Equal(0L, await AuditCountAsync(scenario.OrganizationId));

        // It was the hold: once the incident is decided (95 days ago here) the order is due again and its rows go.
        await ExecuteAdminAsync("UPDATE incidents.incidents SET status='RESOLVED',resolved_at=@at WHERE id=@id",
            ("at", AsOf.AddDays(-95)), ("id", incident));
        var after = await step.RunAsync(Request(scenario.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(2, 0, 2, 0), Counts(after, PrivacyRetentionRules.ShipmentEnded));
        Assert.Equal(
            Payload(PrivacyRetentionRules.ShipmentEnded, AsOf.AddDays(-95), 2),
            Properties(Assert.Single(await AuditRowsAsync(scenario.OrganizationId)).Payload));
    }

    [PostgreSqlContractFact]
    public async Task An_incident_still_being_opened_when_the_delete_statement_starts_follows_the_accepted_race()
    {
        await using var scenario = await OrderAsync();
        await EndOrderAsync(scenario.OrderId, AsOf.AddDays(-120));
        await InsertReasonsAsync(scenario, scenario.OrderId, 2);
        await using var worker = CreateWorker();
        var step = Step(worker);

        // openIncident holds the order FOR SHARE and inserts its incident; it has not committed when the step runs.
        await using var opener = await fixture.AdminDataSource.OpenConnectionAsync();
        await using var opening = await opener.BeginTransactionAsync();
        await ExecuteAsync(opener, opening, "SELECT 1 FROM orders.orders o WHERE o.id=@order FOR SHARE OF o",
            ("order", scenario.OrderId));
        var incident = await InsertIncidentAsync(scenario, "OPEN", AsOf.AddDays(-100), resolvedAt: null, opener, opening);

        // The two share locks do not conflict and the delete cannot see the uncommitted incident: the batch completes
        // while the incident is still open in its transaction, as if the erasure had committed a moment earlier.
        var result = await step.RunAsync(Request(scenario.OrganizationId), CancellationToken.None)
            .WaitAsync(ConcurrencyTimeout);
        Assert.Equal(new PrivacyRetentionCounts(2, 0, 2, 0), Counts(result, PrivacyRetentionRules.ShipmentEnded));
        Assert.Equal(0L, await OrderReasonCountAsync(scenario.OrderId));
        Assert.Single(await AuditRowsAsync(scenario.OrganizationId));
        await opening.CommitAsync();

        // The incident commits after the erasure and holds the order from then on; the rows were already past their term.
        Assert.Equal("OPEN", await ScalarAsync<string>(
            "SELECT status FROM incidents.incidents WHERE id=@id", ("id", incident)));
        var after = await step.RunAsync(Request(scenario.OrganizationId), CancellationToken.None);
        Assert.All(after.ByRule.Values, counts => Assert.Equal(PrivacyRetentionCounts.None, counts));
        Assert.Single(await AuditRowsAsync(scenario.OrganizationId));
    }

    [PostgreSqlContractFact]
    public async Task A_failed_audit_write_rolls_the_deletion_back()
    {
        await using var scenario = await OrderAsync();
        await EndOrderAsync(scenario.OrderId, AsOf.AddDays(-100));
        await InsertReasonsAsync(scenario, scenario.OrderId, 2);
        await using var worker = CreateWorker(services => services.AddScoped<IAppendOnlyAuditWriter, FailingAuditWriter>());
        var step = Step(worker);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => step.RunAsync(Request(scenario.OrganizationId), CancellationToken.None));

        Assert.Equal(2L, await OrderReasonCountAsync(scenario.OrderId));
        Assert.Equal(0L, await AuditCountAsync(scenario.OrganizationId));
    }

    [PostgreSqlContractFact]
    public async Task The_dry_run_cycle_ends_failed_while_reasons_are_due_and_deletes_nothing()
    {
        await using var scenario = await OrderAsync();
        await EndOrderAsync(scenario.OrderId, DateTimeOffset.UtcNow.AddDays(-100));
        await InsertReasonsAsync(scenario, scenario.OrderId, 2);
        await using var worker = CreateWorker();
        var job = worker.GetRequiredService<PrivacyRetentionJob>();

        // PrivacyRetention:DryRun is left at its default (true), as in the pilot.
        var failed = await Assert.ThrowsAsync<PrivacyRetentionCycleException>(() => job.RunOnceAsync(CancellationToken.None));
        Assert.StartsWith("DRY_RUN_RECORDS_DUE: ", failed.Message, StringComparison.Ordinal);
        Assert.Equal(2L, await OrderReasonCountAsync(scenario.OrderId));
        Assert.Equal(0L, await AuditCountAsync(scenario.OrganizationId));
    }

    private ServiceProvider CreateWorker(Action<IServiceCollection>? configure = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:PaqueteriaWorker"] = fixture.WorkerConnectionString,
                ["PrivacyRetention:Enabled"] = "true",
                ["PrivacyRetention:OrganizationPageSize"] = "1000",
                ["Orders:AutoClose:Enabled"] = "false",
            })
            .Build();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration);
        configure?.Invoke(services);
        services.AddOrdersAutoClose(configuration);
        services.AddPrivacyRetention(configuration);
        services.AddOrdersPrivacyRetention(configuration);
        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true,
        });
    }

    private static IPrivacyRetentionStep Step(IServiceProvider worker)
    {
        var step = Assert.Single(worker.GetServices<IPrivacyRetentionStep>());
        Assert.Equal(StepName, step.Name);
        Assert.Equal([PrivacyRetentionRules.ShipmentEnded, PrivacyRetentionRules.NoActivity], step.Rules);
        return step;
    }

    private static PrivacyRetentionStepRequest Request(
        Guid organizationId,
        bool dryRun = false,
        DateTimeOffset? asOf = null,
        int batchSize = 200,
        int maxBatches = 10) =>
        new(organizationId, (asOf ?? AsOf).ToUniversalTime(), dryRun, batchSize, 20, maxBatches);

    private static PrivacyRetentionCounts Counts(PrivacyRetentionStepResult result, string rule) =>
        Assert.Single(result.ByRule, pair => pair.Key == rule).Value;

    private static Dictionary<string, string> Payload(string rule, DateTimeOffset clock, int count) =>
        new()
        {
            ["clock_at"] = clock.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture),
            ["decision"] = "RETENTION-DELETIONS",
            ["decision_date"] = "2026-12-26",
            ["erased"] = "[\"TRANSITION_REASON\"]",
            ["reason_count"] = count.ToString(CultureInfo.InvariantCulture),
            ["rule"] = rule,
            ["term_days"] = "90",
        };

    private static Dictionary<string, string> Properties(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.EnumerateObject().ToDictionary(
            property => property.Name,
            property => property.Value.ValueKind == JsonValueKind.String
                ? property.Value.GetString()!
                : property.Value.GetRawText());
    }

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

    /// <summary>The order has ended (CLOSED with its claim window finalized) and last changed at <paramref name="at"/>.</summary>
    private Task EndOrderAsync(Guid orderId, DateTimeOffset at) =>
        ExecuteAdminAsync("UPDATE orders.orders SET status='CLOSED',finalized_at=@at,updated_at=@at WHERE id=@id",
            ("at", at), ("id", orderId));

    /// <summary>The order has not ended and last changed at <paramref name="at"/>.</summary>
    private Task TouchOrderAsync(Guid orderId, string status, DateTimeOffset at) =>
        ExecuteAdminAsync("UPDATE orders.orders SET status=@status,finalized_at=NULL,updated_at=@at WHERE id=@id",
            ("status", status), ("at", at), ("id", orderId));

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
            SELECT w.id,'TRREASON-' || replace(w.id::text,'-',''),w.quote_id,s.owner_org_id,s.operator_org_id,s.city_id,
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
    /// <paramref name="count"/> status changes of the order by the scenario's user, each with its transition reason row
    /// (a synthetic ciphertext and key version, as ORD-002 writes them), in two statements so the row trigger sees the
    /// events.
    /// </summary>
    private static async Task InsertReasonsAsync(SyntheticOrderScenario scenario, Guid orderId, int count)
    {
        var events = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        await scenario.ExecuteAdminAsync(
            """
            INSERT INTO orders.order_events(id,order_id,owner_org_id,aggregate_version,event_type,payload,actor_id)
            SELECT e.id,@order,@org,
              (SELECT COALESCE(max(v.aggregate_version),0) FROM orders.order_events v WHERE v.order_id=@order)+e.n,
              'ORDER_STATUS_CHANGED',jsonb_build_object('reason_redacted',false),@user
            FROM unnest(@events::uuid[]) WITH ORDINALITY AS e(id,n);
            INSERT INTO orders.order_transition_reasons(order_event_id,order_id,owner_org_id,reason_ciphertext,pii_key_version)
            SELECT e.id,@order,@org,decode(repeat('0e',32),'hex'),'synthetic-reason-v1'
            FROM unnest(@events::uuid[]) AS e(id);
            """,
            SyntheticOrderScenario.P("order", orderId),
            SyntheticOrderScenario.P("org", scenario.OrganizationId),
            SyntheticOrderScenario.P("user", scenario.UserId),
            new NpgsqlParameter<Guid[]>("events", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { TypedValue = events });
    }

    /// <summary>
    /// An incident of the scenario's order created at <paramref name="createdAt"/>, with the evidence INC-001 requires,
    /// committed on its own or written inside the given transaction.
    /// </summary>
    private async Task<Guid> InsertIncidentAsync(
        SyntheticOrderScenario scenario,
        string status,
        DateTimeOffset createdAt,
        DateTimeOffset? resolvedAt,
        NpgsqlConnection? connection = null,
        NpgsqlTransaction? transaction = null)
    {
        var incidentId = Guid.NewGuid();
        var uploadId = Guid.NewGuid();
        await using var own = connection is null ? await fixture.AdminDataSource.OpenConnectionAsync() : null;
        await using var command = new NpgsqlCommand(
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
              @proof,@order,@org,NULL,@upload,'DELIVERY_PHOTO',@object_key,
              decode(repeat('04',32),'hex'),'image/jpeg',100,clock_timestamp(),@user);
            INSERT INTO incidents.incidents(
              id,order_id,owner_org_id,operator_org_id,incident_type,severity,status,custody_acquired,
              description_ciphertext,pii_key_version,reason_code,next_action,occurred_at,sla_due_at,created_by,created_at,
              resolved_at)
            VALUES (
              @incident,@order,@org,NULL,'SYNTHETIC','LOW',@status,false,
              decode('0a0b0c','hex'),'synthetic-v1','RECIPIENT_ABSENT','RESCHEDULED',
              @created_at - interval '1 hour',@created_at + interval '2 days',@user,@created_at,@resolved_at);
            INSERT INTO incidents.incident_evidence(
              id,incident_id,order_id,owner_org_id,operator_org_id,proof_id,created_by)
            VALUES (gen_random_uuid(),@incident,@order,@org,NULL,@proof,@user);
            """,
            connection ?? own,
            transaction);
        command.Parameters.AddWithValue("incident", incidentId);
        command.Parameters.AddWithValue("upload", uploadId);
        command.Parameters.AddWithValue("proof", Guid.NewGuid());
        command.Parameters.AddWithValue("quarantine", $"quarantine/trreason/{uploadId:N}");
        command.Parameters.AddWithValue("object_key", $"proofs/trreason/{uploadId:N}");
        command.Parameters.AddWithValue("order", scenario.OrderId);
        command.Parameters.AddWithValue("org", scenario.OrganizationId);
        command.Parameters.AddWithValue("user", scenario.UserId);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("created_at", NpgsqlDbType.TimestampTz)
        {
            TypedValue = createdAt.ToUniversalTime(),
        });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset?>("resolved_at", NpgsqlDbType.TimestampTz)
        {
            TypedValue = resolvedAt?.ToUniversalTime(),
        });
        await command.ExecuteNonQueryAsync();
        return incidentId;
    }

    /// <summary>
    /// Waits until the step's lock statement (Npgsql sends it without its semicolon) is blocked by
    /// <paramref name="blockerPid"/>, failing if the step ends first.
    /// </summary>
    private async Task WaitUntilBlockedByAsync(int blockerPid, Task running)
    {
        var deadline = DateTimeOffset.UtcNow.Add(ConcurrencyTimeout);
        while (true)
        {
            Assert.False(running.IsCompleted, "The step finished before it reached the order lock.");
            var waiting = await ScalarAsync<long>(
                """
                SELECT count(*) FROM pg_stat_activity
                WHERE wait_event_type='Lock' AND query LIKE '%FOR SHARE OF o%' AND query LIKE '%o.owner_org_id=%'
                  AND pg_blocking_pids(pid) @> ARRAY[@blocker]
                """,
                ("blocker", blockerPid));
            if (waiting > 0)
            {
                return;
            }

            Assert.True(DateTimeOffset.UtcNow < deadline, "The step never waited on the order lock.");
            await Task.Delay(25);
        }
    }

    private Task<long> ReasonCountAsync(Guid organizationId) =>
        ScalarAsync<long>("SELECT count(*) FROM orders.order_transition_reasons WHERE owner_org_id=@org", ("org", organizationId));

    private Task<long> OrderReasonCountAsync(Guid orderId) =>
        ScalarAsync<long>("SELECT count(*) FROM orders.order_transition_reasons WHERE order_id=@order", ("order", orderId));

    private Task<long> EventCountAsync(Guid organizationId) =>
        ScalarAsync<long>("SELECT count(*) FROM orders.order_events WHERE owner_org_id=@org", ("org", organizationId));

    /// <summary>Every column of the order's rows, one text per row, ordered by event.</summary>
    private Task<string> ReasonRowsAsync(Guid orderId) =>
        ScalarAsync<string>(
            """
            SELECT COALESCE(string_agg(to_jsonb(r)::text, E'\n' ORDER BY r.order_event_id), '')
            FROM orders.order_transition_reasons r WHERE r.order_id=@order
            """,
            ("order", orderId));

    /// <summary>Every column of the organization's orders, one text per row, ordered by id.</summary>
    private Task<string> OrderRowsAsync(Guid organizationId) =>
        ScalarAsync<string>(
            "SELECT string_agg(to_jsonb(o)::text, E'\\n' ORDER BY o.id) FROM orders.orders o WHERE o.owner_org_id=@org",
            ("org", organizationId));

    private async Task<List<(string EntityType, Guid EntityId, Guid? ActorId, string? RequestId, string Payload)>> AuditRowsAsync(
        Guid organizationId)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            """
            SELECT entity_type, entity_id, actor_id, request_id, payload_redacted::text
            FROM platform.audit_logs WHERE org_id=@org AND action=@action ORDER BY occurred_at, entity_id
            """);
        command.Parameters.AddWithValue("org", organizationId);
        command.Parameters.AddWithValue("action", PrivacyRetentionAuditActions.TransitionReasonsErased);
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
        return (T)Convert.ChangeType(result!, typeof(T), CultureInfo.InvariantCulture);
    }

    private static async Task ExecuteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        return (T)Convert.ChangeType((await command.ExecuteScalarAsync())!, typeof(T), CultureInfo.InvariantCulture);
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
