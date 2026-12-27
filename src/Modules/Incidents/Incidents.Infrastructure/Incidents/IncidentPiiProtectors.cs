using System.Security.Cryptography;
using System.Text;
using Incidents.Application.Incidents;
using Paqueteria.Infrastructure.Security.Pii;

namespace Incidents.Infrastructure.Incidents;

/// <summary>
/// The default: nothing protects the description or the resolution reason, so nothing may be
/// persisted. INC-001 turns this into a 503 and writes no incident, evidence, reservation, status
/// change or audit entry at all.
/// </summary>
public sealed class DisabledIncidentPiiProtector : IIncidentPiiProtector
{
    public byte[] Protect(string plaintext, string keyVersion) =>
        throw new IncidentPiiProtectionUnavailableException();

    public Task<ProtectedIncidentValue> ProtectAsync(
        IncidentPiiBinding binding,
        IncidentPiiField field,
        string plaintext,
        CancellationToken cancellationToken) =>
        Task.FromException<ProtectedIncidentValue>(new IncidentPiiProtectionUnavailableException());
}

/// <summary>
/// The deterministic synthetic protector, following the GEO-001 precedent: a one-way transform
/// that is stable for the same input and key version, so a replay reproduces the same stored
/// bytes, and never reversible to the plaintext it replaces. It is DEV_SYNTHETIC_ONLY and the
/// module refuses to select it outside Development, Testing and authorized DevSynthetic. Its key
/// version is the synthetic <c>Incidents:PiiKeyVersion</c> label chosen by the server deployment.
/// The description keeps its original transform; the resolution reason has its own prefix, so the
/// two fields never produce the same bytes for the same text.
/// </summary>
public sealed class DeterministicMockIncidentPiiProtector(string keyVersion = DeterministicMockIncidentPiiProtector.DefaultKeyVersion)
    : IIncidentPiiProtector
{
    public const string DefaultKeyVersion = "inc001-v1";

    public string KeyVersion { get; } = keyVersion;

    /// <summary>The description transform.</summary>
    public byte[] Protect(string plaintext, string keyVersion) =>
        Protect(IncidentPiiField.Description, plaintext, keyVersion);

    public byte[] Protect(IncidentPiiField field, string plaintext, string keyVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(plaintext);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyVersion);
        var prefix = field switch
        {
            IncidentPiiField.Description => "INC-001-MOCK",
            IncidentPiiField.ResolutionReason => "INC-001-MOCK-RESOLUTION-REASON",
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };
        return SHA256.HashData(Encoding.UTF8.GetBytes($"{prefix}\0{keyVersion}\0{plaintext}"));
    }

    public Task<ProtectedIncidentValue> ProtectAsync(
        IncidentPiiBinding binding,
        IncidentPiiField field,
        string plaintext,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ProtectedIncidentValue(Protect(field, plaintext, KeyVersion), KeyVersion));
    }
}

/// <summary>
/// ADP-001-PII-KEYVAULT-ENVELOPE: production protector. The description and the resolution reason
/// are each sealed with their own AES-256-GCM data key wrapped by the Key Vault key, under their own
/// purpose; Key Vault supplies the version and <c>Incidents:PiiKeyVersion</c> is ignored. Any failure
/// becomes <see cref="IncidentPiiProtectionUnavailableException"/> (503, nothing written).
/// </summary>
public sealed class AzureKeyVaultIncidentPiiProtector(IPiiEnvelopeProtector envelope) : IIncidentPiiProtector
{
    public const string DescriptionPurpose = "incidents.description";

    /// <summary>INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26.</summary>
    public const string ResolutionReasonPurpose = "incidents.resolution_reason";

    public static string Purpose(IncidentPiiField field) => field switch
    {
        IncidentPiiField.Description => DescriptionPurpose,
        IncidentPiiField.ResolutionReason => ResolutionReasonPurpose,
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    public async Task<ProtectedIncidentValue> ProtectAsync(
        IncidentPiiBinding binding,
        IncidentPiiField field,
        string plaintext,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(plaintext);
        var purpose = Purpose(field);
        PiiProtectedBatch batch;
        try
        {
            batch = await envelope.ProtectAsync(
                    new PiiBinding(binding.OwnerOrganizationId, binding.IncidentId),
                    [new PiiPlaintext(purpose, plaintext)],
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new IncidentPiiProtectionUnavailableException(exception);
        }

        return batch.Ciphertexts is [{ Length: > 0 } ciphertext] && !string.IsNullOrWhiteSpace(batch.KeyVersion)
            ? new ProtectedIncidentValue(ciphertext, batch.KeyVersion)
            : throw new IncidentPiiProtectionUnavailableException();
    }
}
