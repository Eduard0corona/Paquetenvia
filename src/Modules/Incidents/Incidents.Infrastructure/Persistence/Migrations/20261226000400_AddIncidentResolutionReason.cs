using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Incidents.Infrastructure.Persistence.Migrations;

/// <summary>
/// INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26 (project owner, 2026-12-26: "Moverlo a la incidencia"). The reason an
/// operator gives when resolving or rejecting an incident moves out of the append-only audit and onto the incident row,
/// protected like the description and erased with it by the OPS-006 retention step. <c>incidents.incidents</c> gains:
/// <list type="bullet">
/// <item><c>resolution_reason_ciphertext</c> (<c>bytea</c>, nullable): the ADP-001 ciphertext of the reason, under its
/// own purpose;</item>
/// <item><c>resolution_reason_pii_key_version</c> (<c>text</c>, nullable): the key version the protector chose when the
/// incident was closed, which may differ from the description's after a key rotation;</item>
/// <item><c>incidents_resolution_reason_check</c>: both present or both absent, and present only on a RESOLVED or
/// REJECTED incident with <c>resolved_at</c>, a ciphertext of 16 to 4096 bytes and a printable ASCII key version of at
/// most 200 characters.</item>
/// </list>
/// No row is rewritten: an incident closed before the step keeps both values null. The table keeps its FORCE RLS tenant
/// policy and its runtime privileges (the API and the Worker already read and write it under RLS, AI-18).
/// <para>
/// The columns belong to the Incidents lane, not to the frozen AI-06 bundle, whose table definition the INC-001
/// baseline adopts column by column; AI-06 records them in a comment. The Up runs <see cref="CanonicalDdl"/> when none of
/// the three objects exists, accepts them when all three already exist, refuses a partial shape, and then verifies the
/// columns and the check in the catalog.
/// </para>
/// <para>
/// The rollback refuses while any incident holds a reason (FORCE RLS hides rows from the migrator, so the guard is a
/// constraint: validating it reads every row): a stored reason is never dropped by a schema rollback, and erasing it is
/// the retention step's work. Otherwise it drops exactly the check and the two columns.
/// </para>
/// </summary>
[DbContext(typeof(IncidentsDbContext))]
[Migration(MigrationId)]
public sealed class AddIncidentResolutionReason : Migration
{
    public const string MigrationId = "20261226000400_AddIncidentResolutionReason";
    public const string DecisionId = "INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26";
    public const string DowngradeBlockedMessage = "INC_RESOLUTION_REASON_DOWNGRADE_BLOCKED_DATA_PRESENT";
    public const string ReasonCheckName = "incidents_resolution_reason_check";

    /// <summary>The two columns the step adds, as <c>name:type:nullable:default</c>, ordered by name.</summary>
    public static IReadOnlyList<string> ContractColumns { get; } = Array.AsReadOnly(new[]
    {
        "resolution_reason_ciphertext:bytea:YES:",
        "resolution_reason_pii_key_version:text:YES:",
    });

    /// <summary>The check exactly as <c>pg_get_constraintdef</c> renders it.</summary>
    public const string ReasonCheckDefinition =
        "CHECK ((((resolution_reason_ciphertext IS NULL) = (resolution_reason_pii_key_version IS NULL)) AND " +
        "((resolution_reason_ciphertext IS NULL) OR ((status = ANY (ARRAY['RESOLVED'::text, 'REJECTED'::text])) AND " +
        "(resolved_at IS NOT NULL) AND ((octet_length(resolution_reason_ciphertext) >= 16) AND " +
        "(octet_length(resolution_reason_ciphertext) <= 4096)) AND " +
        "(resolution_reason_pii_key_version ~ '^[!-~]{1,200}$'::text)))))";

    /// <summary>The DDL the Up runs when the step is absent.</summary>
    public const string CanonicalDdl =
        """
        ALTER TABLE incidents.incidents
          ADD COLUMN resolution_reason_ciphertext bytea,
          ADD COLUMN resolution_reason_pii_key_version text,
          ADD CONSTRAINT incidents_resolution_reason_check CHECK (
            (resolution_reason_ciphertext IS NULL) = (resolution_reason_pii_key_version IS NULL)
            AND (resolution_reason_ciphertext IS NULL
              OR (status IN ('RESOLVED','REJECTED') AND resolved_at IS NOT NULL
                AND octet_length(resolution_reason_ciphertext) BETWEEN 16 AND 4096
                AND resolution_reason_pii_key_version ~ '^[!-~]{1,200}$')));
        """;

