using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Orders.Infrastructure.Persistence;
using Orders.Infrastructure.Persistence.Migrations;
using Paqueteria.ContractTests.PostgreSql.Fixtures;
using Paqueteria.Infrastructure.Database.Baseline;
using Paqueteria.Infrastructure.Tenancy;

namespace Paqueteria.ContractTests.PostgreSql;

/// <summary>
/// ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 (AI-08 OPS-006 part G; AI-06 and AI-18 declared contract, deployment
/// assertion 46) on a real PostgreSQL 18 / PostGIS 3.6: the Orders lane step <c>20261226000500_AddOrderTransitionReasons</c>
/// creates the protected reason table (Up, Down and Up again; the Down refuses while any row exists) with exactly the
/// declared catalog; FORCE RLS admits only the owner; the consistency trigger refuses a row that does not match a visible
/// status change of the same order and owner made by a user; <c>paqueteria_app</c> only inserts, <c>paqueteria_worker</c>
/// reads the three identifiers and deletes, nobody reads the ciphertext and nobody changes a row.
/// </summary>
[Collection(PostgreSqlContractCollection.Name)]
[Trait("Category", "PostgreSqlContract")]
public sealed class OrderTransitionReasonsMigrationPostgreSqlContractTests(PostgreSqlContractFixture fixture)
{
    private const string Module = "Orders";

    [PostgreSqlContractFact]
    public async Task The_shared_fixture_carries_the_reason_step_as_the_latest_orders_migration_with_the_exact_catalog()
    {
        var verified = Assert.Single(ModuleMigrationCoordinator.VerifySources(), state => state.Module == Module);
        Assert.Equal(AddOrderTransitionReasons.MigrationId, verified.MigrationId);
        var history = await HistoryAsync(fixture.DeploymentConnectionString);
        Assert.Equal(
            [AddRecipientNoticeConsents.MigrationId, AddOrderTransitionReasons.MigrationId],
            history.TakeLast(2));
        await AssertCanonicalShapeAsync(fixture.DeploymentConnectionString);
        await using var connection = await fixture.AdminDataSource.OpenConnectionAsync();
        await new DatabaseBaselineAssertions().AssertAsync(connection);
    }

