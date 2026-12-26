using System.Text.Json;
using System.Text.Json.Serialization;
using Custody.Application.ProofUploads;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Organizations.Application.Session;
using Organizations.Endpoints.Authorization;
using Organizations.Endpoints.Tenancy;
using Paqueteria.Application;
using Paqueteria.Application.Idempotency;
using Paqueteria.Application.Tenancy;

namespace Custody.Endpoints;

public static class ProofEndpoints
{
    /// <summary>
    /// SEC-004 (owner answer Q2, "60 cada paso"): <c>createProofUploadSession</c>, <c>RateLimits:ProofUploadSession</c>
    /// (60 per minute) per driver. The host registers it with every other policy.
    /// </summary>
    public const string UploadSessionRateLimitPolicy = "Custody.ProofUploadSession";

    /// <summary>
    /// SEC-004 (owner answer Q2): <c>finalizeProof</c>, <c>RateLimits:ProofFinalize</c> (60 per minute) per driver, a
    /// budget of its own.
    /// </summary>
    public const string FinalizeRateLimitPolicy = "Custody.ProofFinalize";

    private static readonly JsonSerializerOptions RequestJsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    };

    public static IEndpointRouteBuilder MapProofEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(
                "/api/v1/orders/{orderId}/proof-upload-sessions",
                CreateUploadSessionAsync)
            .RequireAuthorization(OrganizationPolicies.ActiveOrganizationMember)
            .RequireTenantContext(StatusCodes.Status403Forbidden)
            .RequireRateLimiting(ProofEndpoints.UploadSessionRateLimitPolicy)
            .WithName("createProofUploadSession")
            .WithTags("Custody")
            .Accepts<CreateProofUploadSessionRequest>("application/json")
            .Produces<ProofUploadSessionResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        endpoints.MapPost("/api/v1/orders/{orderId}/proofs", FinalizeProofAsync)
            .RequireAuthorization(OrganizationPolicies.ActiveOrganizationMember)
            .RequireTenantContext(StatusCodes.Status403Forbidden)
            .RequireRateLimiting(ProofEndpoints.FinalizeRateLimitPolicy)
            .WithName("finalizeProof")
            .WithTags("Custody")
            .Accepts<FinalizeProofRequest>("application/json")
            .Produces<ProofResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return endpoints;
    }

    private static async Task<IResult> CreateUploadSessionAsync(
        string orderId,
        HttpContext httpContext,
        IOrganizationRequestSession session,
        ITenantContext tenantContext,
        IProofUploadSessionService service,
        OfflineOperationAgePolicy offlinePolicy,
        IClock clock,
        CancellationToken cancellationToken)
    {
        CreateProofUploadSessionRequest? request;
        try
        {
            request = await httpContext.Request.ReadFromJsonAsync<CreateProofUploadSessionRequest>(
                RequestJsonOptions,
                cancellationToken);
        }
        catch (JsonException)
        {
            return Conflict("INVALID_REQUEST");
        }

        if (!TryReadContext(
                orderId,
                httpContext,
                session,
                tenantContext,
                out var parsedOrderId,
                out var actorId,
                out var organizationId,
                out var idempotencyKey) ||
            request is null ||
            request.ExtensionData is { Count: > 0 } ||
            !ProofRequestPolicy.IsSupportedProofType(request.ProofType) ||
            request.SizeBytes is not > 0 ||
            (request.Sha256 is not null &&
             !ProofRequestPolicy.TryParseSha256(request.Sha256, out _)) ||
            string.IsNullOrWhiteSpace(request.ContentType))
        {
            return Conflict("INVALID_REQUEST");
        }

        if (OfflineRejection(offlinePolicy.Evaluate(request.ClientOccurredAt, clock.UtcNow)) is { } rejected)
        {
            return rejected;
        }

        try
        {
            var validRequest = request;
            var result = await service.CreateAsync(
                new CreateProofUploadSessionCommand(
                    actorId,
                    organizationId,
                    session.MfaSatisfied,
                    idempotencyKey,
                    parsedOrderId,
                    validRequest.ProofType!,
                    validRequest.ContentType!,
                    validRequest.SizeBytes!.Value,
                    validRequest.Sha256 is null
                        ? null
                        : Convert.FromHexString(validRequest.Sha256),
                    httpContext.TraceIdentifier),
                cancellationToken);
            return Results.Created(
                $"/api/v1/orders/{parsedOrderId:D}/proof-upload-sessions/{result.Id:D}",
                new ProofUploadSessionResponse(
                    result.Id,
                    result.Status,
                    result.UploadUrl,
                    result.ObjectKey,
                    result.ExpiresAt,
                    result.RequiredHeaders));
        }
        catch (Exception exception)
        {
            return ToProblem(
                exception,
                () => TenantCapabilityGate.Refused(session, tenantContext, TenantCapabilities.CreateProofUploadSession),
                cancellationToken);
        }
    }

    private static async Task<IResult> FinalizeProofAsync(
        string orderId,
        HttpContext httpContext,
        IOrganizationRequestSession session,
        ITenantContext tenantContext,
        IProofFinalizationService service,
        OfflineOperationAgePolicy offlinePolicy,
        IClock clock,
        CancellationToken cancellationToken)
    {
        FinalizeProofRequest? request;
        try
        {
            request = await httpContext.Request.ReadFromJsonAsync<FinalizeProofRequest>(
                RequestJsonOptions,
                cancellationToken);
        }
        catch (JsonException)
        {
            return Conflict("INVALID_REQUEST");
        }

        if (!TryReadContext(
                orderId,
                httpContext,
                session,
                tenantContext,
                out var parsedOrderId,
                out var actorId,
                out var organizationId,
                out var idempotencyKey) ||
            request is null ||
            request.ExtensionData is { Count: > 0 } ||
            request.UploadSessionId is not { } uploadSessionId ||
            uploadSessionId == Guid.Empty ||
            !ProofRequestPolicy.IsSupportedProofType(request.ProofType) ||
            request.CapturedAt is not { } capturedAt ||
            !ProofRequestPolicy.TryParseSha256(request.Sha256, out var sha256) ||
            CarriesLocation(request))
        {
            return Conflict("INVALID_REQUEST");
        }

        // captured_at is the offline capture instant of a POD replay (AI-05 x-offline-operation-age).
        if (OfflineRejection(offlinePolicy.Evaluate(capturedAt, clock.UtcNow)) is { } rejected)
        {
            return rejected;
        }

        try
        {
            var validRequest = request;
            var result = await service.FinalizeAsync(
                new FinalizeProofCommand(
                    actorId,
                    organizationId,
                    session.MfaSatisfied,
                    idempotencyKey,
                    parsedOrderId,
                    validRequest.UploadSessionId!.Value,
                    validRequest.ProofType!,
                    sha256,
                    validRequest.CapturedAt!.Value,
                    validRequest.RecipientName,
                    httpContext.TraceIdentifier),
                cancellationToken);
            return Results.Created(
                $"/api/v1/orders/{parsedOrderId:D}/proofs/{result.Id:D}",
                new ProofResponse(
                    result.Id,
                    result.ProofType,
                    result.Sha256,
                    result.CapturedAt));
        }
        catch (Exception exception)
        {
            return ToProblem(
                exception,
                () => TenantCapabilityGate.Refused(session, tenantContext, TenantCapabilities.FinalizeProof),
                cancellationToken);
        }
    }

    /// <summary>
    /// PROOF-LOCATION-REJECTED-2026-12-26: <c>custody.proofs</c> is append-only, so a capture point would stay forever.
    /// A number in <c>lat</c> or <c>lng</c>, 0 included, is a malformed request; an absent property or an explicit
    /// null carries no location. The properties stay on <see cref="FinalizeProofRequest"/> so a number is seen here
    /// and never relies on how unknown members are handled.
    /// </summary>
    private static bool CarriesLocation(FinalizeProofRequest request) =>
        request.Latitude is not null || request.Longitude is not null;

    private static bool TryReadContext(
        string orderId,
        HttpContext context,
        IOrganizationRequestSession session,
        ITenantContext tenantContext,
        out Guid parsedOrderId,
        out Guid actorId,
        out Guid organizationId,
        out string idempotencyKey)
    {
        parsedOrderId = default;
        actorId = default;
        organizationId = default;
        idempotencyKey = string.Empty;
        var values = context.Request.Headers["Idempotency-Key"];
        return Guid.TryParseExact(orderId, "D", out parsedOrderId) &&
            parsedOrderId != Guid.Empty &&
            session.IsActive &&
            session.UserId is { } userId &&
            (actorId = userId) != Guid.Empty &&
            tenantContext.IsSelected &&
            (organizationId = tenantContext.OrganizationId) != Guid.Empty &&
            values.Count == 1 &&
            IdempotencyKeyPolicy.IsValid(values[0]) &&
            (idempotencyKey = values[0]!).Length > 0;
    }

    /// <summary>
    /// OPS-003-SERVER-72H-REJECTION: an operation captured more than 72 hours ago is refused before
    /// any service, storage or database work; a client clock beyond the tolerance is an invalid request.
    /// </summary>
    private static IResult? OfflineRejection(OfflineOperationAge age) => age switch
    {
        OfflineOperationAge.Expired => Conflict(OfflineOperationAgePolicy.ExpiredCode),
        OfflineOperationAge.AheadOfServerClock => Conflict("INVALID_REQUEST"),
        _ => null,
    };

    private static IResult ToProblem(
        Exception exception,
        Func<IResult> refused,
        CancellationToken cancellationToken) =>
        exception switch
        {
            OperationCanceledException when cancellationToken.IsCancellationRequested => throw exception,
            ProofForbiddenException => refused(),
            ProofNotFoundException => NotFound(),
            ProofConflictException conflict => Conflict(PublicCode(conflict.Code)),
            ProofStorageUnavailableException => Unavailable(),
            _ => Unavailable(),
        };

    private static string PublicCode(string code) => code switch
    {
        "INVALID_REQUEST" => code,
        "IDEMPOTENCY_CONFLICT" => code,
        "ORDER_STATE_NOT_ALLOWED" => code,
        "UPLOAD_SESSION_NOT_READY" => code,
        "PROOF_OBJECT_NOT_READY" => code,
        "PII_PROTECTION_UNAVAILABLE" => code,
        _ => "CONFLICT",
    };

    private static IResult Conflict(string code) =>
        Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "Conflict.",
            extensions: new Dictionary<string, object?> { ["code"] = code });

    private static IResult Forbidden() =>
        Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Forbidden.");

    private static IResult NotFound() =>
        Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not Found.");

    private static IResult Unavailable() =>
        Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Service unavailable.");
}

