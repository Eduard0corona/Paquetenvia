using Npgsql;
using NpgsqlTypes;
using Paqueteria.Application.Privacy.Retention;

namespace Paqueteria.Infrastructure.Privacy.Retention;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26: invokes <c>security.list_retention_organizations(uuid, integer)</c> as
/// <c>paqueteria_worker</c>, which holds only EXECUTE on it. No tenant context is set: the function is the only
/// cross-tenant step and returns organization identifiers only.
/// </summary>
public sealed class PostgreSqlPrivacyRetentionOrganizationDiscovery : IPrivacyRetentionOrganizationDiscovery
{
    public const string FunctionSignature = "security.list_retention_organizations(uuid,integer)";
    private const int CommandTimeoutSeconds = 30;
    private readonly Func<NpgsqlDataSource> _dataSource;

    public PostgreSqlPrivacyRetentionOrganizationDiscovery(NpgsqlDataSource dataSource)
        : this(() => dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
    }

    /// <summary>SCL-007: the shared Worker pool, resolved on first use so a disabled job never needs it.</summary>
    internal PostgreSqlPrivacyRetentionOrganizationDiscovery(Func<NpgsqlDataSource> dataSource)
    {
        _dataSource = dataSource;
    }

    public async Task<IReadOnlyList<Guid>> ListAsync(
        Guid? afterOrganizationId,
        int limit,
        CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource().OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var role = new NpgsqlCommand("SET LOCAL ROLE paqueteria_worker;", connection, transaction))
        {
            await role.ExecuteNonQueryAsync(cancellationToken);
        }

        var organizations = new List<Guid>();
        await using (var command = new NpgsqlCommand(
            """
            SELECT organizations.org_id
            FROM security.list_retention_organizations(@after, @limit) AS organizations(org_id);
            """,
            connection,
            transaction)
        {
            CommandTimeout = CommandTimeoutSeconds,
        })
        {
            command.Parameters.Add(new NpgsqlParameter<Guid?>("after", NpgsqlDbType.Uuid) { TypedValue = afterOrganizationId });
            command.Parameters.Add(new NpgsqlParameter<int>("limit", NpgsqlDbType.Integer) { TypedValue = limit });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                organizations.Add(reader.GetGuid(0));
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return organizations;
    }
}
