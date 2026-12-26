using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Organizations.Infrastructure.Persistence.Migrations;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006, project owner X3: "Borrados automáticos (Recommended)"). The Worker job
/// <c>privacy.retention</c> erases, per organization and in that organization's own tenant transaction, the personal data
/// whose term in section 7 of the privacy notice has passed. The Worker is NOBYPASSRLS and every module table forces RLS,
/// so the job cannot know which organizations to visit. This lane installs the only cross-tenant step:
/// <c>security.list_retention_organizations(uuid, integer)</c>, owned by the dedicated
/// <c>paqueteria_retention_executor NOLOGIN BYPASSRLS</c> role and executable only by <c>paqueteria_worker</c>. It returns
/// organization identifiers, whatever their status, and nothing else: no order, quote, location or incident crosses the
/// privilege boundary, it writes nothing and it decides nothing (every term, clock and hold is evaluated by the steps
/// under FORCE RLS). AI-18 creates the role on fresh installations; populated installations predate it, so this lane
/// creates it idempotently and refuses any pre-existing role or table shape that differs from the contract.
/// </summary>
/// <remarks>
/// Rollback drops only the function: the role and its column grant are declared by AI-18 and stay inert without it, and
/// every value the job already erased stays erased (the notice promised it). Operationally the job stops with
/// <c>PrivacyRetention:Enabled=false</c>.
/// </remarks>
[DbContext(typeof(OrganizationsDbContext))]
[Migration(MigrationId)]
public sealed class AddPrivacyRetentionDiscovery : Migration
{
    public const string MigrationId = "20261226000100_AddPrivacyRetentionDiscovery";
    public const string DecisionId = "RETENTION-DELETIONS-2026-12-26";
    public const string FunctionSignature = "security.list_retention_organizations(uuid,integer)";
    public const string ExecutorRole = "paqueteria_retention_executor";
    public const string SearchPath = "search_path=pg_catalog, organizations, pg_temp";
    public const string LimitOutOfRange = "PRIVACY_RETENTION_LIMIT_OUT_OF_RANGE";
    public const int MaximumLimit = 1_000;

    /// <summary>The executor's exact column grants (schema.table.column:privilege), ordered as the catalog check sorts them.</summary>
    public static IReadOnlyList<string> ExecutorColumnGrants { get; } = Array.AsReadOnly(new[]
    {
        "organizations.organizations.id:SELECT",
    });

    /// <summary>The grant statements AI-18 declares for fresh installations (AI-18 also revokes the role from paqueteria_realtime).</summary>
    public const string GrantSql =
        """
        REVOKE paqueteria_retention_executor FROM paqueteria_app, paqueteria_worker;
        GRANT USAGE ON SCHEMA organizations TO paqueteria_retention_executor;
        GRANT SELECT (id) ON organizations.organizations TO paqueteria_retention_executor;
        """;

    public const string FunctionSql =
        """
        CREATE OR REPLACE FUNCTION security.list_retention_organizations(
          p_after_org_id uuid,
          p_limit integer)
        RETURNS SETOF uuid
        LANGUAGE plpgsql
        STABLE
        SECURITY DEFINER
        SET search_path = pg_catalog, organizations, pg_temp
        AS $function$
        BEGIN
          IF p_limit IS NULL OR p_limit < 1 OR p_limit > 1000 THEN
            RAISE EXCEPTION USING
              ERRCODE = '22023',
              MESSAGE = 'PRIVACY_RETENTION_LIMIT_OUT_OF_RANGE';
          END IF;

          -- RETENTION-DELETIONS-2026-12-26: only organization identifiers, whatever their status, strictly after the
          -- given one, in ascending order. The Worker reads the candidates of each organization under FORCE RLS in that
          -- organization's own tenant transaction and evaluates every term, clock and hold there.
          RETURN QUERY
          SELECT o.id
          FROM organizations.organizations o
          WHERE p_after_org_id IS NULL OR o.id > p_after_org_id
          ORDER BY o.id
          LIMIT p_limit;
        END
        $function$;
        """;

