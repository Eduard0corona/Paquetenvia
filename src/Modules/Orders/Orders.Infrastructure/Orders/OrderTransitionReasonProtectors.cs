using System.Security.Cryptography;
using System.Text;
using Orders.Application.Orders;
using Paqueteria.Infrastructure.Security.Pii;

namespace Orders.Infrastructure.Orders;

/// <summary>
/// ORDER-TRANSITION-REASON-ERASABLE-2026-12-26: the default. Nothing protects a typed reason, so nothing may be
/// persisted: a status change by a user who is not a DRIVER answers 503 and writes no order change, event, outbox,
/// audit or idempotency row. A DRIVER's code and the automatic close never reach a protector, so they keep working.
/// </summary>
public sealed class DisabledOrderTransitionReasonProtector : IOrderTransitionReasonProtector
{
    public Task<ProtectedOrderTransitionReason> ProtectAsync(
        OrderTransitionReasonBinding binding,
        string reason,
        CancellationToken cancellationToken) =>
        Task.FromException<ProtectedOrderTransitionReason>(new OrderTransitionReasonProtectionUnavailableException());
}

/// <summary>
/// The deterministic synthetic protector, following the GEO-001 and INC-001 precedent: a one-way transform of the
/// binding, the key version and the reason, never reversible to the reason it replaces. It is DEV_SYNTHETIC_ONLY and
/// the module refuses to select it outside Development, Testing and authorized DevSynthetic. Its key version is the
/// synthetic <c>Orders:PiiKeyVersion</c> label chosen by the server deployment.
/// </summary>
public sealed class DeterministicMockOrderTransitionReasonProtector(
    string keyVersion = DeterministicMockOrderTransitionReasonProtector.DefaultKeyVersion)
    : IOrderTransitionReasonProtector
{
    public const string DefaultKeyVersion = "ord002-v1";

    public string KeyVersion { get; } = keyVersion;

    public static byte[] Protect(OrderTransitionReasonBinding binding, string reason, string keyVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyVersion);
        return SHA256.HashData(Encoding.UTF8.GetBytes(
            $"ORD-002-MOCK-TRANSITION-REASON\0{keyVersion}\0{binding.OwnerOrganizationId:D}\0{binding.OrderEventId:D}\0{reason}"));
    }

    public Task<ProtectedOrderTransitionReason> ProtectAsync(
        OrderTransitionReasonBinding binding,
        string reason,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ProtectedOrderTransitionReason(
            binding,
            Protect(binding, reason, KeyVersion),
            KeyVersion));
    }
}

/// <summary>
/// ADP-001-PII-KEYVAULT-ENVELOPE: the production protector. The reason is sealed with its own AES-256-GCM data key
/// wrapped by the Key Vault key, under purpose <c>orders.transition_reason</c> and bound to the owner organization and
/// the event id; Key Vault supplies the version and <c>Orders:PiiKeyVersion</c> is ignored. Any failure becomes
/// <see cref="OrderTransitionReasonProtectionUnavailableException"/> (503, nothing written).
/// </summary>
public sealed class AzureKeyVaultOrderTransitionReasonProtector(IPiiEnvelopeProtector envelope)
    : IOrderTransitionReasonProtector
{
    /// <summary>ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 (X25).</summary>
    public const string Purpose = "orders.transition_reason";

    public async Task<ProtectedOrderTransitionReason> ProtectAsync(
        OrderTransitionReasonBinding binding,
        string reason,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        cancellationToken.ThrowIfCancellationRequested();
        PiiProtectedBatch batch;
        try
        {
            batch = await envelope.ProtectAsync(
                    new PiiBinding(binding.OwnerOrganizationId, binding.OrderEventId),
                    [new PiiPlaintext(Purpose, reason)],
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new OrderTransitionReasonProtectionUnavailableException(exception);
        }

        return batch.Ciphertexts is [{ Length: > 0 } ciphertext] && !string.IsNullOrWhiteSpace(batch.KeyVersion)
            ? new ProtectedOrderTransitionReason(binding, ciphertext, batch.KeyVersion)
            : throw new OrderTransitionReasonProtectionUnavailableException();
    }
}
