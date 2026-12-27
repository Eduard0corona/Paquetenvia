using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Orders.Application.Orders;
using Orders.Domain;
using Orders.Infrastructure;
using Orders.Infrastructure.Lifecycle;
using Orders.Infrastructure.Orders;
using Orders.Infrastructure.Persistence;
using Paqueteria.Application;
using Paqueteria.Application.Auditing;
using Paqueteria.ContractTests.PostgreSql.Fixtures;
using Paqueteria.Infrastructure;
using Paqueteria.Infrastructure.Auditing;
using Paqueteria.Infrastructure.Tenancy;

namespace Paqueteria.ContractTests.PostgreSql;

[Collection(PostgreSqlContractCollection.Name)]
public sealed partial class OrdersTransitionPostgreSqlContractTests(PostgreSqlContractFixture fixture)
{
    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Transition_canonicalizes_shared_timestamp_before_any_persistence()
    {
        var raw = DateTimeOffset.Parse(
            "2026-07-25T18:00:00.1234567Z",
            System.Globalization.CultureInfo.InvariantCulture);
        var canonical = UtcMicrosecondPrecision.Normalize(raw);
        await using var scenario = new SyntheticOrderScenario(fixture);
        await scenario.InitializeAsync();
        await using var scope = CreateScope(raw);
        var key = "ord002-microsecond-precision-0001";

        var result = await scope.Service.TransitionAsync(
            Command(scenario, OrderStatus.Cancelled, 1, key),
            CancellationToken.None);

        Assert.Equal(2, result.Version);
        await using var command = fixture.AdminDataSource.CreateCommand(
            """
            SELECT o.updated_at,
              (SELECT occurred_at FROM orders.order_events
                WHERE order_id=o.id AND aggregate_version=2),
              (SELECT created_at FROM platform.outbox_events
                WHERE aggregate_id=o.id AND aggregate_version=2
                  AND topic='orders.status-changed'),
              (SELECT available_at FROM platform.outbox_events
                WHERE aggregate_id=o.id AND aggregate_version=2
                  AND topic='orders.status-changed'),
              (SELECT payload->>'occurred_at' FROM platform.outbox_events
                WHERE aggregate_id=o.id AND aggregate_version=2
                  AND topic='orders.status-changed'),
              (SELECT created_at FROM platform.outbox_events
                WHERE aggregate_id=o.id AND aggregate_version=2
                  AND topic='orders.timeline-event-added'),
              (SELECT available_at FROM platform.outbox_events
                WHERE aggregate_id=o.id AND aggregate_version=2
                  AND topic='orders.timeline-event-added'),
              (SELECT payload->>'occurred_at' FROM platform.outbox_events
                WHERE aggregate_id=o.id AND aggregate_version=2
                  AND topic='orders.timeline-event-added'),
              (SELECT occurred_at FROM platform.audit_logs
                WHERE entity_id=o.id AND action='ORDER_STATUS_CHANGED'),
              (SELECT created_at FROM platform.idempotency_keys
                WHERE owner_org_id=o.owner_org_id
                  AND scope='ORD-002:TRANSITION_ORDER'
                  AND idempotency_key=@key)
            FROM orders.orders o
            WHERE o.id=@order
            """);
        command.Parameters.AddWithValue("order", scenario.OrderId);
        command.Parameters.AddWithValue("key", key);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        foreach (var ordinal in new[] { 0, 1, 2, 3, 5, 6, 8, 9 })
        {
            Assert.Equal(canonical, reader.GetFieldValue<DateTimeOffset>(ordinal));
        }

        foreach (var ordinal in new[] { 4, 7 })
        {
            var payloadTimestamp = DateTimeOffset.Parse(
                reader.GetString(ordinal),
                System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(canonical, payloadTimestamp);
            Assert.Equal(0, payloadTimestamp.UtcTicks % 10);
        }
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Every_normative_edge_commits_exactly_one_version_event_outbox_audit_and_idempotency()
    {
        foreach (var (source, target) in ExpectedEdges())
        {
            await using var scenario = new SyntheticOrderScenario(fixture);
            await scenario.InitializeAsync(source.ToContractValue());
            // A real order reaches its status through ORD-002 history: custody, the current
            // attempt and the failed attempt's next action are all read from it.
            var failedAttemptIncident = source == OrderStatus.FailedAttempt
                ? await InsertIncidentAsync(scenario, custodyAcquired: target == OrderStatus.Returning)
                : (Guid?)null;
            var version = await OrderStatusHistory.SeedCanonicalAsync(
                scenario,
                source.ToContractValue(),
                failedAttemptIncident);
            var metadata = await PrepareGuardFixturesAsync(scenario, source, target);
            await using var scope = CreateScope();
            var key = $"ord002-edge-{(int)source:D2}-{(int)target:D2}-0001";
            if (DispatchReactionRequestPolicy.Requires(source, target) &&
                source is not (OrderStatus.Draft or OrderStatus.Confirmed or OrderStatus.ReadyForPickup))
            {
                // D8: a closing edge from a state that holds an assignment exercises the reaction row.
                await InsertAssignmentAsync(scenario);
            }

            Guid? activeAssignment;
            await using (var active = fixture.AdminDataSource.CreateCommand(
                "SELECT id FROM dispatch.assignments WHERE order_id=@order AND status IN ('ACCEPTED','ACTIVE');"))
            {
                active.Parameters.AddWithValue("order", scenario.OrderId);
                activeAssignment = await active.ExecuteScalarAsync() as Guid?;
            }

            var result = await scope.Service.TransitionAsync(
                Command(
                    scenario,
                    target,
                    version,
                    key,
                    metadata,
                    "hidden@example.test Avenida Universidad 1234 token=super-secret"),
                CancellationToken.None);

            Assert.Equal(target.ToContractValue(), result.Status);
            Assert.Equal(version + 1, result.Version);
            if (target == OrderStatus.Delivered)
            {
                Assert.NotNull(result.ClaimWindowEndsAt);
            }

            await using var verify = fixture.AdminDataSource.CreateCommand(
                """
                SELECT o.status,o.version,
                  (SELECT count(*) FROM orders.order_events e
                    WHERE e.order_id=o.id AND e.aggregate_version=@version AND e.event_type='ORDER_STATUS_CHANGED'),
                  (SELECT public_event_code FROM orders.order_events e
                    WHERE e.order_id=o.id AND e.aggregate_version=@version),
                  (SELECT count(*) FROM platform.outbox_events x
                    WHERE x.aggregate_id=o.id AND x.aggregate_version=@version
                      AND x.topic='orders.status-changed' AND x.status='PENDING' AND x.attempts=0),
                  (SELECT count(*) FROM platform.outbox_events x
                    WHERE x.aggregate_id=o.id AND x.aggregate_version=@version
                      AND x.topic='orders.timeline-event-added' AND x.status='PENDING' AND x.attempts=0),
                  (SELECT count(DISTINCT id) FROM platform.outbox_events x
                    WHERE x.aggregate_id=o.id AND x.aggregate_version=@version
                      AND x.topic IN ('orders.status-changed','orders.timeline-event-added')),
                  (SELECT count(*) FROM platform.audit_logs a
                    WHERE a.entity_id=o.id AND a.action='ORDER_STATUS_CHANGED'),
                  (SELECT count(*) FROM platform.idempotency_keys i
                    WHERE i.owner_org_id=o.owner_org_id AND i.scope='ORD-002:TRANSITION_ORDER'
                      AND i.idempotency_key=@key AND i.response_status=200),
                  (SELECT payload::text FROM orders.order_events e
                    WHERE e.order_id=o.id AND e.aggregate_version=@version),
                  (SELECT payload::text FROM platform.outbox_events x
                    WHERE x.aggregate_id=o.id AND x.aggregate_version=@version
                      AND x.topic='orders.status-changed'),
                  (SELECT payload_redacted::text FROM platform.audit_logs a
                    WHERE a.entity_id=o.id AND a.action='ORDER_STATUS_CHANGED'),
                  (SELECT count(*) FROM platform.outbox_events x
                    WHERE x.aggregate_id=o.id AND x.aggregate_version=@version
                      AND x.topic='dispatch.order-status-reaction-requested' AND x.status='PENDING'),
                  (SELECT payload::text FROM platform.outbox_events x
                    WHERE x.aggregate_id=o.id AND x.aggregate_version=@version
                      AND x.topic='dispatch.order-status-reaction-requested'),
                  (SELECT count(*) FROM platform.outbox_events x
                    WHERE x.aggregate_id=o.id AND x.aggregate_version=@version
                      AND x.topic='orders.recipient-notice-requested'),
                  (SELECT count(*) FROM platform.outbox_events x
                    JOIN orders.order_events e ON e.order_id=o.id AND e.aggregate_version=@version
                    WHERE x.aggregate_id=o.id AND x.aggregate_version=@version
                      AND x.topic='orders.recipient-notice-requested' AND x.aggregate_type='Order'
                      AND x.owner_org_id=o.owner_org_id
                      AND x.tenant_context=jsonb_build_object('organization_ids',jsonb_build_array(o.owner_org_id::text))
                      AND x.priority=50 AND x.status='PENDING' AND x.attempts=0
                      AND x.available_at=e.occurred_at AND x.created_at=e.occurred_at
                      AND x.locked_at IS NULL AND x.locked_by IS NULL AND x.lease_token IS NULL
                      AND x.lease_expires_at IS NULL AND x.last_error IS NULL AND x.processed_at IS NULL
                      AND (x.payload->>'order_event_id')::uuid=e.id
                      AND (x.payload->>'occurred_at')::timestamptz=e.occurred_at),
                  (SELECT payload::text FROM platform.outbox_events x
                    WHERE x.aggregate_id=o.id AND x.aggregate_version=@version
                      AND x.topic='orders.recipient-notice-requested'),
                  (SELECT count(*) FROM orders.order_transition_reasons r WHERE r.order_id=o.id),
                  (SELECT e.id FROM orders.order_events e
                    WHERE e.order_id=o.id AND e.aggregate_version=@version),
                  (SELECT r.order_event_id FROM orders.order_transition_reasons r
                    WHERE r.order_id=o.id AND r.owner_org_id=o.owner_org_id),
                  (SELECT r.reason_ciphertext FROM orders.order_transition_reasons r WHERE r.order_id=o.id),
                  (SELECT r.pii_key_version FROM orders.order_transition_reasons r WHERE r.order_id=o.id),
                  (SELECT response_body::text FROM platform.idempotency_keys i
                    WHERE i.owner_org_id=o.owner_org_id AND i.scope='ORD-002:TRANSITION_ORDER'
                      AND i.idempotency_key=@key)
                FROM orders.orders o WHERE o.id=@order;
                """);
            verify.Parameters.AddWithValue("order", scenario.OrderId);
            verify.Parameters.AddWithValue("key", key);
            verify.Parameters.AddWithValue("version", version + 1);
            await using var reader = await verify.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(target.ToContractValue(), reader.GetString(0));
            Assert.Equal(version + 1, reader.GetInt32(1));
            Assert.Equal(1L, reader.GetInt64(2));
            Assert.Equal(OrderPublicEventCodePolicy.Map(target), reader.IsDBNull(3) ? null : reader.GetString(3));
            Assert.Equal(1L, reader.GetInt64(4));
            Assert.Equal(1L, reader.GetInt64(5));
            Assert.Equal(2L, reader.GetInt64(6));
            Assert.Equal(1L, reader.GetInt64(7));
            Assert.Equal(1L, reader.GetInt64(8));
            // D8-OUTBOX-LANE-DISPATCH: a closing edge with an active assignment adds exactly one
            // Dispatch reaction row naming that assignment; orders.status-changed stays single above.
            var expectsReaction = activeAssignment is not null &&
                DispatchReactionRequestPolicy.Requires(source, target);
            Assert.Equal(expectsReaction ? 1L : 0L, reader.GetInt64(12));
            if (expectsReaction)
            {
                using var reaction = System.Text.Json.JsonDocument.Parse(reader.GetString(13));
                Assert.Equal("order-status-reaction-v1", reaction.RootElement.GetProperty("schema_version").GetString());
                Assert.Equal(activeAssignment, reaction.RootElement.GetProperty("assignment_id").GetGuid());
                Assert.Equal(source.ToContractValue(), reaction.RootElement.GetProperty("previous_status").GetString());
                Assert.Equal(target.ToContractValue(), reaction.RootElement.GetProperty("new_status").GetString());
                Assert.Equal(7, reaction.RootElement.EnumerateObject().Count());
            }

            // NTF-RECIPIENT-NOTICES-2026-10-20 (AI-08 NTF-004; AI-24 recipient_notices.producer): exactly the five AI-24
            // triggers add one orders.recipient-notice-requested row, in this same transaction, with every value the
            // application supplied (the order event it names, its instant, priority 50, the owner as the only tenant) and
            // ids only in its recipient-notice-requested-v1 payload; AT_PICKUP -> FAILED_ATTEMPT and the rest add none.
            var notice = RecipientNoticeRequestPolicy.NoticeFor(source, target);
            Assert.Equal(notice is null ? 0L : 1L, reader.GetInt64(14));
            Assert.Equal(notice is null ? 0L : 1L, reader.GetInt64(15));
            if (notice is not null)
            {
                using var request = System.Text.Json.JsonDocument.Parse(reader.GetString(16));
                Assert.Equal(
                    ["notice", "occurred_at", "order_event_id", "order_id", "schema_version"],
                    request.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
                Assert.Equal(RecipientNoticeRequestPolicy.SchemaVersion, request.RootElement.GetProperty("schema_version").GetString());
                Assert.Equal(notice, request.RootElement.GetProperty("notice").GetString());
                Assert.Equal(scenario.OrderId, request.RootElement.GetProperty("order_id").GetGuid());
                Assert.Matches(
                    "^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}[.][0-9]{6}Z$",
                    request.RootElement.GetProperty("occurred_at").GetString());
                Assert.DoesNotContain(scenario.PublicOrderId, reader.GetString(16), StringComparison.Ordinal);
            }
            else
            {
                Assert.True(reader.IsDBNull(16));
            }

            // ORDER-TRANSITION-REASON-ERASABLE-2026-12-26: the DISPATCHER's reason is stored exactly as typed only as one
            // protected row bound to the owner and this event (the synthetic protector's bytes, its key version), and
            // neither the event, the audit, the outbox nor the stored response carries it or a redacted copy of it.
            Assert.Equal(1L, reader.GetInt64(17));
            var eventId = reader.GetGuid(18);
            Assert.Equal(eventId, reader.GetGuid(19));
            Assert.Equal(
                DeterministicMockOrderTransitionReasonProtector.Protect(
                    new OrderTransitionReasonBinding(scenario.OrganizationId, eventId),
                    "hidden@example.test Avenida Universidad 1234 token=super-secret",
                    DeterministicMockOrderTransitionReasonProtector.DefaultKeyVersion),
                reader.GetFieldValue<byte[]>(20));
            Assert.Equal(DeterministicMockOrderTransitionReasonProtector.DefaultKeyVersion, reader.GetString(21));
            foreach (var ordinal in new[] { 9, 10, 11, 22 })
            {
                Assert.DoesNotContain("reason", reader.GetString(ordinal), StringComparison.OrdinalIgnoreCase);
            }

            foreach (var ordinal in notice is null ? new[] { 9, 10, 11, 22 } : new[] { 9, 10, 11, 16, 22 })
            {
                var json = reader.GetString(ordinal);
                Assert.DoesNotContain("hidden@example.test", json, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Universidad 1234", json, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("super-secret", json, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("phone", json, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("address", json, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("cipher", json, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Prohibited_terminal_claim_window_and_retry_guards_fail_without_partial_rows()
    {
        var cases = new[]
        {
            (OrderStatus.FailedAttempt, OrderStatus.Delivered, (string?)null, (DateTimeOffset?)null),
            (OrderStatus.Rescheduled, OrderStatus.Delivering, (string?)null, (DateTimeOffset?)null),
            (OrderStatus.Cancelled, OrderStatus.Confirmed,
                """{"restricted_goods_acknowledged":true}""", (DateTimeOffset?)null),
            (OrderStatus.Closed, OrderStatus.ClaimOpen, (string?)null, DateTimeOffset.UtcNow.AddHours(-1)),
        };

        foreach (var (source, target, metadata, claimWindow) in cases)
        {
            await using var scenario = new SyntheticOrderScenario(fixture);
            await scenario.InitializeAsync(source.ToContractValue());
            if (claimWindow is not null)
            {
                await scenario.ExecuteAdminAsync(
                    "UPDATE orders.orders SET claim_window_ends_at=@window WHERE id=@order;",
                    SyntheticOrderScenario.P("window", claimWindow.Value),
                    SyntheticOrderScenario.P("order", scenario.OrderId));
            }

            await using var scope = CreateScope();
            await Assert.ThrowsAsync<OrderTransitionConflictException>(() =>
                scope.Service.TransitionAsync(
                    Command(scenario, target, 1, Key(), metadata),
                    CancellationToken.None));
            await AssertNoTransitionArtifactsAsync(scenario, source);
        }
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Claim_window_boundary_and_lifecycle_finalization_gate_claim_open()
    {
        var finalizer = new PostgreSqlExpiredClaimWindowFinalizer(fixture.WorkerDataSource);
        var boundary = UtcMicrosecondPrecision.Normalize(DateTimeOffset.UtcNow.AddHours(1));

        // LIF-001: exactly at claim_window_ends_at a claim is admissible and nothing finalizes it first.
        await using (var atBoundary = new SyntheticOrderScenario(fixture))
        {
            await atBoundary.InitializeAsync(OrderStatus.Closed.ToContractValue());
            await SetClaimWindowAsync(atBoundary, boundary);
            while (await finalizer.FinalizeExpiredBatchAsync(1_000, CancellationToken.None) > 0)
            {
            }

            Assert.Null(await FinalizedAtAsync(atBoundary));
            await using var scope = CreateScope(boundary);
            var claimed = await scope.Service.TransitionAsync(
                Command(atBoundary, OrderStatus.ClaimOpen, 1, Key()),
                CancellationToken.None);
            Assert.Equal("CLAIM_OPEN", claimed.Status);
        }

        // One microsecond after the window the claim is rejected without partial rows.
        await using (var afterBoundary = new SyntheticOrderScenario(fixture))
        {
            await afterBoundary.InitializeAsync(OrderStatus.Closed.ToContractValue());
            await SetClaimWindowAsync(afterBoundary, boundary);
            await using var scope = CreateScope(boundary.AddTicks(10));
            var expired = await Assert.ThrowsAsync<OrderTransitionConflictException>(() =>
                scope.Service.TransitionAsync(
                    Command(afterBoundary, OrderStatus.ClaimOpen, 1, Key()),
                    CancellationToken.None));
            Assert.Equal(OrderTransitionConflictCode.InvalidState, expired.Code);
            await AssertNoTransitionArtifactsAsync(afterBoundary, OrderStatus.Closed);
        }

        // Once the job stamped finalized_at, CLAIM_OPEN is rejected even by a clock inside the window.
        await using (var finalized = new SyntheticOrderScenario(fixture))
        {
            await finalized.InitializeAsync(OrderStatus.Closed.ToContractValue());
            var elapsedWindow = UtcMicrosecondPrecision.Normalize(DateTimeOffset.UtcNow.AddHours(-1));
            await SetClaimWindowAsync(finalized, elapsedWindow);
            Assert.True(await finalizer.FinalizeExpiredBatchAsync(1_000, CancellationToken.None) >= 1);
            Assert.NotNull(await FinalizedAtAsync(finalized));
            await using var scope = CreateScope(elapsedWindow.AddMinutes(-1));
            var rejected = await Assert.ThrowsAsync<OrderTransitionConflictException>(() =>
                scope.Service.TransitionAsync(
                    Command(finalized, OrderStatus.ClaimOpen, 1, Key()),
                    CancellationToken.None));
            Assert.Equal(OrderTransitionConflictCode.InvalidState, rejected.Code);
            await AssertNoTransitionArtifactsAsync(finalized, OrderStatus.Closed);
        }

        // CLAIM_RESOLVED is final immediately, whatever the window says.
        await using (var resolved = new SyntheticOrderScenario(fixture))
        {
            await resolved.InitializeAsync(OrderStatus.ClaimResolved.ToContractValue());
            await SetClaimWindowAsync(resolved, boundary);
            await using var scope = CreateScope(boundary.AddHours(-2));
            var terminal = await Assert.ThrowsAsync<OrderTransitionConflictException>(() =>
                scope.Service.TransitionAsync(
                    Command(resolved, OrderStatus.ClaimOpen, 1, Key()),
                    CancellationToken.None));
            Assert.Equal(OrderTransitionConflictCode.TerminalState, terminal.Code);
            await AssertNoTransitionArtifactsAsync(resolved, OrderStatus.ClaimResolved);
        }

        static Task SetClaimWindowAsync(SyntheticOrderScenario scenario, DateTimeOffset window) =>
            scenario.ExecuteAdminAsync(
                "UPDATE orders.orders SET claim_window_ends_at=@window WHERE id=@order;",
                SyntheticOrderScenario.P("window", window),
                SyntheticOrderScenario.P("order", scenario.OrderId));
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Replay_hash_conflict_and_optimistic_concurrency_are_serialized()
    {
        await using (var replayScenario = new SyntheticOrderScenario(fixture))
        {
            await replayScenario.InitializeAsync();
            await using var first = CreateScope();
            await using var second = CreateScope();
            var command = Command(replayScenario, OrderStatus.Cancelled, 1, "ord002-replay-key-0001");
            var results = await Task.WhenAll(
                first.Service.TransitionAsync(command, CancellationToken.None),
                second.Service.TransitionAsync(command, CancellationToken.None));
            Assert.Equal(results[0], results[1]);
            await AssertArtifactCountsAsync(replayScenario, 1, 2, 1, 1);

            var conflict = await Assert.ThrowsAsync<OrderTransitionConflictException>(() =>
                first.Service.TransitionAsync(
                    command with { Reason = "changed exact reason" },
                    CancellationToken.None));
            Assert.Equal(OrderTransitionConflictCode.IdempotencyConflict, conflict.Code);
        }

        await using (var concurrencyScenario = new SyntheticOrderScenario(fixture))
        {
            await concurrencyScenario.InitializeAsync();
            await using var first = CreateScope();
            await using var second = CreateScope();
            var outcomes = await Task.WhenAll(
                TryTransitionAsync(first.Service, Command(
                    concurrencyScenario, OrderStatus.Cancelled, 1, "ord002-distinct-key-0001")),
                TryTransitionAsync(second.Service, Command(
                    concurrencyScenario, OrderStatus.Cancelled, 1, "ord002-distinct-key-0002")));
            Assert.Equal(1, outcomes.Count(value => value));
            Assert.Equal(1, outcomes.Count(value => !value));
            await AssertArtifactCountsAsync(concurrencyScenario, 1, 2, 1, 1);
        }
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Completed_replay_uses_original_event_and_current_authorization_without_new_effects()
    {
        await using var scenario = new SyntheticOrderScenario(fixture);
        await using var otherActor = new SyntheticOrderScenario(fixture);
        await scenario.InitializeAsync();
        await otherActor.InitializeAsync(createOrder: false);
        await PrepareConfirmationAsync(scenario);
        await scenario.ExecuteAdminAsync(
            """
            INSERT INTO organizations.organization_memberships(
              id,user_id,organization_id,role,status,is_default)
            VALUES (gen_random_uuid(),@user,@org,'DISPATCHER','ACTIVE',false);
            """,
            SyntheticOrderScenario.P("user", otherActor.UserId),
            SyntheticOrderScenario.P("org", scenario.OrganizationId));

        await using var scope = CreateScope();
        var original = Command(
            scenario,
            OrderStatus.Confirmed,
            1,
            "ord002-authorized-replay-0001",
            """{"restricted_goods_acknowledged":true}""");
        var stored = await scope.Service.TransitionAsync(original, CancellationToken.None);
        var advanced = await scope.Service.TransitionAsync(
            Command(scenario, OrderStatus.ReadyForPickup, 2, "ord002-advance-0001"),
            CancellationToken.None);
        Assert.Equal("READY_FOR_PICKUP", advanced.Status);
        Assert.Equal(3, advanced.Version);

        await scenario.ExecuteAdminAsync(
            "UPDATE pricing.quotes SET status='ACTIVE',consumed_at=NULL WHERE id=@quote;",
            SyntheticOrderScenario.P("quote", scenario.QuoteId));

        var replayed = await scope.Service.TransitionAsync(
            original with { ActorId = otherActor.UserId },
            CancellationToken.None);
        Assert.Equal(stored, replayed);

        await scenario.ExecuteAdminAsync(
            """
            UPDATE organizations.organization_memberships
            SET role='VIEWER'
            WHERE user_id=@user AND organization_id=@org;
            """,
            SyntheticOrderScenario.P("user", otherActor.UserId),
            SyntheticOrderScenario.P("org", scenario.OrganizationId));
        await Assert.ThrowsAsync<OrderTransitionForbiddenException>(() =>
            scope.Service.TransitionAsync(
                original with { ActorId = otherActor.UserId },
                CancellationToken.None));

        await scenario.ExecuteAdminAsync(
            """
            UPDATE organizations.organization_memberships
            SET role='PLATFORM_ADMIN'
            WHERE user_id=@user AND organization_id=@org;
            """,
            SyntheticOrderScenario.P("user", otherActor.UserId),
            SyntheticOrderScenario.P("org", scenario.OrganizationId));
        await Assert.ThrowsAsync<OrderTransitionForbiddenException>(() =>
            scope.Service.TransitionAsync(
                original with { ActorId = otherActor.UserId, MfaSatisfied = false },
                CancellationToken.None));

        // NTF-RECIPIENT-NOTICES-2026-10-20: DRAFT -> CONFIRMED also wrote its one recipient notice request row; the
        // replays wrote nothing.
        await AssertArtifactCountsAsync(scenario, 2, 5, 2, 2);
        Assert.Equal(1L, await RecipientNoticeRequestCountAsync(scenario));
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Completed_driver_replay_requires_current_exact_active_assignment()
    {
        await using var scenario = new SyntheticOrderScenario(fixture);
        await using var foreign = new SyntheticOrderScenario(fixture);
        await scenario.InitializeAsync(OrderStatus.Assigned.ToContractValue());
        await foreign.InitializeAsync();
        await using var scope = CreateScope();
        var command = Command(
            scenario,
            OrderStatus.AtPickup,
            1,
            "ord002-driver-replay-0001");
        var stored = await scope.Service.TransitionAsync(command, CancellationToken.None);
        await scenario.ExecuteAdminAsync(
            """
            UPDATE organizations.organization_memberships
            SET role='DRIVER'
            WHERE user_id=@user AND organization_id=@org;
            """,
            SyntheticOrderScenario.P("user", scenario.UserId),
            SyntheticOrderScenario.P("org", scenario.OrganizationId));

        await Assert.ThrowsAsync<OrderTransitionForbiddenException>(() =>
            scope.Service.TransitionAsync(command, CancellationToken.None));

        var otherDriver = Guid.NewGuid();
        await scenario.ExecuteAdminAsync(
            """
            INSERT INTO drivers.driver_profiles(
              id,user_id,org_id,home_city_id,driver_type,vehicle_type,status)
            VALUES (@driver,@other_user,@org,@city,'OWN','MOTORCYCLE','ACTIVE');
            INSERT INTO dispatch.assignments(
              id,order_id,owner_org_id,driver_id,assignment_type,status,cost_cents)
            VALUES (gen_random_uuid(),@order,@org,@driver,'OWN','ACTIVE',100);
            """,
            SyntheticOrderScenario.P("driver", otherDriver),
            SyntheticOrderScenario.P("other_user", foreign.UserId),
            SyntheticOrderScenario.P("org", scenario.OrganizationId),
            SyntheticOrderScenario.P("city", scenario.CityId),
            SyntheticOrderScenario.P("order", scenario.OrderId));
        await Assert.ThrowsAsync<OrderTransitionForbiddenException>(() =>
            scope.Service.TransitionAsync(command, CancellationToken.None));
        await DeleteSyntheticDriverAsync(scenario, otherDriver);

        var otherOrderDriver = Guid.NewGuid();
        await scenario.ExecuteAdminAsync(
            """
            INSERT INTO drivers.driver_profiles(
              id,user_id,org_id,home_city_id,driver_type,vehicle_type,status)
            VALUES (@driver,@user,@org,@city,'OWN','MOTORCYCLE','ACTIVE');
            INSERT INTO dispatch.assignments(
              id,order_id,owner_org_id,driver_id,assignment_type,status,cost_cents)
            VALUES (gen_random_uuid(),@other_order,@other_org,@driver,'OWN','ACTIVE',100);
            """,
            SyntheticOrderScenario.P("driver", otherOrderDriver),
            SyntheticOrderScenario.P("user", scenario.UserId),
            SyntheticOrderScenario.P("org", scenario.OrganizationId),
            SyntheticOrderScenario.P("city", scenario.CityId),
            SyntheticOrderScenario.P("other_order", foreign.OrderId),
            SyntheticOrderScenario.P("other_org", foreign.OrganizationId));
        await Assert.ThrowsAsync<OrderTransitionForbiddenException>(() =>
            scope.Service.TransitionAsync(command, CancellationToken.None));
        await DeleteSyntheticDriverAsync(scenario, otherOrderDriver);

        var crossTenantDriver = Guid.NewGuid();
        await scenario.ExecuteAdminAsync(
            """
            INSERT INTO drivers.driver_profiles(
              id,user_id,org_id,home_city_id,driver_type,vehicle_type,status)
            VALUES (@driver,@user,@foreign_org,@foreign_city,'OWN','MOTORCYCLE','ACTIVE');
            INSERT INTO dispatch.assignments(
              id,order_id,owner_org_id,driver_id,assignment_type,status,cost_cents)
            VALUES (gen_random_uuid(),@order,@org,@driver,'OWN','ACTIVE',100);
            """,
            SyntheticOrderScenario.P("driver", crossTenantDriver),
            SyntheticOrderScenario.P("user", scenario.UserId),
            SyntheticOrderScenario.P("foreign_org", foreign.OrganizationId),
            SyntheticOrderScenario.P("foreign_city", foreign.CityId),
            SyntheticOrderScenario.P("order", scenario.OrderId),
            SyntheticOrderScenario.P("org", scenario.OrganizationId));
        await Assert.ThrowsAsync<OrderTransitionForbiddenException>(() =>
            scope.Service.TransitionAsync(command, CancellationToken.None));
        await DeleteSyntheticDriverAsync(scenario, crossTenantDriver);

        await InsertAssignmentAsync(scenario, scenario.UserId);
        Assert.Equal(
            stored,
            await scope.Service.TransitionAsync(command, CancellationToken.None));

        await scenario.ExecuteAdminAsync(
            "UPDATE dispatch.assignments SET status='CANCELLED' WHERE order_id=@order;",
            SyntheticOrderScenario.P("order", scenario.OrderId));
        await Assert.ThrowsAsync<OrderTransitionForbiddenException>(() =>
            scope.Service.TransitionAsync(command, CancellationToken.None));
        await AssertArtifactCountsAsync(scenario, 1, 2, 1, 1);

        await using var prohibited = new SyntheticOrderScenario(fixture);
        await prohibited.InitializeAsync();
        await PrepareConfirmationAsync(prohibited);
        var prohibitedCommand = Command(
            prohibited,
            OrderStatus.Confirmed,
            1,
            "ord002-driver-prohibited-replay-0001",
            """{"restricted_goods_acknowledged":true}""");
        await using var prohibitedScope = CreateScope();
        await prohibitedScope.Service.TransitionAsync(prohibitedCommand, CancellationToken.None);
        await prohibited.ExecuteAdminAsync(
            """
            UPDATE organizations.organization_memberships
            SET role='DRIVER'
            WHERE user_id=@user AND organization_id=@org;
            """,
            SyntheticOrderScenario.P("user", prohibited.UserId),
            SyntheticOrderScenario.P("org", prohibited.OrganizationId));
        await InsertAssignmentAsync(prohibited, prohibited.UserId);
        await Assert.ThrowsAsync<OrderTransitionForbiddenException>(() =>
            prohibitedScope.Service.TransitionAsync(prohibitedCommand, CancellationToken.None));
        // The confirmation's recipient notice request row is the third outbox row (NTF-004).
        await AssertArtifactCountsAsync(prohibited, 1, 3, 1, 1);
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Completed_replay_evidence_inconsistency_fails_closed_with_uniform_conflict()
    {
        var cases = new[]
        {
            (EventVersion: (int?)null, Previous: "DRAFT", New: "CANCELLED", ResourceMatches: true),
            (EventVersion: (int?)3, Previous: "DRAFT", New: "CANCELLED", ResourceMatches: true),
            (EventVersion: (int?)2, Previous: "DRAFT", New: "CONFIRMED", ResourceMatches: true),
            (EventVersion: (int?)2, Previous: "DRAFT", New: "CANCELLED", ResourceMatches: false),
        };

        foreach (var item in cases)
        {
            await using var scenario = new SyntheticOrderScenario(fixture);
            await scenario.InitializeAsync();
            var command = Command(
                scenario,
                OrderStatus.Cancelled,
                1,
                $"ord002-inconsistent-{Guid.NewGuid():N}");
            await InsertCompletedReplayFixtureAsync(
                scenario,
                command,
                item.EventVersion,
                item.Previous,
                item.New,
                item.ResourceMatches);
            await using var scope = CreateScope();

            var conflict = await Assert.ThrowsAsync<OrderTransitionConflictException>(() =>
                scope.Service.TransitionAsync(command, CancellationToken.None));
            Assert.Equal(OrderTransitionConflictCode.IdempotencyConflict, conflict.Code);
            await AssertArtifactCountsAsync(
                scenario,
                item.EventVersion is null ? 0 : 1,
                0,
                0,
                1);
        }
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Every_injected_stage_rolls_back_order_event_outbox_audit_and_idempotency()
    {
        foreach (var stage in Enum.GetValues<OrderTransitionStage>())
        {
            await using var scenario = new SyntheticOrderScenario(fixture);
            await scenario.InitializeAsync();
            await using var scope = CreateScope(
                failureInjector: new ThrowAtTransitionStage(stage));

            await Assert.ThrowsAsync<InjectedTransitionFailure>(() =>
                scope.Service.TransitionAsync(
                    Command(scenario, OrderStatus.Cancelled, 1, $"ord002-rollback-{(int)stage:D2}-0001"),
                    CancellationToken.None));
            await AssertNoTransitionArtifactsAsync(scenario, OrderStatus.Draft);
        }
    }

    /// <summary>
    /// NTF-RECIPIENT-NOTICES-2026-10-20 (AI-08 NTF-004 required PostgreSQL tests; AI-24 recipient_notices.producer and
    /// idempotency): the request row of DRAFT -> CONFIRMED is part of the ORD-002 transaction. A failure at any later
    /// stage rolls it back with the order update, the event, the other outbox rows and the audit; a successful transition
    /// writes it once with no RETURNING (paqueteria_app holds no SELECT on the outbox, so a RETURNING could not run); and
    /// a completed replay of the same command writes no second row.
    /// </summary>
    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Recipient_notice_request_row_commits_and_rolls_back_with_its_transition_and_is_never_replayed()
    {
        foreach (var stage in new[]
                 {
                     OrderTransitionStage.RecipientNoticeOutboxInserted,
                     OrderTransitionStage.AuditInserted,
                     OrderTransitionStage.BeforeIdempotencyCompletion,
                 })
        {
            await using var failed = new SyntheticOrderScenario(fixture);
            await failed.InitializeAsync();
            await PrepareConfirmationAsync(failed);
            await using var failing = CreateScope(failureInjector: new ThrowAtTransitionStage(stage));
            await Assert.ThrowsAsync<InjectedTransitionFailure>(() => failing.Service.TransitionAsync(
                Command(failed, OrderStatus.Confirmed, 1, $"ord002-ntf004-rollback-{(int)stage:D2}-0001",
                    """{"restricted_goods_acknowledged":true}"""),
                CancellationToken.None));
            await AssertNoTransitionArtifactsAsync(failed, OrderStatus.Draft);
            Assert.Equal(0L, await RecipientNoticeRequestCountAsync(failed));
        }

        await using var scenario = new SyntheticOrderScenario(fixture);
        await scenario.InitializeAsync();
        await PrepareConfirmationAsync(scenario);
        await using var scope = CreateScope();
        var command = Command(scenario, OrderStatus.Confirmed, 1, "ord002-ntf004-request-0001",
            """{"restricted_goods_acknowledged":true}""");
        var confirmed = await scope.Service.TransitionAsync(command, CancellationToken.None);
        Assert.Equal(confirmed, await scope.Service.TransitionAsync(command, CancellationToken.None));
        await using var second = CreateScope();
        Assert.Equal(confirmed, await second.Service.TransitionAsync(command, CancellationToken.None));
        Assert.Equal(1L, await RecipientNoticeRequestCountAsync(scenario));
        await AssertArtifactCountsAsync(scenario, 1, 3, 1, 1);

        // The runtime role that wrote the row cannot read the outbox, so no RETURNING ever ran; nor is one in the source.
        await using (var privilege = fixture.AdminDataSource.CreateCommand(
            "SELECT has_table_privilege('paqueteria_app','platform.outbox_events','SELECT')"))
        {
            Assert.False((bool)(await privilege.ExecuteScalarAsync())!);
        }

        var source = File.ReadAllText(Path.Combine(
            Paqueteria.ContractTests.Support.RepositoryPaths.Root,
            "src", "Modules", "Orders", "Orders.Infrastructure", "Orders", "PostgreSqlOrderTransitionService.cs"));
        var producer = source[source.IndexOf("private async Task InsertRecipientNoticeOutboxAsync(", StringComparison.Ordinal)..];
        producer = producer[..producer.IndexOf("private async Task<DriverAudienceCandidate?>", StringComparison.Ordinal)];
        Assert.Contains("INSERT INTO platform.outbox_events(", producer, StringComparison.Ordinal);
        Assert.DoesNotContain("RETURNING", producer, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OutboxTraceContextColumn.Parameter()", producer, StringComparison.Ordinal);
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Confirmation_assignment_custody_incident_delivery_COD_close_and_claim_rules_use_real_rows()
    {
        await using (var confirmed = new SyntheticOrderScenario(fixture))
        {
            await confirmed.InitializeAsync();
            await PrepareConfirmationAsync(confirmed);
            await using var scope = CreateScope();
            var missing = await Assert.ThrowsAsync<OrderTransitionConflictException>(() =>
                scope.Service.TransitionAsync(
                    Command(confirmed, OrderStatus.Confirmed, 1, Key(), "{}"),
                    CancellationToken.None));
            Assert.Equal("restricted_goods_check", missing.GuardCode);
            var result = await scope.Service.TransitionAsync(
                Command(
                    confirmed,
                    OrderStatus.Confirmed,
                    1,
                    Key(),
                    """{"restricted_goods_acknowledged":true}"""),
                CancellationToken.None);
            Assert.Equal("CONFIRMED", result.Status);
        }

        await using (var custody = new SyntheticOrderScenario(fixture))
        {
            await custody.InitializeAsync(OrderStatus.AtPickup.ToContractValue());
            // A pickup photo is not custody; the PICKED_UP status change of an earlier attempt is.
            await InsertProofAsync(custody, "PICKUP_PHOTO");
            var pickupOnly = await OrderStatusHistory.SeedCanonicalAsync(custody, "AT_PICKUP");
            await using var scope = CreateScope();
            await using (var repickup = new SyntheticOrderScenario(fixture))
            {
                await repickup.InitializeAsync(OrderStatus.AtPickup.ToContractValue());
                var repickupVersion = await OrderStatusHistory.SeedAsync(
                    repickup,
                    [.. OrderStatusHistory.ToDelivering, "FAILED_ATTEMPT", "RESCHEDULED", "ASSIGNED", "AT_PICKUP"]);
                var conflict = await Assert.ThrowsAsync<OrderTransitionConflictException>(() =>
                    scope.Service.TransitionAsync(
                        Command(repickup, OrderStatus.Cancelled, repickupVersion, Key()),
                        CancellationToken.None));
                Assert.Equal("if_from_at_pickup_then_custody_not_acquired", conflict.GuardCode);
            }

            var cancelled = await scope.Service.TransitionAsync(
                Command(custody, OrderStatus.Cancelled, pickupOnly, Key()),
                CancellationToken.None);
            Assert.Equal("CANCELLED", cancelled.Status);
        }

        await using (var failed = new SyntheticOrderScenario(fixture))
        {
            await failed.InitializeAsync(OrderStatus.Delivering.ToContractValue());
            var failedVersion = await OrderStatusHistory.SeedCanonicalAsync(failed, "DELIVERING");
            var incidentId = await InsertIncidentAsync(failed, custodyAcquired: true);
            await using var scope = CreateScope();
            var result = await scope.Service.TransitionAsync(
                Command(
                    failed,
                    OrderStatus.FailedAttempt,
                    failedVersion,
                    Key(),
                    $$"""{"incident_id":"{{incidentId:D}}"}"""),
                CancellationToken.None);
            Assert.Equal("FAILED_ATTEMPT", result.Status);
        }

        await using (var cod = new SyntheticOrderScenario(fixture))
        {
            await cod.InitializeAsync(OrderStatus.Delivering.ToContractValue());
            await cod.ExecuteAdminAsync(
                "UPDATE orders.orders SET cod_expected_cents=5000 WHERE id=@order;",
                SyntheticOrderScenario.P("order", cod.OrderId));
            var codVersion = await OrderStatusHistory.SeedCanonicalAsync(cod, "DELIVERING");
            await InsertProofAsync(cod, "DELIVERY_PHOTO");
            await using var scope = CreateScope();
            var missing = await Assert.ThrowsAsync<OrderTransitionConflictException>(() =>
                scope.Service.TransitionAsync(
                    Command(cod, OrderStatus.Delivered, codVersion, Key()),
                    CancellationToken.None));
            Assert.Equal("if_cod_expected_then_cod_status_recorded_or_reconciled", missing.GuardCode);

            await InsertCodAsync(cod, "RECORDED", 5_000);
            var delivered = await scope.Service.TransitionAsync(
                Command(cod, OrderStatus.Delivered, codVersion, Key()),
                CancellationToken.None);
            Assert.NotNull(delivered.ClaimWindowEndsAt);

            var closeConflict = await Assert.ThrowsAsync<OrderTransitionConflictException>(() =>
                scope.Service.TransitionAsync(
                    Command(cod, OrderStatus.Closed, codVersion + 1, Key()),
                    CancellationToken.None));
            Assert.Equal("if_cod_expected_then_cod_status_reconciled", closeConflict.GuardCode);
            await cod.ExecuteAdminAsync(
                "UPDATE finance.cod_transactions SET status='RECONCILED',reconciled_at=clock_timestamp() WHERE order_id=@order;",
                SyntheticOrderScenario.P("order", cod.OrderId));
            var closed = await scope.Service.TransitionAsync(
                Command(cod, OrderStatus.Closed, codVersion + 1, Key()),
                CancellationToken.None);
            Assert.Equal("CLOSED", closed.Status);
            Assert.Null(closed.FinalizedAt);
        }

        await using (var claim = new SyntheticOrderScenario(fixture))
        {
            await claim.InitializeAsync(OrderStatus.ClaimOpen.ToContractValue());
            await using var scope = CreateScope();
            var resolved = await scope.Service.TransitionAsync(
                Command(claim, OrderStatus.ClaimResolved, 1, Key(), reason: "synthetic resolution"),
                CancellationToken.None);
            Assert.NotNull(resolved.FinalizedAt);
            await Assert.ThrowsAsync<OrderTransitionConflictException>(() =>
                scope.Service.TransitionAsync(
                    Command(claim, OrderStatus.ClaimOpen, 2, Key(), reason: "again"),
                    CancellationToken.None));
        }
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task RLS_hides_cross_tenant_order_and_foreign_guard_rows_and_cancellation_is_partial_row_free()
    {
        await using var owner = new SyntheticOrderScenario(fixture);
        await using var foreign = new SyntheticOrderScenario(fixture);
        await owner.InitializeAsync(OrderStatus.ReadyForPickup.ToContractValue());
        await foreign.InitializeAsync();
        var foreignDriver = Guid.NewGuid();
        await foreign.ExecuteAdminAsync(
            """
            INSERT INTO drivers.driver_profiles(
              id,user_id,org_id,home_city_id,driver_type,vehicle_type,status)
            VALUES (@driver,@user,@org,@city,'OWN','MOTORCYCLE','ACTIVE');
            INSERT INTO dispatch.assignments(
              id,order_id,owner_org_id,driver_id,assignment_type,status,cost_cents)
            VALUES (gen_random_uuid(),@order,@org,@driver,'OWN','ACTIVE',100);
            """,
            SyntheticOrderScenario.P("driver", foreignDriver),
            SyntheticOrderScenario.P("user", foreign.UserId),
            SyntheticOrderScenario.P("org", foreign.OrganizationId),
            SyntheticOrderScenario.P("city", owner.CityId),
            SyntheticOrderScenario.P("order", owner.OrderId));

        await using var scope = CreateScope();
        var foreignGuard = await Assert.ThrowsAsync<OrderTransitionConflictException>(() =>
            scope.Service.TransitionAsync(
                Command(owner, OrderStatus.Assigned, 1, Key()),
                CancellationToken.None));
        Assert.Equal("eligible_driver", foreignGuard.GuardCode);

        var crossTenant = Command(owner, OrderStatus.Cancelled, 1, Key()) with
        {
            OrderId = foreign.OrderId,
        };
        var hidden = await Assert.ThrowsAsync<OrderTransitionConflictException>(() =>
            scope.Service.TransitionAsync(crossTenant, CancellationToken.None));
        Assert.Equal(OrderTransitionConflictCode.OrderUnavailable, hidden.Code);
        await AssertNoTransitionArtifactsAsync(foreign, OrderStatus.Draft);

        using var cancellationSource = new CancellationTokenSource();
        cancellationSource.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            scope.Service.TransitionAsync(
                Command(owner, OrderStatus.Cancelled, 1, Key()),
                cancellationSource.Token));
        await AssertNoTransitionArtifactsAsync(owner, OrderStatus.ReadyForPickup);
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task DRIVER_requires_exact_active_assignment_for_an_allowlisted_transition()
    {
        await using (var assigned = new SyntheticOrderScenario(fixture))
        {
            await assigned.InitializeAsync(OrderStatus.Assigned.ToContractValue());
            await assigned.ExecuteAdminAsync(
                """
                UPDATE organizations.organization_memberships
                SET role='DRIVER'
                WHERE user_id=@user AND organization_id=@org;
                """,
                SyntheticOrderScenario.P("user", assigned.UserId),
                SyntheticOrderScenario.P("org", assigned.OrganizationId));
            await using var scope = CreateScope();

            await Assert.ThrowsAsync<OrderTransitionForbiddenException>(() =>
                scope.Service.TransitionAsync(
                    Command(assigned, OrderStatus.AtPickup, 1, Key()),
                    CancellationToken.None));

            await InsertAssignmentAsync(assigned, assigned.UserId);
            // ORDER-TRANSITION-REASON-ERASABLE-2026-12-26: the assigned DRIVER sends only the code of its edge.
            await AssertRejectionCodeAsync(
                scope, Command(assigned, OrderStatus.AtPickup, 1, Key()), OrderTransitionRejectionCodes.InvalidRequest);
            await AssertNoTransitionArtifactsAsync(assigned, OrderStatus.Assigned);
            var result = await scope.Service.TransitionAsync(
                Command(assigned, OrderStatus.AtPickup, 1, Key(), reason: "DRIVER_CHECK_IN"),
                CancellationToken.None);
            Assert.Equal("AT_PICKUP", result.Status);
            Assert.Equal(0L, await ReasonRowCountAsync(assigned));
        }

        await using var foreignActor = new SyntheticOrderScenario(fixture);
        await using var mismatched = new SyntheticOrderScenario(fixture);
        await mismatched.InitializeAsync(OrderStatus.Assigned.ToContractValue());
        await foreignActor.InitializeAsync(createOrder: false);
        await mismatched.ExecuteAdminAsync(
            """
            UPDATE organizations.organization_memberships
            SET role='DRIVER'
            WHERE user_id=@user AND organization_id=@org;
            INSERT INTO drivers.driver_profiles(
              id,user_id,org_id,home_city_id,driver_type,vehicle_type,status)
            VALUES (@driver,@foreign_user,@org,@city,'OWN','MOTORCYCLE','ACTIVE');
            INSERT INTO dispatch.assignments(
              id,order_id,owner_org_id,driver_id,assignment_type,status,cost_cents)
            VALUES (gen_random_uuid(),@order,@org,@driver,'OWN','ACTIVE',100);
            """,
            SyntheticOrderScenario.P("user", mismatched.UserId),
            SyntheticOrderScenario.P("foreign_user", foreignActor.UserId),
            SyntheticOrderScenario.P("org", mismatched.OrganizationId),
            SyntheticOrderScenario.P("driver", Guid.NewGuid()),
            SyntheticOrderScenario.P("city", mismatched.CityId),
            SyntheticOrderScenario.P("order", mismatched.OrderId));
        await using var mismatchedScope = CreateScope();
        await Assert.ThrowsAsync<OrderTransitionForbiddenException>(() =>
            mismatchedScope.Service.TransitionAsync(
                Command(mismatched, OrderStatus.AtPickup, 1, Key()),
                CancellationToken.None));
    }

    /// <summary>
    /// ORD-002-GUARD-CODES-2026-10-05: each rejection carries the AI-05 rule code computed from the real rows the
    /// version, matrix and guard reads see, without partial rows.
    /// </summary>
    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Rejection_codes_follow_the_version_matrix_and_real_guard_reads()
    {
        await using (var draft = new SyntheticOrderScenario(fixture))
        {
            await draft.InitializeAsync();
            await using var scope = CreateScope();
            await AssertRejectionCodeAsync(scope, Command(draft, OrderStatus.Cancelled, 2, Key()), "VERSION_CONFLICT");
            await AssertRejectionCodeAsync(scope, Command(draft, OrderStatus.Delivered, 1, Key()), "TRANSITION_NOT_ALLOWED");
            await PrepareConfirmationAsync(draft);
            await AssertRejectionCodeAsync(
                scope, Command(draft, OrderStatus.Confirmed, 1, Key(), "{}"), "RESTRICTED_GOODS_ACK_REQUIRED");
            await AssertNoTransitionArtifactsAsync(draft, OrderStatus.Draft);
        }

        await using (var cancelled = new SyntheticOrderScenario(fixture))
        {
            await cancelled.InitializeAsync(OrderStatus.Cancelled.ToContractValue());
            await using var scope = CreateScope();
            await AssertRejectionCodeAsync(
                scope,
                Command(cancelled, OrderStatus.Confirmed, 1, Key(), """{"restricted_goods_acknowledged":true}"""),
                "ORDER_TERMINAL");
        }

        await using (var ready = new SyntheticOrderScenario(fixture))
        {
            await ready.InitializeAsync(OrderStatus.ReadyForPickup.ToContractValue());
            await using var scope = CreateScope();
            await AssertRejectionCodeAsync(
                scope, Command(ready, OrderStatus.Assigned, 1, Key()), "VALID_ASSIGNMENT_REQUIRED");
        }

        // A rejection stores nothing: the same Idempotency-Key succeeds once the missing proof exists.
        await using (var pickup = new SyntheticOrderScenario(fixture))
        {
            await pickup.InitializeAsync(OrderStatus.AtPickup.ToContractValue());
            var version = await OrderStatusHistory.SeedCanonicalAsync(pickup, "AT_PICKUP");
            await using var scope = CreateScope();
            var key = Key();
            await AssertRejectionCodeAsync(
                scope, Command(pickup, OrderStatus.PickedUp, version, key), "PICKUP_PROOF_REQUIRED");
            await InsertProofAsync(pickup, "PICKUP_PHOTO");
            var pickedUp = await scope.Service.TransitionAsync(
                Command(pickup, OrderStatus.PickedUp, version, key),
                CancellationToken.None);
            Assert.Equal("PICKED_UP", pickedUp.Status);
        }

        await using (var returning = new SyntheticOrderScenario(fixture))
        {
            await returning.InitializeAsync(OrderStatus.PickedUp.ToContractValue());
            await using var scope = CreateScope();
            await AssertRejectionCodeAsync(
                scope, Command(returning, OrderStatus.Returning, 1, Key()), "CUSTODY_NOT_ACQUIRED");
        }

        await using (var inTransit = new SyntheticOrderScenario(fixture))
        {
            await inTransit.InitializeAsync(OrderStatus.InTransit.ToContractValue());
            await using var scope = CreateScope();
            await AssertRejectionCodeAsync(
                scope,
                Command(inTransit, OrderStatus.FailedAttempt, 1, Key(), $$"""{"incident_id":"{{Guid.NewGuid():D}}"}"""),
                "INCIDENT_REQUIRED");
        }

        await using (var delivering = new SyntheticOrderScenario(fixture))
        {
            await delivering.InitializeAsync(OrderStatus.Delivering.ToContractValue());
            await delivering.ExecuteAdminAsync(
                "UPDATE orders.orders SET cod_expected_cents=5000 WHERE id=@order;",
                SyntheticOrderScenario.P("order", delivering.OrderId));
            var version = await OrderStatusHistory.SeedCanonicalAsync(delivering, "DELIVERING");
            await using var scope = CreateScope();
            await AssertRejectionCodeAsync(
                scope, Command(delivering, OrderStatus.Delivered, version, Key()), "DELIVERY_PROOF_REQUIRED");
            await InsertProofAsync(delivering, "DELIVERY_PHOTO");
            await AssertRejectionCodeAsync(
                scope, Command(delivering, OrderStatus.Delivered, version, Key()), "COD_NOT_RECORDED");
            Assert.Equal(version, await CurrentVersionAsync(delivering));
        }

        await using (var delivered = new SyntheticOrderScenario(fixture))
        {
            await delivered.InitializeAsync(OrderStatus.Delivered.ToContractValue());
            await delivered.ExecuteAdminAsync(
                """
                UPDATE orders.orders
                SET cod_expected_cents=5000,claim_window_ends_at=clock_timestamp()-interval '1 hour'
                WHERE id=@order;
                """,
                SyntheticOrderScenario.P("order", delivered.OrderId));
            await InsertCodAsync(delivered, "RECORDED", 5_000);
            await using var scope = CreateScope();
            await AssertRejectionCodeAsync(
                scope, Command(delivered, OrderStatus.Closed, 1, Key()), "COD_NOT_RECONCILED");
            await AssertRejectionCodeAsync(
                scope, Command(delivered, OrderStatus.ClaimOpen, 1, Key()), "CLAIM_WINDOW_CLOSED");
            await AssertNoTransitionArtifactsAsync(delivered, OrderStatus.Delivered);
        }

        await using (var closed = new SyntheticOrderScenario(fixture))
        {
            await closed.InitializeAsync(OrderStatus.Closed.ToContractValue());
            await closed.ExecuteAdminAsync(
                "UPDATE orders.orders SET claim_window_ends_at=clock_timestamp()-interval '1 hour' WHERE id=@order;",
                SyntheticOrderScenario.P("order", closed.OrderId));
            await using var scope = CreateScope();
            await AssertRejectionCodeAsync(
                scope, Command(closed, OrderStatus.ClaimOpen, 1, Key()), "CLAIM_WINDOW_CLOSED");
        }
    }

    /// <summary>
    /// ORD-002-GUARD-CODES-2026-10-05: an order the selected organization does not own, and a caller without the
    /// transitionOrder capability, keep the uniform conflict without a code; a DRIVER gets codes only for the order
    /// it holds.
    /// </summary>
    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Rejection_codes_stay_hidden_from_foreign_orders_and_callers_without_the_capability()
    {
        await using var owner = new SyntheticOrderScenario(fixture);
        await using var foreign = new SyntheticOrderScenario(fixture);
        await owner.InitializeAsync(OrderStatus.AtPickup.ToContractValue());
        await foreign.InitializeAsync(OrderStatus.AtPickup.ToContractValue());
        await using var scope = CreateScope();

        // Another organization's order, with a stale version, a non-edge and a failing guard alike.
        foreach (var (target, version) in new[]
                 {
                     (OrderStatus.Cancelled, 7),
                     (OrderStatus.Delivered, 1),
                     (OrderStatus.PickedUp, 1),
                 })
        {
            var crossTenant = Command(owner, target, version, Key()) with { OrderId = foreign.OrderId };
            var hidden = await Assert.ThrowsAsync<OrderTransitionConflictException>(() =>
                scope.Service.TransitionAsync(crossTenant, CancellationToken.None));
            Assert.Equal(OrderTransitionConflictCode.OrderUnavailable, hidden.Code);
            Assert.Null(hidden.RejectionCode);
            Assert.Null(hidden.GuardCode);
        }

        await AssertNoTransitionArtifactsAsync(foreign, OrderStatus.AtPickup);

        // PLATFORM_ADMIN without MFA, VIEWER and a DRIVER without the assignment: same order, no code.
        await SetRoleAsync(owner, "PLATFORM_ADMIN");
        await AssertUncodedAsync(Command(owner, OrderStatus.Cancelled, 7, Key()) with { MfaSatisfied = false });
        await SetRoleAsync(owner, "VIEWER");
        await AssertUncodedAsync(Command(owner, OrderStatus.Cancelled, 7, Key()));
        await AssertUncodedAsync(Command(owner, OrderStatus.Delivered, 1, Key()));
        await SetRoleAsync(owner, "DRIVER");
        await AssertUncodedAsync(Command(owner, OrderStatus.Cancelled, 7, Key()));
        await AssertUncodedAsync(Command(owner, OrderStatus.Delivered, 1, Key()));

        // The same DRIVER holding the order's ACTIVE assignment: codes for its own order.
        await InsertAssignmentAsync(owner, owner.UserId);
        await AssertRejectionCodeAsync(scope, Command(owner, OrderStatus.PickedUp, 7, Key()), "VERSION_CONFLICT");
        await AssertRejectionCodeAsync(scope, Command(owner, OrderStatus.Delivered, 1, Key()), "TRANSITION_NOT_ALLOWED");
        // ORDER-TRANSITION-REASON-ERASABLE-2026-12-26: the DRIVER code rule comes after the version, the matrix and the
        // role rules and before the guards.
        await AssertRejectionCodeAsync(
            scope, Command(owner, OrderStatus.PickedUp, 1, Key()), OrderTransitionRejectionCodes.InvalidRequest);
        await AssertRejectionCodeAsync(
            scope,
            Command(owner, OrderStatus.PickedUp, 1, Key(), reason: "DRIVER_PICKUP_CONFIRMED"),
            "PICKUP_PROOF_REQUIRED");
        // A valid edge outside the driver list stays the 403 it was.
        await Assert.ThrowsAsync<OrderTransitionForbiddenException>(() =>
            scope.Service.TransitionAsync(Command(owner, OrderStatus.Cancelled, 1, Key()), CancellationToken.None));
        await AssertNoTransitionArtifactsAsync(owner, OrderStatus.AtPickup);

        async Task AssertUncodedAsync(TransitionOrderCommand command)
        {
            var conflict = await Assert.ThrowsAsync<OrderTransitionConflictException>(() =>
                scope.Service.TransitionAsync(command, CancellationToken.None));
            Assert.Null(conflict.RejectionCode);
        }

        static Task SetRoleAsync(SyntheticOrderScenario scenario, string role) =>
            scenario.ExecuteAdminAsync(
                """
                UPDATE organizations.organization_memberships
                SET role=@role
                WHERE user_id=@user AND organization_id=@org;
                """,
                SyntheticOrderScenario.P("role", role),
                SyntheticOrderScenario.P("user", scenario.UserId),
                SyntheticOrderScenario.P("org", scenario.OrganizationId));
    }

    private static async Task<OrderTransitionConflictException> AssertRejectionCodeAsync(
        TransitionScope scope,
        TransitionOrderCommand command,
        string expectedCode)
    {
        var conflict = await Assert.ThrowsAsync<OrderTransitionConflictException>(() =>
            scope.Service.TransitionAsync(command, CancellationToken.None));
        Assert.Equal(expectedCode, conflict.RejectionCode);
        Assert.True(OrderTransitionRejectionCodes.IsDefined(conflict.RejectionCode));
        return conflict;
    }

    private TransitionScope CreateScope(
        DateTimeOffset? now = null,
        IOrderTransitionFailureInjector? failureInjector = null,
        IOrderTransitionReasonProtector? reasonProtector = null)
    {
        var state = new TenantDatabaseExecutionState();
        var dbOptions = new DbContextOptionsBuilder<OrdersDbContext>()
            .UseNpgsql(fixture.AppDataSource, postgres => postgres.EnableRetryOnFailure())
            .AddInterceptors(
                new TenantTransactionGuardInterceptor(state),
                new TenantSaveChangesGuardInterceptor(state))
            .Options;
        var context = new OrdersDbContext(dbOptions, state);
        var service = new PostgreSqlOrderTransitionService(
            new TenantTransactionContext<OrdersDbContext>(context, state),
            new PostgreSqlOrderTransitionAuthorizationReader(),
            new PostgreSqlOrderTransitionReplayAuthorizationReader(),
            new PostgreSqlOrderQuoteAcceptanceGuardReader(),
            new PostgreSqlOrderAssignmentGuardReader(Options.Create(EligibilityOptions())),
            new PostgreSqlOrderProofGuardReader(),
            new PostgreSqlOrderCustodyGuardReader(),
            new PostgreSqlOrderIncidentGuardReader(),
            new PostgreSqlOrderCodGuardReader(),
            new OrderTransitionAuthorizer(),
            new OrderTransitionGuardRegistry(),
            new PostgreSqlAppendOnlyAuditWriter(state),
            new AuditPayloadRedactor(),
            failureInjector ?? new NoOpOrderTransitionFailureInjector(),
            Options.Create(new OrdersOptions
            {
                Provider = OrdersProviderKind.PostgreSql,
                CommandTimeoutSeconds = 30,
                IdempotencyLifetimeMinutes = 60,
                ClaimWindowHours = 72,
                TransitionMetadataMaximumBytes = 4_096,
            }),
            now is { } utcNow ? new FixedClock(utcNow) : new SystemClock(),
            reasonProtector ?? new DeterministicMockOrderTransitionReasonProtector());
        return new TransitionScope(context, service);
    }

    private static TransitionOrderCommand Command(
        SyntheticOrderScenario scenario,
        OrderStatus target,
        int expectedVersion,
        string key,
        string? metadata = null,
        string reason = "synthetic reason") =>
        new(
            scenario.UserId,
            scenario.OrganizationId,
            key,
            scenario.OrderId,
            target.ToContractValue(),
            reason,
            expectedVersion,
            metadata,
            true,
            "synthetic-request-id");

    private async Task<string?> PrepareGuardFixturesAsync(
        SyntheticOrderScenario scenario,
        OrderStatus source,
        OrderStatus target)
    {
        if (source == OrderStatus.Draft && target == OrderStatus.Confirmed)
        {
            await PrepareConfirmationAsync(scenario);
            return """{"restricted_goods_acknowledged":true}""";
        }

        if (target == OrderStatus.Assigned ||
            (target == OrderStatus.Delivering && source == OrderStatus.FailedAttempt))
        {
            await InsertAssignmentAsync(scenario);
        }

        if (target == OrderStatus.PickedUp)
        {
            await InsertProofAsync(scenario, "PICKUP_PHOTO");
        }

        if (target == OrderStatus.Delivered)
        {
            await InsertProofAsync(scenario, "DELIVERY_PHOTO");
        }

        if (target == OrderStatus.FailedAttempt)
        {
            var incidentId = await InsertIncidentAsync(scenario, custodyAcquired: false);
            return $$"""{"incident_id":"{{incidentId:D}}"}""";
        }

        if (target == OrderStatus.Closed || target == OrderStatus.ClaimOpen)
        {
            await scenario.ExecuteAdminAsync(
                "UPDATE orders.orders SET claim_window_ends_at=clock_timestamp()+interval '72 hours' WHERE id=@order;",
                SyntheticOrderScenario.P("order", scenario.OrderId));
        }

        return null;
    }

    private static async Task PrepareConfirmationAsync(SyntheticOrderScenario scenario)
    {
        await scenario.ExecuteAdminAsync(
            """
            UPDATE pricing.quotes SET status='USED',consumed_at=clock_timestamp() WHERE id=@quote;
            INSERT INTO orders.order_acceptances(
              id,order_id,quote_id,owner_org_id,actor_id,terms_version,privacy_version,
              accepted_at_client,recorded_at_server,acceptance_channel,evidence_schema_version,evidence_hash)
            VALUES (
              gen_random_uuid(),@order,@quote,@org,@user,'terms-synthetic-v1','privacy-synthetic-v1',
              clock_timestamp(),clock_timestamp(),'WEB','order-acceptance-v1',decode(repeat('01',32),'hex'));
            """,
            SyntheticOrderScenario.P("quote", scenario.QuoteId),
            SyntheticOrderScenario.P("order", scenario.OrderId),
            SyntheticOrderScenario.P("org", scenario.OrganizationId),
            SyntheticOrderScenario.P("user", scenario.UserId));
    }

    /// <summary>
    /// An ACTIVE assignment to a driver the DSP-002 policy accepts: an active user with an
    /// active DRIVER membership, an active OWN profile in the order's city and one package within
    /// the vehicle capacity. The synthetic policy of this suite requires no document.
    /// </summary>
    private static async Task InsertAssignmentAsync(
        SyntheticOrderScenario scenario,
        Guid? existingDriverUserId = null)
    {
        var driverId = Guid.NewGuid();
        var driverUserId = existingDriverUserId ?? Guid.NewGuid();
        if (existingDriverUserId is null)
        {
            await scenario.ExecuteAdminAsync(
                """
                INSERT INTO identity.users(id,identity_subject,status)
                VALUES (@driver_user,@subject,'ACTIVE');
                INSERT INTO organizations.organization_memberships(
                  id,user_id,organization_id,role,status,is_default)
                VALUES (gen_random_uuid(),@driver_user,@org,'DRIVER','ACTIVE',true);
                """,
                SyntheticOrderScenario.P("driver_user", driverUserId),
                SyntheticOrderScenario.P("subject", $"ord002-driver|{driverUserId:N}"),
                SyntheticOrderScenario.P("org", scenario.OrganizationId));
        }

        await scenario.ExecuteAdminAsync(
            """
            INSERT INTO drivers.driver_profiles(
              id,user_id,org_id,home_city_id,driver_type,vehicle_type,status)
            VALUES (@driver,@driver_user,@org,@city,'OWN','MOTORCYCLE','ACTIVE');
            INSERT INTO orders.package_items(
              id,order_id,owner_org_id,description,weight_grams,declared_value_cents,dimensions_mm)
            VALUES (gen_random_uuid(),@order,@org,'synthetic package',500,0,
              '{"length_mm":100,"width_mm":80,"height_mm":60}');
            INSERT INTO dispatch.assignments(
              id,order_id,owner_org_id,driver_id,assignment_type,status,cost_cents)
            VALUES (gen_random_uuid(),@order,@org,@driver,'OWN','ACTIVE',100);
            """,
            SyntheticOrderScenario.P("driver", driverId),
            SyntheticOrderScenario.P("driver_user", driverUserId),
            SyntheticOrderScenario.P("org", scenario.OrganizationId),
            SyntheticOrderScenario.P("city", scenario.CityId),
            SyntheticOrderScenario.P("order", scenario.OrderId));
    }

    private static OrderTransitionDriverEligibilityOptions EligibilityOptions()
    {
        var options = OrderAttemptCustodyPostgreSqlContractTests.EligibilityOptions();
        options.RequiredDocumentTypesByVehicleType["MOTORCYCLE"] = [];
        return options;
    }

    private static Task DeleteSyntheticDriverAsync(
        SyntheticOrderScenario scenario,
        Guid driverId) =>
        scenario.ExecuteAdminAsync(
            """
            DELETE FROM dispatch.assignments WHERE driver_id=@driver;
            DELETE FROM drivers.driver_profiles WHERE id=@driver;
            """,
            SyntheticOrderScenario.P("driver", driverId));

    private static async Task InsertCompletedReplayFixtureAsync(
        SyntheticOrderScenario scenario,
        TransitionOrderCommand command,
        int? eventVersion,
        string previousStatus,
        string newStatus,
        bool resourceMatches)
    {
        var response = new OrderResult(
            scenario.OrderId,
            scenario.PublicOrderId,
            scenario.OrganizationId,
            null,
            OrderStatus.Cancelled.ToContractValue(),
            new MoneyResult("MXN", scenario.SubtotalCents - scenario.DiscountCents),
            2,
            scenario.OriginLocationId,
            scenario.DestinationLocationId,
            "SAME_DAY",
            scenario.QuoteId,
            scenario.CityId,
            null,
            "OCCASIONAL",
            new MoneyResult("MXN", scenario.TotalCents),
            null,
            null,
            new DateTimeOffset(2026, 10, 12, 17, 4, 5, TimeSpan.Zero));
        var jsonOptions = new System.Text.Json.JsonSerializerOptions(
            System.Text.Json.JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower,
            DictionaryKeyPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower,
        };
        var responseBody = System.Text.Json.JsonSerializer.Serialize(response, jsonOptions);
        var requestHash = OrderTransitionCanonicalizer.ComputeSha256(
            command,
            OrderStatus.Cancelled,
            NormalizedTransitionMetadata.Empty);

        if (eventVersion is not null)
        {
            await scenario.ExecuteAdminAsync(
                """
                INSERT INTO orders.order_events(
                  id,order_id,owner_org_id,aggregate_version,event_type,payload,actor_id,occurred_at)
                VALUES (
                  gen_random_uuid(),@order,@org,@version,'ORDER_STATUS_CHANGED',
                  jsonb_build_object('previous_status',@previous,'new_status',@new),
                  @actor,clock_timestamp());
                """,
                SyntheticOrderScenario.P("order", scenario.OrderId),
                SyntheticOrderScenario.P("org", scenario.OrganizationId),
                SyntheticOrderScenario.P("version", eventVersion.Value),
                SyntheticOrderScenario.P("previous", previousStatus),
                SyntheticOrderScenario.P("new", newStatus),
                SyntheticOrderScenario.P("actor", scenario.UserId));
        }

        await scenario.ExecuteAdminAsync(
            """
            INSERT INTO platform.idempotency_keys(
              owner_org_id,scope,idempotency_key,request_hash,response_status,
              response_body,resource_id,created_at,expires_at)
            VALUES (
              @org,'ORD-002:TRANSITION_ORDER',@key,@hash,200,@body::jsonb,
              @resource,clock_timestamp(),clock_timestamp()+interval '1 hour');
            """,
            SyntheticOrderScenario.P("org", scenario.OrganizationId),
            SyntheticOrderScenario.P("key", command.IdempotencyKey),
            SyntheticOrderScenario.P("hash", requestHash),
            SyntheticOrderScenario.P("body", responseBody),
            SyntheticOrderScenario.P(
                "resource",
                resourceMatches ? scenario.OrderId : Guid.NewGuid()));
    }

    private static async Task InsertProofAsync(SyntheticOrderScenario scenario, string proofType)
    {
        var uploadId = Guid.NewGuid();
        await scenario.ExecuteAdminAsync(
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
              gen_random_uuid(),@order,@org,@upload,@proof_type,@object_key,
              decode(repeat('02',32),'hex'),'image/jpeg',100,clock_timestamp(),@user);
            """,
            SyntheticOrderScenario.P("upload", uploadId),
            SyntheticOrderScenario.P("order", scenario.OrderId),
            SyntheticOrderScenario.P("org", scenario.OrganizationId),
            SyntheticOrderScenario.P("user", scenario.UserId),
            SyntheticOrderScenario.P("quarantine", $"quarantine/{uploadId:N}"),
            SyntheticOrderScenario.P("proof_type", proofType),
            SyntheticOrderScenario.P("object_key", $"proofs/{uploadId:N}"));
    }

    /// <summary>
    /// INC-001 makes reason, explicit next action, SLA timestamp and evidence mandatory, so a
    /// synthetic incident is inserted together with a proof of the same order. The incident and
    /// its evidence share one statement because the evidence requirement is deferred to commit.
    /// </summary>
    private static async Task<Guid> InsertIncidentAsync(
        SyntheticOrderScenario scenario,
        bool custodyAcquired)
    {
        var incidentId = Guid.NewGuid();
        var uploadId = Guid.NewGuid();
        var proofId = Guid.NewGuid();
        await scenario.ExecuteAdminAsync(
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
              decode(repeat('03',32),'hex'),'image/jpeg',100,clock_timestamp(),@user);
            INSERT INTO incidents.incidents(
              id,order_id,owner_org_id,incident_type,severity,status,custody_acquired,
              reason_code,next_action,occurred_at,sla_due_at,created_by)
            VALUES (
              @incident,@order,@org,'SYNTHETIC','LOW','OPEN',@custody,
              'RECIPIENT_ABSENT',@next_action,clock_timestamp(),clock_timestamp()+interval '72 hours',@user);
            INSERT INTO incidents.incident_evidence(
              id,incident_id,order_id,owner_org_id,proof_id,created_by)
            VALUES (gen_random_uuid(),@incident,@order,@org,@proof,@user);
            """,
            SyntheticOrderScenario.P("incident", incidentId),
            SyntheticOrderScenario.P("upload", uploadId),
            SyntheticOrderScenario.P("proof", proofId),
            SyntheticOrderScenario.P("quarantine", $"quarantine/{uploadId:N}"),
            SyntheticOrderScenario.P("object_key", $"proofs/{uploadId:N}"),
            SyntheticOrderScenario.P("order", scenario.OrderId),
            SyntheticOrderScenario.P("org", scenario.OrganizationId),
            SyntheticOrderScenario.P("custody", custodyAcquired),
            SyntheticOrderScenario.P("next_action", custodyAcquired ? "RETURNING" : "RESCHEDULED"),
            SyntheticOrderScenario.P("user", scenario.UserId));
        return incidentId;
    }

    private static async Task InsertCodAsync(
        SyntheticOrderScenario scenario,
        string status,
        long amount)
    {
        await scenario.ExecuteAdminAsync(
            """
            INSERT INTO finance.cod_transactions(
              id,order_id,owner_org_id,amount_cents,status,recorded_at)
            VALUES (gen_random_uuid(),@order,@org,@amount,@status,clock_timestamp());
            """,
            SyntheticOrderScenario.P("order", scenario.OrderId),
            SyntheticOrderScenario.P("org", scenario.OrganizationId),
            SyntheticOrderScenario.P("amount", amount),
            SyntheticOrderScenario.P("status", status));
    }

    private async Task AssertNoTransitionArtifactsAsync(
        SyntheticOrderScenario scenario,
        OrderStatus expectedStatus)
    {
        await using var verify = fixture.AdminDataSource.CreateCommand(
            """
            SELECT status,version,
              (SELECT count(*) FROM orders.order_events WHERE order_id=@order),
              (SELECT count(*) FROM platform.outbox_events WHERE aggregate_id=@order),
              (SELECT count(*) FROM platform.audit_logs
                WHERE entity_id=@order AND action='ORDER_STATUS_CHANGED'),
              (SELECT count(*) FROM platform.idempotency_keys
                WHERE owner_org_id=@org AND scope='ORD-002:TRANSITION_ORDER'),
              (SELECT count(*) FROM orders.order_transition_reasons WHERE order_id=@order)
            FROM orders.orders WHERE id=@order;
            """);
        verify.Parameters.AddWithValue("order", scenario.OrderId);
        verify.Parameters.AddWithValue("org", scenario.OrganizationId);
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(expectedStatus.ToContractValue(), reader.GetString(0));
        Assert.Equal(1, reader.GetInt32(1));
        for (var ordinal = 2; ordinal <= 6; ordinal++)
        {
            Assert.Equal(0L, reader.GetInt64(ordinal));
        }
    }

    private async Task AssertArtifactCountsAsync(
        SyntheticOrderScenario scenario,
        long events,
        long outbox,
        long audit,
        long idempotency,
        long? reasons = null)
    {
        await using var verify = fixture.AdminDataSource.CreateCommand(
            """
            SELECT
              (SELECT count(*) FROM orders.order_events WHERE order_id=@order),
              (SELECT count(*) FROM platform.outbox_events WHERE aggregate_id=@order),
              (SELECT count(*) FROM platform.audit_logs
                WHERE entity_id=@order AND action='ORDER_STATUS_CHANGED'),
              (SELECT count(*) FROM platform.idempotency_keys
                WHERE owner_org_id=@org AND scope='ORD-002:TRANSITION_ORDER' AND response_status=200),
              (SELECT count(*) FROM orders.order_transition_reasons WHERE order_id=@order);
            """);
        verify.Parameters.AddWithValue("order", scenario.OrderId);
        verify.Parameters.AddWithValue("org", scenario.OrganizationId);
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(events, reader.GetInt64(0));
        Assert.Equal(outbox, reader.GetInt64(1));
        Assert.Equal(audit, reader.GetInt64(2));
        Assert.Equal(idempotency, reader.GetInt64(3));
        // ORDER-TRANSITION-REASON-ERASABLE-2026-12-26: the scenario user is a DISPATCHER, so by default every
        // committed status change of this suite holds exactly one protected reason row.
        Assert.Equal(reasons ?? audit, reader.GetInt64(4));
    }

    private async Task<long> RecipientNoticeRequestCountAsync(SyntheticOrderScenario scenario)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            "SELECT count(*) FROM platform.outbox_events WHERE aggregate_id=@order AND topic='orders.recipient-notice-requested'");
        command.Parameters.AddWithValue("order", scenario.OrderId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<DateTimeOffset?> FinalizedAtAsync(SyntheticOrderScenario scenario)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            "SELECT finalized_at FROM orders.orders WHERE id=@order");
        command.Parameters.AddWithValue("order", scenario.OrderId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return reader.IsDBNull(0) ? null : reader.GetFieldValue<DateTimeOffset>(0);
    }

    private async Task<int> CurrentVersionAsync(SyntheticOrderScenario scenario)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            "SELECT version FROM orders.orders WHERE id=@order");
        command.Parameters.AddWithValue("order", scenario.OrderId);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<bool> TryTransitionAsync(
        IOrderTransitionService service,
        TransitionOrderCommand command)
    {
        try
        {
            await service.TransitionAsync(command, CancellationToken.None);
            return true;
        }
        catch (OrderTransitionConflictException)
        {
            return false;
        }
    }

    private static IEnumerable<(OrderStatus Source, OrderStatus Target)> ExpectedEdges() =>
        OrderTransitionMatrix.AllowedTransitions
            .OrderBy(pair => pair.Key)
            .SelectMany(pair => pair.Value.Order().Select(target => (pair.Key, target)));

    private static string Key() => $"ord002-pg-{Guid.NewGuid():N}";

    private sealed class TransitionScope(
        OrdersDbContext context,
        IOrderTransitionService service) : IAsyncDisposable
    {
        internal IOrderTransitionService Service { get; } = service;
        public ValueTask DisposeAsync() => context.DisposeAsync();
    }

    private sealed class ThrowAtTransitionStage(OrderTransitionStage target)
        : IOrderTransitionFailureInjector
    {
        public Task OnStageAsync(
            OrderTransitionStage stage,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stage == target)
            {
                throw new InjectedTransitionFailure(stage);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class InjectedTransitionFailure(OrderTransitionStage stage)
        : Exception($"Injected transition failure at {stage}.");

    private sealed class FixedClock(DateTimeOffset utcNow) : IClock
    {
        public DateTimeOffset UtcNow { get; } = utcNow;
    }
}