    public static readonly string UpSql =
        $$"""
        RESET ROLE;

        DO $adoption$
        DECLARE
          organization_columns text[];
        BEGIN
          IF to_regclass('organizations.organizations') IS NULL THEN
            RAISE EXCEPTION 'RETENTION-DELETIONS requires the canonical AI-06 organizations.organizations table';
          END IF;

          SELECT array_agg(column_name || ':' || data_type || ':' || is_nullable ORDER BY column_name)
          INTO organization_columns
          FROM information_schema.columns
          WHERE table_schema='organizations' AND table_name='organizations'
            AND column_name IN ('id');
          IF organization_columns IS DISTINCT FROM ARRAY['id:uuid:NO'] THEN
            RAISE EXCEPTION 'organizations.organizations discovery column does not match the canonical AI-06 contract';
          END IF;

          IF NOT EXISTS (
            SELECT 1 FROM pg_class
            WHERE oid='organizations.organizations'::regclass AND relrowsecurity AND relforcerowsecurity
          ) THEN
            RAISE EXCEPTION 'RETENTION-DELETIONS requires FORCE ROW LEVEL SECURITY on organizations.organizations';
          END IF;
        END
        $adoption$;

        DO $role$
        BEGIN
          CREATE ROLE paqueteria_retention_executor NOLOGIN BYPASSRLS;
        EXCEPTION WHEN duplicate_object THEN NULL;
        END
        $role$;

        DO $existing_role$
        BEGIN
          IF EXISTS (
            SELECT 1 FROM pg_roles
            WHERE rolname='paqueteria_retention_executor'
              AND (rolcanlogin OR rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication
                OR NOT rolbypassrls OR NOT rolinherit)
          ) THEN
            RAISE EXCEPTION 'paqueteria_retention_executor exists with attributes outside the RETENTION-DELETIONS contract';
          END IF;
          IF EXISTS (
            SELECT 1 FROM pg_auth_members m
            WHERE m.member='paqueteria_retention_executor'::regrole
          ) THEN
            RAISE EXCEPTION 'paqueteria_retention_executor must not inherit any other role';
          END IF;
          IF EXISTS (SELECT 1 FROM pg_class WHERE relowner='paqueteria_retention_executor'::regrole)
             OR EXISTS (SELECT 1 FROM pg_namespace WHERE nspowner='paqueteria_retention_executor'::regrole)
             OR EXISTS (SELECT 1 FROM pg_type WHERE typowner='paqueteria_retention_executor'::regrole)
             OR EXISTS (
               SELECT 1 FROM pg_proc
               WHERE proowner='paqueteria_retention_executor'::regrole
                 AND oid IS DISTINCT FROM to_regprocedure('{{FunctionSignature}}')
             ) THEN
            RAISE EXCEPTION 'paqueteria_retention_executor already owns objects outside the RETENTION-DELETIONS contract';
          END IF;
        END
        $existing_role$;

        {{GrantSql}}

        {{FunctionSql}}

        -- ACL first, while the deploying role still owns the function: ALTER ... OWNER rewrites the grantor to the
        -- new owner, and a managed-service deployer then needs no inherited executor rights.
        REVOKE ALL ON FUNCTION {{FunctionSignature}} FROM PUBLIC;
        GRANT EXECUTE ON FUNCTION {{FunctionSignature}} TO paqueteria_worker;
        ALTER FUNCTION {{FunctionSignature}} OWNER TO paqueteria_retention_executor;

        DO $verify$
        DECLARE
          executor oid := 'paqueteria_retention_executor'::regrole;
          fn oid := to_regprocedure('{{FunctionSignature}}');
        BEGIN
          IF fn IS NULL
             OR (SELECT proowner FROM pg_proc WHERE oid=fn) <> executor
             OR NOT (SELECT prosecdef FROM pg_proc WHERE oid=fn)
             OR (SELECT provolatile FROM pg_proc WHERE oid=fn) <> 's'
             OR (SELECT proconfig FROM pg_proc WHERE oid=fn) IS DISTINCT FROM ARRAY['{{SearchPath}}']
             OR (SELECT prosrc FROM pg_proc WHERE oid=fn) ~* '(^|[^a-z_])EXECUTE([^a-z_]|$)'
             OR (SELECT prosrc FROM pg_proc WHERE oid=fn) ~* 'RETURNING'
             OR (SELECT string_agg(
                   CASE WHEN acl.grantee=0 THEN 'PUBLIC' ELSE pg_get_userbyid(acl.grantee) END
                     || ':' || acl.privilege_type || ':' || acl.is_grantable::text, ','
                   ORDER BY (CASE WHEN acl.grantee=0 THEN 'PUBLIC' ELSE pg_get_userbyid(acl.grantee) END) COLLATE "C")
                 FROM pg_proc p CROSS JOIN LATERAL aclexplode(p.proacl) acl WHERE p.oid=fn)
                IS DISTINCT FROM 'paqueteria_retention_executor:EXECUTE:false,paqueteria_worker:EXECUTE:false'
          THEN
            RAISE EXCEPTION 'RETENTION-DELETIONS function security verification failed';
          END IF;

          -- Exactly SELECT(id) on organizations.organizations, not grantable, and no table-wide grant anywhere.
          IF EXISTS (
               SELECT 1 FROM pg_class c CROSS JOIN LATERAL aclexplode(c.relacl) acl
               WHERE c.relacl IS NOT NULL AND acl.grantee=executor)
             OR (SELECT array_agg(n.nspname || '.' || c.relname || '.' || a.attname || ':' || acl.privilege_type
                   || CASE WHEN acl.is_grantable THEN ':grantable' ELSE '' END
                   ORDER BY (n.nspname || '.' || c.relname || '.' || a.attname || ':' || acl.privilege_type) COLLATE "C")
                 FROM pg_attribute a
                 JOIN pg_class c ON c.oid=a.attrelid
                 JOIN pg_namespace n ON n.oid=c.relnamespace
                 CROSS JOIN LATERAL aclexplode(a.attacl) acl
                 WHERE a.attacl IS NOT NULL AND acl.grantee=executor)
               IS DISTINCT FROM ARRAY[{{string.Join(",", ExecutorColumnGrants.Select(grant => "'" + grant + "'"))}}]
          THEN
            RAISE EXCEPTION 'paqueteria_retention_executor privileges differ from the RETENTION-DELETIONS contract';
          END IF;

          -- USAGE on organizations only; CREATE nowhere once any E-002 temporary grant on security is revoked by the
          -- deployer (asserted again after the bridge cleanup).
          IF EXISTS (
            SELECT 1 FROM pg_namespace n
            WHERE n.nspname IN (
                'identity','organizations','clients','locations','pricing','orders','dispatch','drivers','routes',
                'custody','incidents','finance','allies','notifications','reporting','platform','security','extensions')
              AND has_schema_privilege(executor, n.oid, 'USAGE') IS DISTINCT FROM (n.nspname = 'organizations')
          ) OR EXISTS (
            SELECT 1 FROM pg_namespace n
            WHERE n.nspname IN (
                'identity','organizations','clients','locations','pricing','orders','dispatch','drivers','routes',
                'custody','incidents','finance','allies','notifications','reporting','platform','extensions')
              AND has_schema_privilege(executor, n.oid, 'CREATE')
          ) THEN
            RAISE EXCEPTION 'paqueteria_retention_executor schema privileges differ from the RETENTION-DELETIONS contract';
          END IF;

          IF pg_has_role('paqueteria_app', executor, 'MEMBER')
             OR pg_has_role('paqueteria_worker', executor, 'MEMBER')
             OR pg_has_role('paqueteria_bootstrap', executor, 'MEMBER')
             OR (to_regrole('paqueteria_realtime') IS NOT NULL AND pg_has_role('paqueteria_realtime', executor, 'MEMBER'))
             OR (SELECT count(*) FROM pg_proc WHERE proowner=executor) <> 1
          THEN
            RAISE EXCEPTION 'paqueteria_retention_executor ownership or membership differs from the RETENTION-DELETIONS contract';
          END IF;
        END
        $verify$;

        SET LOCAL ROLE paqueteria_migrator;
        """;

    /// <summary>
    /// Rollback: only the function goes. The role and its grant are declared by AI-18 and are inert without it; every
    /// value already erased stays erased.
    /// </summary>
    public const string DownSql =
        $$"""
        RESET ROLE;
        DROP FUNCTION IF EXISTS {{FunctionSignature}};
        SET LOCAL ROLE paqueteria_migrator;
        """;

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(UpSql);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(DownSql);
}
