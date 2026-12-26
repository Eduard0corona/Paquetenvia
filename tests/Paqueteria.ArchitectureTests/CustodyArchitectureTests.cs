using System.Text.RegularExpressions;
using Custody.Infrastructure.Persistence.Migrations;
using Custody.Domain;
using Paqueteria.ArchitectureTests.Architecture;

namespace Paqueteria.ArchitectureTests;

public sealed class CustodyArchitectureTests
{
    [Fact]
    public void Custody_has_exactly_the_four_canonical_layers()
    {
        Assert.Equal(
            ["Custody.Domain", "Custody.Application", "Custody.Infrastructure", "Custody.Endpoints"],
            SolutionCatalog.Custody.Components.Select(component => component.Name));
    }

    [Fact]
    public void S3_SDK_is_confined_to_infrastructure()
    {
        foreach (var component in new[]
                 {
                     SolutionCatalog.Custody.Domain,
                     SolutionCatalog.Custody.Application,
                     SolutionCatalog.Custody.Endpoints,
                 })
        {
            var metadata = ProjectMetadataReader.Read(component);
            Assert.DoesNotContain(metadata.PackageReferences, package =>
                package.Contains("AWSSDK", StringComparison.OrdinalIgnoreCase));
        }

        Assert.Contains(
            ProjectMetadataReader.Read(SolutionCatalog.Custody.Infrastructure).PackageReferences,
            package => package == "AWSSDK.S3");
    }

