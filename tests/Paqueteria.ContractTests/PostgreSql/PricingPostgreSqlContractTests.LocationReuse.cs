using System.Security.Cryptography;
using Custody.Application.Cleanup;
using Custody.Infrastructure.Cleanup;
using Locations.Application.Locations;
using Locations.Infrastructure.Geocoding;
using Locations.Infrastructure.Locations;
using Npgsql;
using NpgsqlTypes;
using Paqueteria.ContractTests.PostgreSql.Fixtures;
using Paqueteria.Infrastructure.Security.Pii;
using Pricing.Application.Quotes;
using Pricing.Infrastructure.Quotes;

namespace Paqueteria.ContractTests.PostgreSql;

/// <summary>
/// PRC-001-DEF-002 against a real PostgreSQL/PostGIS: the Locations subkeys of a quote are bound to the
/// <c>created_at</c> of its idempotency reservation. Once OPS-003 purges a reservation, a quote created under the same
/// Idempotency-Key, with the same body or another one, gets locations of its own and never adopts the address, contact
/// or notice copies of the earlier quote; a pending reservation still resumes on its own locations (PRC-001-DEF-001).
/// </summary>
public sealed partial class PricingPostgreSqlContractTests
{
    [PostgreSqlContractFact]
    public async Task Same_key_and_body_after_the_idempotency_purge_creates_a_new_quote_with_new_locations()
    {
        var data = SyntheticPricingData.Create();
        const string key = "prc001-def002-body-0001";
        await SeedAsync(data);
        await using var appDataSource = fixture.CreateAppDataSource(maxPoolSize: 8, applicationName: "PRC001.Def002.SameBody");
        try
        {
            await using var scope = CreateScope(appDataSource);
            var command = CreateCommand(data, key);
            var first = await scope.Service.CreateAsync(command, default);
            var firstSubkeys = scope.LocationResolver.Subkeys.ToArray();
            var firstRows = await LocationRowsAsync(first.OriginLocationId, first.DestinationLocationId);

            // OPS-003: the real Worker purge (no scope filter) removes the PRC-001 reservation once it is expired and
            // older than the fixed 72-hour floor.
            await BackdateAndPurgeReservationAsync(data, key);

            scope.LocationResolver.Reset();
            var second = await scope.Service.CreateAsync(command, default);

            Assert.NotEqual(first.Id, second.Id);
            Assert.Equal(2, scope.LocationResolver.CallCount);
            Assert.Empty(scope.LocationResolver.Subkeys.Intersect(firstSubkeys, StringComparer.Ordinal));
            Assert.DoesNotContain(second.OriginLocationId, new[] { first.OriginLocationId, first.DestinationLocationId });
            Assert.DoesNotContain(second.DestinationLocationId, new[] { first.OriginLocationId, first.DestinationLocationId });
            Assert.NotEqual(second.OriginLocationId, second.DestinationLocationId);

            Assert.Equal(firstRows, await LocationRowsAsync(first.OriginLocationId, first.DestinationLocationId));
            Assert.Equal(4L, await ScalarAdminAsync<long>(
                "SELECT count(*) FROM locations.locations WHERE owner_org_id=@org", P("org", data.OrganizationId)));
            Assert.Equal(4L, await ScalarAdminAsync<long>(
                "SELECT count(*) FROM platform.audit_logs WHERE org_id=@org AND action='LOCATION_CREATED'",
                P("org", data.OrganizationId)));
            Assert.Equal(1L, await QuotesReferencingAsync(first.OriginLocationId, first.DestinationLocationId));
            Assert.Equal(1L, await QuotesReferencingAsync(second.OriginLocationId, second.DestinationLocationId));

            // The new reservation replays its own quote and nothing else.
            scope.LocationResolver.Reset();
            Assert.Equal(second.Id, (await scope.Service.CreateAsync(command, default)).Id);
            Assert.Equal(0, scope.LocationResolver.CallCount);
        }
        finally
        {
            await CleanupAsync(data);
        }
    }

