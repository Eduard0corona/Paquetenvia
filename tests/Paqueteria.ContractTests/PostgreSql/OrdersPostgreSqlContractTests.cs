using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Orders.Application.Orders;
using Orders.Infrastructure;
using Orders.Infrastructure.Orders;
using Orders.Infrastructure.Persistence;
using Orders.Infrastructure.Tracking;
using Orders.Application.Tracking;
using Paqueteria.Contracts.Tracking;
using Paqueteria.Application.Auditing;
using Paqueteria.Contracts.Legal;
using Paqueteria.ContractTests.PostgreSql.Fixtures;
using Paqueteria.Infrastructure;
using Paqueteria.Infrastructure.Auditing;
using Paqueteria.Infrastructure.Tenancy;

namespace Paqueteria.ContractTests.PostgreSql;

[Collection(PostgreSqlContractCollection.Name)]
public sealed class OrdersPostgreSqlContractTests(PostgreSqlContractFixture fixture)
{
    /// <summary>
    /// AI05-INPUT-LIMITS: the acceptance instant must lie within [-72 h, +5 min] of the server clock, so the
    /// synthetic instant is a whole second one hour ago plus 7 ticks, keeping the sub-microsecond probe.
    /// </summary>
    private static readonly DateTimeOffset AcceptedAtClient = new DateTimeOffset(
        DateTimeOffset.UtcNow.AddHours(-1).UtcTicks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond,
        TimeSpan.Zero).AddTicks(7);

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Create_replay_queries_and_all_transactional_artifacts_match_the_quote()
    {
        await using var scenario = new SyntheticOrderScenario(fixture);
        await scenario.InitializeAsync(createOrder: false);
        await scenario.ExecuteAdminAsync(
            """
            UPDATE pricing.quotes
            SET package_snapshot='[
              {"description":"synthetic compact","weight_grams":500,"declared_value_cents":3000000000,
               "length_mm":100,"width_mm":200,"height_mm":300},
              {"description":"synthetic no dimensions","weight_grams":750,"declared_value_cents":4000000000}
            ]'::jsonb,
            breakdown='{"origin_location_id":"ffffffff-ffff-ffff-ffff-ffffffffffff",
                        "destination_location_id":"eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"}'::jsonb
            WHERE id=@quote;
            """,
            SyntheticOrderScenario.P("quote", scenario.QuoteId));
        await using var scope = CreateScope(new SequencePublicIdGenerator("ORD_AAAAAAAAAAAAAAAAAAAAAA"));
        var command = CreateCommand(scenario, "orders-pg-complete-0001");

        var created = await scope.Service.CreateAsync(command, CancellationToken.None);
        var replay = await scope.Service.CreateAsync(command, CancellationToken.None);

        Assert.Equal(created, replay);
        Assert.Equal(scenario.OrganizationId, created.OwnerOrganizationId);
        Assert.Equal(scenario.QuoteId, created.QuoteId);
        Assert.Equal("DRAFT", created.Status);
        Assert.Equal(1, created.Version);
        Assert.Equal(scenario.SubtotalCents - scenario.DiscountCents, created.PriceNet.AmountCents);
        Assert.Equal(scenario.TotalCents, created.Total.AmountCents);
        Assert.True(created.Total.AmountCents > int.MaxValue);
        Assert.True(Orders.Domain.OrderPublicIdPolicy.IsValid(created.PublicId));

        var page = await scope.Service.ListAsync(
            scenario.UserId, scenario.OrganizationId, "DRAFT", scenario.OrganizationId, null, false, false, null, default, CancellationToken.None);
        Assert.Single(page.Items);
        var detail = await scope.Service.GetAsync(
            scenario.UserId, scenario.OrganizationId, created.Id, false, CancellationToken.None);
        Assert.Equal(created, detail.Order);
        Assert.Collection(detail.Timeline, item => Assert.Equal("ORDER_CREATED", item.EventType));

        await using var commandReader = fixture.AdminDataSource.CreateCommand(
            """
            SELECT
              q.status,q.consumed_at IS NOT NULL,
              o.owner_org_id=o2.owner_org_id,
              o.quote_id=q.id,o.city_id=q.city_id,o.service_area_id IS NOT DISTINCT FROM q.service_area_id,
              o.origin_location_id=q.origin_location_id,o.destination_location_id=q.destination_location_id,
              o.service_type=q.service_type,o.pricing_tier=q.pricing_tier,o.consolidated_route=q.consolidated_route,
              o.subtotal_cents=q.subtotal_cents,o.discount_cents=q.discount_cents,o.tax_cents=q.tax_cents,
              o.total_cents=q.total_cents,o.minimum_total_cents_snapshot=q.minimum_total_cents_snapshot,
              o.currency=q.currency,o.pricing_policy_version=q.pricing_policy_version,
              o.package_snapshot=q.package_snapshot,o.financial_override IS NOT DISTINCT FROM q.financial_override,
              o.operator_org_id IS NULL,o.cod_expected_cents,o.version,
              o.claim_window_ends_at IS NULL,o.finalized_at IS NULL,o.archived_at IS NULL,
              (SELECT count(*) FROM orders.package_items p WHERE p.order_id=o.id),
              (SELECT count(*) FROM orders.order_acceptances a WHERE a.order_id=o.id),
              (SELECT count(*) FROM orders.order_events e WHERE e.order_id=o.id),
              (SELECT count(*) FROM platform.outbox_events x WHERE x.aggregate_id=o.id),
              (SELECT count(*) FROM platform.audit_logs a WHERE a.entity_id=o.id AND a.action='ORDER_CREATED'),
              (SELECT count(*) FROM platform.idempotency_keys i
                WHERE i.owner_org_id=o.owner_org_id AND i.scope='ORD-001:CREATE_ORDER'
                  AND i.resource_id=o.id AND i.response_status=201),
              (SELECT evidence_hash FROM orders.order_acceptances a WHERE a.order_id=o.id),
              (SELECT payload::text FROM orders.order_events e WHERE e.order_id=o.id),
              (SELECT payload::text FROM platform.outbox_events x WHERE x.aggregate_id=o.id),
              (SELECT payload_redacted::text FROM platform.audit_logs a
                WHERE a.entity_id=o.id AND a.action='ORDER_CREATED'),
              (SELECT count(*) FROM orders.public_tracking_tokens t
                WHERE t.order_id=o.id AND t.generation=1 AND t.key_version=1 AND t.revoked_at IS NULL),
              (SELECT count(*) FROM platform.audit_logs a
                WHERE a.entity_id=o.id AND a.action='TRACKING_TOKEN_ISSUED')
            FROM pricing.quotes q
            JOIN orders.orders o ON o.quote_id=q.id
            CROSS JOIN LATERAL (SELECT q.owner_org_id) o2
            WHERE q.id=@quote;
            """);
        commandReader.Parameters.AddWithValue("quote", scenario.QuoteId);
        await using var reader = await commandReader.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("USED", reader.GetString(0));
        for (var index = 1; index <= 20; index++)
        {
            Assert.True(reader.GetBoolean(index), $"Snapshot equality column {index} failed.");
        }
        Assert.Equal(0, reader.GetInt64(21));
        Assert.Equal(1, reader.GetInt32(22));
        Assert.True(reader.GetBoolean(23));
        Assert.True(reader.GetBoolean(24));
        Assert.True(reader.GetBoolean(25));
        Assert.Equal(2L, reader.GetInt64(26));
        Assert.Equal(1L, reader.GetInt64(27));
        Assert.Equal(1L, reader.GetInt64(28));
        Assert.Equal(1L, reader.GetInt64(29));
        Assert.Equal(1L, reader.GetInt64(30));
        Assert.Equal(1L, reader.GetInt64(31));

        var expectedEvidence = new OrderAcceptanceEvidence(
            created.Id, scenario.QuoteId, scenario.OrganizationId, scenario.UserId,
            "terms-synthetic-v1", "privacy-synthetic-v1",
            AcceptedAtClient,
            "WEB");
        Assert.Equal(OrderAcceptanceCanonicalizer.ComputeSha256(expectedEvidence), reader.GetFieldValue<byte[]>(32));
        // TRK-002-AUTO-LINK: one link (generation 1) and one audit, even for the replayed request.
        Assert.Equal(1L, reader.GetInt64(36));
        Assert.Equal(1L, reader.GetInt64(37));
        foreach (var jsonOrdinal in new[] { 33, 34, 35 })
        {
            var json = reader.GetString(jsonOrdinal);
            Assert.DoesNotContain("terms-synthetic", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("privacy-synthetic", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("address", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("phone", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("package", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("cipher", json, StringComparison.OrdinalIgnoreCase);
        }

        // ORD-PROHIBITED-GOODS-PHONE-MX-2026-10-02: the append-only ORDER_CREATED event and its audit entry record the
        // dispatcher's confirmation; the outbox payload does not carry it.
        using (var orderEvent = System.Text.Json.JsonDocument.Parse(reader.GetString(33)))
        {
            Assert.True(orderEvent.RootElement.GetProperty("restricted_goods_acknowledged").GetBoolean());
        }

        Assert.DoesNotContain("restricted_goods", reader.GetString(34), StringComparison.Ordinal);
        using (var audit = System.Text.Json.JsonDocument.Parse(reader.GetString(35)))
        {
            Assert.True(audit.RootElement.GetProperty("restricted_goods_acknowledged").GetBoolean());
        }
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Every_significant_injected_failure_rolls_back_quote_order_evidence_and_idempotency()
    {
        foreach (var stage in Enum.GetValues<OrderCreationStage>())
        {
            await using var scenario = new SyntheticOrderScenario(fixture);
            await scenario.InitializeAsync(createOrder: false);
            await using var scope = CreateScope(
                new SequencePublicIdGenerator("ORD_AAAAAAAAAAAAAAAAAAAAAA"),
                new ThrowAtStageFailureInjector(stage));

            await Assert.ThrowsAsync<InjectedOrderFailureException>(() =>
                scope.Service.CreateAsync(CreateCommand(scenario, $"orders-pg-rollback-{(int)stage:D2}"), CancellationToken.None));

            await using var command = fixture.AdminDataSource.CreateCommand(
                """
                SELECT status,consumed_at IS NULL,
                  (SELECT count(*) FROM orders.orders WHERE quote_id=@quote),
                  (SELECT count(*) FROM orders.package_items WHERE owner_org_id=@org),
                  (SELECT count(*) FROM orders.order_acceptances WHERE owner_org_id=@org),
                  (SELECT count(*) FROM orders.order_events WHERE owner_org_id=@org),
                  (SELECT count(*) FROM platform.outbox_events WHERE owner_org_id=@org),
                  (SELECT count(*) FROM platform.audit_logs WHERE org_id=@org AND action='ORDER_CREATED'),
                  (SELECT count(*) FROM platform.idempotency_keys WHERE owner_org_id=@org AND scope='ORD-001:CREATE_ORDER'),
                  (SELECT count(*) FROM orders.public_tracking_tokens WHERE owner_org_id=@org),
                  (SELECT count(*) FROM platform.audit_logs WHERE org_id=@org AND action='TRACKING_TOKEN_ISSUED')
                FROM pricing.quotes WHERE id=@quote;
                """);
            command.Parameters.AddWithValue("quote", scenario.QuoteId);
            command.Parameters.AddWithValue("org", scenario.OrganizationId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("ACTIVE", reader.GetString(0));
            Assert.True(reader.GetBoolean(1));
            for (var ordinal = 2; ordinal <= 10; ordinal++)
            {
                Assert.Equal(0L, reader.GetInt64(ordinal));
            }
        }
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Default_acceptance_timestamp_is_rejected_before_any_PostgreSQL_side_effect()
    {
        await using var scenario = new SyntheticOrderScenario(fixture);
        await scenario.InitializeAsync(createOrder: false);
        var generator = new SequencePublicIdGenerator("ORD_ZZZZZZZZZZZZZZZZZZZZZZ");
        await using var scope = CreateScope(generator);
        var command = CreateCommand(scenario, "orders-pg-default-accepted-at") with
        {
            Acceptance = new OrderAcceptanceInput(
                "terms-synthetic-v1",
                "privacy-synthetic-v1",
                default,
                "WEB"),
        };

        var exception = await Assert.ThrowsAsync<OrderConflictException>(() =>
            scope.Service.CreateAsync(command, CancellationToken.None));

        Assert.Equal(OrderConflictCode.InvalidRequest, exception.Code);
        Assert.Equal(0, generator.CallCount);
        await using var verify = fixture.AdminDataSource.CreateCommand(
            """
            SELECT q.status,q.consumed_at IS NULL,
              (SELECT count(*) FROM platform.idempotency_keys WHERE owner_org_id=@org),
              (SELECT count(*) FROM orders.orders WHERE owner_org_id=@org),
              (SELECT count(*) FROM orders.package_items WHERE owner_org_id=@org),
              (SELECT count(*) FROM orders.order_acceptances WHERE owner_org_id=@org),
              (SELECT count(*) FROM orders.order_events WHERE owner_org_id=@org),
              (SELECT count(*) FROM platform.outbox_events WHERE owner_org_id=@org),
              (SELECT count(*) FROM platform.audit_logs WHERE org_id=@org AND action='ORDER_CREATED')
            FROM pricing.quotes q
            WHERE q.id=@quote;
            """);
        verify.Parameters.AddWithValue("org", scenario.OrganizationId);
        verify.Parameters.AddWithValue("quote", scenario.QuoteId);
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("ACTIVE", reader.GetString(0));
        Assert.True(reader.GetBoolean(1));
        for (var ordinal = 2; ordinal <= 8; ordinal++)
        {
            Assert.Equal(0L, reader.GetInt64(ordinal));
        }
    }

    /// <summary>
    /// ORD-PROHIBITED-GOODS-PHONE-MX-2026-10-02 on real PostgreSQL: without the dispatcher's confirmation the create
    /// is the uniform conflict before any row, idempotency key or quote consumption; with it the same quote then
    /// creates normally.
    /// </summary>
    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Unconfirmed_restricted_goods_are_rejected_before_any_PostgreSQL_side_effect()
    {
        await using var scenario = new SyntheticOrderScenario(fixture);
        await scenario.InitializeAsync(createOrder: false);
        var generator = new SequencePublicIdGenerator("ORD_YYYYYYYYYYYYYYYYYYYYYY");
        await using var scope = CreateScope(generator);
        var command = CreateCommand(scenario, "orders-pg-restricted-goods") with { RestrictedGoodsAcknowledged = false };

        var exception = await Assert.ThrowsAsync<OrderConflictException>(() =>
            scope.Service.CreateAsync(command, CancellationToken.None));

        Assert.Equal(OrderConflictCode.InvalidRequest, exception.Code);
        Assert.Equal(0, generator.CallCount);
        await using (var verify = fixture.AdminDataSource.CreateCommand(
            """
            SELECT q.status,q.consumed_at IS NULL,
              (SELECT count(*) FROM platform.idempotency_keys WHERE owner_org_id=@org),
              (SELECT count(*) FROM orders.orders WHERE owner_org_id=@org),
              (SELECT count(*) FROM orders.order_acceptances WHERE owner_org_id=@org),
              (SELECT count(*) FROM orders.order_events WHERE owner_org_id=@org),
              (SELECT count(*) FROM platform.outbox_events WHERE owner_org_id=@org),
              (SELECT count(*) FROM platform.audit_logs WHERE org_id=@org AND action='ORDER_CREATED')
            FROM pricing.quotes q
            WHERE q.id=@quote;
            """))
        {
            verify.Parameters.AddWithValue("org", scenario.OrganizationId);
            verify.Parameters.AddWithValue("quote", scenario.QuoteId);
            await using var reader = await verify.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("ACTIVE", reader.GetString(0));
            Assert.True(reader.GetBoolean(1));
            for (var ordinal = 2; ordinal <= 7; ordinal++)
            {
                Assert.Equal(0L, reader.GetInt64(ordinal));
            }
        }

        var created = await scope.Service.CreateAsync(
            command with { RestrictedGoodsAcknowledged = true },
            CancellationToken.None);
        Assert.Equal("DRAFT", created.Status);
    }

    /// <summary>
    /// D6-COD-EXPECTED on real PostgreSQL through the runtime role and RLS: the dispatcher-declared amount lands in
    /// orders.cod_expected_cents and the ORDER_CREATED audit, never in the order event or the outbox payload; the
    /// same key and amount replays, another amount under that key is IDEMPOTENCY_CONFLICT without side effects, and
    /// a negative amount or one above the 2,000,000-cent cap (COD-CAP-20000-2026-10-02) is refused before any row
    /// is written.
    /// </summary>
    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Declared_COD_is_persisted_audited_bound_to_the_key_and_kept_out_of_events()
    {
        await using var scenario = new SyntheticOrderScenario(fixture);
        await scenario.InitializeAsync(createOrder: false);
        var generator = new SequencePublicIdGenerator("ORD_CCCCCCCCCCCCCCCCCCCCCD", "ORD_CCCCCCCCCCCCCCCCCCCCCE");
        await using var scope = CreateScope(generator);

        var negative = await Assert.ThrowsAsync<OrderConflictException>(() => scope.Service.CreateAsync(
            CreateCommand(scenario, "orders-pg-cod-negative") with { CodExpectedCents = -1 },
            CancellationToken.None));
        Assert.Equal(OrderConflictCode.InvalidRequest, negative.Code);
        Assert.Equal(0, generator.CallCount);

        // COD-CAP-20000-2026-10-02: one cent above 20,000.00 MXN is refused before any row is written.
        var overCap = await Assert.ThrowsAsync<OrderConflictException>(() => scope.Service.CreateAsync(
            CreateCommand(scenario, "orders-pg-cod-over-cap") with { CodExpectedCents = 2_000_001 },
            CancellationToken.None));
        Assert.Equal(OrderConflictCode.InvalidRequest, overCap.Code);
        Assert.Equal(0, generator.CallCount);

        // The cap itself is inclusive.
        const long declared = 2_000_000L;
        var command = CreateCommand(scenario, "orders-pg-cod-0001") with { CodExpectedCents = declared };
        var created = await scope.Service.CreateAsync(command, CancellationToken.None);
        var replay = await scope.Service.CreateAsync(command, CancellationToken.None);
        Assert.Equal(created, replay);

        var otherAmount = await Assert.ThrowsAsync<OrderConflictException>(() => scope.Service.CreateAsync(
            command with { CodExpectedCents = declared - 1 }, CancellationToken.None));
        Assert.Equal(OrderConflictCode.IdempotencyConflict, otherAmount.Code);
        var noAmount = await Assert.ThrowsAsync<OrderConflictException>(() => scope.Service.CreateAsync(
            command with { CodExpectedCents = 0 }, CancellationToken.None));
        Assert.Equal(OrderConflictCode.IdempotencyConflict, noAmount.Code);

        await using var verify = fixture.AdminDataSource.CreateCommand(
            """
            SELECT o.cod_expected_cents,
              (SELECT count(*) FROM orders.orders WHERE owner_org_id=@org),
              (SELECT (payload_redacted->>'cod_expected_cents')::bigint FROM platform.audit_logs a
                WHERE a.entity_id=o.id AND a.action='ORDER_CREATED'),
              (SELECT count(*) FROM platform.audit_logs a WHERE a.entity_id=o.id AND a.action='ORDER_CREATED'),
              (SELECT payload::text FROM orders.order_events e WHERE e.order_id=o.id),
              (SELECT payload::text FROM platform.outbox_events x WHERE x.aggregate_id=o.id)
            FROM orders.orders o
            WHERE o.id=@order;
            """);
        verify.Parameters.AddWithValue("org", scenario.OrganizationId);
        verify.Parameters.AddWithValue("order", created.Id);
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(declared, reader.GetInt64(0));
        Assert.Equal(1L, reader.GetInt64(1));
        Assert.Equal(declared, reader.GetInt64(2));
        Assert.Equal(1L, reader.GetInt64(3));
        foreach (var jsonOrdinal in new[] { 4, 5 })
        {
            using var payload = JsonDocument.Parse(reader.GetString(jsonOrdinal));
            AssertCarriesNoCod(payload.RootElement, declared);
        }
    }

    /// <summary>
    /// ORD-SERVICE-WINDOW-OPTIONAL-2026-10-02 on real PostgreSQL through the runtime role and RLS: the window lands
    /// in orders.service_window_from/to and the ORDER_CREATED audit, never in the order event or the outbox payload;
    /// create, replay, get and list return it; another window under the same key is IDEMPOTENCY_CONFLICT; a window
    /// already over or malformed is refused before any row is written; and the table check refuses half a window
    /// or from not before to whatever writes it.
    /// </summary>
    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Service_window_is_persisted_audited_returned_and_bound_to_the_key()
    {
        await using var scenario = new SyntheticOrderScenario(fixture);
        await scenario.InitializeAsync(createOrder: false);
        var generator = new SequencePublicIdGenerator("ORD_WWWWWWWWWWWWWWWWWWWWWA", "ORD_WWWWWWWWWWWWWWWWWWWWWB");
        await using var scope = CreateScope(generator);
        var from = new DateTimeOffset(
            DateTimeOffset.UtcNow.AddHours(2).UtcTicks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond,
            TimeSpan.Zero);
        var window = new OrderServiceWindow(from, from.AddHours(3));

        foreach (var refused in new[]
                 {
                     new OrderServiceWindow(from.AddHours(-5), from.AddHours(-3)),
                     new OrderServiceWindow(from, from),
                     new OrderServiceWindow(from, from.AddHours(13)),
                     new OrderServiceWindow(from.AddTicks(10), from.AddHours(1)),
                 })
        {
            var invalid = await Assert.ThrowsAsync<OrderConflictException>(() => scope.Service.CreateAsync(
                CreateCommand(scenario, "orders-pg-window-invalid") with { ServiceWindow = refused },
                CancellationToken.None));
            Assert.Equal(OrderConflictCode.InvalidRequest, invalid.Code);
        }

        Assert.Equal(0, generator.CallCount);

        var command = CreateCommand(scenario, "orders-pg-window-0001") with { ServiceWindow = window };
        var created = await scope.Service.CreateAsync(command, CancellationToken.None);
        var replay = await scope.Service.CreateAsync(command, CancellationToken.None);
        Assert.Equal(window, created.ServiceWindow);
        Assert.Equal(created, replay);

        var otherWindow = await Assert.ThrowsAsync<OrderConflictException>(() => scope.Service.CreateAsync(
            command with { ServiceWindow = window with { To = from.AddHours(4) } }, CancellationToken.None));
        Assert.Equal(OrderConflictCode.IdempotencyConflict, otherWindow.Code);
        var noWindow = await Assert.ThrowsAsync<OrderConflictException>(() => scope.Service.CreateAsync(
            command with { ServiceWindow = null }, CancellationToken.None));
        Assert.Equal(OrderConflictCode.IdempotencyConflict, noWindow.Code);

        var detail = await scope.Service.GetAsync(scenario.UserId, scenario.OrganizationId, created.Id, false, CancellationToken.None);
        Assert.Equal(window, detail.Order.ServiceWindow);
        var page = await scope.Service.ListAsync(
            scenario.UserId, scenario.OrganizationId, null, null, null, false, false, null, default, CancellationToken.None);
        Assert.Equal(window, Assert.Single(page.Items, item => item.Id == created.Id).ServiceWindow);

        await using (var verify = fixture.AdminDataSource.CreateCommand(
            """
            SELECT o.service_window_from, o.service_window_to,
              (SELECT (payload_redacted->>'service_window_from')::timestamptz FROM platform.audit_logs a
                WHERE a.entity_id=o.id AND a.action='ORDER_CREATED'),
              (SELECT (payload_redacted->>'service_window_to')::timestamptz FROM platform.audit_logs a
                WHERE a.entity_id=o.id AND a.action='ORDER_CREATED'),
              (SELECT payload::text FROM orders.order_events e WHERE e.order_id=o.id),
              (SELECT payload::text FROM platform.outbox_events x WHERE x.aggregate_id=o.id),
              (SELECT count(*) FROM orders.orders WHERE owner_org_id=@org)
            FROM orders.orders o
            WHERE o.id=@order;
            """))
        {
            verify.Parameters.AddWithValue("org", scenario.OrganizationId);
            verify.Parameters.AddWithValue("order", created.Id);
            await using var reader = await verify.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(window.From, reader.GetFieldValue<DateTimeOffset>(0));
            Assert.Equal(window.To, reader.GetFieldValue<DateTimeOffset>(1));
            Assert.Equal(window.From, reader.GetFieldValue<DateTimeOffset>(2));
            Assert.Equal(window.To, reader.GetFieldValue<DateTimeOffset>(3));
            Assert.DoesNotContain("window", reader.GetString(4), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("window", reader.GetString(5), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(1L, reader.GetInt64(6));
        }

        foreach (var assignment in new[]
                 {
                     "service_window_to=NULL",
                     "service_window_from=NULL",
                     "service_window_to=service_window_from",
                     "service_window_to=service_window_from - interval '1 second'",
                 })
        {
            await using var connection = await fixture.AdminDataSource.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var update = new NpgsqlCommand(
                $"UPDATE orders.orders SET {assignment} WHERE id=@order;", connection, transaction);
            update.Parameters.AddWithValue("order", created.Id);
            var violation = await Assert.ThrowsAsync<PostgresException>(() => update.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.CheckViolation, violation.SqlState);
            Assert.Equal("orders_service_window_check", violation.ConstraintName);
            await transaction.RollbackAsync();
        }
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Concurrency_hash_conflict_collision_retry_and_migration_contract_hold()
    {
        await using (var sameKeyScenario = new SyntheticOrderScenario(fixture))
        {
            await sameKeyScenario.InitializeAsync(createOrder: false);
            await using var first = CreateScope(new SequencePublicIdGenerator("ORD_AAAAAAAAAAAAAAAAAAAAAA"));
            await using var second = CreateScope(new SequencePublicIdGenerator("ORD_BBBBBBBBBBBBBBBBBBBBBB"));
            var command = CreateCommand(sameKeyScenario, "orders-pg-same-key-0001");
            var results = await Task.WhenAll(
                first.Service.CreateAsync(command, CancellationToken.None),
                second.Service.CreateAsync(command, CancellationToken.None));
            Assert.Single(results.Select(result => result.Id).Distinct());

            await Assert.ThrowsAsync<OrderConflictException>(() =>
                first.Service.CreateAsync(
                    command with { Acceptance = command.Acceptance with { TermsVersion = "terms-synthetic-v2" } },
                    CancellationToken.None));
        }

        await using (var distinctKeyScenario = new SyntheticOrderScenario(fixture))
        {
            await distinctKeyScenario.InitializeAsync(createOrder: false);
            await using var first = CreateScope(new SequencePublicIdGenerator("ORD_CCCCCCCCCCCCCCCCCCCCCC"));
            await using var second = CreateScope(new SequencePublicIdGenerator("ORD_DDDDDDDDDDDDDDDDDDDDDD"));
            var tasks = new[]
            {
                TryCreateAsync(first.Service, CreateCommand(distinctKeyScenario, "orders-pg-distinct-0001")),
                TryCreateAsync(second.Service, CreateCommand(distinctKeyScenario, "orders-pg-distinct-0002")),
            };
            var outcomes = await Task.WhenAll(tasks);
            Assert.Equal(1, outcomes.Count(value => value));
            Assert.Equal(1, outcomes.Count(value => !value));
        }

        await using (var invalidPackageScenario = new SyntheticOrderScenario(fixture))
        {
            await invalidPackageScenario.InitializeAsync(createOrder: false);
            await invalidPackageScenario.ExecuteAdminAsync(
                "UPDATE pricing.quotes SET package_snapshot='{}'::jsonb WHERE id=@quote;",
                SyntheticOrderScenario.P("quote", invalidPackageScenario.QuoteId));
            await using var scope = CreateScope(new SequencePublicIdGenerator("ORD_HHHHHHHHHHHHHHHHHHHHHH"));
            await Assert.ThrowsAsync<OrderConflictException>(() => scope.Service.CreateAsync(
                CreateCommand(invalidPackageScenario, "orders-pg-invalid-package"), CancellationToken.None));
            await using var verify = fixture.AdminDataSource.CreateCommand(
                "SELECT status,consumed_at IS NULL,(SELECT count(*) FROM orders.orders WHERE quote_id=@quote) FROM pricing.quotes WHERE id=@quote;");
            verify.Parameters.AddWithValue("quote", invalidPackageScenario.QuoteId);
            await using var invalidReader = await verify.ExecuteReaderAsync();
            Assert.True(await invalidReader.ReadAsync());
            Assert.Equal("ACTIVE", invalidReader.GetString(0));
            Assert.True(invalidReader.GetBoolean(1));
            Assert.Equal(0L, invalidReader.GetInt64(2));
        }

        await using (var existing = new SyntheticOrderScenario(fixture))
        await using (var collision = new SyntheticOrderScenario(fixture))
        {
            await existing.InitializeAsync(createOrder: true);
            await collision.InitializeAsync(createOrder: false);
            const string collidingPublicId = "ORD_EEEEEEEEEEEEEEEEEEEEEE";
            const string replacementPublicId = "ORD_FFFFFFFFFFFFFFFFFFFFFF";
            await existing.ExecuteAdminAsync(
                "UPDATE orders.orders SET public_id=@public WHERE id=@order;",
                SyntheticOrderScenario.P("public", collidingPublicId),
                SyntheticOrderScenario.P("order", existing.OrderId));
            await using var scope = CreateScope(new SequencePublicIdGenerator(
                collidingPublicId, replacementPublicId));
            var created = await scope.Service.CreateAsync(
                CreateCommand(collision, "orders-pg-collision-0001"), CancellationToken.None);
            Assert.Equal(replacementPublicId, created.PublicId);
        }

        var state = new TenantDatabaseExecutionState();
        var options = new DbContextOptionsBuilder<OrdersDbContext>()
            .UseNpgsql(fixture.AdminDataSource, postgres =>
            {
                postgres.MigrationsAssembly(typeof(OrdersDbContext).Assembly.FullName);
                postgres.MigrationsHistoryTable("__ef_migrations_history_orders", "platform");
            }).Options;
        await using var context = new OrdersDbContext(options, state);
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
        Assert.Equal(
            [
                Orders.Infrastructure.Persistence.Migrations.AdoptCanonicalOrdersBaseline.MigrationId,
                Orders.Infrastructure.Persistence.Migrations.AddRealtimeResynchronizationCursor.MigrationId,
                Orders.Infrastructure.Persistence.Migrations.AddOrderLifecycleFinalizationExecutor.MigrationId,
                Orders.Infrastructure.Persistence.Migrations.AddTrackingLinkGenerations.MigrationId,
                Orders.Infrastructure.Persistence.Migrations.AddOrderServiceWindow.MigrationId,
                Orders.Infrastructure.Persistence.Migrations.AddOrderAutoCloseDiscovery.MigrationId,
                Orders.Infrastructure.Persistence.Migrations.AddOrderReadIndexes.MigrationId,
                Orders.Infrastructure.Persistence.Migrations.AddRecipientNoticeConsents.MigrationId,
                Orders.Infrastructure.Persistence.Migrations.AddOrderTransitionReasons.MigrationId,
            ],
            await context.Database.GetAppliedMigrationsAsync());

        var cancelled = new CancellationToken(canceled: true);
        await using var cancellationScenario = new SyntheticOrderScenario(fixture);
        await cancellationScenario.InitializeAsync(createOrder: false);
        await using var cancellationScope = CreateScope(new SequencePublicIdGenerator("ORD_GGGGGGGGGGGGGGGGGGGGGG"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cancellationScope.Service.CreateAsync(
                CreateCommand(cancellationScenario, "orders-pg-cancel-0001"), cancelled));
    }

    private RuntimeScope CreateScope(
        IOrderPublicIdGenerator generator,
        IOrderCreationFailureInjector? failureInjector = null)
    {
        var state = new TenantDatabaseExecutionState();
        var options = new DbContextOptionsBuilder<OrdersDbContext>()
            .UseNpgsql(fixture.AppDataSource, postgres => postgres.EnableRetryOnFailure())
            .AddInterceptors(
                new TenantTransactionGuardInterceptor(state),
                new TenantSaveChangesGuardInterceptor(state))
            .Options;
        var context = new OrdersDbContext(options, state);
        var service = new QuoteSnapshotToOrderCoordinator(
            new TenantTransactionContext<OrdersDbContext>(context, state),
            generator,
            failureInjector ?? new NoOpOrderCreationFailureInjector(),
            new PostgreSqlAppendOnlyAuditWriter(state),
            new AuditPayloadRedactor(),
            Options.Create(new OrdersOptions
            {
                Provider = OrdersProviderKind.PostgreSql,
                CommandTimeoutSeconds = 30,
                PageSize = 2,
                IdempotencyLifetimeMinutes = 60,
                PublicIdCollisionRetryCount = 2,
            }),
            new SystemClock(),
            // TRK-002-AUTO-LINK: every order gets generation 1 of its link in the same transaction.
            new PostgreSqlOrderTrackingLinkIssuer(
                new TrackingTokenHasher(),
                new PublicTrackingLinkKeyRing(
                    new PublicTrackingOptions
                    {
                        Provider = PublicTrackingProviderKind.PostgreSql,
                        LinkKeys =
                        {
                            [1] = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(
                                System.Text.Encoding.UTF8.GetBytes("orders contract tests tracking link key"))),
                        },
                    },
                    allowSyntheticKey: false),
                new PostgreSqlAppendOnlyAuditWriter(state),
                new AuditPayloadRedactor()));
        return new RuntimeScope(context, service);
    }

    private static CreateOrderCommand CreateCommand(SyntheticOrderScenario scenario, string key) => new(
        scenario.UserId,
        scenario.OrganizationId,
        key,
        scenario.QuoteId,
        "SENDER",
        new OrderAcceptanceInput(
            "terms-synthetic-v1",
            "privacy-synthetic-v1",
            AcceptedAtClient,
            "WEB"),
        "synthetic-request-id",
        RestrictedGoodsAcknowledged: true);

    private static async Task<bool> TryCreateAsync(IOrderService service, CreateOrderCommand command)
    {
        try
        {
            await service.CreateAsync(command, CancellationToken.None);
            return true;
        }
        catch (OrderConflictException)
        {
            return false;
        }
    }

    /// <summary>
    /// D6-COD-EXPECTED: the payload never carries COD: no property at any depth is a COD field and no property holds
    /// the declared amount. It reads the parsed properties, never the raw text, where a public_id value can contain
    /// the letters "cod".
    /// </summary>
    private static void AssertCarriesNoCod(JsonElement payload, long declared)
    {
        Assert.Equal(JsonValueKind.Object, payload.ValueKind);
        var properties = EnumerateProperties(payload).ToArray();
        Assert.DoesNotContain(properties, property => IsCodField(property.Name));
        Assert.DoesNotContain(properties, property =>
            property.Value.ValueKind == JsonValueKind.Number &&
            property.Value.TryGetInt64(out var amount) &&
            amount == declared);
    }

    /// <summary>
    /// Every AI-05 COD field has the word cod in its snake_case name (for example cod_expected_cents, cod,
    /// cod_record, cod_expected_cents_total and requires_cod); code and the *_code names are other words.
    /// </summary>
    private static bool IsCodField(string name) =>
        name.Split('_').Contains("cod", StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<JsonProperty> EnumerateProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                yield return property;
                foreach (var nested in EnumerateProperties(property.Value))
                {
                    yield return nested;
                }
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                foreach (var nested in EnumerateProperties(item))
                {
                    yield return nested;
                }
            }
        }
    }

    private sealed class RuntimeScope(OrdersDbContext context, IOrderService service) : IAsyncDisposable
    {
        internal IOrderService Service { get; } = service;
        public ValueTask DisposeAsync() => context.DisposeAsync();
    }

    private sealed class SequencePublicIdGenerator(params string[] values) : IOrderPublicIdGenerator
    {
        private int index;
        internal int CallCount => Volatile.Read(ref index);

        public string Create()
        {
            var current = Interlocked.Increment(ref index) - 1;
            return values[Math.Min(current, values.Length - 1)];
        }
    }

    private sealed class ThrowAtStageFailureInjector(OrderCreationStage target) : IOrderCreationFailureInjector
    {
        public Task OnStageAsync(OrderCreationStage stage, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stage == target)
            {
                throw new InjectedOrderFailureException(stage);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class InjectedOrderFailureException(OrderCreationStage stage)
        : Exception($"Injected failure at {stage}.");
}