    [Fact]
    public void Azure_storage_SDK_is_confined_to_custody_infrastructure()
    {
        // ADP-001-POD-BLOB-DEFENDER: Blob Storage is an infrastructure adapter like S3.
        foreach (var component in SolutionCatalog.All.Where(component => component != SolutionCatalog.Custody.Infrastructure))
        {
            Assert.DoesNotContain(ProjectMetadataReader.Read(component).PackageReferences, package =>
                package.StartsWith("Azure.Storage", StringComparison.OrdinalIgnoreCase));
        }

        Assert.Contains(
            ProjectMetadataReader.Read(SolutionCatalog.Custody.Infrastructure).PackageReferences,
            package => package == "Azure.Storage.Blobs");
        foreach (var assembly in new[] { SolutionCatalog.Custody.Domain.Assembly, SolutionCatalog.Custody.Application.Assembly })
        {
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference =>
                reference.Name?.StartsWith("Azure", StringComparison.OrdinalIgnoreCase) == true);
        }
    }

    [Fact]
    public void Domain_and_application_are_free_of_technical_storage_dependencies()
    {
        var forbidden = new[] { "Amazon", "Npgsql", "EntityFrameworkCore", "AspNetCore", "Minio" };
        var references = SolutionCatalog.Custody.Domain.Assembly.GetReferencedAssemblies()
            .Concat(SolutionCatalog.Custody.Application.Assembly.GetReferencedAssemblies())
            .Select(reference => reference.Name ?? string.Empty);
        Assert.DoesNotContain(references, reference =>
            forbidden.Any(value => reference.Contains(value, StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void Endpoints_never_accept_file_bytes_or_publish_download_routes()
    {
        var source = File.ReadAllText(TestRepository.GetPath(
            "src/Modules/Custody/Custody.Endpoints/ProofEndpoints.cs"));
        Assert.DoesNotContain("multipart", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("IFormFile", source, StringComparison.Ordinal);
        Assert.DoesNotContain("MapGet", source, StringComparison.Ordinal);
        Assert.Contains("/proof-upload-sessions", source, StringComparison.Ordinal);
        Assert.Contains("/proofs", source, StringComparison.Ordinal);
        Assert.DoesNotContain("IProofDownloadService", source, StringComparison.Ordinal);
    }

    /// <summary>
    /// API-INC-LIST-PROOFS-2026-09-29: the only GET of the Custody module is listOrderProofs, kept in its own
    /// endpoint file. It lists metadata only: no download service, storage, object key, signed URL, capture
    /// point or recipient name is reachable from it, and its service only reads.
    /// </summary>
    [Fact]
    public void Proof_listing_returns_metadata_only_and_never_writes()
    {
        var endpoint = File.ReadAllText(TestRepository.GetPath(
            "src/Modules/Custody/Custody.Endpoints/ProofReadEndpoints.cs"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(endpoint, @"\bMap(?:Get|Post|Put|Patch|Delete)\("));
        Assert.Contains("MapGet(\"/api/v1/orders/{orderId}/proofs\"", endpoint, StringComparison.Ordinal);
        Assert.DoesNotContain("IProofDownloadService", endpoint, StringComparison.Ordinal);
        Assert.DoesNotContain("IProofObjectStorage", endpoint, StringComparison.Ordinal);
        Assert.DoesNotContain("multipart", endpoint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("IFormFile", endpoint, StringComparison.Ordinal);

        var service = File.ReadAllText(TestRepository.GetPath(
            "src/Modules/Custody/Custody.Infrastructure/Proofs/PostgreSqlProofReadService.cs"));
        Assert.Contains("SELECT p.id,p.proof_type,p.sha256,p.captured_at,p.created_at", service, StringComparison.Ordinal);
        foreach (var forbidden in new[]
                 {
                     "object_key", "recipient_name", "captured_point", "IProofObjectStorage", "IProofDownloadService",
                 })
        {
            Assert.DoesNotContain(forbidden, service, StringComparison.Ordinal);
        }

        Assert.DoesNotMatch(@"(?i)\b(?:UPDATE|INSERT\s+INTO|DELETE\s+FROM)\b", service);
        Assert.Contains("transactionContext.ExecuteAsync", service, StringComparison.Ordinal);
    }

    /// <summary>
    /// PROOF-LOCATION-REJECTED-2026-12-26: <c>custody.proofs</c> is append-only, so a capture point written once would
    /// stay forever. In <c>src/**</c>, <c>captured_point</c> appears only in its declarations (the EF mapping, the model
    /// snapshot and the adoption assertion), in comments, or as an <c>INSERT INTO custody.proofs</c> column whose value
    /// is a literal <c>NULL</c>; nothing assigns the EF property; and no Custody source builds a point.
    /// </summary>
    [Fact]
    public void No_source_writes_a_proof_capture_point()
    {
        var declarations = new[] { "HasColumnName(\"captured_point\")", "'captured_point:USER-DEFINED:YES'" };
        var nullInserts = new List<string>();
        foreach (var path in SourceFiles("src"))
        {
            var relative = Path.GetRelativePath(TestRepository.Root, path);
            var source = File.ReadAllText(path);
            Assert.DoesNotMatch(@"\bCapturedPoint\s*=(?!=)", source);
            var allowed = new List<(int Start, int End)>();
            foreach (var declaration in declarations)
            {
                for (var index = source.IndexOf(declaration, StringComparison.Ordinal);
                     index >= 0;
                     index = source.IndexOf(declaration, index + 1, StringComparison.Ordinal))
                {
                    allowed.Add((index, index + declaration.Length));
                }
            }

            foreach (Match insert in Regex.Matches(source, @"INSERT\s+INTO\s+(?:custody\.)?proofs\s*\(", RegexOptions.IgnoreCase))
            {
                var columnsStart = insert.Index + insert.Length;
                var columnsEnd = ClosingParenthesis(source, columnsStart - 1);
                var values = Regex.Match(source[(columnsEnd + 1)..], @"^\s*VALUES\s*\(", RegexOptions.IgnoreCase);
                Assert.True(values.Success, $"{relative}: an INSERT into custody.proofs must list its values with VALUES (...)");
                var valuesStart = columnsEnd + 1 + values.Length;
                var columns = SplitTopLevel(source[columnsStart..columnsEnd]);
                var items = SplitTopLevel(source[valuesStart..ClosingParenthesis(source, valuesStart - 1)]);
                Assert.Equal(columns.Length, items.Length);
                var point = Array.FindIndex(columns, column => column.Equals("captured_point", StringComparison.OrdinalIgnoreCase));
                if (point >= 0)
                {
                    Assert.True(
                        items[point].Equals("NULL", StringComparison.OrdinalIgnoreCase),
                        $"{relative}: custody.proofs.captured_point is written with {items[point]} instead of NULL");
                    allowed.Add((columnsStart, columnsEnd));
                    nullInserts.Add(relative);
                }
            }

            foreach (Match mention in Regex.Matches(source, "captured_point", RegexOptions.IgnoreCase))
            {
                var lineStart = source.LastIndexOf('\n', mention.Index) + 1;
                var line = source[lineStart..mention.Index].TrimStart();
                Assert.True(
                    allowed.Any(span => mention.Index >= span.Start && mention.Index < span.End) ||
                    line.StartsWith("//", StringComparison.Ordinal) ||
                    line.StartsWith("--", StringComparison.Ordinal),
                    $"{relative}: captured_point at offset {mention.Index} is neither a declaration nor a NULL INSERT column");
            }
        }

        Assert.Equal(
            [Path.Combine("src", "Modules", "Custody", "Custody.Infrastructure", "Proofs", "PostgreSqlProofFinalizationService.cs")],
            nullInserts);
        foreach (var path in SourceFiles("src/Modules/Custody"))
        {
            var source = File.ReadAllText(path);
            Assert.DoesNotMatch(
                @"(?i)\bST_(?:MakePoint|MakePointM|Point|PointZ|PointM|PointZM|SetSRID|GeomFromText|GeomFromWKB|GeomFromEWKT|GeomFromEWKB|GeomFromGeoJSON|GeographyFromText|GeogFromText)\s*\(",
                source);
            Assert.DoesNotMatch(@"\bnew\s+(?:NetTopologySuite\.Geometries\.)?Point\s*\(|\bCreatePoint\s*\(", source);
        }
    }

    private static IEnumerable<string> SourceFiles(string relativeRoot) =>
        Directory.EnumerateFiles(TestRepository.GetPath(relativeRoot), "*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".cs", StringComparison.Ordinal) || path.EndsWith(".sql", StringComparison.Ordinal))
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(segment => segment is "bin" or "obj"))
            .Order(StringComparer.Ordinal);

    private static int ClosingParenthesis(string source, int open)
    {
        var depth = 0;
        var quoted = false;
        for (var index = open; index < source.Length; index++)
        {
            var character = source[index];
            if (character == '\'')
            {
                quoted = !quoted;
            }
            else if (!quoted && character == '(')
            {
                depth++;
            }
            else if (!quoted && character == ')' && --depth == 0)
            {
                return index;
            }
        }

        throw new InvalidOperationException($"Unbalanced parenthesis at offset {open}.");
    }

    private static string[] SplitTopLevel(string list)
    {
        var items = new List<string>();
        var depth = 0;
        var quoted = false;
        var start = 0;
        for (var index = 0; index < list.Length; index++)
        {
            var character = list[index];
            if (character == '\'')
            {
                quoted = !quoted;
            }
            else if (!quoted && character == '(')
            {
                depth++;
            }
            else if (!quoted && character == ')')
            {
                depth--;
            }
            else if (!quoted && depth == 0 && character == ',')
            {
                items.Add(list[start..index].Trim());
                start = index + 1;
            }
        }

        items.Add(list[start..].Trim());
        return [.. items];
    }

    [Fact]
    public void Adoption_migration_is_assertive_and_non_destructive()
    {
        var sql = AdoptCanonicalCustodyProofsBaseline.AdoptionSql;
        Assert.Contains("custody.proof_upload_sessions", sql, StringComparison.Ordinal);
        Assert.Contains("custody.proofs", sql, StringComparison.Ordinal);
        Assert.Contains("proofs_append_only", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE TABLE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ALTER TABLE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DROP TABLE", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Worker_transaction_uses_only_local_worker_role()
    {
        var source = File.ReadAllText(TestRepository.GetPath(
            "src/BuildingBlocks/Paqueteria.Infrastructure/Tenancy/WorkerTenantTransactionContext.cs"));
        Assert.Contains("SET LOCAL ROLE paqueteria_worker", source, StringComparison.Ordinal);
        Assert.DoesNotContain("SET ROLE paqueteria_worker", source, StringComparison.Ordinal);
        Assert.Contains("set_config('app.current_user_id'", source, StringComparison.Ordinal);
        Assert.Contains("set_config('app.current_org_ids'", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Custody_has_no_local_file_or_mutable_singleton_processing()
    {
        var root = TestRepository.GetPath("src/Modules/Custody");
        var source = string.Join(
            '\n',
            Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                .Select(File.ReadAllText));
        Assert.DoesNotContain("FileStream", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Path.GetTempPath", source, StringComparison.Ordinal);
        Assert.DoesNotContain("IFormFile", source, StringComparison.Ordinal);
        Assert.DoesNotContain("multipart/form-data", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("{ObjectKey}", source, StringComparison.Ordinal);
        Assert.DoesNotContain("LogError(exception", source, StringComparison.Ordinal);
        Assert.DoesNotContain("static Dictionary<Guid", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Api_does_not_host_processor_and_worker_does_not_host_realtime_dispatchers()
    {
        var api = File.ReadAllText(TestRepository.GetPath("src/Paqueteria.Api/Program.cs"));
        var worker = File.ReadAllText(TestRepository.GetPath("src/Paqueteria.Worker/Program.cs"));
        Assert.DoesNotContain("ProofValidationWorker", api, StringComparison.Ordinal);
        Assert.DoesNotContain("IProofValidationProcessor", api, StringComparison.Ordinal);
        Assert.DoesNotContain("Realtime", worker, StringComparison.Ordinal);
    }

    [Fact]
    public void Session_vocabulary_remains_exactly_v06()
    {
        Assert.Equal(
            ["Created", "Uploaded", "Validating", "Ready", "Rejected", "Expired", "Consumed"],
            Enum.GetNames<ProofUploadSessionStatus>());
        Assert.Equal(
            ["PickupPhoto", "DeliveryPhoto", "Signature", "DeliveryCode", "ReturnPhoto"],
            Enum.GetNames<ProofType>());
    }
}