    [PostgreSqlContractFact]
    public async Task Up_down_and_up_again_create_the_table_refuse_drift_and_roll_back_only_without_rows()
    {
        var connectionString = await fixture.CreateIsolatedDatabaseAsync("ord002reason");
        try
        {
            var baseline = await new DatabaseBaselineVerifier().VerifyAsync();
            Assert.Equal(
                DatabaseBaselineApplyStatus.Applied,
                (await new DatabaseBaselineDeployer().ApplyAsync(baseline, connectionString)).Status);
            // The AI-06 baseline declares the table in comments only: a fresh installation gets it from the lane step.
            Assert.False(await TableExistsAsync(connectionString));
            // Assertion 46 applies once the table exists; before the step it holds vacuously.
            await AssertBaselineAsync(connectionString);

            var coordinator = new ModuleMigrationCoordinator();
            await coordinator.ApplyAsync(connectionString, CancellationToken.None);
            Assert.Equal(AddOrderTransitionReasons.MigrationId, (await HistoryAsync(connectionString))[^1]);
            Assert.Equal("APPLIED", await LaneStatusAsync(coordinator, connectionString));
            await AssertCanonicalShapeAsync(connectionString);
            await AssertBaselineAsync(connectionString);

            // A table, index or trigger function of that name that already exists is refused, never altered.
            var refused = await Assert.ThrowsAsync<PostgresException>(() =>
                ExecuteAsMigratorInTransactionAsync(connectionString, AddOrderTransitionReasons.RenderUpSql()));
            Assert.Equal(
                "ORD-002 found orders.order_transition_reasons, its index or its trigger function already present; they are never altered",
                refused.MessageText);

            // The recorded step requires the exact shape: the baseline assertions refuse drift.
            foreach (var (drift, repair, violation) in new[]
                     {
                         ("ALTER TABLE orders.order_transition_reasons NO FORCE ROW LEVEL SECURITY;",
                          "ALTER TABLE orders.order_transition_reasons FORCE ROW LEVEL SECURITY;",
                          "orders.order_transition_reasons is missing ENABLE/FORCE RLS"),
                         ("GRANT UPDATE ON orders.order_transition_reasons TO paqueteria_worker;",
                          "REVOKE UPDATE ON orders.order_transition_reasons FROM paqueteria_worker;",
                          "runtime role paqueteria_worker privilege UPDATE on orders.order_transition_reasons"),
                         ("GRANT SELECT ON orders.order_transition_reasons TO paqueteria_app;",
                          "REVOKE SELECT ON orders.order_transition_reasons FROM paqueteria_app;",
                          "runtime role paqueteria_app privilege SELECT on orders.order_transition_reasons"),
                         ("REVOKE INSERT ON orders.order_transition_reasons FROM paqueteria_app;",
                          "GRANT INSERT ON orders.order_transition_reasons TO paqueteria_app;",
                          "runtime role paqueteria_app privilege INSERT on orders.order_transition_reasons"),
                         ("GRANT SELECT (reason_ciphertext) ON orders.order_transition_reasons TO paqueteria_worker;",
                          "REVOKE SELECT (reason_ciphertext) ON orders.order_transition_reasons FROM paqueteria_worker;",
                          "column privilege SELECT on orders.order_transition_reasons.reason_ciphertext"),
                         ("GRANT DELETE ON orders.order_transition_reasons TO paqueteria_retention_executor;",
                          "REVOKE DELETE ON orders.order_transition_reasons FROM paqueteria_retention_executor;",
                          "runtime role paqueteria_retention_executor privilege DELETE on orders.order_transition_reasons"),
                         ("GRANT SELECT ON orders.order_transition_reasons TO paqueteria_realtime;",
                          "REVOKE SELECT ON orders.order_transition_reasons FROM paqueteria_realtime;",
                          "runtime role paqueteria_realtime privilege SELECT on orders.order_transition_reasons"),
                         ("ALTER TABLE orders.order_transition_reasons DISABLE TRIGGER order_transition_reasons_no_update;",
                          "ALTER TABLE orders.order_transition_reasons ENABLE TRIGGER order_transition_reasons_no_update;",
                          "update guard missing or disabled: order_transition_reasons_no_update"),
                         ("ALTER TABLE orders.order_transition_reasons DISABLE TRIGGER order_transition_reasons_match_event;",
                          "ALTER TABLE orders.order_transition_reasons ENABLE TRIGGER order_transition_reasons_match_event;",
                          "consistency trigger missing or disabled: order_transition_reasons_match_event"),
                         ("GRANT EXECUTE ON FUNCTION orders.check_order_transition_reason() TO paqueteria_app;",
                          "REVOKE EXECUTE ON FUNCTION orders.check_order_transition_reason() FROM paqueteria_app;",
                          "orders.check_order_transition_reason() differs from AI-06"),
                         ("DROP POLICY order_transition_reasons_tenant ON orders.order_transition_reasons; CREATE POLICY order_transition_reasons_tenant ON orders.order_transition_reasons USING (true) WITH CHECK (security.app_allowed_org(owner_org_id));",
                          "DROP POLICY order_transition_reasons_tenant ON orders.order_transition_reasons; CREATE POLICY order_transition_reasons_tenant ON orders.order_transition_reasons USING (security.app_allowed_org(owner_org_id)) WITH CHECK (security.app_allowed_org(owner_org_id));",
                          "orders.order_transition_reasons does not have exactly its tenant policy"),
                     })
            {
                await ExecuteAsMigratorAsync(connectionString, drift);
                var failure = await Assert.ThrowsAsync<DatabaseAssertionException>(() => AssertBaselineAsync(connectionString));
                Assert.Contains(failure.Violations, item => item.Contains(violation, StringComparison.Ordinal));
                await ExecuteAsMigratorAsync(connectionString, repair);
                await AssertBaselineAsync(connectionString);
            }

            await AssertCanonicalShapeAsync(connectionString);

            // A row blocks the rollback; the table, the row and the history stay.
            var (org, orderEvent) = await InsertMinimalStatusChangeAsync(connectionString);
            await ExecuteAsync(connectionString,
                """
                INSERT INTO orders.order_transition_reasons(order_event_id,order_id,owner_org_id,reason_ciphertext,pii_key_version)
                SELECT id,order_id,owner_org_id,decode(repeat('05',32),'hex'),'ord002-v1' FROM orders.order_events WHERE id=@event
                """,
                new NpgsqlParameter("event", orderEvent));
            var blocked = await Assert.ThrowsAnyAsync<Exception>(() => RollBackStepAsync(connectionString));
            var postgres = blocked as PostgresException ?? blocked.InnerException as PostgresException;
            Assert.NotNull(postgres);
            Assert.Equal(AddOrderTransitionReasons.DowngradeBlockedMessage, postgres.MessageText);
            Assert.True(await TableExistsAsync(connectionString));
            Assert.Equal(AddOrderTransitionReasons.MigrationId, (await HistoryAsync(connectionString))[^1]);
            Assert.Equal(0L, await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM pg_constraint WHERE conname='order_transition_reasons_downgrade_guard'"));

            // The migrator, in the owner's tenant context, deletes it (as the retention step's erasure will).
            await ExecuteAsMigratorAsync(connectionString,
                $$"""
                SELECT set_config('app.current_org_ids','{{{org:D}}}',false);
                DELETE FROM orders.order_transition_reasons WHERE order_event_id='{{orderEvent:D}}';
                """);

            // Without rows the Down drops exactly the table and its function; the event stays, the lane is pending.
            await RollBackStepAsync(connectionString);
            Assert.False(await TableExistsAsync(connectionString));
            Assert.False(await ScalarAsync<bool>(connectionString,
                "SELECT to_regprocedure('orders.check_order_transition_reason()') IS NOT NULL"));
            Assert.DoesNotContain(AddOrderTransitionReasons.MigrationId, await HistoryAsync(connectionString));
            Assert.Equal("PENDING", await LaneStatusAsync(coordinator, connectionString));
            Assert.Equal(1L, await ScalarAsync<long>(connectionString, $"SELECT count(*) FROM orders.order_events WHERE id='{orderEvent:D}'"));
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
    public async Task Only_the_owner_inserts_a_row_for_its_own_user_status_change_the_worker_reads_ids_and_deletes_and_nobody_changes_one()
    {
        await using var stranger = new SyntheticOrderScenario(fixture);
        await stranger.InitializeAsync("CANCELLED");
        await using var owner = new SyntheticOrderScenario(fixture);
        await owner.InitializeAsync("CANCELLED");
        var statusChange = await InsertEventAsync(owner, owner.OrderId, 2, "ORDER_STATUS_CHANGED", owner.UserId);
        var systemChange = await InsertEventAsync(owner, owner.OrderId, 3, "ORDER_STATUS_CHANGED", null);
        var otherEvent = await InsertEventAsync(owner, owner.OrderId, 4, "ORDER_CREATED", owner.UserId);
        var strangerChange = await InsertEventAsync(stranger, stranger.OrderId, 2, "ORDER_STATUS_CHANGED", stranger.UserId);
        var row = RowSql(statusChange, owner.OrderId, owner.OrganizationId);

        // In the owner's context: a row naming another order, owner or event, a system or non-status event, or an event
        // the owner cannot see, is refused by the BEFORE INSERT trigger before the policy's WITH CHECK.
        foreach (var sql in new[]
                 {
                     RowSql(statusChange, stranger.OrderId, owner.OrganizationId),
                     RowSql(statusChange, owner.OrderId, stranger.OrganizationId),
                     RowSql(systemChange, owner.OrderId, owner.OrganizationId),
                     RowSql(otherEvent, owner.OrderId, owner.OrganizationId),
                     RowSql(strangerChange, stranger.OrderId, stranger.OrganizationId),
                     RowSql(Guid.NewGuid(), owner.OrderId, owner.OrganizationId),
                 })
        {
            await using var asOwner = await TenantTransaction.BeginAsync(
                fixture.AppDataSource, "paqueteria_app", owner.UserId, [owner.OrganizationId]);
            var refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(asOwner, sql));
            Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
        }

        // The stranger's context cannot write the owner's row: its trigger read does not see the owner's event.
        await using (var asStranger = await TenantTransaction.BeginAsync(
                         fixture.AppDataSource, "paqueteria_app", stranger.UserId, [stranger.OrganizationId]))
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(asStranger, row));
            Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
        }

        await using (var asOwner = await TenantTransaction.BeginAsync(
                         fixture.AppDataSource, "paqueteria_app", owner.UserId, [owner.OrganizationId]))
        {
            await ExecuteAsync(asOwner, row);
            await asOwner.CommitAsync();
        }

        await using (var asOwner = await TenantTransaction.BeginAsync(
                         fixture.AppDataSource, "paqueteria_app", owner.UserId, [owner.OrganizationId]))
        {
            var duplicate = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(asOwner, row));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
        }

