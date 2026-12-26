using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Npgsql;
using Paqueteria.Infrastructure.Database.Pooling;

namespace Paqueteria.Infrastructure.Privacy.Retention;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26: Healthy while the job is disabled; when enabled, the Worker credential must be able to
/// execute the organization discovery function as <c>paqueteria_worker</c>.
/// </summary>
internal sealed class PrivacyRetentionHealthCheck(
    PrivacyRetentionWorkerDataSource workerDataSource,
    IOptions<PrivacyRetentionOptions> options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (!options.Value.Enabled)
        {
            return HealthCheckResult.Healthy("Privacy retention is disabled.");
        }

        try
        {
            await using var connection = await workerDataSource.DataSource.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using (var role = new NpgsqlCommand("SET LOCAL ROLE paqueteria_worker;", connection, transaction))
            {
                await role.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var command = new NpgsqlCommand(
                """
                SELECT COALESCE(has_function_privilege(
                  to_regprocedure('security.list_retention_organizations(uuid,integer)'),'EXECUTE'),false);
                """,
                connection,
                transaction);
            var executable = await command.ExecuteScalarAsync(cancellationToken) is true;
            await transaction.RollbackAsync(cancellationToken);
            return executable
                ? HealthCheckResult.Healthy("Privacy retention discovery function is executable.")
                : HealthCheckResult.Unhealthy("Privacy retention discovery function is unavailable to the Worker.");
        }
        catch (Exception exception)
        {
            return HealthCheckResult.Unhealthy("Privacy retention database is unavailable.", exception);
        }
    }
}

/// <summary>
/// The Worker credential of the retention job, never the API's. SCL-007: the Worker's one <c>paqueteria_worker</c> pool,
/// shared with every other Worker module and built on first use.
/// </summary>
internal sealed class PrivacyRetentionWorkerDataSource([FromKeyedServices(RuntimeDatabaseRole.Worker)] RuntimeDataSource pool)
{
    public NpgsqlDataSource DataSource => pool.DataSource;
}
