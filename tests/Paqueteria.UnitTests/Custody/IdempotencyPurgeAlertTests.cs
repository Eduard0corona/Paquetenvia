using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Custody.Application.Cleanup;
using Custody.Infrastructure.Cleanup;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using Paqueteria.Application.Scheduling;
using Paqueteria.Infrastructure.Observability;
using Paqueteria.Infrastructure.Scheduling;

namespace Paqueteria.UnitTests.Custody;

/// <summary>
/// IDEMPOTENCY-PURGE-ALARM-2026-12-27 (owner answers X32, "Pruebas y aviso (Recommended)", and X33, "Regla propia, 0.55
/// USD al mes (Recommended)"): the pilot alert <c>sqr-pv-pilot-idempotency-purge</c>
/// (<c>deploy/azure/pilot/observability.bicep</c>) reads the ScheduledJobCycle (4602) lines of job
/// <c>operations.cleanup.idempotency-keys</c> and fires when none of them says <c>success</c> in one hour. Nothing here
/// changes the job: the test runs the real purge job under the real scheduler, formats its lines the way the Worker
/// writes them, and checks that the literals the alert query matches are the ones those lines carry.
/// </summary>
public sealed partial class IdempotencyPurgeAlertTests
{
    [Fact]
    public async Task The_pilot_alert_matches_the_json_console_lines_of_a_quiet_cycle_and_a_failed_one()
    {
        // As src/Paqueteria.Worker/Program.cs writes them: the JSON console with its defaults, behind the OBS-003
        // trace-correlated logger factory, under the ADR-034 scheduler. The first cycle finds nothing to delete; the
        // second fails on its first batch.
        using var console = new JsonConsoleLines();
        using var loggers = new TraceCorrelatedLoggerFactory(LoggerFactory.Create(logging => logging.AddProvider(console)));
        using var telemetry = new OperationalCleanupTelemetry();
        var options = new OperationalCleanupOptions();
        options.IdempotencyKeys.Enabled = true;
        options.IdempotencyKeys.DryRun = false;
        var job = new IdempotencyKeyPurgeJob(
            new QuietThenFailingGateway(),
            Options.Create(options),
            telemetry,
            TimeProvider.System,
            loggers.CreateLogger<IdempotencyKeyPurgeJob>());
        using var stop = new CancellationTokenSource();

        await new PeriodicJobScheduler(TimeProvider.System, loggers.CreateLogger<PeriodicJobScheduler>())
            .RunAsync(new TwoCycles(job, stop), stop.Token)
            .WaitAsync(TimeSpan.FromSeconds(10));

        var lines = console.Lines.Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
        Assert.DoesNotContain(console.Lines, line => line.Contains("purge unavailable", StringComparison.Ordinal));

        // The scheduler's lines: event 4602, the scheduler's category, the job's fixed name, success then failure, and
        // only the job name, the outcome, the duration and the trace id.
        var scheduled = lines
            .Where(line => line.GetProperty("EventId").GetInt32() == TelemetryEvents.ScheduledJobCycle.Id)
            .ToArray();
        Assert.Equal(2, scheduled.Length);
        Assert.All(scheduled, line =>
        {
            Assert.Equal(typeof(PeriodicJobScheduler).FullName, line.GetProperty("Category").GetString());
            var state = line.GetProperty("State");
            Assert.Equal(IdempotencyKeyPurgeJob.JobName, state.GetProperty("Job").GetString());
            Assert.Equal(
                ["DurationMs", "Job", "Outcome", TraceCorrelation.LogProperty, "{OriginalFormat}"],
                state.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
            Assert.False(state.TryGetProperty(TelemetryOrganizationContext.PseudonymLogProperty, out _));
        });
        Assert.Equal(
            [ScheduledJobOutcomes.Success, ScheduledJobOutcomes.Failure],
            scheduled.Select(line => line.GetProperty("State").GetProperty("Outcome").GetString()));

        // The quiet cycle writes only its 4602 line: the job writes its own line when it deleted rows, capped or failed.
        // The failed cycle's own line has no event id and names the job by its metric dimension, so the query's event
        // filter keeps it out.
        var own = Assert.Single(lines, line => line.GetProperty("Category").GetString() == typeof(IdempotencyKeyPurgeJob).FullName);
        Assert.Equal(0, own.GetProperty("EventId").GetInt32());
        Assert.Equal("Error", own.GetProperty("LogLevel").GetString());
        Assert.NotEqual(IdempotencyKeyPurgeJob.JobName, own.GetProperty("State").GetProperty("Job").GetString());

        // What the query computes over these lines: two cycles, one success. Over the failed cycle alone it fires.
        Assert.Equal((2, 1), CyclesAndSuccesses(lines));
        Assert.Equal((1, 0), CyclesAndSuccesses(lines.Where(line =>
            line.GetProperty("State").TryGetProperty("Outcome", out var outcome) && outcome.GetString() == ScheduledJobOutcomes.Failure)));
        Assert.Equal((0, 0), CyclesAndSuccesses([]));

        // The alert query reads exactly those fields and literals, and fires on zero successes.
        var template = File.ReadAllText(Path.Combine(RepositoryRoot(), "deploy", "azure", "pilot", "observability.bicep"));
        var query = IdempotencyPurgeQueryPattern().Match(template).Groups["kql"].Value
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToArray();
        Assert.Contains("| where ContainerAppName_s == \"ca-pv-pilot-worker\"", query);
        Assert.Contains(
            "| extend EventId = toint(e.EventId), Job = tostring(e.State.Job), Outcome = tostring(e.State.Outcome)",
            query);
        Assert.Contains(
            $"| where EventId == {TelemetryEvents.ScheduledJobCycle.Id} and Job == \"{IdempotencyKeyPurgeJob.JobName}\"",
            query);
        Assert.Contains(
            $"| summarize Cycles = count(), Successes = countif(Outcome == \"{ScheduledJobOutcomes.Success}\")",
            query);
        Assert.Equal("| where Successes == 0", query[^1]);
    }

    /// <summary>The query's filter and summarize, over formatted lines: 4602 lines of the purge, and their successes.</summary>
    private static (int Cycles, int Successes) CyclesAndSuccesses(IEnumerable<JsonElement> lines)
    {
        var cycles = lines
            .Where(line => line.GetProperty("EventId").GetInt32() == TelemetryEvents.ScheduledJobCycle.Id)
            .Select(line => line.GetProperty("State"))
            .Where(state => state.TryGetProperty("Job", out var job) && job.GetString() == IdempotencyKeyPurgeJob.JobName)
            .ToArray();
        return (cycles.Length, cycles.Count(state => state.GetProperty("Outcome").GetString() == ScheduledJobOutcomes.Success));
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Paqueteria.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    [GeneratedRegex(@"^var idempotencyPurgeQuery = '''\r?\n(?<kql>.*?)^'''", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex IdempotencyPurgeQueryPattern();

    /// <summary>Runs the job twice under the scheduler, a moment apart, then ends the schedule.</summary>
    private sealed class TwoCycles(IScheduledJob job, CancellationTokenSource stop) : IScheduledJob
    {
        private int _cycles;

        public string Name => job.Name;

        public TimeSpan Interval => TimeSpan.FromMilliseconds(10);

        public async Task RunOnceAsync(CancellationToken cancellationToken)
        {
            try
            {
                await job.RunOnceAsync(cancellationToken);
            }
            finally
            {
                if (Interlocked.Increment(ref _cycles) == 2)
                {
                    await stop.CancelAsync();
                }
            }
        }
    }

    /// <summary>Nothing expired on the first call; the second call fails before reaching any database.</summary>
    private sealed class QuietThenFailingGateway : IOperationalCleanupGateway
    {
        private int _calls;

        public Task<int> PurgeExpiredIdempotencyKeysAsync(
            DateTimeOffset expiredBefore,
            int batchSize,
            bool dryRun,
            CancellationToken cancellationToken) =>
            Interlocked.Increment(ref _calls) == 1
                ? Task.FromResult(0)
                : throw new InvalidOperationException("purge unavailable");

        public Task<int> ExpireProofUploadSessionsAsync(int batchSize, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<int> PurgeBffSessionsAsync(int batchSize, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// Each entry as the Worker's console writes it: formatted by the JSON console formatter of
    /// <c>AddJsonConsole()</c> with its default options, without scopes.
    /// </summary>
    private sealed class JsonConsoleLines : ILoggerProvider
    {
        private readonly ServiceProvider _formatters = new ServiceCollection()
            .AddLogging(logging => logging.AddJsonConsole())
            .BuildServiceProvider();

        private readonly ConcurrentQueue<string> _lines = new();
        private readonly ConsoleFormatter _formatter;

        public JsonConsoleLines()
        {
            _formatter = _formatters.GetServices<ConsoleFormatter>().Single(item => item.Name == ConsoleFormatterNames.Json);
        }

        public IReadOnlyList<string> Lines => _lines.ToArray();

        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, this);

        public void Dispose() => _formatters.Dispose();

        private sealed class Logger(string category, JsonConsoleLines owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                using var writer = new StringWriter();
                owner._formatter.Write(new LogEntry<TState>(logLevel, category, eventId, state, exception, formatter), null, writer);
                owner._lines.Enqueue(writer.ToString().TrimEnd());
            }
        }
    }
}
