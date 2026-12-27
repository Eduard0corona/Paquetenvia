using System.Text.RegularExpressions;
using Paqueteria.Application.Idempotency;
using Paqueteria.ContractTests.Support;
using YamlDotNet.RepresentationModel;

namespace Paqueteria.ContractTests;

/// <summary>
/// POD-001 request DTOs and the OPS-003-SERVER-72H-REJECTION conflict vocabulary against AI-05.
/// </summary>
public sealed class CustodyOpenApiImplementationTests
{
    private static readonly string[] ProofConflictCodes =
    [
        "CONFLICT",
        "IDEMPOTENCY_CONFLICT",
        "INVALID_REQUEST",
        "OFFLINE_OPERATION_EXPIRED",
        "ORDER_STATE_NOT_ALLOWED",
        "PII_PROTECTION_UNAVAILABLE",
        "PROOF_OBJECT_NOT_READY",
        "UPLOAD_SESSION_NOT_READY",
    ];

    [Fact]
    public void Proof_request_DTOs_match_AI05_properties()
    {
        var schemas = Schemas();
        Assert.Equal(
            PropertyNames(schemas.Mapping("CreateProofUploadSessionRequest")),
            JsonPropertyNames("CreateProofUploadSessionRequest"));
        Assert.Equal(
            PropertyNames(schemas.Mapping("FinalizeProofRequest")),
            JsonPropertyNames("FinalizeProofRequest"));
        Assert.Contains("client_occurred_at", JsonPropertyNames("CreateProofUploadSessionRequest"));
        Assert.DoesNotContain(
            "client_occurred_at",
            RequiredPropertyNames(schemas.Mapping("CreateProofUploadSessionRequest")));
        Assert.Contains("captured_at", RequiredPropertyNames(schemas.Mapping("FinalizeProofRequest")));
    }

