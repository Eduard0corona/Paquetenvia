using Locations.Infrastructure.Persistence;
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
using DomainLocation = Locations.Domain.Location;

namespace Locations.Infrastructure.Retention;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 step <c>locations_contacts</c> (AI-24 <c>privacy_retention.steps</c>): a location of the
/// visited owner that is not erased is due when every record that references it (an order, or a quote that never became
/// an order) is due and none is held, or when nothing references it and it is at least 90 days old. An order is due 90
/// days after its contact clock and an unused quote 90 days after its <c>created_at</c>
/// (<see cref="PrivacyRetentionClockSql"/>). The erasure nulls every contact value and both key versions, sets
/// <c>address_summary</c> to <see cref="DomainLocation.ErasedAddressSummary"/>, moves <c>point</c> to
/// <c>ST_PointOnSurface</c> of the operating zone, else of the service area, and records <c>pii_erased_at</c>; city,
/// service area and zone stay. A due location with neither zone nor service area is counted as skipped and stays, and
/// the job ends the cycle failed.
/// </summary>
/// <remarks>
/// Each location is counted under one rule: <c>SHIPMENT_ENDED</c> when an order references it and every such order has
/// ended, <c>NO_ACTIVITY</c> when an order references it and one has not, <c>UNUSED_QUOTE</c> when only quotes without an
/// order do, and <c>UNREFERENCED_LOCATION</c> otherwise. Every transaction is an explicit Worker tenant transaction with
/// only the visited organization in <c>app.current_org_ids</c>, so FORCE RLS bounds every read and write; only the
/// locations that organization owns are read or written. One transaction per batch of at most
/// <see cref="PrivacyRetentionStepRequest.BatchSize"/> locations: it lists the due locations, holds the quotes and then
/// the orders that reference them <c>FOR SHARE</c> in their own statements (createOrder locks its quote
/// <c>FOR UPDATE</c> and an ORD-002 transition its order, so either commits first and is seen, or waits), locks the
/// locations in id order, erases them with the whole predicate checked again, and writes one audit row per order, quote
/// or unreferenced location that lost a location. The step writes only <c>locations.locations</c> and
/// <c>platform.audit_logs</c>; no contact value is ever read.
/// </remarks>
internal sealed class LocationContactRetentionStep(
    IServiceScopeFactory scopes,
    IAuditPayloadRedactor redactor,
    TimeProvider timeProvider) : IPrivacyRetentionStep
{
    public const string StepName = "locations_contacts";
    public const string OriginCode = "ORIGIN_CONTACT";
    public const string DestinationCode = "DESTINATION_CONTACT";
    public const string LocationCode = "LOCATION_CONTACT";
    public const string CountName = "location_count";
    private const int CommandTimeoutSeconds = 30;

    private const string LocationFilter = "/*location_filter*/";

    /// <summary>
    /// The state of every location of the visited owner that is not erased (narrowed where <see cref="LocationFilter"/>
    /// stands): whether it can be
    /// erased (it has a readable operating zone or service area), its rule, its clock (the latest clock of the records
    /// that reference it, else its own <c>created_at</c>) and whether a record that references it is held.
    /// </summary>
    private const string StateTemplate =
        $$"""
        WITH candidate AS (
          SELECT l.id,l.created_at,
                 (EXISTS (SELECT 1 FROM locations.operating_zones z WHERE z.id=l.operating_zone_id)
                  OR EXISTS (SELECT 1 FROM locations.service_areas a WHERE a.id=l.service_area_id)) AS erasable
          FROM locations.locations l
          WHERE l.owner_org_id=@org AND l.pii_erased_at IS NULL/*location_filter*/
        ),
        order_use AS (
          SELECT DISTINCT ref_use.location_id,o.id AS record_id
          FROM orders.orders o
          LEFT JOIN pricing.quotes q ON q.id=o.quote_id
          CROSS JOIN LATERAL (VALUES
            (o.origin_location_id),(o.destination_location_id),(q.origin_location_id),(q.destination_location_id)
          ) AS ref_use(location_id)
          JOIN candidate c ON c.id=ref_use.location_id
          WHERE o.owner_org_id=@org
        ),
        order_state AS (
          SELECT o.id AS record_id,
                 {{PrivacyRetentionClockSql.OrderEnded}} AS ended,
                 {{PrivacyRetentionClockSql.OrderContactClock}} AS clock_at,
                 {{PrivacyRetentionClockSql.OrderHeld}} AS held
          FROM orders.orders o
          WHERE o.owner_org_id=@org AND o.id IN (SELECT record_id FROM order_use)
        ),
        quote_use AS (
          SELECT DISTINCT ref_use.location_id,q.id AS record_id,q.created_at AS clock_at
          FROM pricing.quotes q
          CROSS JOIN LATERAL (VALUES (q.origin_location_id),(q.destination_location_id)) AS ref_use(location_id)
          JOIN candidate c ON c.id=ref_use.location_id
          WHERE q.owner_org_id=@org
            AND NOT EXISTS (SELECT 1 FROM orders.orders used WHERE used.quote_id=q.id)
        ),
        location_state AS (
          SELECT c.id,c.erasable,
                 CASE
                   WHEN bool_or(u.kind='order') THEN
                     CASE WHEN bool_and(u.ended) FILTER (WHERE u.kind='order') THEN 'SHIPMENT_ENDED' ELSE 'NO_ACTIVITY' END
                   WHEN bool_or(u.kind='quote') THEN 'UNUSED_QUOTE'
                   ELSE 'UNREFERENCED_LOCATION'
                 END AS rule,
                 COALESCE(max(u.clock_at),c.created_at) AS clock_at,
                 COALESCE(bool_or(u.held),false) AS held
          FROM candidate c
          LEFT JOIN (
            SELECT ou.location_id,'order' AS kind,s.ended,s.clock_at,s.held
            FROM order_use ou JOIN order_state s ON s.record_id=ou.record_id
            UNION ALL
            SELECT qu.location_id,'quote',false,qu.clock_at,false
            FROM quote_use qu
          ) u ON u.location_id=c.id
          GROUP BY c.id,c.created_at,c.erasable
        )
        """;

    /// <summary>A due location: not held and its clock at or before the cutoff.</summary>
    internal const string DuePredicate = "NOT s.held AND s.clock_at <= @due_cutoff";

    internal static readonly string CountSql = State(string.Empty) +
        $"""

        SELECT s.rule,
          count(*) FILTER (WHERE {DuePredicate})::integer,
          count(*) FILTER (WHERE NOT s.held AND s.clock_at > @due_cutoff AND s.clock_at <= @upcoming_cutoff)::integer,
          count(*) FILTER (WHERE {DuePredicate} AND NOT s.erasable)::integer
        FROM location_state s
        GROUP BY s.rule;
        """;

    internal static readonly string SelectLocationsSql = State(string.Empty) +
        $"""

        SELECT s.id
        FROM location_state s
        WHERE {DuePredicate} AND s.erasable
        ORDER BY s.id
        LIMIT @limit;
        """;

    internal const string LockQuotesSql =
        """
        SELECT q.id FROM pricing.quotes q
        WHERE q.owner_org_id=@org
          AND (q.origin_location_id = ANY(@locations) OR q.destination_location_id = ANY(@locations))
        ORDER BY q.id
        FOR SHARE OF q;
        """;

    internal const string LockOrdersSql =
        """
        SELECT o.id FROM orders.orders o
        WHERE o.owner_org_id=@org
          AND (o.origin_location_id = ANY(@locations) OR o.destination_location_id = ANY(@locations)
            OR EXISTS (
              SELECT 1 FROM pricing.quotes q
              WHERE q.id=o.quote_id
                AND (q.origin_location_id = ANY(@locations) OR q.destination_location_id = ANY(@locations))))
        ORDER BY o.id
        FOR SHARE OF o;
        """;

    internal const string LockLocationsSql =
        """
        SELECT l.id FROM locations.locations l
        WHERE l.owner_org_id=@org AND l.id = ANY(@locations)
        ORDER BY l.id
        FOR UPDATE OF l;
        """;

    internal static readonly string EraseSql = State(" AND l.id = ANY(@locations)") +
        $"""

        UPDATE locations.locations l
        SET address_ciphertext=NULL,contact_name_ciphertext=NULL,phone_ciphertext=NULL,email_ciphertext=NULL,
            notice_phone_ciphertext=NULL,notice_email_ciphertext=NULL,notice_key_version=NULL,pii_key_version=NULL,
            address_summary=@erased_summary,
            point=COALESCE(
              (SELECT public.ST_PointOnSurface(z.polygon) FROM locations.operating_zones z WHERE z.id=l.operating_zone_id),
              (SELECT public.ST_PointOnSurface(a.polygon) FROM locations.service_areas a WHERE a.id=l.service_area_id)),
            pii_erased_at=@erased_at
        FROM location_state s
        WHERE l.id=s.id AND l.owner_org_id=@org AND l.pii_erased_at IS NULL
          AND {DuePredicate} AND s.erasable
        RETURNING l.id,s.rule,s.clock_at;
        """;

    /// <summary>
    /// The records that reference the erased locations, with the role, rule and clock each audit row carries: orders
    /// (their own origin and destination and those of their quote) and quotes that never became an order.
    /// </summary>
    internal const string RecordsSql =
        $"""
        SELECT ref_use.location_id,'order',o.id,ref_use.code,
               CASE WHEN {PrivacyRetentionClockSql.OrderEnded} THEN 'SHIPMENT_ENDED' ELSE 'NO_ACTIVITY' END,
               {PrivacyRetentionClockSql.OrderContactClock}
        FROM orders.orders o
        LEFT JOIN pricing.quotes q ON q.id=o.quote_id
        CROSS JOIN LATERAL (VALUES
          (o.origin_location_id,'{OriginCode}'),(o.destination_location_id,'{DestinationCode}'),
          (q.origin_location_id,'{OriginCode}'),(q.destination_location_id,'{DestinationCode}')
        ) AS ref_use(location_id,code)
        WHERE o.owner_org_id=@org AND ref_use.location_id = ANY(@locations)
        UNION
        SELECT ref_use.location_id,'quote',q.id,ref_use.code,'UNUSED_QUOTE',q.created_at
        FROM pricing.quotes q
        CROSS JOIN LATERAL (VALUES
          (q.origin_location_id,'{OriginCode}'),(q.destination_location_id,'{DestinationCode}')
        ) AS ref_use(location_id,code)
        WHERE q.owner_org_id=@org AND ref_use.location_id = ANY(@locations)
          AND NOT EXISTS (SELECT 1 FROM orders.orders used WHERE used.quote_id=q.id);
        """;

    public static IReadOnlyList<string> StepRules { get; } = Array.AsReadOnly(new[]
    {
        PrivacyRetentionRules.ShipmentEnded,
        PrivacyRetentionRules.NoActivity,
        PrivacyRetentionRules.UnusedQuote,
        PrivacyRetentionRules.UnreferencedLocation,
    });

    public string Name => StepName;

    public int Order => 20;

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
        var erasable = counted.Values.Sum(value => value.Due - value.Skipped);
        if (request.DryRun || erasable == 0)
        {
            return Result(counted, erased, capped: false);
        }

        for (var batch = 0; batch < request.MaxBatches; batch++)
        {
            var outcome = await EraseBatchAsync(request.OrganizationId, dueCutoff, request.BatchSize, cancellationToken);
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
        IReadOnlyDictionary<string, (int Due, int Upcoming, int Skipped)> counted,
        IReadOnlyDictionary<string, int> erased,
        bool capped) =>
        new(
            StepRules.ToDictionary(
                rule => rule,
                rule => new PrivacyRetentionCounts(counted[rule].Due, counted[rule].Upcoming, erased[rule], counted[rule].Skipped),
                StringComparer.Ordinal),
            capped);

    private async Task<IReadOnlyDictionary<string, (int Due, int Upcoming, int Skipped)>> CountAsync(
        Guid organizationId,
        DateTimeOffset dueCutoff,
        DateTimeOffset upcomingCutoff,
        CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var transactions = scope.ServiceProvider.GetRequiredService<ITenantTransactionRunner<LocationsDbContext>>();
        // The system actor has no user: a fresh random identity names only this transaction's app.current_user_id.
        return await transactions.ExecuteAsync(
            new TenantDatabaseExecutionContext(Guid.NewGuid(), [organizationId]),
            async (dbContext, token) =>
            {
                var counts = StepRules.ToDictionary(rule => rule, _ => (Due: 0, Upcoming: 0, Skipped: 0), StringComparer.Ordinal);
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

                    counts[rule] = (reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3));
                }

                return (IReadOnlyDictionary<string, (int Due, int Upcoming, int Skipped)>)counts;
            },
            cancellationToken);
    }

    private async Task<(IReadOnlyDictionary<string, int> ErasedByRule, bool More)> EraseBatchAsync(
        Guid organizationId,
        DateTimeOffset dueCutoff,
        int batchSize,
        CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var transactions = scope.ServiceProvider.GetRequiredService<ITenantTransactionRunner<LocationsDbContext>>();
        var audit = scope.ServiceProvider.GetRequiredService<IAppendOnlyAuditWriter>();
        return await transactions.ExecuteAsync(
            new TenantDatabaseExecutionContext(Guid.NewGuid(), [organizationId]),
            async (dbContext, token) =>
            {
                var (connection, transaction) = Database(dbContext);
                var selected = new List<Guid>(batchSize + 1);
                await using (var select = Command(SelectLocationsSql, connection, transaction))
                {
                    AddOrganization(select, organizationId);
                    AddTimestamp(select, "due_cutoff", dueCutoff);
                    select.Parameters.Add(new NpgsqlParameter<int>("limit", NpgsqlDbType.Integer) { TypedValue = batchSize + 1 });
                    await using var reader = await select.ExecuteReaderAsync(token);
                    while (await reader.ReadAsync(token))
                    {
                        selected.Add(reader.GetGuid(0));
                    }
                }

                var more = selected.Count > batchSize;
                if (more)
                {
                    selected.RemoveAt(selected.Count - 1);
                }

                var erasedByRule = StepRules.ToDictionary(rule => rule, _ => 0, StringComparer.Ordinal);
                if (selected.Count == 0)
                {
                    return ((IReadOnlyDictionary<string, int>)erasedByRule, false);
                }

                var batch = selected.ToArray();
                foreach (var lockSql in new[] { LockQuotesSql, LockOrdersSql, LockLocationsSql })
                {
                    await using var lockRows = Command(lockSql, connection, transaction);
                    AddOrganization(lockRows, organizationId);
                    AddLocations(lockRows, batch);
                    await using var reader = await lockRows.ExecuteReaderAsync(token);
                    while (await reader.ReadAsync(token))
                    {
                    }
                }

                var erasedAt = timeProvider.GetUtcNow().ToUniversalTime();
                var erased = new Dictionary<Guid, (string Rule, DateTimeOffset Clock)>();
                await using (var erase = Command(EraseSql, connection, transaction))
                {
                    AddOrganization(erase, organizationId);
                    AddLocations(erase, batch);
                    AddTimestamp(erase, "due_cutoff", dueCutoff);
                    AddTimestamp(erase, "erased_at", erasedAt);
                    erase.Parameters.Add(new NpgsqlParameter<string>("erased_summary", NpgsqlDbType.Text)
                    {
                        TypedValue = DomainLocation.ErasedAddressSummary,
                    });
                    await using var reader = await erase.ExecuteReaderAsync(token);
                    while (await reader.ReadAsync(token))
                    {
                        erased[reader.GetGuid(0)] = (reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2));
                    }
                }

                if (erased.Count == 0)
                {
                    return ((IReadOnlyDictionary<string, int>)erasedByRule, more);
                }

                foreach (var (_, value) in erased)
                {
                    if (!erasedByRule.ContainsKey(value.Rule))
                    {
                        throw new InvalidOperationException("PRIVACY_RETENTION_RULE_UNKNOWN");
                    }

                    erasedByRule[value.Rule]++;
                }

                await WriteAuditAsync(connection, transaction, audit, organizationId, erased, erasedAt, token);
                return ((IReadOnlyDictionary<string, int>)erasedByRule, more);
            },
            cancellationToken);
    }

    /// <summary>
    /// One audit row per order, quote or unreferenced location that lost at least one location in this batch, in the
    /// erasure's transaction: the record's own rule and clock, the codes of the roles erased and how many locations.
    /// </summary>
    private async Task WriteAuditAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IAppendOnlyAuditWriter audit,
        Guid organizationId,
        IReadOnlyDictionary<Guid, (string Rule, DateTimeOffset Clock)> erased,
        DateTimeOffset occurredAt,
        CancellationToken cancellationToken)
    {
        var records = new SortedDictionary<(string Kind, Guid Id), AuditRecord>();
        var referenced = new HashSet<Guid>();
        await using (var command = Command(RecordsSql, connection, transaction))
        {
            AddOrganization(command, organizationId);
            AddLocations(command, erased.Keys.ToArray());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var location = reader.GetGuid(0);
                var key = (reader.GetString(1), reader.GetGuid(2));
                if (!records.TryGetValue(key, out var record))
                {
                    record = new AuditRecord(reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5));
                    records[key] = record;
                }

                record.Codes.Add(reader.GetString(3));
                record.Locations.Add(location);
                referenced.Add(location);
            }
        }

        foreach (var (location, value) in erased.OrderBy(pair => pair.Key))
        {
            if (!referenced.Contains(location))
            {
                var record = new AuditRecord(PrivacyRetentionRules.UnreferencedLocation, value.Clock);
                record.Codes.Add(LocationCode);
                record.Locations.Add(location);
                records[("location", location)] = record;
            }
        }

        foreach (var ((kind, id), record) in records)
        {
            var payload = PrivacyRetentionAuditPayload.Create(
                record.Rule,
                PrivacyRetentionTerms.ContactDays,
                record.Clock,
                record.Codes.ToArray(),
                new Dictionary<string, int>(StringComparer.Ordinal) { [CountName] = record.Locations.Count });
            await audit.WriteAsync(
                connection,
                transaction,
                new AuditEntry(
                    Guid.NewGuid(),
                    organizationId,
                    actorId: null,
                    PrivacyRetentionAuditActions.ContactErased,
                    kind,
                    id,
                    requestId: null,
                    redactor.Redact(payload),
                    occurredAt),
                cancellationToken);
        }
    }

    private static string State(string locationFilter) =>
        StateTemplate.Replace(LocationFilter, locationFilter, StringComparison.Ordinal);

    private static (NpgsqlConnection Connection, NpgsqlTransaction Transaction) Database(LocationsDbContext dbContext) =>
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

    private static void AddLocations(NpgsqlCommand command, Guid[] locations) =>
        command.Parameters.Add(new NpgsqlParameter<Guid[]>("locations", NpgsqlDbType.Array | NpgsqlDbType.Uuid)
        {
            TypedValue = locations,
        });

    /// <summary>The rule and clock of one audited record, the roles it lost and how many of its locations.</summary>
    private sealed record AuditRecord(string Rule, DateTimeOffset Clock)
    {
        public SortedSet<string> Codes { get; } = new(StringComparer.Ordinal);

        public HashSet<Guid> Locations { get; } = [];
    }
}
