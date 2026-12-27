namespace Paqueteria.Application.Privacy.Retention;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 (AI-24 <c>privacy_retention.terms</c>): the terms of section 7 of the privacy notice,
/// constants in the code and never settings, so no configuration can lengthen one.
/// </summary>
public static class PrivacyRetentionTerms
{
    public const string DecisionId = "RETENTION-DELETIONS-2026-12-26";

    /// <summary>Recipient contact data of a location (X4-X7).</summary>
    public const int ContactDays = 90;

    /// <summary>The description of an incident, counted from its <c>resolved_at</c>.</summary>
    public const int IncidentDescriptionDays = 90;

    /// <summary>Proof photos, counted from the photo clock (X12); with <see cref="PhotoSoftDeleteDays"/> and a margin it stays within 12 months.</summary>
    public const int PhotoDays = 330;

    /// <summary>Quarantined objects that were never accepted (X9).</summary>
    public const int QuarantineDays = 7;

    /// <summary>The window of the <c>upcoming_14d</c> count of the dry run.</summary>
    public const int UpcomingDays = 14;

    /// <summary>ADP-001-PHOTO-SOFT-DELETE-30D-2026-10-20: how long the storage keeps a recoverable copy of a deleted photo.</summary>
    public const int PhotoSoftDeleteDays = 30;

    /// <summary>AI-24 <c>photo_term_guard</c>: the margin added to the photo term and the soft delete.</summary>
    public const int PhotoTermMarginDays = 5;
}

/// <summary>The rules an erasure is recorded under (AI-24 <c>privacy_retention.audit</c>).</summary>
public static class PrivacyRetentionRules
{
    public const string ShipmentEnded = "SHIPMENT_ENDED";
    public const string NoActivity = "NO_ACTIVITY";
    public const string UnusedQuote = "UNUSED_QUOTE";
    public const string UnreferencedLocation = "UNREFERENCED_LOCATION";
    public const string IncidentClosed = "INCIDENT_CLOSED";

    public static IReadOnlyList<string> All { get; } = Array.AsReadOnly(new[]
    {
        ShipmentEnded,
        NoActivity,
        UnusedQuote,
        UnreferencedLocation,
        IncidentClosed,
    });
}

/// <summary>The audit actions of the erasures (AI-24 <c>privacy_retention.audit</c>).</summary>
public static class PrivacyRetentionAuditActions
{
    public const string ContactErased = "privacy.retention.contact_erased";
    public const string IncidentDescriptionsErased = "privacy.retention.incident_descriptions_erased";
    public const string PhotosErased = "privacy.retention.photos_erased";

    /// <summary>ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 (AI-08 OPS-006 part H): the step <c>orders_transition_reasons</c>.</summary>
    public const string TransitionReasonsErased = "privacy.retention.transition_reasons_erased";
}

/// <summary>The bounds of one cycle (AI-24 <c>privacy_retention.settings</c>); none of them changes a term.</summary>
public sealed record PrivacyRetentionPolicy
{
    /// <summary>Equal to the bound <c>security.list_retention_organizations</c> enforces on its limit.</summary>
    public const int MaximumOrganizationPageSize = 1_000;
    public const int MaximumBatchSize = 1_000;
    public const int MaximumPhotoBatchSize = 100;
    public const int MaximumBatchesPerOrganization = 100;

