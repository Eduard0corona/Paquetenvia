using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orders.Infrastructure.Persistence.Migrations;

/// <summary>
/// ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 (project owner: X23 "Guardarlo aparte, borrable (Recommended)", X25
/// "Cifrarlo (Recommended)"; docs/adr/ADR-OPS-006-RETENTION-DELETIONS.md; AI-24
/// <c>privacy_retention.steps.orders_transition_reasons</c>; AI-08 OPS-006 part G). The Orders lane step that keeps the
/// reason a user who is not a DRIVER gives for an order status change out of the append-only history and audit:
/// <c>orders.order_transition_reasons</c>, one row per such ORDER_STATUS_CHANGED event with its order, the owner
/// organization, the ADP-001 ciphertext (purpose <c>orders.transition_reason</c>, bound to the owner and the event) and
/// its key version. No text in clear.
/// <list type="bullet">
/// <item>ENABLE and FORCE ROW LEVEL SECURITY with one owner-organization policy: only the owner changes an order's
/// status.</item>
/// <item>A BEFORE INSERT trigger refuses a row that does not match a status change of the same order and owner made by
/// a user, read under the inserting role's row security, so no context can attach a reason to an event it cannot see
/// or to the automatic close.</item>
/// <item>The AI-06 <c>platform.reject_runtime_mutation()</c> trigger refuses UPDATE. The OPS-006 retention step removes
/// the rows of an order at the contact term; removing the row is the erasure.</item>
/// <item>The default module privileges are replaced by exactly INSERT for <c>paqueteria_app</c> and, for
/// <c>paqueteria_worker</c>, SELECT on the three identifiers and DELETE; no role reads the ciphertext or its key
/// version.</item>
/// </list>
/// AI-06 and AI-18 declare <see cref="TableDdl"/> and <see cref="GrantsDdl"/> byte for byte; this step holds the DDL
/// (the NTF-004 and OPS-006 part D precedent), so a fresh installation and an upgraded one run the same statements. A
/// table or function of that name that already exists is refused, never altered.
/// </summary>
/// <remarks>
/// Rollback: forward only (ADR-OPS-006, X23 and X28). A row is a reason that only this table holds, so the Down refuses
/// while any row exists (FORCE RLS hides rows from the migrator, so the guard is a constraint: validating it reads every
/// row) and otherwise drops only the table and its trigger function. No version that predates this step may serve
/// transitionOrder once it is deployed.
/// </remarks>
[DbContext(typeof(OrdersDbContext))]
[Migration(MigrationId)]
public sealed class AddOrderTransitionReasons : Migration
{
    public const string MigrationId = "20261226000500_AddOrderTransitionReasons";
    public const string DecisionId = "ORDER-TRANSITION-REASON-ERASABLE-2026-12-26";
    public const string DowngradeBlockedMessage = "ORD_TRANSITION_REASON_DOWNGRADE_BLOCKED_DATA_PRESENT";
    public const string TableName = "orders.order_transition_reasons";
    public const string CheckFunctionSignature = "orders.check_order_transition_reason()";

    /// <summary>The table, its index, its row security and its two triggers, exactly as AI-06 declares them.</summary>
    public const string TableDdl =
        """
        CREATE TABLE orders.order_transition_reasons (
          order_event_id uuid PRIMARY KEY REFERENCES orders.order_events(id),
          order_id uuid NOT NULL REFERENCES orders.orders(id),
          owner_org_id uuid NOT NULL REFERENCES organizations.organizations(id),
          reason_ciphertext bytea NOT NULL CONSTRAINT order_transition_reasons_ciphertext_check CHECK (octet_length(reason_ciphertext) BETWEEN 16 AND 4096),
          pii_key_version text NOT NULL CONSTRAINT order_transition_reasons_key_version_check CHECK (pii_key_version ~ '^[!-~]{1,200}$')
        );
        CREATE INDEX order_transition_reasons_tenant_order_idx ON orders.order_transition_reasons(owner_org_id,order_id);
        ALTER TABLE orders.order_transition_reasons ENABLE ROW LEVEL SECURITY;
        ALTER TABLE orders.order_transition_reasons FORCE ROW LEVEL SECURITY;
        CREATE POLICY order_transition_reasons_tenant ON orders.order_transition_reasons USING (security.app_allowed_org(owner_org_id)) WITH CHECK (security.app_allowed_org(owner_org_id));
        CREATE FUNCTION orders.check_order_transition_reason() RETURNS trigger
        LANGUAGE plpgsql SET search_path=pg_catalog, pg_temp AS $$
        BEGIN
          IF NOT EXISTS (
            SELECT 1 FROM orders.order_events e
            WHERE e.id=NEW.order_event_id AND e.order_id=NEW.order_id AND e.owner_org_id=NEW.owner_org_id
              AND e.event_type='ORDER_STATUS_CHANGED' AND e.actor_id IS NOT NULL) THEN
            RAISE EXCEPTION 'orders.order_transition_reasons row does not match a visible status change' USING ERRCODE='23514';
          END IF;
          RETURN NEW;
        END $$;
        REVOKE ALL ON FUNCTION orders.check_order_transition_reason() FROM PUBLIC;
        CREATE TRIGGER order_transition_reasons_match_event BEFORE INSERT ON orders.order_transition_reasons
          FOR EACH ROW EXECUTE FUNCTION orders.check_order_transition_reason();
        CREATE TRIGGER order_transition_reasons_no_update BEFORE UPDATE ON orders.order_transition_reasons
          FOR EACH ROW EXECUTE FUNCTION platform.reject_runtime_mutation();
        """;

