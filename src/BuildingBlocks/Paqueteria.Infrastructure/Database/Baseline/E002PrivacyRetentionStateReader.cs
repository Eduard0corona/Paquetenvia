using Npgsql;

namespace Paqueteria.Infrastructure.Database.Baseline;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006): whether the Organizations retention discovery migration is recorded,
/// which selects its routine into the E-002 map. Recorded history, not the catalog, decides, so a recorded migration whose
/// function is missing or altered fails the map instead of silently shrinking it.
/// </summary>
public static class E002PrivacyRetentionStateReader
{
    public const string MigrationId = "20261226000100_AddPrivacyRetentionDiscovery";

    public static async Task<bool> IsAppliedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        await using (var exists = new NpgsqlCommand(
            "SELECT to_regclass('platform.__ef_migrations_history_organizations') IS NOT NULL",
            connection, transaction))
        {
            if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            {
                return false;
            }
        }

        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM platform.__ef_migrations_history_organizations WHERE \"MigrationId\"=@id)",
            connection, transaction);
        command.Parameters.AddWithValue("id", MigrationId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }
}
