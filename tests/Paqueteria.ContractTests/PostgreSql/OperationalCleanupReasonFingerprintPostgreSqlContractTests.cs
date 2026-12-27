using System.Collections.Concurrent;
using Custody.Application.Cleanup;
using Custody.Infrastructure.Cleanup;
using Incidents.Application.Incidents;
using Incidents.Domain;
using Incidents.Infrastructure;
using Incidents.Infrastructure.Incidents;
using Incidents.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orders.Application.Orders;
using Orders.Domain;
using Orders.Infrastructure;
using Orders.Infrastructure.Orders;
using Orders.Infrastructure.Persistence;
using Paqueteria.Application;
using Paqueteria.Application.Auditing;
using Paqueteria.ContractTests.PostgreSql.Fixtures;
using Paqueteria.Infrastructure.Auditing;
using Paqueteria.Infrastructure.Observability;
using Paqueteria.Infrastructure.Scheduling;
using Paqueteria.Infrastructure.Tenancy;

namespace Paqueteria.ContractTests.PostgreSql;

/// <summary>
/// X32 ("Pruebas y aviso (Recommended)"): the OPS-003 idempotency purge removes the stored request fingerprints that
/// carry a typed reason, the ORD-002 transition (<c>transitionOrder</c>) and the INC-001 incident rows
/// (<c>openIncident</c> with its description and <c>resolveIncident</c> with its reason), once they have expired and are
/// older than the fixed 72-hour floor, and keeps every other row, also when the backlog is larger than one cycle, after a
/// cycle that failed part way, after a Worker restart and after purged rows came back as a restore would bring them
/// (re-inserted inside the database; this is not an Azure point-in-time restore).
/// <para>
/// Every row is written by the real ORD-002 and INC-001 services with a fixed clock in the past and the real
/// idempotency lifetimes; larger backlogs are copies of those rows made inside the database. Every purge goes through
/// the real <see cref="IdempotencyKeyPurgeJob"/>, the real <see cref="PostgreSqlOperationalCleanupGateway"/> on the
/// Worker login and <c>security.purge_expired_idempotency_keys</c>. Assertions read aggregate counts only: no hash,
/// reason, key or identifier is printed, logged or compared outside the database.
/// </para>
/// <para>
/// The purge is global and the collection runs sequentially. Each test first removes, as the administrator, every row of
/// earlier tests that is eligible or would become eligible within the next 30 minutes, so the counts the job reports are
/// exactly the rows of the test.
/// </para>
/// </summary>
[Collection(PostgreSqlContractCollection.Name)]
[Trait("Category", "PostgreSqlContract")]
public sealed class OperationalCleanupReasonFingerprintPostgreSqlContractTests(PostgreSqlContractFixture fixture)
{
    // The scopes the services write; each test proves a service wrote exactly one row of its scope.
    private const string TransitionScope = "ORD-002:TRANSITION_ORDER";
    private const string OpenIncidentScope = "INC-001:OPEN_INCIDENT";
    private const string ResolveIncidentScope = "INC-001:RESOLVE_INCIDENT";
    private const string TransitionReason = "El cliente pidió cancelar por teléfono.";
    private const string IncidentDescription = "El destinatario no se encontraba en el domicilio.";
    private const string ResolutionReason = "El cliente confirmó una nueva ventana de entrega.";
    private const string IncidentKeyVersion = "x32-contract-v1";
    private const int DefaultLifetimeMinutes = 1_440;
    private const int MaximumLifetimeMinutes = 10_080;

    private static readonly TimeSpan PastFloor = TimeSpan.FromHours(100);
    private static readonly TimeSpan InsideFloor = TimeSpan.FromHours(48);
    private static readonly TimeSpan Recent = TimeSpan.FromHours(1);

