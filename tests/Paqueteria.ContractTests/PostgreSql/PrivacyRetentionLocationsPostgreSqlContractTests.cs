using System.Globalization;
using System.Text.Json;
using Locations.Infrastructure.Retention;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Paqueteria.Application.Auditing;
using Paqueteria.Application.Privacy.Retention;
using Paqueteria.ContractTests.PostgreSql.Fixtures;
using Paqueteria.Infrastructure.Privacy.Retention;
using Pricing.Infrastructure.Retention;

namespace Paqueteria.ContractTests.PostgreSql;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006 part C) against real PostgreSQL 18 / PostGIS 3.6: the Worker
/// composition of the <c>locations_contacts</c> and <c>pricing_quote_fingerprints</c> steps (<c>AddLocationsPrivacyRetention</c>
/// and <c>AddPricingPrivacyRetention</c> with the least-privilege Worker login). Every test calls a step for its own
/// organizations only, with an explicit clock, so other tests' rows never change its counts.
/// </summary>
[Collection(PostgreSqlContractCollection.Name)]
[Trait("Category", "PostgreSqlContract")]
public sealed class PrivacyRetentionLocationsPostgreSqlContractTests(PostgreSqlContractFixture fixture)
{
    private const string LocationsStep = "locations_contacts";
    private const string PricingStep = "pricing_quote_fingerprints";
    private const string ErasedSummary = "Dirección borrada";
    private const string AreaPolygon = "MULTIPOLYGON(((-108 24,-106 24,-106 26,-108 26,-108 24)))";
    private const string ZonePolygon = "MULTIPOLYGON(((-107.6 24.6,-107.2 24.6,-107.2 25.0,-107.6 25.0,-107.6 24.6)))";
    private static readonly DateTimeOffset AsOf = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    [PostgreSqlContractFact]
    public async Task Order_contacts_are_erased_from_the_ninetieth_day_after_the_order_stops_changing_and_audited_once_per_order()
    {
        await using var day89 = await TenantAsync();
        await using var day90 = await TenantAsync();
        await using var day91 = await TenantAsync();
        await EndOrderAsync(day89, AsOf.AddDays(-89));
        await EndOrderAsync(day90, AsOf.AddDays(-90));
        await EndOrderAsync(day91, AsOf.AddDays(-91).AddTicks(-10));
        await using var worker = CreateWorker();
        var step = Step(worker, LocationsStep);
        var before = await LocationRowsAsync(day90.OrganizationId);

        // The dry run counts the two locations due and changes and audits nothing.
        var dry = await step.RunAsync(Request(day90.OrganizationId, dryRun: true), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(2, 0, 0, 0), Counts(dry, PrivacyRetentionRules.ShipmentEnded));
        AssertOnly(dry, PrivacyRetentionRules.ShipmentEnded);
        Assert.Equal(before, await LocationRowsAsync(day90.OrganizationId));
        Assert.Equal(0L, await AuditCountAsync(day90.OrganizationId));

        // On the 89th day the two locations come due within 14 days; nothing is erased.
        var notYet = await step.RunAsync(Request(day89.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(0, 2, 0, 0), Counts(notYet, PrivacyRetentionRules.ShipmentEnded));
        Assert.Equal(8L, await NonNullContactsAsync(day89.OriginLocationId));
        Assert.Equal(0L, await AuditCountAsync(day89.OrganizationId));

        var erasedAfter = DateTimeOffset.UtcNow.AddSeconds(-5);
        foreach (var due in new[] { day90, day91 })
        {
            var erased = await step.RunAsync(Request(due.OrganizationId), CancellationToken.None);
            Assert.Equal(new PrivacyRetentionCounts(2, 0, 2, 0), Counts(erased, PrivacyRetentionRules.ShipmentEnded));
            AssertOnly(erased, PrivacyRetentionRules.ShipmentEnded);
            Assert.False(erased.Capped);
            await AssertErasedAsync(due, due.OriginLocationId, zone: true, erasedAfter);
            await AssertErasedAsync(due, due.DestinationLocationId, zone: false, erasedAfter);
        }

        // One audit row for the order: no actor, codes and counts only, the order's own rule and clock.
        var audit = Assert.Single(await AuditRowsAsync(day90.OrganizationId));
        Assert.Equal(("order", day90.OrderId, (Guid?)null, (string?)null), (audit.EntityType, audit.EntityId, audit.ActorId, audit.RequestId));
        Assert.Equal(
            Payload(PrivacyRetentionRules.ShipmentEnded, AsOf.AddDays(-90), "[\"DESTINATION_CONTACT\",\"ORIGIN_CONTACT\"]", 2),
            Properties(audit.Payload));
        Assert.DoesNotContain(AuditPayloadRedactor.Replacement, audit.Payload, StringComparison.Ordinal);

        // A second run finds nothing: an erased location is never a candidate again.
        var again = await step.RunAsync(Request(day90.OrganizationId), CancellationToken.None);
        Assert.All(again.ByRule.Values, counts => Assert.Equal(PrivacyRetentionCounts.None, counts));
        Assert.Single(await AuditRowsAsync(day90.OrganizationId));

        // The order, its quote and the erased rows' other columns did not change.
        Assert.Equal(AsOf.AddDays(-90).UtcDateTime, await ScalarAsync<DateTime>(
            "SELECT updated_at FROM orders.orders WHERE id=@id", ("id", day90.OrderId)));
        Assert.Equal(
            Masked(before),
            Masked(await LocationRowsAsync(day90.OrganizationId)));
    }

    [PostgreSqlContractFact]
    public async Task An_unused_quote_and_an_unreferenced_location_are_erased_ninety_days_after_they_were_created()
    {
        await using var tenant = await TenantAsync(createOrder: false);
        await ExecuteAdminAsync("UPDATE pricing.quotes SET created_at=@at WHERE id=@id",
            ("at", AsOf.AddDays(-90)), ("id", tenant.QuoteId));
        // GEO-001 createLocation rows (X17): a random id bound through its idempotency key, and no quote.
        var day89 = await InsertUnreferencedLocationAsync(tenant, AsOf.AddDays(-89));
        var day90 = await InsertUnreferencedLocationAsync(tenant, AsOf.AddDays(-90));
        var day91 = await InsertUnreferencedLocationAsync(tenant, AsOf.AddDays(-91).AddTicks(-10));
        var keys = await IdempotencyRowsAsync(tenant.OrganizationId);
        await using var worker = CreateWorker();
        var step = Step(worker, LocationsStep);

        // A day earlier the quote and the 90-day location come due within 14 days, the 91-day location is due.
        var earlier = await step.RunAsync(Request(tenant.OrganizationId, dryRun: true, asOf: AsOf.AddDays(-1)), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(0, 2, 0, 0), Counts(earlier, PrivacyRetentionRules.UnusedQuote));
        Assert.Equal(new PrivacyRetentionCounts(1, 2, 0, 0), Counts(earlier, PrivacyRetentionRules.UnreferencedLocation));

        var erased = await step.RunAsync(Request(tenant.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(2, 0, 2, 0), Counts(erased, PrivacyRetentionRules.UnusedQuote));
        Assert.Equal(new PrivacyRetentionCounts(2, 1, 2, 0), Counts(erased, PrivacyRetentionRules.UnreferencedLocation));
        Assert.Equal(new PrivacyRetentionCounts(0, 0, 0, 0), Counts(erased, PrivacyRetentionRules.ShipmentEnded));
        await AssertErasedAsync(tenant, tenant.OriginLocationId, zone: true, DateTimeOffset.UtcNow.AddMinutes(-5));
        await AssertErasedAsync(tenant, tenant.DestinationLocationId, zone: false, DateTimeOffset.UtcNow.AddMinutes(-5));
        await AssertErasedAsync(tenant, day90, zone: false, DateTimeOffset.UtcNow.AddMinutes(-5));
        await AssertErasedAsync(tenant, day91, zone: false, DateTimeOffset.UtcNow.AddMinutes(-5));
        Assert.Equal(4L, await NonNullContactsAsync(day89));
        // The step writes only the locations: the createLocation keys are left to their own purge.
        Assert.Equal(keys, await IdempotencyRowsAsync(tenant.OrganizationId));

        var audits = await AuditRowsAsync(tenant.OrganizationId);
        Assert.Equal(3, audits.Count);
        var quote = Assert.Single(audits, row => row.EntityType == "quote");
        Assert.Equal(tenant.QuoteId, quote.EntityId);
        Assert.Equal(
            Payload(PrivacyRetentionRules.UnusedQuote, AsOf.AddDays(-90), "[\"DESTINATION_CONTACT\",\"ORIGIN_CONTACT\"]", 2),
            Properties(quote.Payload));
        var locations = audits.Where(row => row.EntityType == "location").OrderBy(row => row.EntityId).ToArray();
        Assert.Equal(new[] { day90, day91 }.Order(), locations.Select(row => row.EntityId));
        Assert.Equal(
            Payload(PrivacyRetentionRules.UnreferencedLocation, AsOf.AddDays(-90), "[\"LOCATION_CONTACT\"]", 1),
            Properties(locations.Single(row => row.EntityId == day90).Payload));
        Assert.Equal(
            Payload(PrivacyRetentionRules.UnreferencedLocation, AsOf.AddDays(-91).AddTicks(-10), "[\"LOCATION_CONTACT\"]", 1),
            Properties(locations.Single(row => row.EntityId == day91).Payload));
    }

    [PostgreSqlContractFact]
    public async Task An_open_claim_an_open_incident_or_a_recent_order_on_a_shared_location_holds_the_erasure()
    {
        await using var claim = await TenantAsync("CLAIM_OPEN");
        await TouchOrderAsync(claim.OrderId, "CLAIM_OPEN", AsOf.AddDays(-200));
        await using var open = await TenantAsync();
        await EndOrderAsync(open, AsOf.AddDays(-200));
        var openIncident = await InsertIncidentAsync(open, open.OrderId, "OPEN", null, AsOf.AddDays(-200));
        await using var investigating = await TenantAsync();
        await EndOrderAsync(investigating, AsOf.AddDays(-200));
        await InsertIncidentAsync(investigating, investigating.OrderId, "INVESTIGATING", null, AsOf.AddDays(-200));
        // Two orders share their locations: one ended long ago, the other ten days ago.
        await using var shared = await TenantAsync();
        await EndOrderAsync(shared, AsOf.AddDays(-200));
        var recent = Assert.Single(await CloneOrdersAsync(shared, 1));
        await TouchOrderAsync(recent, "DELIVERED", AsOf.AddDays(-10));
        await using var worker = CreateWorker();
        var step = Step(worker, LocationsStep);

        foreach (var held in new[] { claim, open, investigating })
        {
            var result = await step.RunAsync(Request(held.OrganizationId), CancellationToken.None);
            Assert.All(result.ByRule.Values, counts => Assert.Equal(PrivacyRetentionCounts.None, counts));
            Assert.Equal(8L, await NonNullContactsAsync(held.OriginLocationId));
            Assert.Equal(0L, await AuditCountAsync(held.OrganizationId));
        }

        // The shared locations take the latest clock of their orders and the rule of the one that has not ended.
        var waiting = await step.RunAsync(Request(shared.OrganizationId), CancellationToken.None);
        Assert.Equal(PrivacyRetentionCounts.None, Counts(waiting, PrivacyRetentionRules.ShipmentEnded));
        Assert.Equal(PrivacyRetentionCounts.None, Counts(waiting, PrivacyRetentionRules.NoActivity));
        Assert.Equal(8L, await NonNullContactsAsync(shared.OriginLocationId));
        var later = await step.RunAsync(Request(shared.OrganizationId, asOf: AsOf.AddDays(80)), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(2, 0, 2, 0), Counts(later, PrivacyRetentionRules.NoActivity));
        var sharedAudits = await AuditRowsAsync(shared.OrganizationId);
        Assert.Equal(new[] { shared.OrderId, recent }.Order(), sharedAudits.Select(row => row.EntityId).Order());
        Assert.Equal(
            Payload(PrivacyRetentionRules.ShipmentEnded, AsOf.AddDays(-200), "[\"DESTINATION_CONTACT\",\"ORIGIN_CONTACT\"]", 2),
            Properties(sharedAudits.Single(row => row.EntityId == shared.OrderId).Payload));
        Assert.Equal(
            Payload(PrivacyRetentionRules.NoActivity, AsOf.AddDays(-10), "[\"DESTINATION_CONTACT\",\"ORIGIN_CONTACT\"]", 2),
            Properties(sharedAudits.Single(row => row.EntityId == recent).Payload));

        // A hold only delays: the claim is resolved and the incident decided today, and the order changed with them,
        // so the 90 days count from today. The investigation that is still open keeps holding.
        await TouchOrderAsync(claim.OrderId, "CLAIM_RESOLVED", AsOf.AddHours(-1));
        await ExecuteAdminAsync("UPDATE incidents.incidents SET status='RESOLVED',resolved_at=@at WHERE id=@id",
            ("at", AsOf.AddHours(-1)), ("id", openIncident));
        foreach (var released in new[] { claim, open })
        {
            var today = await step.RunAsync(Request(released.OrganizationId), CancellationToken.None);
            Assert.All(today.ByRule.Values, counts => Assert.Equal(0, counts.Due));
            Assert.Equal(8L, await NonNullContactsAsync(released.OriginLocationId));
            var after = await step.RunAsync(Request(released.OrganizationId, asOf: AsOf.AddDays(90)), CancellationToken.None);
            Assert.Equal(new PrivacyRetentionCounts(2, 0, 2, 0), Counts(after, PrivacyRetentionRules.ShipmentEnded));
            var row = Assert.Single(await AuditRowsAsync(released.OrganizationId));
            Assert.Equal(AsOf.AddHours(-1).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture),
                Properties(row.Payload)["clock_at"]);
        }

        var stillHeld = await step.RunAsync(Request(investigating.OrganizationId, asOf: AsOf.AddDays(400)), CancellationToken.None);
        Assert.All(stillHeld.ByRule.Values, counts => Assert.Equal(PrivacyRetentionCounts.None, counts));
        Assert.Equal(8L, await NonNullContactsAsync(investigating.OriginLocationId));
    }

    [PostgreSqlContractFact]
    public async Task Each_organization_erases_only_the_locations_it_owns_in_its_own_tenant_transaction()
    {
        // Disposed in reverse: the owner's order, which the other organization operates, goes first.
        await using var other = await TenantAsync();
        await using var owner = await TenantAsync();
        await ExecuteAdminAsync("UPDATE orders.orders SET operator_org_id=@operator WHERE id=@order",
            ("operator", other.OrganizationId), ("order", owner.OrderId));
        await EndOrderAsync(owner, AsOf.AddDays(-120));
        await EndOrderAsync(other, AsOf.AddDays(-120));
        var ownerRows = await LocationRowsAsync(owner.OrganizationId);
        await using var worker = CreateWorker();
        var step = Step(worker, LocationsStep);

        var asOperator = await step.RunAsync(Request(other.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(2, 0, 2, 0), Counts(asOperator, PrivacyRetentionRules.ShipmentEnded));
        Assert.Equal(ownerRows, await LocationRowsAsync(owner.OrganizationId));
        Assert.Equal(0L, await NonNullContactsAsync(other.OriginLocationId));
        Assert.Equal(other.OrderId, Assert.Single(await AuditRowsAsync(other.OrganizationId)).EntityId);
        Assert.Equal(0L, await AuditCountAsync(owner.OrganizationId));

        var asOwner = await step.RunAsync(Request(owner.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(2, 0, 2, 0), Counts(asOwner, PrivacyRetentionRules.ShipmentEnded));
        Assert.Equal(0L, await NonNullContactsAsync(owner.OriginLocationId));
        Assert.Equal(owner.OrderId, Assert.Single(await AuditRowsAsync(owner.OrganizationId)).EntityId);
    }

    [PostgreSqlContractFact]
    public async Task A_due_location_without_a_zone_or_a_service_area_is_skipped_and_stays()
    {
        // The origin has a zone, the destination neither a zone nor a service area.
        await using var tenant = await TenantAsync(destinationArea: false);
        await EndOrderAsync(tenant, AsOf.AddDays(-100));
        var destination = await LocationRowAsync(tenant.DestinationLocationId);
        await using var worker = CreateWorker();
        var step = Step(worker, LocationsStep);

        var dry = await step.RunAsync(Request(tenant.OrganizationId, dryRun: true), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(2, 0, 0, 1), Counts(dry, PrivacyRetentionRules.ShipmentEnded));

        var result = await step.RunAsync(Request(tenant.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(2, 0, 1, 1), Counts(result, PrivacyRetentionRules.ShipmentEnded));
        await AssertErasedAsync(tenant, tenant.OriginLocationId, zone: true, DateTimeOffset.UtcNow.AddMinutes(-5));
        Assert.Equal(destination, await LocationRowAsync(tenant.DestinationLocationId));
        var audit = Assert.Single(await AuditRowsAsync(tenant.OrganizationId));
        Assert.Equal(
            Payload(PrivacyRetentionRules.ShipmentEnded, AsOf.AddDays(-100), "[\"ORIGIN_CONTACT\"]", 1),
            Properties(audit.Payload));

        // Nothing erasable is left, so the next run only counts the skipped location again.
        var again = await step.RunAsync(Request(tenant.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(1, 0, 0, 1), Counts(again, PrivacyRetentionRules.ShipmentEnded));
        Assert.Single(await AuditRowsAsync(tenant.OrganizationId));
    }

    [PostgreSqlContractFact]
    public async Task The_step_works_in_bounded_batches_and_two_concurrent_runs_erase_and_audit_each_location_once()
    {
        await using var tenant = await TenantAsync(createOrder: false);
        var batched = new List<Guid>();
        for (var index = 0; index < 3; index++)
        {
            batched.Add(await InsertUnreferencedLocationAsync(tenant, AsOf.AddDays(-100)));
        }

        await using var worker = CreateWorker();
        var step = Step(worker, LocationsStep);
        // The quote is recent: only the three unreferenced locations are due.
        var capped = await step.RunAsync(Request(tenant.OrganizationId, batchSize: 1, maxBatches: 2), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(3, 0, 2, 0), Counts(capped, PrivacyRetentionRules.UnreferencedLocation));
        Assert.True(capped.Capped);
        Assert.Equal(batched.Order().Take(2), (await AuditRowsAsync(tenant.OrganizationId)).Select(row => row.EntityId).Order());
        var drained = await step.RunAsync(Request(tenant.OrganizationId, batchSize: 1, maxBatches: 2), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(1, 0, 1, 0), Counts(drained, PrivacyRetentionRules.UnreferencedLocation));
        Assert.False(drained.Capped);

        var concurrent = new List<Guid>();
        for (var index = 0; index < 4; index++)
        {
            concurrent.Add(await InsertUnreferencedLocationAsync(tenant, AsOf.AddDays(-100)));
        }

        var results = await Task.WhenAll(
            step.RunAsync(Request(tenant.OrganizationId), CancellationToken.None),
            step.RunAsync(Request(tenant.OrganizationId), CancellationToken.None));
        Assert.Equal(4, results.Sum(result => Counts(result, PrivacyRetentionRules.UnreferencedLocation).Erased));
        foreach (var location in concurrent)
        {
            Assert.Equal(0L, await NonNullContactsAsync(location));
        }

        var audits = await AuditRowsAsync(tenant.OrganizationId);
        Assert.Equal(7, audits.Count);
        Assert.Equal(batched.Concat(concurrent).Order(), audits.Select(row => row.EntityId).Order());
    }

    [PostgreSqlContractFact]
    public async Task A_failed_audit_write_rolls_the_erasure_back()
    {
        await using var tenant = await TenantAsync();
        await EndOrderAsync(tenant, AsOf.AddDays(-100));
        var before = await LocationRowsAsync(tenant.OrganizationId);
        await using var worker = CreateWorker(services => services.AddScoped<IAppendOnlyAuditWriter, FailingAuditWriter>());
        var step = Step(worker, LocationsStep);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => step.RunAsync(Request(tenant.OrganizationId), CancellationToken.None));

        Assert.Equal(before, await LocationRowsAsync(tenant.OrganizationId));
        Assert.Equal(0L, await AuditCountAsync(tenant.OrganizationId));
    }

    [PostgreSqlContractFact]
    public async Task The_quote_fingerprint_is_replaced_once_both_locations_are_erased_and_adds_no_audit_row()
    {
        await using var ended = await TenantAsync();
        await EndOrderAsync(ended, AsOf.AddDays(-100));
        await using var unused = await TenantAsync(createOrder: false);
        await ExecuteAdminAsync("UPDATE pricing.quotes SET created_at=@at WHERE id=@id",
            ("at", AsOf.AddDays(-100)), ("id", unused.QuoteId));
        await using var half = await TenantAsync(destinationArea: false);
        await EndOrderAsync(half, AsOf.AddDays(-100));
        foreach (var tenant in new[] { ended, unused, half })
        {
            await ExecuteAdminAsync("UPDATE pricing.quotes SET input_hash=decode(repeat('ab',32),'hex') WHERE id=@id",
                ("id", tenant.QuoteId));
        }

        await using var worker = CreateWorker();
        var locations = Step(worker, LocationsStep);
        var fingerprints = Step(worker, PricingStep);
        Assert.Equal(
            [PrivacyRetentionRules.ShipmentEnded, PrivacyRetentionRules.NoActivity, PrivacyRetentionRules.UnusedQuote],
            fingerprints.Rules);
        Assert.True(fingerprints.Order > locations.Order);

        // Before the locations are erased nothing is due.
        var early = await fingerprints.RunAsync(Request(ended.OrganizationId), CancellationToken.None);
        Assert.All(early.ByRule.Values, counts => Assert.Equal(PrivacyRetentionCounts.None, counts));

        foreach (var tenant in new[] { ended, unused, half })
        {
            await locations.RunAsync(Request(tenant.OrganizationId), CancellationToken.None);
        }

        var quote = await QuoteRowAsync(ended.QuoteId);
        var dry = await fingerprints.RunAsync(Request(ended.OrganizationId, dryRun: true), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(1, 0, 0, 0), Counts(dry, PrivacyRetentionRules.ShipmentEnded));
        Assert.Equal(quote, await QuoteRowAsync(ended.QuoteId));

        var erased = await fingerprints.RunAsync(Request(ended.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(1, 0, 1, 0), Counts(erased, PrivacyRetentionRules.ShipmentEnded));
        Assert.False(erased.Capped);
        Assert.Equal(new string('0', 64), await InputHashAsync(ended.QuoteId));
        // Only the fingerprint changed, and the locations step's order row stays the only audit row.
        Assert.Equal(MaskedHash(quote), MaskedHash(await QuoteRowAsync(ended.QuoteId)));
        Assert.Single(await AuditRowsAsync(ended.OrganizationId));

        var unusedResult = await fingerprints.RunAsync(Request(unused.OrganizationId), CancellationToken.None);
        Assert.Equal(new PrivacyRetentionCounts(1, 0, 1, 0), Counts(unusedResult, PrivacyRetentionRules.UnusedQuote));
        Assert.Equal(new string('0', 64), await InputHashAsync(unused.QuoteId));
        Assert.Single(await AuditRowsAsync(unused.OrganizationId));

        // One location is still present: the fingerprint stays.
        var halfResult = await fingerprints.RunAsync(Request(half.OrganizationId), CancellationToken.None);
        Assert.All(halfResult.ByRule.Values, counts => Assert.Equal(PrivacyRetentionCounts.None, counts));
        Assert.Equal(string.Concat(Enumerable.Repeat("ab", 32)), await InputHashAsync(half.QuoteId));

        var again = await fingerprints.RunAsync(Request(ended.OrganizationId), CancellationToken.None);
        Assert.All(again.ByRule.Values, counts => Assert.Equal(PrivacyRetentionCounts.None, counts));
    }

    private ServiceProvider CreateWorker(Action<IServiceCollection>? configure = null)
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
        services.AddPrivacyRetention(configuration);
        services.AddLocationsPrivacyRetention(configuration);
        services.AddPricingPrivacyRetention(configuration);
        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true,
        });
    }

    private static IPrivacyRetentionStep Step(IServiceProvider worker, string name) =>
        Assert.Single(worker.GetServices<IPrivacyRetentionStep>(), step => step.Name == name);

    private static PrivacyRetentionStepRequest Request(
        Guid organizationId,
        bool dryRun = false,
        DateTimeOffset? asOf = null,
        int batchSize = 200,
        int maxBatches = 10) =>
        new(organizationId, asOf ?? AsOf, dryRun, batchSize, 20, maxBatches);

    private static PrivacyRetentionCounts Counts(PrivacyRetentionStepResult result, string rule) =>
        Assert.Single(result.ByRule, pair => pair.Key == rule).Value;

    private static void AssertOnly(PrivacyRetentionStepResult result, string rule) =>
        Assert.All(result.ByRule.Where(pair => pair.Key != rule), pair => Assert.Equal(PrivacyRetentionCounts.None, pair.Value));

    /// <summary>
    /// An order scenario with contact values on both locations, a service area and an operating zone: the origin lies in
    /// both, the destination in the service area only (or in neither).
    /// </summary>
    private async Task<RetentionTenant> TenantAsync(string status = "CLOSED", bool createOrder = true, bool destinationArea = true)
    {
        var tenant = new RetentionTenant(new SyntheticOrderScenario(fixture));
        try
        {
            await tenant.Data.InitializeAsync(status, createOrder: createOrder);
            await tenant.Data.ExecuteAdminAsync(
                """
                INSERT INTO locations.service_areas(id,owner_org_id,city_id,name,polygon)
                VALUES (@area,@org,@city,'OPS-006 synthetic area',public.ST_GeomFromText(@area_polygon,4326));
                INSERT INTO locations.operating_zones(id,owner_org_id,service_area_id,name,zone_type,polygon)
                VALUES (@zone,@org,@area,'OPS-006 synthetic zone','CORE',public.ST_GeomFromText(@zone_polygon,4326));
                UPDATE locations.locations SET service_area_id=@area,operating_zone_id=@zone WHERE id=@origin;
                UPDATE locations.locations SET service_area_id=CASE WHEN @destination_area THEN @area END WHERE id=@destination;
                UPDATE locations.locations
                SET contact_name_ciphertext='\x02',phone_ciphertext='\x03',email_ciphertext='\x04',
                    notice_phone_ciphertext='\x05',notice_email_ciphertext='\x06',notice_key_version='synthetic-notice-v1'
                WHERE owner_org_id=@org;
                """,
                SyntheticOrderScenario.P("area", tenant.ServiceAreaId),
                SyntheticOrderScenario.P("zone", tenant.ZoneId),
                SyntheticOrderScenario.P("org", tenant.OrganizationId),
                SyntheticOrderScenario.P("city", tenant.Data.CityId),
                SyntheticOrderScenario.P("area_polygon", AreaPolygon),
                SyntheticOrderScenario.P("zone_polygon", ZonePolygon),
                SyntheticOrderScenario.P("origin", tenant.OriginLocationId),
                SyntheticOrderScenario.P("destination", tenant.DestinationLocationId),
                SyntheticOrderScenario.P("destination_area", destinationArea));
            return tenant;
        }
        catch
        {
            await tenant.DisposeAsync();
            throw;
        }
    }

    /// <summary>The order has ended (CLOSED with its claim window finalized) and last changed at <paramref name="at"/>.</summary>
    private Task EndOrderAsync(RetentionTenant tenant, DateTimeOffset at) =>
        ExecuteAdminAsync("UPDATE orders.orders SET status='CLOSED',finalized_at=@at,updated_at=@at WHERE id=@id",
            ("at", at), ("id", tenant.OrderId));

    private Task TouchOrderAsync(Guid orderId, string status, DateTimeOffset at) =>
        ExecuteAdminAsync("UPDATE orders.orders SET status=@status,finalized_at=NULL,updated_at=@at WHERE id=@id",
            ("status", status), ("at", at), ("id", orderId));

    /// <summary>A GEO-001 createLocation row: a random id in the service area, no quote, bound by its idempotency key.</summary>
    private async Task<Guid> InsertUnreferencedLocationAsync(RetentionTenant tenant, DateTimeOffset createdAt)
    {
        var location = Guid.NewGuid();
        await tenant.Data.ExecuteAdminAsync(
            """
            INSERT INTO locations.locations(
              id,owner_org_id,city_id,service_area_id,point,address_ciphertext,address_summary,pii_key_version,
              contact_name_ciphertext,phone_ciphertext,created_at)
            VALUES (
              @id,@org,@city,@area,public.ST_SetSRID(public.ST_MakePoint(-107.0,25.5),4326),'\x01','Synthetic saved address',
              'test-v1','\x02','\x03',@created_at);
            INSERT INTO platform.idempotency_keys(owner_org_id,scope,idempotency_key,request_hash,response_status,resource_id,created_at,expires_at)
            VALUES (@org,'GEO-001:CREATE_LOCATION',@key,decode(repeat('cd',32),'hex'),201,@id,@created_at,@created_at + interval '1 day');
            """,
            SyntheticOrderScenario.P("id", location),
            SyntheticOrderScenario.P("org", tenant.OrganizationId),
            SyntheticOrderScenario.P("city", tenant.Data.CityId),
            SyntheticOrderScenario.P("area", tenant.ServiceAreaId),
            SyntheticOrderScenario.P("key", $"ops006-{location:N}"),
            SyntheticOrderScenario.P("created_at", createdAt));
        return location;
    }

    /// <summary>
    /// The erased state: every contact value and key version null, the fixed summary, an erasure time from this run, the
    /// point on the zone (else the service area), and city, service area, zone and creation time unchanged.
    /// </summary>
    private async Task AssertErasedAsync(RetentionTenant tenant, Guid locationId, bool zone, DateTimeOffset erasedAfter)
    {
        Assert.Equal(0L, await NonNullContactsAsync(locationId));
        var expectedPoint = await ScalarAsync<string>(
            zone
                ? "SELECT public.ST_AsText(public.ST_PointOnSurface(polygon)) FROM locations.operating_zones WHERE id=@id"
                : "SELECT public.ST_AsText(public.ST_PointOnSurface(polygon)) FROM locations.service_areas WHERE id=@id",
            ("id", zone ? tenant.ZoneId : tenant.ServiceAreaId));
        Assert.Equal(
            $"{ErasedSummary}|{expectedPoint}|{tenant.Data.CityId}|{tenant.ServiceAreaId}|{(zone ? tenant.ZoneId : string.Empty)}|t",
            await ScalarAsync<string>(
                """
                SELECT concat_ws('|',address_summary,public.ST_AsText(point),city_id,service_area_id,
                  COALESCE(operating_zone_id::text,''),pii_erased_at BETWEEN @after AND clock_timestamp())
                FROM locations.locations WHERE id=@id
                """,
                ("id", locationId), ("after", erasedAfter)));
        Assert.True(await ScalarAsync<bool>(
            "SELECT public.ST_Contains(COALESCE(z.polygon,a.polygon),l.point) FROM locations.locations l " +
            "LEFT JOIN locations.operating_zones z ON z.id=l.operating_zone_id " +
            "LEFT JOIN locations.service_areas a ON a.id=l.service_area_id WHERE l.id=@id",
            ("id", locationId)));
    }

    private Task<long> NonNullContactsAsync(Guid locationId) =>
        ScalarAsync<long>(
            """
            SELECT num_nonnulls(address_ciphertext,contact_name_ciphertext,phone_ciphertext,email_ciphertext,
              notice_phone_ciphertext,notice_email_ciphertext,notice_key_version,pii_key_version)
            FROM locations.locations WHERE id=@id
            """,
            ("id", locationId));

    private Task<string> LocationRowAsync(Guid locationId) =>
        ScalarAsync<string>("SELECT to_jsonb(l)::text FROM locations.locations l WHERE l.id=@id", ("id", locationId));

    /// <summary>Every column of the organization's locations, one text per row, ordered by id.</summary>
    private async Task<List<string>> LocationRowsAsync(Guid organizationId)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            "SELECT to_jsonb(l)::text FROM locations.locations l WHERE l.owner_org_id=@org ORDER BY l.id");
        command.Parameters.AddWithValue("org", organizationId);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    /// <summary>The rows without the columns the erasure writes.</summary>
    private static List<string> Masked(IEnumerable<string> rows) =>
        rows.Select(row => Without(row,
                "address_ciphertext", "contact_name_ciphertext", "phone_ciphertext", "email_ciphertext",
                "notice_phone_ciphertext", "notice_email_ciphertext", "notice_key_version", "pii_key_version",
                "address_summary", "point", "pii_erased_at"))
            .ToList();

    private static string MaskedHash(string row) => Without(row, "input_hash");

    private static string Without(string row, params string[] columns)
    {
        var document = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(row)!;
        foreach (var column in columns)
        {
            Assert.True(document.Remove(column), column);
        }

        return JsonSerializer.Serialize(document.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair => pair.Value));
    }