    /// <summary>The runtime privileges, exactly as AI-18 declares them.</summary>
    public const string GrantsDdl =
        """
        REVOKE ALL ON orders.order_transition_reasons FROM PUBLIC,paqueteria_app,paqueteria_worker;
        GRANT INSERT ON orders.order_transition_reasons TO paqueteria_app;
        GRANT SELECT (order_event_id,order_id,owner_org_id) ON orders.order_transition_reasons TO paqueteria_worker;
        GRANT DELETE ON orders.order_transition_reasons TO paqueteria_worker;
        """;

    /// <summary>The non-owner table privileges the step leaves, as <c>aclexplode</c> lists them.</summary>
    public const string ExpectedAcl = "paqueteria_app:INSERT:false,paqueteria_worker:DELETE:false";

    /// <summary>The column privileges the step leaves, as <c>aclexplode</c> of each column lists them.</summary>
    public const string ExpectedColumnAcl =
        "order_event_id:paqueteria_worker:SELECT:false,order_id:paqueteria_worker:SELECT:false," +
        "owner_org_id:paqueteria_worker:SELECT:false";

    /// <summary>The columns as <c>information_schema.columns</c> renders them, in name order.</summary>
    public static IReadOnlyList<string> Columns { get; } = Array.AsReadOnly(new[]
    {
        "order_event_id:uuid:NO:",
        "order_id:uuid:NO:",
        "owner_org_id:uuid:NO:",
        "pii_key_version:text:NO:",
        "reason_ciphertext:bytea:NO:",
    });

    /// <summary>
    /// The constraints as <c>pg_get_constraintdef</c> renders them, in name order, without the NOT NULL entries
    /// PostgreSQL 18 also lists (<c>contype</c> 'n'; <see cref="Columns"/> carries them).
    /// </summary>
    public static IReadOnlyList<string> Constraints { get; } = Array.AsReadOnly(new[]
    {
        "order_transition_reasons_ciphertext_check:CHECK (((octet_length(reason_ciphertext) >= 16) AND (octet_length(reason_ciphertext) <= 4096)))",
        "order_transition_reasons_key_version_check:CHECK ((pii_key_version ~ '^[!-~]{1,200}$'::text))",
        "order_transition_reasons_order_event_id_fkey:FOREIGN KEY (order_event_id) REFERENCES orders.order_events(id)",
        "order_transition_reasons_order_id_fkey:FOREIGN KEY (order_id) REFERENCES orders.orders(id)",
        "order_transition_reasons_owner_org_id_fkey:FOREIGN KEY (owner_org_id) REFERENCES organizations.organizations(id)",
        "order_transition_reasons_pkey:PRIMARY KEY (order_event_id)",
    });

    /// <summary>The indexes as <c>pg_get_indexdef</c> renders them, in name order.</summary>
    public static IReadOnlyList<string> Indexes { get; } = Array.AsReadOnly(new[]
    {
        "order_transition_reasons_pkey:CREATE UNIQUE INDEX order_transition_reasons_pkey ON orders.order_transition_reasons USING btree (order_event_id)",
        "order_transition_reasons_tenant_order_idx:CREATE INDEX order_transition_reasons_tenant_order_idx ON orders.order_transition_reasons USING btree (owner_org_id, order_id)",
    });

    /// <summary>The policy expression as <c>pg_get_expr</c> renders it: the owner reads and writes.</summary>
    public const string PolicyExpression = "security.app_allowed_org(owner_org_id)";