    [PostgreSqlContractFact]
    public async Task Expired_reason_fingerprints_past_the_floor_are_purged_and_every_other_row_is_kept()
    {
        await IsolateFromEarlierTestsAsync();
        var anchor = DateTimeOffset.UtcNow;
        await using var scenarios = new ScenarioSet();
        var transitionPast = await TransitionAsync(scenarios, anchor - PastFloor, DefaultLifetimeMinutes);
        var transitionInside = await TransitionAsync(scenarios, anchor - InsideFloor, DefaultLifetimeMinutes);
        var transitionLongLived = await TransitionAsync(
            scenarios, anchor - PastFloor + TimeSpan.FromMinutes(1), MaximumLifetimeMinutes);
        var incidentPast = await IncidentAsync(scenarios, anchor - PastFloor + TimeSpan.FromMinutes(2));
        var incidentInside = await IncidentAsync(scenarios, anchor - InsideFloor + TimeSpan.FromMinutes(1));
        var incidentRecent = await IncidentAsync(scenarios, anchor - Recent);

        // The rows the services wrote: the transition row is the canonical SHA-256 of the request with its reason.
        foreach (var transition in new[] { transitionPast, transitionInside, transitionLongLived })
        {
            Assert.Equal(1, await CountAsync(transition.Scenario, TransitionScope));
            Assert.Equal(1, await CountWithHashAsync(transition.Scenario, TransitionScope, transition.RequestHash));
        }

        foreach (var incident in new[] { incidentPast, incidentInside, incidentRecent })
        {
            Assert.Equal(1, await CountAsync(incident, OpenIncidentScope));
            Assert.Equal(1, await CountAsync(incident, ResolveIncidentScope));
        }

        // Which rows the 72-hour floor and the expiry make eligible, before anything runs.
        Assert.Equal(1, await CountAsync(transitionPast.Scenario, TransitionScope, eligibleOnly: true));
        Assert.Equal(1, await CountAsync(incidentPast, OpenIncidentScope, eligibleOnly: true));
        Assert.Equal(1, await CountAsync(incidentPast, ResolveIncidentScope, eligibleOnly: true));
        Assert.Equal(0, await CountAsync(transitionInside.Scenario, TransitionScope, eligibleOnly: true));
        Assert.Equal(0, await CountAsync(transitionLongLived.Scenario, TransitionScope, eligibleOnly: true));
        foreach (var incident in new[] { incidentInside, incidentRecent })
        {
            Assert.Equal(0, await CountAsync(incident, OpenIncidentScope, eligibleOnly: true));
            Assert.Equal(0, await CountAsync(incident, ResolveIncidentScope, eligibleOnly: true));
        }

        // One cycle of the job exactly as the pilot runs it (P19: enabled, apply, contract defaults).
        var options = PilotOptions();
        Assert.Empty(OperationalCleanupOptions.Errors(options));
        var job = new PurgeJobHarness(new PostgreSqlOperationalCleanupGateway(fixture.WorkerDataSource, 30), options);
        var before = await TotalKeysAsync();
        var report = await job.RunCycleAsync();
        Assert.Equal(new CycleReport("drained", 1, 3), report);
        Assert.Equal(3, before - await TotalKeysAsync());

        Assert.Equal(0, await CountAsync(transitionPast.Scenario, TransitionScope));
        Assert.Equal(0, await CountWithHashAsync(transitionPast.Scenario, TransitionScope, transitionPast.RequestHash));
        Assert.Equal(0, await CountAsync(incidentPast, OpenIncidentScope));
        Assert.Equal(0, await CountAsync(incidentPast, ResolveIncidentScope));

        // Expired but younger than the floor, older than the floor but still live, and recent rows all stay.
        Assert.Equal(1, await CountWithHashAsync(transitionInside.Scenario, TransitionScope, transitionInside.RequestHash));
        Assert.Equal(1, await CountWithHashAsync(transitionLongLived.Scenario, TransitionScope, transitionLongLived.RequestHash));
        foreach (var incident in new[] { incidentInside, incidentRecent })
        {
            Assert.Equal(1, await CountAsync(incident, OpenIncidentScope));
            Assert.Equal(1, await CountAsync(incident, ResolveIncidentScope));
        }

        // The next cycle finds nothing: a repeated cycle never counts or deletes a row twice.
        Assert.Equal(new CycleReport("drained", 1, 0), await job.RunCycleAsync());
        Assert.Equal(before - 3, await TotalKeysAsync());
    }