    private const string UpTemplate =
        """
        DO $inc_resolution_reason$
        DECLARE
          v_present integer;
        BEGIN
          IF to_regclass('incidents.incidents') IS NULL THEN
            RAISE EXCEPTION 'INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26 requires the INC-001 incidents table';
          END IF;

          IF NOT EXISTS (
            SELECT 1 FROM pg_class
            WHERE oid='incidents.incidents'::regclass AND relrowsecurity AND relforcerowsecurity
          ) THEN
            RAISE EXCEPTION 'INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26 requires FORCE ROW LEVEL SECURITY on incidents.incidents';
          END IF;

          IF (SELECT count(*) FROM information_schema.columns
              WHERE table_schema='incidents' AND table_name='incidents'
                AND column_name IN ('status','resolved_at','description_ciphertext','pii_key_version')) <> 4
          THEN
            RAISE EXCEPTION 'INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26 requires the canonical incidents.incidents columns';
          END IF;

          SELECT
            (SELECT count(*) FROM information_schema.columns
             WHERE table_schema='incidents' AND table_name='incidents'
               AND column_name IN ('resolution_reason_ciphertext','resolution_reason_pii_key_version'))
            + (SELECT count(*) FROM pg_constraint
               WHERE conrelid='incidents.incidents'::regclass AND conname='incidents_resolution_reason_check')
          INTO v_present;
          IF v_present = 0 THEN
        {{CanonicalDdl}}
          ELSIF v_present <> 3 THEN
            RAISE EXCEPTION 'incidents.incidents resolution reason columns or check are partially present';
          END IF;
        END
        $inc_resolution_reason$;

        DO $inc_resolution_reason_verify$
        BEGIN
          IF (SELECT array_agg(column_name || ':' || data_type || ':' || is_nullable || ':' || COALESCE(column_default,'')
                ORDER BY column_name)
              FROM information_schema.columns
              WHERE table_schema='incidents' AND table_name='incidents'
                AND column_name IN ('resolution_reason_ciphertext','resolution_reason_pii_key_version'))
             IS DISTINCT FROM ARRAY[{{ContractColumns}}]
          THEN
            RAISE EXCEPTION 'incidents.incidents resolution reason columns differ from the decision';
          END IF;

          IF (SELECT array_agg(conname || ':' || pg_get_constraintdef(oid) || ':' || convalidated::text ORDER BY conname)
              FROM pg_constraint
              WHERE conrelid='incidents.incidents'::regclass AND contype='c'
                AND conname='incidents_resolution_reason_check')
             IS DISTINCT FROM ARRAY['incidents_resolution_reason_check:{{ReasonCheck}}:true']
          THEN
            RAISE EXCEPTION 'incidents.incidents resolution reason check differs from the decision';
          END IF;

          IF NOT EXISTS (
            SELECT 1 FROM pg_class
            WHERE oid='incidents.incidents'::regclass AND relrowsecurity AND relforcerowsecurity
          ) THEN
            RAISE EXCEPTION 'INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26 requires FORCE ROW LEVEL SECURITY on incidents.incidents';
          END IF;
        END
        $inc_resolution_reason_verify$;
        """;

    /// <summary>
    /// Rollback. It refuses while any incident holds a reason or its key version; on an installation without one it drops
    /// exactly what <see cref="CanonicalDdl"/> added.
    /// </summary>
    public const string DownSql =
        """
        DO $inc_resolution_reason_downgrade$
        BEGIN
          ALTER TABLE incidents.incidents
            ADD CONSTRAINT incidents_resolution_reason_downgrade_guard CHECK (
              resolution_reason_ciphertext IS NULL AND resolution_reason_pii_key_version IS NULL);
        EXCEPTION WHEN check_violation THEN
          RAISE EXCEPTION USING
            MESSAGE = 'INC_RESOLUTION_REASON_DOWNGRADE_BLOCKED_DATA_PRESENT',
            DETAIL = 'Incidents hold a protected resolution reason (INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26); the OPS-006 retention step erases it 90 days after the incident closed, and a schema rollback never drops it.',
            ERRCODE = 'P0001';
        END
        $inc_resolution_reason_downgrade$;

        ALTER TABLE incidents.incidents
          DROP CONSTRAINT incidents_resolution_reason_downgrade_guard,
          DROP CONSTRAINT incidents_resolution_reason_check,
          DROP COLUMN resolution_reason_pii_key_version,
          DROP COLUMN resolution_reason_ciphertext;
        """;

    /// <summary>The Up SQL with the canonical DDL and the expected catalog filled in, exactly as the migration runs it.</summary>
    public static string RenderUpSql() => UpTemplate
        .Replace("{{CanonicalDdl}}", CanonicalDdl.TrimEnd('\n'), StringComparison.Ordinal)
        .Replace("{{ContractColumns}}", string.Join(',', ContractColumns.Select(Literal)), StringComparison.Ordinal)
        .Replace("{{ReasonCheck}}", Escape(ReasonCheckDefinition), StringComparison.Ordinal);

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(RenderUpSql());

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(DownSql);

    private static string Literal(string value) => "'" + Escape(value) + "'";

    private static string Escape(string value) => value.Replace("'", "''", StringComparison.Ordinal);
}