    private const string UpTemplate =
        """
        -- The table and its trigger function belong to paqueteria_migrator whatever role an earlier step left active.
        SET LOCAL ROLE paqueteria_migrator;

        DO $ord_transition_reason_adoption$
        BEGIN
          IF to_regclass('orders.order_events') IS NULL OR to_regclass('orders.orders') IS NULL
             OR to_regclass('organizations.organizations') IS NULL
             OR to_regprocedure('platform.reject_runtime_mutation()') IS NULL
             OR to_regprocedure('security.app_allowed_org(uuid)') IS NULL THEN
            RAISE EXCEPTION 'ORD-002 requires the canonical AI-06 orders and organizations tables and functions';
          END IF;
          IF to_regclass('orders.order_transition_reasons') IS NOT NULL
             OR to_regclass('orders.order_transition_reasons_tenant_order_idx') IS NOT NULL
             OR to_regprocedure('orders.check_order_transition_reason()') IS NOT NULL THEN
            RAISE EXCEPTION 'ORD-002 found orders.order_transition_reasons, its index or its trigger function already present; they are never altered';
          END IF;
          IF current_user <> 'paqueteria_migrator' THEN
            RAISE EXCEPTION 'ORD-002 runs as paqueteria_migrator, which owns every Orders table';
          END IF;
        END
        $ord_transition_reason_adoption$;

        {{TableDdl}}
        {{GrantsDdl}}

        DO $ord_transition_reason_verify$
        DECLARE
          v_differs text[] := ARRAY[]::text[];
        BEGIN
          IF (SELECT array_agg(column_name || ':' || data_type || ':' || is_nullable || ':' || COALESCE(column_default,'')
                ORDER BY column_name COLLATE "C")
              FROM information_schema.columns
              WHERE table_schema='orders' AND table_name='order_transition_reasons')
             IS DISTINCT FROM ARRAY[{{Columns}}]::text[] THEN
            v_differs := v_differs || 'columns'::text;
          END IF;
          -- PostgreSQL 18 also lists each NOT NULL as a constraint (contype 'n'); the columns above already carry them.
          IF (SELECT array_agg(conname || ':' || pg_get_constraintdef(oid) ORDER BY conname COLLATE "C")
              FROM pg_constraint WHERE conrelid='orders.order_transition_reasons'::regclass AND contype <> 'n')
             IS DISTINCT FROM ARRAY[{{Constraints}}]::text[] THEN
            v_differs := v_differs || 'constraints'::text;
          END IF;
          IF (SELECT array_agg(c.relname || ':' || pg_get_indexdef(i.indexrelid) ORDER BY c.relname COLLATE "C")
              FROM pg_index i JOIN pg_class c ON c.oid=i.indexrelid
              WHERE i.indrelid='orders.order_transition_reasons'::regclass)
             IS DISTINCT FROM ARRAY[{{Indexes}}]::text[] THEN
            v_differs := v_differs || 'indexes'::text;
          END IF;
          IF NOT (SELECT relrowsecurity AND relforcerowsecurity FROM pg_class
                  WHERE oid='orders.order_transition_reasons'::regclass) THEN
            v_differs := v_differs || 'row security'::text;
          END IF;
          IF pg_get_userbyid((SELECT relowner FROM pg_class WHERE oid='orders.order_transition_reasons'::regclass))
             <> 'paqueteria_migrator' THEN
            v_differs := v_differs || 'owner'::text;
          END IF;
          IF (SELECT count(*) FROM pg_policy p
              WHERE p.polrelid='orders.order_transition_reasons'::regclass AND p.polname='order_transition_reasons_tenant'
                AND p.polcmd='*' AND p.polpermissive AND p.polroles='{0}'::oid[]
                AND pg_get_expr(p.polqual,p.polrelid)='{{PolicyExpression}}'
                AND pg_get_expr(p.polwithcheck,p.polrelid)='{{PolicyExpression}}') <> 1
             OR (SELECT count(*) FROM pg_policy p WHERE p.polrelid='orders.order_transition_reasons'::regclass) <> 1 THEN
            v_differs := v_differs || 'policy'::text;
          END IF;
          IF NOT EXISTS (
               SELECT 1 FROM pg_proc f
               WHERE f.oid='orders.check_order_transition_reason()'::regprocedure
                 AND pg_get_userbyid(f.proowner)='paqueteria_migrator' AND NOT f.prosecdef
                 AND f.proconfig='{"search_path=pg_catalog, pg_temp"}'::text[]
                 AND NOT EXISTS (SELECT 1 FROM aclexplode(f.proacl) acl WHERE acl.grantee <> f.proowner)) THEN
            v_differs := v_differs || 'trigger function'::text;
          END IF;
          IF (SELECT string_agg(t.tgname || ':' || t.tgenabled::text || ':' || t.tgfoid::regprocedure::text || ':'
                || CASE WHEN pg_get_triggerdef(t.oid) LIKE '% BEFORE INSERT ON orders.order_transition_reasons FOR EACH ROW %' THEN 'insert'
                        WHEN pg_get_triggerdef(t.oid) LIKE '% BEFORE UPDATE ON orders.order_transition_reasons FOR EACH ROW %' THEN 'update'
                        ELSE 'other' END,
                ',' ORDER BY t.tgname COLLATE "C")
              FROM pg_trigger t
              WHERE t.tgrelid='orders.order_transition_reasons'::regclass AND NOT t.tgisinternal)
             IS DISTINCT FROM 'order_transition_reasons_match_event:O:orders.check_order_transition_reason():insert,'
               || 'order_transition_reasons_no_update:O:platform.reject_runtime_mutation():update' THEN
            v_differs := v_differs || 'triggers'::text;
          END IF;
          IF (SELECT string_agg(pg_get_userbyid(acl.grantee) || ':' || acl.privilege_type || ':' || acl.is_grantable::text,
                ',' ORDER BY pg_get_userbyid(acl.grantee) COLLATE "C", acl.privilege_type COLLATE "C")
              FROM pg_class c CROSS JOIN LATERAL aclexplode(c.relacl) acl
              WHERE c.oid='orders.order_transition_reasons'::regclass AND acl.grantee <> c.relowner)
             IS DISTINCT FROM '{{ExpectedAcl}}' THEN
            v_differs := v_differs || 'privileges'::text;
          END IF;
          IF (SELECT string_agg(a.attname || ':' || pg_get_userbyid(acl.grantee) || ':' || acl.privilege_type || ':'
                || acl.is_grantable::text,
                ',' ORDER BY a.attname COLLATE "C", pg_get_userbyid(acl.grantee) COLLATE "C", acl.privilege_type COLLATE "C")
              FROM pg_attribute a CROSS JOIN LATERAL aclexplode(a.attacl) acl
              WHERE a.attrelid='orders.order_transition_reasons'::regclass AND a.attnum > 0 AND NOT a.attisdropped)
             IS DISTINCT FROM '{{ExpectedColumnAcl}}' THEN
            v_differs := v_differs || 'column privileges'::text;
          END IF;
          -- Catalog names only: which part differs, never a row.
          IF cardinality(v_differs) > 0 THEN
            RAISE EXCEPTION 'ORD-002 orders.order_transition_reasons differs from the AI-06 and AI-18 contract (%)',
              array_to_string(v_differs, ', ');
          END IF;
        END
        $ord_transition_reason_verify$;
        """;