    [PostgreSqlContractFact]
    public async Task A_backlog_larger_than_the_cycle_cap_is_left_for_the_next_cycle_oldest_first_across_scopes()
    {
        await IsolateFromEarlierTestsAsync();
        var anchor = DateTimeOffset.UtcNow;
        await using var scenarios = new ScenarioSet();
        var transition = await TransitionAsync(scenarios, anchor - PastFloor, DefaultLifetimeMinutes);
        var incident = await IncidentAsync(scenarios, anchor - PastFloor + TimeSpan.FromMinutes(1));
        var keptInside = await TransitionAsync(scenarios, anchor - InsideFloor, DefaultLifetimeMinutes);
        var keptLongLived = await TransitionAsync(
            scenarios, anchor - PastFloor + TimeSpan.FromMinutes(3), MaximumLifetimeMinutes);
        var keptRecent = await IncidentAsync(scenarios, anchor - Recent);

        // 6,000 transition rows, 2 openings and 4,001 resolutions: 10,003 eligible rows, three more than the
        // 10 x 1,000 rows one pilot cycle may delete. Copies are made in the database from the rows the services wrote.
        await CopyAsync(transition.Scenario, TransitionScope, 5_999);
        await CopyAsync(incident, OpenIncidentScope, 1);
        await CopyAsync(incident, ResolveIncidentScope, 4_000);
        Assert.Equal(6_000, await CountAsync(transition.Scenario, TransitionScope, eligibleOnly: true));
        Assert.Equal(2, await CountAsync(incident, OpenIncidentScope, eligibleOnly: true));
        Assert.Equal(4_001, await CountAsync(incident, ResolveIncidentScope, eligibleOnly: true));
        var kept = await KeptStateAsync(keptInside.Scenario, keptLongLived.Scenario, keptRecent);

        var options = PilotOptions();
        var cap = options.IdempotencyKeys.BatchSize * options.IdempotencyKeys.MaxBatchesPerCycle;
        Assert.Equal(10_000, cap);
        var job = new PurgeJobHarness(new PostgreSqlOperationalCleanupGateway(fixture.WorkerDataSource, 30), options);

        // The first cycle stops at its cap and says so; the oldest rows go first, whatever their scope.
        var before = await TotalKeysAsync();
        Assert.Equal(new CycleReport("capped", 10, cap), await job.RunCycleAsync());
        Assert.Equal(cap, before - await TotalKeysAsync());
        Assert.Equal(0, await CountAsync(transition.Scenario, TransitionScope));
        Assert.Equal(0, await CountAsync(incident, OpenIncidentScope));
        Assert.Equal(3, await CountAsync(incident, ResolveIncidentScope, eligibleOnly: true));
        await AssertKeptAsync(kept, keptInside.Scenario, keptLongLived.Scenario, keptRecent);

        // The next cycle, 15 minutes later in the pilot, finishes the rest and nothing else.
        Assert.Equal(new CycleReport("drained", 1, 3), await job.RunCycleAsync());
        Assert.Equal(cap + 3, before - await TotalKeysAsync());
        Assert.Equal(0, await CountAsync(incident, ResolveIncidentScope));
        await AssertKeptAsync(kept, keptInside.Scenario, keptLongLived.Scenario, keptRecent);
    }

