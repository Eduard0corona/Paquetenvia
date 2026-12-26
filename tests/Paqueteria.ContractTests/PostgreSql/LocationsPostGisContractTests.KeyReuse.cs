using Custody.Application.Cleanup;
using Custody.Infrastructure.Cleanup;
using Locations.Application.Locations;
using Npgsql;
using NpgsqlTypes;
using Paqueteria.ContractTests.PostgreSql.Fixtures;

namespace Paqueteria.ContractTests.PostgreSql;

/// <summary>
/// CREATE-LOCATION-KEY-REUSE-2026-12-26: createLocation binds its Idempotency-Key to the canonical request in
/// platform.idempotency_keys (scope GEO-001:CREATE_LOCATION). The same request replays the location; another request is
/// a conflict that writes nothing; a request that creates nothing leaves the key free; after the OPS-003 purge the key
/// creates a new location, as createQuote does after PRC-001-DEF-002, and never returns the earlier one.
/// </summary>
public sealed partial class LocationsPostGisContractTests
{
    private const string CreateLocationScope = "GEO-001:CREATE_LOCATION";

    [PostgreSqlContractFact]
    public async Task Same_key_and_request_replays_the_location_and_binds_the_key_once()
    {
        var scenario = await SeedAsync(includeExcludedZone: false);
        try
        {
            await using var scope = CreateRuntimeScope();
            var key = $"geo001-x17-replay-{Guid.NewGuid():N}";
            var command = CreateCommand(scenario, key);

            var created = await scope.Service.CreateAsync(command, default);
            // The same number typed with separators instead of +52 is the same request (ORD-PHONE-PLUS52-LOCATIONS).
            var replayed = await scope.Service.CreateAsync(command with { Phone = "614 123 4567" }, default);

            Assert.Equal(ServiceabilityStatus.Serviceable, created.Status);
            Assert.Equal(ServiceabilityStatus.Serviceable, replayed.Status);
            Assert.Equal(created.Location, replayed.Location);
            await AssertCountsAsync(scenario, locations: 1, audits: 1, keys: 1);

            await using var binding = fixture.AdminDataSource.CreateCommand(
                """
                SELECT i.response_status,i.response_body IS NULL,i.resource_id,octet_length(i.request_hash),
                       i.expires_at - i.created_at = interval '24 hours',i.created_at = l.created_at
                FROM platform.idempotency_keys i
                JOIN locations.locations l ON l.id=i.resource_id
                WHERE i.owner_org_id=@org AND i.scope=@scope AND i.idempotency_key=@key
                """);
            binding.Parameters.Add(P("org", scenario.OrganizationId));
            binding.Parameters.Add(Text("scope", CreateLocationScope));
            binding.Parameters.Add(Text("key", key));
            await using var reader = await binding.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(201, reader.GetInt32(0));
            Assert.True(reader.GetBoolean(1));
            Assert.Equal(created.Location!.Id, reader.GetGuid(2));
            Assert.Equal(32, reader.GetInt32(3));
            Assert.True(reader.GetBoolean(4));
            Assert.True(reader.GetBoolean(5));
            Assert.False(await reader.ReadAsync());
        }
        finally
        {
            await CleanupAsync(scenario);
        }
    }

    [PostgreSqlContractFact]
    public async Task Same_key_with_another_request_is_a_conflict_and_writes_nothing()
    {
        var scenario = await SeedAsync(includeExcludedZone: false);
        try
        {
            await using var scope = CreateRuntimeScope();
            var key = $"geo001-x17-conflict-{Guid.NewGuid():N}";
            var command = CreateCommand(scenario, key);
            var created = await scope.Service.CreateAsync(command, default);
            var rowBefore = await LocationRowAsync(created.Location!.Id);

            CreateLocationCommand[] others =
            [
                command with { AddressText = "Synthetic private address 2" },
                command with { AddressSummary = "Synthetic summary 2" },
                command with { ContactName = null },
                command with { Phone = "6149876543" },
                command with { Lat = 28.62, Lng = -106.08 },
                command with { ServiceAreaId = null },
                // Outside the coverage: the conflict is decided before coverage is evaluated.
                command with { Lat = 28.63, Lng = -105.90 },
            ];
            foreach (var other in others)
            {
                await Assert.ThrowsAsync<LocationIdempotencyConflictException>(() => scope.Service.CreateAsync(other, default));
            }

            Assert.Equal(rowBefore, await LocationRowAsync(created.Location.Id));
            await AssertCountsAsync(scenario, locations: 1, audits: 1, keys: 1);
            Assert.Equal(created.Location, (await scope.Service.CreateAsync(command, default)).Location);
        }
        finally
        {
            await CleanupAsync(scenario);
        }
    }

