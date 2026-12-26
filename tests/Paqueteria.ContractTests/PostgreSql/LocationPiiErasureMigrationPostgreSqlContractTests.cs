using Locations.Infrastructure.Persistence;
using Locations.Infrastructure.Persistence.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Paqueteria.ContractTests.PostgreSql.Fixtures;
using Paqueteria.Infrastructure.Database.Baseline;
using Paqueteria.Infrastructure.Tenancy;

namespace Paqueteria.ContractTests.PostgreSql;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006 part C; AI-06 declared contract) on a real PostgreSQL 18 / PostGIS 3.6:
/// the Locations lane step <c>20261226000200_AddLocationPiiErasure</c> adopts the AI-06 erasure columns, check and index
/// on a fresh installation and creates them on one whose baseline predates them (no row rewritten); it is idempotent,
/// refuses drift, and its rollback refuses while any location is erased; Up, Down and Up again leave the same catalog,
/// and the baseline assertions accept each state the recorded history allows.
/// </summary>
[Collection(PostgreSqlContractCollection.Name)]
[Trait("Category", "PostgreSqlContract")]
public sealed class LocationPiiErasureMigrationPostgreSqlContractTests(PostgreSqlContractFixture fixture)
{
    private const string Module = "Locations";

    private static readonly string[] FullHistory =
        [AdoptCanonicalLocationsBaseline.MigrationId, AddRecipientNoticeContact.MigrationId, AddLocationPiiErasure.MigrationId];

    [PostgreSqlContractFact]
    public async Task The_shared_fixture_carries_the_erasure_step_as_the_latest_locations_migration()
    {
        var verified = Assert.Single(ModuleMigrationCoordinator.VerifySources(), state => state.Module == Module);
        Assert.Equal(AddLocationPiiErasure.MigrationId, verified.MigrationId);
        Assert.Equal(FullHistory, await HistoryAsync(fixture.DeploymentConnectionString));
        await AssertCanonicalShapeAsync(fixture.DeploymentConnectionString);
    }