public sealed record CreateProofUploadSessionRequest(
    [property: JsonPropertyName("proof_type")] string? ProofType,
    [property: JsonPropertyName("content_type")] string? ContentType,
    [property: JsonPropertyName("size_bytes")] long? SizeBytes,
    [property: JsonPropertyName("sha256")] string? Sha256,
    [property: JsonPropertyName("client_occurred_at")] DateTimeOffset? ClientOccurredAt = null)
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }
}

public sealed record ProofUploadSessionResponse(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("upload_url")] string UploadUrl,
    [property: JsonPropertyName("object_key")] string ObjectKey,
    [property: JsonPropertyName("expires_at")] DateTimeOffset ExpiresAt,
    [property: JsonPropertyName("required_headers")] IReadOnlyDictionary<string, string> RequiredHeaders);

public sealed record FinalizeProofRequest(
    [property: JsonPropertyName("upload_session_id")] Guid? UploadSessionId,
    [property: JsonPropertyName("proof_type")] string? ProofType,
    [property: JsonPropertyName("captured_at")] DateTimeOffset? CapturedAt,
    [property: JsonPropertyName("sha256")] string? Sha256,
    // PROOF-LOCATION-REJECTED-2026-12-26: read only to refuse a number; never forwarded or stored.
    [property: JsonPropertyName("lat")] double? Latitude,
    [property: JsonPropertyName("lng")] double? Longitude,
    [property: JsonPropertyName("recipient_name")] string? RecipientName)
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }
}

public sealed record ProofResponse(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("proof_type")] string ProofType,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("captured_at")] DateTimeOffset CapturedAt);
