using System.Diagnostics.Metrics;

namespace Paqueteria.Infrastructure.Privacy.Retention;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 (project owner: X10 "A los 7 días (Recommended)"; AI-24
/// <c>privacy_retention.quarantine</c> and <c>privacy_retention.telemetry</c>): <c>privacy.retention.quarantine</c> on the
/// meter <c>Paquetenvia.Privacy.Retention</c>, by outcome only: <c>due</c> (an object at least 7 days old), <c>deleted</c>,
/// <c>age_unknown</c> (the store gave no modification time, so it is never deleted) or <c>failed</c>. The Worker's proof
/// validation pass records it; there is no audit row and never a key, an order or an organization.
/// </summary>
public sealed class PrivacyRetentionQuarantineTelemetry : IDisposable
{
    public const string InstrumentName = "privacy.retention.quarantine";
    public const string Due = "due";
    public const string Deleted = "deleted";
    public const string AgeUnknown = "age_unknown";
    public const string Failed = "failed";

    private readonly Meter _meter = new(PrivacyRetentionTelemetry.MeterName);
    private readonly Counter<long> _objects;

    public PrivacyRetentionQuarantineTelemetry()
    {
        _objects = _meter.CreateCounter<long>(InstrumentName);
    }

    /// <summary>This instance's own meter, so a test listens to it alone.</summary>
    internal Meter Meter => _meter;

    public void Record(string outcome)
    {
        if (outcome is not (Due or Deleted or AgeUnknown or Failed))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome), "PRIVACY_RETENTION_QUARANTINE_OUTCOME_UNKNOWN");
        }

        _objects.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
    }

    public void Dispose() => _meter.Dispose();
}
