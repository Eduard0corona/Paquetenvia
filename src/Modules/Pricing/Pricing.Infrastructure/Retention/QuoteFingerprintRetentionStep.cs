using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Paqueteria.Application.Privacy.Retention;
using Paqueteria.Application.Tenancy;
using Paqueteria.Infrastructure.Privacy.Retention;
using Paqueteria.Infrastructure.Tenancy;
using Pricing.Infrastructure.Persistence;

namespace Pricing.Infrastructure.Retention;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 step <c>pricing_quote_fingerprints</c> (AI-24 <c>privacy_retention.steps</c>; X13
/// "Borrarla también (Recommended)"): <c>pricing.quotes.input_hash</c>, an unkeyed SHA-256 of the quote request that
/// includes the name, phone, e-mail and address, is replaced by <see cref="ErasedInputHash"/> (32 zero bytes) once both
/// locations of its quote are erased. Nothing reads it after the quote is created. It runs after
/// <c>locations_contacts</c> (<see cref="Order"/>), so a quote whose locations were erased in a cycle loses its
/// fingerprint in the same cycle.
/// </summary>
/// <remarks>
/// A quote is counted under the rule of its record: <c>UNUSED_QUOTE</c> when no order references it, otherwise
/// <c>SHIPMENT_ENDED</c> or <c>NO_ACTIVITY</c> of its order (<see cref="PrivacyRetentionClockSql.OrderEnded"/>). It is
/// due as soon as both locations are erased, which already waited for the term and holds of every record that
/// references them, so nothing is ever upcoming or skipped. It writes no audit row of its own: the
/// <c>privacy.retention.contact_erased</c> row of that order or quote records the contact the value derives from (X11,
/// one line per shipment). One explicit Worker tenant transaction per batch of at most
/// <see cref="PrivacyRetentionStepRequest.BatchSize"/> quotes, with only the visited organization in
/// <c>app.current_org_ids</c>: it lists the due quotes, locks them <c>FOR UPDATE</c> in id order, holds their orders
/// <c>FOR SHARE</c> in their own statement, and replaces the value with the whole predicate checked again. It writes only
/// <c>pricing.quotes.input_hash</c>.
/// </remarks>
internal sealed class QuoteFingerprintRetentionStep(IServiceScopeFactory scopes) : IPrivacyRetentionStep
{
    public const string StepName = "pricing_quote_fingerprints";
    private const int CommandTimeoutSeconds = 30;
    private const string QuoteFilter = "/*quote_filter*/";

    /// <summary>The fixed value an erased fingerprint holds: 32 zero bytes, the length of a SHA-256.</summary>
    public static ReadOnlyMemory<byte> ErasedInputHash { get; } = new byte[32];

    /// <summary>
    /// The quotes of the visited owner (narrowed where <see cref="QuoteFilter"/> stands) whose fingerprint is still
    /// present and whose origin and destination are both erased, with the rule of their record.
    /// </summary>
    private const string CandidateTemplate =
        $$"""
        WITH candidate AS (
          SELECT q.id,
                 CASE
                   WHEN o.id IS NULL THEN 'UNUSED_QUOTE'
                   WHEN {{PrivacyRetentionClockSql.OrderEnded}} THEN 'SHIPMENT_ENDED'
                   ELSE 'NO_ACTIVITY'
                 END AS rule
          FROM pricing.quotes q
          LEFT JOIN orders.orders o ON o.quote_id=q.id
          WHERE q.owner_org_id=@org AND q.input_hash <> @erased_hash/*quote_filter*/
            AND EXISTS (
              SELECT 1 FROM locations.locations origin
              WHERE origin.id=q.origin_location_id AND origin.pii_erased_at IS NOT NULL)
            AND EXISTS (
              SELECT 1 FROM locations.locations destination
              WHERE destination.id=q.destination_location_id AND destination.pii_erased_at IS NOT NULL)
        )
        """;

    internal static readonly string CountSql = Candidates(string.Empty) +
        """

        SELECT c.rule,count(*)::integer FROM candidate c GROUP BY c.rule;
        """;

    internal static readonly string SelectQuotesSql = Candidates(string.Empty) +
        """

        SELECT c.id FROM candidate c ORDER BY c.id LIMIT @limit;
        """;

    internal const string LockQuotesSql =
        """
        SELECT q.id FROM pricing.quotes q
        WHERE q.owner_org_id=@org AND q.id = ANY(@quotes)
        ORDER BY q.id
        FOR UPDATE OF q;
        """;

    internal const string LockOrdersSql =
        """
        SELECT o.id FROM orders.orders o
        WHERE o.owner_org_id=@org AND o.quote_id = ANY(@quotes)
        ORDER BY o.id
        FOR SHARE OF o;
        """;

    internal static readonly string EraseSql = Candidates(" AND q.id = ANY(@quotes)") +
        """

        UPDATE pricing.quotes q
        SET input_hash=@erased_hash
        FROM candidate c
        WHERE q.id=c.id AND q.owner_org_id=@org AND q.input_hash <> @erased_hash
        RETURNING q.id,c.rule;
        """;

    public static IReadOnlyList<string> StepRules { get; } = Array.AsReadOnly(new[]
    {
        PrivacyRetentionRules.ShipmentEnded,
        PrivacyRetentionRules.NoActivity,
        PrivacyRetentionRules.UnusedQuote,
    });

    public string Name => StepName;

    public int Order => 30;

    public IReadOnlyList<string> Rules => StepRules;

    public async Task<PrivacyRetentionStepResult> RunAsync(
        PrivacyRetentionStepRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var due = await CountAsync(request.OrganizationId, cancellationToken);
        var erased = StepRules.ToDictionary(rule => rule, _ => 0, StringComparer.Ordinal);
        if (request.DryRun || due.Values.Sum() == 0)
        {
            return Result(due, erased, capped: false);
        }

        for (var batch = 0; batch < request.MaxBatches; batch++)
        {
            var outcome = await EraseBatchAsync(request.OrganizationId, request.BatchSize, cancellationToken);
            foreach (var (rule, count) in outcome.ErasedByRule)
            {
                erased[rule] += count;
            }

            if (!outcome.More)
            {
                return Result(due, erased, capped: false);
            }
        }

        return Result(due, erased, capped: true);
    }

    private static PrivacyRetentionStepResult Result(
        IReadOnlyDictionary<string, int> due,
        IReadOnlyDictionary<string, int> erased,
        bool capped) =>
        new(
            StepRules.ToDictionary(
                rule => rule,
                rule => new PrivacyRetentionCounts(due[rule], 0, erased[rule], 0),
                StringComparer.Ordinal),
            capped);

    private async Task<IReadOnlyDictionary<string, int>> CountAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var transactions = scope.ServiceProvider.GetRequiredService<ITenantTransactionRunner<PricingDbContext>>();
        // The system actor has no user: a fresh random identity names only this transaction's app.current_user_id.
        return await transactions.ExecuteAsync(
            new TenantDatabaseExecutionContext(Guid.NewGuid(), [organizationId]),
            async (dbContext, token) =>
            {
                var due = StepRules.ToDictionary(rule => rule, _ => 0, StringComparer.Ordinal);
                var (connection, transaction) = Database(dbContext);
                await using var command = Command(CountSql, connection, transaction);
                AddOrganization(command, organizationId);
                AddErasedHash(command);
                await using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                {
                    var rule = reader.GetString(0);
                    if (!due.ContainsKey(rule))
                    {
                        throw new InvalidOperationException("PRIVACY_RETENTION_RULE_UNKNOWN");
                    }

                    due[rule] = reader.GetInt32(1);
                }

                return (IReadOnlyDictionary<string, int>)due;
            },
            cancellationToken);
    }

    private async Task<(IReadOnlyDictionary<string, int> ErasedByRule, bool More)> EraseBatchAsync(
        Guid organizationId,
        int batchSize,
        CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var transactions = scope.ServiceProvider.GetRequiredService<ITenantTransactionRunner<PricingDbContext>>();
        return await transactions.ExecuteAsync(
            new TenantDatabaseExecutionContext(Guid.NewGuid(), [organizationId]),
            async (dbContext, token) =>
            {
                var (connection, transaction) = Database(dbContext);
                var selected = new List<Guid>(batchSize + 1);
                await using (var select = Command(SelectQuotesSql, connection, transaction))
                {
                    AddOrganization(select, organizationId);
                    AddErasedHash(select);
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
                foreach (var lockSql in new[] { LockQuotesSql, LockOrdersSql })
                {
                    await using var lockRows = Command(lockSql, connection, transaction);
                    AddOrganization(lockRows, organizationId);
                    AddQuotes(lockRows, batch);
                    await using var reader = await lockRows.ExecuteReaderAsync(token);
                    while (await reader.ReadAsync(token))
                    {
                    }
                }

                await using (var erase = Command(EraseSql, connection, transaction))
                {
                    AddOrganization(erase, organizationId);
                    AddErasedHash(erase);
                    AddQuotes(erase, batch);
                    await using var reader = await erase.ExecuteReaderAsync(token);
                    while (await reader.ReadAsync(token))
                    {
                        var rule = reader.GetString(1);
                        if (!erasedByRule.ContainsKey(rule))
                        {
                            throw new InvalidOperationException("PRIVACY_RETENTION_RULE_UNKNOWN");
                        }

                        erasedByRule[rule]++;
                    }
                }

                return ((IReadOnlyDictionary<string, int>)erasedByRule, more);
            },
            cancellationToken);
    }

    private static string Candidates(string quoteFilter) =>
        CandidateTemplate.Replace(QuoteFilter, quoteFilter, StringComparison.Ordinal);

    private static (NpgsqlConnection Connection, NpgsqlTransaction Transaction) Database(PricingDbContext dbContext) =>
        ((NpgsqlConnection)dbContext.Database.GetDbConnection(),
            (NpgsqlTransaction)dbContext.Database.CurrentTransaction!.GetDbTransaction());

    private static NpgsqlCommand Command(string sql, NpgsqlConnection connection, NpgsqlTransaction transaction) =>
        new(sql, connection, transaction) { CommandTimeout = CommandTimeoutSeconds };

    private static void AddOrganization(NpgsqlCommand command, Guid organizationId) =>
        command.Parameters.Add(new NpgsqlParameter<Guid>("org", NpgsqlDbType.Uuid) { TypedValue = organizationId });

    private static void AddErasedHash(NpgsqlCommand command) =>
        command.Parameters.Add(new NpgsqlParameter<byte[]>("erased_hash", NpgsqlDbType.Bytea)
        {
            TypedValue = ErasedInputHash.ToArray(),
        });

    private static void AddQuotes(NpgsqlCommand command, Guid[] quotes) =>
        command.Parameters.Add(new NpgsqlParameter<Guid[]>("quotes", NpgsqlDbType.Array | NpgsqlDbType.Uuid)
        {
            TypedValue = quotes,
        });
}
