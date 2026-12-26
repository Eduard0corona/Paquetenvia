using Incidents.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Paqueteria.Application.Auditing;
using Paqueteria.Application.Privacy.Retention;
using Paqueteria.Application.Tenancy;
using Paqueteria.Infrastructure.Privacy.Retention;
using Paqueteria.Infrastructure.Tenancy;

namespace Incidents.Infrastructure.Retention;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 step <c>incidents_descriptions</c> (AI-24 <c>privacy_retention.steps</c>): an incident
/// RESOLVED or REJECTED whose <c>resolved_at</c> is at least 90 days old, and whose order is not held, loses
/// <c>description_ciphertext</c> and <c>pii_key_version</c> and, under INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26,
/// <c>resolution_reason_ciphertext</c> and <c>resolution_reason_pii_key_version</c> in the same statement. The order is
/// held while it is CLAIM_OPEN or while any of its incidents is OPEN or INVESTIGATING; a hold only delays the erasure.
/// </summary>
/// <remarks>
/// Every transaction is an explicit Worker tenant transaction with only the visited organization in
/// <c>app.current_org_ids</c>, so FORCE RLS bounds every read and write; only the incidents that organization owns are
/// touched (an operated order belongs to its owner's pass). One transaction per batch of at most
/// <see cref="PrivacyRetentionStepRequest.BatchSize"/> orders: it lists the orders, holds them <c>FOR SHARE</c> in its own
/// statement (an ORD-002 transition to CLAIM_OPEN locks the order <c>FOR UPDATE</c>, so it either commits first and is
/// seen, or waits), erases with the whole predicate checked again, and writes one audit row per order. Opening an
/// incident holds the order <c>FOR SHARE</c> too, so an incident opened while a batch is in flight does not stop that
/// batch: the outcome is the one the erasure committing a moment earlier would have had. The step writes only
/// <c>incidents.incidents</c> and <c>platform.audit_logs</c>; neither the description nor the reason is ever read.
/// </remarks>
internal sealed class IncidentDescriptionRetentionStep(
    IServiceScopeFactory scopes,
    IAuditPayloadRedactor redactor,
    TimeProvider timeProvider) : IPrivacyRetentionStep
{
    public const string StepName = "incidents_descriptions";
    public const string ErasedCode = "INCIDENT_DESCRIPTION";

    /// <summary>INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26: recorded when the erased incidents carried a reason.</summary>
    public const string ResolutionReasonErasedCode = "INCIDENT_RESOLUTION_REASON";
    private const int CommandTimeoutSeconds = 30;

    /// <summary>
    /// The incidents of the visited owner whose description, resolution reason or one of their keys is still present and
    /// whose order is not held (the shared <see cref="PrivacyRetentionClockSql.OrderHeld"/>).
    /// </summary>
    internal const string CandidatePredicate =
        $"""
        i.owner_org_id=@org
          AND i.status IN ('RESOLVED','REJECTED')
          AND i.resolved_at IS NOT NULL
          AND (i.description_ciphertext IS NOT NULL OR i.pii_key_version IS NOT NULL
            OR i.resolution_reason_ciphertext IS NOT NULL OR i.resolution_reason_pii_key_version IS NOT NULL)
          AND EXISTS (
            SELECT 1 FROM orders.orders o
            WHERE o.id=i.order_id AND o.owner_org_id=i.owner_org_id
              AND NOT {PrivacyRetentionClockSql.OrderHeld})
        """;

    internal const string CountSql =
        $"""
        SELECT
          count(*) FILTER (WHERE i.resolved_at <= @due_cutoff)::integer,
          count(*) FILTER (WHERE i.resolved_at > @due_cutoff AND i.resolved_at <= @upcoming_cutoff)::integer
        FROM incidents.incidents i
        WHERE {CandidatePredicate};
        """;

    internal const string SelectOrdersSql =
        $"""
        SELECT DISTINCT i.order_id
        FROM incidents.incidents i
        WHERE {CandidatePredicate}
          AND i.resolved_at <= @due_cutoff
        ORDER BY i.order_id
        LIMIT @limit;
        """;

    internal const string LockOrdersSql =
        "SELECT o.id FROM orders.orders o WHERE o.id = ANY(@orders) ORDER BY o.id FOR SHARE OF o;";

    /// <summary>
    /// Clears all four values at once and reports, from the row as it was before the statement (PostgreSQL 18
    /// <c>RETURNING old</c>), which of them each incident still held, so the audit names only what was erased.
    /// </summary>
    internal const string EraseSql =
        $"""
        UPDATE incidents.incidents i
        SET description_ciphertext=NULL,pii_key_version=NULL,
            resolution_reason_ciphertext=NULL,resolution_reason_pii_key_version=NULL
        WHERE i.order_id = ANY(@orders)
          AND {CandidatePredicate}
          AND i.resolved_at <= @due_cutoff
        RETURNING i.order_id,i.resolved_at,
          (old.description_ciphertext IS NOT NULL OR old.pii_key_version IS NOT NULL),
          (old.resolution_reason_ciphertext IS NOT NULL OR old.resolution_reason_pii_key_version IS NOT NULL);
        """;

    public string Name => StepName;

    public int Order => 10;

    public IReadOnlyList<string> Rules { get; } = Array.AsReadOnly(new[] { PrivacyRetentionRules.IncidentClosed });

    public async Task<PrivacyRetentionStepResult> RunAsync(
        PrivacyRetentionStepRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var dueCutoff = request.AsOf.AddDays(-PrivacyRetentionTerms.IncidentDescriptionDays);
        var upcomingCutoff = dueCutoff.AddDays(PrivacyRetentionTerms.UpcomingDays);
        var (due, upcoming) = await CountAsync(request.OrganizationId, dueCutoff, upcomingCutoff, cancellationToken);
        if (request.DryRun || due == 0)
        {
            return Result(new PrivacyRetentionCounts(due, upcoming, 0, 0), capped: false);
        }

        var erased = 0;
        for (var batch = 0; batch < request.MaxBatches; batch++)
        {
            var outcome = await EraseBatchAsync(
                request.OrganizationId,
                dueCutoff,
                request.BatchSize,
                cancellationToken);
            erased += outcome.Erased;
            if (!outcome.More)
            {
                return Result(new PrivacyRetentionCounts(due, upcoming, erased, 0), capped: false);
            }
        }

        return Result(new PrivacyRetentionCounts(due, upcoming, erased, 0), capped: true);
    }

    private static PrivacyRetentionStepResult Result(PrivacyRetentionCounts counts, bool capped) =>
        PrivacyRetentionStepResult.For(PrivacyRetentionRules.IncidentClosed, counts, capped);

    private async Task<(int Due, int Upcoming)> CountAsync(
        Guid organizationId,
        DateTimeOffset dueCutoff,
        DateTimeOffset upcomingCutoff,
        CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var transactions = scope.ServiceProvider.GetRequiredService<ITenantTransactionRunner<IncidentsDbContext>>();
        // The system actor has no user: a fresh random identity names only this transaction's app.current_user_id.
        return await transactions.ExecuteAsync(
            new TenantDatabaseExecutionContext(Guid.NewGuid(), [organizationId]),
            async (dbContext, token) =>
            {
                var (connection, transaction) = Database(dbContext);
                await using var command = Command(CountSql, connection, transaction);
                AddOrganization(command, organizationId);
                AddTimestamp(command, "due_cutoff", dueCutoff);
                AddTimestamp(command, "upcoming_cutoff", upcomingCutoff);
                await using var reader = await command.ExecuteReaderAsync(token);
                if (!await reader.ReadAsync(token))
                {
                    throw new InvalidOperationException("PRIVACY_RETENTION_COUNT_MISSING");
                }

                return (reader.GetInt32(0), reader.GetInt32(1));
            },
            cancellationToken);
    }

    private async Task<(int Erased, bool More)> EraseBatchAsync(
        Guid organizationId,
        DateTimeOffset dueCutoff,
        int batchSize,
        CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var transactions = scope.ServiceProvider.GetRequiredService<ITenantTransactionRunner<IncidentsDbContext>>();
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

                if (orders.Count == 0)
                {
                    return (0, false);
                }

                var batch = orders.ToArray();
                await using (var lockOrders = Command(LockOrdersSql, connection, transaction))
                {
                    AddOrders(lockOrders, batch);
                    await using var reader = await lockOrders.ExecuteReaderAsync(token);
                    while (await reader.ReadAsync(token))
                    {
                    }
                }

                var erasedByOrder = new SortedDictionary<Guid, ErasedIncidents>();
                await using (var erase = Command(EraseSql, connection, transaction))
                {
                    AddOrders(erase, batch);
                    AddOrganization(erase, organizationId);
                    AddTimestamp(erase, "due_cutoff", dueCutoff);
                    await using var reader = await erase.ExecuteReaderAsync(token);
                    while (await reader.ReadAsync(token))
                    {
                        var order = reader.GetGuid(0);
                        var current = new ErasedIncidents(
                            1,
                            reader.GetFieldValue<DateTimeOffset>(1),
                            reader.GetBoolean(2),
                            reader.GetBoolean(3));
                        erasedByOrder[order] = erasedByOrder.TryGetValue(order, out var existing)
                            ? existing.Add(current)
                            : current;
                    }
                }

                var occurredAt = timeProvider.GetUtcNow().ToUniversalTime();
                foreach (var (order, erased) in erasedByOrder)
                {
                    var payload = PrivacyRetentionAuditPayload.Create(
                        PrivacyRetentionRules.IncidentClosed,
                        PrivacyRetentionTerms.IncidentDescriptionDays,
                        erased.Clock,
                        erased.Codes(),
                        new Dictionary<string, int>(StringComparer.Ordinal) { ["incident_count"] = erased.Count });
                    await audit.WriteAsync(
                        connection,
                        transaction,
                        new AuditEntry(
                            Guid.NewGuid(),
                            organizationId,
                            actorId: null,
                            PrivacyRetentionAuditActions.IncidentDescriptionsErased,
                            "order",
                            order,
                            requestId: null,
                            redactor.Redact(payload),
                            occurredAt),
                        token);
                }

                return (erasedByOrder.Values.Sum(value => value.Count), more);
            },
            cancellationToken);
    }

    /// <summary>
    /// What one order's erased incidents held: how many, the latest <c>resolved_at</c> (the audit clock), and whether
    /// any of them still held a description or a resolution reason.
    /// </summary>
    internal readonly record struct ErasedIncidents(int Count, DateTimeOffset Clock, bool Description, bool ResolutionReason)
    {
        public ErasedIncidents Add(ErasedIncidents other) => new(
            Count + other.Count,
            other.Clock > Clock ? other.Clock : Clock,
            Description || other.Description,
            ResolutionReason || other.ResolutionReason);

        /// <summary>
        /// The codes of what was erased, in a fixed order. A matched incident always held one of the two values, so the
        /// list is never empty; an incident resolved before the reason was stored records the description only.
        /// </summary>
        public string[] Codes()
        {
            var codes = new List<string>(2);
            if (Description)
            {
                codes.Add(ErasedCode);
            }

            if (ResolutionReason)
            {
                codes.Add(ResolutionReasonErasedCode);
            }

            return codes.ToArray();
        }
    }

    private static (NpgsqlConnection Connection, NpgsqlTransaction Transaction) Database(IncidentsDbContext dbContext) =>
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
