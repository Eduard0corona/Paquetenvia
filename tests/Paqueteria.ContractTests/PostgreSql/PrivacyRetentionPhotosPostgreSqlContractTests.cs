using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Custody.Application.ProofUploads;
using Custody.Domain;
using Custody.Infrastructure;
using Custody.Infrastructure.Retention;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Npgsql;
using NpgsqlTypes;
using Paqueteria.Application.Auditing;
using Paqueteria.Application.Privacy.Retention;
using Paqueteria.ContractTests.PostgreSql.Fixtures;
using Paqueteria.Infrastructure.Auditing;
using Paqueteria.Infrastructure.Observability;
using Paqueteria.Infrastructure.Privacy.Retention;

namespace Paqueteria.ContractTests.PostgreSql;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006 part D; X8, X11 and X12) against real PostgreSQL 18 / PostGIS 3.6: the
/// Worker composition of the <c>custody_proof_objects</c> step (<c>AddCustodyInfrastructure(addValidationWorker: true)</c>
/// and <c>AddCustodyPrivacyRetention</c> with the least-privilege Worker login), with an in-memory object store in place
/// of Blob. Every test calls the step for its own organizations only, with an explicit clock. The store is outside the
/// transaction, so the step deletes first and records after: the partial-failure tests show that a record never names
/// an object that may still exist, and that the next run records what an interrupted one deleted.
/// </summary>
[Collection(PostgreSqlContractCollection.Name)]
[Trait("Category", "PostgreSqlContract")]
public sealed class PrivacyRetentionPhotosPostgreSqlContractTests(PostgreSqlContractFixture fixture)
{
    private const string PhotosStep = "custody_proof_objects";
    private static readonly DateTimeOffset AsOf = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    [PostgreSqlContractFact]
    public async Task Photos_are_deleted_from_the_330th_day_after_the_photo_clock_recorded_once_and_audited_once_per_order()
    {
        await using var day329 = await TenantAsync();
        await using var day330 = await TenantAsync();
        await using var day331 = await TenantAsync();
        var storage = new FakeProofStorage();
        var kept = await InsertProofAsync(storage, day329, day329.OrderId);
        var photo = await InsertProofAsync(storage, day330, day330.OrderId, "DELIVERY_PHOTO");
        var signature = await InsertProofAsync(storage, day330, day330.OrderId, "SIGNATURE");
        var late = await InsertProofAsync(storage, day331, day331.OrderId);
        // Leftovers of the same order (an unfinalized promoted object and a quarantine object) go too; a key of another
        // order, even one that starts the same way, stays.
        var orphanFinal = ProofObjectKeys.Final(day330.OrganizationId, day330.OrderId, Guid.NewGuid());
        var orphanQuarantine = ProofObjectKeys.Quarantine(day330.OrganizationId, day330.OrderId, Guid.NewGuid());
        var otherOrder = $"proofs/{day330.OrganizationId:D}/{day331.OrderId:D}/{Guid.NewGuid():D}";
        storage.Add(orphanFinal, orphanQuarantine, otherOrder);
        await EndOrderAsync(day329, AsOf.AddDays(-329));
        await EndOrderAsync(day330, AsOf.AddDays(-330));
        await EndOrderAsync(day331, AsOf.AddDays(-331));
        await using var worker = CreateWorker(storage);
        var step = Step(worker);

        // The dry run counts the two proofs due, and changes, audits and calls nothing.
        var dry = await step.RunAsync(Request(day330.OrganizationId, dryRun: true), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(2, 0, 0, 0), Counts(dry, PrivacyRetentionRules.ShipmentEnded));
        Assert.Equal(PrivacyRetentionCounts.None, Counts(dry, PrivacyRetentionRules.NoActivity));
        Assert.False(dry.Capped);
        Assert.Equal(0, storage.Calls);
        Assert.Equal(0L, await RecordCountAsync(day330.OrganizationId));
        Assert.Equal(0L, await AuditCountAsync(day330.OrganizationId));

        // On the 329th day the proof comes due within 14 days; nothing is deleted.
        var notYet = await step.RunAsync(Request(day329.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(0, 1, 0, 0), Counts(notYet, PrivacyRetentionRules.ShipmentEnded));
        Assert.True(storage.Contains(kept.Key));
        Assert.Equal(0, storage.Calls);

        var erasedAfter = DateTimeOffset.UtcNow.AddSeconds(-5);
        var erased = await step.RunAsync(Request(day330.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(2, 0, 2, 0), Counts(erased, PrivacyRetentionRules.ShipmentEnded));
        Assert.Equal(PrivacyRetentionCounts.None, Counts(erased, PrivacyRetentionRules.NoActivity));
        Assert.False(erased.Capped);
        foreach (var key in new[] { photo.Key, signature.Key, orphanFinal, orphanQuarantine })
        {
            Assert.False(storage.Contains(key));
        }

        Assert.True(storage.Contains(otherOrder));
        Assert.Equal(4, storage.Deleted.Count);
        Assert.Equal(
            new[]
            {
                $"{photo.Proof}|{day330.OrderId}|{day330.OrganizationId}||SHIPMENT_ENDED",
                $"{signature.Proof}|{day330.OrderId}|{day330.OrganizationId}||SHIPMENT_ENDED",
            }.Order(StringComparer.Ordinal),
            (await RecordsAsync(day330.OrganizationId)).Select(record => record.Row).Order(StringComparer.Ordinal));
        Assert.All(await RecordsAsync(day330.OrganizationId), record => Assert.InRange(record.ErasedAt, erasedAfter, DateTimeOffset.UtcNow.AddSeconds(5)));
        // The proof rows stay as they were (append-only), key included.
        Assert.Equal(2L, await ScalarAsync<long>(
            "SELECT count(*) FROM custody.proofs WHERE order_id=@order AND object_key IN (@photo,@signature)",
            ("order", day330.OrderId), ("photo", photo.Key), ("signature", signature.Key)));

        // One audit row for the order: no actor, the rule, the 330-day term, the clock and the proof types, never a key.
        var audit = Assert.Single(await AuditRowsAsync(day330.OrganizationId));
        Assert.Equal(("order", day330.OrderId, (Guid?)null, (string?)null), (audit.EntityType, audit.EntityId, audit.ActorId, audit.RequestId));
        Assert.Equal(
            Payload(PrivacyRetentionRules.ShipmentEnded, AsOf.AddDays(-330), "[\"DELIVERY_PHOTO\",\"SIGNATURE\"]", 2),
            Properties(audit.Payload));
        Assert.DoesNotContain("proofs/", audit.Payload, StringComparison.Ordinal);
        Assert.DoesNotContain(day330.OrderId.ToString("D"), audit.Payload, StringComparison.Ordinal);
        Assert.DoesNotContain(AuditPayloadRedactor.Replacement, audit.Payload, StringComparison.Ordinal);

        var after331 = await step.RunAsync(Request(day331.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(1, 0, 1, 0), Counts(after331, PrivacyRetentionRules.ShipmentEnded));
        Assert.False(storage.Contains(late.Key));
        Assert.True(storage.Contains(otherOrder));

        // A second run finds nothing and calls nothing: a recorded proof is never a candidate again.
        var calls = storage.Calls;
        var again = await step.RunAsync(Request(day330.OrganizationId), CancellationToken.None);
        Assert.All(again.ByRule.Values, counts => Assert.Equal(PrivacyRetentionCounts.None, counts));
        Assert.Equal(calls, storage.Calls);
        Assert.Single(await AuditRowsAsync(day330.OrganizationId));
        Assert.Equal(2L, await RecordCountAsync(day330.OrganizationId));
    }

    [PostgreSqlContractFact]
    public async Task The_photo_clock_is_the_claim_window_of_a_resolved_claim_and_the_last_activity_of_an_order_that_has_not_ended()
    {
        await using var resolved = await TenantAsync();
        await using var resolvedRecent = await TenantAsync();
        await using var stuck = await TenantAsync();
        await using var stuckWithIncident = await TenantAsync();
        var storage = new FakeProofStorage();
        var proofs = new Dictionary<Guid, Guid>();
        foreach (var tenant in new[] { resolved, resolvedRecent, stuck, stuckWithIncident })
        {
            proofs[tenant.OrderId] = (await InsertProofAsync(storage, tenant, tenant.OrderId)).Proof;
        }

        // A resolved claim counts from the end of its claim window, not from the resolution (the claim only held).
        await ExecuteAdminAsync(
            "UPDATE orders.orders SET status='CLAIM_RESOLVED',claim_window_ends_at=@window,finalized_at=@resolved_at,updated_at=@resolved_at WHERE id=@id",
            ("window", AsOf.AddDays(-330)), ("resolved_at", AsOf.AddDays(-20)), ("id", resolved.OrderId));
        await ExecuteAdminAsync(
            "UPDATE orders.orders SET status='CLAIM_RESOLVED',claim_window_ends_at=@window,finalized_at=@resolved_at,updated_at=@resolved_at WHERE id=@id",
            ("window", AsOf.AddDays(-329)), ("resolved_at", AsOf.AddDays(-400)), ("id", resolvedRecent.OrderId));
        // An order stuck in DELIVERED has not ended: its last activity counts, an incident included.
        await TouchOrderAsync(stuck.OrderId, "DELIVERED", AsOf.AddDays(-331));
        await TouchOrderAsync(stuckWithIncident.OrderId, "DELIVERED", AsOf.AddDays(-331));
        await InsertIncidentAsync(stuckWithIncident, proofs[stuckWithIncident.OrderId], "RESOLVED", AsOf.AddDays(-100), AsOf.AddDays(-101));
        await using var worker = CreateWorker(storage);
        var step = Step(worker);

        var claim = await step.RunAsync(Request(resolved.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(1, 0, 1, 0), Counts(claim, PrivacyRetentionRules.ShipmentEnded));
        Assert.Equal(
            Payload(PrivacyRetentionRules.ShipmentEnded, AsOf.AddDays(-330), "[\"DELIVERY_PHOTO\"]", 1),
            Properties(Assert.Single(await AuditRowsAsync(resolved.OrganizationId)).Payload));

        var recent = await step.RunAsync(Request(resolvedRecent.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(0, 1, 0, 0), Counts(recent, PrivacyRetentionRules.ShipmentEnded));

        var noActivity = await step.RunAsync(Request(stuck.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(1, 0, 1, 0), Counts(noActivity, PrivacyRetentionRules.NoActivity));
        Assert.Equal(PrivacyRetentionCounts.None, Counts(noActivity, PrivacyRetentionRules.ShipmentEnded));
        Assert.Equal("NO_ACTIVITY", Assert.Single(await RecordsAsync(stuck.OrganizationId)).Row.Split('|')[^1]);
        Assert.Equal(
            Payload(PrivacyRetentionRules.NoActivity, AsOf.AddDays(-331), "[\"DELIVERY_PHOTO\"]", 1),
            Properties(Assert.Single(await AuditRowsAsync(stuck.OrganizationId)).Payload));

        var active = await step.RunAsync(Request(stuckWithIncident.OrganizationId), CancellationToken.None);
        Assert.All(active.ByRule.Values, counts => Assert.Equal(PrivacyRetentionCounts.None, counts));
        Assert.Equal(0L, await RecordCountAsync(stuckWithIncident.OrganizationId));
    }

    [PostgreSqlContractFact]
    public async Task A_hold_only_delays_the_deletion_and_adds_no_time_once_it_ends()
    {
        await using var claimOpen = await TenantAsync();
        await using var incidentOpen = await TenantAsync();
        var storage = new FakeProofStorage();
        var claimProof = await InsertProofAsync(storage, claimOpen, claimOpen.OrderId);
        var incidentProof = await InsertProofAsync(storage, incidentOpen, incidentOpen.OrderId);
        await TouchOrderAsync(claimOpen.OrderId, "CLAIM_OPEN", AsOf.AddDays(-400));
        await EndOrderAsync(incidentOpen, AsOf.AddDays(-400));
        var incident = await InsertIncidentAsync(incidentOpen, incidentProof.Proof, "INVESTIGATING", null, AsOf.AddDays(-5));
        await using var worker = CreateWorker(storage);
        var step = Step(worker);

        foreach (var held in new[] { claimOpen, incidentOpen })
        {
            var result = await step.RunAsync(Request(held.OrganizationId), CancellationToken.None);
            Assert.All(result.ByRule.Values, counts => Assert.Equal(PrivacyRetentionCounts.None, counts));
        }

        Assert.True(storage.Contains(claimProof.Key));
        Assert.True(storage.Contains(incidentProof.Key));
        Assert.Equal(0, storage.Calls);

        // Once the incident is resolved, the ended order's photo clock is unchanged: the photo goes at the next cycle.
        await ExecuteAdminAsync("UPDATE incidents.incidents SET status='RESOLVED',resolved_at=@at WHERE id=@id",
            ("at", AsOf.AddDays(-1)), ("id", incident));
        var released = await step.RunAsync(Request(incidentOpen.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(1, 0, 1, 0), Counts(released, PrivacyRetentionRules.ShipmentEnded));
        Assert.False(storage.Contains(incidentProof.Key));
        Assert.Equal(
            Payload(PrivacyRetentionRules.ShipmentEnded, AsOf.AddDays(-400), "[\"DELIVERY_PHOTO\"]", 1),
            Properties(Assert.Single(await AuditRowsAsync(incidentOpen.OrganizationId)).Payload));
    }

    [PostgreSqlContractFact]
    public async Task A_failure_after_some_deletions_records_nothing_and_the_next_run_records_the_objects_already_absent()
    {
        await using var tenant = await TenantAsync();
        var storage = new FakeProofStorage();
        var proofs = new[]
        {
            await InsertProofAsync(storage, tenant, tenant.OrderId, "PICKUP_PHOTO"),
            await InsertProofAsync(storage, tenant, tenant.OrderId, "DELIVERY_PHOTO"),
            await InsertProofAsync(storage, tenant, tenant.OrderId, "SIGNATURE"),
        };
        await EndOrderAsync(tenant, AsOf.AddDays(-340));

        // The store fails on the second deletion: the first object is gone, nothing is recorded or audited.
        storage.FailAtDelete = 2;
        await using (var worker = CreateWorker(storage))
        {
            await Assert.ThrowsAsync<ProofStorageUnavailableException>(() =>
                Step(worker).RunAsync(Request(tenant.OrganizationId), CancellationToken.None));
        }

        Assert.Single(storage.Deleted);
        Assert.Equal(2, proofs.Count(proof => storage.Contains(proof.Key)));
        Assert.Equal(0L, await RecordCountAsync(tenant.OrganizationId));
        Assert.Equal(0L, await AuditCountAsync(tenant.OrganizationId));

        // The audit writer fails after every deletion: the transaction rolls the records back with it.
        storage.FailAtDelete = null;
        await using (var worker = CreateWorker(storage, services => services.AddScoped<IAppendOnlyAuditWriter, FailingAuditWriter>()))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Step(worker).RunAsync(Request(tenant.OrganizationId), CancellationToken.None));
        }

        Assert.All(proofs, proof => Assert.False(storage.Contains(proof.Key)));
        Assert.Equal(0L, await RecordCountAsync(tenant.OrganizationId));
        Assert.Equal(0L, await AuditCountAsync(tenant.OrganizationId));

        // The next run finds the same proofs unrecorded, their objects already absent, and records them once.
        var absentBefore = storage.AlreadyAbsent;
        await using (var worker = CreateWorker(storage))
        {
            var healed = await Step(worker).RunAsync(Request(tenant.OrganizationId), CancellationToken.None);
            Assert.Equal(new PrivacyRetentionCounts(3, 0, 3, 0), Counts(healed, PrivacyRetentionRules.ShipmentEnded));
        }

        Assert.Equal(3, storage.AlreadyAbsent - absentBefore);
        Assert.Equal(3L, await RecordCountAsync(tenant.OrganizationId));
        Assert.Equal(
            Payload(PrivacyRetentionRules.ShipmentEnded, AsOf.AddDays(-340), "[\"DELIVERY_PHOTO\",\"PICKUP_PHOTO\",\"SIGNATURE\"]", 3),
            Properties(Assert.Single(await AuditRowsAsync(tenant.OrganizationId)).Payload));
    }

    [PostgreSqlContractFact]
    public async Task A_store_that_cannot_be_listed_deletes_and_records_nothing()
    {
        await using var tenant = await TenantAsync();
        var storage = new FakeProofStorage { FailListing = true };
        var proof = await InsertProofAsync(storage, tenant, tenant.OrderId);
        await EndOrderAsync(tenant, AsOf.AddDays(-340));
        await using var worker = CreateWorker(storage);

        await Assert.ThrowsAsync<ProofStorageUnavailableException>(() =>
            Step(worker).RunAsync(Request(tenant.OrganizationId), CancellationToken.None));

        Assert.True(storage.Contains(proof.Key));
        Assert.Empty(storage.Deleted);
        Assert.Equal(0L, await RecordCountAsync(tenant.OrganizationId));
        Assert.Equal(0L, await AuditCountAsync(tenant.OrganizationId));
    }

    [PostgreSqlContractFact]
    public async Task Disabled_storage_and_a_key_mismatch_are_counted_skipped_and_write_nothing()
    {
        await using var disabled = await TenantAsync();
        await using var mixed = await TenantAsync();
        var storage = new FakeProofStorage();
        var stays = await InsertProofAsync(storage, disabled, disabled.OrderId);
        await EndOrderAsync(disabled, AsOf.AddDays(-340));

        storage.Enabled = false;
        await using (var worker = CreateWorker(storage))
        {
            var skipped = await Step(worker).RunAsync(Request(disabled.OrganizationId), CancellationToken.None);
            Assert.Equal(new PrivacyRetentionCounts(1, 0, 0, 1), Counts(skipped, PrivacyRetentionRules.ShipmentEnded));
            // The dry run still only counts.
            var dry = await Step(worker).RunAsync(Request(disabled.OrganizationId, dryRun: true), CancellationToken.None);
            Assert.Equal(new PrivacyRetentionCounts(1, 0, 0, 0), Counts(dry, PrivacyRetentionRules.ShipmentEnded));
        }

        Assert.Equal(0, storage.Calls);
        Assert.True(storage.Contains(stays.Key));
        Assert.Equal(0L, await RecordCountAsync(disabled.OrganizationId));
        storage.Enabled = true;

        // In one organization: the first order (lower id) has a proof whose key is not its own and is skipped whole;
        // the cursor moves past it and the next order is deleted.
        var orders = PostgreSqlOrder(await CloneOrdersAsync(mixed, 2));
        var foreign = ProofObjectKeys.Final(mixed.OrganizationId, mixed.OrderId, Guid.NewGuid());
        var mismatched = await InsertProofAsync(storage, mixed, orders[0], objectKey: foreign);
        var sibling = await InsertProofAsync(storage, mixed, orders[0]);
        var due = await InsertProofAsync(storage, mixed, orders[1]);
        await ExecuteAdminAsync(
            "UPDATE orders.orders SET status='CLOSED',finalized_at=@at,updated_at=@at WHERE id = ANY(@ids)",
            ("at", AsOf.AddDays(-340)), ("ids", orders));
        await using (var worker = CreateWorker(storage))
        {
            var result = await Step(worker).RunAsync(Request(mixed.OrganizationId, photoBatchSize: 1), CancellationToken.None);
            Assert.Equal(new PrivacyRetentionCounts(3, 0, 1, 2), Counts(result, PrivacyRetentionRules.ShipmentEnded));
            Assert.False(result.Capped);
        }

        Assert.True(storage.Contains(mismatched.Key));
        Assert.True(storage.Contains(sibling.Key));
        Assert.False(storage.Contains(due.Key));
        Assert.Equal([due.Proof], (await RecordsAsync(mixed.OrganizationId)).Select(record => record.ProofId).ToArray());
        Assert.Equal(orders[1], Assert.Single(await AuditRowsAsync(mixed.OrganizationId)).EntityId);
    }

    [PostgreSqlContractFact]
    public async Task Batches_stop_at_the_cap_and_the_next_cycle_continues()
    {
        await using var tenant = await TenantAsync(createOrder: true);
        var storage = new FakeProofStorage();
        var orders = PostgreSqlOrder(await CloneOrdersAsync(tenant, 3));
        foreach (var order in orders)
        {
            await InsertProofAsync(storage, tenant, order);
        }

        await ExecuteAdminAsync(
            "UPDATE orders.orders SET status='CLOSED',finalized_at=@at,updated_at=@at WHERE id = ANY(@ids)",
            ("at", AsOf.AddDays(-340)), ("ids", orders));
        await using var worker = CreateWorker(storage);

        var first = await Step(worker).RunAsync(Request(tenant.OrganizationId, photoBatchSize: 1, maxBatches: 2), CancellationToken.None);
        Assert.True(first.Capped);
        Assert.Equal(new PrivacyRetentionCounts(3, 0, 2, 0), Counts(first, PrivacyRetentionRules.ShipmentEnded));
        Assert.Equal(orders[..2], PostgreSqlOrder((await AuditRowsAsync(tenant.OrganizationId)).Select(row => row.EntityId)));

        var second = await Step(worker).RunAsync(Request(tenant.OrganizationId, photoBatchSize: 1, maxBatches: 2), CancellationToken.None);
        Assert.False(second.Capped);
        Assert.Equal(new PrivacyRetentionCounts(1, 0, 1, 0), Counts(second, PrivacyRetentionRules.ShipmentEnded));
        Assert.Equal(3L, await RecordCountAsync(tenant.OrganizationId));
    }

    [PostgreSqlContractFact]
    public async Task Only_the_owner_pass_deletes_an_operated_order_and_two_concurrent_runs_record_and_audit_each_proof_once()
    {
        await using var other = await TenantAsync();
        await using var owner = await TenantAsync();
        var storage = new FakeProofStorage();
        await ExecuteAdminAsync("UPDATE orders.orders SET operator_org_id=@operator WHERE id=@order",
            ("operator", other.OrganizationId), ("order", owner.OrderId));
        var proofs = new[]
        {
            await InsertProofAsync(storage, owner, owner.OrderId, "PICKUP_PHOTO", operatorOrganizationId: other.OrganizationId),
            await InsertProofAsync(storage, owner, owner.OrderId, "DELIVERY_PHOTO", operatorOrganizationId: other.OrganizationId),
        };
        var otherProof = await InsertProofAsync(storage, other, other.OrderId);
        await EndOrderAsync(owner, AsOf.AddDays(-340));
        await EndOrderAsync(other, AsOf.AddDays(-340));
        await using var worker = CreateWorker(storage);
        var step = Step(worker);

        // The operator's pass sees the operated order (RLS lets the operator read it) but never deletes it.
        var asOperator = await step.RunAsync(Request(other.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(1, 0, 1, 0), Counts(asOperator, PrivacyRetentionRules.ShipmentEnded));
        Assert.False(storage.Contains(otherProof.Key));
        Assert.All(proofs, proof => Assert.True(storage.Contains(proof.Key)));
        Assert.Equal(0L, await RecordCountAsync(owner.OrganizationId));

        // Two concurrent owner runs: one deletes and records, the other waits on the order lock and finds them recorded.
        var runs = await Task.WhenAll(
            step.RunAsync(Request(owner.OrganizationId), CancellationToken.None),
            step.RunAsync(Request(owner.OrganizationId), CancellationToken.None));
        Assert.Equal(2, runs.Sum(run => Counts(run, PrivacyRetentionRules.ShipmentEnded).Erased));
        Assert.All(proofs, proof => Assert.False(storage.Contains(proof.Key)));
        var records = await RecordsAsync(owner.OrganizationId);
        Assert.Equal(2, records.Count);
        Assert.All(records, record => Assert.EndsWith($"|{other.OrganizationId}|SHIPMENT_ENDED", record.Row, StringComparison.Ordinal));
        Assert.Single(await AuditRowsAsync(owner.OrganizationId));
    }

    // ------------------------------------------------------------------ helpers

    private ServiceProvider CreateWorker(FakeProofStorage storage, Action<IServiceCollection>? configure = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:PaqueteriaWorker"] = fixture.WorkerConnectionString,
                ["PrivacyRetention:Enabled"] = "true",
                ["PrivacyRetention:OrganizationPageSize"] = "1000",
            })
            .Build();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration);
        configure?.Invoke(services);
        services.AddTelemetryOrganizationPseudonym(configuration, new TestingEnvironment());
        services.AddCustodyInfrastructure(configuration, new TestingEnvironment(), addValidationWorker: true);
        services.RemoveAll<IProofObjectStorage>();
        services.AddSingleton<IProofObjectStorage>(storage);
        services.AddPrivacyRetention(configuration);
        services.AddCustodyPrivacyRetention(configuration);
        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true,
        });
    }

    private static IPrivacyRetentionStep Step(IServiceProvider worker)
    {
        var step = Assert.Single(worker.GetServices<IPrivacyRetentionStep>());
        Assert.Equal(PhotosStep, step.Name);
        Assert.Equal(40, step.Order);
        Assert.Equal([PrivacyRetentionRules.ShipmentEnded, PrivacyRetentionRules.NoActivity], step.Rules);
        return step;
    }

    /// <summary>Identifiers in PostgreSQL uuid order (the step's <c>ORDER BY o.id</c>): their lower-case text, ordinally.</summary>
    private static Guid[] PostgreSqlOrder(IEnumerable<Guid> ids) =>
        ids.OrderBy(id => id.ToString("D"), StringComparer.Ordinal).ToArray();

    private static PrivacyRetentionStepRequest Request(
        Guid organizationId,
        bool dryRun = false,
        int photoBatchSize = 20,
        int maxBatches = 10) =>
        new(organizationId, AsOf, dryRun, 200, photoBatchSize, maxBatches);

    private static PrivacyRetentionCounts Counts(PrivacyRetentionStepResult result, string rule) =>
        Assert.Single(result.ByRule, pair => pair.Key == rule).Value;

    private async Task<SyntheticOrderScenario> TenantAsync(bool createOrder = true)
    {
        var scenario = new SyntheticOrderScenario(fixture);
        try
        {
            await scenario.InitializeAsync("CLOSED", createOrder: createOrder);
            return scenario;
        }
        catch
        {
            await scenario.DisposeAsync();
            throw;
        }
    }

    /// <summary>The order has ended (CLOSED with its claim window finalized) and last changed at <paramref name="at"/>.</summary>
    private Task EndOrderAsync(SyntheticOrderScenario tenant, DateTimeOffset at) =>
        ExecuteAdminAsync("UPDATE orders.orders SET status='CLOSED',finalized_at=@at,updated_at=@at WHERE id=@id",
            ("at", at), ("id", tenant.OrderId));

    private Task TouchOrderAsync(Guid orderId, string status, DateTimeOffset at) =>
        ExecuteAdminAsync("UPDATE orders.orders SET status=@status,finalized_at=NULL,updated_at=@at WHERE id=@id",
            ("status", status), ("at", at), ("id", orderId));

    /// <summary>A finalized proof of the order whose object (its POD-001 key unless given) is in the store.</summary>
    private static async Task<(Guid Proof, string Key)> InsertProofAsync(
        FakeProofStorage storage,
        SyntheticOrderScenario tenant,
        Guid orderId,
        string proofType = "DELIVERY_PHOTO",
        string? objectKey = null,
        Guid? operatorOrganizationId = null)
    {
        var upload = Guid.NewGuid();
        var proof = Guid.NewGuid();
        var key = objectKey ?? ProofObjectKeys.Final(tenant.OrganizationId, orderId, upload);
        await tenant.ExecuteAdminAsync(
            """
            INSERT INTO custody.proof_upload_sessions(
              id,order_id,owner_org_id,operator_org_id,requested_by,object_key_quarantine,
              expected_content_type,maximum_bytes,status,expires_at)
            VALUES (
              @upload,@order,@org,@operator,@user,@quarantine,'image/jpeg',1024,'CONSUMED',clock_timestamp()+interval '1 day');
            INSERT INTO custody.proofs(
              id,order_id,owner_org_id,operator_org_id,upload_session_id,proof_type,object_key,sha256,
              content_type,size_bytes,captured_at,created_by)
            VALUES (
              @proof,@order,@org,@operator,@upload,@proof_type,@object_key,
              decode(repeat('04',32),'hex'),'image/jpeg',100,clock_timestamp(),@user);
            """,
            SyntheticOrderScenario.P("upload", upload),
            SyntheticOrderScenario.P("proof", proof),
            SyntheticOrderScenario.P("order", orderId),
            SyntheticOrderScenario.P("org", tenant.OrganizationId),
            new NpgsqlParameter<Guid?>("operator", NpgsqlDbType.Uuid) { TypedValue = operatorOrganizationId },
            SyntheticOrderScenario.P("user", tenant.UserId),
            SyntheticOrderScenario.P("quarantine", ProofObjectKeys.Quarantine(tenant.OrganizationId, orderId, upload)),
            SyntheticOrderScenario.P("proof_type", proofType),
            SyntheticOrderScenario.P("object_key", key));
        storage.Add(key);
        return (proof, key);
    }

    /// <summary>An incident of the tenant's order whose INC-001 evidence is the given proof of that order.</summary>
    private static async Task<Guid> InsertIncidentAsync(
        SyntheticOrderScenario tenant,
        Guid evidenceProofId,
        string status,
        DateTimeOffset? resolvedAt,
        DateTimeOffset createdAt)
    {
        var incident = Guid.NewGuid();
        await tenant.ExecuteAdminAsync(
            """
            INSERT INTO incidents.incidents(
              id,order_id,owner_org_id,incident_type,severity,status,custody_acquired,
              description_ciphertext,pii_key_version,reason_code,next_action,occurred_at,sla_due_at,created_by,created_at,
              resolved_at)
            VALUES (
              @incident,@order,@org,'SYNTHETIC','LOW',@status,false,
              decode('0a0b0c','hex'),'synthetic-v1','RECIPIENT_ABSENT','RESCHEDULED',
              @created_at,@created_at + interval '2 days',@user,@created_at,@resolved_at);
            INSERT INTO incidents.incident_evidence(id,incident_id,order_id,owner_org_id,proof_id,created_by)
            VALUES (gen_random_uuid(),@incident,@order,@org,@proof,@user);
            """,
            SyntheticOrderScenario.P("incident", incident),
            SyntheticOrderScenario.P("order", tenant.OrderId),
            SyntheticOrderScenario.P("org", tenant.OrganizationId),
            SyntheticOrderScenario.P("user", tenant.UserId),
            SyntheticOrderScenario.P("status", status),
            SyntheticOrderScenario.P("created_at", createdAt),
            SyntheticOrderScenario.P("proof", evidenceProofId),
            new NpgsqlParameter<DateTimeOffset?>("resolved_at", NpgsqlDbType.TimestampTz) { TypedValue = resolvedAt });
        return incident;
    }

    private static async Task<Guid[]> CloneOrdersAsync(SyntheticOrderScenario tenant, int count)
    {
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        await tenant.ExecuteAdminAsync(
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
            SELECT w.id,'PRIVPHO-' || replace(w.id::text,'-',''),w.quote_id,s.owner_org_id,s.operator_org_id,s.city_id,
              s.origin_location_id,s.destination_location_id,s.service_type,s.pricing_tier,s.consolidated_route,s.payer_type,
              s.status,s.subtotal_cents,s.discount_cents,s.tax_cents,s.total_cents,s.minimum_total_cents_snapshot,s.currency,
              s.pricing_policy_version,s.package_snapshot,s.cod_expected_cents,1
            FROM wanted w CROSS JOIN source s
            WHERE EXISTS (SELECT 1 FROM quotes q WHERE q.id=w.quote_id);
            """,
            SyntheticOrderScenario.P("order", tenant.OrderId),
            new NpgsqlParameter<Guid[]>("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { TypedValue = ids });
        return ids;
    }

    private static Dictionary<string, string> Payload(string rule, DateTimeOffset clock, string erased, int proofs) =>
        new()
        {
            ["clock_at"] = clock.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture),
            ["decision"] = "RETENTION-DELETIONS",
            ["decision_date"] = "2026-12-26",
            ["erased"] = erased,
            ["proof_count"] = proofs.ToString(CultureInfo.InvariantCulture),
            ["rule"] = rule,
            ["term_days"] = "330",
        };

    /// <summary>The payload's properties; a non-string value as compact JSON (jsonb prints arrays with spaces).</summary>
    private static Dictionary<string, string> Properties(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.EnumerateObject().ToDictionary(
            property => property.Name,
            property => property.Value.ValueKind == JsonValueKind.String
                ? property.Value.GetString()!
                : JsonSerializer.Serialize(property.Value));
    }

    private async Task<List<(Guid ProofId, string Row, DateTimeOffset ErasedAt)>> RecordsAsync(Guid ownerOrganizationId)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            """
            SELECT proof_id, proof_id::text || '|' || order_id::text || '|' || owner_org_id::text || '|'
                     || COALESCE(operator_org_id::text,'') || '|' || rule, erased_at
            FROM custody.proof_object_erasures WHERE owner_org_id=@org ORDER BY proof_id
            """);
        command.Parameters.AddWithValue("org", ownerOrganizationId);
        var rows = new List<(Guid, string, DateTimeOffset)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetGuid(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2)));
        }

        return rows;
    }

    private Task<long> RecordCountAsync(Guid ownerOrganizationId) =>
        ScalarAsync<long>("SELECT count(*) FROM custody.proof_object_erasures WHERE owner_org_id=@org", ("org", ownerOrganizationId));

    private async Task<List<(string EntityType, Guid EntityId, Guid? ActorId, string? RequestId, string Payload)>> AuditRowsAsync(
        Guid organizationId)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            """
            SELECT entity_type, entity_id, actor_id, request_id, payload_redacted::text
            FROM platform.audit_logs WHERE org_id=@org AND action=@action ORDER BY occurred_at, entity_id
            """);
        command.Parameters.AddWithValue("org", organizationId);
        command.Parameters.AddWithValue("action", PrivacyRetentionAuditActions.PhotosErased);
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
        return result is T typed
            ? typed
            : (T)Convert.ChangeType(result!, typeof(T), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// An object store in memory with the order-scoped contract of <see cref="IProofObjectStorage"/>: it refuses a key
    /// outside the order, reports an absent object, and can fail its listing or its n-th deletion.
    /// </summary>
    private sealed class FakeProofStorage : IProofObjectStorage
    {
        private readonly ConcurrentDictionary<string, byte> _objects = new(StringComparer.Ordinal);
        private int _calls;
        private int _deletes;
        private int _absent;

        public bool Enabled { get; set; } = true;

        public bool FailListing { get; set; }

        public int? FailAtDelete { get; set; }

        public ConcurrentQueue<string> Deleted { get; } = new();

        public int Calls => Volatile.Read(ref _calls);

        public int AlreadyAbsent => Volatile.Read(ref _absent);

        public bool IsEnabled => Enabled;

        public void Add(params string[] keys)
        {
            foreach (var key in keys)
            {
                _objects[key] = 0;
            }
        }

        public bool Contains(string key) => _objects.ContainsKey(key);

        public async IAsyncEnumerable<string> ListOrderObjectKeysAsync(
            Guid ownerOrganizationId,
            Guid orderId,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            if (FailListing)
            {
                throw new ProofStorageUnavailableException();
            }

            await Task.Yield();
            foreach (var key in _objects.Keys
                         .Where(key => ProofObjectKeys.IsOrderObject(ownerOrganizationId, orderId, key))
                         .Order(StringComparer.Ordinal)
                         .ToArray())
            {
                yield return key;
            }
        }

        public Task<ProofObjectDeletion> DeleteOrderObjectAsync(
            Guid ownerOrganizationId,
            Guid orderId,
            string objectKey,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            if (!ProofObjectKeys.IsOrderObject(ownerOrganizationId, orderId, objectKey))
            {
                throw new ProofConflictException("NOT_AN_ORDER_OBJECT");
            }

            if (Interlocked.Increment(ref _deletes) == FailAtDelete)
            {
                throw new ProofStorageUnavailableException();
            }

            if (_objects.TryRemove(objectKey, out _))
            {
                Deleted.Enqueue(objectKey);
                return Task.FromResult(ProofObjectDeletion.Deleted);
            }

            Interlocked.Increment(ref _absent);
            return Task.FromResult(ProofObjectDeletion.AlreadyAbsent);
        }

        public Task<bool> CheckHealthAsync(CancellationToken cancellationToken) => throw Unexpected();

        public Task<ProofUploadGrant> CreateUploadGrantAsync(
            Guid ownerOrganizationId, Guid orderId, Guid sessionId, Guid requestedBy, ProofType proofType,
            string contentType, long sizeBytes, byte[]? sha256, DateTimeOffset expiresAt,
            CancellationToken cancellationToken) => throw Unexpected();

        public IAsyncEnumerable<ProofObjectDescriptor> ListQuarantineAsync(CancellationToken cancellationToken) =>
            throw Unexpected();

        public Task<Stream> OpenReadAsync(string objectKey, string? versionId, CancellationToken cancellationToken) =>
            throw Unexpected();

        public Task PromoteAsync(ValidatedProofObject proof, CancellationToken cancellationToken) => throw Unexpected();

        public Task<ProofObjectDescriptor?> HeadAsync(string objectKey, CancellationToken cancellationToken) =>
            throw Unexpected();

        public Task DeleteQuarantineAsync(string objectKey, string? versionId, CancellationToken cancellationToken) =>
            throw Unexpected();

        public Task<string> CreateInternalDownloadUrlAsync(string objectKey, CancellationToken cancellationToken) =>
            throw Unexpected();

        private static InvalidOperationException Unexpected() => new("Unexpected proof storage call.");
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

    private sealed class TestingEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = nameof(PrivacyRetentionPhotosPostgreSqlContractTests);
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