    /// <summary>
    /// PROOF-LOCATION-REJECTED-2026-12-26: AI-05 admits lat and lng only as null, records the delta, and the endpoint
    /// refuses a number at its request validation while keeping both members to see it.
    /// </summary>
    [Fact]
    public void Finalize_proof_admits_lat_and_lng_only_as_null_and_the_endpoint_refuses_a_number()
    {
        var properties = Schemas().Mapping("FinalizeProofRequest").Mapping("properties");
        foreach (var name in new[] { "lat", "lng" })
        {
            var property = properties.Mapping(name);
            Assert.Equal("null", property.Scalar("type"));
            Assert.Equal(
                "Must be absent or null; since PROOF-LOCATION-REJECTED-2026-12-26 a number is refused with 409 " +
                "INVALID_REQUEST and custody.proofs.captured_point stays NULL.",
                property.Scalar("description"));
        }

        Assert.DoesNotContain("lat", RequiredPropertyNames(Schemas().Mapping("FinalizeProofRequest")));
        Assert.DoesNotContain("lng", RequiredPropertyNames(Schemas().Mapping("FinalizeProofRequest")));
        var delta = Assert.Single(
            YamlNodes.LoadMapping(RepositoryPaths.Normative("contracts", "AI-05_OPENAPI.yaml"))
                .Mapping("x-pilot-contract-deltas").Sequence("entries").Children.Cast<YamlMappingNode>(),
            entry => entry.Scalar("id") == "PROOF-LOCATION-REJECTED");
        Assert.Equal("DECIDED", delta.Scalar("status"));
        Assert.StartsWith("PROOF-LOCATION-REJECTED-2026-12-26 ", delta.Scalar("decision"), StringComparison.Ordinal);

        var source = EndpointSource();
        Assert.Contains("[property: JsonPropertyName(\"lat\")] double? Latitude,", source, StringComparison.Ordinal);
        Assert.Contains("[property: JsonPropertyName(\"lng\")] double? Longitude,", source, StringComparison.Ordinal);
        Assert.Contains(
            "!ProofRequestPolicy.TryParseSha256(request.Sha256, out var sha256) ||\n            CarriesLocation(request))",
            source.ReplaceLineEndings("\n"),
            StringComparison.Ordinal);
        Assert.Contains("request.Latitude is not null || request.Longitude is not null", source, StringComparison.Ordinal);
        Assert.DoesNotContain("validRequest.Latitude", source, StringComparison.Ordinal);
        Assert.DoesNotContain("validRequest.Longitude", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Both_proof_operations_declare_the_coded_409_the_endpoints_emit()
    {
        var root = YamlNodes.LoadMapping(RepositoryPaths.Normative("contracts", "AI-05_OPENAPI.yaml"));
        foreach (var path in new[] { "/orders/{orderId}/proof-upload-sessions", "/orders/{orderId}/proofs" })
        {
            Assert.Equal(
                "#/components/responses/ProofConflict",
                root.Mapping("paths").Mapping(path).Mapping("post").Mapping("responses").Mapping("409").Scalar("$ref"));
        }

        var problem = Schemas().Mapping("ProofConflictProblem");
        Assert.Equal(["code", "status", "title", "type"], RequiredPropertyNames(problem));
        Assert.Equal(
            ProofConflictCodes,
            problem.Mapping("properties").Mapping("code").Sequence("enum").Children
                .Select(node => Assert.IsType<YamlScalarNode>(node).Value!)
                .Order(StringComparer.Ordinal)
                .ToArray());

        var source = EndpointSource();
        foreach (var code in ProofConflictCodes.Except(["CONFLICT", OfflineOperationAgePolicy.ExpiredCode]))
        {
            Assert.Contains($"\"{code}\" => code", source, StringComparison.Ordinal);
        }

        Assert.Contains("_ => \"CONFLICT\"", source, StringComparison.Ordinal);
        Assert.Contains("Conflict(OfflineOperationAgePolicy.ExpiredCode)", source, StringComparison.Ordinal);
        Assert.Contains("offlinePolicy.Evaluate(request.ClientOccurredAt, clock.UtcNow)", source, StringComparison.Ordinal);
        Assert.Contains("offlinePolicy.Evaluate(capturedAt, clock.UtcNow)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void The_offline_age_rule_names_exactly_the_three_fixed_replay_operations_and_openIncident()
    {
        var root = YamlNodes.LoadMapping(RepositoryPaths.Normative("contracts", "AI-05_OPENAPI.yaml"));
        var operations = root.Mapping("x-offline-operation-age").Mapping("operations");
        Assert.Equal(
            ["createProofUploadSession", "finalizeProof", "openIncident", "transitionOrder"],
            operations.Children.Keys.Select(key => Assert.IsType<YamlScalarNode>(key).Value!).Order(StringComparer.Ordinal));
        // The three driver replay operations take the fixed shared policy (a plain value); only
        // openIncident carries its own configurable limits (IncidentsOpenApiImplementationTests).
        Assert.Equal("captured_at (required)", operations.Scalar("finalizeProof"));
        Assert.Equal("client_occurred_at (optional)", operations.Scalar("createProofUploadSession"));
        Assert.Equal("client_occurred_at (optional)", operations.Scalar("transitionOrder"));
        Assert.IsType<YamlMappingNode>(operations.Children[new YamlScalarNode("openIncident")]);
        Assert.Equal(
            [
                "OPS-003-OFFLINE-72H",
                "OPS-003-SERVER-72H-REJECTION",
                "OPS-003-INCIDENT-72H-UNIFICATION",
                "OPS-003-INCIDENT-72H-UNIFICATION-CONFIGURABLE-2026-09-27",
                "OPS-003-INCIDENT-AGE-CAP-72H-2026-09-27",
            ],
            root.Mapping("x-offline-operation-age").Sequence("decisions").Children
                .Select(node => Assert.IsType<YamlScalarNode>(node).Value!));
    }

    /// <summary>
    /// API-INC-LIST-PROOFS-2026-09-29: listOrderProofs publishes exactly the route, statuses, query parameter and
    /// page the read endpoint implements, and each item is the existing Proof representation.
    /// </summary>
    [Fact]
    public void List_order_proofs_publishes_the_metadata_page_the_read_endpoint_implements()
    {
        var root = YamlNodes.LoadMapping(RepositoryPaths.Normative("contracts", "AI-05_OPENAPI.yaml"));
        var operation = root.Mapping("paths").Mapping("/orders/{orderId}/proofs").Mapping("get");
        Assert.Equal("listOrderProofs", operation.Scalar("operationId"));
        var responses = operation.Mapping("responses");
        var declared = responses.Children.Keys.Select(key => Assert.IsType<YamlScalarNode>(key).Value!)
            .Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["200", "401", "403", "404", "409", "503"], declared);

        var source = ReadEndpointSource();
        Assert.Contains("endpoints.MapGet(\"/api/v1/orders/{orderId}/proofs\", ListOrderProofsAsync)", source, StringComparison.Ordinal);
        Assert.Contains(".WithName(\"listOrderProofs\")", source, StringComparison.Ordinal);
        Assert.Equal(
            declared,
            Regex.Matches(source, @"\.Produces(?:Problem)?(?:<[^>]+>)?\(StatusCodes\.Status(\d{3})")
                .Select(match => match.Groups[1].Value)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray());
        Assert.Equal("#/components/responses/UniformNotFound", responses.Mapping("404").Scalar("$ref"));
        Assert.Equal("#/components/responses/ProofConflict", responses.Mapping("409").Scalar("$ref"));
        Assert.Equal(
            "#/components/schemas/ProofPage",
            responses.Mapping("200").Mapping("content").Mapping("application/json").Mapping("schema").Scalar("$ref"));

        // The only query parameter is the cursor, bounded as the codec bounds it.
        var parameters = operation.Sequence("parameters").Children.Cast<YamlMappingNode>().ToArray();
        Assert.Equal(
            ["#/components/parameters/OrganizationContext", "#/components/parameters/OrderId"],
            parameters.Take(2).Select(parameter => parameter.Scalar("$ref")));
        var cursor = Assert.Single(parameters.Skip(2));
        Assert.Equal("cursor", cursor.Scalar("name"));
        Assert.Equal("query", cursor.Scalar("in"));
        Assert.Equal(
            Custody.Application.ProofUploads.ProofCursorCodec.MaximumLength,
            int.Parse(cursor.Mapping("schema").Scalar("maxLength"), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Contains("!string.Equals(key, \"cursor\", StringComparison.Ordinal)", source, StringComparison.Ordinal);

        // Each item is exactly the Proof representation finalizeProof returns.
        var page = Schemas().Mapping("ProofPage");
        Assert.Equal(["items", "next_cursor"], PropertyNames(page));
        Assert.Equal(["items", "next_cursor"], RequiredPropertyNames(page));
        Assert.Equal(
            "#/components/schemas/Proof",
            page.Mapping("properties").Mapping("items").Mapping("items").Scalar("$ref"));
        Assert.Equal(["captured_at", "id", "proof_type", "sha256"], PropertyNames(Schemas().Mapping("Proof")));
        Assert.Contains("new ProofResponse(proof.Id, proof.ProofType, proof.Sha256, proof.CapturedAt)", source, StringComparison.Ordinal);
    }

    private static string ReadEndpointSource() =>
        File.ReadAllText(Path.Combine(
            RepositoryPaths.Root, "src", "Modules", "Custody", "Custody.Endpoints", "ProofReadEndpoints.cs"));

    private static YamlMappingNode Schemas() =>
        YamlNodes.LoadMapping(RepositoryPaths.Normative("contracts", "AI-05_OPENAPI.yaml"))
            .Mapping("components").Mapping("schemas");

    private static string[] PropertyNames(YamlMappingNode schema) =>
        schema.Mapping("properties").Children.Keys
            .Select(key => Assert.IsType<YamlScalarNode>(key).Value!)
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static string[] RequiredPropertyNames(YamlMappingNode schema) =>
        schema.Sequence("required").Children
            .Select(node => Assert.IsType<YamlScalarNode>(node).Value!)
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static string EndpointSource() =>
        File.ReadAllText(Path.Combine(
            RepositoryPaths.Root, "src", "Modules", "Custody", "Custody.Endpoints", "ProofEndpoints.cs"));

    /// <summary>
    /// The JSON names of one positional request record in ProofEndpoints.cs. The test project does not
    /// reference Custody.Endpoints, so the declaration is read from source, from the record header to
    /// the end of its parameter list.
    /// </summary>
    private static string[] JsonPropertyNames(string record)
    {
        var source = EndpointSource();
        var start = source.IndexOf($"public sealed record {record}(", StringComparison.Ordinal);
        Assert.True(start >= 0, $"{record} is not declared in ProofEndpoints.cs");
        var terminator = Regex.Match(source[start..], "\\)\\r?\\n\\{", RegexOptions.CultureInvariant);
        Assert.True(terminator.Success, $"{record} parameter list is not terminated");
        var end = start + terminator.Index;
        return Regex.Matches(source[start..end], "JsonPropertyName\\(\"([a-z0-9_]+)\"\\)", RegexOptions.CultureInvariant)
            .Select(match => match.Groups[1].Value)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }
}
