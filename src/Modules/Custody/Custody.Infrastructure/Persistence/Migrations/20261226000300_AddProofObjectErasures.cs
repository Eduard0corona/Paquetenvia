using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Custody.Infrastructure.Persistence.Migrations;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 (project owner: X3 to X15, X8 "Borrar a los 11 meses (Recommended)", X11 "Una línea
/// por envío (Recommended)", X12 "Desde la entrega (Recommended)"; docs/adr/ADR-OPS-006-RETENTION-DELETIONS.md; AI-24
/// <c>privacy_retention.steps.custody_proof_objects</c>; AI-08 OPS-006 part D). The Custody lane step that records each
/// proof whose stored object the Worker's retention step deleted: <c>custody.proof_object_erasures</c>, one row per
/// proof with its order, owner and operator organizations (equal to the proof's), the rule (SHIPMENT_ENDED or
/// NO_ACTIVITY) and when. The proof row itself never changes (AI-06 append-only); no object key, name or photo is kept
/// here.
/// <list type="bullet">
/// <item>ENABLE and FORCE ROW LEVEL SECURITY with one policy: the owner or the operator reads a row, like
/// <c>custody.proofs</c>, and only the owner's context writes one.</item>
/// <item>A BEFORE INSERT trigger refuses a row whose order, owner or operator differs from its proof, read under the
/// inserting role's row security, so no context can record a proof it cannot see.</item>
/// <item>Append-only: the AI-06 <c>platform.reject_runtime_mutation()</c> trigger on UPDATE and DELETE.</item>
/// <item>The default module privileges are replaced by exactly SELECT and INSERT for <c>paqueteria_worker</c> (the
/// retention step) and SELECT for <c>paqueteria_app</c> (the internal download refuses an erased proof); no other role
/// holds anything.</item>
/// </list>
/// AI-06 and AI-18 declare <see cref="TableDdl"/> and <see cref="GrantsDdl"/> byte for byte; this step holds the DDL
/// (the NTF-004 precedent), so a fresh installation and an upgraded one run the same statements. A table or function of
/// that name that already exists is refused, never altered.
/// </summary>
/// <remarks>
/// Rollback: a row is the record that a photo was deleted, so the Down refuses while any row exists (FORCE RLS hides rows
/// from the migrator, so the guard is a constraint: validating it reads every row) and otherwise drops only the table and
/// its trigger function. The deletions are rolled back with <c>PrivacyRetention:Enabled=false</c> instead (AI-24
/// <c>privacy_retention.rollback</c>); a deleted photo stays deleted.
/// </remarks>
[DbContext(typeof(CustodyDbContext))]
[Migration(MigrationId)]
public sealed class AddProofObjectErasures : Migration
{
    public const string MigrationId = "20261226000300_AddProofObjectErasures";
    public const string DecisionId = "RETENTION-DELETIONS-2026-12-26";
    public const string DowngradeBlockedMessage = "OPS006_PROOF_ERASURE_DOWNGRADE_BLOCKED_DATA_PRESENT";
    public const string TableName = "custody.proof_object_erasures";
    public const string CheckFunctionSignature = "custody.check_proof_object_erasure()";

    /// <summary>The table, its row security and its two triggers, exactly as AI-06 declares them.</summary>
    public const string TableDdl =
        """
        CREATE TABLE custody.proof_object_erasures (
          proof_id uuid PRIMARY KEY REFERENCES custody.proofs(id),
          order_id uuid NOT NULL REFERENCES orders.orders(id),
          owner_org_id uuid NOT NULL REFERENCES organizations.organizations(id),
          operator_org_id uuid REFERENCES organizations.organizations(id),
          rule text NOT NULL CONSTRAINT proof_object_erasures_rule_check CHECK (rule IN ('SHIPMENT_ENDED','NO_ACTIVITY')),
          erased_at timestamptz NOT NULL
        );
        ALTER TABLE custody.proof_object_erasures ENABLE ROW LEVEL SECURITY;
        ALTER TABLE custody.proof_object_erasures FORCE ROW LEVEL SECURITY;
        CREATE POLICY proof_object_erasures_tenant ON custody.proof_object_erasures USING (security.app_allowed_org(owner_org_id) OR security.app_allowed_org(operator_org_id)) WITH CHECK (security.app_allowed_org(owner_org_id));
        CREATE FUNCTION custody.check_proof_object_erasure() RETURNS trigger
        LANGUAGE plpgsql SET search_path=pg_catalog, pg_temp AS $$
        BEGIN
          IF NOT EXISTS (
            SELECT 1 FROM custody.proofs p
            WHERE p.id=NEW.proof_id AND p.order_id=NEW.order_id AND p.owner_org_id=NEW.owner_org_id
              AND p.operator_org_id IS NOT DISTINCT FROM NEW.operator_org_id) THEN
            RAISE EXCEPTION 'custody.proof_object_erasures row does not match a visible proof' USING ERRCODE='23514';
          END IF;
          RETURN NEW;
        END $$;
        REVOKE ALL ON FUNCTION custody.check_proof_object_erasure() FROM PUBLIC;
        CREATE TRIGGER proof_object_erasures_match_proof BEFORE INSERT ON custody.proof_object_erasures
          FOR EACH ROW EXECUTE FUNCTION custody.check_proof_object_erasure();
        CREATE TRIGGER proof_object_erasures_append_only BEFORE UPDATE OR DELETE ON custody.proof_object_erasures
          FOR EACH ROW EXECUTE FUNCTION platform.reject_runtime_mutation();
        """;

    /// <summary>The runtime privileges, exactly as AI-18 declares them.</summary>
    public const string GrantsDdl =
        """
        REVOKE ALL ON custody.proof_object_erasures FROM PUBLIC,paqueteria_app,paqueteria_worker;
        GRANT SELECT,INSERT ON custody.proof_object_erasures TO paqueteria_worker;
        GRANT SELECT ON custody.proof_object_erasures TO paqueteria_app;
        """;

    /// <summary>The non-owner privileges the step leaves, as <c>aclexplode</c> lists them.</summary>
    public const string ExpectedAcl =
        "paqueteria_app:SELECT:false,paqueteria_worker:INSERT:false,paqueteria_worker:SELECT:false";

    /// <summary>The columns as <c>information_schema.columns</c> renders them, in name order.</summary>
    public static IReadOnlyList<string> Columns { get; } = Array.AsReadOnly(new[]
    {
        "erased_at:timestamp with time zone:NO:",
        "operator_org_id:uuid:YES:",
        "order_id:uuid:NO:",
        "owner_org_id:uuid:NO:",
        "proof_id:uuid:NO:",
        "rule:text:NO:",
    });

    /// <summary>
    /// The constraints as <c>pg_get_constraintdef</c> renders them, in name order, without the NOT NULL entries
    /// PostgreSQL 18 also lists (<c>contype</c> 'n'; <see cref="Columns"/> carries them).
    /// </summary>
    public static IReadOnlyList<string> Constraints { get; } = Array.AsReadOnly(new[]
    {
        "proof_object_erasures_operator_org_id_fkey:FOREIGN KEY (operator_org_id) REFERENCES organizations.organizations(id)",
        "proof_object_erasures_order_id_fkey:FOREIGN KEY (order_id) REFERENCES orders.orders(id)",
        "proof_object_erasures_owner_org_id_fkey:FOREIGN KEY (owner_org_id) REFERENCES organizations.organizations(id)",
        "proof_object_erasures_pkey:PRIMARY KEY (proof_id)",
        "proof_object_erasures_proof_id_fkey:FOREIGN KEY (proof_id) REFERENCES custody.proofs(id)",
        "proof_object_erasures_rule_check:CHECK ((rule = ANY (ARRAY['SHIPMENT_ENDED'::text, 'NO_ACTIVITY'::text])))",
    });

    /// <summary>The policy expressions as <c>pg_get_expr</c> renders them: owner or operator reads, the owner writes.</summary>
    public const string PolicyReadExpression =
        "(security.app_allowed_org(owner_org_id) OR security.app_allowed_org(operator_org_id))";

    public const string PolicyWriteExpression = "security.app_allowed_org(owner_org_id)";

    private const string UpTemplate =
        """
        -- The table and its trigger function belong to paqueteria_migrator whatever role an earlier step left active.
        SET LOCAL ROLE paqueteria_migrator;

        DO $ops006_photo_adoption$
        BEGIN
          IF to_regclass('custody.proofs') IS NULL OR to_regclass('orders.orders') IS NULL
             OR to_regclass('organizations.organizations') IS NULL
             OR to_regprocedure('platform.reject_runtime_mutation()') IS NULL
             OR to_regprocedure('security.app_allowed_org(uuid)') IS NULL THEN
            RAISE EXCEPTION 'OPS-006 requires the canonical AI-06 custody, orders and organizations tables and functions';
          END IF;
          IF to_regclass('custody.proof_object_erasures') IS NOT NULL
             OR to_regprocedure('custody.check_proof_object_erasure()') IS NOT NULL THEN
            RAISE EXCEPTION 'OPS-006 found custody.proof_object_erasures or its trigger function already present; they are never altered';
          END IF;
          IF current_user <> 'paqueteria_migrator' THEN
            RAISE EXCEPTION 'OPS-006 runs as paqueteria_migrator, which owns every Custody table';
          END IF;
        END
        $ops006_photo_adoption$;

        {{TableDdl}}
        {{GrantsDdl}}

        DO $ops006_photo_verify$
        DECLARE
          v_differs text[] := ARRAY[]::text[];
        BEGIN
          IF (SELECT array_agg(column_name || ':' || data_type || ':' || is_nullable || ':' || COALESCE(column_default,'')
                ORDER BY column_name COLLATE "C")
              FROM information_schema.columns
              WHERE table_schema='custody' AND table_name='proof_object_erasures')
             IS DISTINCT FROM ARRAY[{{Columns}}]::text[] THEN
            v_differs := v_differs || 'columns'::text;
          END IF;
          -- PostgreSQL 18 also lists each NOT NULL as a constraint (contype 'n'); the columns above already carry them.
          IF (SELECT array_agg(conname || ':' || pg_get_constraintdef(oid) ORDER BY conname COLLATE "C")
              FROM pg_constraint WHERE conrelid='custody.proof_object_erasures'::regclass AND contype <> 'n')
             IS DISTINCT FROM ARRAY[{{Constraints}}]::text[] THEN
            v_differs := v_differs || 'constraints'::text;
          END IF;
          IF NOT (SELECT relrowsecurity AND relforcerowsecurity FROM pg_class
                  WHERE oid='custody.proof_object_erasures'::regclass) THEN
            v_differs := v_differs || 'row security'::text;
          END IF;
          IF pg_get_userbyid((SELECT relowner FROM pg_class WHERE oid='custody.proof_object_erasures'::regclass))
             <> 'paqueteria_migrator' THEN
            v_differs := v_differs || 'owner'::text;
          END IF;
          IF (SELECT count(*) FROM pg_policy p
              WHERE p.polrelid='custody.proof_object_erasures'::regclass AND p.polname='proof_object_erasures_tenant'
                AND p.polcmd='*' AND p.polpermissive AND p.polroles='{0}'::oid[]
                AND pg_get_expr(p.polqual,p.polrelid)='{{PolicyReadExpression}}'
                AND pg_get_expr(p.polwithcheck,p.polrelid)='{{PolicyWriteExpression}}') <> 1
             OR (SELECT count(*) FROM pg_policy p WHERE p.polrelid='custody.proof_object_erasures'::regclass) <> 1 THEN
            v_differs := v_differs || 'policy'::text;
          END IF;
          IF NOT EXISTS (
               SELECT 1 FROM pg_proc f
               WHERE f.oid='custody.check_proof_object_erasure()'::regprocedure
                 AND pg_get_userbyid(f.proowner)='paqueteria_migrator' AND NOT f.prosecdef
                 AND f.proconfig='{"search_path=pg_catalog, pg_temp"}'::text[]
                 AND NOT EXISTS (SELECT 1 FROM aclexplode(f.proacl) acl WHERE acl.grantee <> f.proowner)) THEN
            v_differs := v_differs || 'trigger function'::text;
          END IF;
          IF (SELECT string_agg(t.tgname || ':' || t.tgenabled::text || ':' || t.tgfoid::regprocedure::text || ':'
                || CASE WHEN pg_get_triggerdef(t.oid) LIKE '% BEFORE INSERT ON custody.proof_object_erasures FOR EACH ROW %' THEN 'insert'
                        WHEN pg_get_triggerdef(t.oid) LIKE '% BEFORE DELETE OR UPDATE ON custody.proof_object_erasures FOR EACH ROW %' THEN 'update_delete'
                        ELSE 'other' END,
                ',' ORDER BY t.tgname COLLATE "C")
              FROM pg_trigger t
              WHERE t.tgrelid='custody.proof_object_erasures'::regclass AND NOT t.tgisinternal)
             IS DISTINCT FROM 'proof_object_erasures_append_only:O:platform.reject_runtime_mutation():update_delete,'
               || 'proof_object_erasures_match_proof:O:custody.check_proof_object_erasure():insert' THEN
            v_differs := v_differs || 'triggers'::text;
          END IF;
          IF (SELECT string_agg(pg_get_userbyid(acl.grantee) || ':' || acl.privilege_type || ':' || acl.is_grantable::text,
                ',' ORDER BY pg_get_userbyid(acl.grantee) COLLATE "C", acl.privilege_type COLLATE "C")
              FROM pg_class c CROSS JOIN LATERAL aclexplode(c.relacl) acl
              WHERE c.oid='custody.proof_object_erasures'::regclass AND acl.grantee <> c.relowner)
             IS DISTINCT FROM '{{ExpectedAcl}}' THEN
            v_differs := v_differs || 'privileges'::text;
          END IF;
          -- Catalog names only: which part differs, never a row.
          IF cardinality(v_differs) > 0 THEN
            RAISE EXCEPTION 'OPS-006 custody.proof_object_erasures differs from the AI-06 and AI-18 contract (%)',
              array_to_string(v_differs, ', ');
          END IF;
        END
        $ops006_photo_verify$;
        """;

    /// <summary>
    /// Rollback. It refuses while any record exists anywhere; otherwise it drops exactly the table and the trigger
    /// function this step created (the policy, triggers and privileges go with the table).
    /// </summary>
    public const string DownSql =
        """
        SET LOCAL ROLE paqueteria_migrator;

        DO $ops006_photo_downgrade$
        BEGIN
          ALTER TABLE custody.proof_object_erasures
            ADD CONSTRAINT proof_object_erasures_downgrade_guard CHECK (false);
        EXCEPTION WHEN check_violation THEN
          RAISE EXCEPTION USING
            MESSAGE = 'OPS006_PROOF_ERASURE_DOWNGRADE_BLOCKED_DATA_PRESENT',
            DETAIL = 'The Worker recorded a deleted proof photo; RETENTION-DELETIONS-2026-12-26 is rolled back with PrivacyRetention:Enabled=false instead.',
            ERRCODE = 'P0001';
        END
        $ops006_photo_downgrade$;

        DROP TABLE custody.proof_object_erasures;
        DROP FUNCTION custody.check_proof_object_erasure();
        """;

    /// <summary>The Up SQL with the declared DDL and the expected catalog filled in, exactly as the migration runs it.</summary>
    public static string RenderUpSql() => UpTemplate
        .Replace("{{TableDdl}}", TableDdl.TrimEnd('\n'), StringComparison.Ordinal)
        .Replace("{{GrantsDdl}}", GrantsDdl.TrimEnd('\n'), StringComparison.Ordinal)
        .Replace("{{Columns}}", SqlArray(Columns), StringComparison.Ordinal)
        .Replace("{{Constraints}}", SqlArray(Constraints), StringComparison.Ordinal)
        .Replace("{{PolicyReadExpression}}", PolicyReadExpression, StringComparison.Ordinal)
        .Replace("{{PolicyWriteExpression}}", PolicyWriteExpression, StringComparison.Ordinal)
        .Replace("{{ExpectedAcl}}", ExpectedAcl, StringComparison.Ordinal);

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(RenderUpSql());

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(DownSql);

    private static string SqlArray(IEnumerable<string> values) =>
        string.Join(",", values.Select(value => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'"));
}
