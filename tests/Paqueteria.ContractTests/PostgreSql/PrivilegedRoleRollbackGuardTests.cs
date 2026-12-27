using System.Text.RegularExpressions;
using Paqueteria.ContractTests.Support;

namespace Paqueteria.ContractTests.PostgreSql;

/// <summary>
/// X35: a contract test that drops what a privileged role owns runs that admin DDL through
/// <c>PrivilegedRoleRollback.ExecuteAsync</c>, which locks the role's tables before the drop rewrites their catalog
/// rows. Written inline, the same DDL deadlocks with autovacuum from time to time (40P01 on PR #413).
/// </summary>
public sealed partial class PrivilegedRoleRollbackGuardTests
{
    private const string Helper = "PrivilegedRoleRollback.ExecuteAsync(";

    [Fact]
    public void Every_drop_of_what_a_role_owns_in_the_contract_tests_runs_through_the_lock_first_helper()
    {
        var root = Path.Combine(RepositoryPaths.Root, "tests", "Paqueteria.ContractTests");
        var exempt = new[]
        {
            Path.Combine(root, "PostgreSql", "Fixtures", "PrivilegedRoleRollback.cs"),
            Path.Combine(root, "PostgreSql", "PrivilegedRoleRollbackGuardTests.cs"),
        };
        var drops = 0;
        var inline = new List<string>();
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(root, file);
            if (exempt.Contains(file, StringComparer.Ordinal) ||
                relative.StartsWith($"bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
                relative.StartsWith($"obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                continue;
            }

            var source = File.ReadAllText(file);
            foreach (Match drop in DropOwnedBy().Matches(source))
            {
                drops++;
                // The SQL is a raw string literal; the call it is passed to sits between the previous statement and
                // the literal's opening quotes.
                var literal = source.LastIndexOf("\"\"\"", drop.Index, StringComparison.Ordinal);
                var statement = literal < 0 ? -1 : source.LastIndexOfAny([';', '{', '}'], literal);
                if (literal < 0 || !source[(statement + 1)..literal].Contains(Helper, StringComparison.Ordinal))
                {
                    var line = source.AsSpan(0, drop.Index).Count('\n') + 1;
                    inline.Add($"{relative.Replace(Path.DirectorySeparatorChar, '/')}:{line}");
                }
            }
        }

        Assert.NotEqual(0, drops);
        Assert.True(
            inline.Count == 0,
            $"Run these through {Helper}...) instead of inline admin DDL: {string.Join(", ", inline)}");
    }

    [GeneratedRegex(@"\bDROP\s+OWNED\s+BY\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DropOwnedBy();
}