    [PostgreSqlContractFact]
    public async Task Same_key_with_another_address_after_the_purge_never_returns_the_old_locations()
    {
        var data = SyntheticPricingData.Create();
        const string key = "prc001-def002-addr-0001";
        await SeedAsync(data);
        var protector = new DeterministicMockLocationPiiProtector();
        using var noticeKey = RSA.Create(3072);
        var noticeVersion = $"akv:recipient-notice-kek/{Guid.NewGuid():N}";
        var noticeSealer = new AzureKeyVaultLocationNoticeContactSealer(
            new RecipientNoticeEnvelopeSealer(new PublicNoticeKey(noticeKey.ExportParameters(false), noticeVersion)));
        var worker = new PiiEnvelopeProtector(new PrivateNoticeKey(noticeKey, noticeVersion));
        await using var appDataSource = fixture.CreateAppDataSource(maxPoolSize: 8, applicationName: "PRC001.Def002.NewAddress");
        try
        {
            await using var scope = CreateScope(appDataSource, noticeSealer: noticeSealer, piiProtector: protector);
            var original = CreateCommand(data, key);
            original = original with
            {
                Destination = original.Destination with { Email = "primero.def002@example.invalid" },
            };
            var first = await scope.Service.CreateAsync(original, default);
            Assert.Equal([data.ZoneRuleId], first.RuleIds);

            await PurgeReservationAsync(data, key);

            // Both addresses change: text, references, contact, phone, e-mail and a point outside the CORE zone.
            var changed = original with
            {
                Origin = new QuoteAddressInput(
                    "Synthetic second origin street 300", "Synthetic Second Sender", "6673333333", 24.95, -107.55, "Synthetic second gate"),
                Destination = new QuoteAddressInput(
                    "Synthetic second destination street 400", "Synthetic Second Receiver", "6674444444", 24.96, -107.56, null)
                {
                    Email = "segundo.def002@example.invalid",
                },
            };
            scope.LocationResolver.Reset();
            var second = await scope.Service.CreateAsync(changed, default);

            Assert.NotEqual(first.Id, second.Id);
            Assert.DoesNotContain(second.OriginLocationId, new[] { first.OriginLocationId, first.DestinationLocationId });
            Assert.DoesNotContain(second.DestinationLocationId, new[] { first.OriginLocationId, first.DestinationLocationId });
            // The price follows the new points: no shared CORE zone, so the service-area rule applies.
            Assert.Equal([data.AreaRuleId], second.RuleIds);
            Assert.Equal(23_456, second.Total.AmountCents);

            // The new rows hold exactly the new values; the old rows still hold the old ones.
            await AssertLocationHoldsAsync(
                protector, second.OriginLocationId, 24.95, -107.55,
                LocationAddressText.Compose("Synthetic second origin street 300", "Synthetic second gate"),
                "Synthetic Second Sender", "6673333333", email: null);
            await AssertLocationHoldsAsync(
                protector, second.DestinationLocationId, 24.96, -107.56,
                "Synthetic second destination street 400", "Synthetic Second Receiver", "6674444444", "segundo.def002@example.invalid");
            await AssertLocationHoldsAsync(
                protector, first.OriginLocationId, 24.80, -107.40,
                LocationAddressText.Compose("Synthetic origin avenue 100", "Synthetic gate"),
                "Synthetic Sender", "6671111111", email: null);
            await AssertLocationHoldsAsync(
                protector, first.DestinationLocationId, 24.81, -107.41,
                "Synthetic destination avenue 200", "Synthetic Receiver", "6672222222", "primero.def002@example.invalid");

            // Recipient notices of the new quote reach the new recipient only.
            await AssertNoticeCopiesAsync(worker, data, second.DestinationLocationId, noticeVersion, "6674444444", "segundo.def002@example.invalid");
            await AssertNoticeCopiesAsync(worker, data, first.DestinationLocationId, noticeVersion, "6672222222", "primero.def002@example.invalid");

            Assert.Equal(1L, await QuotesReferencingAsync(first.OriginLocationId, first.DestinationLocationId));
            Assert.Equal(1L, await QuotesReferencingAsync(second.OriginLocationId, second.DestinationLocationId));
        }
        finally
        {
            await CleanupAsync(data);
        }
    }

