using System.Globalization;
using Custody.Infrastructure.Persistence;
using Custody.Infrastructure.Persistence.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Paqueteria.ContractTests.PostgreSql.Fixtures;
using Paqueteria.Infrastructure.Database.Baseline;
using Paqueteria.Infrastructure.Tenancy;

namespace Paqueteria.ContractTests.PostgreSql;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006 part D; AI-06 and AI-18 declared contract, deployment assertion 45) on a
/// real PostgreSQL 18 / PostGIS 3.6: the Custody lane step <c>20261226000300_AddProofObjectErasures</c> creates the
/// append-only record of deleted proof objects (Up, Down and Up again; the Down refuses while any record exists), with
/// exactly the declared catalog; FORCE RLS lets the owner or the operator read a record and only the owner write one;
/// the consistency trigger refuses a record that does not match a proof the inserting role can see; no runtime role can
/// change or remove a record.
/// </summary>
[Collection(PostgreSqlContractCollection.Name)]
[Trait("Category", "PostgreSqlContract")]
public sealed class ProofObjectErasuresMigrationPostgreSqlContractTests(PostgreSqlContractFixture fixture)
{
    private const string Module = "Custody";

    [PostgreSqlContractFact]
    public async Task The_shared_fixture_carries_the_record_step_as_the_latest_custody_migration_with_the_exact_catalog()
    {
        var verified = Assert.Single(ModuleMigrationCoordinator.VerifySources(), state => state.Module == Module);
        Assert.Equal(AddProofObjectErasures.MigrationId, verified.MigrationId);
        Assert.Equal(
            [AdoptCanonicalCustodyProofsBaseline.MigrationId, AddOperationalCleanupExecutor.MigrationId,
             AddBffSessionPurge.MigrationId, AddProofObjectErasures.MigrationId],
            await HistoryAsync(fixture.DeploymentConnectionString));
        await AssertCanonicalShapeAsync(fixture.DeploymentConnectionString);
        await using var connection = await fixture.AdminDataSource.OpenConnectionAsync();
        await new DatabaseBaselineAssertions().AssertAsync(connection);
    }

