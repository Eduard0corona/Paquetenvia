using Npgsql;

namespace Paqueteria.ContractTests.PostgreSql.Fixtures;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26: puts a location in the erased state the <c>locations_contacts</c> retention step
/// leaves (every contact value and key version null, the fixed summary and an erasure time), so the read paths can be
/// tested against it without running the step. The point and the zone stay as the test set them.
/// </summary>
internal static class SyntheticLocationErasure
{
    public const string ErasedSummary = "Dirección borrada";

    public const string Sql =
        """
        UPDATE locations.locations
        SET address_ciphertext=NULL,contact_name_ciphertext=NULL,phone_ciphertext=NULL,email_ciphertext=NULL,
            notice_phone_ciphertext=NULL,notice_email_ciphertext=NULL,notice_key_version=NULL,pii_key_version=NULL,
            address_summary='Dirección borrada',pii_erased_at=clock_timestamp()
        WHERE id=@location;
        """;

    public static NpgsqlParameter Location(Guid locationId) => new("location", locationId);
}
