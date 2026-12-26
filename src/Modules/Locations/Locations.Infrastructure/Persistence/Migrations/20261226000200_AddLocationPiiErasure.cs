using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Locations.Infrastructure.Persistence.Migrations;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 (project owner: X3 to X15; AI-08 OPS-006 part C; AI-24
/// <c>privacy_retention.steps.locations_contacts</c>). <c>locations.locations</c> takes the shape of an erasable row:
/// <list type="bullet">
/// <item><c>address_ciphertext</c> and <c>pii_key_version</c> accept null, only on an erased row;</item>
/// <item><c>pii_erased_at</c> (<c>timestamptz</c>, nullable) records when the Worker erased the row's contact data;</item>
/// <item><c>locations_pii_erased_check</c> admits only two states: kept (no erasure time, the address and its key
/// present) or erased (an erasure time and every contact value and key version null);</item>
/// <item><c>locations_owner_unerased_idx</c> (<c>owner_org_id, created_at</c>, only rows not erased) lets the retention
/// step read the rows of one owner that still hold contact data.</item>
/// </list>
/// No row is rewritten: every existing location is a kept row. The table keeps its FORCE RLS tenant policy and its
/// runtime privileges (the Worker already reads and writes it under RLS, AI-18).
/// <para>
/// AI-06 declares the same DDL (<see cref="CanonicalDdl"/>, byte for byte) on fresh installations, after the
/// NTF-RECIPIENT-NOTICES-2026-10-20 columns its check names; this step adopts it there, refusing any other shape, and runs
/// it on installations whose baseline predates the decision.
/// </para>
/// <para>
/// The rollback refuses while any location is erased (FORCE RLS hides rows from the migrator, so the guard is a
/// constraint: validating it reads every row): erased data stay erased and cannot be made required again. Otherwise it
/// drops exactly the index, the check and the column and makes the address and its key version required again. The
/// retention job is rolled back with <c>PrivacyRetention:Enabled=false</c> instead (AI-24 <c>privacy_retention.rollback</c>).
/// </para>
/// </summary>
[DbContext(typeof(LocationsDbContext))]
[Migration(MigrationId)]
public sealed class AddLocationPiiErasure : Migration
{
    public const string MigrationId = "20261226000200_AddLocationPiiErasure";
    public const string DecisionId = "RETENTION-DELETIONS-2026-12-26";
    public const string DowngradeBlockedMessage = "OPS006_LOCATION_ERASURE_DOWNGRADE_BLOCKED_DATA_PRESENT";
    public const string ErasedCheckName = "locations_pii_erased_check";
    public const string UnerasedIndexName = "locations_owner_unerased_idx";

    /// <summary>The three columns the step changes or adds, as <c>name:type:nullable:default</c>, ordered by name.</summary>
    public static IReadOnlyList<string> ContractColumns { get; } = Array.AsReadOnly(new[]
    {
        "address_ciphertext:bytea:YES:",
        "pii_erased_at:timestamp with time zone:YES:",
        "pii_key_version:text:YES:",
    });

    /// <summary>The same columns before the step: the address and its key version required, no erasure time.</summary>
    public static IReadOnlyList<string> PreviousColumns { get; } = Array.AsReadOnly(new[]
    {
        "address_ciphertext:bytea:NO:",
        "pii_key_version:text:NO:",
    });

    /// <summary>The erasure check exactly as <c>pg_get_constraintdef</c> renders it.</summary>
    public const string ErasedCheckDefinition =
        "CHECK ((((pii_erased_at IS NULL) AND (address_ciphertext IS NOT NULL) AND (pii_key_version IS NOT NULL)) OR " +
        "((pii_erased_at IS NOT NULL) AND (address_ciphertext IS NULL) AND (pii_key_version IS NULL) AND " +
        "(contact_name_ciphertext IS NULL) AND (phone_ciphertext IS NULL) AND (email_ciphertext IS NULL) AND " +
        "(notice_phone_ciphertext IS NULL) AND (notice_email_ciphertext IS NULL) AND (notice_key_version IS NULL))))";

    /// <summary>The index exactly as <c>pg_get_indexdef</c> renders it.</summary>
    public const string UnerasedIndexDefinition =
        "CREATE INDEX locations_owner_unerased_idx ON locations.locations USING btree (owner_org_id, created_at) " +
        "WHERE (pii_erased_at IS NULL)";

    /// <summary>The DDL AI-06 carries for fresh installations; the Up runs exactly this text when the step is absent.</summary>
    public const string CanonicalDdl =
        """
        ALTER TABLE locations.locations
          ALTER COLUMN address_ciphertext DROP NOT NULL,
          ALTER COLUMN pii_key_version DROP NOT NULL,
          ADD COLUMN pii_erased_at timestamptz,
          ADD CONSTRAINT locations_pii_erased_check CHECK (
            (pii_erased_at IS NULL AND address_ciphertext IS NOT NULL AND pii_key_version IS NOT NULL)
            OR (pii_erased_at IS NOT NULL AND address_ciphertext IS NULL AND pii_key_version IS NULL
              AND contact_name_ciphertext IS NULL AND phone_ciphertext IS NULL AND email_ciphertext IS NULL
              AND notice_phone_ciphertext IS NULL AND notice_email_ciphertext IS NULL AND notice_key_version IS NULL));
        CREATE INDEX locations_owner_unerased_idx ON locations.locations(owner_org_id,created_at) WHERE pii_erased_at IS NULL;
        """;

    private const string UpTemplate =
        """
        DO $ops006_location_erasure$
        DECLARE
          v_present integer;
        BEGIN
          IF to_regclass('locations.locations') IS NULL THEN
            RAISE EXCEPTION 'OPS-006 requires the canonical AI-06 locations.locations table';
          END IF;

          IF NOT EXISTS (
            SELECT 1 FROM pg_class
            WHERE oid='locations.locations'::regclass AND relrowsecurity AND relforcerowsecurity
          ) THEN
            RAISE EXCEPTION 'OPS-006 requires FORCE ROW LEVEL SECURITY on locations.locations';
          END IF;

          IF (SELECT count(*) FROM information_schema.columns
              WHERE table_schema='locations' AND table_name='locations'
                AND column_name IN ('email_ciphertext','notice_phone_ciphertext','notice_email_ciphertext','notice_key_version')) <> 4
          THEN
            RAISE EXCEPTION 'OPS-006 requires the NTF-002 recipient contact columns of locations.locations';
          END IF;

          SELECT
            (SELECT count(*) FROM information_schema.columns
             WHERE table_schema='locations' AND table_name='locations' AND column_name='pii_erased_at')
            + (SELECT count(*) FROM pg_constraint
               WHERE conrelid='locations.locations'::regclass AND conname='locations_pii_erased_check')
            + (SELECT count(*) FROM pg_class
               WHERE relname='locations_owner_unerased_idx' AND relnamespace='locations'::regnamespace)
          INTO v_present;
          IF v_present = 0 THEN
        {{CanonicalDdl}}
          ELSIF v_present <> 3 THEN
            RAISE EXCEPTION 'locations.locations erasure column, check or index is partially present';
          END IF;
        END
        $ops006_location_erasure$;

        DO $ops006_location_erasure_verify$
        BEGIN
          IF (SELECT array_agg(column_name || ':' || data_type || ':' || is_nullable || ':' || COALESCE(column_default,'')
                ORDER BY column_name)
              FROM information_schema.columns
              WHERE table_schema='locations' AND table_name='locations'
                AND column_name IN ('address_ciphertext','pii_erased_at','pii_key_version'))
             IS DISTINCT FROM ARRAY[{{ContractColumns}}]
          THEN
            RAISE EXCEPTION 'locations.locations erasure columns differ from the OPS-006 contract';
          END IF;

          IF (SELECT array_agg(conname || ':' || pg_get_constraintdef(oid) || ':' || convalidated::text ORDER BY conname)
              FROM pg_constraint
              WHERE conrelid='locations.locations'::regclass AND contype='c' AND conname='locations_pii_erased_check')
             IS DISTINCT FROM ARRAY['locations_pii_erased_check:{{ErasedCheck}}:true']
          THEN
            RAISE EXCEPTION 'locations.locations erasure check differs from the OPS-006 contract';
          END IF;

          IF (SELECT array_agg(pg_get_indexdef(i.indexrelid) || ':' || i.indisvalid::text)
              FROM pg_index i
              JOIN pg_class c ON c.oid=i.indexrelid
              WHERE i.indrelid='locations.locations'::regclass AND c.relname='locations_owner_unerased_idx')
             IS DISTINCT FROM ARRAY['{{UnerasedIndex}}:true']
          THEN
            RAISE EXCEPTION 'locations.locations erasure index differs from the OPS-006 contract';
          END IF;

          IF NOT EXISTS (
            SELECT 1 FROM pg_class
            WHERE oid='locations.locations'::regclass AND relrowsecurity AND relforcerowsecurity
          ) THEN
            RAISE EXCEPTION 'OPS-006 requires FORCE ROW LEVEL SECURITY on locations.locations';
          END IF;
        END
        $ops006_location_erasure_verify$;
        """;

    /// <summary>
    /// Rollback. It refuses while any location is erased: an erased address cannot be made required again, and erased
    /// data are never brought back. On an installation without an erased row it drops exactly what
    /// <see cref="CanonicalDdl"/> added and makes the address and its key version required again.
    /// </summary>
    public const string DownSql =
        """
        DO $ops006_location_erasure_downgrade$
        BEGIN
          ALTER TABLE locations.locations
            ADD CONSTRAINT locations_pii_erasure_downgrade_guard CHECK (pii_erased_at IS NULL);
        EXCEPTION WHEN check_violation THEN
          RAISE EXCEPTION USING
            MESSAGE = 'OPS006_LOCATION_ERASURE_DOWNGRADE_BLOCKED_DATA_PRESENT',
            DETAIL = 'Locations were erased by the RETENTION-DELETIONS-2026-12-26 retention step and stay erased; the job is rolled back with PrivacyRetention:Enabled=false instead.',
            ERRCODE = 'P0001';
        END
        $ops006_location_erasure_downgrade$;

        DROP INDEX locations.locations_owner_unerased_idx;
        ALTER TABLE locations.locations
          DROP CONSTRAINT locations_pii_erasure_downgrade_guard,
          DROP CONSTRAINT locations_pii_erased_check,
          DROP COLUMN pii_erased_at,
          ALTER COLUMN pii_key_version SET NOT NULL,
          ALTER COLUMN address_ciphertext SET NOT NULL;
        """;

    /// <summary>The Up SQL with the canonical DDL and the expected catalog filled in, exactly as the migration runs it.</summary>
    public static string RenderUpSql() => UpTemplate
        .Replace("{{CanonicalDdl}}", CanonicalDdl.TrimEnd('\n'), StringComparison.Ordinal)
        .Replace("{{ContractColumns}}", string.Join(',', ContractColumns.Select(Literal)), StringComparison.Ordinal)
        .Replace("{{ErasedCheck}}", Escape(ErasedCheckDefinition), StringComparison.Ordinal)
        .Replace("{{UnerasedIndex}}", Escape(UnerasedIndexDefinition), StringComparison.Ordinal);

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(RenderUpSql());

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(DownSql);

    private static string Literal(string value) => "'" + Escape(value) + "'";

    private static string Escape(string value) => value.Replace("'", "''", StringComparison.Ordinal);
}
