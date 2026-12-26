using Custody.Domain;

namespace Custody.Application.ProofUploads;

public sealed record CreateProofUploadSessionCommand(
    Guid ActorId,
    Guid OrganizationId,
    bool MfaSatisfied,
    string IdempotencyKey,
    Guid OrderId,
    string ProofType,
    string ContentType,
    long SizeBytes,
    byte[]? Sha256,
    string? RequestId);

public sealed record ProofUploadSessionResult(
    Guid Id,
    Guid OrderId,
    string ObjectKey,
    string UploadUrl,
    IReadOnlyDictionary<string, string> RequiredHeaders,
    DateTimeOffset ExpiresAt,
    string Status);

/// <summary>
/// POD-001 finalization. PROOF-LOCATION-REJECTED-2026-12-26: it carries no capture location; finalizeProof refuses a
/// number in <c>lat</c> or <c>lng</c> before this command exists, and <c>custody.proofs.captured_point</c> is always NULL.
/// </summary>
public sealed record FinalizeProofCommand(
    Guid ActorId,
    Guid OrganizationId,
    bool MfaSatisfied,
    string IdempotencyKey,
    Guid OrderId,
    Guid UploadSessionId,
    string ProofType,
    byte[] Sha256,
    DateTimeOffset CapturedAt,
    string? RecipientName,
    string? RequestId);

public sealed record ProofResult(
    Guid Id,
    Guid OrderId,
    Guid UploadSessionId,
    string ProofType,
    string ContentType,
    long SizeBytes,
    string Sha256,
    DateTimeOffset CapturedAt,
    DateTimeOffset CreatedAt);

public interface IProofUploadSessionService
{
    Task<ProofUploadSessionResult> CreateAsync(
        CreateProofUploadSessionCommand command,
        CancellationToken cancellationToken);
}

public static class ProofRequestPolicy
{
    public static bool IsSupportedProofType(string? value) =>
        value is "PICKUP_PHOTO" or "DELIVERY_PHOTO" or "SIGNATURE" or "DELIVERY_CODE" or "RETURN_PHOTO";

