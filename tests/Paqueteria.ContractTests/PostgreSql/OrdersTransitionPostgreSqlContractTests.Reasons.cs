using System.Collections.Concurrent;
using Orders.Application.Orders;
using Orders.Domain;
using Orders.Infrastructure.Orders;
using Paqueteria.ContractTests.PostgreSql.Fixtures;
using Paqueteria.Infrastructure.Security.Pii;

namespace Paqueteria.ContractTests.PostgreSql;

/// <summary>
/// ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 (AI-08 OPS-006 part G; ADR-OPS-006; AI-04
/// <c>order_state_machine.driver_reason_codes</c>) on real PostgreSQL as <c>paqueteria_app</c>. A DRIVER sends only the
/// fixed code of its edge, which stays in the event and audit payloads and is never protected, so Key Vault being down
/// changes nothing for it; any other value is the coded 409 INVALID_REQUEST with nothing written. Every other user's
/// reason is protected between a first pass that writes nothing and a writing pass that repeats every check and writes
/// the change with exactly one protected row bound to the owner and the event, and no reason in any payload. Key Vault
/// down is the real Azure protector over an unavailable envelope.
/// </summary>
public sealed partial class OrdersTransitionPostgreSqlContractTests
{
    private const string Sentinel = "Motivo centinela 0451 de Persona Sintetica";

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Every_driver_edge_with_its_code_commits_without_protection_or_a_row_while_key_vault_is_down()
    {
        foreach (var ((source, target), code) in OrderTransitionDriverReasonCodes.Codes.OrderBy(pair => pair.Key))
        {
            await using var scenario = new SyntheticOrderScenario(fixture);
            await scenario.InitializeAsync(source.ToContractValue());
            var failedAttemptIncident = source == OrderStatus.FailedAttempt
                ? await InsertIncidentAsync(scenario, custodyAcquired: target == OrderStatus.Returning)
                : (Guid?)null;
            var version = await OrderStatusHistory.SeedCanonicalAsync(
                scenario,
                source.ToContractValue(),
                failedAttemptIncident);
            // The DRIVER holds the order's one ACTIVE assignment (for the redelivery it is also the guard's).
            var metadata = source == OrderStatus.FailedAttempt && target == OrderStatus.Delivering
                ? null
                : await PrepareGuardFixturesAsync(scenario, source, target);
            await InsertAssignmentAsync(scenario, scenario.UserId);
            await SetScenarioRoleAsync(scenario, "DRIVER");
            var protector = RecordingReasonProtector.KeyVaultDown();
            await using var scope = CreateScope(reasonProtector: protector);

            var result = await scope.Service.TransitionAsync(
                Command(scenario, target, version, Key(), metadata, code) with { MfaSatisfied = false },
                CancellationToken.None);

            Assert.Equal(target.ToContractValue(), result.Status);
            Assert.Equal(version + 1, result.Version);
            Assert.Equal(0, protector.Calls);
            Assert.Equal(0L, await ReasonRowCountAsync(scenario));
            await using var verify = fixture.AdminDataSource.CreateCommand(
                """
                SELECT
                  (SELECT payload->>'reason_redacted' FROM orders.order_events
                    WHERE order_id=@order AND aggregate_version=@version AND event_type='ORDER_STATUS_CHANGED'),
                  (SELECT string_agg(payload_redacted->>'reason_redacted', ',') FROM platform.audit_logs
                    WHERE entity_id=@order AND action='ORDER_STATUS_CHANGED' AND actor_id=@actor
                      AND payload_redacted->>'new_status'=@target);
                """);
            verify.Parameters.AddWithValue("order", scenario.OrderId);
            verify.Parameters.AddWithValue("version", version + 1);
            verify.Parameters.AddWithValue("actor", scenario.UserId);
            verify.Parameters.AddWithValue("target", target.ToContractValue());
            await using var reader = await verify.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(code, reader.GetString(0));
            Assert.Equal(code, reader.GetString(1));
        }
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task A_driver_sending_another_code_free_text_or_the_cash_code_gets_INVALID_REQUEST_with_nothing_written()
    {
        await using var scenario = new SyntheticOrderScenario(fixture);
        await scenario.InitializeAsync(OrderStatus.Assigned.ToContractValue());
        await InsertAssignmentAsync(scenario, scenario.UserId);
        await SetScenarioRoleAsync(scenario, "DRIVER");
        var protector = RecordingReasonProtector.KeyVaultDown();
        await using var scope = CreateScope(reasonProtector: protector);
        var key = Key();

        foreach (var reason in new[]
                 {
                     "DRIVER_DELIVERY_CONFIRMED",
                     "DRIVER_RETURN_STARTED",
                     "DRIVER_COD_COLLECTED",
                     "driver_check_in",
                     "DRIVER_CHECK_IN ",
                     Sentinel,
                 })
        {
            var conflict = await AssertRejectionCodeAsync(
                scope,
                Command(scenario, OrderStatus.AtPickup, 1, key, reason: reason) with { MfaSatisfied = false },
                OrderTransitionRejectionCodes.InvalidRequest);
            Assert.Equal(OrderTransitionConflictCode.InvalidRequest, conflict.Code);
            Assert.Null(conflict.GuardCode);
            Assert.DoesNotContain(reason.Trim(), conflict.ToString(), StringComparison.Ordinal);
            await AssertNoTransitionArtifactsAsync(scenario, OrderStatus.Assigned);
        }

        // Nothing was reserved: the same key commits once the DRIVER sends the code of the edge.
        var result = await scope.Service.TransitionAsync(
            Command(scenario, OrderStatus.AtPickup, 1, key, reason: "DRIVER_CHECK_IN") with { MfaSatisfied = false },
            CancellationToken.None);
        Assert.Equal("AT_PICKUP", result.Status);
        Assert.Equal(0, protector.Calls);
        await AssertArtifactCountsAsync(scenario, 1, 2, 1, 1, reasons: 0);
        await AssertReasonNowhereAsync(scenario, Sentinel);
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task A_refusal_found_by_the_first_pass_keeps_its_answer_without_a_protector_call()
    {
        var protector = RecordingReasonProtector.KeyVaultDown();
        await using (var ready = new SyntheticOrderScenario(fixture))
        {
            await ready.InitializeAsync(OrderStatus.ReadyForPickup.ToContractValue());
            await using var scope = CreateScope(reasonProtector: protector);
            await AssertRejectionCodeAsync(
                scope, Command(ready, OrderStatus.Assigned, 1, Key(), reason: Sentinel), "VALID_ASSIGNMENT_REQUIRED");
            await AssertNoTransitionArtifactsAsync(ready, OrderStatus.ReadyForPickup);
        }

        await using (var draft = new SyntheticOrderScenario(fixture))
        {
            await draft.InitializeAsync();
            await using var scope = CreateScope(reasonProtector: protector);
            await AssertRejectionCodeAsync(scope, Command(draft, OrderStatus.Cancelled, 2, Key(), reason: Sentinel), "VERSION_CONFLICT");
            await AssertRejectionCodeAsync(scope, Command(draft, OrderStatus.Delivered, 1, Key(), reason: Sentinel), "TRANSITION_NOT_ALLOWED");
            await PrepareConfirmationAsync(draft);
            await AssertRejectionCodeAsync(
                scope, Command(draft, OrderStatus.Confirmed, 1, Key(), "{}", Sentinel), "RESTRICTED_GOODS_ACK_REQUIRED");
            await SetScenarioRoleAsync(draft, "VIEWER");
            await Assert.ThrowsAsync<OrderTransitionForbiddenException>(() =>
                scope.Service.TransitionAsync(Command(draft, OrderStatus.Cancelled, 1, Key(), reason: Sentinel), CancellationToken.None));
            await AssertNoTransitionArtifactsAsync(draft, OrderStatus.Draft);
        }

        Assert.Equal(0, protector.Calls);
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task A_replay_committed_before_entry_and_a_key_reserved_before_the_change_make_no_protector_call()
    {
        await using (var scenario = new SyntheticOrderScenario(fixture))
        {
            await scenario.InitializeAsync();
            var command = Command(scenario, OrderStatus.Cancelled, 1, Key(), reason: Sentinel);
            var writer = new RecordingReasonProtector();
            OrderResult stored;
            await using (var scope = CreateScope(reasonProtector: writer))
            {
                stored = await scope.Service.TransitionAsync(command, CancellationToken.None);
            }

            Assert.Equal(1, writer.Calls);
            var down = RecordingReasonProtector.KeyVaultDown();
            await using var replayScope = CreateScope(reasonProtector: down);
            Assert.Equal(stored, await replayScope.Service.TransitionAsync(command, CancellationToken.None));
            var conflict = await Assert.ThrowsAsync<OrderTransitionConflictException>(() =>
                replayScope.Service.TransitionAsync(command with { Reason = "otro motivo" }, CancellationToken.None));
            Assert.Equal(OrderTransitionConflictCode.IdempotencyConflict, conflict.Code);
            Assert.Equal(0, down.Calls);
            await AssertArtifactCountsAsync(scenario, 1, 2, 1, 1);
        }

        // A key completed before this change (its reason was redacted into the event, with no row) replays as stored.
        await using (var legacy = new SyntheticOrderScenario(fixture))
        {
            await legacy.InitializeAsync();
            var command = Command(legacy, OrderStatus.Cancelled, 1, Key(), reason: Sentinel);
            await InsertCompletedReplayFixtureAsync(legacy, command, 2, "DRAFT", "CANCELLED", resourceMatches: true);
            var down = RecordingReasonProtector.KeyVaultDown();
            await using var scope = CreateScope(reasonProtector: down);
            var replayed = await scope.Service.TransitionAsync(command, CancellationToken.None);
            Assert.Equal("CANCELLED", replayed.Status);
            Assert.Equal(2, replayed.Version);
            Assert.Equal(0, down.Calls);
            await AssertArtifactCountsAsync(legacy, 1, 0, 0, 1, reasons: 0);
        }
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Concurrent_requests_with_one_key_write_once_with_the_same_or_a_different_body()
    {
        foreach (var sameBody in new[] { true, false })
        {
            await using var scenario = new SyntheticOrderScenario(fixture);
            await scenario.InitializeAsync();
            // Both requests pass the first pass and are protecting at the same time before either writes.
            var rendezvous = new Rendezvous(2);
            var protector = new RecordingReasonProtector(async (binding, reason, cancellationToken) =>
            {
                await rendezvous.ArriveAsync();
                return await Mock(binding, reason, cancellationToken);
            });
            await using var first = CreateScope(reasonProtector: protector);
            await using var second = CreateScope(reasonProtector: protector);
            var key = Key();
            var a = Command(scenario, OrderStatus.Cancelled, 1, key, reason: "Cancelada por la tienda sintetica A");
            var b = sameBody ? a : a with { Reason = "Cancelada por la tienda sintetica B" };

            var outcomes = await Task.WhenAll(OutcomeAsync(first, a), OutcomeAsync(second, b));

            Assert.Equal(2, protector.Calls);
            var winners = outcomes.Where(outcome => outcome.Result is not null).ToArray();
            if (sameBody)
            {
                Assert.Equal(2, winners.Length);
                Assert.Equal(winners[0].Result, winners[1].Result);
            }
            else
            {
                Assert.Single(winners);
                var loser = Assert.Single(outcomes, outcome => outcome.Conflict is not null);
                Assert.Equal(OrderTransitionConflictCode.IdempotencyConflict, loser.Conflict!.Code);
            }

            // One change, one row, sealed for the committed event with the winner's reason; the other ciphertext was
            // dropped.
            await AssertArtifactCountsAsync(scenario, 1, 2, 1, 1);
            var row = Assert.Single(await ReasonRowsAsync(scenario));
            var winnerReason = winners[0].Command.Reason!;
            Assert.Equal(ExpectedCiphertext(scenario, row.EventId, winnerReason), row.Ciphertext);
            Assert.Contains(protector.Bindings, binding => binding.OrderEventId == row.EventId);
        }
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task The_order_changing_during_protection_discards_the_ciphertext_and_writes_nothing_extra()
    {
        await using var scenario = new SyntheticOrderScenario(fixture);
        await scenario.InitializeAsync();
        var other = Command(scenario, OrderStatus.Cancelled, 1, Key(), reason: "Cancelada por otra persona sintetica");
        var protector = new RecordingReasonProtector(async (binding, reason, cancellationToken) =>
        {
            // Another dispatcher commits a change of the same order while this reason is being protected.
            await using var concurrent = CreateScope();
            await concurrent.Service.TransitionAsync(other, cancellationToken);
            return await Mock(binding, reason, cancellationToken);
        });
        await using var scope = CreateScope(reasonProtector: protector);

        await AssertRejectionCodeAsync(
            scope, Command(scenario, OrderStatus.Cancelled, 1, Key(), reason: Sentinel), "VERSION_CONFLICT");

        Assert.Equal(1, protector.Calls);
        await AssertArtifactCountsAsync(scenario, 1, 2, 1, 1);
        var row = Assert.Single(await ReasonRowsAsync(scenario));
        Assert.Equal(ExpectedCiphertext(scenario, row.EventId, other.Reason!), row.Ciphertext);
        Assert.NotEqual(Assert.Single(protector.Bindings).OrderEventId, row.EventId);
        await AssertReasonNowhereAsync(scenario, Sentinel);
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task The_caller_losing_its_role_during_protection_gets_the_writing_pass_answer_with_nothing_written()
    {
        await using var scenario = new SyntheticOrderScenario(fixture);
        await scenario.InitializeAsync();
        var protector = new RecordingReasonProtector(async (binding, reason, cancellationToken) =>
        {
            await SetScenarioRoleAsync(scenario, "VIEWER");
            return await Mock(binding, reason, cancellationToken);
        });
        await using var scope = CreateScope(reasonProtector: protector);

        await Assert.ThrowsAsync<OrderTransitionForbiddenException>(() =>
            scope.Service.TransitionAsync(Command(scenario, OrderStatus.Cancelled, 1, Key(), reason: Sentinel), CancellationToken.None));

        Assert.Equal(1, protector.Calls);
        await AssertNoTransitionArtifactsAsync(scenario, OrderStatus.Draft);
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task A_caller_who_becomes_a_driver_during_protection_is_judged_by_the_code_rule()
    {
        // Free text: the writing pass sees a DRIVER and refuses it; the ciphertext is dropped.
        await using (var freeText = new SyntheticOrderScenario(fixture))
        {
            await freeText.InitializeAsync(OrderStatus.Assigned.ToContractValue());
            await InsertAssignmentAsync(freeText, freeText.UserId);
            var protector = BecomesDriver(freeText);
            await using var scope = CreateScope(reasonProtector: protector);
            await AssertRejectionCodeAsync(
                scope,
                Command(freeText, OrderStatus.AtPickup, 1, Key(), reason: Sentinel),
                OrderTransitionRejectionCodes.InvalidRequest);
            Assert.Equal(1, protector.Calls);
            await AssertNoTransitionArtifactsAsync(freeText, OrderStatus.Assigned);
        }

        // The code of the edge: the change commits as the DRIVER's, with the code in the event and no row.
        await using var code = new SyntheticOrderScenario(fixture);
        await code.InitializeAsync(OrderStatus.Assigned.ToContractValue());
        await InsertAssignmentAsync(code, code.UserId);
        var codeProtector = BecomesDriver(code);
        await using var codeScope = CreateScope(reasonProtector: codeProtector);
        var result = await codeScope.Service.TransitionAsync(
            Command(code, OrderStatus.AtPickup, 1, Key(), reason: "DRIVER_CHECK_IN"),
            CancellationToken.None);
        Assert.Equal("AT_PICKUP", result.Status);
        Assert.Equal(1, codeProtector.Calls);
        await AssertArtifactCountsAsync(code, 1, 2, 1, 1, reasons: 0);

        RecordingReasonProtector BecomesDriver(SyntheticOrderScenario scenario) =>
            new(async (binding, reason, cancellationToken) =>
            {
                await SetScenarioRoleAsync(scenario, "DRIVER");
                return await Mock(binding, reason, cancellationToken);
            });
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task A_driver_who_stops_being_one_between_the_passes_gets_the_uncoded_conflict_with_nothing_written()
    {
        await using var scenario = new SyntheticOrderScenario(fixture);
        await scenario.InitializeAsync(OrderStatus.Assigned.ToContractValue());
        await InsertAssignmentAsync(scenario, scenario.UserId);
        await SetScenarioRoleAsync(scenario, "DRIVER");
        var protector = RecordingReasonProtector.KeyVaultDown();
        // The first pass judged a DRIVER code (nothing to protect); the writing pass reads a DISPATCHER, whose reason
        // would need the protected row the first pass never produced.
        await using var scope = CreateScope(
            failureInjector: new CallbackAtStage(
                OrderTransitionStage.OrderLocked,
                () => SetScenarioRoleAsync(scenario, "DISPATCHER")),
            reasonProtector: protector);

        var conflict = await Assert.ThrowsAsync<OrderTransitionConflictException>(() =>
            scope.Service.TransitionAsync(
                Command(scenario, OrderStatus.AtPickup, 1, Key(), reason: "DRIVER_CHECK_IN"),
                CancellationToken.None));

        Assert.Equal(OrderTransitionConflictCode.ConcurrencyConflict, conflict.Code);
        Assert.Null(conflict.RejectionCode);
        Assert.Equal(0, protector.Calls);
        await AssertNoTransitionArtifactsAsync(scenario, OrderStatus.Assigned);
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task A_reason_sealed_for_another_event_or_owner_is_refused_with_nothing_written()
    {
        foreach (var rebind in new Func<OrderTransitionReasonBinding, OrderTransitionReasonBinding>[]
                 {
                     binding => binding with { OrderEventId = Guid.NewGuid() },
                     binding => binding with { OwnerOrganizationId = Guid.NewGuid() },
                 })
        {
            await using var scenario = new SyntheticOrderScenario(fixture);
            await scenario.InitializeAsync();
            var protector = new RecordingReasonProtector((binding, reason, cancellationToken) =>
            {
                var other = rebind(binding);
                return Task.FromResult(new ProtectedOrderTransitionReason(
                    other,
                    DeterministicMockOrderTransitionReasonProtector.Protect(other, reason, DeterministicMockOrderTransitionReasonProtector.DefaultKeyVersion),
                    DeterministicMockOrderTransitionReasonProtector.DefaultKeyVersion));
            });
            await using var scope = CreateScope(reasonProtector: protector);

            var conflict = await Assert.ThrowsAsync<OrderTransitionConflictException>(() =>
                scope.Service.TransitionAsync(Command(scenario, OrderStatus.Cancelled, 1, Key(), reason: Sentinel), CancellationToken.None));

            Assert.Equal(OrderTransitionConflictCode.ConcurrencyConflict, conflict.Code);
            Assert.Null(conflict.RejectionCode);
            await AssertNoTransitionArtifactsAsync(scenario, OrderStatus.Draft);
        }
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task A_reason_row_the_database_refuses_rolls_the_whole_change_back()
    {
        foreach (var (ciphertext, keyVersion) in new[]
                 {
                     (new byte[8], DeterministicMockOrderTransitionReasonProtector.DefaultKeyVersion),
                     (new byte[32], "ord002 v1"),
                 })
        {
            await using var scenario = new SyntheticOrderScenario(fixture);
            await scenario.InitializeAsync();
            var protector = new RecordingReasonProtector((binding, _, _) =>
                Task.FromResult(new ProtectedOrderTransitionReason(binding, ciphertext, keyVersion)));
            await using var scope = CreateScope(reasonProtector: protector);

            var failure = await Assert.ThrowsAsync<OrderTransitionInfrastructureException>(() =>
                scope.Service.TransitionAsync(Command(scenario, OrderStatus.Cancelled, 1, Key(), reason: Sentinel), CancellationToken.None));

            Assert.DoesNotContain(Sentinel, failure.ToString(), StringComparison.Ordinal);
            await AssertNoTransitionArtifactsAsync(scenario, OrderStatus.Draft);
        }
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task Key_vault_down_answers_unavailable_with_nothing_written_and_a_same_key_retry_commits_then_replays()
    {
        await using var scenario = new SyntheticOrderScenario(fixture);
        await scenario.InitializeAsync();
        var command = Command(scenario, OrderStatus.Cancelled, 1, Key(), reason: Sentinel);
        var down = RecordingReasonProtector.KeyVaultDown();
        await using (var scope = CreateScope(reasonProtector: down))
        {
            var failure = await Assert.ThrowsAsync<OrderTransitionInfrastructureException>(() =>
                scope.Service.TransitionAsync(command, CancellationToken.None));
            Assert.IsType<OrderTransitionReasonProtectionUnavailableException>(failure.InnerException);
            Assert.DoesNotContain(Sentinel, failure.ToString(), StringComparison.Ordinal);
        }

        Assert.Equal(1, down.Calls);
        await AssertNoTransitionArtifactsAsync(scenario, OrderStatus.Draft);

        var available = new RecordingReasonProtector();
        OrderResult committed;
        await using (var scope = CreateScope(reasonProtector: available))
        {
            committed = await scope.Service.TransitionAsync(command, CancellationToken.None);
        }

        Assert.Equal("CANCELLED", committed.Status);
        Assert.Equal(1, available.Calls);
        await AssertArtifactCountsAsync(scenario, 1, 2, 1, 1);
        var row = Assert.Single(await ReasonRowsAsync(scenario));
        Assert.Equal(ExpectedCiphertext(scenario, row.EventId, Sentinel), row.Ciphertext);
        Assert.Equal(DeterministicMockOrderTransitionReasonProtector.DefaultKeyVersion, row.KeyVersion);

        var stillDown = RecordingReasonProtector.KeyVaultDown();
        await using (var scope = CreateScope(reasonProtector: stillDown))
        {
            Assert.Equal(committed, await scope.Service.TransitionAsync(command, CancellationToken.None));
        }

        Assert.Equal(0, stillDown.Calls);
        await AssertArtifactCountsAsync(scenario, 1, 2, 1, 1);
        await AssertReasonNowhereAsync(scenario, Sentinel);
        Assert.DoesNotContain(Sentinel, committed.ToString(), StringComparison.Ordinal);
    }

    [PostgreSqlContractFact]
    [Trait("Category", "PostgreSqlContract")]
    public async Task A_platform_admin_with_MFA_and_the_wizard_confirmation_write_one_protected_row()
    {
        await using var scenario = new SyntheticOrderScenario(fixture);
        await scenario.InitializeAsync();
        await PrepareConfirmationAsync(scenario);
        await SetScenarioRoleAsync(scenario, "PLATFORM_ADMIN");
        var protector = new RecordingReasonProtector();
        await using var scope = CreateScope(reasonProtector: protector);

        var result = await scope.Service.TransitionAsync(
            Command(
                scenario,
                OrderStatus.Confirmed,
                1,
                Key(),
                """{"restricted_goods_acknowledged":true}""",
                "Confirmada al crear la orden"),
            CancellationToken.None);

        Assert.Equal("CONFIRMED", result.Status);
        var binding = Assert.Single(protector.Bindings);
        var row = Assert.Single(await ReasonRowsAsync(scenario));
        Assert.Equal(new OrderTransitionReasonBinding(scenario.OrganizationId, row.EventId), binding);
        Assert.Equal(ExpectedCiphertext(scenario, row.EventId, "Confirmada al crear la orden"), row.Ciphertext);
        await AssertReasonNowhereAsync(scenario, "Confirmada al crear la orden");
    }

    private async Task<(OrderResult? Result, OrderTransitionConflictException? Conflict, TransitionOrderCommand Command)> OutcomeAsync(
        TransitionScope scope,
        TransitionOrderCommand command)
    {
        try
        {
            return (await scope.Service.TransitionAsync(command, CancellationToken.None), null, command);
        }
        catch (OrderTransitionConflictException conflict)
        {
            return (null, conflict, command);
        }
    }

    private static Task<ProtectedOrderTransitionReason> Mock(
        OrderTransitionReasonBinding binding,
        string reason,
        CancellationToken cancellationToken) =>
        new DeterministicMockOrderTransitionReasonProtector().ProtectAsync(binding, reason, cancellationToken);

    private static byte[] ExpectedCiphertext(SyntheticOrderScenario scenario, Guid eventId, string reason) =>
        DeterministicMockOrderTransitionReasonProtector.Protect(
            new OrderTransitionReasonBinding(scenario.OrganizationId, eventId),
            reason,
            DeterministicMockOrderTransitionReasonProtector.DefaultKeyVersion);

    private static Task SetScenarioRoleAsync(SyntheticOrderScenario scenario, string role) =>
        scenario.ExecuteAdminAsync(
            """
            UPDATE organizations.organization_memberships
            SET role=@role
            WHERE user_id=@user AND organization_id=@org;
            """,
            SyntheticOrderScenario.P("role", role),
            SyntheticOrderScenario.P("user", scenario.UserId),
            SyntheticOrderScenario.P("org", scenario.OrganizationId));

    private async Task<long> ReasonRowCountAsync(SyntheticOrderScenario scenario)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            "SELECT count(*) FROM orders.order_transition_reasons WHERE order_id=@order");
        command.Parameters.AddWithValue("order", scenario.OrderId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Every reason row of the order, each checked against the event, order and owner it names.</summary>
    private async Task<(Guid EventId, byte[] Ciphertext, string KeyVersion)[]> ReasonRowsAsync(SyntheticOrderScenario scenario)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            """
            SELECT r.order_event_id,r.reason_ciphertext,r.pii_key_version
            FROM orders.order_transition_reasons r
            JOIN orders.order_events e ON e.id=r.order_event_id AND e.order_id=r.order_id AND e.owner_org_id=r.owner_org_id
            WHERE r.order_id=@order AND r.owner_org_id=@org AND e.event_type='ORDER_STATUS_CHANGED'
              AND NOT (e.payload ? 'reason_redacted')
            ORDER BY e.aggregate_version;
            """);
        command.Parameters.AddWithValue("order", scenario.OrderId);
        command.Parameters.AddWithValue("org", scenario.OrganizationId);
        var rows = new List<(Guid, byte[], string)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetGuid(0), reader.GetFieldValue<byte[]>(1), reader.GetString(2)));
        }

        Assert.Equal(rows.Count, await ReasonRowCountAsync(scenario));
        return [.. rows];
    }

    /// <summary>The reason is in no event, outbox, audit or stored response of the tenant, in clear or redacted.</summary>
    private async Task AssertReasonNowhereAsync(SyntheticOrderScenario scenario, string reason)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            """
            SELECT concat_ws(E'\n',
              (SELECT string_agg(payload::text, E'\n') FROM orders.order_events WHERE owner_org_id=@org),
              (SELECT string_agg(payload::text, E'\n') FROM platform.outbox_events WHERE owner_org_id=@org),
              (SELECT string_agg(payload_redacted::text, E'\n') FROM platform.audit_logs WHERE org_id=@org),
              (SELECT string_agg(response_body::text, E'\n') FROM platform.idempotency_keys WHERE owner_org_id=@org));
            """);
        command.Parameters.AddWithValue("org", scenario.OrganizationId);
        var exposed = (string)(await command.ExecuteScalarAsync())!;
        Assert.DoesNotContain(reason, exposed, StringComparison.OrdinalIgnoreCase);
        // Not even part of the sentinel survives (a partially redacted copy would still carry this word).
        Assert.DoesNotContain("centinela", exposed, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Counts every protection request; protects with the synthetic transform unless told otherwise.</summary>
    private sealed class RecordingReasonProtector(
        Func<OrderTransitionReasonBinding, string, CancellationToken, Task<ProtectedOrderTransitionReason>>? protect = null)
        : IOrderTransitionReasonProtector
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public ConcurrentQueue<OrderTransitionReasonBinding> Bindings { get; } = new();

        /// <summary>The production Azure Key Vault protector over an envelope whose key cannot be reached.</summary>
        public static RecordingReasonProtector KeyVaultDown()
        {
            var keyVault = new AzureKeyVaultOrderTransitionReasonProtector(new UnavailablePiiEnvelope());
            return new RecordingReasonProtector(keyVault.ProtectAsync);
        }

        public Task<ProtectedOrderTransitionReason> ProtectAsync(
            OrderTransitionReasonBinding binding,
            string reason,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            Bindings.Enqueue(binding);
            return (protect ?? Mock)(binding, reason, cancellationToken);
        }
    }

    private sealed class UnavailablePiiEnvelope : IPiiEnvelopeProtector
    {
        public Task<PiiProtectedBatch> ProtectAsync(
            PiiBinding binding,
            IReadOnlyList<PiiPlaintext> values,
            CancellationToken cancellationToken) =>
            Task.FromException<PiiProtectedBatch>(new PiiProtectionUnavailableException());

        public Task<string> UnprotectAsync(
            PiiBinding binding,
            string purpose,
            byte[] ciphertext,
            string keyVersion,
            CancellationToken cancellationToken) =>
            Task.FromException<string>(new PiiProtectionUnavailableException());
    }

    /// <summary>Releases every party once all of them arrived, or fails after 30 seconds.</summary>
    private sealed class Rendezvous(int parties)
    {
        private readonly TaskCompletionSource all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrived;

        public async Task ArriveAsync()
        {
            if (Interlocked.Increment(ref arrived) == parties)
            {
                all.TrySetResult();
            }

            await all.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    /// <summary>Runs a callback once, when the writing pass reaches <paramref name="target"/>.</summary>
    private sealed class CallbackAtStage(OrderTransitionStage target, Func<Task> callback)
        : IOrderTransitionFailureInjector
    {
        private int fired;

        public async Task OnStageAsync(OrderTransitionStage stage, CancellationToken cancellationToken)
        {
            if (stage == target && Interlocked.Exchange(ref fired, 1) == 0)
            {
                await callback();
            }
        }
    }
}