    [PostgreSqlContractFact]
    public async Task Concurrent_same_key_after_the_purge_creates_one_quote_and_two_new_locations()
    {
        var data = SyntheticPricingData.Create();
        const string key = "prc001-def002-race-0001";
        await SeedAsync(data);
        await using var appDataSource = fixture.CreateAppDataSource(maxPoolSize: 16, applicationName: "PRC001.Def002.Concurrent");
        try
        {
            QuoteResult first;
            await using (var scope = CreateScope(appDataSource))
            {
                first = await scope.Service.CreateAsync(CreateCommand(data, key), default);
            }

            await PurgeReservationAsync(data, key);

            var tasks = Enumerable.Range(0, 8).Select(async _ =>
            {
                await using var scope = CreateScope(appDataSource);
                return await scope.Service.CreateAsync(CreateCommand(data, key), default);
            });
            var results = await Task.WhenAll(tasks);
            var second = Assert.Single(results.DistinctBy(result => result.Id));
            Assert.NotEqual(first.Id, second.Id);
            Assert.All(results, result =>
            {
                Assert.Equal(second.OriginLocationId, result.OriginLocationId);
                Assert.Equal(second.DestinationLocationId, result.DestinationLocationId);
            });
            Assert.DoesNotContain(second.OriginLocationId, new[] { first.OriginLocationId, first.DestinationLocationId });
            Assert.DoesNotContain(second.DestinationLocationId, new[] { first.OriginLocationId, first.DestinationLocationId });

            await using var counts = fixture.AdminDataSource.CreateCommand(
                """
                SELECT
                  (SELECT count(*) FROM pricing.quotes WHERE owner_org_id=@org),
                  (SELECT count(*) FROM locations.locations WHERE owner_org_id=@org),
                  (SELECT count(*) FROM platform.idempotency_keys WHERE owner_org_id=@org AND scope='PRC-001:CREATE_QUOTE'),
                  (SELECT count(*) FROM platform.audit_logs WHERE org_id=@org AND action='LOCATION_CREATED');
                """);
            counts.Parameters.Add(P("org", data.OrganizationId));
            await using var reader = await counts.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(2, reader.GetInt64(0));
            Assert.Equal(4, reader.GetInt64(1));
            Assert.Equal(1, reader.GetInt64(2));
            Assert.Equal(4, reader.GetInt64(3));
        }
        finally
        {
            await CleanupAsync(data);
        }
    }

    [PostgreSqlContractFact]
    public async Task Finalization_fails_closed_when_the_reservation_changed_during_location_resolution()
    {
        var data = SyntheticPricingData.Create();
        const string key = "prc001-def002-swap-0001";
        await SeedAsync(data);
        await using var appDataSource = fixture.CreateAppDataSource(maxPoolSize: 8, applicationName: "PRC001.Def002.Replaced");
        try
        {
            var command = CreateCommand(data, key);
            Guid[] attemptLocationIds;
            await using (var scope = CreateScope(
                             appDataSource,
                             decorateResolver: inner => new ReplacingReservationQuoteLocationResolver(
                                 inner,
                                 () => ExecuteAdminAsync(
                                     """
                                     UPDATE platform.idempotency_keys SET created_at=created_at + interval '1 second'
                                     WHERE owner_org_id=@org AND scope='PRC-001:CREATE_QUOTE' AND idempotency_key=@key;
                                     """,
                                     P("org", data.OrganizationId),
                                     new NpgsqlParameter<string>("key", NpgsqlDbType.Text) { TypedValue = key }))))
            {
                // Another reservation (same key, same body, another created_at) is stored while the locations are
                // resolved for the first one: finalization refuses with 503 and writes no quote.
                await Assert.ThrowsAsync<QuoteServiceUnavailableException>(() => scope.Service.CreateAsync(command, default));
                Assert.Equal(2, scope.LocationResolver.CallCount);
                await AssertPendingReservationAsync(
                    data, key, PostgreSqlQuoteService.ComputeInputHash(command), expectedLocations: 2, expectedAudits: 2);
                attemptLocationIds = await LocationIdsAsync(data);
            }

            // A retry continues the stored reservation under its own subkeys and never adopts the attempt's rows.
            await using (var scope = CreateScope(appDataSource))
            {
                var created = await scope.Service.CreateAsync(command, default);
                Assert.DoesNotContain(created.OriginLocationId, attemptLocationIds);
                Assert.DoesNotContain(created.DestinationLocationId, attemptLocationIds);
                Assert.Equal(4L, await ScalarAdminAsync<long>(
                    "SELECT count(*) FROM locations.locations WHERE owner_org_id=@org", P("org", data.OrganizationId)));
                Assert.Equal(1L, await ScalarAdminAsync<long>(
                    "SELECT count(*) FROM pricing.quotes WHERE owner_org_id=@org", P("org", data.OrganizationId)));
            }
        }
        finally
        {
            await CleanupAsync(data);
        }
    }