    [PostgreSqlContractFact]
    public async Task Up_down_and_up_again_create_the_table_refuse_drift_and_roll_back_only_without_records()
    {
        var connectionString = await fixture.CreateIsolatedDatabaseAsync("ops006photo");
        try
        {
            var baseline = await new DatabaseBaselineVerifier().VerifyAsync();
            Assert.Equal(
                DatabaseBaselineApplyStatus.Applied,
                (await new DatabaseBaselineDeployer().ApplyAsync(baseline, connectionString)).Status);
            // The AI-06 baseline declares the table in comments only: a fresh installation gets it from the lane step.
            Assert.False(await TableExistsAsync(connectionString));

            var coordinator = new ModuleMigrationCoordinator();
            await coordinator.ApplyAsync(connectionString, CancellationToken.None);
            Assert.Equal(AddProofObjectErasures.MigrationId, (await HistoryAsync(connectionString))[^1]);
            Assert.Equal("APPLIED", await LaneStatusAsync(coordinator, connectionString));
            await AssertCanonicalShapeAsync(connectionString);
            await AssertBaselineAsync(connectionString);

            // A table or trigger function of that name that already exists is refused, never altered.
            var refused = await Assert.ThrowsAsync<PostgresException>(() =>
                ExecuteAsMigratorInTransactionAsync(connectionString, AddProofObjectErasures.RenderUpSql()));
            Assert.Equal(
                "OPS-006 found custody.proof_object_erasures or its trigger function already present; they are never altered",
                refused.MessageText);

            // The recorded step requires the exact shape: the baseline assertions refuse drift.
            foreach (var (drift, repair, violation) in new[]
                     {
                         ("ALTER TABLE custody.proof_object_erasures NO FORCE ROW LEVEL SECURITY;",
                          "ALTER TABLE custody.proof_object_erasures FORCE ROW LEVEL SECURITY;",
                          "missing ENABLE/FORCE RLS"),
                         ("GRANT UPDATE ON custody.proof_object_erasures TO paqueteria_worker;",
                          "REVOKE UPDATE ON custody.proof_object_erasures FROM paqueteria_worker;",
                          "privilege UPDATE on custody.proof_object_erasures"),
                         ("GRANT INSERT ON custody.proof_object_erasures TO paqueteria_app;",
                          "REVOKE INSERT ON custody.proof_object_erasures FROM paqueteria_app;",
                          "privilege INSERT on custody.proof_object_erasures"),
                         ("GRANT SELECT ON custody.proof_object_erasures TO paqueteria_realtime;",
                          "REVOKE SELECT ON custody.proof_object_erasures FROM paqueteria_realtime;",
                          "privilege SELECT on custody.proof_object_erasures"),
                         ("ALTER TABLE custody.proof_object_erasures DISABLE TRIGGER proof_object_erasures_append_only;",
                          "ALTER TABLE custody.proof_object_erasures ENABLE TRIGGER proof_object_erasures_append_only;",
                          "proof_object_erasures_append_only"),
                         ("ALTER TABLE custody.proof_object_erasures DISABLE TRIGGER proof_object_erasures_match_proof;",
                          "ALTER TABLE custody.proof_object_erasures ENABLE TRIGGER proof_object_erasures_match_proof;",
                          "proof_object_erasures_match_proof"),
                         ("GRANT EXECUTE ON FUNCTION custody.check_proof_object_erasure() TO paqueteria_app;",
                          "REVOKE EXECUTE ON FUNCTION custody.check_proof_object_erasure() FROM paqueteria_app;",
                          "custody.check_proof_object_erasure() differs"),
                         ("DROP POLICY proof_object_erasures_tenant ON custody.proof_object_erasures; CREATE POLICY proof_object_erasures_tenant ON custody.proof_object_erasures USING (security.app_allowed_org(owner_org_id) OR security.app_allowed_org(operator_org_id)) WITH CHECK (security.app_allowed_org(owner_org_id) OR security.app_allowed_org(operator_org_id));",
                          "DROP POLICY proof_object_erasures_tenant ON custody.proof_object_erasures; CREATE POLICY proof_object_erasures_tenant ON custody.proof_object_erasures USING (security.app_allowed_org(owner_org_id) OR security.app_allowed_org(operator_org_id)) WITH CHECK (security.app_allowed_org(owner_org_id));",
                          "tenant policy"),
                     })
            {
                await ExecuteAsMigratorAsync(connectionString, drift);
                var failure = await Assert.ThrowsAsync<DatabaseAssertionException>(() => AssertBaselineAsync(connectionString));
                Assert.Contains(failure.Violations, item => item.Contains(violation, StringComparison.Ordinal));
                await ExecuteAsMigratorAsync(connectionString, repair);
                await AssertBaselineAsync(connectionString);
            }

            await AssertCanonicalShapeAsync(connectionString);

            // A record blocks the rollback; the table, the record and the history stay.
            var (org, proof) = await InsertMinimalProofAsync(connectionString);
            await ExecuteAsync(connectionString,
                """
                INSERT INTO custody.proof_object_erasures(proof_id,order_id,owner_org_id,operator_org_id,rule,erased_at)
                SELECT id,order_id,owner_org_id,operator_org_id,'SHIPMENT_ENDED',clock_timestamp() FROM custody.proofs WHERE id=@proof
                """,
                new NpgsqlParameter("proof", proof));
            var blocked = await Assert.ThrowsAnyAsync<Exception>(() => RollBackStepAsync(connectionString));
            var postgres = blocked as PostgresException ?? blocked.InnerException as PostgresException;
            Assert.NotNull(postgres);
            Assert.Equal(AddProofObjectErasures.DowngradeBlockedMessage, postgres.MessageText);
            Assert.True(await TableExistsAsync(connectionString));
            Assert.Equal(AddProofObjectErasures.MigrationId, (await HistoryAsync(connectionString))[^1]);
            Assert.Equal(0L, await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM pg_constraint WHERE conname='proof_object_erasures_downgrade_guard'"));

            // The migrator, in the owner's tenant context, is the one role the append-only trigger lets delete.
            await ExecuteAsMigratorAsync(connectionString,
                $$"""
                SELECT set_config('app.current_org_ids','{{{org:D}}}',false);
                DELETE FROM custody.proof_object_erasures WHERE proof_id='{{proof:D}}';
                """);

            // Without records the Down drops exactly the table and its function; the proof stays, the lane is pending.
            await RollBackStepAsync(connectionString);
            Assert.False(await TableExistsAsync(connectionString));
            Assert.False(await ScalarAsync<bool>(connectionString,
                "SELECT to_regprocedure('custody.check_proof_object_erasure()') IS NOT NULL"));
            Assert.DoesNotContain(AddProofObjectErasures.MigrationId, await HistoryAsync(connectionString));
            Assert.Equal("PENDING", await LaneStatusAsync(coordinator, connectionString));
            Assert.Equal(1L, await ScalarAsync<long>(connectionString, $"SELECT count(*) FROM custody.proofs WHERE id='{proof:D}'"));
            await AssertBaselineAsync(connectionString);

            // Up again reproduces the same catalog.
            await coordinator.ApplyAsync(connectionString, CancellationToken.None);
            Assert.All(
                await coordinator.AssertAsync(connectionString, CancellationToken.None),
                state => Assert.Equal("APPLIED", state.Status));
            await AssertCanonicalShapeAsync(connectionString);
            await AssertBaselineAsync(connectionString);
        }
        finally
        {
            await fixture.DropIsolatedDatabaseAsync(connectionString);
        }
    }

    [PostgreSqlContractFact]
    public async Task Records_are_read_by_owner_or_operator_written_only_by_the_owner_for_a_matching_proof_and_never_changed()
    {
        await using var stranger = new SyntheticOrderScenario(fixture);
        await stranger.InitializeAsync("CLOSED");
        await using var operatorOrg = new SyntheticOrderScenario(fixture);
        await operatorOrg.InitializeAsync("CLOSED");
        await using var owner = new SyntheticOrderScenario(fixture);
        await owner.InitializeAsync("CLOSED");
        await owner.ExecuteAdminAsync("UPDATE orders.orders SET operator_org_id=@operator WHERE id=@order",
            SyntheticOrderScenario.P("operator", operatorOrg.OrganizationId), SyntheticOrderScenario.P("order", owner.OrderId));
        var proof = await InsertProofAsync(owner, operatorOrg.OrganizationId);
        var strangerProof = await InsertProofAsync(stranger, null);
        var record = RecordSql(proof, owner.OrderId, owner.OrganizationId, operatorOrg.OrganizationId, "SHIPMENT_ENDED");

        // The operator may read the order's proofs but never writes the record: the policy's WITH CHECK is the owner's.
        await using (var asOperator = await TenantTransaction.BeginAsync(
                         fixture.WorkerDataSource, "paqueteria_worker", operatorOrg.UserId, [operatorOrg.OrganizationId]))
        {
            var denied = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(asOperator, record));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }

        // In the owner's context: a record of another order, operator or rule, or of a proof it cannot see, is refused.
        // The BEFORE INSERT trigger runs before the policy's WITH CHECK, so another organization's proof, under its own
        // owner, already fails there: the owner's context cannot see it.
        foreach (var (sql, state) in new[]
                 {
                     (RecordSql(proof, stranger.OrderId, owner.OrganizationId, operatorOrg.OrganizationId, "SHIPMENT_ENDED"), PostgresErrorCodes.CheckViolation),
                     (RecordSql(proof, owner.OrderId, owner.OrganizationId, null, "SHIPMENT_ENDED"), PostgresErrorCodes.CheckViolation),
                     (RecordSql(strangerProof, stranger.OrderId, owner.OrganizationId, null, "SHIPMENT_ENDED"), PostgresErrorCodes.CheckViolation),
                     (RecordSql(proof, owner.OrderId, owner.OrganizationId, operatorOrg.OrganizationId, "UNUSED_QUOTE"), PostgresErrorCodes.CheckViolation),
                     (RecordSql(strangerProof, stranger.OrderId, stranger.OrganizationId, null, "SHIPMENT_ENDED"), PostgresErrorCodes.CheckViolation),
                 })
        {
            await using var asOwner = await TenantTransaction.BeginAsync(
                fixture.WorkerDataSource, "paqueteria_worker", owner.UserId, [owner.OrganizationId]);
            var refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(asOwner, sql));
            Assert.Equal(state, refused.SqlState);
        }

