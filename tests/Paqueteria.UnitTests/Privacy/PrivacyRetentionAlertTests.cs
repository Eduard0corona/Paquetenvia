using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using Paqueteria.Application.Privacy.Retention;
using Paqueteria.Application.Scheduling;
using Paqueteria.Infrastructure.Observability;
using Paqueteria.Infrastructure.Privacy.Retention;
using Paqueteria.Infrastructure.Scheduling;

namespace Paqueteria.UnitTests.Privacy;

/// <summary>
/// PRIVACY-RETENTION-ALARM-2026-12-27 (owner answer X30, "Agregar la alarma (Recommended)"): the pilot alert
/// <c>sqr-pv-pilot-privacy-retention</c> (<c>deploy/azure/pilot/observability.bicep</c>) reads two JSON console lines of
/// the Worker. It counts the ScheduledJobCycle (4602) lines of job <c>privacy.retention</c>, and fires when there is none
/// in 3 hours; and it counts the job's own cycle line with outcome <c>capped</c>, which has no event id and is matched by
/// its logger category. Nothing here changes the job: the test formats a capped cycle the way the Worker writes it and
/// checks that the literals the alert query matches are the ones those lines carry.
/// </summary>
public sealed partial class PrivacyRetentionAlertTests
{
    [Fact]
    public async Task The_pilot_alert_matches_the_json_console_lines_of_a_capped_cycle()
    {
        // As src/Paqueteria.Worker/Program.cs writes them: the JSON console with its defaults, behind the OBS-003
        // trace-correlated logger factory, under the ADR-034 scheduler.
        using var console = new JsonConsoleLines();
        using var loggers = new TraceCorrelatedLoggerFactory(LoggerFactory.Create(logging => logging.AddProvider(console)));
        using var telemetry = new PrivacyRetentionTelemetry();
        var job = new PrivacyRetentionJob(
            new PrivacyRetentionCycle(new OneOrganization(), [new CappedStep()], TimeProvider.System),
            Options.Create(new PrivacyRetentionOptions { DryRun = false }),
            telemetry,
            loggers.CreateLogger<PrivacyRetentionJob>());
        using var stop = new CancellationTokenSource();

        await new PeriodicJobScheduler(TimeProvider.System, loggers.CreateLogger<PeriodicJobScheduler>())
            .RunAsync(new OneCycle(job, stop), stop.Token)
            .WaitAsync(TimeSpan.FromSeconds(10));

        var lines = console.Lines.Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
        var category = typeof(PrivacyRetentionJob).FullName;
        Assert.Equal("Paqueteria.Infrastructure.Privacy.Retention.PrivacyRetentionJob", category);

        // The job's cycle line: no event id, its class as category, the outcome capped, counts and fixed names only.
        var cycle = Assert.Single(
            lines,
            line => line.GetProperty("Category").GetString() == category &&
                    line.GetProperty("State").TryGetProperty("Outcome", out _));
        Assert.Equal(0, cycle.GetProperty("EventId").GetInt32());
        Assert.Equal("Information", cycle.GetProperty("LogLevel").GetString());
        var state = cycle.GetProperty("State");
        Assert.Equal("capped", state.GetProperty("Outcome").GetString());
        Assert.Equal(
            [
                "DryRun", "Due", "Erased", "Failed", "Outcome", "Skipped", TraceCorrelation.LogProperty, "Upcoming", "Visited",
                "{OriginalFormat}",
            ],
            state.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.False(state.TryGetProperty(TelemetryOrganizationContext.PseudonymLogProperty, out _));

        // The scheduler's line: event 4602 with the job's fixed name. A capped cycle is not a failure, so it says
        // success and only the job's own line tells it was capped.
        var scheduled = Assert.Single(
            lines,
            line => line.GetProperty("EventId").GetInt32() == TelemetryEvents.ScheduledJobCycle.Id);
        Assert.Equal(PrivacyRetentionJob.JobName, scheduled.GetProperty("State").GetProperty("Job").GetString());
        Assert.Equal(ScheduledJobOutcomes.Success, scheduled.GetProperty("State").GetProperty("Outcome").GetString());

        // The alert query reads exactly those fields and literals.
        var template = File.ReadAllText(Path.Combine(RepositoryRoot(), "deploy", "azure", "pilot", "observability.bicep"));
        var query = PrivacyJobQueryPattern().Match(template).Groups["kql"].Value;
        Assert.Contains(
            "| extend EventId = toint(e.EventId), Category = tostring(e.Category), Job = tostring(e.State.Job), Outcome = tostring(e.State.Outcome)",
            query,
            StringComparison.Ordinal);
        Assert.Contains(
            $"(EventId == {TelemetryEvents.ScheduledJobCycle.Id} and Job == \"{PrivacyRetentionJob.JobName}\")",
            query,
            StringComparison.Ordinal);
        Assert.Contains($"(Category == \"{category}\" and Outcome == \"capped\")", query, StringComparison.Ordinal);
        Assert.Contains("| where Cycles == 0 or CappedCycles > 0", query, StringComparison.Ordinal);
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

    [GeneratedRegex(@"^var privacyJobQuery = '''\r?\n(?<kql>.*?)^'''", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex PrivacyJobQueryPattern();

    /// <summary>Runs the job once under the scheduler, then ends the schedule.</summary>
    private sealed class OneCycle(IScheduledJob job, CancellationTokenSource stop) : IScheduledJob
    {
        public string Name => job.Name;

        public TimeSpan Interval => job.Interval;

        public async Task RunOnceAsync(CancellationToken cancellationToken)
        {
            await job.RunOnceAsync(cancellationToken);
            await stop.CancelAsync();
        }
    }

    private sealed class OneOrganization : IPrivacyRetentionOrganizationDiscovery
    {
        private static readonly Guid Organization = new("00000001-0000-4000-8000-0000000000fe");

        public Task<IReadOnlyList<Guid>> ListAsync(Guid? afterOrganizationId, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Guid>>(afterOrganizationId is null ? [Organization] : []);
    }

    /// <summary>Erased its batch limit with records left: the cycle ends capped.</summary>
    private sealed class CappedStep : IPrivacyRetentionStep
    {
        public string Name => "a_step";

        public int Order => 10;

        public IReadOnlyList<string> Rules { get; } = [PrivacyRetentionRules.IncidentClosed];

        public Task<PrivacyRetentionStepResult> RunAsync(PrivacyRetentionStepRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(PrivacyRetentionStepResult.For(
                PrivacyRetentionRules.IncidentClosed,
                new PrivacyRetentionCounts(3, 0, 2, 0),
                capped: true));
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
