namespace Paqueteria.Infrastructure.Privacy.Retention;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 (AI-24 <c>privacy_retention.clocks</c> and <c>holds</c>): the one SQL text every
/// retention step uses for when an order has ended, its contact clock and its holds, so no step derives them its own way.
/// Each fragment reads the <c>orders.orders</c> row aliased <c>o</c> and, through its own aliases (<c>clock_incident</c>
/// and <c>hold_incident</c>), the incidents of that order; none uses the database clock.
/// </summary>
public static class PrivacyRetentionClockSql
{
    /// <summary>The order has ended: CLAIM_RESOLVED, RETURNED or CANCELLED, or CLOSED once LIF-001 set <c>finalized_at</c>.</summary>
    public const string OrderEnded =
        "(o.status IN ('CLAIM_RESOLVED','RETURNED','CANCELLED') OR (o.status='CLOSED' AND o.finalized_at IS NOT NULL))";

    /// <summary>
    /// The contact clock: the latest of <c>updated_at</c>, <c>finalized_at</c> and the latest <c>created_at</c> or
    /// <c>resolved_at</c> of the order's incidents. For an order that has not ended it is its last activity.
    /// </summary>
    public const string OrderContactClock =
        """
        GREATEST(o.updated_at,o.finalized_at,(
          SELECT max(GREATEST(clock_incident.created_at,clock_incident.resolved_at))
          FROM incidents.incidents clock_incident
          WHERE clock_incident.order_id=o.id))
        """;

    /// <summary>
    /// The photo clock (X12, counted from the delivery): for an ended order, <c>claim_window_ends_at</c> when it is
    /// CLAIM_RESOLVED, so a claim only holds and adds no time, and <c>GREATEST(updated_at, finalized_at)</c> otherwise;
    /// for an order that has not ended, its last activity (<see cref="OrderContactClock"/>). A CLAIM_RESOLVED order
    /// without <c>claim_window_ends_at</c> (ORD-002 never resolves one, since a claim needs that window) falls back to
    /// the ended clock rather than to no clock, so no photo is kept for ever.
    /// </summary>
    public const string OrderPhotoClock =
        $"""
        (CASE
          WHEN o.status='CLAIM_RESOLVED' AND o.claim_window_ends_at IS NOT NULL THEN o.claim_window_ends_at
          WHEN {OrderEnded} THEN GREATEST(o.updated_at,o.finalized_at)
          ELSE {OrderContactClock}
        END)
        """;

    /// <summary>The order is held: it is CLAIM_OPEN or one of its incidents is OPEN or INVESTIGATING.</summary>
    public const string OrderHeld =
        """
        (o.status='CLAIM_OPEN' OR EXISTS (
          SELECT 1 FROM incidents.incidents hold_incident
          WHERE hold_incident.order_id=o.id AND hold_incident.status IN ('OPEN','INVESTIGATING')))
        """;
}
