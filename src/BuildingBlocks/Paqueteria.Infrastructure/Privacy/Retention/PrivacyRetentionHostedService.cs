using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Paqueteria.Application.Scheduling;

namespace Paqueteria.Infrastructure.Privacy.Retention;

/// <summary>RETENTION-DELETIONS-2026-12-26 Worker host; it never schedules anything unless enabled.</summary>
internal sealed class PrivacyRetentionHostedService(
    IJobScheduler scheduler,
    PrivacyRetentionJob job,
    IOptions<PrivacyRetentionOptions> options,
    ILogger<PrivacyRetentionHostedService> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            logger.LogInformation("Privacy retention is disabled.");
            return Task.CompletedTask;
        }

        return scheduler.RunAsync(job, stoppingToken);
    }
}