    [PostgreSqlContractFact]
    public async Task Up_down_and_up_again_adopt_create_refuse_drift_and_roll_back_only_without_erased_rows()
    {
        var connectionString = await fixture.CreateIsolatedDatabaseAsync("ops006lane");
        try
        {
            var baseline = await new DatabaseBaselineVerifier().VerifyAsync();
            Assert.Equal(
                DatabaseBaselineApplyStatus.Applied,
                (await new DatabaseBaselineDeployer().ApplyAsync(baseline, connectionString)).Status);
            // A fresh AI-06 baseline already carries the erasure shape (the deployer's assertions passed).
            await AssertCanonicalShapeAsync(connectionString);

            var coordinator = new ModuleMigrationCoordinator();
            await coordinator.ApplyAsync(connectionString, CancellationToken.None);
            Assert.Equal(FullHistory, await HistoryAsync(connectionString));
            Assert.Equal("APPLIED", await LaneStatusAsync(coordinator, connectionString));
            await AssertCanonicalShapeAsync(connectionString);
            await AssertBaselineAsync(connectionString);

            // Running the Up SQL again changes nothing.
            await ExecuteAsMigratorAsync(connectionString, AddLocationPiiErasure.RenderUpSql());
            await AssertCanonicalShapeAsync(connectionString);

            // Drift is refused: a missing index, a different check, a different index, a retyped or required column.
            await ExpectUpRefusalAsync(
                connectionString,
                "DROP INDEX locations.locations_owner_unerased_idx;",
                "locations.locations erasure column, check or index is partially present",
                "CREATE INDEX locations_owner_unerased_idx ON locations.locations(owner_org_id,created_at) WHERE pii_erased_at IS NULL;");
            await ExpectUpRefusalAsync(
                connectionString,
                "ALTER TABLE locations.locations DROP CONSTRAINT locations_pii_erased_check; ALTER TABLE locations.locations ADD CONSTRAINT locations_pii_erased_check CHECK (true);",
                "locations.locations erasure check differs from the OPS-006 contract",
                "ALTER TABLE locations.locations DROP CONSTRAINT locations_pii_erased_check;" + CheckDdl);
            await ExpectUpRefusalAsync(
                connectionString,
                "DROP INDEX locations.locations_owner_unerased_idx; CREATE INDEX locations_owner_unerased_idx ON locations.locations(owner_org_id);",
                "locations.locations erasure index differs from the OPS-006 contract",
                "DROP INDEX locations.locations_owner_unerased_idx; CREATE INDEX locations_owner_unerased_idx ON locations.locations(owner_org_id,created_at) WHERE pii_erased_at IS NULL;");
            await ExpectUpRefusalAsync(
                connectionString,
                "ALTER TABLE locations.locations ALTER COLUMN pii_key_version SET NOT NULL;",
                "locations.locations erasure columns differ from the OPS-006 contract",
                "ALTER TABLE locations.locations ALTER COLUMN pii_key_version DROP NOT NULL;");
            await AssertCanonicalShapeAsync(connectionString);

            var org = Guid.NewGuid();
            var city = Guid.NewGuid();
            await ExecuteAsync(connectionString,
                """
                INSERT INTO organizations.organizations(id,legal_name,display_name,organization_type)
                VALUES (@org,'OPS-006 lane','OPS-006 lane','BUSINESS');
                INSERT INTO locations.cities(id,state_code,name,timezone) VALUES (@city,'SI',@city_name,'America/Mazatlan');
                """,
                new("org", org), new("city", city), new("city_name", $"OPS-006 {city:N}"));
            var kept = Guid.NewGuid();
            var erased = Guid.NewGuid();
            await InsertLocationAsync(connectionString, kept, org, city);
            await InsertLocationAsync(connectionString, erased, org, city);

            // The check admits only a kept or a fully erased row.
            foreach (var invalid in new[]
                     {
                         "pii_erased_at=clock_timestamp()",
                         "pii_erased_at=clock_timestamp(),address_ciphertext=NULL",
                         "address_ciphertext=NULL,pii_key_version=NULL",
                         "pii_erased_at=clock_timestamp(),address_ciphertext=NULL,pii_key_version=NULL,phone_ciphertext='\\x01'",
                     })
            {
                var refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                    connectionString, $"UPDATE locations.locations SET {invalid} WHERE id=@id", new NpgsqlParameter("id", erased)));
                Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
                Assert.Equal(AddLocationPiiErasure.ErasedCheckName, refused.ConstraintName);
            }

            await ExecuteAsync(connectionString, SyntheticLocationErasure.Sql, SyntheticLocationErasure.Location(erased));

            // An erased row blocks the rollback, which changes nothing.
            var blocked = await Assert.ThrowsAnyAsync<Exception>(() => RollBackAsync(connectionString));
            var postgres = blocked as PostgresException ?? blocked.InnerException as PostgresException;
            Assert.NotNull(postgres);
            Assert.Equal(AddLocationPiiErasure.DowngradeBlockedMessage, postgres.MessageText);
            Assert.Equal(FullHistory, await HistoryAsync(connectionString));
            await AssertCanonicalShapeAsync(connectionString);
            Assert.Equal(
                0L,
                await ScalarAsync<long>(connectionString,
                    "SELECT count(*) FROM pg_constraint WHERE conname='locations_pii_erasure_downgrade_guard'"));