        await using (var asOwner = await TenantTransaction.BeginAsync(
                         fixture.WorkerDataSource, "paqueteria_worker", owner.UserId, [owner.OrganizationId]))
        {
            await ExecuteAsync(asOwner, record);
            await asOwner.CommitAsync();
        }

        // Reads: the owner and the operator see it (Worker and API), a stranger does not.
        foreach (var (dataSource, role, user, org, expected) in new[]
                 {
                     (fixture.WorkerDataSource, "paqueteria_worker", owner.UserId, owner.OrganizationId, 1L),
                     (fixture.WorkerDataSource, "paqueteria_worker", operatorOrg.UserId, operatorOrg.OrganizationId, 1L),
                     (fixture.AppDataSource, "paqueteria_app", owner.UserId, owner.OrganizationId, 1L),
                     (fixture.AppDataSource, "paqueteria_app", operatorOrg.UserId, operatorOrg.OrganizationId, 1L),
                     (fixture.AppDataSource, "paqueteria_app", stranger.UserId, stranger.OrganizationId, 0L),
                 })
        {
            await using var tenant = await TenantTransaction.BeginAsync(dataSource, role, user, [org]);
            await using var count = new NpgsqlCommand(
                "SELECT count(*) FROM custody.proof_object_erasures WHERE proof_id=@proof", tenant.Connection, tenant.Transaction);
            count.Parameters.AddWithValue("proof", proof);
            Assert.Equal(expected, (long)(await count.ExecuteScalarAsync())!);
        }

