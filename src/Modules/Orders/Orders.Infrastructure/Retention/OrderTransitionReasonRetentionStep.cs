using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Orders.Infrastructure.Persistence;
using Paqueteria.Application.Auditing;
using Paqueteria.Application.Privacy.Retention;
using Paqueteria.Application.Tenancy;
using Paqueteria.Infrastructure.Privacy.Retention;
using Paqueteria.Infrastructure.Tenancy;

namespace Orders.Infrastructure.Retention;

/// <summary>
/// ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 step <c>orders_transition_reasons</c> (AI-24
/// <c>privacy_retention.steps</c>, AI-08 OPS-006 part H): every row of <c>orders.order_transition_reasons</c> of an order
/// of the visited owner whose contact clock is at least <see cref="PrivacyRetentionTerms.ContactDays"/> old and that is not
/// held is deleted, under <c>SHIPMENT_ENDED</c> when the order has ended and <c>NO_ACTIVITY</c> otherwise, with the clock
/// and the holds of <c>locations_contacts</c> (the shared <see cref="PrivacyRetentionClockSql"/>). The row holds nothing
/// else, so deleting it discards the ciphertext with its wrapped data key. Counts are rows: due, coming due within
/// <see cref="PrivacyRetentionTerms.UpcomingDays"/> days, and deleted.
/// </summary>
/// <remarks>
/// <para>
/// Every transaction is an explicit Worker tenant transaction with only the visited organization in
/// <c>app.current_org_ids</c>, so FORCE RLS bounds every read and write, and the table's policy admits the owner only. One
/// transaction per batch of at most <see cref="PrivacyRetentionStepRequest.BatchSize"/> orders: it lists the due orders,
/// holds them <c>FOR SHARE</c> in its own statement, deletes their rows in one statement that checks the whole predicate
/// again and returns the order of each deleted row, and writes one audit row per order. The Worker reads only
/// <c>order_event_id</c>, <c>order_id</c> and <c>owner_org_id</c> (its column grant): the ciphertext column is never
/// named. There is no advisory lock, because the store is the database alone.
/// </para>
/// <para>
/// Concurrency (READ COMMITTED; every statement takes its own snapshot, so the delete statement sees everything
/// committed before it starts):
/// </para>
/// <list type="bullet">
/// <item>An ORD-002 status change holds its order <c>FOR UPDATE</c>. If it holds the order first, the lock statement
/// waits for it, and the delete statement then sees the new <c>updated_at</c>: the clock moved, the order is no longer due
/// and is dropped. If the lock statement holds it first, the status change waits for this transaction to commit, and the
/// row it then writes is new and not due.</item>
/// <item>An incident committed before the delete statement starts stops the deletion of its order: the statement sees it
/// as an OPEN or INVESTIGATING hold (and, whatever its status, its <c>created_at</c> moves the clock).</item>
/// <item>An incident still being opened when the delete statement starts does not: opening an incident holds the order
/// <c>FOR SHARE</c> too, which does not conflict with this step's lock, and the statement cannot see an uncommitted
/// incident. The outcome is the one the erasure committing a moment earlier would have had, the race the
/// <c>incidents_descriptions</c> and <c>locations_contacts</c> steps accept; the rows deleted had already passed their
/// term, and the new incident holds the order from the next batch on.</item>
/// <item>A second Worker deleting the same rows waits on them and then finds them gone, so each row is deleted and
/// audited once.</item>
/// </list>
/// <para>
/// The step writes only <c>orders.order_transition_reasons</c> and <c>platform.audit_logs</c>; the orders and the
/// incidents are only read.
/// </para>
/// </remarks>
internal sealed class OrderTransitionReasonRetentionStep(
    IServiceScopeFactory scopes,
    IAuditPayloadRedactor redactor,
    TimeProvider timeProvider) : IPrivacyRetentionStep
{
    public const string StepName = "orders_transition_reasons";
    public const string ErasedCode = "TRANSITION_REASON";
    public const string CountName = "reason_count";
    private const int CommandTimeoutSeconds = 30;

    private const string OrderFilter = "/*order_filter*/";

    /// <summary>
    /// The orders of the visited owner that still have a row (narrowed where <see cref="OrderFilter"/> stands): how many
    /// rows, the order's rule, its contact clock and whether it is held. The rows are read by order and owner only.
    /// </summary>
    private const string StateTemplate =
        $$"""
        WITH reason_order AS (
          SELECT r.order_id,count(*)::integer AS reason_count
          FROM orders.order_transition_reasons r
          WHERE r.owner_org_id=@org/*order_filter*/
          GROUP BY r.order_id
        ),
        order_state AS (
          SELECT o.id,ro.reason_count,
                 CASE WHEN {{PrivacyRetentionClockSql.OrderEnded}} THEN 'SHIPMENT_ENDED' ELSE 'NO_ACTIVITY' END AS rule,
                 {{PrivacyRetentionClockSql.OrderContactClock}} AS clock_at,
                 {{PrivacyRetentionClockSql.OrderHeld}} AS held
          FROM reason_order ro
          JOIN orders.orders o ON o.id=ro.order_id AND o.owner_org_id=@org
        )
        """;

    /// <summary>A due order: not held and its contact clock at or before the cutoff.</summary>
    internal const string DuePredicate = "NOT s.held AND s.clock_at <= @due_cutoff";

    internal static readonly string CountSql = State(string.Empty) +
        $"""

        SELECT s.rule,
          COALESCE(sum(s.reason_count) FILTER (WHERE {DuePredicate}),0)::integer,
          COALESCE(sum(s.reason_count) FILTER (
            WHERE NOT s.held AND s.clock_at > @due_cutoff AND s.clock_at <= @upcoming_cutoff),0)::integer
        FROM order_state s
        GROUP BY s.rule;
        """;

    internal static readonly string SelectOrdersSql = State(string.Empty) +
        $"""

        SELECT s.id
        FROM order_state s
        WHERE {DuePredicate}
        ORDER BY s.id
        LIMIT @limit;
        """;

    internal const string LockOrdersSql =
        """
        SELECT o.id FROM orders.orders o
        WHERE o.owner_org_id=@org AND o.id = ANY(@orders)
        ORDER BY o.id
        FOR SHARE OF o;
        """;

    /// <summary>
    /// Deletes the rows of the batch's orders that are still due, with the clock and the holds read again in this
    /// statement's snapshot, and returns, per deleted row, its order with that order's rule and clock for the audit.
    /// </summary>
    internal static readonly string DeleteSql = State(" AND r.order_id = ANY(@orders)") +
        $"""

        DELETE FROM orders.order_transition_reasons r
        USING order_state s
        WHERE r.order_id=s.id AND r.owner_org_id=@org
          AND {DuePredicate}
        RETURNING r.order_id,s.rule,s.clock_at;
        """;

    public static IReadOnlyList<string> StepRules { get; } = Array.AsReadOnly(new[]
    {
        PrivacyRetentionRules.ShipmentEnded,
        PrivacyRetentionRules.NoActivity,
    });

    public string Name => StepName;

    public int Order => 50;

    public IReadOnlyList<string> Rules => StepRules;

    public async Task<PrivacyRetentionStepResult> RunAsync(
        PrivacyRetentionStepRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var dueCutoff = request.AsOf.AddDays(-PrivacyRetentionTerms.ContactDays);
        var upcomingCutoff = dueCutoff.AddDays(PrivacyRetentionTerms.UpcomingDays);
        var counted = await CountAsync(request.OrganizationId, dueCutoff, upcomingCutoff, cancellationToken);
        var erased = StepRules.ToDictionary(rule => rule, _ => 0, StringComparer.Ordinal);
        if (request.DryRun || counted.Values.Sum(value => value.Due) == 0)
        {
            return Result(counted, erased, capped: false);
        }

        for (var batch = 0; batch < request.MaxBatches; batch++)
        {
            var outcome = await DeleteBatchAsync(request.OrganizationId, dueCutoff, request.BatchSize, cancellationToken);
            foreach (var (rule, count) in outcome.ErasedByRule)
            {
                erased[rule] += count;
            }

            if (!outcome.More)
            {
                return Result(counted, erased, capped: false);
            }
        }

        return Result(counted, erased, capped: true);
    }

    private static PrivacyRetentionStepResult Result(
        IReadOnlyDictionary<string, (int Due, int Upcoming)> counted,
        IReadOnlyDictionary<string, int> erased,
        bool capped) =>
        new(
            StepRules.ToDictionary(
                rule => rule,
                rule => new PrivacyRetentionCounts(counted[rule].Due, counted[rule].Upcoming, erased[rule], 0),
                StringComparer.Ordinal),
            capped);

    private async Task<IReadOnlyDictionary<string, (int Due, int Upcoming)>> CountAsync(
        Guid organizationId,
        DateTimeOffset dueCutoff,
        DateTimeOffset upcomingCutoff,
        CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var transactions = scope.ServiceProvider.GetRequiredService<ITenantTransactionRunner<OrdersDbContext>>();
        // The system actor has no user: a fresh random identity names only this transaction's app.current_user_id.
        return await transactions.ExecuteAsync(
            new TenantDatabaseExecutionContext(Guid.NewGuid(), [organizationId]),
            async (dbContext, token) =>
            {
                var counts = StepRules.ToDictionary(rule => rule, _ => (Due: 0, Upcoming: 0), StringComparer.Ordinal);
                var (connection, transaction) = Database(dbContext);
                await using var command = Command(CountSql, connection, transaction);
                AddOrganization(command, organizationId);
                AddTimestamp(command, "due_cutoff", dueCutoff);
                AddTimestamp(command, "upcoming_cutoff", upcomingCutoff);
                await using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                {
                    var rule = reader.GetString(0);
                    if (!counts.ContainsKey(rule))
                    {
                        throw new InvalidOperationException("PRIVACY_RETENTION_RULE_UNKNOWN");
                    }

                    counts[rule] = (reader.GetInt32(1), reader.GetInt32(2));
                }

                return (IReadOnlyDictionary<string, (int Due, int Upcoming)>)counts;
            },
            cancellationToken);
    }

    private async Task<(IReadOnlyDictionary<string, int> ErasedByRule, bool More)> DeleteBatchAsync(
        Guid organizationId,
        DateTimeOffset dueCutoff,
        int batchSize,
        CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var transactions = scope.ServiceProvider.GetRequiredService<ITenantTransactionRunner<OrdersDbContext>>();
        var audit = scope.ServiceProvider.GetRequiredService<IAppendOnlyAuditWriter>();
        return await transactions.ExecuteAsync(
            new TenantDatabaseExecutionContext(Guid.NewGuid(), [organizationId]),
            async (dbContext, token) =>
            {
                var (connection, transaction) = Database(dbContext);
                var orders = new List<Guid>(batchSize + 1);
                await using (var select = Command(SelectOrdersSql, connection, transaction))
                {
                    AddOrganization(select, organizationId);
                    AddTimestamp(select, "due_cutoff", dueCutoff);
                    select.Parameters.Add(new NpgsqlParameter<int>("limit", NpgsqlDbType.Integer)
                    {
                        TypedValue = batchSize + 1,
                    });
                    await using var reader = await select.ExecuteReaderAsync(token);
                    while (await reader.ReadAsync(token))
                    {
                        orders.Add(reader.GetGuid(0));
                    }
                }

                var more = orders.Count > batchSize;
                if (more)
                {
                    orders.RemoveAt(orders.Count - 1);
                }

                var erasedByRule = StepRules.ToDictionary(rule => rule, _ => 0, StringComparer.Ordinal);
                if (orders.Count == 0)
                {
                    return ((IReadOnlyDictionary<string, int>)erasedByRule, false);
                }

                var batch = orders.ToArray();
                // Its own statement: a statement that waits for a row lock re-reads only the locked row, so the holds
                // and the clock are read by the delete statement below, in a snapshot taken after the wait.
                await using (var lockOrders = Command(LockOrdersSql, connection, transaction))
                {
                    AddOrganization(lockOrders, organizationId);
                    AddOrders(lockOrders, batch);
                    await using var reader = await lockOrders.ExecuteReaderAsync(token);
                    while (await reader.ReadAsync(token))
                    {
                    }
                }

                var deletedByOrder = new SortedDictionary<Guid, DeletedReasons>();
                await using (var delete = Command(DeleteSql, connection, transaction))
                {
                    AddOrganization(delete, organizationId);
                    AddOrders(delete, batch);
                    AddTimestamp(delete, "due_cutoff", dueCutoff);
                    await using var reader = await delete.ExecuteReaderAsync(token);
                    while (await reader.ReadAsync(token))
                    {
                        var order = reader.GetGuid(0);
                        var rule = reader.GetString(1);
                        if (!erasedByRule.ContainsKey(rule))
                        {
                            throw new InvalidOperationException("PRIVACY_RETENTION_RULE_UNKNOWN");
                        }

                        deletedByOrder[order] = deletedByOrder.TryGetValue(order, out var existing)
                            ? existing with { Count = existing.Count + 1 }
                            : new DeletedReasons(rule, reader.GetFieldValue<DateTimeOffset>(2), 1);
                    }
                }

                var occurredAt = timeProvider.GetUtcNow().ToUniversalTime();
                foreach (var (order, deleted) in deletedByOrder)
                {
                    erasedByRule[deleted.Rule] += deleted.Count;
                    var payload = PrivacyRetentionAuditPayload.Create(
                        deleted.Rule,
                        PrivacyRetentionTerms.ContactDays,
                        deleted.Clock,
                        [ErasedCode],
                        new Dictionary<string, int>(StringComparer.Ordinal) { [CountName] = deleted.Count });
                    await audit.WriteAsync(
                        connection,
                        transaction,
                        new AuditEntry(
                            Guid.NewGuid(),
                            organizationId,
                            actorId: null,
                            PrivacyRetentionAuditActions.TransitionReasonsErased,
                            "order",
                            order,
                            requestId: null,
                            redactor.Redact(payload),
                            occurredAt),
                        token);
                }

                return ((IReadOnlyDictionary<string, int>)erasedByRule, more);
            },
            cancellationToken);
    }

    /// <summary>One order's deleted rows: the order's rule and contact clock, read by the delete statement, and how many.</summary>
    private sealed record DeletedReasons(string Rule, DateTimeOffset Clock, int Count);

    private static string State(string orderFilter) =>
        StateTemplate.Replace(OrderFilter, orderFilter, StringComparison.Ordinal);

    private static (NpgsqlConnection Connection, NpgsqlTransaction Transaction) Database(OrdersDbContext dbContext) =>
        ((NpgsqlConnection)dbContext.Database.GetDbConnection(),
            (NpgsqlTransaction)dbContext.Database.CurrentTransaction!.GetDbTransaction());

    private static NpgsqlCommand Command(string sql, NpgsqlConnection connection, NpgsqlTransaction transaction) =>
        new(sql, connection, transaction) { CommandTimeout = CommandTimeoutSeconds };

    private static void AddOrganization(NpgsqlCommand command, Guid organizationId) =>
        command.Parameters.Add(new NpgsqlParameter<Guid>("org", NpgsqlDbType.Uuid) { TypedValue = organizationId });

    private static void AddTimestamp(NpgsqlCommand command, string name, DateTimeOffset value) =>
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>(name, NpgsqlDbType.TimestampTz)
        {
            TypedValue = value.ToUniversalTime(),
        });

    private static void AddOrders(NpgsqlCommand command, Guid[] orders) =>
        command.Parameters.Add(new NpgsqlParameter<Guid[]>("orders", NpgsqlDbType.Array | NpgsqlDbType.Uuid)
        {
            TypedValue = orders,
        });
}
