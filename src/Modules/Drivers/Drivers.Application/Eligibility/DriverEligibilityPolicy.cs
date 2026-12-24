namespace Drivers.Application.Eligibility;

/// <summary>
/// The latest row of one document type. DRV-DOC-001-IN-PERSON-2026-11-02: <see cref="EvidenceKind"/> is the stored
/// <c>evidence_kind</c> - <c>FILE</c> rows carry <see cref="ObjectKey"/> and <see cref="Sha256"/>, <c>IN_PERSON</c> rows
/// carry neither (a dispatcher saw the original; no file, key or hash exists).
/// </summary>
public sealed record DriverDocumentSnapshot(
    string DocumentType,
    string Status,
    string EvidenceKind,
    string? ObjectKey,
    byte[]? Sha256,
    DateTimeOffset? ExpiresAt);

/// <summary>The stored <c>evidence_kind</c> values (AI-06 <c>driver_documents_evidence_kind_check</c>).</summary>
public static class DriverDocumentEvidenceKinds
{
    public const string File = "FILE";
    public const string InPerson = "IN_PERSON";
}

/// <summary>
/// What the policy reads about one driver. <see cref="OrganizationType"/> is the stored <c>organization_type</c> of the
/// driver's organization (<c>PLATFORM</c>, <c>ALLY</c> or <c>BUSINESS</c>), read from the same row as
/// <see cref="PolicyVersion"/>; DRV-DOC-PILOT-OWN-DRIVERS-2026-12-24 waives the document checks only for an OWN driver
/// of a <c>BUSINESS</c> organization, and only while the waiver is on.
/// </summary>
public sealed record DriverEligibilitySnapshot(
    Guid DriverId,
    Guid OrganizationId,
    Guid UserId,
    Guid HomeCityId,
    string DriverType,
    string VehicleType,
    string ProfileStatus,
    string? UserStatus,
    bool HasActiveDriverMembership,
    bool? ServiceAreaEligible,
    IReadOnlyDictionary<string, DriverDocumentSnapshot> LatestDocuments,
    string PolicyVersion,
    string OrganizationType);

/// <summary>The stored <c>organization_type</c> values (AI-06 <c>organizations.organizations</c>).</summary>
public static class DriverOrganizationTypes
{
    public const string Platform = "PLATFORM";
    public const string Ally = "ALLY";
    public const string Business = "BUSINESS";
}

public sealed record VehicleCapacityLimits(
    int MaximumPackageCount,
    long MaximumTotalWeightGrams,
    long MaximumSinglePackageWeightGrams,
    int MaximumLengthMillimeters,
    int MaximumWidthMillimeters,
    int MaximumHeightMillimeters,
    bool RequireDimensions);

/// <summary>
/// The shared eligibility rules (documents and vehicle capacity). Their version is not part of the rules:
/// POLICY-VERSIONS-PER-ORG-2026-10-02 makes it per organization, so it arrives with the driver snapshot
/// (<see cref="DriverEligibilitySnapshot.PolicyVersion"/>, the version of the driver's organization).
/// <see cref="WaiveDocumentsForBusinessOwnDrivers"/> is <c>Drivers:Eligibility:WaiveDocumentsForBusinessOwnDrivers</c>
/// (DRV-DOC-PILOT-OWN-DRIVERS-2026-12-24), off by default: while on, an OWN driver of a <c>BUSINESS</c> organization is
/// evaluated without the document checks; the required document lists stay configured and still apply to everyone else.
/// </summary>
public sealed record DriverEligibilityPolicyConfiguration(
    IReadOnlyDictionary<string, IReadOnlyList<string>> RequiredDocumentTypesByVehicleType,
    IReadOnlySet<string> NonExpiringDocumentTypes,
    IReadOnlyDictionary<string, VehicleCapacityLimits> VehicleCapacity,
    bool WaiveDocumentsForBusinessOwnDrivers = false);

public static class DriverEligibilityPolicy
{
    /// <summary>The code of each place of the sorted sides: largest, middle and smallest.</summary>
    private static readonly string[] SideCodes =
    [
        DriverEligibilityRejectionCodes.PackageLengthExceeded,
        DriverEligibilityRejectionCodes.PackageWidthExceeded,
        DriverEligibilityRejectionCodes.PackageHeightExceeded,
    ];