        // No runtime role can write a second record, change or remove one.
        foreach (var (dataSource, role, sql) in new[]
                 {
                     (fixture.AppDataSource, "paqueteria_app", record),
                     (fixture.WorkerDataSource, "paqueteria_worker", $"UPDATE custody.proof_object_erasures SET erased_at=clock_timestamp() WHERE proof_id='{proof:D}'"),
                     (fixture.WorkerDataSource, "paqueteria_worker", $"DELETE FROM custody.proof_object_erasures WHERE proof_id='{proof:D}'"),
                     (fixture.WorkerDataSource, "paqueteria_worker", "TRUNCATE custody.proof_object_erasures"),
                 })
        {
            await using var tenant = await TenantTransaction.BeginAsync(dataSource, role, owner.UserId, [owner.OrganizationId]);
            var denied = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(tenant, sql));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }

        await using (var asOwner = await TenantTransaction.BeginAsync(
                         fixture.WorkerDataSource, "paqueteria_worker", owner.UserId, [owner.OrganizationId]))
        {
            var duplicate = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(asOwner, record));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
        }

        // Even a role with the privilege that is not the migrator meets the append-only trigger.
        var appendOnly = await Assert.ThrowsAsync<PostgresException>(() => owner.ExecuteAdminAsync(
            "UPDATE custody.proof_object_erasures SET rule='NO_ACTIVITY' WHERE proof_id=@proof",
            SyntheticOrderScenario.P("proof", proof)));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, appendOnly.SqlState);
        Assert.Contains("append-only", appendOnly.MessageText, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ helpers

    private static string RecordSql(Guid proof, Guid order, Guid owner, Guid? operatorOrg, string rule) =>
        $"""
        INSERT INTO custody.proof_object_erasures(proof_id,order_id,owner_org_id,operator_org_id,rule,erased_at)
        VALUES ('{proof:D}','{order:D}','{owner:D}',{(operatorOrg is { } value ? $"'{value:D}'" : "NULL")},'{rule}',clock_timestamp())
        """;

    private static async Task<Guid> InsertProofAsync(SyntheticOrderScenario tenant, Guid? operatorOrg)
    {
        var upload = Guid.NewGuid();
        var proof = Guid.NewGuid();
        await tenant.ExecuteAdminAsync(
            """
            INSERT INTO custody.proof_upload_sessions(
              id,order_id,owner_org_id,operator_org_id,requested_by,object_key_quarantine,
              expected_content_type,maximum_bytes,status,expires_at)
            VALUES (@upload,@order,@org,@operator,@user,'quarantine/' || @upload::text,'image/jpeg',1024,'CONSUMED',clock_timestamp()+interval '1 day');
            INSERT INTO custody.proofs(
              id,order_id,owner_org_id,operator_org_id,upload_session_id,proof_type,object_key,sha256,
              content_type,size_bytes,captured_at,created_by)
            VALUES (@proof,@order,@org,@operator,@upload,'DELIVERY_PHOTO','proofs/' || @upload::text,
              decode(repeat('04',32),'hex'),'image/jpeg',100,clock_timestamp(),@user);
            """,
            SyntheticOrderScenario.P("upload", upload),
            SyntheticOrderScenario.P("proof", proof),
            SyntheticOrderScenario.P("order", tenant.OrderId),
            SyntheticOrderScenario.P("org", tenant.OrganizationId),
            new NpgsqlParameter<Guid?>("operator", NpgsqlTypes.NpgsqlDbType.Uuid) { TypedValue = operatorOrg },
            SyntheticOrderScenario.P("user", tenant.UserId));
        return proof;
    }

    private static async Task AssertCanonicalShapeAsync(string connectionString)
    {
        Assert.Equal(
            AddProofObjectErasures.Columns,
            await ListAsync(connectionString,
                """
                SELECT column_name || ':' || data_type || ':' || is_nullable || ':' || COALESCE(column_default,'')
                FROM information_schema.columns
                WHERE table_schema='custody' AND table_name='proof_object_erasures'
                ORDER BY column_name COLLATE "C"
                """));
        Assert.Equal(
            AddProofObjectErasures.Constraints,
            await ListAsync(connectionString,
                """
                SELECT conname || ':' || pg_get_constraintdef(oid) FROM pg_constraint
                WHERE conrelid='custody.proof_object_erasures'::regclass AND contype <> 'n' ORDER BY conname COLLATE "C"
                """));
        Assert.Equal(
            "true|true|paqueteria_migrator",
            await ScalarAsync<string>(connectionString,
                "SELECT relrowsecurity::text || '|' || relforcerowsecurity::text || '|' || pg_get_userbyid(relowner) FROM pg_class WHERE oid='custody.proof_object_erasures'::regclass"));
        Assert.Equal(
            $"proof_object_erasures_tenant|*|{AddProofObjectErasures.PolicyReadExpression}|{AddProofObjectErasures.PolicyWriteExpression}",
            await ScalarAsync<string>(connectionString,
                """
                SELECT string_agg(polname || '|' || polcmd::text || '|' || pg_get_expr(polqual,polrelid) || '|' || pg_get_expr(polwithcheck,polrelid), ',')
                FROM pg_policy WHERE polrelid='custody.proof_object_erasures'::regclass
                """));
        Assert.Equal(
            "CREATE TRIGGER proof_object_erasures_append_only BEFORE DELETE OR UPDATE ON custody.proof_object_erasures FOR EACH ROW EXECUTE FUNCTION platform.reject_runtime_mutation()|"
            + "CREATE TRIGGER proof_object_erasures_match_proof BEFORE INSERT ON custody.proof_object_erasures FOR EACH ROW EXECUTE FUNCTION custody.check_proof_object_erasure()",
            await ScalarAsync<string>(connectionString,
                "SELECT string_agg(pg_get_triggerdef(oid), '|' ORDER BY tgname) FROM pg_trigger WHERE tgrelid='custody.proof_object_erasures'::regclass AND NOT tgisinternal"));
        Assert.Equal(
            "paqueteria_migrator|false|{\"search_path=pg_catalog, pg_temp\"}|",
            await ScalarAsync<string>(connectionString,
                """
                SELECT pg_get_userbyid(f.proowner) || '|' || f.prosecdef::text || '|' || f.proconfig::text || '|' ||
                  COALESCE((SELECT string_agg(pg_get_userbyid(acl.grantee) || ':' || acl.privilege_type, ',')
                            FROM aclexplode(f.proacl) acl WHERE acl.grantee <> f.proowner), '')
                FROM pg_proc f WHERE f.oid='custody.check_proof_object_erasure()'::regprocedure
                """));
        Assert.Equal(
            AddProofObjectErasures.ExpectedAcl,
            await ScalarAsync<string>(connectionString,
                """
                SELECT string_agg(pg_get_userbyid(acl.grantee) || ':' || acl.privilege_type || ':' || acl.is_grantable::text,
                  ',' ORDER BY pg_get_userbyid(acl.grantee) COLLATE "C", acl.privilege_type COLLATE "C")
                FROM pg_class c CROSS JOIN LATERAL aclexplode(c.relacl) acl
                WHERE c.oid='custody.proof_object_erasures'::regclass AND acl.grantee <> c.relowner
                """));
        Assert.False(await ScalarAsync<bool>(connectionString,
            """
            SELECT bool_or(has_table_privilege(r,'custody.proof_object_erasures',p))
            FROM unnest(ARRAY['paqueteria_realtime','paqueteria_bootstrap','paqueteria_outbox_executor','paqueteria_cleanup_executor']) r
            CROSS JOIN unnest(ARRAY['SELECT','INSERT','UPDATE','DELETE','TRUNCATE']) p
            """));
    }

    private static async Task<IReadOnlyList<string>> HistoryAsync(string connectionString) =>
        await ListAsync(connectionString, "SELECT \"MigrationId\" FROM platform.__ef_migrations_history_custody ORDER BY 1");

    private static async Task<bool> TableExistsAsync(string connectionString) =>
        await ScalarAsync<bool>(connectionString, "SELECT to_regclass('custody.proof_object_erasures') IS NOT NULL");

    private static async Task<string> LaneStatusAsync(ModuleMigrationCoordinator coordinator, string connectionString) =>
        (await coordinator.PlanAsync(connectionString, CancellationToken.None))
            .Single(state => state.Module == Module)
            .Status;

    /// <summary>
    /// Rolls the step back exactly as EF Core's migrator does, as <c>paqueteria_migrator</c>: its Down operations and the
    /// removal of its history row, in one transaction.
    /// </summary>
    private static async Task RollBackStepAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var role = new NpgsqlCommand("SET ROLE paqueteria_migrator", connection))
        {
            await role.ExecuteNonQueryAsync();
        }

        var options = new DbContextOptionsBuilder<CustodyDbContext>()
            .UseNpgsql(connection, postgres =>
            {
                postgres.UseNetTopologySuite();
                postgres.MigrationsAssembly(typeof(CustodyDbContext).Assembly.FullName);
                postgres.MigrationsHistoryTable("__ef_migrations_history_custody", "platform");
            })
            .Options;
        await using var context = new CustodyDbContext(options, new TenantDatabaseExecutionState());
        var assembly = context.GetService<IMigrationsAssembly>();
        var migration = assembly.CreateMigration(
            assembly.Migrations[AddProofObjectErasures.MigrationId],
            context.Database.ProviderName!);
        var commands = context.GetService<IMigrationsSqlGenerator>().Generate(migration.DownOperations);
        var history = context.GetService<IHistoryRepository>().GetDeleteScript(AddProofObjectErasures.MigrationId);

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

    /// <summary>An organization, a user, a city, two locations, a quote, a CLOSED order and one proof, as the deployer.</summary>
    private static async Task<(Guid Org, Guid Proof)> InsertMinimalProofAsync(string connectionString)
    {
        var (org, user, city, origin, destination, quote, order, upload, proof) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
             Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(connectionString,
            """
            INSERT INTO organizations.organizations(id,legal_name,display_name,organization_type)
              VALUES (@org,'OPS-006 photo lane','OPS-006 photo lane','BUSINESS');
            INSERT INTO identity.users(id,identity_subject) VALUES (@user,@subject);
            INSERT INTO locations.cities(id,state_code,name,timezone) VALUES (@city,'SI',@city_name,'America/Mazatlan');
            INSERT INTO locations.locations(id,owner_org_id,city_id,point,address_ciphertext,address_summary,pii_key_version) VALUES
              (@origin,@org,@city,public.ST_SetSRID(public.ST_MakePoint(-107.40,24.80),4326),decode('00','hex'),'Synthetic origin','test-v1'),
              (@destination,@org,@city,public.ST_SetSRID(public.ST_MakePoint(-107.39,24.81),4326),decode('01','hex'),'Synthetic destination','test-v1');
            INSERT INTO pricing.quotes(
              id,owner_org_id,city_id,origin_location_id,destination_location_id,service_type,pricing_tier,consolidated_route,
              subtotal_cents,discount_cents,tax_cents,total_cents,minimum_total_cents_snapshot,currency,pricing_policy_version,
              request_snapshot_redacted,package_snapshot,breakdown,input_hash,status,expires_at)
            VALUES (@quote,@org,@city,@origin,@destination,'SAME_DAY','OCCASIONAL',false,10000,0,0,10000,5000,'MXN','ops006-v1',
              '{}','[{"description":"synthetic package","weight_grams":500,"declared_value_cents":10000}]','{}',@hash,'USED',
              clock_timestamp()+interval '1 day');
            INSERT INTO orders.orders(
              id,public_id,quote_id,owner_org_id,city_id,origin_location_id,destination_location_id,service_type,pricing_tier,
              consolidated_route,payer_type,status,subtotal_cents,discount_cents,tax_cents,total_cents,minimum_total_cents_snapshot,
              currency,pricing_policy_version,package_snapshot,cod_expected_cents,version)
            SELECT @order,@public_id,q.id,q.owner_org_id,q.city_id,q.origin_location_id,q.destination_location_id,q.service_type,
              q.pricing_tier,q.consolidated_route,'SENDER','CLOSED',q.subtotal_cents,q.discount_cents,q.tax_cents,q.total_cents,
              q.minimum_total_cents_snapshot,q.currency,q.pricing_policy_version,q.package_snapshot,0,1
            FROM pricing.quotes q WHERE q.id=@quote;
            INSERT INTO custody.proof_upload_sessions(
              id,order_id,owner_org_id,requested_by,object_key_quarantine,expected_content_type,maximum_bytes,status,expires_at)
            VALUES (@upload,@order,@org,@user,'quarantine/' || @upload::text,'image/jpeg',1024,'CONSUMED',clock_timestamp()+interval '1 day');
            INSERT INTO custody.proofs(
              id,order_id,owner_org_id,upload_session_id,proof_type,object_key,sha256,content_type,size_bytes,captured_at,created_by)
            VALUES (@proof,@order,@org,@upload,'DELIVERY_PHOTO','proofs/' || @upload::text,decode(repeat('04',32),'hex'),
              'image/jpeg',100,clock_timestamp(),@user);
            """,
            new("org", org), new("user", user), new("subject", $"oidc|ops006|{user:N}"), new("city", city),
            new("city_name", $"OPS-006 {city:N}"), new("origin", origin), new("destination", destination),
            new("quote", quote), new("hash", new byte[32]), new("order", order), new("public_id", $"OPS006-{order:N}"),
            new("upload", upload), new("proof", proof));
        return (org, proof);
    }

    private static async Task ExecuteAsync(TenantTransaction tenant, string sql)
    {
        await using var command = new NpgsqlCommand(sql, tenant.Connection, tenant.Transaction);
        await command.ExecuteNonQueryAsync();
    }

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

    private static async Task ExecuteAsMigratorInTransactionAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var role = new NpgsqlCommand("SET LOCAL ROLE paqueteria_migrator", connection, transaction))
        {
            await role.ExecuteNonQueryAsync();
        }

        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            await command.ExecuteNonQueryAsync();
        }

        await transaction.RollbackAsync();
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
        var result = await command.ExecuteScalarAsync();
        return result is T typed ? typed : (T)Convert.ChangeType(result!, typeof(T), CultureInfo.InvariantCulture);
    }

    private static async Task<IReadOnlyList<string>> ListAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync())
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }
}