        // The Worker reads the three identifiers of the owner's rows only; nobody reads the ciphertext or the key version.
        foreach (var (user, org, expected) in new[]
                 {
                     (owner.UserId, owner.OrganizationId, 1L),
                     (stranger.UserId, stranger.OrganizationId, 0L),
                 })
        {
            await using var tenant = await TenantTransaction.BeginAsync(fixture.WorkerDataSource, "paqueteria_worker", user, [org]);
            await using var count = new NpgsqlCommand(
                "SELECT count(order_event_id) FROM orders.order_transition_reasons WHERE order_id=@order AND owner_org_id=@owner",
                tenant.Connection,
                tenant.Transaction);
            count.Parameters.AddWithValue("order", owner.OrderId);
            count.Parameters.AddWithValue("owner", owner.OrganizationId);
            Assert.Equal(expected, (long)(await count.ExecuteScalarAsync())!);
        }

        foreach (var (dataSource, role, sql) in new[]
                 {
                     (fixture.AppDataSource, "paqueteria_app", "SELECT count(*) FROM orders.order_transition_reasons"),
                     (fixture.AppDataSource, "paqueteria_app", $"UPDATE orders.order_transition_reasons SET pii_key_version='x' WHERE order_event_id='{statusChange:D}'"),
                     (fixture.AppDataSource, "paqueteria_app", $"DELETE FROM orders.order_transition_reasons WHERE order_event_id='{statusChange:D}'"),
                     (fixture.WorkerDataSource, "paqueteria_worker", "SELECT reason_ciphertext FROM orders.order_transition_reasons"),
                     (fixture.WorkerDataSource, "paqueteria_worker", "SELECT pii_key_version FROM orders.order_transition_reasons"),
                     (fixture.WorkerDataSource, "paqueteria_worker", "SELECT * FROM orders.order_transition_reasons"),
                     (fixture.WorkerDataSource, "paqueteria_worker", row),
                     (fixture.WorkerDataSource, "paqueteria_worker", $"UPDATE orders.order_transition_reasons SET pii_key_version='x' WHERE order_event_id='{statusChange:D}'"),
                     (fixture.WorkerDataSource, "paqueteria_worker", "TRUNCATE orders.order_transition_reasons"),
                 })
        {
            await using var tenant = await TenantTransaction.BeginAsync(dataSource, role, owner.UserId, [owner.OrganizationId]);
            var denied = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(tenant, sql));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }

        // Even a role with the privilege that is not the migrator meets the update guard.
        var guarded = await Assert.ThrowsAsync<PostgresException>(() => owner.ExecuteAdminAsync(
            "UPDATE orders.order_transition_reasons SET pii_key_version='ord002-v2' WHERE order_event_id=@event",
            SyntheticOrderScenario.P("event", statusChange)));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, guarded.SqlState);
        Assert.Contains("append-only", guarded.MessageText, StringComparison.Ordinal);

        // The stranger's Worker context removes nothing; the owner's removes the row: the deletion is the erasure.
        foreach (var (user, org, expected) in new[]
                 {
                     (stranger.UserId, stranger.OrganizationId, 0),
                     (owner.UserId, owner.OrganizationId, 1),
                 })
        {
            await using var tenant = await TenantTransaction.BeginAsync(fixture.WorkerDataSource, "paqueteria_worker", user, [org]);
            await using var delete = new NpgsqlCommand(
                "DELETE FROM orders.order_transition_reasons WHERE order_event_id=@event",
                tenant.Connection,
                tenant.Transaction);
            delete.Parameters.AddWithValue("event", statusChange);
            Assert.Equal(expected, await delete.ExecuteNonQueryAsync());
            await tenant.CommitAsync();
        }

        Assert.Equal(0L, await ScalarAsync<long>(
            fixture.DeploymentConnectionString,
            $"SELECT count(*) FROM orders.order_transition_reasons WHERE order_event_id='{statusChange:D}'"));
        Assert.Equal(1L, await ScalarAsync<long>(
            fixture.DeploymentConnectionString,
            $"SELECT count(*) FROM orders.order_events WHERE id='{statusChange:D}'"));
    }

    // ------------------------------------------------------------------ helpers

    private static string RowSql(Guid orderEvent, Guid order, Guid owner) =>
        $"""
        INSERT INTO orders.order_transition_reasons(order_event_id,order_id,owner_org_id,reason_ciphertext,pii_key_version)
        VALUES ('{orderEvent:D}','{order:D}','{owner:D}',decode(repeat('06',32),'hex'),'ord002-v1')
        """;

    private static async Task<Guid> InsertEventAsync(
        SyntheticOrderScenario scenario,
        Guid order,
        int version,
        string eventType,
        Guid? actor)
    {
        var id = Guid.NewGuid();
        await scenario.ExecuteAdminAsync(
            """
            INSERT INTO orders.order_events(id,order_id,owner_org_id,aggregate_version,event_type,payload,actor_id,occurred_at)
            VALUES (@id,@order,@org,@version,@type,'{"previous_status":"DRAFT","new_status":"CANCELLED"}',@actor,clock_timestamp());
            """,
            SyntheticOrderScenario.P("id", id),
            SyntheticOrderScenario.P("order", order),
            SyntheticOrderScenario.P("org", scenario.OrganizationId),
            SyntheticOrderScenario.P("version", version),
            SyntheticOrderScenario.P("type", eventType),
            new NpgsqlParameter<Guid?>("actor", NpgsqlTypes.NpgsqlDbType.Uuid) { TypedValue = actor });
        return id;
    }

    private static async Task AssertCanonicalShapeAsync(string connectionString)
    {
        Assert.Equal(
            AddOrderTransitionReasons.Columns,
            await ListAsync(connectionString,
                """
                SELECT column_name || ':' || data_type || ':' || is_nullable || ':' || COALESCE(column_default,'')
                FROM information_schema.columns
                WHERE table_schema='orders' AND table_name='order_transition_reasons'
                ORDER BY column_name COLLATE "C"
                """));
        Assert.Equal(
            AddOrderTransitionReasons.Constraints,
            await ListAsync(connectionString,
                """
                SELECT conname || ':' || pg_get_constraintdef(oid) FROM pg_constraint
                WHERE conrelid='orders.order_transition_reasons'::regclass AND contype <> 'n' ORDER BY conname COLLATE "C"
                """));
        Assert.Equal(
            AddOrderTransitionReasons.Indexes,
            await ListAsync(connectionString,
                """
                SELECT c.relname || ':' || pg_get_indexdef(i.indexrelid)
                FROM pg_index i JOIN pg_class c ON c.oid=i.indexrelid
                WHERE i.indrelid='orders.order_transition_reasons'::regclass ORDER BY c.relname COLLATE "C"
                """));
        Assert.Equal(
            "true|true|paqueteria_migrator",
            await ScalarAsync<string>(connectionString,
                "SELECT relrowsecurity::text || '|' || relforcerowsecurity::text || '|' || pg_get_userbyid(relowner) FROM pg_class WHERE oid='orders.order_transition_reasons'::regclass"));
        Assert.Equal(
            $"order_transition_reasons_tenant|*|{AddOrderTransitionReasons.PolicyExpression}|{AddOrderTransitionReasons.PolicyExpression}",
            await ScalarAsync<string>(connectionString,
                """
                SELECT string_agg(polname || '|' || polcmd::text || '|' || pg_get_expr(polqual,polrelid) || '|' || pg_get_expr(polwithcheck,polrelid), ',')
                FROM pg_policy WHERE polrelid='orders.order_transition_reasons'::regclass
                """));
        Assert.Equal(
            "CREATE TRIGGER order_transition_reasons_match_event BEFORE INSERT ON orders.order_transition_reasons FOR EACH ROW EXECUTE FUNCTION orders.check_order_transition_reason()|"
            + "CREATE TRIGGER order_transition_reasons_no_update BEFORE UPDATE ON orders.order_transition_reasons FOR EACH ROW EXECUTE FUNCTION platform.reject_runtime_mutation()",
            await ScalarAsync<string>(connectionString,
                "SELECT string_agg(pg_get_triggerdef(oid), '|' ORDER BY tgname) FROM pg_trigger WHERE tgrelid='orders.order_transition_reasons'::regclass AND NOT tgisinternal"));
        Assert.Equal(
            "paqueteria_migrator|false|{\"search_path=pg_catalog, pg_temp\"}|",
            await ScalarAsync<string>(connectionString,
                """
                SELECT pg_get_userbyid(f.proowner) || '|' || f.prosecdef::text || '|' || f.proconfig::text || '|' ||
                  COALESCE((SELECT string_agg(pg_get_userbyid(acl.grantee) || ':' || acl.privilege_type, ',')
                            FROM aclexplode(f.proacl) acl WHERE acl.grantee <> f.proowner), '')
                FROM pg_proc f WHERE f.oid='orders.check_order_transition_reason()'::regprocedure
                """));
        Assert.Equal(
            AddOrderTransitionReasons.ExpectedAcl,
            await ScalarAsync<string>(connectionString,
                """
                SELECT string_agg(pg_get_userbyid(acl.grantee) || ':' || acl.privilege_type || ':' || acl.is_grantable::text,
                  ',' ORDER BY pg_get_userbyid(acl.grantee) COLLATE "C", acl.privilege_type COLLATE "C")
                FROM pg_class c CROSS JOIN LATERAL aclexplode(c.relacl) acl
                WHERE c.oid='orders.order_transition_reasons'::regclass AND acl.grantee <> c.relowner
                """));
        Assert.Equal(
            AddOrderTransitionReasons.ExpectedColumnAcl,
            await ScalarAsync<string>(connectionString,
                """
                SELECT string_agg(a.attname || ':' || pg_get_userbyid(acl.grantee) || ':' || acl.privilege_type || ':' || acl.is_grantable::text,
                  ',' ORDER BY a.attname COLLATE "C", pg_get_userbyid(acl.grantee) COLLATE "C", acl.privilege_type COLLATE "C")
                FROM pg_attribute a CROSS JOIN LATERAL aclexplode(a.attacl) acl
                WHERE a.attrelid='orders.order_transition_reasons'::regclass AND a.attnum > 0 AND NOT a.attisdropped
                """));
        Assert.False(await ScalarAsync<bool>(connectionString,
            """
            SELECT bool_or(has_table_privilege(r,'orders.order_transition_reasons',p))
            FROM unnest(ARRAY['paqueteria_realtime','paqueteria_bootstrap','paqueteria_outbox_executor',
                              'paqueteria_cleanup_executor','paqueteria_retention_executor']) r
            CROSS JOIN unnest(ARRAY['SELECT','INSERT','UPDATE','DELETE','TRUNCATE']) p
            WHERE to_regrole(r) IS NOT NULL
            """));
        Assert.False(await ScalarAsync<bool>(connectionString,
            """
            SELECT bool_or(has_column_privilege(r,'orders.order_transition_reasons',c,'SELECT'))
            FROM unnest(ARRAY['paqueteria_app','paqueteria_worker','paqueteria_realtime','paqueteria_bootstrap',
                              'paqueteria_retention_executor']) r
            CROSS JOIN unnest(ARRAY['reason_ciphertext','pii_key_version']) c
            WHERE to_regrole(r) IS NOT NULL
            """));
    }

    private static async Task<IReadOnlyList<string>> HistoryAsync(string connectionString) =>
        await ListAsync(connectionString, "SELECT \"MigrationId\" FROM platform.__ef_migrations_history_orders ORDER BY 1");

    private static async Task<bool> TableExistsAsync(string connectionString) =>
        await ScalarAsync<bool>(connectionString, "SELECT to_regclass('orders.order_transition_reasons') IS NOT NULL");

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

        var options = new DbContextOptionsBuilder<OrdersDbContext>()
            .UseNpgsql(connection, postgres =>
            {
                postgres.MigrationsAssembly(typeof(OrdersDbContext).Assembly.FullName);
                postgres.MigrationsHistoryTable("__ef_migrations_history_orders", "platform");
            })
            .Options;
        await using var context = new OrdersDbContext(options, new TenantDatabaseExecutionState());
        var assembly = context.GetService<IMigrationsAssembly>();
        var migration = assembly.CreateMigration(
            assembly.Migrations[AddOrderTransitionReasons.MigrationId],
            context.Database.ProviderName!);
        var commands = context.GetService<IMigrationsSqlGenerator>().Generate(migration.DownOperations);
        var history = context.GetService<IHistoryRepository>().GetDeleteScript(AddOrderTransitionReasons.MigrationId);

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

    /// <summary>An organization, a user, a city, two locations, a quote, an order and one user status change, as the deployer.</summary>
    private static async Task<(Guid Org, Guid Event)> InsertMinimalStatusChangeAsync(string connectionString)
    {
        var (org, user, city, origin, destination, quote, order, orderEvent) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
             Guid.NewGuid());
        await ExecuteAsync(connectionString,
            """
            INSERT INTO organizations.organizations(id,legal_name,display_name,organization_type)
              VALUES (@org,'ORD-002 reason lane','ORD-002 reason lane','BUSINESS');
            INSERT INTO identity.users(id,identity_subject) VALUES (@user,@subject);
            INSERT INTO locations.cities(id,state_code,name,timezone) VALUES (@city,'SI',@city_name,'America/Mazatlan');
            INSERT INTO locations.locations(id,owner_org_id,city_id,point,address_ciphertext,address_summary,pii_key_version) VALUES
              (@origin,@org,@city,public.ST_SetSRID(public.ST_MakePoint(-107.40,24.80),4326),decode('00','hex'),'Synthetic origin','test-v1'),
              (@destination,@org,@city,public.ST_SetSRID(public.ST_MakePoint(-107.39,24.81),4326),decode('01','hex'),'Synthetic destination','test-v1');
            INSERT INTO pricing.quotes(
              id,owner_org_id,city_id,origin_location_id,destination_location_id,service_type,pricing_tier,consolidated_route,
              subtotal_cents,discount_cents,tax_cents,total_cents,minimum_total_cents_snapshot,currency,pricing_policy_version,
              request_snapshot_redacted,package_snapshot,breakdown,input_hash,status,expires_at)
            VALUES (@quote,@org,@city,@origin,@destination,'SAME_DAY','OCCASIONAL',false,10000,0,0,10000,5000,'MXN','ord002-v1',
              '{}','[{"description":"synthetic package","weight_grams":500,"declared_value_cents":10000}]','{}',@hash,'USED',
              clock_timestamp()+interval '1 day');
            INSERT INTO orders.orders(
              id,public_id,quote_id,owner_org_id,city_id,origin_location_id,destination_location_id,service_type,pricing_tier,
              consolidated_route,payer_type,status,subtotal_cents,discount_cents,tax_cents,total_cents,minimum_total_cents_snapshot,
              currency,pricing_policy_version,package_snapshot,cod_expected_cents,version)
            SELECT @order,@public_id,q.id,q.owner_org_id,q.city_id,q.origin_location_id,q.destination_location_id,q.service_type,
              q.pricing_tier,q.consolidated_route,'SENDER','CANCELLED',q.subtotal_cents,q.discount_cents,q.tax_cents,q.total_cents,
              q.minimum_total_cents_snapshot,q.currency,q.pricing_policy_version,q.package_snapshot,0,2
            FROM pricing.quotes q WHERE q.id=@quote;
            INSERT INTO orders.order_events(id,order_id,owner_org_id,aggregate_version,event_type,payload,actor_id,occurred_at)
            VALUES (@event,@order,@org,2,'ORDER_STATUS_CHANGED','{"previous_status":"DRAFT","new_status":"CANCELLED"}',@user,
              clock_timestamp());
            """,
            new("org", org), new("user", user), new("subject", $"oidc|ord002|{user:N}"), new("city", city),
            new("city_name", $"ORD-002 {city:N}"), new("origin", origin), new("destination", destination),
            new("quote", quote), new("hash", new byte[32]), new("order", order), new("public_id", $"ORD002-{order:N}"),
            new("event", orderEvent));
        return (org, orderEvent);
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