    [PostgreSqlContractFact]
    public async Task A_resumed_reservation_never_adopts_a_location_the_retention_step_erased()
    {
        // RETENTION-DELETIONS-2026-12-26: unreachable while reservations expire long before the 90-day term, so the
        // Locations service only has to fail closed (503) and write nothing.
        var data = SyntheticPricingData.Create();
        const string key = "prc001-ops006-erased-01";
        await SeedAsync(data);
        await ExecuteAdminAsync(
            "UPDATE pricing.tariff_rules SET status='INACTIVE' WHERE owner_org_id=@org", P("org", data.OrganizationId));
        await using var appDataSource = fixture.CreateAppDataSource(maxPoolSize: 8, applicationName: "PRC001.Ops006.Erased");
        try
        {
            await using var scope = CreateScope(appDataSource);
            var command = CreateCommand(data, key);
            var failed = await Assert.ThrowsAsync<QuoteValidationException>(() => scope.Service.CreateAsync(command, default));
            Assert.Equal(QuoteValidationCode.NoTariffRule, failed.Code);
            var attemptLocationIds = await LocationIdsAsync(data);
            Assert.Equal(2, attemptLocationIds.Length);
            foreach (var location in attemptLocationIds)
            {
                await ExecuteAdminAsync(SyntheticLocationErasure.Sql, SyntheticLocationErasure.Location(location));
            }

            var erasedRows = await LocationRowsAsync(attemptLocationIds);
            await ExecuteAdminAsync(
                "UPDATE pricing.tariff_rules SET status='ACTIVE' WHERE id=@rule", P("rule", data.CityRuleId));

            scope.LocationResolver.Reset();
            await Assert.ThrowsAsync<QuoteServiceUnavailableException>(() => scope.Service.CreateAsync(command, default));
            Assert.Equal(0L, await ScalarAdminAsync<long>(
                "SELECT count(*) FROM pricing.quotes WHERE owner_org_id=@org", P("org", data.OrganizationId)));
            Assert.Equal(attemptLocationIds, await LocationIdsAsync(data));
            Assert.Equal(erasedRows, await LocationRowsAsync(attemptLocationIds));
        }
        finally
        {
            await CleanupAsync(data);
        }
    }

