using Custody.Application.ProofUploads;
using Custody.Domain;
using Custody.Infrastructure.Persistence;
using Custody.Infrastructure.Proofs;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Paqueteria.Application.Auditing;
using Paqueteria.Application.Privacy.Retention;
using Paqueteria.Application.Tenancy;
using Paqueteria.Infrastructure.Privacy.Retention;
using Paqueteria.Infrastructure.Tenancy;

namespace Custody.Infrastructure.Retention;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 step <c>custody_proof_objects</c> (project owner: X8 "Borrar a los 11 meses
/// (Recommended)", X12 "Desde la entrega (Recommended)"; AI-24 <c>privacy_retention.steps.custody_proof_objects</c> and
/// <c>photo_term_guard</c>): every stored object of the proofs of an order that is not held is deleted
/// <see cref="PrivacyRetentionTerms.PhotoDays"/> days after the order's photo clock
/// (<see cref="PrivacyRetentionClockSql.OrderPhotoClock"/>), together with any other object left under the order's two
/// prefixes, and each deleted proof is recorded once in <c>custody.proof_object_erasures</c>. The proof row stays.
/// </summary>
/// <remarks>
/// <para>
/// The object store is outside the database transaction, so the order is fixed: <b>delete first, then record</b>. Per
/// order, one Worker tenant transaction with only the visited organization in <c>app.current_org_ids</c> takes a per-order
/// advisory lock, holds the order <c>FOR SHARE</c> (an ORD-002 transition locks it <c>FOR UPDATE</c>, so it either
/// committed first and is seen, or waits), checks the whole predicate again, reads the proofs not yet recorded, deletes
/// their objects and every other object listed under <c>proofs/{owner}/{order}/</c> and <c>quarantine/{owner}/{order}/</c>,
/// then inserts the records (<c>ON CONFLICT DO NOTHING</c>) and one <c>privacy.retention.photos_erased</c> audit row,
/// and commits. A record therefore never names an object that may still exist:
/// </para>
/// <list type="bullet">
/// <item>a deletion, the audit writer or the commit failing after some objects were deleted rolls back every record; the
/// next cycle finds the same proofs unrecorded, their objects already absent (<see cref="ProofObjectDeletion.AlreadyAbsent"/>),
/// and records them then;</item>
/// <item>a retry of the transaction by the execution strategy repeats the same idempotent deletions and inserts;</item>
/// <item>a second Worker on the same order waits on the advisory lock and then finds the records committed.</item>
/// </list>
/// <para>
/// With proof storage disabled the due proofs are counted as skipped and nothing is written. A proof whose key is not
/// the one POD-001 derives for it (<see cref="ProofObjectKeys.Final"/>) is never deleted: its order is counted as
/// skipped (KEY_MISMATCH), so the cycle ends failed and an operator looks at it. A dry run only counts and makes no call
/// to the store. The step writes only <c>custody.proof_object_erasures</c> and <c>platform.audit_logs</c>; it locks the
/// order <c>FOR SHARE</c> and never writes another module's row, reads no photo and logs no key.
/// </para>
/// </remarks>
internal sealed class ProofObjectRetentionStep(
    IServiceScopeFactory scopes,
    IProofObjectStorage storage,
    IAuditPayloadRedactor redactor,
    TimeProvider timeProvider) : IPrivacyRetentionStep
{
    public const string StepName = "custody_proof_objects";
    private const int CommandTimeoutSeconds = 30;

    private static readonly IReadOnlyList<string> StepRules = Array.AsReadOnly(new[]
    {
        PrivacyRetentionRules.ShipmentEnded,
        PrivacyRetentionRules.NoActivity,
    });

    /// <summary>SHIPMENT_ENDED for an ended order, NO_ACTIVITY otherwise (its photo clock is then its last activity).</summary>
    internal const string RuleSql =
        $"(CASE WHEN {PrivacyRetentionClockSql.OrderEnded} THEN 'SHIPMENT_ENDED' ELSE 'NO_ACTIVITY' END)";

    /// <summary>A proof of the order that the visited owner owns and that no record names yet.</summary>
    internal const string UnrecordedProof =
        """
        p.order_id=o.id AND p.owner_org_id=o.owner_org_id
          AND NOT EXISTS (SELECT 1 FROM custody.proof_object_erasures e WHERE e.proof_id=p.id)
        """;

    internal const string CountSql =
        $"""
        SELECT c.rule,
          count(*) FILTER (WHERE c.clock_at <= @due_cutoff)::integer,
          count(*) FILTER (WHERE c.clock_at > @due_cutoff AND c.clock_at <= @upcoming_cutoff)::integer
        FROM (
          SELECT {RuleSql} AS rule,{PrivacyRetentionClockSql.OrderPhotoClock} AS clock_at
          FROM orders.orders o
          JOIN custody.proofs p ON {UnrecordedProof}
          WHERE o.owner_org_id=@org
            AND NOT {PrivacyRetentionClockSql.OrderHeld}
        ) c
        GROUP BY c.rule;
        """;

    /// <summary>The next due orders after the cursor, in identifier order, so an order counted skipped is not revisited.</summary>
    internal const string SelectOrdersSql =
        $"""
        SELECT o.id
        FROM orders.orders o
        WHERE o.owner_org_id=@org
          AND o.id > @after
          AND EXISTS (SELECT 1 FROM custody.proofs p WHERE {UnrecordedProof})
          AND NOT {PrivacyRetentionClockSql.OrderHeld}
          AND {PrivacyRetentionClockSql.OrderPhotoClock} <= @due_cutoff
        ORDER BY o.id
        LIMIT @limit;
        """;

    internal const string AdvisoryLockSql = "SELECT pg_advisory_xact_lock(hashtextextended(@lock_key,0));";

    internal const string LockOrderSql =
        "SELECT o.id FROM orders.orders o WHERE o.id=@order AND o.owner_org_id=@org FOR SHARE OF o;";

    /// <summary>The whole predicate again, after the order is held: its rule and photo clock, or no row.</summary>
    internal const string RecheckOrderSql =
        $"""
        SELECT {RuleSql},{PrivacyRetentionClockSql.OrderPhotoClock}
        FROM orders.orders o
        WHERE o.id=@order AND o.owner_org_id=@org
          AND NOT {PrivacyRetentionClockSql.OrderHeld}
          AND {PrivacyRetentionClockSql.OrderPhotoClock} <= @due_cutoff;
        """;

    internal const string SelectProofsSql =
        $"""
        SELECT p.id,p.proof_type,p.object_key,p.upload_session_id
        FROM orders.orders o
        JOIN custody.proofs p ON {UnrecordedProof}
        WHERE o.id=@order AND o.owner_org_id=@org
        ORDER BY p.id;
        """;

    internal const string InsertRecordsSql =
        """
        INSERT INTO custody.proof_object_erasures (proof_id,order_id,owner_org_id,operator_org_id,rule,erased_at)
        SELECT p.id,p.order_id,p.owner_org_id,p.operator_org_id,@rule,@erased_at
        FROM custody.proofs p
        WHERE p.id = ANY(@proofs) AND p.order_id=@order AND p.owner_org_id=@org
        ON CONFLICT (proof_id) DO NOTHING
        RETURNING proof_id;
        """;

    public string Name => StepName;

    public int Order => 40;

    public IReadOnlyList<string> Rules => StepRules;

    public async Task<PrivacyRetentionStepResult> RunAsync(
        PrivacyRetentionStepRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var dueCutoff = request.AsOf.AddDays(-PrivacyRetentionTerms.PhotoDays);
        var upcomingCutoff = dueCutoff.AddDays(PrivacyRetentionTerms.UpcomingDays);
        var counted = await CountAsync(request.OrganizationId, dueCutoff, upcomingCutoff, cancellationToken);
        var erased = StepRules.ToDictionary(rule => rule, _ => 0, StringComparer.Ordinal);
        var skipped = StepRules.ToDictionary(rule => rule, _ => 0, StringComparer.Ordinal);
        if (request.DryRun || counted.Values.Sum(value => value.Due) == 0)
        {
            return Result(counted, erased, skipped, capped: false);
        }

        // A record is never written without a delete: with the store disabled, every due proof stays and is skipped.
        if (!storage.IsEnabled)
        {
            return Result(counted, erased, counted.ToDictionary(pair => pair.Key, pair => pair.Value.Due, StringComparer.Ordinal), capped: false);
        }

        var after = Guid.Empty;
        for (var batch = 0; batch < request.MaxBatches; batch++)
        {
            var orders = await SelectOrdersAsync(request.OrganizationId, dueCutoff, after, request.PhotoBatchSize, cancellationToken);
            var more = orders.Count > request.PhotoBatchSize;
            if (more)
            {
                orders.RemoveAt(orders.Count - 1);
            }

            foreach (var order in orders)
            {
                var outcome = await EraseOrderAsync(request.OrganizationId, order, dueCutoff, cancellationToken);
                if (outcome is { } done)
                {
                    erased[done.Rule] += done.Erased;
                    skipped[done.Rule] += done.Skipped;
                }

                after = order;
            }

            if (!more)
            {
                return Result(counted, erased, skipped, capped: false);
            }
        }

        return Result(counted, erased, skipped, capped: true);
    }

    private static PrivacyRetentionStepResult Result(
        IReadOnlyDictionary<string, (int Due, int Upcoming)> counted,
        IReadOnlyDictionary<string, int> erased,
        IReadOnlyDictionary<string, int> skipped,
        bool capped) =>
        new(
            StepRules.ToDictionary(
                rule => rule,
                rule => new PrivacyRetentionCounts(counted[rule].Due, counted[rule].Upcoming, erased[rule], skipped[rule]),
                StringComparer.Ordinal),
            capped);

    private async Task<IReadOnlyDictionary<string, (int Due, int Upcoming)>> CountAsync(
        Guid organizationId,
        DateTimeOffset dueCutoff,
        DateTimeOffset upcomingCutoff,
        CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var transactions = scope.ServiceProvider.GetRequiredService<WorkerTenantTransactionContext<CustodyDbContext>>();
        // The system actor has no user: a fresh random identity names only this transaction's app.current_user_id.
        return await transactions.ExecuteAsync(
            new TenantDatabaseExecutionContext(Guid.NewGuid(), [organizationId]),
            async (dbContext, token) =>
            {
                var (connection, transaction) = CustodySql.Database(dbContext);
                await using var command = Command(CountSql, connection, transaction);
                AddOrganization(command, organizationId);
                AddTimestamp(command, "due_cutoff", dueCutoff);
                AddTimestamp(command, "upcoming_cutoff", upcomingCutoff);
                var counts = StepRules.ToDictionary(rule => rule, _ => (Due: 0, Upcoming: 0), StringComparer.Ordinal);
                await using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                {
                    var rule = reader.GetString(0);
                    if (!counts.ContainsKey(rule))
                    {
                        throw new InvalidOperationException("PRIVACY_RETENTION_RULE_UNEXPECTED");
                    }

                    counts[rule] = (reader.GetInt32(1), reader.GetInt32(2));
                }

                return (IReadOnlyDictionary<string, (int Due, int Upcoming)>)counts;
            },
            cancellationToken);
    }

    private async Task<List<Guid>> SelectOrdersAsync(
        Guid organizationId,
        DateTimeOffset dueCutoff,
        Guid after,
        int batchSize,
        CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var transactions = scope.ServiceProvider.GetRequiredService<WorkerTenantTransactionContext<CustodyDbContext>>();
        return await transactions.ExecuteAsync(
            new TenantDatabaseExecutionContext(Guid.NewGuid(), [organizationId]),
            async (dbContext, token) =>
            {
                var (connection, transaction) = CustodySql.Database(dbContext);
                await using var command = Command(SelectOrdersSql, connection, transaction);
                AddOrganization(command, organizationId);
                AddTimestamp(command, "due_cutoff", dueCutoff);
                command.Parameters.Add(new NpgsqlParameter<Guid>("after", NpgsqlDbType.Uuid) { TypedValue = after });
                command.Parameters.Add(new NpgsqlParameter<int>("limit", NpgsqlDbType.Integer) { TypedValue = batchSize + 1 });
                var orders = new List<Guid>(batchSize + 1);
                await using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                {
                    orders.Add(reader.GetGuid(0));
                }

                return orders;
            },
            cancellationToken);
    }

    /// <summary>
    /// One order in one transaction: lock, re-check, delete, record, audit. Null when the order is no longer due (it
    /// changed, ended under a hold or was recorded by another Worker); otherwise its rule and how many proofs were
    /// recorded or skipped.
    /// </summary>
    private async Task<OrderOutcome?> EraseOrderAsync(
        Guid organizationId,
        Guid orderId,
        DateTimeOffset dueCutoff,
        CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var transactions = scope.ServiceProvider.GetRequiredService<WorkerTenantTransactionContext<CustodyDbContext>>();
        var audit = scope.ServiceProvider.GetRequiredService<IAppendOnlyAuditWriter>();
        return await transactions.ExecuteAsync(
            new TenantDatabaseExecutionContext(Guid.NewGuid(), [organizationId]),
            async (dbContext, token) =>
            {
                var (connection, transaction) = CustodySql.Database(dbContext);

                // 1. One Worker per order at a time.
                await using (var advisory = Command(AdvisoryLockSql, connection, transaction))
                {
                    advisory.Parameters.Add(new NpgsqlParameter<string>("lock_key", NpgsqlDbType.Text)
                    {
                        TypedValue = "privacy.retention.photos:" + orderId.ToString("D"),
                    });
                    await advisory.ExecuteNonQueryAsync(token);
                }

                // 2. Hold the order, so no transition commits until this transaction does.
                await using (var lockOrder = Command(LockOrderSql, connection, transaction))
                {
                    AddOrder(lockOrder, orderId);
                    AddOrganization(lockOrder, organizationId);
                    if (await lockOrder.ExecuteScalarAsync(token) is null)
                    {
                        return null;
                    }
                }

                // 3. The whole predicate again, on the order as it is now.
                string rule;
                DateTimeOffset clockAt;
                await using (var recheck = Command(RecheckOrderSql, connection, transaction))
                {
                    AddOrder(recheck, orderId);
                    AddOrganization(recheck, organizationId);
                    AddTimestamp(recheck, "due_cutoff", dueCutoff);
                    await using var reader = await recheck.ExecuteReaderAsync(token);
                    if (!await reader.ReadAsync(token))
                    {
                        return null;
                    }

                    rule = reader.GetString(0);
                    clockAt = reader.GetFieldValue<DateTimeOffset>(1);
                }

                if (!StepRules.Contains(rule, StringComparer.Ordinal))
                {
                    throw new InvalidOperationException("PRIVACY_RETENTION_RULE_UNEXPECTED");
                }

                // 4. The proofs not yet recorded; each key must be the one POD-001 derives for its upload session.
                var proofs = new List<(Guid Id, string ProofType, string ObjectKey)>();
                var mismatch = false;
                await using (var select = Command(SelectProofsSql, connection, transaction))
                {
                    AddOrder(select, orderId);
                    AddOrganization(select, organizationId);
                    await using var reader = await select.ExecuteReaderAsync(token);
                    while (await reader.ReadAsync(token))
                    {
                        var objectKey = reader.GetString(2);
                        mismatch |= !string.Equals(
                            objectKey,
                            ProofObjectKeys.Final(organizationId, orderId, reader.GetGuid(3)),
                            StringComparison.Ordinal);
                        proofs.Add((reader.GetGuid(0), reader.GetString(1), objectKey));
                    }
                }

                if (proofs.Count == 0)
                {
                    return null;
                }

                if (mismatch)
                {
                    // KEY_MISMATCH: nothing of this order is deleted or recorded; the cycle ends failed (skipped).
                    return new OrderOutcome(rule, 0, proofs.Count);
                }

                // 5. Delete first: every listed object of the order and every proof's own key (already absent is fine).
                // The listing fails when the store cannot be read, so a missing container is never "nothing left".
                var keys = new SortedSet<string>(proofs.Select(proof => proof.ObjectKey), StringComparer.Ordinal);
                await foreach (var listed in storage.ListOrderObjectKeysAsync(organizationId, orderId, token))
                {
                    keys.Add(listed);
                }

                foreach (var key in keys)
                {
                    await storage.DeleteOrderObjectAsync(organizationId, orderId, key, token);
                }

                // 6. Then record: once per proof, whatever another Worker already committed.
                var erasedAt = timeProvider.GetUtcNow().ToUniversalTime();
                var recorded = new HashSet<Guid>();
                await using (var insert = Command(InsertRecordsSql, connection, transaction))
                {
                    insert.Parameters.Add(new NpgsqlParameter<Guid[]>("proofs", NpgsqlDbType.Array | NpgsqlDbType.Uuid)
                    {
                        TypedValue = proofs.Select(proof => proof.Id).ToArray(),
                    });
                    AddOrder(insert, orderId);
                    AddOrganization(insert, organizationId);
                    insert.Parameters.Add(new NpgsqlParameter<string>("rule", NpgsqlDbType.Text) { TypedValue = rule });
                    AddTimestamp(insert, "erased_at", erasedAt);
                    await using var reader = await insert.ExecuteReaderAsync(token);
                    while (await reader.ReadAsync(token))
                    {
                        recorded.Add(reader.GetGuid(0));
                    }
                }

                if (recorded.Count == 0)
                {
                    return new OrderOutcome(rule, 0, 0);
                }

                // 7. One audit row for the order: the rule, the term, the clock and the proof types, never a key.
                var codes = proofs
                    .Where(proof => recorded.Contains(proof.Id))
                    .Select(proof => proof.ProofType)
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .ToArray();
                var payload = PrivacyRetentionAuditPayload.Create(
                    rule,
                    PrivacyRetentionTerms.PhotoDays,
                    clockAt,
                    codes,
                    new Dictionary<string, int>(StringComparer.Ordinal) { ["proof_count"] = recorded.Count });
                await audit.WriteAsync(
                    connection,
                    transaction,
                    new AuditEntry(
                        Guid.NewGuid(),
                        organizationId,
                        actorId: null,
                        PrivacyRetentionAuditActions.PhotosErased,
                        "order",
                        orderId,
                        requestId: null,
                        redactor.Redact(payload),
                        erasedAt),
                    token);
                return new OrderOutcome(rule, recorded.Count, 0);
            },
            cancellationToken);
    }

    private static NpgsqlCommand Command(string sql, NpgsqlConnection connection, NpgsqlTransaction transaction) =>
        new(sql, connection, transaction) { CommandTimeout = CommandTimeoutSeconds };

    private static void AddOrganization(NpgsqlCommand command, Guid organizationId) =>
        command.Parameters.Add(new NpgsqlParameter<Guid>("org", NpgsqlDbType.Uuid) { TypedValue = organizationId });

    private static void AddOrder(NpgsqlCommand command, Guid orderId) =>
        command.Parameters.Add(new NpgsqlParameter<Guid>("order", NpgsqlDbType.Uuid) { TypedValue = orderId });

    private static void AddTimestamp(NpgsqlCommand command, string name, DateTimeOffset value) =>
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>(name, NpgsqlDbType.TimestampTz)
        {
            TypedValue = value.ToUniversalTime(),
        });

    private sealed record OrderOutcome(string Rule, int Erased, int Skipped);
}