            // Without an erased row it drops exactly the index, the check and the column and makes the address required.
            await ExecuteAsync(connectionString, "DELETE FROM locations.locations WHERE id=@id", new NpgsqlParameter("id", erased));
            await RollBackAsync(connectionString);
            Assert.Equal(FullHistory[..2], await HistoryAsync(connectionString));
            Assert.Equal("PENDING", await LaneStatusAsync(coordinator, connectionString));
            Assert.Equal(AddLocationPiiErasure.PreviousColumns, await ColumnsAsync(connectionString));
            Assert.Equal(0L, await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM pg_constraint WHERE conrelid='locations.locations'::regclass AND conname LIKE 'locations_pii_erase%'"));
            Assert.Equal(0L, await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM pg_class WHERE relname='locations_owner_unerased_idx'"));
            Assert.Equal(1L, await ScalarAsync<long>(connectionString, $"SELECT count(*) FROM locations.locations WHERE id='{kept}'"));
            // An installation whose Locations lane has not recorded the step passes with the earlier shape.
            await AssertBaselineAsync(connectionString);

            // Up again on what is now an upgraded installation: the canonical DDL runs and the existing row is kept.
            await coordinator.ApplyAsync(connectionString, CancellationToken.None);
            Assert.All(
                await coordinator.AssertAsync(connectionString, CancellationToken.None),
                state => Assert.Equal("APPLIED", state.Status));
            Assert.Equal(FullHistory, await HistoryAsync(connectionString));
            await AssertCanonicalShapeAsync(connectionString);
            await AssertBaselineAsync(connectionString);
            Assert.Equal(
                1L,
                await ScalarAsync<long>(connectionString,
                    $"SELECT count(*) FROM locations.locations WHERE id='{kept}' AND pii_erased_at IS NULL AND address_ciphertext IS NOT NULL"));

            // The recorded step requires the exact shape: the baseline assertions refuse drift.
            await ExecuteAsync(connectionString, "DROP INDEX locations.locations_owner_unerased_idx;");
            var drift = await Assert.ThrowsAsync<DatabaseAssertionException>(() => AssertBaselineAsync(connectionString));
            Assert.Contains(drift.Violations, violation => violation.Contains("erasure", StringComparison.Ordinal));
            await ExecuteAsync(
                connectionString,
                "CREATE INDEX locations_owner_unerased_idx ON locations.locations(owner_org_id,created_at) WHERE pii_erased_at IS NULL;");
            await AssertBaselineAsync(connectionString);
        }
        finally
        {
            await fixture.DropIsolatedDatabaseAsync(connectionString);
        }
    }

    /// <summary>The erasure check, as AI-06 declares it.</summary>
    private const string CheckDdl =
        """
        ALTER TABLE locations.locations ADD CONSTRAINT locations_pii_erased_check CHECK (
          (pii_erased_at IS NULL AND address_ciphertext IS NOT NULL AND pii_key_version IS NOT NULL)
          OR (pii_erased_at IS NOT NULL AND address_ciphertext IS NULL AND pii_key_version IS NULL
            AND contact_name_ciphertext IS NULL AND phone_ciphertext IS NULL AND email_ciphertext IS NULL
            AND notice_phone_ciphertext IS NULL AND notice_email_ciphertext IS NULL AND notice_key_version IS NULL));
        """;

