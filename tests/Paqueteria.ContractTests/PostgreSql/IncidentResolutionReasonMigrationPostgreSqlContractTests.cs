using Incidents.Infrastructure.Persistence.Migrations;
using Npgsql;
using Paqueteria.ContractTests.PostgreSql.Fixtures;
using Paqueteria.Infrastructure.Database.Baseline;

namespace Paqueteria.ContractTests.PostgreSql;

/// <summary>
/// INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26 on a real PostgreSQL 18 / PostGIS 3.6, as the migrator: the Incidents
/// lane step <c>20261226000400_AddIncidentResolutionReason</c> adds the protected resolution reason and its key version
/// with their check, is idempotent, refuses a partial or different shape, and rolls back only while no incident holds a
/// reason; Up, Down and Up again leave the same catalog.
/// </summary>
[Collection(PostgreSqlContractCollection.Name)]
[Trait("Category", "PostgreSqlContract")]
public sealed class IncidentResolutionReasonMigrationPostgreSqlContractTests(PostgreSqlContractFixture fixture)
{
    private static readonly string[] FullHistory =
    [
        AdoptCanonicalIncidentsBaseline.MigrationId,
        IndexIncidentEvidenceByOrderProof.MigrationId,
        AllowDispatchDecidedNextAction.MigrationId,
        AddIncidentResolutionReason.MigrationId,
    ];

    [PostgreSqlContractFact]
    public async Task The_shared_fixture_carries_the_resolution_reason_as_the_latest_incidents_step()
    {
        var verified = Assert.Single(ModuleMigrationCoordinator.VerifySources(), state => state.Module == "Incidents");
        Assert.Equal(AddIncidentResolutionReason.MigrationId, verified.MigrationId);
        Assert.Equal(FullHistory, await IncidentsLaneMigrations.HistoryAsync(fixture.DeploymentConnectionString));
        await AssertCanonicalShapeAsync(fixture.DeploymentConnectionString);
    }