    /// <summary>
    /// Rollback. It refuses while any row exists anywhere; otherwise it drops exactly the table and the trigger function
    /// this step created (the index, policy, triggers and privileges go with the table).
    /// </summary>
    public const string DownSql =
        """
        SET LOCAL ROLE paqueteria_migrator;

        DO $ord_transition_reason_downgrade$
        BEGIN
          ALTER TABLE orders.order_transition_reasons
            ADD CONSTRAINT order_transition_reasons_downgrade_guard CHECK (false);
        EXCEPTION WHEN check_violation THEN
          RAISE EXCEPTION USING
            MESSAGE = 'ORD_TRANSITION_REASON_DOWNGRADE_BLOCKED_DATA_PRESENT',
            DETAIL = 'orders.order_transition_reasons holds a protected reason; ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 is forward only.',
            ERRCODE = 'P0001';
        END
        $ord_transition_reason_downgrade$;

        DROP TABLE orders.order_transition_reasons;
        DROP FUNCTION orders.check_order_transition_reason();
        """;

    /// <summary>The Up SQL with the declared DDL and the expected catalog filled in, exactly as the migration runs it.</summary>
    public static string RenderUpSql() => UpTemplate
        .Replace("{{TableDdl}}", TableDdl.TrimEnd('\n'), StringComparison.Ordinal)
        .Replace("{{GrantsDdl}}", GrantsDdl.TrimEnd('\n'), StringComparison.Ordinal)
        .Replace("{{Columns}}", SqlArray(Columns), StringComparison.Ordinal)
        .Replace("{{Constraints}}", SqlArray(Constraints), StringComparison.Ordinal)
        .Replace("{{Indexes}}", SqlArray(Indexes), StringComparison.Ordinal)
        .Replace("{{PolicyExpression}}", PolicyExpression, StringComparison.Ordinal)
        .Replace("{{ExpectedAcl}}", ExpectedAcl, StringComparison.Ordinal)
        .Replace("{{ExpectedColumnAcl}}", ExpectedColumnAcl, StringComparison.Ordinal);

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(RenderUpSql());

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(DownSql);

    private static string SqlArray(IEnumerable<string> values) =>
        string.Join(",", values.Select(value => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'"));
}