    private Task<string> QuoteRowAsync(Guid quoteId) =>
        ScalarAsync<string>("SELECT to_jsonb(q)::text FROM pricing.quotes q WHERE q.id=@id", ("id", quoteId));

    private Task<string> InputHashAsync(Guid quoteId) =>
        ScalarAsync<string>("SELECT encode(input_hash,'hex') FROM pricing.quotes WHERE id=@id", ("id", quoteId));

    private Task<string> IdempotencyRowsAsync(Guid organizationId) =>
        ScalarAsync<string>(
            "SELECT COALESCE(string_agg(to_jsonb(i)::text,'|' ORDER BY i.idempotency_key),'') FROM platform.idempotency_keys i WHERE i.owner_org_id=@org",
            ("org", organizationId));

    private static Dictionary<string, string> Payload(string rule, DateTimeOffset clock, string erased, int locations) =>
        new()
        {
            ["clock_at"] = clock.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture),
            ["decision"] = "RETENTION-DELETIONS",
            ["decision_date"] = "2026-12-26",
            ["erased"] = erased,
            ["location_count"] = locations.ToString(CultureInfo.InvariantCulture),
            ["rule"] = rule,
            ["term_days"] = "90",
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

    private static async Task<Guid[]> CloneOrdersAsync(RetentionTenant tenant, int count)
    {
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        await tenant.Data.ExecuteAdminAsync(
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
            SELECT w.id,'PRIVLOC-' || replace(w.id::text,'-',''),w.quote_id,s.owner_org_id,s.operator_org_id,s.city_id,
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

    /// <summary>An incident with a synthetic description and the evidence INC-001 requires.</summary>
    private static async Task<Guid> InsertIncidentAsync(
        RetentionTenant tenant,
        Guid orderId,
        string status,
        DateTimeOffset? resolvedAt,
        DateTimeOffset createdAt)
    {
        var incidentId = Guid.NewGuid();
        var uploadId = Guid.NewGuid();
        var proofId = Guid.NewGuid();
        await tenant.Data.ExecuteAdminAsync(
            """
            INSERT INTO custody.proof_upload_sessions(
              id,order_id,owner_org_id,requested_by,object_key_quarantine,
              expected_content_type,maximum_bytes,status,expires_at)
            VALUES (
              @upload,@order,@org,@user,@quarantine,'image/jpeg',1024,'READY',clock_timestamp()+interval '1 day');
            INSERT INTO custody.proofs(
              id,order_id,owner_org_id,upload_session_id,proof_type,object_key,sha256,
              content_type,size_bytes,captured_at,created_by)
            VALUES (
              @proof,@order,@org,@upload,'DELIVERY_PHOTO',@object_key,
              decode(repeat('04',32),'hex'),'image/jpeg',100,clock_timestamp(),@user);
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
            SyntheticOrderScenario.P("incident", incidentId),
            SyntheticOrderScenario.P("upload", uploadId),
            SyntheticOrderScenario.P("proof", proofId),
            SyntheticOrderScenario.P("quarantine", $"quarantine/privloc/{uploadId:N}"),
            SyntheticOrderScenario.P("object_key", $"proofs/privloc/{uploadId:N}"),
            SyntheticOrderScenario.P("order", orderId),
            SyntheticOrderScenario.P("org", tenant.OrganizationId),
            SyntheticOrderScenario.P("user", tenant.Data.UserId),
            SyntheticOrderScenario.P("status", status),
            SyntheticOrderScenario.P("created_at", createdAt),
            new NpgsqlParameter<DateTimeOffset?>("resolved_at", NpgsqlDbType.TimestampTz) { TypedValue = resolvedAt });
        return incidentId;
    }

    private async Task<List<(string EntityType, Guid EntityId, Guid? ActorId, string? RequestId, string Payload)>> AuditRowsAsync(
        Guid organizationId)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            """
            SELECT entity_type, entity_id, actor_id, request_id, payload_redacted::text
            FROM platform.audit_logs WHERE org_id=@org AND action=@action ORDER BY occurred_at, entity_id
            """);
        command.Parameters.AddWithValue("org", organizationId);
        command.Parameters.AddWithValue("action", PrivacyRetentionAuditActions.ContactErased);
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
    /// An order scenario with its own service area and operating zone, which go before the scenario's rows (the
    /// locations reference them and the scenario deletes the city).
    /// </summary>
    private sealed class RetentionTenant(SyntheticOrderScenario data) : IAsyncDisposable
    {
        public SyntheticOrderScenario Data { get; } = data;

        public Guid ServiceAreaId { get; } = Guid.NewGuid();

        public Guid ZoneId { get; } = Guid.NewGuid();

        public Guid OrganizationId => Data.OrganizationId;

        public Guid OrderId => Data.OrderId;

        public Guid QuoteId => Data.QuoteId;

        public Guid OriginLocationId => Data.OriginLocationId;

        public Guid DestinationLocationId => Data.DestinationLocationId;

        public async ValueTask DisposeAsync()
        {
            try
            {
                await Data.ExecuteAdminAsync(
                    """
                    UPDATE locations.locations SET operating_zone_id=NULL,service_area_id=NULL WHERE owner_org_id=@org;
                    DELETE FROM locations.operating_zones WHERE owner_org_id=@org;
                    DELETE FROM locations.service_areas WHERE owner_org_id=@org;
                    """,
                    SyntheticOrderScenario.P("org", OrganizationId));
            }
            finally
            {
                await Data.DisposeAsync();
            }
        }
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