    [PostgreSqlContractFact]
    public async Task Up_down_and_up_again_refuse_drift_and_roll_back_only_while_no_incident_holds_a_reason()
    {
        var connectionString = await fixture.CreateIsolatedDatabaseAsync("increasonlane");
        try
        {
            var baseline = await new DatabaseBaselineVerifier().VerifyAsync();
            Assert.Equal(
                DatabaseBaselineApplyStatus.Applied,
                (await new DatabaseBaselineDeployer().ApplyAsync(baseline, connectionString)).Status);
            // The frozen AI-06 table does not carry the lane-owned columns.
            Assert.Equal(0L, await ReasonObjectCountAsync(connectionString));

            var coordinator = new ModuleMigrationCoordinator();
            await coordinator.ApplyAsync(connectionString, CancellationToken.None);
            Assert.Equal(FullHistory, await IncidentsLaneMigrations.HistoryAsync(connectionString));
            Assert.Equal("APPLIED", await IncidentsLaneMigrations.LaneStatusAsync(connectionString));
            await AssertCanonicalShapeAsync(connectionString);

            // Running the Up SQL again changes nothing.
            await IncidentsLaneMigrations.MigrateSqlAsMigratorAsync(connectionString, AddIncidentResolutionReason.RenderUpSql());
            await AssertCanonicalShapeAsync(connectionString);

            // Drift is refused: a missing check, a different check, a column with a default.
            await ExpectUpRefusalAsync(
                connectionString,
                $"ALTER TABLE incidents.incidents DROP CONSTRAINT {AddIncidentResolutionReason.ReasonCheckName};",
                "incidents.incidents resolution reason columns or check are partially present",
                RestoreCheckSql());
            await ExpectUpRefusalAsync(
                connectionString,
                $"ALTER TABLE incidents.incidents DROP CONSTRAINT {AddIncidentResolutionReason.ReasonCheckName}; " +
                $"ALTER TABLE incidents.incidents ADD CONSTRAINT {AddIncidentResolutionReason.ReasonCheckName} CHECK (true);",
                "incidents.incidents resolution reason check differs from the decision",
                $"ALTER TABLE incidents.incidents DROP CONSTRAINT {AddIncidentResolutionReason.ReasonCheckName};" + RestoreCheckSql());
            await ExpectUpRefusalAsync(
                connectionString,
                "ALTER TABLE incidents.incidents ALTER COLUMN resolution_reason_pii_key_version SET DEFAULT 'inc001-v1';",
                "incidents.incidents resolution reason columns differ from the decision",
                "ALTER TABLE incidents.incidents ALTER COLUMN resolution_reason_pii_key_version DROP DEFAULT;");
            await AssertCanonicalShapeAsync(connectionString);

            // The check admits a reason only with its key version, on a closed incident, within the envelope bounds.
            var open = await InsertIncidentAsync(connectionString, "OPEN");
            var resolved = await InsertIncidentAsync(connectionString, "RESOLVED");
            foreach (var (incident, assignment) in new[]
                     {
                         (open, "resolution_reason_ciphertext=decode(repeat('ab',32),'hex'),resolution_reason_pii_key_version='inc001-v1'"),
                         (resolved, "resolution_reason_ciphertext=decode(repeat('ab',32),'hex')"),
                         (resolved, "resolution_reason_pii_key_version='inc001-v1'"),
                         (resolved, "resolution_reason_ciphertext=decode(repeat('ab',15),'hex'),resolution_reason_pii_key_version='inc001-v1'"),
                         (resolved, "resolution_reason_ciphertext=decode(repeat('ab',4097),'hex'),resolution_reason_pii_key_version='inc001-v1'"),
                         (resolved, "resolution_reason_ciphertext=decode(repeat('ab',32),'hex'),resolution_reason_pii_key_version='inc001 v1'"),
                         (resolved, "resolution_reason_ciphertext=decode(repeat('ab',32),'hex'),resolution_reason_pii_key_version=repeat('k',201)"),
                         (resolved, "resolution_reason_ciphertext=decode(repeat('ab',32),'hex'),resolution_reason_pii_key_version='inc001-v1',resolved_at=NULL"),
                     })
            {
                var refused = await Assert.ThrowsAsync<PostgresException>(() => UpdateAsync(connectionString, incident, assignment));
                Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
                Assert.Equal(AddIncidentResolutionReason.ReasonCheckName, refused.ConstraintName);
            }

            await UpdateAsync(
                connectionString,
                resolved,
                "resolution_reason_ciphertext=decode(repeat('ab',32),'hex'),resolution_reason_pii_key_version='inc001-v1'");

            // An incident holding a reason blocks the rollback, which changes nothing.
            var blocked = await Assert.ThrowsAsync<PostgresException>(() =>
                IncidentsLaneMigrations.RollBackAsMigratorAsync(connectionString, AddIncidentResolutionReason.MigrationId));
            Assert.Equal(AddIncidentResolutionReason.DowngradeBlockedMessage, blocked.MessageText);
            Assert.Equal("P0001", blocked.SqlState);
            Assert.Equal(FullHistory, await IncidentsLaneMigrations.HistoryAsync(connectionString));
            await AssertCanonicalShapeAsync(connectionString);
            Assert.Equal(0L, await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM pg_constraint WHERE conname='incidents_resolution_reason_downgrade_guard'"));
            Assert.Equal(1L, await ScalarAsync<long>(connectionString,
                $"SELECT count(*) FROM incidents.incidents WHERE id='{resolved:D}' AND resolution_reason_ciphertext IS NOT NULL"));

            // Without a reason it drops exactly the check and the two columns; the incidents stay.
            await UpdateAsync(
                connectionString,
                resolved,
                "resolution_reason_ciphertext=NULL,resolution_reason_pii_key_version=NULL");
            await IncidentsLaneMigrations.RollBackAsMigratorAsync(connectionString, AddIncidentResolutionReason.MigrationId);
            Assert.Equal(FullHistory[..3], await IncidentsLaneMigrations.HistoryAsync(connectionString));
            Assert.Equal("PENDING", await IncidentsLaneMigrations.LaneStatusAsync(connectionString));
            Assert.Equal(0L, await ReasonObjectCountAsync(connectionString));
            Assert.Equal(0L, await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM pg_constraint WHERE conrelid='incidents.incidents'::regclass AND conname LIKE 'incidents_resolution_reason%'"));
            Assert.Equal(2L, await ScalarAsync<long>(connectionString,
                $"SELECT count(*) FROM incidents.incidents WHERE id IN ('{open:D}','{resolved:D}')"));

            // Up again through the canonical migrator: the same catalog, and no incident holds a reason.
            await coordinator.ApplyAsync(connectionString, CancellationToken.None);
            Assert.All(
                await coordinator.AssertAsync(connectionString, CancellationToken.None),
                state => Assert.Equal("APPLIED", state.Status));
            Assert.Equal(FullHistory, await IncidentsLaneMigrations.HistoryAsync(connectionString));
            await AssertCanonicalShapeAsync(connectionString);
            Assert.Equal(0L, await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM incidents.incidents WHERE resolution_reason_ciphertext IS NOT NULL OR resolution_reason_pii_key_version IS NOT NULL"));
        }
        finally
        {
            await fixture.DropIsolatedDatabaseAsync(connectionString);
        }
    }

    /// <summary>The two columns and the check exactly as the decision defines them, under FORCE RLS.</summary>
    private static async Task AssertCanonicalShapeAsync(string connectionString)
    {
        Assert.Equal(
            AddIncidentResolutionReason.ContractColumns,
            await ScalarAsync<string[]>(connectionString, """
                SELECT array_agg(column_name || ':' || data_type || ':' || is_nullable || ':' || COALESCE(column_default,'')
                  ORDER BY column_name)
                FROM information_schema.columns
                WHERE table_schema='incidents' AND table_name='incidents'
                  AND column_name IN ('resolution_reason_ciphertext','resolution_reason_pii_key_version')
                """));
        Assert.Equal(
            $"{AddIncidentResolutionReason.ReasonCheckName}:{AddIncidentResolutionReason.ReasonCheckDefinition}:true",
            await ScalarAsync<string>(connectionString, $"""
                SELECT conname || ':' || pg_get_constraintdef(oid) || ':' || convalidated::text
                FROM pg_constraint
                WHERE conrelid='incidents.incidents'::regclass AND conname='{AddIncidentResolutionReason.ReasonCheckName}'
                """));
        Assert.True(await ScalarAsync<bool>(connectionString,
            "SELECT relrowsecurity AND relforcerowsecurity FROM pg_class WHERE oid='incidents.incidents'::regclass"));
    }

    private static Task<long> ReasonObjectCountAsync(string connectionString) =>
        ScalarAsync<long>(connectionString, """
            SELECT (SELECT count(*) FROM information_schema.columns
                    WHERE table_schema='incidents' AND table_name='incidents'
                      AND column_name IN ('resolution_reason_ciphertext','resolution_reason_pii_key_version'))
                 + (SELECT count(*) FROM pg_constraint
                    WHERE conrelid='incidents.incidents'::regclass AND conname='incidents_resolution_reason_check')
            """);

    private static string RestoreCheckSql()
    {
        var ddl = AddIncidentResolutionReason.CanonicalDdl;
        return "ALTER TABLE incidents.incidents " + ddl[ddl.IndexOf("ADD CONSTRAINT", StringComparison.Ordinal)..];
    }

    private static async Task ExpectUpRefusalAsync(string connectionString, string drift, string message, string restore)
    {
        await ExecuteAsync(connectionString, drift);
        var refused = await Assert.ThrowsAsync<PostgresException>(() =>
            IncidentsLaneMigrations.MigrateSqlAsMigratorAsync(connectionString, AddIncidentResolutionReason.RenderUpSql()));
        Assert.Equal(message, refused.MessageText);
        await ExecuteAsync(connectionString, restore);
        await AssertCanonicalShapeAsync(connectionString);
    }

    /// <summary>
    /// An incident as the service writes it, closed or not. Only the reason check matters here, so the seed skips the
    /// triggers of its own transaction (the deferred evidence rule and the references to an order this isolated database
    /// does not hold); the check constraints still apply.
    /// </summary>
    private static async Task<Guid> InsertIncidentAsync(string connectionString, string status)
    {
        var incidentId = Guid.NewGuid();
        await ExecuteReplicaAsync(
            connectionString,
            """
            INSERT INTO incidents.incidents(
              id,order_id,owner_org_id,incident_type,severity,status,custody_acquired,
              created_by,created_at,reason_code,next_action,occurred_at,sla_due_at,resolved_at)
            VALUES (
              @incident,gen_random_uuid(),gen_random_uuid(),'FAILED_DELIVERY_ATTEMPT','HIGH',@status,false,
              gen_random_uuid(),clock_timestamp(),'SECURITY_RISK','RESCHEDULED',
              clock_timestamp(),clock_timestamp()+interval '8 hours',
              CASE WHEN @status IN ('RESOLVED','REJECTED') THEN clock_timestamp() END)
            """,
            new NpgsqlParameter("incident", incidentId),
            new NpgsqlParameter("status", status));
        return incidentId;
    }

    private static Task UpdateAsync(string connectionString, Guid incidentId, string assignment) =>
        ExecuteReplicaAsync(
            connectionString,
            $"UPDATE incidents.incidents SET {assignment} WHERE id=@incident",
            new NpgsqlParameter("incident", incidentId));

    private static async Task ExecuteReplicaAsync(string connectionString, string sql, params NpgsqlParameter[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var replica = new NpgsqlCommand("SET LOCAL session_replication_role=replica", connection, transaction))
        {
            await replica.ExecuteNonQueryAsync();
        }

        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            command.Parameters.AddRange(parameters);
            await command.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }
}