    public PrivacyRetentionPolicy(
        int organizationPageSize,
        int batchSize,
        int photoBatchSize,
        int maxBatchesPerOrganization,
        bool dryRun)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(organizationPageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(organizationPageSize, MaximumOrganizationPageSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(batchSize, MaximumBatchSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(photoBatchSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(photoBatchSize, MaximumPhotoBatchSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBatchesPerOrganization, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxBatchesPerOrganization, MaximumBatchesPerOrganization);
        OrganizationPageSize = organizationPageSize;
        BatchSize = batchSize;
        PhotoBatchSize = photoBatchSize;
        MaxBatchesPerOrganization = maxBatchesPerOrganization;
        DryRun = dryRun;
    }

    public int OrganizationPageSize { get; }

    public int BatchSize { get; }

    public int PhotoBatchSize { get; }

    public int MaxBatchesPerOrganization { get; }

    public bool DryRun { get; }
}

/// <summary>
/// One step's work for one organization. <see cref="AsOf"/> is the cycle's single clock reading (UTC); a step compares
/// every term against it and never against the database clock, so the boundaries are the same in every step.
/// </summary>
public sealed record PrivacyRetentionStepRequest
{
    public PrivacyRetentionStepRequest(
        Guid organizationId,
        DateTimeOffset asOf,
        bool dryRun,
        int batchSize,
        int photoBatchSize,
        int maxBatches)
    {
        if (organizationId == Guid.Empty)
        {
            throw new ArgumentException("A non-empty organization identifier is required.", nameof(organizationId));
        }

        if (asOf.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The retention clock must be expressed in UTC.", nameof(asOf));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(batchSize, PrivacyRetentionPolicy.MaximumBatchSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(photoBatchSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(photoBatchSize, PrivacyRetentionPolicy.MaximumPhotoBatchSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBatches, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxBatches, PrivacyRetentionPolicy.MaximumBatchesPerOrganization);
        OrganizationId = organizationId;
        AsOf = asOf;
        DryRun = dryRun;
        BatchSize = batchSize;
        PhotoBatchSize = photoBatchSize;
        MaxBatches = maxBatches;
    }

    public Guid OrganizationId { get; }

    public DateTimeOffset AsOf { get; }

    public bool DryRun { get; }

    public int BatchSize { get; }

    public int PhotoBatchSize { get; }

    public int MaxBatches { get; }
}

/// <summary>
/// Counts of one rule: records due now, records whose term passes within <see cref="PrivacyRetentionTerms.UpcomingDays"/>,
/// records erased and records skipped. Counts only, never an identifier.
/// </summary>
public sealed record PrivacyRetentionCounts(int Due, int Upcoming, int Erased, int Skipped)
{
    public static PrivacyRetentionCounts None { get; } = new(0, 0, 0, 0);

    public PrivacyRetentionCounts Add(PrivacyRetentionCounts other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new(
            checked(Due + other.Due),
            checked(Upcoming + other.Upcoming),
            checked(Erased + other.Erased),
            checked(Skipped + other.Skipped));
    }

    internal bool IsValid => Due >= 0 && Upcoming >= 0 && Erased >= 0 && Skipped >= 0;
}

/// <summary>
/// What one step did for one organization: counts per rule and whether it stopped at
/// <see cref="PrivacyRetentionStepRequest.MaxBatches"/> with work left (the next cycle continues).
/// </summary>
public sealed record PrivacyRetentionStepResult(IReadOnlyDictionary<string, PrivacyRetentionCounts> ByRule, bool Capped)
{
    public static PrivacyRetentionStepResult For(string rule, PrivacyRetentionCounts counts, bool capped) =>
        new(new Dictionary<string, PrivacyRetentionCounts>(StringComparer.Ordinal) { [rule] = counts }, capped);
}

/// <summary>
/// One retention step (AI-24 <c>privacy_retention.steps</c>). It runs for one organization at a time, in that
/// organization's own Worker tenant transactions, writes only its own module schema and <c>platform.audit_logs</c>, and
/// changes nothing when <see cref="PrivacyRetentionStepRequest.DryRun"/> is set.
/// </summary>
public interface IPrivacyRetentionStep
{
    /// <summary>The AI-24 step key, for example <c>incidents_descriptions</c>: lower-case letters and underscores only.</summary>
    string Name { get; }

    /// <summary>The steps run in ascending order within an organization.</summary>
    int Order { get; }

    /// <summary>The rules this step records its counts under (a subset of <see cref="PrivacyRetentionRules.All"/>).</summary>
    IReadOnlyList<string> Rules { get; }

    Task<PrivacyRetentionStepResult> RunAsync(PrivacyRetentionStepRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Port to <c>security.list_retention_organizations(uuid, integer)</c>, the only cross-tenant step: organization
/// identifiers strictly after <paramref name="afterOrganizationId"/> (null starts from the first), ascending, at most
/// <paramref name="limit"/>.
/// </summary>
public interface IPrivacyRetentionOrganizationDiscovery
{
    Task<IReadOnlyList<Guid>> ListAsync(Guid? afterOrganizationId, int limit, CancellationToken cancellationToken);
}

/// <summary>
/// The outcome of one cycle. <see cref="Records"/> sums each step's counts per rule over every organization;
/// <see cref="FailedByStep"/> counts the organization runs of each step that ended in an error (rolled back, retried on a
/// later cycle).
/// </summary>
public sealed record PrivacyRetentionCycleResult(
    int Organizations,
    IReadOnlyDictionary<(string Step, string Rule), PrivacyRetentionCounts> Records,
    IReadOnlyDictionary<string, int> FailedByStep,
    bool Capped,
    IReadOnlyList<string> FailureTypes)
{
    public int Failed => FailedByStep.Values.Sum();

    public int Due => Records.Values.Sum(counts => counts.Due);

    public int Upcoming => Records.Values.Sum(counts => counts.Upcoming);

    public int Erased => Records.Values.Sum(counts => counts.Erased);

    public int Skipped => Records.Values.Sum(counts => counts.Skipped);
}

/// <summary>
/// One RETENTION-DELETIONS-2026-12-26 cycle: it pages through every organization with
/// <see cref="IPrivacyRetentionOrganizationDiscovery"/> and runs each step for each organization, in order. A failing step
/// of one organization is counted and the others continue (AI-24 <c>failure_handling</c>); the job then reports the cycle
/// failed. Every erasure is conditional on the data still being present, so an overlapping run, a restart or a second
/// Worker erases and audits nothing twice.
/// </summary>
public sealed class PrivacyRetentionCycle
{
    private readonly IPrivacyRetentionOrganizationDiscovery _discovery;
    private readonly IReadOnlyList<IPrivacyRetentionStep> _steps;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public PrivacyRetentionCycle(
        IPrivacyRetentionOrganizationDiscovery discovery,
        IEnumerable<IPrivacyRetentionStep> steps,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(timeProvider);
        var ordered = steps.OrderBy(step => step.Order).ThenBy(step => step.Name, StringComparer.Ordinal).ToArray();
        foreach (var step in ordered)
        {
            if (string.IsNullOrEmpty(step.Name) || step.Name.Any(character => character is not (>= 'a' and <= 'z') and not '_') ||
                step.Rules.Count == 0 ||
                step.Rules.Any(rule => !PrivacyRetentionRules.All.Contains(rule, StringComparer.Ordinal)) ||
                step.Rules.Distinct(StringComparer.Ordinal).Count() != step.Rules.Count)
            {
                throw new ArgumentException("PRIVACY_RETENTION_STEP_INVALID", nameof(steps));
            }
        }

        if (ordered.Select(step => step.Name).Distinct(StringComparer.Ordinal).Count() != ordered.Length)
        {
            throw new ArgumentException("PRIVACY_RETENTION_STEP_DUPLICATE", nameof(steps));
        }

        _discovery = discovery;
        _steps = ordered;
        _timeProvider = timeProvider;
    }

    public IReadOnlyList<IPrivacyRetentionStep> Steps => _steps;

    public async Task<PrivacyRetentionCycleResult> RunAsync(PrivacyRetentionPolicy policy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(policy);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await RunExclusiveAsync(policy, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<PrivacyRetentionCycleResult> RunExclusiveAsync(
        PrivacyRetentionPolicy policy,
        CancellationToken cancellationToken)
    {
        var tally = new Tally();
        // One clock reading per cycle: every organization and step compares its terms against the same instant.
        var asOf = _timeProvider.GetUtcNow().ToUniversalTime();
        Guid? after = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var organizations = await _discovery.ListAsync(after, policy.OrganizationPageSize, cancellationToken);
            Validate(organizations, after, policy.OrganizationPageSize);
            foreach (var organization in organizations)
            {
                tally.Organizations++;
                foreach (var step in _steps)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await RunStepAsync(step, organization, asOf, policy, tally, cancellationToken);
                }
            }

            if (organizations.Count < policy.OrganizationPageSize)
            {
                return tally.ToResult();
            }

            after = organizations[^1];
        }
    }

    /// <summary>
    /// The page must be at most <paramref name="limit"/> non-empty identifiers, strictly ascending in PostgreSQL order and
    /// strictly after the cursor; anything else means the discovery function is not the one this job was built for.
    /// </summary>
    private static void Validate(IReadOnlyList<Guid> organizations, Guid? after, int limit)
    {
        if (organizations is null || organizations.Count > limit)
        {
            throw new InvalidOperationException("PRIVACY_RETENTION_DISCOVERY_OUT_OF_RANGE");
        }

        var previous = after;
        foreach (var organization in organizations)
        {
            if (organization == Guid.Empty || (previous is { } last && !IsAscendingInPostgreSqlOrder(last, organization)))
            {
                throw new InvalidOperationException("PRIVACY_RETENTION_DISCOVERY_OUT_OF_RANGE");
            }

            previous = organization;
        }
    }

    /// <summary>
    /// PostgreSQL orders uuid values by their 16 bytes in big-endian order; <see cref="Guid.CompareTo(Guid)"/> does not.
    /// </summary>
    public static bool IsAscendingInPostgreSqlOrder(Guid previous, Guid next)
    {
        Span<byte> left = stackalloc byte[16];
        Span<byte> right = stackalloc byte[16];
        previous.TryWriteBytes(left, bigEndian: true, out _);
        next.TryWriteBytes(right, bigEndian: true, out _);
        return left.SequenceCompareTo(right) < 0;
    }

    private static async Task RunStepAsync(
        IPrivacyRetentionStep step,
        Guid organization,
        DateTimeOffset asOf,
        PrivacyRetentionPolicy policy,
        Tally tally,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await step.RunAsync(
                new PrivacyRetentionStepRequest(
                    organization,
                    asOf,
                    policy.DryRun,
                    policy.BatchSize,
                    policy.PhotoBatchSize,
                    policy.MaxBatchesPerOrganization),
                cancellationToken);
            if (result?.ByRule is null ||
                result.ByRule.Any(pair => !step.Rules.Contains(pair.Key, StringComparer.Ordinal) || pair.Value is null || !pair.Value.IsValid) ||
                (policy.DryRun && (result.ByRule.Values.Any(counts => counts.Erased != 0) || result.Capped)))
            {
                throw new InvalidOperationException("PRIVACY_RETENTION_STEP_RESULT_OUT_OF_RANGE");
            }

            tally.Record(step.Name, result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // The step rolled back what it was doing for this organization; the other organizations and steps go on and
            // the work is retried on a later cycle (AI-24 failure_handling).
            tally.Fail(step.Name, exception);
        }
    }

    private sealed class Tally
    {
        private readonly Dictionary<(string Step, string Rule), PrivacyRetentionCounts> _records = [];
        private readonly Dictionary<string, int> _failed = new(StringComparer.Ordinal);
        private readonly SortedSet<string> _failureTypes = new(StringComparer.Ordinal);
        private bool _capped;

        public int Organizations { get; set; }

        public void Record(string step, PrivacyRetentionStepResult result)
        {
            foreach (var (rule, counts) in result.ByRule)
            {
                var key = (step, rule);
                _records[key] = _records.TryGetValue(key, out var existing) ? existing.Add(counts) : counts;
            }

            _capped |= result.Capped;
        }

        public void Fail(string step, Exception exception)
        {
            _failed[step] = _failed.TryGetValue(step, out var count) ? count + 1 : 1;
            _failureTypes.Add(exception.GetType().Name);
        }

        public PrivacyRetentionCycleResult ToResult() =>
            new(
                Organizations,
                new Dictionary<(string Step, string Rule), PrivacyRetentionCounts>(_records),
                new Dictionary<string, int>(_failed, StringComparer.Ordinal),
                _capped,
                _failureTypes.ToArray());
    }
}

/// <summary>
/// The payload of a retention audit row (AI-24 <c>privacy_retention.audit</c>): the decision, the rule, the term, the
/// clock and the codes of what was erased, plus counts; never a value, a text, an object key or a personal datum.
/// </summary>
/// <remarks>
/// The decision id is written as <c>decision</c> (<c>RETENTION-DELETIONS</c>) and <c>decision_date</c>
/// (<c>2026-12-26</c>): the audit redactor treats a run of eight digits and dashes inside a longer text as a phone number,
/// and a whole ISO date is the one form of it that it keeps. The clock is a whole ISO-8601 UTC timestamp for the same
/// reason.
/// </remarks>
public static class PrivacyRetentionAuditPayload
{
    public const string DecisionName = "RETENTION-DELETIONS";
    public const string DecisionDate = "2026-12-26";

    public static System.Text.Json.JsonElement Create(
        string rule,
        int termDays,
        DateTimeOffset clockAt,
        IReadOnlyList<string> erased,
        IReadOnlyDictionary<string, int> counts)
    {
        if (!PrivacyRetentionRules.All.Contains(rule, StringComparer.Ordinal))
        {
            throw new ArgumentException("PRIVACY_RETENTION_RULE_UNKNOWN", nameof(rule));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(termDays, 1);
        ArgumentNullException.ThrowIfNull(erased);
        ArgumentNullException.ThrowIfNull(counts);
        if (erased.Count == 0 || erased.Any(code => string.IsNullOrEmpty(code) || code.Any(character =>
                character is not (>= 'A' and <= 'Z') and not '_')))
        {
            throw new ArgumentException("PRIVACY_RETENTION_ERASED_CODES_INVALID", nameof(erased));
        }

        if (counts.Any(pair => string.IsNullOrEmpty(pair.Key) || !pair.Key.EndsWith("_count", StringComparison.Ordinal) ||
                pair.Key.Any(character => character is not (>= 'a' and <= 'z') and not '_') || pair.Value < 0))
        {
            throw new ArgumentException("PRIVACY_RETENTION_COUNTS_INVALID", nameof(counts));
        }

        var payload = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["decision"] = DecisionName,
            ["decision_date"] = DecisionDate,
            ["rule"] = rule,
            ["term_days"] = termDays,
            ["clock_at"] = clockAt.UtcDateTime.ToString(
                "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
                System.Globalization.CultureInfo.InvariantCulture),
            ["erased"] = erased.ToArray(),
        };
        foreach (var (key, value) in counts.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            payload[key] = value;
        }

        return System.Text.Json.JsonSerializer.SerializeToElement(payload);
    }
}
