using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Paqueteria.Application.Privacy.Retention;
using Paqueteria.Application.Scheduling;

namespace Paqueteria.Infrastructure.Privacy.Retention;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 Worker job <c>privacy.retention</c>: one <see cref="PrivacyRetentionCycle"/> per
/// interval. A cycle with a failed step still runs the other organizations and steps, then reports itself failed so the
/// OBS-002 job-failure alert sees it; so does a cycle that left a due record it cannot erase (a skipped record, such as a
/// location with neither operating zone nor service area, AI-24 <c>privacy_retention.steps.locations_contacts</c>). While
/// the dry run is on, a cycle that counts any record due ends failed with <c>DRY_RUN_RECORDS_DUE</c> (AI-24
/// <c>privacy_retention.dry_run</c>). Logs and metrics carry counts, fixed step names,
/// rule codes and outcomes only: never an identifier, a value or a personal datum.
/// </summary>
internal sealed class PrivacyRetentionJob(
    PrivacyRetentionCycle cycle,
    IOptions<PrivacyRetentionOptions> options,
    PrivacyRetentionTelemetry telemetry,
    ILogger<PrivacyRetentionJob> logger) : IScheduledJob
{
    public const string JobName = "privacy.retention";

    public string Name => JobName;

    public TimeSpan Interval => options.Value.PollInterval;

    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        PrivacyRetentionCycleResult result;
        try
        {
            result = await cycle.RunAsync(settings.ToPolicy(), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            telemetry.CycleFailed();
            throw;
        }

        var dryRunDue = settings.DryRun && result.Due > 0;
        var outcome = result.Failed > 0 || result.Skipped > 0 || dryRunDue ? "failed" : result.Capped ? "capped" : "drained";
        telemetry.CycleCompleted(outcome, cycle.Steps, result);
        if (result.Due > 0 || result.Upcoming > 0 || result.Erased > 0 || result.Skipped > 0 || result.Failed > 0 ||
            result.Capped)
        {
            logger.Log(
                outcome == "failed" ? LogLevel.Warning : LogLevel.Information,
                "Privacy retention cycle {Outcome} (dry run {DryRun}): due {Due}, upcoming {Upcoming}, erased {Erased}, skipped {Skipped}, failed {Failed} over {Visited} visited.",
                outcome,
                settings.DryRun,
                result.Due,
                result.Upcoming,
                result.Erased,
                result.Skipped,
                result.Failed,
                result.Organizations);
        }

        if (result.Failed > 0)
        {
            throw new PrivacyRetentionCycleException(
                $"PRIVACY_RETENTION_STEPS_FAILED: {result.Failed} ({string.Join(",", result.FailureTypes)})");
        }

        if (result.Skipped > 0)
        {
            throw new PrivacyRetentionCycleException($"PRIVACY_RETENTION_RECORDS_SKIPPED: {result.Skipped}");
        }

        if (dryRunDue)
        {
            throw new PrivacyRetentionCycleException($"DRY_RUN_RECORDS_DUE: {result.Due}");
        }
    }
}

/// <summary>Raised after a cycle that failed; it carries a fixed reason, counts and exception type names only.</summary>
public sealed class PrivacyRetentionCycleException(string message) : Exception(message);

/// <summary>
/// AI-24 <c>privacy_retention.telemetry</c>: meter <c>Paquetenvia.Privacy.Retention</c>. <c>privacy.retention.cycles</c>
/// by outcome (drained, capped or failed) and <c>privacy.retention.records</c> by step (the AI-24 step key), rule (the
/// lower-case rule code) and outcome (due, upcoming_14d, erased, skipped or failed). Counts only.
/// </summary>
internal sealed class PrivacyRetentionTelemetry : IDisposable
{
    internal const string MeterName = "Paquetenvia.Privacy.Retention";
    private readonly Meter _meter = new(MeterName);
    private readonly Counter<long> _cycles;
    private readonly Counter<long> _records;

    public PrivacyRetentionTelemetry()
    {
        _cycles = _meter.CreateCounter<long>("privacy.retention.cycles");
        _records = _meter.CreateCounter<long>("privacy.retention.records");
    }

    internal Meter Meter => _meter;

    public void CycleFailed() => _cycles.Add(1, new KeyValuePair<string, object?>("outcome", "failed"));

    /// <summary>
    /// One records series per step, rule and outcome. A step that failed for an organization adds one <c>failed</c> to
    /// each rule of that step: the records of that rule were not processed for that organization in this cycle.
    /// </summary>
    public void CycleCompleted(
        string outcome,
        IReadOnlyList<IPrivacyRetentionStep> steps,
        PrivacyRetentionCycleResult result)
    {
        _cycles.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
        foreach (var ((step, rule), counts) in result.Records)
        {
            Add(step, rule, "due", counts.Due);
            Add(step, rule, "upcoming_14d", counts.Upcoming);
            Add(step, rule, "erased", counts.Erased);
            Add(step, rule, "skipped", counts.Skipped);
        }

        foreach (var step in steps)
        {
            if (result.FailedByStep.TryGetValue(step.Name, out var failed))
            {
                foreach (var rule in step.Rules)
                {
                    Add(step.Name, rule, "failed", failed);
                }
            }
        }
    }

    public void Dispose() => _meter.Dispose();

    private void Add(string step, string rule, string outcome, int count)
    {
        if (count > 0)
        {
            _records.Add(
                count,
                new KeyValuePair<string, object?>("step", step),
                new KeyValuePair<string, object?>("rule", rule.ToLowerInvariant()),
                new KeyValuePair<string, object?>("outcome", outcome));
        }
    }
}