    public static bool TryParseSha256(string? value, out byte[] bytes)
    {
        bytes = [];
        if (value is null || value.Length != 64)
        {
            return false;
        }

        try
        {
            bytes = Convert.FromHexString(value);
            return bytes.Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

public interface IProofFinalizationService
{
    Task<ProofResult> FinalizeAsync(
        FinalizeProofCommand command,
        CancellationToken cancellationToken);
}

public sealed record GetProofDownloadCommand(
    Guid ActorId,
    Guid OrganizationId,
    bool MfaSatisfied,
    Guid ProofId,
    string? RequestId = null);

public sealed record ProofDownloadResult(
    Guid ProofId,
    string DownloadUrl);

public interface IProofDownloadService
{
    Task<ProofDownloadResult> GetInternalDownloadAsync(
        GetProofDownloadCommand command,
        CancellationToken cancellationToken);
}

public sealed record ProofUploadGrant(
    string ObjectKey,
    string Url,
    IReadOnlyDictionary<string, string> RequiredHeaders,
    DateTimeOffset ExpiresAt);

public sealed record ProofObjectDescriptor(
    string ObjectKey,
    long SizeBytes,
    string ContentType,
    string ETag,
    string? VersionId,
    IReadOnlyDictionary<string, string> Metadata,
    DateTimeOffset? LastModified = null);

public sealed record ValidatedProofObject(
    Guid SessionId,
    Guid OrderId,
    Guid OwnerOrganizationId,
    string ProofType,
    string QuarantineObjectKey,
    string FinalObjectKey,
    long SizeBytes,
    string ContentType,
    byte[] Sha256,
    string ETag,
    string? VersionId);

public interface IProofObjectStorage
{
    bool IsEnabled { get; }

    /// <summary>
    /// ADP-001: obtains whatever signing material <see cref="CreateUploadGrantAsync"/> needs over the
    /// network (for Azure Blob, the user delegation key). Called before the tenant transaction and
    /// the idempotency lock are taken, so granting inside the transaction never waits on the
    /// storage service. Providers that sign locally (S3) need nothing.
    /// </summary>
    Task PrepareUploadGrantAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task<bool> CheckHealthAsync(CancellationToken cancellationToken);

    Task<ProofUploadGrant> CreateUploadGrantAsync(
        Guid ownerOrganizationId,
        Guid orderId,
        Guid sessionId,
        Guid requestedBy,
        ProofType proofType,
        string contentType,
        long sizeBytes,
        byte[]? sha256,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken);

    IAsyncEnumerable<ProofObjectDescriptor> ListQuarantineAsync(CancellationToken cancellationToken);

    Task<Stream> OpenReadAsync(
        string objectKey,
        string? versionId,
        CancellationToken cancellationToken);

    Task PromoteAsync(ValidatedProofObject proof, CancellationToken cancellationToken);

    Task<ProofObjectDescriptor?> HeadAsync(string objectKey, CancellationToken cancellationToken);

    Task DeleteQuarantineAsync(string objectKey, string? versionId, CancellationToken cancellationToken);

    Task<string> CreateInternalDownloadUrlAsync(string objectKey, CancellationToken cancellationToken);

    /// <summary>
    /// RETENTION-DELETIONS-2026-12-26 (AI-24 <c>privacy_retention.steps.custody_proof_objects</c>): the keys of every
    /// object stored under the order's two prefixes (<see cref="ProofObjectKeys.OrderPrefixes"/>), promoted proofs and
    /// quarantine leftovers alike. It fails when the store cannot be listed, so a missing container is never read as
    /// "nothing left to delete".
    /// </summary>
    IAsyncEnumerable<string> ListOrderObjectKeysAsync(
        Guid ownerOrganizationId,
        Guid orderId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Deletes one object of the order, together with its snapshots where the store keeps any, and says whether it was
    /// there. A key outside the order's two prefixes is refused (<c>NOT_AN_ORDER_OBJECT</c>) before any call.
    /// </summary>
    Task<ProofObjectDeletion> DeleteOrderObjectAsync(
        Guid ownerOrganizationId,
        Guid orderId,
        string objectKey,
        CancellationToken cancellationToken);
}

/// <summary>The outcome of <see cref="IProofObjectStorage.DeleteOrderObjectAsync"/>.</summary>
public enum ProofObjectDeletion
{
    Deleted,
    AlreadyAbsent,
}

public interface IProofThreatScanner
{
    bool IsEnabled { get; }

    ValueTask<ProofThreatScanResult> ScanAsync(Stream content, CancellationToken cancellationToken);

    /// <summary>
    /// Scans the stored object. In-process scanners inspect <paramref name="content"/>; an
    /// out-of-band scanner (ADP-001 Defender for Storage) reads the verdict recorded for
    /// <paramref name="descriptor"/> and answers <see cref="ProofThreatScanResult.Pending"/> while
    /// no verdict covers the current content.
    /// </summary>
    ValueTask<ProofThreatScanResult> ScanAsync(
        ProofObjectDescriptor descriptor,
        Stream content,
        CancellationToken cancellationToken) => ScanAsync(content, cancellationToken);

    /// <summary>
    /// True while an out-of-band verdict for the object does not exist yet. The Worker then leaves
    /// the object in quarantine and the session untouched, and looks again on a later pass.
    /// </summary>
    ValueTask<bool> IsVerdictPendingAsync(
        ProofObjectDescriptor descriptor,
        CancellationToken cancellationToken) => ValueTask.FromResult(false);

    /// <summary>Readiness of the scanner itself; fails closed.</summary>
    ValueTask<bool> CheckHealthAsync(CancellationToken cancellationToken) => ValueTask.FromResult(IsEnabled);
}

public sealed record ProofThreatScanResult(bool IsSafe, string Code)
{
    public const string PendingCode = "SCAN_PENDING";

    public static ProofThreatScanResult Safe { get; } = new(true, "SAFE");

    /// <summary>No verdict yet: never safe, never a rejection; the object stays quarantined.</summary>
    public static ProofThreatScanResult Pending { get; } = new(false, PendingCode);

    public bool IsPending => !IsSafe && Code == PendingCode;
}

public interface IProofValidationProcessor
{
    Task ProcessAvailableAsync(CancellationToken cancellationToken);
}

public interface IProofTelemetry
{
    void SessionCompleted(string proofType);
    void ObjectDiscovered();
    void ProcessingCompleted(string proofType, string outcome, string reasonCode, double milliseconds);
    void StaleValidationRecovered(string proofType);
    void FinalizationCompleted(string proofType);
    void StorageFailure(string reasonCode);
}

public abstract class ProofUploadException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public sealed class ProofForbiddenException() : ProofUploadException("FORBIDDEN");
public sealed class ProofNotFoundException() : ProofUploadException("NOT_FOUND");
public sealed class ProofConflictException(string code) : ProofUploadException(code);
public sealed class ProofStorageUnavailableException() : ProofUploadException("PROOF_STORAGE_UNAVAILABLE");

/// <summary>
/// The quarantine object changed after it was validated (a conditional copy failed). The session is
/// rejected with <c>SOURCE_OBJECT_CHANGED</c>, exactly as the S3 412 path.
/// </summary>
public sealed class ProofObjectChangedException() : ProofUploadException("SOURCE_OBJECT_CHANGED");