    [PostgreSqlContractFact]
    public async Task Concurrent_requests_under_one_key_create_one_location_and_conflict_the_other_request()
    {
        var scenario = await SeedAsync(includeExcludedZone: false);
        var scopes = Enumerable.Range(0, 8).Select(_ => CreateRuntimeScope()).ToArray();
        try
        {
            var key = $"geo001-x17-race-{Guid.NewGuid():N}";
            var first = CreateCommand(scenario, key) with { AddressSummary = "Synthetic summary first" };
            var second = first with { AddressSummary = "Synthetic summary second", Lat = 28.62, Lng = -106.08 };

            var outcomes = await Task.WhenAll(scopes.Select((scope, index) => RunAsync(scope, index % 2 == 0 ? first : second)));

            var created = outcomes.Where(outcome => outcome.Location is not null).ToArray();
            Assert.NotEmpty(created);
            Assert.Single(created.Select(outcome => outcome.Location!.Id).Distinct());
            var winner = created[0].Command;
            Assert.All(created, outcome => Assert.Same(winner, outcome.Command));
            Assert.All(
                outcomes.Where(outcome => !ReferenceEquals(outcome.Command, winner)),
                outcome => Assert.IsType<LocationIdempotencyConflictException>(outcome.Failure));
            Assert.Equal(4, created.Length);
            Assert.Equal(winner.AddressSummary, created[0].Location!.AddressSummary);
            await AssertCountsAsync(scenario, locations: 1, audits: 1, keys: 1);
        }
        finally
        {
            foreach (var scope in scopes)
            {
                await scope.DisposeAsync();
            }

            await CleanupAsync(scenario);
        }

        static async Task<(CreateLocationCommand Command, LocationResult? Location, Exception? Failure)> RunAsync(
            RuntimeScope scope,
            CreateLocationCommand command)
        {
            try
            {
                var result = await scope.Service.CreateAsync(command, default);
                return (command, result.Location, null);
            }
            catch (LocationIdempotencyConflictException exception)
            {
                return (command, null, exception);
            }
        }
    }

    [PostgreSqlContractFact]
    public async Task After_the_purge_the_key_creates_a_new_location_and_never_returns_the_earlier_one()
    {
        var scenario = await SeedAsync(includeExcludedZone: false);
        try
        {
            await using var scope = CreateRuntimeScope();
            var key = $"geo001-x17-purge-{Guid.NewGuid():N}";
            var command = CreateCommand(scenario, key);
            var original = (await scope.Service.CreateAsync(command, default)).Location!;
            var originalRow = await LocationRowAsync(original.Id);

            await BackdateAndPurgeBindingAsync(scenario, key);
            var other = (await scope.Service.CreateAsync(
                command with { AddressSummary = "Synthetic summary 2", Lat = 28.62, Lng = -106.08 },
                default)).Location!;

            Assert.NotEqual(original.Id, other.Id);
            Assert.Equal("Synthetic summary 2", other.AddressSummary);
            Assert.Equal(originalRow, await LocationRowAsync(original.Id));

            // The same request after another purge cannot be told from a new one, so it also gets a new location.
            await BackdateAndPurgeBindingAsync(scenario, key);
            var again = (await scope.Service.CreateAsync(command, default)).Location!;

            Assert.DoesNotContain(again.Id, new[] { original.Id, other.Id });
            Assert.Equal(originalRow, await LocationRowAsync(original.Id));
            await AssertCountsAsync(scenario, locations: 3, audits: 3, keys: 1);
            Assert.Equal(again.Id, await ScalarAsync<Guid>(
                "SELECT resource_id FROM platform.idempotency_keys WHERE owner_org_id=@org AND scope=@scope AND idempotency_key=@key",
                P("org", scenario.OrganizationId),
                Text("scope", CreateLocationScope),
                Text("key", key)));
        }
        finally
        {
            await CleanupAsync(scenario);
        }
    }