    [PostgreSqlContractFact]
    public async Task A_cycle_that_fails_part_way_a_restart_and_a_restore_lose_nothing_and_count_nothing_twice()
    {
        await IsolateFromEarlierTestsAsync();
        var anchor = DateTimeOffset.UtcNow;
        await using var scenarios = new ScenarioSet();
        var transition = await TransitionAsync(scenarios, anchor - PastFloor, DefaultLifetimeMinutes);
        var incident = await IncidentAsync(scenarios, anchor - PastFloor + TimeSpan.FromMinutes(1));
        var keptInside = await TransitionAsync(scenarios, anchor - InsideFloor, DefaultLifetimeMinutes);
        var keptLongLived = await TransitionAsync(
            scenarios, anchor - PastFloor + TimeSpan.FromMinutes(3), MaximumLifetimeMinutes);
        var keptRecent = await IncidentAsync(scenarios, anchor - Recent);

        // Eleven eligible rows with distinct expiry instants, oldest first: 5 transitions, 3 openings, 3 resolutions.
        await CopyAsync(transition.Scenario, TransitionScope, 4);
        await CopyAsync(incident, OpenIncidentScope, 2);
        await CopyAsync(incident, ResolveIncidentScope, 2);
        var eligibleScenarios = new[] { transition.Scenario, incident };
        Assert.Equal(11, await CountEligibleAsync(eligibleScenarios));
        var kept = await KeptStateAsync(keptInside.Scenario, keptLongLived.Scenario, keptRecent);
        var options = PilotOptions(batchSize: 2, maxBatchesPerCycle: 10);

        // A restore is simulated, not performed: the eligible rows are copied, inside the database, to a session-local
        // table and re-inserted in step 4. No Azure point-in-time restore runs here.
        await using var backup = await OpenAdminSessionAsync();
        await ExecuteAsync(
            backup,
            """
            CREATE TEMP TABLE x32_backup AS
            SELECT * FROM platform.idempotency_keys
            WHERE owner_org_id = ANY(@orgs)
              AND expires_at < clock_timestamp() AND created_at < clock_timestamp() - interval '72 hours';
            """,
            ("orgs", eligibleScenarios.Select(scenario => scenario.OrganizationId).ToArray()));

        // 1. The Worker fails after two committed batches: those four deletions stay, nothing else changes.
        var real = new PostgreSqlOperationalCleanupGateway(fixture.WorkerDataSource, 30);
        var failing = new PurgeJobHarness(new FailingGateway(real, failOnCall: 3), options);
        var before = await TotalKeysAsync();
        await Assert.ThrowsAsync<InjectedPurgeFailure>(failing.RunCycleAsync);
        Assert.Equal("unexpected", failing.LastErrorClass());
        Assert.Equal(4, before - await TotalKeysAsync());
        Assert.Equal(7, await CountEligibleAsync(eligibleScenarios));
        Assert.Equal(1, await CountAsync(transition.Scenario, TransitionScope));

        // 2. A batch fails inside PostgreSQL: another session holds the third oldest row (and only that row, so the
        //    rows before it stay free) and the command times out. The first batch commits; the failed batch rolls
        //    back whole, so its other row is not deleted either.
        await using (var holder = await fixture.AdminDataSource.OpenConnectionAsync())
        {
            await using var lockTransaction = await holder.BeginTransactionAsync();
            await using (var lockRow = new NpgsqlCommand(
                """
                WITH third AS (
                  SELECT owner_org_id, scope, idempotency_key FROM platform.idempotency_keys
                  WHERE owner_org_id = ANY(@orgs)
                    AND expires_at < clock_timestamp() AND created_at < clock_timestamp() - interval '72 hours'
                  ORDER BY expires_at OFFSET 2 LIMIT 1)
                SELECT 1 FROM platform.idempotency_keys k JOIN third USING (owner_org_id, scope, idempotency_key)
                FOR UPDATE OF k;
                """,
                holder,
                lockTransaction))
            {
                lockRow.Parameters.AddWithValue("orgs", eligibleScenarios.Select(scenario => scenario.OrganizationId).ToArray());
                Assert.Equal(1, await lockRow.ExecuteScalarAsync());
            }

            var timingOut = new PurgeJobHarness(
                new PostgreSqlOperationalCleanupGateway(fixture.WorkerDataSource, commandTimeoutSeconds: 1),
                options);
            before = await TotalKeysAsync();
            await Assert.ThrowsAnyAsync<NpgsqlException>(timingOut.RunCycleAsync);
            Assert.NotNull(timingOut.LastErrorClass());
            await lockTransaction.RollbackAsync();
        }

        Assert.Equal(2, before - await TotalKeysAsync());
        Assert.Equal(5, await CountEligibleAsync(eligibleScenarios));
        Assert.Equal(0, await CountAsync(transition.Scenario, TransitionScope));
        Assert.Equal(2, await CountAsync(incident, OpenIncidentScope));
        Assert.Equal(3, await CountAsync(incident, ResolveIncidentScope));

        // 3. After a restart (a new job, gateway and pool user, no state carried over) the next cycle deletes exactly
        //    the five rows left: nothing the failed cycles deleted is counted again.
        var restarted = new PurgeJobHarness(new PostgreSqlOperationalCleanupGateway(fixture.WorkerDataSource, 30), options);
        before = await TotalKeysAsync();
        Assert.Equal(new CycleReport("drained", 3, 5), await restarted.RunCycleAsync());
        Assert.Equal(5, before - await TotalKeysAsync());
        Assert.Equal(0, await CountEligibleAsync(eligibleScenarios));
        await AssertKeptAsync(kept, keptInside.Scenario, keptLongLived.Scenario, keptRecent);

        // 4. The eleven purged rows come back, as after a restore (re-inserted). The purge keeps no watermark, so the next cycle finds and
        //    deletes all of them again, and the kept rows are still untouched.
        Assert.Equal(11, await ExecuteAsync(backup, "INSERT INTO platform.idempotency_keys SELECT * FROM x32_backup;"));
        Assert.Equal(11, await CountEligibleAsync(eligibleScenarios));
        before = await TotalKeysAsync();
        Assert.Equal(new CycleReport("drained", 6, 11), await restarted.RunCycleAsync());
        Assert.Equal(11, before - await TotalKeysAsync());
        Assert.Equal(0, await CountEligibleAsync(eligibleScenarios));
        await AssertKeptAsync(kept, keptInside.Scenario, keptLongLived.Scenario, keptRecent);
    }

