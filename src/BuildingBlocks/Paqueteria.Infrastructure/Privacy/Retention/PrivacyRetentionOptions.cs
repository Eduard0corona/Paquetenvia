using Paqueteria.Application.Privacy.Retention;

namespace Paqueteria.Infrastructure.Privacy.Retention;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 execution settings (AI-24 <c>privacy_retention.settings</c>). The job is off until
/// explicitly enabled on a Worker with <c>ConnectionStrings:PaqueteriaWorker</c>, and it only counts until
/// <see cref="DryRun"/> is switched off. No setting changes a term: the terms are <see cref="PrivacyRetentionTerms"/>.
/// </summary>
public sealed class PrivacyRetentionOptions
{
    public const string SectionName = "PrivacyRetention";
    public const string WorkerConnectionStringName = "PaqueteriaWorker";
    public const int MinimumPollIntervalSeconds = 60;
    public const int MaximumPollIntervalSeconds = 3_600;

    public bool Enabled { get; set; }
    public bool DryRun { get; set; } = true;
    public int PollIntervalSeconds { get; set; } = 3_600;
    public int OrganizationPageSize { get; set; } = 100;
    public int BatchSize { get; set; } = 200;
    public int PhotoBatchSize { get; set; } = 20;
    public int MaxBatchesPerOrganization { get; set; } = 10;

    public TimeSpan PollInterval => TimeSpan.FromSeconds(PollIntervalSeconds);

    public PrivacyRetentionPolicy ToPolicy() =>
        new(OrganizationPageSize, BatchSize, PhotoBatchSize, MaxBatchesPerOrganization, DryRun);

    internal static bool IsValid(PrivacyRetentionOptions value) =>
        value.PollIntervalSeconds is >= MinimumPollIntervalSeconds and <= MaximumPollIntervalSeconds &&
        value.OrganizationPageSize is >= 1 and <= PrivacyRetentionPolicy.MaximumOrganizationPageSize &&
        value.BatchSize is >= 1 and <= PrivacyRetentionPolicy.MaximumBatchSize &&
        value.PhotoBatchSize is >= 1 and <= PrivacyRetentionPolicy.MaximumPhotoBatchSize &&
        value.MaxBatchesPerOrganization is >= 1 and <= PrivacyRetentionPolicy.MaximumBatchesPerOrganization;
}