    private static async Task ExpectUpRefusalAsync(string connectionString, string drift, string message, string repair)
    {
        await ExecuteAsync(connectionString, drift);
        var refused = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecuteAsMigratorAsync(connectionString, AddLocationPiiErasure.RenderUpSql()));
        Assert.Equal(message, refused.MessageText);
        await ExecuteAsync(connectionString, repair);
    }

    private static async Task AssertCanonicalShapeAsync(string connectionString)
    {
        Assert.Equal(AddLocationPiiErasure.ContractColumns, await ColumnsAsync(connectionString));
        Assert.Equal(DatabaseBaselineAssertions.LocationPiiErasureColumns, await ColumnsAsync(connectionString));
        Assert.Equal(
            DatabaseBaselineAssertions.LocationPiiErasureChecks,
            await ListAsync(connectionString,
                """
                SELECT conname || ':' || pg_get_constraintdef(oid) || ':' || convalidated::text
                FROM pg_constraint
                WHERE conrelid='locations.locations'::regclass AND contype='c' AND conname='locations_pii_erased_check'
                """));
        Assert.Equal(
            DatabaseBaselineAssertions.LocationPiiErasureIndexes,
            await ListAsync(connectionString,
                """
                SELECT pg_get_indexdef(i.indexrelid) || ':' || i.indisvalid::text
                FROM pg_index i JOIN pg_class c ON c.oid=i.indexrelid
                WHERE i.indrelid='locations.locations'::regclass AND c.relname='locations_owner_unerased_idx'
                """));
        Assert.Equal(
            "true|true|paqueteria_migrator",
            await ScalarAsync<string>(connectionString,
                "SELECT relrowsecurity::text || '|' || relforcerowsecurity::text || '|' || pg_get_userbyid(relowner) FROM pg_class WHERE oid='locations.locations'::regclass"));
        // The runtime roles keep exactly their AI-18 table privileges.
        Assert.Equal(
            "t|t|t|t",
            await ScalarAsync<string>(connectionString,
                """
                SELECT concat_ws('|',
                  has_table_privilege('paqueteria_worker','locations.locations','SELECT'),
                  has_table_privilege('paqueteria_worker','locations.locations','UPDATE'),
                  has_table_privilege('paqueteria_app','locations.locations','SELECT'),
                  has_table_privilege('paqueteria_app','locations.locations','UPDATE'))
                """));
    }

    /// <summary>
    /// Rolls the step back exactly as EF Core's migrator does, as <c>paqueteria_migrator</c>: its Down operations through
    /// the provider's SQL generator and the removal of its history row, in one transaction.
    /// </summary>
    private static async Task RollBackAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var role = new NpgsqlCommand("SET ROLE paqueteria_migrator", connection))
        {
            await role.ExecuteNonQueryAsync();
        }

        var options = new DbContextOptionsBuilder<LocationsDbContext>()
            .UseNpgsql(connection, postgres =>
            {
                postgres.UseNetTopologySuite();
                postgres.MigrationsAssembly(typeof(LocationsDbContext).Assembly.FullName);
                postgres.MigrationsHistoryTable("__ef_migrations_history_locations", "platform");
            })
            .Options;
        await using var context = new LocationsDbContext(options, new TenantDatabaseExecutionState());
        var assembly = context.GetService<IMigrationsAssembly>();
        var migration = assembly.CreateMigration(
            assembly.Migrations[AddLocationPiiErasure.MigrationId],
            context.Database.ProviderName!);
        var commands = context.GetService<IMigrationsSqlGenerator>().Generate(migration.DownOperations);
        var history = context.GetService<IHistoryRepository>().GetDeleteScript(AddLocationPiiErasure.MigrationId);

        await using var transaction = await connection.BeginTransactionAsync();
        foreach (var sql in commands.Select(command => command.CommandText).Append(history))
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }

    private static async Task AssertBaselineAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await new DatabaseBaselineAssertions().AssertAsync(connection, transaction);
        await transaction.RollbackAsync();
    }

    private static Task InsertLocationAsync(string connectionString, Guid location, Guid org, Guid city) =>
        ExecuteAsync(connectionString,
            """
            INSERT INTO locations.locations(id,owner_org_id,city_id,point,address_ciphertext,address_summary,pii_key_version)
            VALUES (@id,@org,@city,ST_SetSRID(ST_MakePoint(-107.4,24.8),4326),'\x01','Synthetic quote destination','geo001-mock-v1');
            """,
            new("id", location), new("org", org), new("city", city));

    private static Task<string[]> ColumnsAsync(string connectionString) =>
        ListAsync(connectionString,
            """
            SELECT column_name || ':' || data_type || ':' || is_nullable || ':' || COALESCE(column_default,'')
            FROM information_schema.columns
            WHERE table_schema='locations' AND table_name='locations'
              AND column_name IN ('address_ciphertext','pii_erased_at','pii_key_version')
            ORDER BY column_name
            """);

    private static Task<string[]> HistoryAsync(string connectionString) =>
        ListAsync(connectionString, "SELECT \"MigrationId\" FROM platform.__ef_migrations_history_locations ORDER BY 1");

    private static async Task<string> LaneStatusAsync(ModuleMigrationCoordinator coordinator, string connectionString) =>
        (await coordinator.PlanAsync(connectionString, CancellationToken.None))
            .Single(state => state.Module == Module)
            .Status;

    private static async Task ExecuteAsMigratorAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var role = new NpgsqlCommand("SET ROLE paqueteria_migrator", connection))
        {
            await role.ExecuteNonQueryAsync();
        }

        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(string connectionString, string sql, params NpgsqlParameter[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<string[]> ListAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        var values = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            values.Add(reader.GetString(0));
        }

        return [.. values];
    }
}
