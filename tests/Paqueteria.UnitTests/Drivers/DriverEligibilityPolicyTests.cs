using Drivers.Application.Eligibility;

namespace Paqueteria.UnitTests.Drivers;

public sealed class DriverEligibilityPolicyTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 7, 23, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Fully_compliant_own_driver_is_eligible()
    {
        var result = Evaluate();

        Assert.True(result.IsEligible);
        Assert.Equal(DriverId, result.DriverId);
        Assert.Equal("MOTORCYCLE", result.VehicleType);
        Assert.Equal("dsp-synthetic-v1", result.PolicyVersion);
        Assert.Empty(result.Rejections);
    }

    [Fact]
    public void Invisible_profile_returns_only_uniform_unavailable()
    {
        var result = DriverEligibilityPolicy.Evaluate(Command(), null, Policy());

        Assert.False(result.IsEligible);
        Assert.Null(result.DriverId);
        Assert.Null(result.VehicleType);
        Assert.Equal([DriverEligibilityRejectionCodes.DriverUnavailable], Codes(result));
    }

    [Fact]
    public void Policy_version_is_the_one_of_the_driver_organization_and_absent_for_an_invisible_driver()
    {
        // POLICY-VERSIONS-PER-ORG-2026-10-02: the version travels with the driver snapshot, read from the
        // driver's organization; the shared rules carry none.
        var own = Evaluate(snapshot: Snapshot() with { PolicyVersion = "org-b.2026-11-v2" });
        var rejected = Evaluate(snapshot: Snapshot() with { PolicyVersion = "org-c-v3", ProfileStatus = "SUSPENDED" });
        var invisible = DriverEligibilityPolicy.Evaluate(Command(), null, Policy());

        Assert.Equal("org-b.2026-11-v2", own.PolicyVersion);
        Assert.Equal("org-c-v3", rejected.PolicyVersion);
        Assert.Null(invisible.PolicyVersion);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not safe")]
    [InlineData("piloto-2026-10-v1\n")]
    [InlineData("12345678901234567890123456789012345678901234567890123456789012345")]
    public void Malformed_organization_policy_version_fails_loudly(string version)
    {
        Assert.Throws<InvalidOperationException>(
            () => Evaluate(snapshot: Snapshot() with { PolicyVersion = version }));
    }

    [Fact]
    public void Rejections_follow_the_normative_category_order()
    {
        var snapshot = Snapshot() with
        {
            DriverType = "EXTERNAL",
            ProfileStatus = "SUSPENDED",
            UserStatus = "INACTIVE",
            HasActiveDriverMembership = false,
            HomeCityId = Guid.NewGuid(),
            ServiceAreaEligible = false,
            LatestDocuments = new Dictionary<string, DriverDocumentSnapshot>(),
        };
        var command = Command() with
        {
            ServiceAreaId = Guid.NewGuid(),
            Capacity = new DriverCapacityRequirement(
                3,
                2_001,
                1_500,
                [Sides(400, 300, 200), Sides(1, 1, 1), Sides(1, 1, 1)]),
        };

        var result = Evaluate(command, snapshot);

        Assert.Equal(
        [
            DriverEligibilityRejectionCodes.DriverTypeNotOwn,
            DriverEligibilityRejectionCodes.DriverStatusNotActive,
            DriverEligibilityRejectionCodes.UserNotActive,
            DriverEligibilityRejectionCodes.DriverMembershipNotActive,
            DriverEligibilityRejectionCodes.HomeCityMismatch,
            DriverEligibilityRejectionCodes.ServiceAreaNotEligible,
            DriverEligibilityRejectionCodes.RequiredDocumentMissing,
            DriverEligibilityRejectionCodes.PackageCountExceeded,
            DriverEligibilityRejectionCodes.TotalWeightExceeded,
            DriverEligibilityRejectionCodes.SinglePackageWeightExceeded,
            DriverEligibilityRejectionCodes.PackageLengthExceeded,
            DriverEligibilityRejectionCodes.PackageWidthExceeded,
            DriverEligibilityRejectionCodes.PackageHeightExceeded,
        ], Codes(result));
    }

    [Theory]
    [InlineData("PENDING", 32, 1, DriverEligibilityRejectionCodes.DocumentStatusNotValid)]
    [InlineData("VALID", 31, 1, DriverEligibilityRejectionCodes.DocumentHashInvalid)]
    [InlineData("VALID", 32, 0, DriverEligibilityRejectionCodes.DocumentExpired)]
    [InlineData("VALID", 32, -1, DriverEligibilityRejectionCodes.DocumentExpired)]
    public void Latest_required_document_fails_closed(
        string status,
        int hashLength,
        int expiryMinutes,
        string expected)
    {
        var document = Document(status: status, hashLength: hashLength, expiresAt: Now.AddMinutes(expiryMinutes));
        var snapshot = Snapshot() with
        {
            LatestDocuments = new Dictionary<string, DriverDocumentSnapshot>
            {
                ["IDENTITY"] = document,
            },
        };

        var result = Evaluate(snapshot: snapshot);

        Assert.Contains(expected, Codes(result));
        Assert.False(result.IsEligible);
    }

    [Fact]
    public void Expiry_is_required_unless_document_type_is_explicitly_non_expiring()
    {
        var snapshot = Snapshot() with
        {
            LatestDocuments = new Dictionary<string, DriverDocumentSnapshot>
            {
                ["IDENTITY"] = Document(hasExpiry: false),
            },
        };

        var blocked = Evaluate(snapshot: snapshot);
        var allowed = DriverEligibilityPolicy.Evaluate(
            Command(),
            snapshot,
            Policy(nonExpiring: ["IDENTITY"]));

        Assert.Equal([DriverEligibilityRejectionCodes.DocumentExpiryMissing], Codes(blocked));
        Assert.True(allowed.IsEligible);
    }

    [Fact]
    public void Blank_object_key_and_wrong_hash_emit_only_non_pii_hash_code()
    {
        var snapshot = Snapshot() with
        {
            LatestDocuments = new Dictionary<string, DriverDocumentSnapshot>
            {
                ["IDENTITY"] = Document(objectKey: " ", hashLength: 5),
            },
        };

        var result = Evaluate(snapshot: snapshot);

        Assert.Equal([DriverEligibilityRejectionCodes.DocumentHashInvalid], Codes(result));
        Assert.DoesNotContain(result.Rejections, rejection => rejection.Code.Contains("object", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// DRV-DOC-001-IN-PERSON-2026-11-02: the evidence guarantee is kept per kind. A VALID, unexpired IN_PERSON document
    /// (no key, no hash) counts like a verified file; an IN_PERSON row that carries a key or a hash, a FILE row without
    /// them and an unknown kind are DOCUMENT_HASH_INVALID; status and expiry keep their own codes.
    /// </summary>
    [Fact]
    public void In_person_evidence_is_verified_by_kind_and_fails_closed_on_any_mixed_shape()
    {
        Assert.True(Evaluate(snapshot: WithIdentity(InPerson())).IsEligible);

        foreach (var mixed in new[]
                 {
                     InPerson() with { ObjectKey = "synthetic/identity" },
                     InPerson() with { Sha256 = new byte[32] },
                     Document() with { ObjectKey = null },
                     Document() with { Sha256 = null },
                     Document() with { EvidenceKind = "PHOTO" },
                     InPerson() with { EvidenceKind = "in_person" },
                 })
        {
            Assert.Equal([DriverEligibilityRejectionCodes.DocumentHashInvalid], Codes(Evaluate(snapshot: WithIdentity(mixed))));
        }

        foreach (var status in new[] { "PENDING", "REJECTED", "REVOKED", "EXPIRED" })
        {
            Assert.Equal(
                [DriverEligibilityRejectionCodes.DocumentStatusNotValid],
                Codes(Evaluate(snapshot: WithIdentity(InPerson(status: status)))));
        }

        // Y12: an in-person document expires at 00:00 of the day after its printed date; at that instant it blocks.
        Assert.Equal(
            [DriverEligibilityRejectionCodes.DocumentExpired],
            Codes(Evaluate(snapshot: WithIdentity(InPerson(expiresAt: Now)))));
        Assert.True(Evaluate(snapshot: WithIdentity(InPerson(expiresAt: Now.AddTicks(10)))).IsEligible);
    }

    private static DriverEligibilitySnapshot WithIdentity(DriverDocumentSnapshot document) => Snapshot() with
    {
        LatestDocuments = new Dictionary<string, DriverDocumentSnapshot> { ["IDENTITY"] = document },
    };

    [Theory]
    [MemberData(nameof(CapacityCases))]
    public void Capacity_limits_are_evaluated_independently(
        DriverCapacityRequirement requirement,
        string expected)
    {
        var result = Evaluate(Command() with { Capacity = requirement });

        Assert.Contains(expected, Codes(result));
    }

    public static TheoryData<DriverCapacityRequirement, string> CapacityCases => new()
    {
        {
            new(3, 1_000, 700, [Sides(100, 100, 100), Sides(100, 100, 100), Sides(100, 100, 100)]),
            DriverEligibilityRejectionCodes.PackageCountExceeded
        },
        { new(1, 2_001, 700, [Sides(100, 100, 100)]), DriverEligibilityRejectionCodes.TotalWeightExceeded },
        { new(1, 1_001, 1_001, [Sides(100, 100, 100)]), DriverEligibilityRejectionCodes.SinglePackageWeightExceeded },
        // The limits are 300 x 200 x 150: each sorted side is compared with the limit in the same place.
        { new(1, 500, 500, [Sides(301, 100, 100)]), DriverEligibilityRejectionCodes.PackageLengthExceeded },
        { new(1, 500, 500, [Sides(300, 201, 100)]), DriverEligibilityRejectionCodes.PackageWidthExceeded },
        { new(1, 500, 500, [Sides(300, 200, 151)]), DriverEligibilityRejectionCodes.PackageHeightExceeded },
    };

    [Fact]
    public void Missing_required_dimensions_use_the_corresponding_dimension_codes()
    {
        var result = Evaluate(Command() with
        {
            Capacity = new DriverCapacityRequirement(1, 500, 500, [Sides(null, null, null)]),
        });

        Assert.Equal(
        [
            DriverEligibilityRejectionCodes.PackageLengthExceeded,
            DriverEligibilityRejectionCodes.PackageWidthExceeded,
            DriverEligibilityRejectionCodes.PackageHeightExceeded,
        ], Codes(result));
    }

    [Theory]
    [MemberData(nameof(InvalidCapacityCases))]
    public void Invalid_package_requirements_fail_before_limit_comparisons(DriverCapacityRequirement requirement)
    {
        var result = Evaluate(Command() with { Capacity = requirement });

        Assert.Equal([DriverEligibilityRejectionCodes.PackageRequirementInvalid], Codes(result));
    }

    public static TheoryData<DriverCapacityRequirement> InvalidCapacityCases => new()
    {
        new(0, 500, 500, []),
        new(1, 0, 1, [Sides(100, 100, 100)]),
        new(1, 500, 501, [Sides(100, 100, 100)]),
        new(1, 500, 500, [Sides(0, 100, 100)]),
        new(1, 500, 500, [Sides(100, -1, 100)]),
        new(1, 500, 500, [Sides(100, 100, int.MinValue)]),
        // The sides travel per package: a list that does not match the package count is not a requirement.
        new(1, 500, 500, []),
        new(2, 500, 250, [Sides(100, 100, 100)]),
        new(1, 500, 500, [Sides(100, 100, 100), Sides(100, 100, 100)]),
        new(1, 500, 500, [null!]),
        new(1, 500, 500, null!),
    };

    [Fact]
    public void Missing_policy_and_default_evaluation_time_fail_closed()
    {
        var emptyPolicy = Policy() with
        {
            RequiredDocumentTypesByVehicleType =
                new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal),
            VehicleCapacity =
                new Dictionary<string, VehicleCapacityLimits>(StringComparer.Ordinal),
        };
        var result = DriverEligibilityPolicy.Evaluate(
            Command() with { EvaluatedAt = default },
            Snapshot(),
            emptyPolicy);

        Assert.Equal(
        [
            DriverEligibilityRejectionCodes.DocumentPolicyUnavailable,
            DriverEligibilityRejectionCodes.VehicleCapacityPolicyUnavailable,
        ], Codes(result));
    }

    [Fact]
    public void Null_service_area_is_allowed_and_does_not_require_area_evaluation()
    {
        var result = Evaluate(Command() with { ServiceAreaId = null }, Snapshot() with { ServiceAreaEligible = null });

        Assert.True(result.IsEligible);
    }

    [Fact]
    public void External_policy_reuses_documents_capacity_and_service_area_rules()
    {
        var own = Command();
        var command = new EvaluateExternalDriverEligibilityCommand(
            own.ActorId,
            own.OrganizationId,
            own.DriverId,
            own.CityId,
            own.ServiceAreaId,
            own.Capacity,
            own.EvaluatedAt);

        var result = DriverEligibilityPolicy.EvaluateExternal(
            command,
            Snapshot() with { DriverType = "EXTERNAL" },
            Policy());

        Assert.True(result.IsEligible);
        Assert.Empty(result.Rejections);
    }

    [Fact]
    public void External_policy_rejects_an_own_driver_without_weakening_other_guards()
    {
        var own = Command();
        var result = DriverEligibilityPolicy.EvaluateExternal(
            new EvaluateExternalDriverEligibilityCommand(
                own.ActorId,
                own.OrganizationId,
                own.DriverId,
                own.CityId,
                own.ServiceAreaId,
                own.Capacity,
                own.EvaluatedAt),
            Snapshot(),
            Policy());

        Assert.Equal([DriverEligibilityRejectionCodes.DriverTypeNotExternal], Codes(result));
    }

    /// <summary>
    /// DRV-DOC-PILOT-OWN-DRIVERS-2026-12-24 (U1): with the waiver on, an OWN driver of a BUSINESS organization is
    /// eligible without any document, and no recorded document is read (a revoked, unhashed or expired one changes
    /// nothing); the result says the documents were waived.
    /// </summary>
    [Fact]
    public void Waiver_lets_an_own_driver_of_a_business_be_eligible_without_documents()
    {
        var waived = Policy() with { WaiveDocumentsForBusinessOwnDrivers = true };
        var noDocuments = Snapshot() with { LatestDocuments = new Dictionary<string, DriverDocumentSnapshot>() };

        var result = DriverEligibilityPolicy.Evaluate(Command(), noDocuments, waived);

        Assert.True(result.IsEligible);
        Assert.True(result.DocumentsWaived);
        Assert.Empty(result.Rejections);
        Assert.Equal("dsp-synthetic-v1", result.PolicyVersion);

        foreach (var recorded in new[]
                 {
                     Document(status: "REVOKED"),
                     Document(hashLength: 5),
                     Document(expiresAt: Now.AddDays(-1)),
                     Document(hasExpiry: false),
                     InPerson(status: "REJECTED"),
                 })
        {
            var outcome = DriverEligibilityPolicy.Evaluate(Command(), WithIdentity(recorded), waived);
            Assert.True(outcome.IsEligible);
            Assert.True(outcome.DocumentsWaived);
        }
    }

    /// <summary>
    /// The waiver covers the document checks only: status, user, membership, city, service area, capacity and the
    /// policy version keep failing closed exactly as without it.
    /// </summary>
    [Fact]
    public void Waiver_keeps_every_other_check()
    {
        var waived = Policy() with { WaiveDocumentsForBusinessOwnDrivers = true };
        var snapshot = Snapshot() with
        {
            ProfileStatus = "SUSPENDED",
            UserStatus = "INACTIVE",
            HasActiveDriverMembership = false,
            HomeCityId = Guid.NewGuid(),
            ServiceAreaEligible = false,
            LatestDocuments = new Dictionary<string, DriverDocumentSnapshot>(),
        };
        var command = Command() with
        {
            ServiceAreaId = Guid.NewGuid(),
            Capacity = new DriverCapacityRequirement(3, 2_001, 1_500, [Sides(400, 300, 200), Sides(1, 1, 1), Sides(1, 1, 1)]),
        };

        var result = DriverEligibilityPolicy.Evaluate(command, snapshot, waived);

        Assert.True(result.DocumentsWaived);
        Assert.Equal(
        [
            DriverEligibilityRejectionCodes.DriverStatusNotActive,
            DriverEligibilityRejectionCodes.UserNotActive,
            DriverEligibilityRejectionCodes.DriverMembershipNotActive,
            DriverEligibilityRejectionCodes.HomeCityMismatch,
            DriverEligibilityRejectionCodes.ServiceAreaNotEligible,
            DriverEligibilityRejectionCodes.PackageCountExceeded,
            DriverEligibilityRejectionCodes.TotalWeightExceeded,
            DriverEligibilityRejectionCodes.SinglePackageWeightExceeded,
            DriverEligibilityRejectionCodes.PackageLengthExceeded,
            DriverEligibilityRejectionCodes.PackageWidthExceeded,
            DriverEligibilityRejectionCodes.PackageHeightExceeded,
        ], Codes(result));
        Assert.Throws<InvalidOperationException>(() => DriverEligibilityPolicy.Evaluate(
            Command(),
            Snapshot() with { PolicyVersion = "not safe" },
            waived));
    }

    /// <summary>
    /// The configured document lists stay required under the waiver: a vehicle type without a list, or a default
    /// evaluation time, is still DOCUMENT_POLICY_UNAVAILABLE.
    /// </summary>
    [Fact]
    public void Waiver_does_not_hide_a_missing_document_policy()
    {
        var waived = Policy() with
        {
            WaiveDocumentsForBusinessOwnDrivers = true,
            RequiredDocumentTypesByVehicleType = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal),
        };

        var missingList = DriverEligibilityPolicy.Evaluate(Command(), Snapshot(), waived);
        var defaultTime = DriverEligibilityPolicy.Evaluate(
            Command() with { EvaluatedAt = default },
            Snapshot(),
            Policy() with { WaiveDocumentsForBusinessOwnDrivers = true });

        Assert.Equal([DriverEligibilityRejectionCodes.DocumentPolicyUnavailable], Codes(missingList));
        Assert.Equal([DriverEligibilityRejectionCodes.DocumentPolicyUnavailable], Codes(defaultTime));
    }

    /// <summary>
    /// A driver of the PLATFORM organization or of an ALLY, an unknown organization type and an EXTERNAL driver keep
    /// the document checks with the waiver on; the result never says waived for them.
    /// </summary>
    [Theory]
    [InlineData("PLATFORM")]
    [InlineData("ALLY")]
    [InlineData("business")]
    [InlineData("")]
    public void Waiver_does_not_apply_outside_business_organizations(string organizationType)
    {
        var waived = Policy() with { WaiveDocumentsForBusinessOwnDrivers = true };
        var snapshot = Snapshot() with
        {
            OrganizationType = organizationType,
            LatestDocuments = new Dictionary<string, DriverDocumentSnapshot>(),
        };

        var result = DriverEligibilityPolicy.Evaluate(Command(), snapshot, waived);

        Assert.False(result.IsEligible);
        Assert.False(result.DocumentsWaived);
        Assert.Equal([DriverEligibilityRejectionCodes.RequiredDocumentMissing], Codes(result));
    }

    [Fact]
    public void Waiver_never_applies_to_an_external_driver_or_the_external_path()
    {
        var waived = Policy() with { WaiveDocumentsForBusinessOwnDrivers = true };
        var own = Command();
        var external = new EvaluateExternalDriverEligibilityCommand(
            own.ActorId,
            own.OrganizationId,
            own.DriverId,
            own.CityId,
            own.ServiceAreaId,
            own.Capacity,
            own.EvaluatedAt);
        var noDocuments = new Dictionary<string, DriverDocumentSnapshot>();

        var externalDriver = DriverEligibilityPolicy.EvaluateExternal(
            external,
            Snapshot() with { DriverType = "EXTERNAL", LatestDocuments = noDocuments },
            waived);
        var externalOnOwnPath = DriverEligibilityPolicy.Evaluate(
            own,
            Snapshot() with { DriverType = "EXTERNAL", LatestDocuments = noDocuments },
            waived);

        Assert.False(externalDriver.DocumentsWaived);
        Assert.Equal([DriverEligibilityRejectionCodes.RequiredDocumentMissing], Codes(externalDriver));
        Assert.False(externalOnOwnPath.DocumentsWaived);
        Assert.Equal(
            [DriverEligibilityRejectionCodes.DriverTypeNotOwn, DriverEligibilityRejectionCodes.RequiredDocumentMissing],
            Codes(externalOnOwnPath));
    }

    /// <summary>The waiver is off by default: the same business OWN driver without documents is refused.</summary>
    [Fact]
    public void Without_the_waiver_an_own_driver_of_a_business_still_needs_documents()
    {
        Assert.False(Policy().WaiveDocumentsForBusinessOwnDrivers);

        var result = Evaluate(snapshot: Snapshot() with
        {
            LatestDocuments = new Dictionary<string, DriverDocumentSnapshot>(),
        });

        Assert.False(result.IsEligible);
        Assert.False(result.DocumentsWaived);
        Assert.Equal([DriverEligibilityRejectionCodes.RequiredDocumentMissing], Codes(result));
        Assert.False(Evaluate().DocumentsWaived);
    }

    private static readonly Guid DriverId = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid UserId = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid OrganizationId = Guid.Parse("10000000-0000-0000-0000-000000000003");
    private static readonly Guid CityId = Guid.Parse("10000000-0000-0000-0000-000000000004");

    private static DriverEligibilityResult Evaluate(
        EvaluateOwnDriverEligibilityCommand? command = null,
        DriverEligibilitySnapshot? snapshot = null) =>
        DriverEligibilityPolicy.Evaluate(command ?? Command(), snapshot ?? Snapshot(), Policy());

    private static EvaluateOwnDriverEligibilityCommand Command() => new(
        UserId,
        OrganizationId,
        DriverId,
        CityId,
        null,
        new DriverCapacityRequirement(1, 500, 500, [Sides(100, 100, 100)]),
        Now);

    private static PackageSides Sides(int? length, int? width, int? height) => new(length, width, height);

    private static DriverEligibilitySnapshot Snapshot() => new(
        DriverId,
        OrganizationId,
        UserId,
        CityId,
        "OWN",
        "MOTORCYCLE",
        "ACTIVE",
        "ACTIVE",
        true,
        null,
        new Dictionary<string, DriverDocumentSnapshot>(StringComparer.Ordinal)
        {
            ["IDENTITY"] = Document(),
        },
        "dsp-synthetic-v1",
        "BUSINESS");

    private static DriverDocumentSnapshot Document(
        string status = "VALID",
        string objectKey = "synthetic/identity",
        int hashLength = 32,
        DateTimeOffset? expiresAt = null,
        bool hasExpiry = true) =>
        new("IDENTITY", status, DriverDocumentEvidenceKinds.File, objectKey, new byte[hashLength],
            hasExpiry ? expiresAt ?? Now.AddDays(1) : null);

    /// <summary>DRV-DOC-001-IN-PERSON-2026-11-02: an in-person document has no key and no hash.</summary>
    private static DriverDocumentSnapshot InPerson(string status = "VALID", DateTimeOffset? expiresAt = null) =>
        new("IDENTITY", status, DriverDocumentEvidenceKinds.InPerson, null, null, expiresAt ?? Now.AddDays(1));

    private static DriverEligibilityPolicyConfiguration Policy(string[]? nonExpiring = null) => new(
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["MOTORCYCLE"] = ["IDENTITY"],
        },
        (nonExpiring ?? []).ToHashSet(StringComparer.Ordinal),
        new Dictionary<string, VehicleCapacityLimits>(StringComparer.Ordinal)
        {
            ["MOTORCYCLE"] = new(2, 2_000, 1_000, 300, 200, 150, true),
        });

    private static string[] Codes(DriverEligibilityResult result) =>
        result.Rejections.Select(rejection => rejection.Code).ToArray();
}
