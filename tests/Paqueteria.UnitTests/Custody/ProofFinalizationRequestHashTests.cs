using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Custody.Application.ProofUploads;
using Custody.Infrastructure.Proofs;

namespace Paqueteria.UnitTests.Custody;

/// <summary>
/// PROOF-LOCATION-REJECTED-2026-12-26: finalizeProof no longer carries coordinates, but the POD-001 idempotency
/// request hash keeps its bytes. The two empty fields where lat and lng went stay in place, so a request without a
/// location hashes exactly as before and a key reserved before the change still replays.
/// </summary>
public sealed class ProofFinalizationRequestHashTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];

    // Computed on origin/development b6f184fc for this request with lat, lng and recipient_name absent.
    private const string PinnedHash = "155EBFC9995E7706F23FE308E926877D9C03A01CB91701CAA22D95E167CD6F9C";

    [Fact]
    public void A_request_without_location_keeps_the_pinned_hash()
    {
        Assert.Equal(PinnedHash, Convert.ToHexString(PostgreSqlProofFinalizationService.ComputeHash(Command())));
    }

    [Fact]
    public void The_hashed_text_keeps_two_empty_fields_where_lat_and_lng_went()
    {
        var command = Command();
        var text = string.Join(
            '\n',
            "66666666-6666-6666-6666-666666666666",
            "30000000-0000-0000-0000-000000000003",
            "DELIVERY_PHOTO",
            Convert.ToHexString(SHA256.HashData(Png)),
            command.CapturedAt.ToString("O", CultureInfo.InvariantCulture),
            string.Empty,
            string.Empty,
            string.Empty);
        Assert.Equal(
            SHA256.HashData(Encoding.UTF8.GetBytes(text)),
            PostgreSqlProofFinalizationService.ComputeHash(command));
    }

    private static FinalizeProofCommand Command() =>
        new(
            Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaa11"),
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            false,
            "pod001-hash-vector",
            Guid.Parse("66666666-6666-6666-6666-666666666666"),
            Guid.Parse("30000000-0000-0000-0000-000000000003"),
            "DELIVERY_PHOTO",
            SHA256.HashData(Png),
            new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero).AddTicks(1_234_560),
            null,
            "pod001-hash-vector");
}