    /// <summary>The ids of every location of the organization, in .NET <see cref="Guid"/> order.</summary>
    private async Task<Guid[]> LocationIdsAsync(SyntheticPricingData data)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            "SELECT id FROM locations.locations WHERE owner_org_id=@org");
        command.Parameters.Add(P("org", data.OrganizationId));
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<Guid>();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids.Order().ToArray();
    }

    /// <summary>Every stored column of the given locations as row text, so two reads compare byte for byte.</summary>
    private async Task<string> LocationRowsAsync(params Guid[] locationIds)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            "SELECT string_agg(l::text, '|' ORDER BY l.id) FROM locations.locations l WHERE l.id = ANY(@ids)");
        command.Parameters.Add(new NpgsqlParameter<Guid[]>("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { TypedValue = locationIds });
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private Task<long> QuotesReferencingAsync(Guid originLocationId, Guid destinationLocationId) =>
        ScalarAdminAsync<long>(
            """
            SELECT count(*) FROM pricing.quotes
            WHERE origin_location_id IN (@origin,@destination) OR destination_location_id IN (@origin,@destination)
            """,
            P("origin", originLocationId),
            P("destination", destinationLocationId));

    /// <summary>Simulated OPS-003 purge of one PRC-001 reservation.</summary>
    private Task PurgeReservationAsync(SyntheticPricingData data, string key) =>
        ExecuteAdminAsync(
            "DELETE FROM platform.idempotency_keys WHERE owner_org_id=@org AND scope='PRC-001:CREATE_QUOTE' AND idempotency_key=@key",
            P("org", data.OrganizationId),
            new NpgsqlParameter<string>("key", NpgsqlDbType.Text) { TypedValue = key });

    /// <summary>
    /// Ages one PRC-001 reservation past the 72-hour floor and runs the real OPS-003 purge through the Worker gateway,
    /// which deletes only keys that are expired and older than the floor, whatever their scope.
    /// </summary>
    private async Task BackdateAndPurgeReservationAsync(SyntheticPricingData data, string key)
    {
        await ExecuteAdminAsync(
            """
            UPDATE platform.idempotency_keys
            SET created_at=clock_timestamp() - interval '80 hours', expires_at=clock_timestamp() - interval '79 hours'
            WHERE owner_org_id=@org AND scope='PRC-001:CREATE_QUOTE' AND idempotency_key=@key;
            """,
            P("org", data.OrganizationId),
            new NpgsqlParameter<string>("key", NpgsqlDbType.Text) { TypedValue = key });
        var gateway = new PostgreSqlOperationalCleanupGateway(fixture.WorkerDataSource, 30);
        Assert.True(await gateway.PurgeExpiredIdempotencyKeysAsync(
            DateTimeOffset.UtcNow,
            OperationalCleanupLimits.MaximumIdempotencyBatchSize,
            dryRun: false,
            CancellationToken.None) >= 1);
        Assert.Equal(0L, await ScalarAdminAsync<long>(
            "SELECT count(*) FROM platform.idempotency_keys WHERE owner_org_id=@org AND idempotency_key=@key",
            P("org", data.OrganizationId),
            new NpgsqlParameter<string>("key", NpgsqlDbType.Text) { TypedValue = key }));
    }

    private async Task AssertLocationHoldsAsync(
        DeterministicMockLocationPiiProtector protector,
        Guid locationId,
        double latitude,
        double longitude,
        string addressText,
        string contactName,
        string phone,
        string? email)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            """
            SELECT address_ciphertext,contact_name_ciphertext,phone_ciphertext,email_ciphertext,pii_key_version,
                   ST_Y(point),ST_X(point)
            FROM locations.locations WHERE id=@id
            """);
        command.Parameters.Add(P("id", locationId));
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var version = reader.GetString(4);
        Assert.Equal(protector.Protect(addressText, version), reader.GetFieldValue<byte[]>(0));
        Assert.Equal(protector.Protect(contactName, version), reader.GetFieldValue<byte[]>(1));
        Assert.Equal(protector.Protect(phone, version), reader.GetFieldValue<byte[]>(2));
        if (email is null)
        {
            Assert.True(reader.IsDBNull(3));
        }
        else
        {
            Assert.Equal(protector.Protect(email, version), reader.GetFieldValue<byte[]>(3));
        }

        Assert.Equal(latitude, reader.GetDouble(5), 9);
        Assert.Equal(longitude, reader.GetDouble(6), 9);
    }

    private async Task AssertNoticeCopiesAsync(
        PiiEnvelopeProtector worker,
        SyntheticPricingData data,
        Guid locationId,
        string noticeVersion,
        string phone,
        string email)
    {
        var row = await ReadContactAsync(locationId);
        var binding = new PiiBinding(data.OrganizationId, locationId);
        Assert.Equal(noticeVersion, row.NoticeKeyVersion);
        Assert.Equal(phone, await worker.UnprotectAsync(binding, "locations.notice_phone", row.NoticePhone!, noticeVersion, default));
        Assert.Equal(email, await worker.UnprotectAsync(binding, "locations.notice_email", row.NoticeEmail!, noticeVersion, default));
    }

    /// <summary>Changes the stored reservation once, before the first location is resolved.</summary>
    private sealed class ReplacingReservationQuoteLocationResolver(IQuoteLocationResolver inner, Func<Task> replace)
        : IQuoteLocationResolver
    {
        private int replaced;

        public async Task<ResolveQuoteLocationResult> ResolveAsync(
            ResolveQuoteLocationCommand command,
            CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref replaced, 1) == 0)
            {
                await replace();
            }

            return await inner.ResolveAsync(command, cancellationToken);
        }
    }
}
