using System.Text;
using System.Text.RegularExpressions;
using Npgsql;

namespace Paqueteria.ContractTests.PostgreSql.Fixtures;

/// <summary>
/// The admin DDL that rolls a contract-test database back to an installation provisioned before a privileged role:
/// <c>DROP OWNED BY</c> the role, then the objects and history rows of the lane that installs it, in one transaction.
/// </summary>
/// <remarks>
/// X35 (PR #413, job 161090228951, 40P01 in OrderAutoClose): <c>DROP OWNED BY</c> revokes the role's grants by
/// rewriting the <c>pg_class</c> row of every table it holds a privilege on, column privileges included. On
/// PostgreSQL 18, the fixture's version, a VACUUM or ANALYZE of such a table, autovacuum included, waits for the
/// rewriting transaction before it writes the table's statistics, and it still holds SHARE UPDATE EXCLUSIVE on the
/// table while it waits. When the same transaction then needs a stronger lock on that table, as <c>DROP TABLE</c> of a
/// table with a foreign key to it does, each waits for the other and PostgreSQL fails the DDL after
/// <c>deadlock_timeout</c>. This helper first takes ACCESS EXCLUSIVE on every table the role holds a privilege on: a
/// vacuum that holds one of them has not waited for this transaction yet, so it finishes or PostgreSQL cancels it, and
/// no vacuum can start on them until the commit. Before that it checks that no other session of the database is running or holding locks, so a test that
/// leaves one behind fails here with its kind and state instead of blocking or deadlocking the DDL.
/// </remarks>
internal static partial class PrivilegedRoleRollback
{
    public static async Task ExecuteAsync(NpgsqlDataSource dataSource, string role, string sql)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await ExecuteAsync(connection, role, sql);
    }

    public static async Task ExecuteAsync(string connectionString, string role, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, role, sql);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string role, string sql)
    {
        var targets = DropOwnedBy().Matches(sql).Select(match => match.Groups["role"].Value).ToArray();
        if (targets.Length == 0 || targets.Any(target => !string.Equals(target, role, StringComparison.Ordinal)))
        {
            throw new ArgumentException(
                $"The rollback must drop what {role} owns and nothing another role owns, so its tables are the ones locked.",
                nameof(sql));
        }

        await AssertNoOtherSessionIsBusyAsync(connection);

        await using var transaction = await connection.BeginTransactionAsync();
        var tables = new List<string>();
        await using (var granted = new NpgsqlCommand(
            """
            SELECT format('%I.%I', n.nspname, c.relname)
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind IN ('r', 'p', 'm')
              AND (EXISTS (SELECT 1 FROM pg_catalog.aclexplode(c.relacl) acl WHERE acl.grantee = @role::regrole)
                OR EXISTS (SELECT 1
                           FROM pg_catalog.pg_attribute att
                           CROSS JOIN LATERAL pg_catalog.aclexplode(att.attacl) acl
                           WHERE att.attrelid = c.oid AND att.attacl IS NOT NULL AND acl.grantee = @role::regrole))
            ORDER BY 1
            """,
            connection,
            transaction))
        {
            granted.Parameters.AddWithValue("role", role);
            await using var reader = await granted.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        if (tables.Count > 0)
        {
            await using var lockTables = new NpgsqlCommand(
                $"LOCK TABLE {string.Join(", ", tables)} IN ACCESS EXCLUSIVE MODE",
                connection,
                transaction);
            await lockTables.ExecuteNonQueryAsync();
        }

        await using (var rollback = new NpgsqlCommand(sql, connection, transaction))
        {
            await rollback.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }

    /// <summary>
    /// Fails when another client session of this database is running a statement, is inside a transaction or holds
    /// a lock. Idle pooled connections hold nothing and pass; autovacuum is not a client session and is handled by the
    /// lock order above. The message carries counts, states, the first keyword of each statement and the locked
    /// relations, never statement text or parameters.
    /// </summary>
    private static async Task AssertNoOtherSessionIsBusyAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT coalesce(a.usename, ''), coalesce(a.state, ''), coalesce(a.wait_event_type, ''),
                   coalesce(upper(substring(ltrim(a.query) from '^[A-Za-z]+')), ''),
                   coalesce((SELECT string_agg(DISTINCT l.mode || ':' || coalesce(l.relation::regclass::text, l.locktype), ',')
                             FROM pg_catalog.pg_locks l WHERE l.pid = a.pid AND l.locktype <> 'virtualxid'), '')
            FROM pg_catalog.pg_stat_activity a
            WHERE a.datname = current_database()
              AND a.pid <> pg_backend_pid()
              AND a.backend_type = 'client backend'
              AND (a.state IS DISTINCT FROM 'idle'
                OR EXISTS (SELECT 1 FROM pg_catalog.pg_locks l WHERE l.pid = a.pid))
            ORDER BY 1, 2, 4
            """,
            connection);
        var busy = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                busy.Add(
                    $"user={reader.GetString(0)} state={reader.GetString(1)} wait={reader.GetString(2)} " +
                    $"statement={reader.GetString(3)} locks={reader.GetString(4)}");
            }
        }

        if (busy.Count > 0)
        {
            var message = new StringBuilder()
                .Append("X35_LEFTOVER_SESSIONS count=")
                .Append(busy.Count)
                .Append(": an earlier test left a session running, in a transaction or holding locks; it would block or ")
                .Append("deadlock this admin DDL. Await, cancel or dispose it in the test that opened it.");
            foreach (var session in busy)
            {
                message.AppendLine().Append("  ").Append(session);
            }

            throw new InvalidOperationException(message.ToString());
        }
    }

    [GeneratedRegex(@"\bDROP\s+OWNED\s+BY\s+(?<role>[A-Za-z_][A-Za-z0-9_]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DropOwnedBy();
}