    public static DriverEligibilityResult Evaluate(
        EvaluateOwnDriverEligibilityCommand command,
        DriverEligibilitySnapshot? snapshot,
        DriverEligibilityPolicyConfiguration policy)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Evaluate(
            command.OrganizationId,
            command.DriverId,
            command.CityId,
            command.ServiceAreaId,
            command.Capacity,
            command.EvaluatedAt,
            "OWN",
            DriverEligibilityRejectionCodes.DriverTypeNotOwn,
            waiverApplies: true,
            snapshot,
            policy);
    }

    /// <summary>
    /// EXT-001: an EXTERNAL driver always needs its documents. DRV-DOC-PILOT-OWN-DRIVERS-2026-12-24 is never applied on
    /// this path, whatever the setting and whatever the driver's organization.
    /// </summary>
    public static DriverEligibilityResult EvaluateExternal(
        EvaluateExternalDriverEligibilityCommand command,
        DriverEligibilitySnapshot? snapshot,
        DriverEligibilityPolicyConfiguration policy)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Evaluate(
            command.OrganizationId,
            command.DriverId,
            command.CityId,
            command.ServiceAreaId,
            command.Capacity,
            command.EvaluatedAt,
            "EXTERNAL",
            DriverEligibilityRejectionCodes.DriverTypeNotExternal,
            waiverApplies: false,
            snapshot,
            policy);
    }

    /// <summary>
    /// DRV-DOC-PILOT-OWN-DRIVERS-2026-12-24: in the own-driver pilot the platform neither requires nor records driver
    /// documents, and each business answers for its own driver. The waiver covers exactly an OWN driver (the stored
    /// <c>driver_type</c>) of a <c>BUSINESS</c> organization (the stored <c>organization_type</c> of the driver's own
    /// organization), evaluated on the OWN path while the setting is on. A driver of the PLATFORM organization or of an
    /// ALLY, an EXTERNAL driver and every EXT-001 evaluation keep the document checks.
    /// </summary>
    private static bool DocumentsWaived(
        DriverEligibilitySnapshot snapshot,
        DriverEligibilityPolicyConfiguration policy,
        bool waiverApplies) =>
        waiverApplies &&
        policy.WaiveDocumentsForBusinessOwnDrivers &&
        string.Equals(snapshot.DriverType, "OWN", StringComparison.Ordinal) &&
        string.Equals(snapshot.OrganizationType, DriverOrganizationTypes.Business, StringComparison.Ordinal);

    private static DriverEligibilityResult Evaluate(
        Guid organizationId,
        Guid driverId,
        Guid cityId,
        Guid? serviceAreaId,
        DriverCapacityRequirement capacity,
        DateTimeOffset evaluatedAt,
        string requiredDriverType,
        string driverTypeRejectionCode,
        bool waiverApplies,
        DriverEligibilitySnapshot? snapshot,
        DriverEligibilityPolicyConfiguration policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        if (snapshot is null)
        {
            return Result(null, null, null, [DriverEligibilityRejectionCodes.DriverUnavailable]);
        }

        // POLICY-VERSIONS-PER-ORG-2026-10-02: the version is the one of the driver's organization. AI-06 makes
        // it NOT NULL with a format CHECK, so a missing or malformed value is a broken read: fail loudly.
        if (!OrganizationPolicyVersionFormat.IsValid(snapshot.PolicyVersion))
        {
            throw new InvalidOperationException(
                "The driver organization's eligibility policy version is missing or malformed.");
        }

        var codes = new List<string>();

        AddWhen(codes, snapshot.OrganizationId != organizationId || snapshot.DriverId != driverId,
            DriverEligibilityRejectionCodes.DriverUnavailable);
        AddWhen(codes, snapshot.DriverType != requiredDriverType, driverTypeRejectionCode);
        AddWhen(codes, snapshot.ProfileStatus != "ACTIVE", DriverEligibilityRejectionCodes.DriverStatusNotActive);
        AddWhen(codes, snapshot.UserStatus != "ACTIVE", DriverEligibilityRejectionCodes.UserNotActive);
        AddWhen(codes, !snapshot.HasActiveDriverMembership,
            DriverEligibilityRejectionCodes.DriverMembershipNotActive);
        AddWhen(codes, snapshot.HomeCityId != cityId, DriverEligibilityRejectionCodes.HomeCityMismatch);

        if (serviceAreaId is { } requiredServiceAreaId)
        {
            AddWhen(codes, requiredServiceAreaId == Guid.Empty, DriverEligibilityRejectionCodes.ServiceAreaRequired);
            AddWhen(codes, requiredServiceAreaId != Guid.Empty && snapshot.ServiceAreaEligible != true,
                DriverEligibilityRejectionCodes.ServiceAreaNotEligible);
        }

        var documentsWaived = DocumentsWaived(snapshot, policy, waiverApplies);
        EvaluateDocuments(evaluatedAt, snapshot, policy, documentsWaived, codes);
        EvaluateCapacity(capacity, snapshot.VehicleType, policy, codes);

        return Result(snapshot.DriverId, snapshot.VehicleType, snapshot.PolicyVersion, codes, documentsWaived);
    }

    private static void EvaluateDocuments(
        DateTimeOffset evaluatedAt,
        DriverEligibilitySnapshot snapshot,
        DriverEligibilityPolicyConfiguration policy,
        bool documentsWaived,
        List<string> codes)
    {
        // A broken clock or a vehicle type without a configured document list stays a policy failure under the waiver:
        // the waiver skips the documents, never a missing configuration.
        if (evaluatedAt == default ||
            !policy.RequiredDocumentTypesByVehicleType.TryGetValue(snapshot.VehicleType, out var requiredTypes))
        {
            Add(codes, DriverEligibilityRejectionCodes.DocumentPolicyUnavailable);
            return;
        }

        // DRV-DOC-PILOT-OWN-DRIVERS-2026-12-24: no missing, status, evidence or expiry check, and no recorded document
        // is read, for a waived driver.
        if (documentsWaived)
        {
            return;
        }

        foreach (var documentType in requiredTypes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (!snapshot.LatestDocuments.TryGetValue(documentType, out var document))
            {
                Add(codes, DriverEligibilityRejectionCodes.RequiredDocumentMissing);
                continue;
            }

            AddWhen(codes, document.Status != "VALID", DriverEligibilityRejectionCodes.DocumentStatusNotValid);
            AddWhen(codes, !HasVerifiableEvidence(document), DriverEligibilityRejectionCodes.DocumentHashInvalid);

            if (policy.NonExpiringDocumentTypes.Contains(documentType))
            {
                continue;
            }

            if (document.ExpiresAt is null)
            {
                Add(codes, DriverEligibilityRejectionCodes.DocumentExpiryMissing);
            }
            else if (document.ExpiresAt <= evaluatedAt)
            {
                Add(codes, DriverEligibilityRejectionCodes.DocumentExpired);
            }
        }
    }

    /// <summary>
    /// DRV-DOC-001-IN-PERSON-2026-11-02 keeps the DSP-001 evidence guarantee per evidence kind: a <c>FILE</c> document
    /// needs a non-blank object key and a SHA-256 of exactly 32 bytes; an <c>IN_PERSON</c> document must have neither
    /// (its evidence is the dispatcher's review, which AI-06 requires on the row). Any other kind, or a mixed shape, is
    /// <c>DOCUMENT_HASH_INVALID</c>: the policy fails closed on evidence it cannot classify.
    /// </summary>
    private static bool HasVerifiableEvidence(DriverDocumentSnapshot document) => document.EvidenceKind switch
    {
        DriverDocumentEvidenceKinds.File =>
            !string.IsNullOrWhiteSpace(document.ObjectKey) && document.Sha256 is { Length: 32 },
        DriverDocumentEvidenceKinds.InPerson => document.ObjectKey is null && document.Sha256 is null,
        _ => false,
    };

    private static void EvaluateCapacity(
        DriverCapacityRequirement requirement,
        string vehicleType,
        DriverEligibilityPolicyConfiguration policy,
        List<string> codes)
    {
        if (!policy.VehicleCapacity.TryGetValue(vehicleType, out var limits))
        {
            Add(codes, DriverEligibilityRejectionCodes.VehicleCapacityPolicyUnavailable);
            return;
        }

        if (!IsValid(requirement))
        {
            Add(codes, DriverEligibilityRejectionCodes.PackageRequirementInvalid);
            return;
        }

        AddWhen(codes, requirement.PackageCount > limits.MaximumPackageCount,
            DriverEligibilityRejectionCodes.PackageCountExceeded);
        AddWhen(codes, requirement.TotalWeightGrams > limits.MaximumTotalWeightGrams,
            DriverEligibilityRejectionCodes.TotalWeightExceeded);
        AddWhen(codes, requirement.MaximumSinglePackageWeightGrams > limits.MaximumSinglePackageWeightGrams,
            DriverEligibilityRejectionCodes.SinglePackageWeightExceeded);
        EvaluateSides(requirement.Packages, limits, codes);
    }

    private static bool IsValid(DriverCapacityRequirement value) =>
        value is not null &&
        value.PackageCount >= 1 &&
        value.TotalWeightGrams > 0 &&
        value.MaximumSinglePackageWeightGrams > 0 &&
        value.MaximumSinglePackageWeightGrams <= value.TotalWeightGrams &&
        value.Packages.Count == value.PackageCount &&
        value.Packages.All(sides =>
            sides is not null &&
            sides.LengthMillimeters is null or > 0 &&
            sides.WidthMillimeters is null or > 0 &&
            sides.HeightMillimeters is null or > 0);

    /// <summary>
    /// DRV-ELIGIBILITY-SORTED-DIMENSIONS-2026-10-20: a package fits when, with its measured sides and the vehicle's
    /// three limits both sorted from largest to smallest, each side is at most the limit in the same place; the order
    /// fits when every package fits. A side that was not measured is not checked, so one measured side is compared
    /// with the largest limit and two with the two largest. A side that does not fit reports the code of its place:
    /// the largest <c>PACKAGE_LENGTH_EXCEEDED</c>, the middle <c>PACKAGE_WIDTH_EXCEEDED</c> and the smallest
    /// <c>PACKAGE_HEIGHT_EXCEEDED</c>. When the vehicle requires dimensions, a side left blank fails with the code of
    /// its field (length, width or height). Codes keep their fixed order and appear once.
    /// </summary>
    private static void EvaluateSides(
        IReadOnlyList<PackageSides> packages,
        VehicleCapacityLimits limits,
        List<string> codes)
    {
        var sortedLimits = SortedDescending(
            limits.MaximumLengthMillimeters,
            limits.MaximumWidthMillimeters,
            limits.MaximumHeightMillimeters);
        var failed = new bool[SideCodes.Length];
        foreach (var package in packages)
        {
            if (limits.RequireDimensions)
            {
                failed[0] |= package.LengthMillimeters is null;
                failed[1] |= package.WidthMillimeters is null;
                failed[2] |= package.HeightMillimeters is null;
            }

            var sortedSides = SortedDescending(
                package.LengthMillimeters,
                package.WidthMillimeters,
                package.HeightMillimeters);
            for (var place = 0; place < sortedSides.Length; place++)
            {
                failed[place] |= sortedSides[place] > sortedLimits[place];
            }
        }

        for (var place = 0; place < SideCodes.Length; place++)
        {
            AddWhen(codes, failed[place], SideCodes[place]);
        }
    }

    /// <summary>The measured values, largest first; the one sort the policy applies to packages and limits.</summary>
    private static int[] SortedDescending(int? first, int? second, int? third)
    {
        var measured = new List<int>(3);
        foreach (var value in new[] { first, second, third })
        {
            if (value is { } side)
            {
                measured.Add(side);
            }
        }

        measured.Sort((left, right) => right.CompareTo(left));
        return [.. measured];
    }

    private static DriverEligibilityResult Result(
        Guid? driverId,
        string? vehicleType,
        string? policyVersion,
        IEnumerable<string> codes,
        bool documentsWaived = false)
    {
        var rejections = codes
            .Distinct(StringComparer.Ordinal)
            .Select(code => new DriverEligibilityRejection(code))
            .ToArray();
        return new DriverEligibilityResult(
            rejections.Length == 0,
            driverId,
            vehicleType,
            policyVersion,
            rejections,
            documentsWaived);
    }

    private static void AddWhen(List<string> codes, bool condition, string code)
    {
        if (condition)
        {
            Add(codes, code);
        }
    }

    private static void Add(List<string> codes, string code) => codes.Add(code);
}
