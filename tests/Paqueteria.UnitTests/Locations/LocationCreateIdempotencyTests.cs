using Locations.Application.Locations;
using Locations.Infrastructure.Locations;

namespace Paqueteria.UnitTests.Locations;

/// <summary>
/// CREATE-LOCATION-KEY-REUSE-2026-12-26: the createLocation Idempotency-Key is bound to the SHA-256 of the canonical
/// request. Every request field is part of it; the actor and the request id are not, as in createQuote.
/// </summary>
public sealed class LocationCreateIdempotencyTests
{
    private static readonly CreateLocationCommand Base = new(
        Guid.Parse("55555555-5555-5555-5555-555555555555"),
        Guid.Parse("33333333-3333-3333-3333-333333333333"),
        "synthetic-location-key-0001",
        Guid.Parse("10000000-0000-0000-0000-000000000001"),
        Guid.Parse("20000000-0000-0000-0000-000000000002"),
        Guid.Parse("30000000-0000-0000-0000-000000000003"),
        "Synthetic private address 100",
        "Synthetic summary",
        "Synthetic contact",
        "6673333333",
        24.8,
        -107.4,
        "request-1");

    [Fact]
    public void The_scope_and_lifetime_are_the_recorded_ones()
    {
        Assert.Equal("GEO-001:CREATE_LOCATION", LocationCreateIdempotency.Scope);
        Assert.Equal(TimeSpan.FromHours(24), LocationCreateIdempotency.Lifetime);
        Assert.Equal(201, LocationCreateIdempotency.CreatedStatus);
    }

    [Fact]
    public void The_same_request_always_has_the_same_hash()
    {
        var hash = LocationCreateIdempotency.ComputeRequestHash(Base);

        Assert.Equal(32, hash.Length);
        Assert.Equal(hash, LocationCreateIdempotency.ComputeRequestHash(Base with { }));
    }

    [Fact]
    public void The_actor_the_request_id_and_the_key_are_not_part_of_the_request()
    {
        var hash = LocationCreateIdempotency.ComputeRequestHash(Base);

        Assert.Equal(hash, LocationCreateIdempotency.ComputeRequestHash(Base with
        {
            ActorId = Guid.Parse("66666666-6666-6666-6666-666666666666"),
            RequestId = "request-2",
            IdempotencyKey = "synthetic-key-00000002",
        }));
    }

    public static TheoryData<string> ChangedFields() =>
    [
        "organization", "city", "service_area", "no_service_area", "operating_zone", "no_operating_zone",
        "address_text", "address_summary", "contact_name", "no_contact_name", "phone", "no_phone", "lat", "lng",
    ];

    [Theory]
    [MemberData(nameof(ChangedFields))]
    public void Every_request_field_changes_the_hash(string field)
    {
        var changed = field switch
        {
            "organization" => Base with { OrganizationId = Guid.Parse("44444444-4444-4444-4444-444444444444") },
            "city" => Base with { CityId = Guid.Parse("10000000-0000-0000-0000-000000000009") },
            "service_area" => Base with { ServiceAreaId = Guid.Parse("20000000-0000-0000-0000-000000000009") },
            "no_service_area" => Base with { ServiceAreaId = null },
            "operating_zone" => Base with { OperatingZoneId = Guid.Parse("30000000-0000-0000-0000-000000000009") },
            "no_operating_zone" => Base with { OperatingZoneId = null },
            "address_text" => Base with { AddressText = "Synthetic private address 101" },
            "address_summary" => Base with { AddressSummary = "Synthetic summary 2" },
            "contact_name" => Base with { ContactName = "Synthetic contact 2" },
            "no_contact_name" => Base with { ContactName = null },
            "phone" => Base with { Phone = "6674444444" },
            "no_phone" => Base with { Phone = null },
            "lat" => Base with { Lat = 24.800001 },
            "lng" => Base with { Lng = -107.400001 },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };

        Assert.NotEqual(
            LocationCreateIdempotency.ComputeRequestHash(Base),
            LocationCreateIdempotency.ComputeRequestHash(changed));
    }
}
