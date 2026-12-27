namespace Orders.Infrastructure;

public enum OrdersProviderKind
{
    Disabled,
    PostgreSql,
}

/// <summary>
/// ORDER-TRANSITION-REASON-ERASABLE-2026-12-26: how the reason of a status change made by a user who is not a DRIVER is
/// protected before it is persisted. There is no permissive default: an unconfigured deployment protects nothing, so
/// such a change answers 503 and writes nothing.
/// </summary>
public enum OrderPiiProtectorKind
{
    Disabled,

    /// <summary>The deterministic synthetic protector; DEV_SYNTHETIC_ONLY outside Development and Testing.</summary>
    Mock,

    /// <summary>ADP-001 production envelope protector backed by Azure Key Vault.</summary>
    AzureKeyVault,
}

public sealed class OrdersOptions
{
    public const string SectionName = "Orders";

    public OrdersProviderKind Provider { get; set; } = OrdersProviderKind.Disabled;
    public int CommandTimeoutSeconds { get; set; } = 30;
    public int PageSize { get; set; } = 50;
    public int IdempotencyLifetimeMinutes { get; set; } = 1_440;
    public int PublicIdCollisionRetryCount { get; set; } = 3;
    public int ClaimWindowHours { get; set; } = 72;
    public int TransitionMetadataMaximumBytes { get; set; } =
        global::Orders.Application.Orders.OrderTransitionInputPolicy.DefaultMaximumMetadataUtf8Bytes;

    /// <summary>ORDER-TRANSITION-REASON-ERASABLE-2026-12-26: the transition reason protector.</summary>
    public OrderPiiProtectorKind PiiProtector { get; set; }

    /// <summary>
    /// The synthetic key version the <c>Mock</c> protector records in
    /// <c>orders.order_transition_reasons.pii_key_version</c>. The <c>AzureKeyVault</c> protector ignores it: Key Vault
    /// supplies the version.
    /// </summary>
    public string PiiKeyVersion { get; set; } = "ord002-v1";
}