    [PostgreSqlContractFact]
    public async Task The_scheduler_writes_a_4602_line_for_every_purge_cycle_and_resumes_after_a_failed_one()
    {
        await IsolateFromEarlierTestsAsync();
        var anchor = DateTimeOffset.UtcNow;
        await using var scenarios = new ScenarioSet();
        var transition = await TransitionAsync(scenarios, anchor - PastFloor, DefaultLifetimeMinutes);
        var incident = await IncidentAsync(scenarios, anchor - PastFloor + TimeSpan.FromMinutes(1));
        var eligibleScenarios = new[] { transition.Scenario, incident };
        Assert.Equal(3, await CountEligibleAsync(eligibleScenarios));

        // The Worker's scheduler and job, one-second interval; the first batch of the first cycle fails.
        var options = PilotOptions(pollIntervalSeconds: 1);
        var job = new PurgeJobHarness(
            new FailingGateway(new PostgreSqlOperationalCleanupGateway(fixture.WorkerDataSource, 30), failOnCall: 1),
            options);
        var schedulerLog = new CapturingLogger<PeriodicJobScheduler>();
        var scheduler = new PeriodicJobScheduler(TimeProvider.System, schedulerLog);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var run = scheduler.RunAsync(job.Job, stop.Token);

        var cycles = new List<CapturingLogger<PeriodicJobScheduler>.Entry>();
        while (!stop.IsCancellationRequested)
        {
            cycles = [.. schedulerLog.Entries.Where(entry => entry.EventId.Id == TelemetryEvents.ScheduledJobCycle.Id)];
            if (cycles.Any(entry => Equals(entry.Values["Outcome"], "success")) &&
                await CountEligibleAsync(eligibleScenarios) == 0)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        await stop.CancelAsync();
        await run;

        Assert.True(cycles.Count >= 2, "a failed cycle and a successful one");
        Assert.All(cycles, entry =>
        {
            Assert.Equal(TelemetryEvents.ScheduledJobCycle.Name, entry.EventId.Name);
            Assert.Equal(IdempotencyKeyPurgeJob.JobName, entry.Values["Job"]);
            Assert.Equal(["DurationMs", "Job", "Outcome"], entry.Values.Keys.Order(StringComparer.Ordinal));
        });
        Assert.Equal("failure", cycles[0].Values["Outcome"]);
        Assert.Equal(LogLevel.Error, cycles[0].Level);
        Assert.Equal("success", cycles[1].Values["Outcome"]);
        Assert.Equal(LogLevel.Information, cycles[1].Level);
        Assert.Equal(0, await CountEligibleAsync(eligibleScenarios));
        Assert.Equal(new CycleReport("drained", 1, 3), job.Reports().Single(report => report.Rows > 0));
    }

    // ------------------------------------------------------------------------------------------- the job

    private static OperationalCleanupOptions PilotOptions(
        int batchSize = 1_000,
        int maxBatchesPerCycle = 10,
        int pollIntervalSeconds = 900)
    {
        var options = new OperationalCleanupOptions();
        Assert.Equal(1_000, options.IdempotencyKeys.BatchSize);
        Assert.Equal(10, options.IdempotencyKeys.MaxBatchesPerCycle);
        Assert.Equal(900, options.IdempotencyKeys.PollIntervalSeconds);
        options.IdempotencyKeys.Enabled = true;
        options.IdempotencyKeys.DryRun = false;
        options.IdempotencyKeys.BatchSize = batchSize;
        options.IdempotencyKeys.MaxBatchesPerCycle = maxBatchesPerCycle;
        options.IdempotencyKeys.PollIntervalSeconds = pollIntervalSeconds;
        return options;
    }

    private sealed record CycleReport(string Outcome, long Batches, long Rows);

    /// <summary>
    /// The real <see cref="IdempotencyKeyPurgeJob"/> with its own telemetry and a capturing logger, which is how a test
    /// reads what one cycle reported: the job's cycle line carries the outcome, the batches and the row count only.
    /// </summary>
    private sealed class PurgeJobHarness
    {
        private readonly CapturingLogger<IdempotencyKeyPurgeJob> _log = new();

        public PurgeJobHarness(IOperationalCleanupGateway gateway, OperationalCleanupOptions options)
        {
            Job = new IdempotencyKeyPurgeJob(
                gateway,
                Options.Create(options),
                new OperationalCleanupTelemetry(),
                TimeProvider.System,
                _log);
        }

        public IdempotencyKeyPurgeJob Job { get; }

        public async Task<CycleReport> RunCycleAsync()
        {
            var seen = _log.Entries.Count;
            await Job.RunOnceAsync(CancellationToken.None);
            var lines = _log.Entries.Skip(seen).ToList();

            // A drained cycle that deleted nothing writes no cycle line; every other cycle writes exactly one.
            if (lines.Count == 0)
            {
                return new CycleReport("drained", 1, 0);
            }

            var line = Assert.Single(lines);
            Assert.Equal(LogLevel.Information, line.Level);
            Assert.Equal("idempotency_keys", line.Values["Job"]);
            Assert.Equal(false, line.Values["DryRun"]);
            return ToReport(line);
        }

        public IEnumerable<CycleReport> Reports() =>
            _log.Entries.Where(entry => entry.Level == LogLevel.Information).Select(ToReport);

        public string? LastErrorClass() =>
            _log.Entries.LastOrDefault(entry => entry.Level == LogLevel.Error)?.Values["ErrorClass"] as string;

        private static CycleReport ToReport(CapturingLogger<IdempotencyKeyPurgeJob>.Entry line) =>
            new(
                (string)line.Values["Outcome"]!,
                Convert.ToInt64(line.Values["Batches"], System.Globalization.CultureInfo.InvariantCulture),
                Convert.ToInt64(line.Values["Rows"], System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>Records each log call's level, event id and structured values, without formatting the message.</summary>
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<Entry> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (state is IReadOnlyList<KeyValuePair<string, object?>> pairs)
            {
                foreach (var (key, value) in pairs.Where(pair => pair.Key != "{OriginalFormat}"))
                {
                    values[key] = value;
                }
            }

            Entries.Enqueue(new Entry(logLevel, eventId, values));
        }

        public sealed record Entry(LogLevel Level, EventId EventId, IReadOnlyDictionary<string, object?> Values);
    }

    /// <summary>Delegates to the real gateway and throws instead on one call, before it reaches the database.</summary>
    private sealed class FailingGateway(IOperationalCleanupGateway inner, int failOnCall) : IOperationalCleanupGateway
    {
        private int _calls;

        public Task<int> PurgeExpiredIdempotencyKeysAsync(
            DateTimeOffset expiredBefore,
            int batchSize,
            bool dryRun,
            CancellationToken cancellationToken) =>
            Interlocked.Increment(ref _calls) == failOnCall
                ? throw new InjectedPurgeFailure()
                : inner.PurgeExpiredIdempotencyKeysAsync(expiredBefore, batchSize, dryRun, cancellationToken);

        public Task<int> ExpireProofUploadSessionsAsync(int batchSize, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<int> PurgeBffSessionsAsync(int batchSize, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class InjectedPurgeFailure() : Exception("Injected failure between two purge batches.");

    // ---------------------------------------------------------------------------- rows written by the services

    private sealed record TransitionRow(SyntheticOrderScenario Scenario, byte[] RequestHash);

    /// <summary>
    /// A DRAFT order cancelled through the real ORD-002 service with a typed reason, at <paramref name="occurredAt"/>,
    /// with the given idempotency lifetime: one <c>ORD-002:TRANSITION_ORDER</c> row created at that instant.
    /// </summary>
    private async Task<TransitionRow> TransitionAsync(
        ScenarioSet scenarios,
        DateTimeOffset occurredAt,
        int lifetimeMinutes)
    {
        var scenario = await scenarios.AddAsync(fixture, "DRAFT");
        var command = new TransitionOrderCommand(
            scenario.UserId,
            scenario.OrganizationId,
            $"x32-transition-{Guid.NewGuid():N}",
            scenario.OrderId,
            OrderStatus.Cancelled.ToContractValue(),
            TransitionReason,
            1,
            null,
            true,
            "synthetic-request-id");
        var state = new TenantDatabaseExecutionState();
        var dbOptions = new DbContextOptionsBuilder<OrdersDbContext>()
            .UseNpgsql(fixture.AppDataSource, postgres => postgres.EnableRetryOnFailure())
            .AddInterceptors(new TenantTransactionGuardInterceptor(state), new TenantSaveChangesGuardInterceptor(state))
            .Options;
        await using var context = new OrdersDbContext(dbOptions, state);
        var service = new PostgreSqlOrderTransitionService(
            new TenantTransactionContext<OrdersDbContext>(context, state),
            new PostgreSqlOrderTransitionAuthorizationReader(),
            new PostgreSqlOrderTransitionReplayAuthorizationReader(),
            new PostgreSqlOrderQuoteAcceptanceGuardReader(),
            new PostgreSqlOrderAssignmentGuardReader(Options.Create(OrderAttemptCustodyPostgreSqlContractTests.EligibilityOptions())),
            new PostgreSqlOrderProofGuardReader(),
            new PostgreSqlOrderCustodyGuardReader(),
            new PostgreSqlOrderIncidentGuardReader(),
            new PostgreSqlOrderCodGuardReader(),
            new OrderTransitionAuthorizer(),
            new OrderTransitionGuardRegistry(),
            new PostgreSqlAppendOnlyAuditWriter(state),
            new AuditPayloadRedactor(),
            new NoOpOrderTransitionFailureInjector(),
            Options.Create(new OrdersOptions
            {
                Provider = OrdersProviderKind.PostgreSql,
                CommandTimeoutSeconds = 30,
                IdempotencyLifetimeMinutes = lifetimeMinutes,
                ClaimWindowHours = 72,
                TransitionMetadataMaximumBytes = OrderTransitionInputPolicy.DefaultMaximumMetadataUtf8Bytes,
            }),
            new FixedClock(occurredAt),
            new DeterministicMockOrderTransitionReasonProtector());
        var result = await service.TransitionAsync(command, CancellationToken.None);
        Assert.Equal(OrderStatus.Cancelled.ToContractValue(), result.Status);

        Assert.True(OrderTransitionInputPolicy.TryNormalizeMetadata(
            null,
            default,
            OrderStatus.Cancelled,
            OrderTransitionInputPolicy.DefaultMaximumMetadataUtf8Bytes,
            out var metadata));
        return new TransitionRow(scenario, OrderTransitionCanonicalizer.ComputeSha256(command, OrderStatus.Cancelled, metadata));
    }

    /// <summary>
    /// An incident opened with a description and resolved with a typed reason through the real INC-001 service, at
    /// <paramref name="openedAt"/> and one minute later: one <c>INC-001:OPEN_INCIDENT</c> and one
    /// <c>INC-001:RESOLVE_INCIDENT</c> row, each kept for the service's fixed 24 hours.
    /// </summary>
    private async Task<SyntheticOrderScenario> IncidentAsync(ScenarioSet scenarios, DateTimeOffset openedAt)
    {
        var scenario = await scenarios.AddAsync(fixture, "DELIVERING");
        var proof = await InsertProofAsync(scenario);
        IncidentResult opened;
        await using (var opening = CreateIncidentService(openedAt))
        {
            opened = await opening.Service.OpenAsync(
                new OpenIncidentCommand(
                    scenario.UserId,
                    scenario.OrganizationId,
                    MfaSatisfied: true,
                    $"x32-open-{Guid.NewGuid():N}",
                    scenario.OrderId,
                    "FAILED_DELIVERY_ATTEMPT",
                    IncidentContract.Medium,
                    IncidentDescription,
                    IncidentContract.RecipientAbsent,
                    IncidentContract.Rescheduled,
                    openedAt.AddMinutes(-5),
                    [proof],
                    "synthetic-request-id"),
                CancellationToken.None);
        }

        await using (var resolving = CreateIncidentService(openedAt.AddMinutes(1)))
        {
            var resolved = await resolving.Service.ResolveAsync(
                new ResolveIncidentCommand(
                    scenario.UserId,
                    scenario.OrganizationId,
                    MfaSatisfied: false,
                    $"x32-resolve-{Guid.NewGuid():N}",
                    opened.Id,
                    IncidentContract.Resolved,
                    ResolutionReason,
                    "synthetic-request-id"),
                CancellationToken.None);
            Assert.Equal(IncidentContract.Resolved, resolved.Status);
        }

        return scenario;
    }

    private IncidentServiceScope CreateIncidentService(DateTimeOffset now)
    {
        var state = new TenantDatabaseExecutionState();
        var options = new DbContextOptionsBuilder<IncidentsDbContext>()
            .UseNpgsql(fixture.AppDataSource, postgres => postgres.EnableRetryOnFailure())
            .AddInterceptors(new TenantTransactionGuardInterceptor(state), new TenantSaveChangesGuardInterceptor(state))
            .Options;
        var context = new IncidentsDbContext(options, state);
        var service = new PostgreSqlIncidentService(
            new TenantTransactionContext<IncidentsDbContext>(context, state),
            new PostgreSqlAppendOnlyAuditWriter(state),
            new AuditPayloadRedactor(),
            new DeterministicMockIncidentPiiProtector(IncidentKeyVersion),
            Options.Create(new IncidentsOptions
            {
                PiiProtector = IncidentPiiProtectorKind.Mock,
                PiiKeyVersion = IncidentKeyVersion,
            }),
            new FixedClock(now));
        return new IncidentServiceScope(context, service);
    }

    private sealed class IncidentServiceScope(IncidentsDbContext context, IIncidentService service) : IAsyncDisposable
    {
        public IIncidentService Service { get; } = service;

        public ValueTask DisposeAsync() => context.DisposeAsync();
    }

    private sealed class FixedClock(DateTimeOffset utcNow) : IClock
    {
        public DateTimeOffset UtcNow { get; } = utcNow;
    }

    private static async Task<Guid> InsertProofAsync(SyntheticOrderScenario scenario)
    {
        var uploadId = Guid.NewGuid();
        var proofId = Guid.NewGuid();
        await scenario.ExecuteAdminAsync(
            """
            INSERT INTO custody.proof_upload_sessions(
              id,order_id,owner_org_id,requested_by,object_key_quarantine,expected_content_type,maximum_bytes,status,expires_at)
            VALUES (@upload,@order,@org,@user,@quarantine,'image/jpeg',1024,'READY',clock_timestamp()+interval '1 day');
            INSERT INTO custody.proofs(
              id,order_id,owner_org_id,upload_session_id,proof_type,object_key,sha256,content_type,size_bytes,captured_at,created_by)
            VALUES (@proof,@order,@org,@upload,'DELIVERY_PHOTO',@object_key,
              decode(repeat('04',32),'hex'),'image/jpeg',100,clock_timestamp(),@user);
            """,
            SyntheticOrderScenario.P("upload", uploadId),
            SyntheticOrderScenario.P("proof", proofId),
            SyntheticOrderScenario.P("order", scenario.OrderId),
            SyntheticOrderScenario.P("org", scenario.OrganizationId),
            SyntheticOrderScenario.P("user", scenario.UserId),
            SyntheticOrderScenario.P("quarantine", $"quarantine/x32/{uploadId:N}"),
            SyntheticOrderScenario.P("object_key", $"proofs/x32/{uploadId:N}"));
        return proofId;
    }

    /// <summary>Every scenario of a test, disposed (with all its rows) at the end of the test.</summary>
    private sealed class ScenarioSet : IAsyncDisposable
    {
        private readonly List<SyntheticOrderScenario> _scenarios = [];

        public async Task<SyntheticOrderScenario> AddAsync(PostgreSqlContractFixture fixture, string orderStatus)
        {
            var scenario = new SyntheticOrderScenario(fixture);
            _scenarios.Add(scenario);
            await scenario.InitializeAsync(orderStatus);
            return scenario;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var scenario in _scenarios)
            {
                await scenario.DisposeAsync();
            }
        }
    }

    // --------------------------------------------------------------------------------- aggregate counts only

    /// <summary>
    /// Removes the rows of earlier tests that are eligible now or within 30 minutes, so the purge, which is global,
    /// sees only the rows of this test while it runs.
    /// </summary>
    private async Task IsolateFromEarlierTestsAsync()
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            """
            DELETE FROM platform.idempotency_keys
            WHERE created_at < clock_timestamp() - interval '72 hours' + interval '30 minutes'
              AND expires_at < clock_timestamp() + interval '30 minutes';
            """);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Copies every row of one scenario and scope inside the database, each copy expiring a microsecond earlier.</summary>
    private async Task CopyAsync(SyntheticOrderScenario scenario, string scope, int copies)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            """
            INSERT INTO platform.idempotency_keys(
              owner_org_id,scope,idempotency_key,request_hash,response_status,response_body,resource_id,created_at,expires_at)
            SELECT k.owner_org_id,k.scope,'x32-copy-' || g || '-' || k.idempotency_key,k.request_hash,k.response_status,
              k.response_body,k.resource_id,k.created_at,k.expires_at - g * interval '1 microsecond'
            FROM platform.idempotency_keys k CROSS JOIN generate_series(1,@copies) g
            WHERE k.owner_org_id=@org AND k.scope=@scope;
            """);
        command.Parameters.AddWithValue("org", scenario.OrganizationId);
        command.Parameters.AddWithValue("scope", scope);
        command.Parameters.AddWithValue("copies", copies);
        Assert.Equal(copies, await command.ExecuteNonQueryAsync());
    }

    private Task<long> CountAsync(SyntheticOrderScenario scenario, string scope, bool eligibleOnly = false) =>
        ScalarAsync(
            """
            SELECT count(*) FROM platform.idempotency_keys
            WHERE owner_org_id=@org AND scope=@scope
              AND (NOT @eligible OR (expires_at < clock_timestamp() AND created_at < clock_timestamp() - interval '72 hours'));
            """,
            ("org", scenario.OrganizationId), ("scope", scope), ("eligible", eligibleOnly));

    private Task<long> CountWithHashAsync(SyntheticOrderScenario scenario, string scope, byte[] requestHash) =>
        ScalarAsync(
            "SELECT count(*) FROM platform.idempotency_keys WHERE owner_org_id=@org AND scope=@scope AND request_hash=@hash;",
            ("org", scenario.OrganizationId), ("scope", scope), ("hash", requestHash));

    private Task<long> CountEligibleAsync(IEnumerable<SyntheticOrderScenario> scenarios) =>
        ScalarAsync(
            """
            SELECT count(*) FROM platform.idempotency_keys
            WHERE owner_org_id = ANY(@orgs)
              AND expires_at < clock_timestamp() AND created_at < clock_timestamp() - interval '72 hours';
            """,
            ("orgs", scenarios.Select(scenario => scenario.OrganizationId).ToArray()));

    private Task<long> TotalKeysAsync() => ScalarAsync("SELECT count(*) FROM platform.idempotency_keys;");

    private sealed record KeptState(long Rows, string Digest);

    /// <summary>
    /// The number of kept rows and an md5 over them, computed by the database. The digest is only compared, never
    /// printed (<see cref="AssertKeptAsync"/>): it shows that no kept row was deleted or rewritten without exposing any.
    /// </summary>
    private async Task<KeptState> KeptStateAsync(params SyntheticOrderScenario[] scenarios)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(
            """
            SELECT count(*), md5(COALESCE(string_agg(to_jsonb(k)::text, '|' ORDER BY k.scope, k.idempotency_key), ''))
            FROM platform.idempotency_keys k WHERE k.owner_org_id = ANY(@orgs);
            """);
        command.Parameters.AddWithValue("orgs", scenarios.Select(scenario => scenario.OrganizationId).ToArray());
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new KeptState(reader.GetInt64(0), reader.GetString(1));
    }

    private async Task AssertKeptAsync(KeptState expected, params SyntheticOrderScenario[] scenarios)
    {
        var actual = await KeptStateAsync(scenarios);
        Assert.Equal(expected.Rows, actual.Rows);
        Assert.True(
            string.Equals(expected.Digest, actual.Digest, StringComparison.Ordinal),
            "a kept idempotency row was rewritten");
    }

    private async Task<long> ScalarAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = fixture.AdminDataSource.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>A dedicated, unpooled administrator session: its temporary table ends with it.</summary>
    private async Task<NpgsqlConnection> OpenAdminSessionAsync()
    {
        var connection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(fixture.DeploymentConnectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<int> ExecuteAsync(
        NpgsqlConnection connection,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return await command.ExecuteNonQueryAsync();
    }
}
