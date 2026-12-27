using System.Collections.Frozen;
using Orders.Domain;

namespace Orders.Application.Orders;

/// <summary>
/// ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 (X26 and X29; AI-04 <c>order_state_machine.driver_reason_codes</c>): the
/// one fixed reason a DRIVER sends for each of its 14 edges. Any other value, <c>DRIVER_COD_COLLECTED</c> included (the
/// cash collection changes no status), is the coded 409 INVALID_REQUEST, decided after the version, the AI-04 matrix and
/// the role rules and before the guards. The code stays in the event and audit payloads and is never protected, so a
/// DRIVER status change never depends on Key Vault.
/// </summary>
public static class OrderTransitionDriverReasonCodes
{
    public static IReadOnlyDictionary<(OrderStatus Source, OrderStatus Target), string> Codes { get; } =
        new Dictionary<(OrderStatus Source, OrderStatus Target), string>
        {
            [(OrderStatus.Assigned, OrderStatus.AtPickup)] = "DRIVER_CHECK_IN",
            [(OrderStatus.AtPickup, OrderStatus.PickedUp)] = "DRIVER_PICKUP_CONFIRMED",
            [(OrderStatus.AtPickup, OrderStatus.FailedAttempt)] = "DRIVER_PICKUP_FAILED_REPORTED",
            [(OrderStatus.PickedUp, OrderStatus.InTransit)] = "DRIVER_TRANSIT_STARTED",
            [(OrderStatus.PickedUp, OrderStatus.Returning)] = "DRIVER_RETURN_STARTED",
            [(OrderStatus.InTransit, OrderStatus.Delivering)] = "DRIVER_DELIVERY_STARTED",
            [(OrderStatus.InTransit, OrderStatus.FailedAttempt)] = "DRIVER_TRANSIT_FAILED_REPORTED",
            [(OrderStatus.InTransit, OrderStatus.Returning)] = "DRIVER_RETURN_STARTED",
            [(OrderStatus.Delivering, OrderStatus.Delivered)] = "DRIVER_DELIVERY_CONFIRMED",
            [(OrderStatus.Delivering, OrderStatus.FailedAttempt)] = "DRIVER_DELIVERY_FAILED_REPORTED",
            [(OrderStatus.FailedAttempt, OrderStatus.Rescheduled)] = "DRIVER_RESCHEDULE_REPORTED",
            [(OrderStatus.FailedAttempt, OrderStatus.Returning)] = "DRIVER_RETURN_STARTED",
            [(OrderStatus.FailedAttempt, OrderStatus.Delivering)] = "DRIVER_DELIVERY_RETRY_STARTED",
            [(OrderStatus.Returning, OrderStatus.Returned)] = "DRIVER_RETURN_COMPLETED",
        }.ToFrozenDictionary();

    /// <summary>True only when <paramref name="reason"/> is, byte for byte, the code of the edge.</summary>
    public static bool IsExpected(OrderStatus source, OrderStatus target, string? reason) =>
        reason is not null &&
        Codes.TryGetValue((source, target), out var code) &&
        string.Equals(code, reason, StringComparison.Ordinal);
}

/// <summary>
/// ORDER-TRANSITION-REASON-ERASABLE-2026-12-26: what a status change does with its reason, decided from the actor the
/// transaction judged. A DRIVER's code and the automatic close text are fixed texts that stay in the event and audit
/// payloads; the reason any other user types is stored only ADP-001 protected in <c>orders.order_transition_reasons</c>
/// and never in a payload.
/// </summary>
public enum OrderTransitionReasonHandling
{
    /// <summary>A fixed text (a DRIVER code or the automatic close text), kept in the event and audit payloads.</summary>
    FixedText,

    /// <summary>A typed reason, kept only as one protected row bound to the owner organization and the event.</summary>
    Protected,
}

/// <summary>
/// ORDER-TRANSITION-REASON-ERASABLE-2026-12-26: the reason handling of the actor the transaction judged. Only an active
/// DRIVER membership sends a fixed code; the system actor (the automatic close) writes its fixed text; every other
/// caller that reaches this point (DISPATCHER, or PLATFORM_ADMIN with MFA) typed its reason.
/// </summary>
public static class OrderTransitionReasonPolicy
{
    public const string DriverRole = "DRIVER";

    /// <summary>True when the caller must send the fixed code of its edge.</summary>
    public static bool RequiresDriverCode(string? activeRole) =>
        string.Equals(activeRole, DriverRole, StringComparison.Ordinal);

    public static OrderTransitionReasonHandling HandlingFor(bool systemActor, string? activeRole) =>
        systemActor || RequiresDriverCode(activeRole)
            ? OrderTransitionReasonHandling.FixedText
            : OrderTransitionReasonHandling.Protected;
}

/// <summary>
/// The protected row a typed reason belongs to: the order owner organization (the row's <c>owner_org_id</c>) and the id
/// of the ORDER_STATUS_CHANGED event the writing pass inserts. Production protectors authenticate both.
/// </summary>
public readonly record struct OrderTransitionReasonBinding(Guid OwnerOrganizationId, Guid OrderEventId);

/// <summary>
/// A protected reason with the key version the protector selected (ADP-001: the server chooses it, never the client)
/// and the binding it was sealed under. The writing pass inserts it only under exactly that binding.
/// </summary>
public sealed record ProtectedOrderTransitionReason(
    OrderTransitionReasonBinding Binding,
    byte[] Ciphertext,
    string KeyVersion);

/// <summary>
/// Protects the reason of a status change made by a user who is not a DRIVER before it reaches the store. The Orders
/// module owns this abstraction, following the INC-001 precedent, so it borrows no other module's protector. It is
/// never called while a database transaction or lock is held.
/// </summary>
public interface IOrderTransitionReasonProtector
{
    /// <summary>
    /// Returns the ciphertext of <paramref name="reason"/>, stored exactly as sent, under purpose
    /// <c>orders.transition_reason</c>. An implementation that cannot protect it throws
    /// <see cref="OrderTransitionReasonProtectionUnavailableException"/> instead of returning plaintext.
    /// </summary>
    Task<ProtectedOrderTransitionReason> ProtectAsync(
        OrderTransitionReasonBinding binding,
        string reason,
        CancellationToken cancellationToken);
}

public sealed class OrderTransitionReasonProtectionUnavailableException(Exception? innerException = null)
    : Exception("Order transition reason protection is unavailable.", innerException);