    [PostgreSqlContractFact]
    public async Task A_request_that_creates_no_location_leaves_the_key_free()
    {
        var scenario = await SeedAsync(includeExcludedZone: false);
        try
        {
            await using var scope = CreateRuntimeScope();
            var key = $"geo001-x17-free-{Guid.NewGuid():N}";
            var command = CreateCommand(scenario, key);

            var outside = await scope.Service.CreateAsync(command with { Lat = 28.63, Lng = -105.90 }, default);
            Assert.Equal(ServiceabilityStatus.OutsideServiceArea, outside.Status);
            Assert.Null(outside.Location);
            await AssertCountsAsync(scenario, locations: 0, audits: 0, keys: 0);

            var created = await scope.Service.CreateAsync(command, default);
            Assert.Equal(ServiceabilityStatus.Serviceable, created.Status);
            await AssertCountsAsync(scenario, locations: 1, audits: 1, keys: 1);
        }
        finally
        {
            await CleanupAsync(scenario);
        }
    }

    [PostgreSqlContractFact]
    public async Task The_same_key_in_two_tenants_creates_two_locations()
    {
        var first = await SeedAsync(includeExcludedZone: false);
        var second = await SeedAsync(includeExcludedZone: false);
        try
        {
            await using var scope = CreateRuntimeScope();
            var key = $"geo001-x17-tenant-{Guid.NewGuid():N}";

            var inFirst = await scope.Service.CreateAsync(CreateCommand(first, key), default);
            var inSecond = await scope.Service.CreateAsync(CreateCommand(second, key), default);

            Assert.Equal(ServiceabilityStatus.Serviceable, inFirst.Status);
            Assert.Equal(ServiceabilityStatus.Serviceable, inSecond.Status);
            Assert.NotEqual(inFirst.Location!.Id, inSecond.Location!.Id);
            await AssertCountsAsync(first, locations: 1, audits: 1, keys: 1);
            await AssertCountsAsync(second, locations: 1, audits: 1, keys: 1);
        }
        finally
        {
            await CleanupAsync(first);
            await CleanupAsync(second);
        }
    }

    private async Task AssertCountsAsync(Scenario scenario, long locations, long audits, long keys)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            """
            SELECT (SELECT count(*) FROM locations.locations WHERE owner_org_id=@org),
                   (SELECT count(*) FROM platform.audit_logs WHERE org_id=@org AND action='LOCATION_CREATED'),
                   (SELECT count(*) FROM platform.idempotency_keys WHERE owner_org_id=@org AND scope=@scope)
            """);
        command.Parameters.Add(P("org", scenario.OrganizationId));
        command.Parameters.Add(Text("scope", CreateLocationScope));
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal((locations, audits, keys), (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)));
    }

    private Task<string> LocationRowAsync(Guid locationId) =>
        ScalarAsync<string>("SELECT l::text FROM locations.locations l WHERE l.id=@id", P("id", locationId));

    private async Task BackdateAndPurgeBindingAsync(Scenario scenario, string key)
    {
        await ExecuteAdminAsync(
            """
            UPDATE platform.idempotency_keys
            SET created_at=clock_timestamp() - interval '80 hours', expires_at=clock_timestamp() - interval '79 hours'
            WHERE owner_org_id=@org AND scope='GEO-001:CREATE_LOCATION' AND idempotency_key=@key;
            """,
            P("org", scenario.OrganizationId),
            Text("key", key));
        var gateway = new PostgreSqlOperationalCleanupGateway(fixture.WorkerDataSource, 30);
        Assert.True(await gateway.PurgeExpiredIdempotencyKeysAsync(
            DateTimeOffset.UtcNow,
            OperationalCleanupLimits.MaximumIdempotencyBatchSize,
            dryRun: false,
            CancellationToken.None) >= 1);
        Assert.Equal(0L, await ScalarAsync<long>(
            "SELECT count(*) FROM platform.idempotency_keys WHERE owner_org_id=@org AND scope=@scope",
            P("org", scenario.OrganizationId),
            Text("scope", CreateLocationScope)));
    }

    private async Task<T> ScalarAsync<T>(string sql, params NpgsqlParameter[] parameters)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(sql);
        command.Parameters.AddRange(parameters);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static NpgsqlParameter<string> Text(string name, string value) =>
        new(name, NpgsqlDbType.Text) { TypedValue = value };
}
