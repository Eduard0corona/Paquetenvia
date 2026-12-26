#!/usr/bin/env python3
"""Static contract validator for Paqueteria Culiacan AI package v0.6."""
from __future__ import annotations

import collections
import hashlib
import json
import pathlib
import re
import sys
from typing import Any

import yaml

ROOT = pathlib.Path(__file__).resolve().parents[1]


SQL_LINE_COMMENT = re.compile(r"--[^\n]*")
GRANT_STATEMENT = re.compile(r"\bGRANT\b[^;]*;", re.S)
GRANTEE_CLAUSE = re.compile(r"\bTO\b((?:(?!\bTO\b)[^;])*);", re.S)


def grants_to_role(role_sql: str, role: str) -> list[str]:
    """Every GRANT statement whose grantee list names ``role``, whatever else it names.

    Comments are ignored, the grantee list is the clause after the last ``TO`` (so a
    multi-grantee ``... TO paqueteria_app, <role>;`` is found), and statements are
    whitespace-normalized so they compare exactly against a contract list.
    """
    statements = []
    for statement in GRANT_STATEMENT.findall(SQL_LINE_COMMENT.sub("", role_sql)):
        clause = GRANTEE_CLAUSE.search(statement)
        if clause is None:
            continue
        grantees = re.split(r"\bWITH\b", clause.group(1), maxsplit=1)[0]
        names = {re.sub(r"[^A-Za-z0-9_]", "", token) for token in re.split(r"[,\s]+", grantees)}
        if role in names:
            statements.append(" ".join(statement.split()))
    return statements


def role_grant_errors(role_sql: str, role: str, expected: list[str], label: str) -> list[str]:
    """The role's grants must be exactly ``expected``: none missing, none widened, none shared."""
    actual = grants_to_role(role_sql, role)
    errors = []
    if actual != expected:
        errors.append(f"{label} grants differ from the contract: {actual}")
    unexpected = [statement for statement in actual if statement not in expected]
    if unexpected:
        errors.append(f"{label} is named in a GRANT outside its contract: {unexpected}")
    return errors


LIFECYCLE_EXECUTOR_GRANTS = [
    "GRANT USAGE ON SCHEMA orders TO paqueteria_lifecycle_executor;",
    "GRANT SELECT (id,status,claim_window_ends_at,finalized_at) ON orders.orders TO paqueteria_lifecycle_executor;",
    "GRANT UPDATE (finalized_at) ON orders.orders TO paqueteria_lifecycle_executor;",
]

CLEANUP_EXECUTOR_GRANTS = [
    "GRANT USAGE ON SCHEMA platform,custody TO paqueteria_cleanup_executor;",
    "GRANT SELECT (owner_org_id,scope,idempotency_key,created_at,expires_at) ON platform.idempotency_keys TO paqueteria_cleanup_executor;",
    "GRANT DELETE ON platform.idempotency_keys TO paqueteria_cleanup_executor;",
    "GRANT SELECT (id,status,expires_at) ON custody.proof_upload_sessions TO paqueteria_cleanup_executor;",
    "GRANT UPDATE (status,updated_at) ON custody.proof_upload_sessions TO paqueteria_cleanup_executor;",
]


REGISTRATION_EXECUTOR_GRANTS = [
    "GRANT USAGE ON SCHEMA identity,organizations,platform TO paqueteria_registration_executor;",
    "GRANT SELECT (id,identity_subject,status) ON identity.users TO paqueteria_registration_executor;",
    "GRANT INSERT (id,identity_subject,status,created_at) ON identity.users TO paqueteria_registration_executor;",
    "GRANT SELECT (id,organization_type,legal_name,display_name,status,self_service_creator_user_id,created_at) ON organizations.organizations TO paqueteria_registration_executor;",
    "GRANT INSERT (id,organization_type,legal_name,display_name,status,self_service_creator_user_id,created_at) ON organizations.organizations TO paqueteria_registration_executor;",
    "GRANT UPDATE (status) ON organizations.organizations TO paqueteria_registration_executor;",
    "GRANT SELECT (user_id,organization_id,role,status,is_default) ON organizations.organization_memberships TO paqueteria_registration_executor;",
    "GRANT INSERT (id,user_id,organization_id,role,status,is_default,granted_at) ON organizations.organization_memberships TO paqueteria_registration_executor;",
    "GRANT UPDATE (is_default) ON organizations.organization_memberships TO paqueteria_registration_executor;",
    "GRANT INSERT (id,org_id,actor_id,action,entity_type,entity_id,request_id,payload_redacted,occurred_at) ON platform.audit_logs TO paqueteria_registration_executor;",
    "GRANT SELECT (id,organization_id,email_hmac,email_hmac_key_version,role,status,created_at,expires_at) ON organizations.pending_memberships TO paqueteria_registration_executor;",
    "GRANT INSERT (id,organization_id,email_hmac,email_hmac_key_version,role,status,invited_by,created_at,expires_at) ON organizations.pending_memberships TO paqueteria_registration_executor;",
    "GRANT UPDATE (status,expires_at,accepted_user_id,accepted_at,revoked_at) ON organizations.pending_memberships TO paqueteria_registration_executor;",
]

SESSION_EXECUTOR_GRANTS = [
    "GRANT USAGE ON SCHEMA identity TO paqueteria_session_executor;",
    "GRANT SELECT (session_key_hash,identity_subject,authcenter_sid,ticket_ciphertext,created_at,expires_at,revoked_at) ON identity.bff_sessions TO paqueteria_session_executor;",
    "GRANT INSERT (session_key_hash,identity_subject,authcenter_sid,ticket_ciphertext,created_at,expires_at) ON identity.bff_sessions TO paqueteria_session_executor;",
    "GRANT UPDATE (ticket_ciphertext,revoked_at) ON identity.bff_sessions TO paqueteria_session_executor;",
    "GRANT INSERT (jti_hash,created_at,expires_at) ON identity.bff_logout_jtis TO paqueteria_session_executor;",
]

MASTER_DATA_EXECUTOR_GRANTS = [
    "GRANT USAGE ON SCHEMA identity,organizations,locations,pricing,drivers,platform TO paqueteria_master_data_executor;",
    "GRANT SELECT (id,status) ON identity.users TO paqueteria_master_data_executor;",
    "GRANT SELECT (id,organization_type,status) ON organizations.organizations TO paqueteria_master_data_executor;",
    "GRANT SELECT (user_id,organization_id,role,status) ON organizations.organization_memberships TO paqueteria_master_data_executor;",
    "GRANT SELECT (id,country_code,state_code,name,timezone,status) ON locations.cities TO paqueteria_master_data_executor;",
    "GRANT INSERT (id,country_code,state_code,name,timezone,status) ON locations.cities TO paqueteria_master_data_executor;",
    "GRANT SELECT (id,owner_org_id,city_id,name,polygon,status) ON locations.service_areas TO paqueteria_master_data_executor;",
    "GRANT INSERT (id,owner_org_id,city_id,name,polygon,status) ON locations.service_areas TO paqueteria_master_data_executor;",
    "GRANT UPDATE (polygon,status) ON locations.service_areas TO paqueteria_master_data_executor;",
    "GRANT SELECT (id,owner_org_id,service_area_id,name,zone_type,polygon,status) ON locations.operating_zones TO paqueteria_master_data_executor;",
    "GRANT INSERT (id,owner_org_id,service_area_id,name,zone_type,polygon,status) ON locations.operating_zones TO paqueteria_master_data_executor;",
    "GRANT UPDATE (zone_type,polygon,status) ON locations.operating_zones TO paqueteria_master_data_executor;",
    "GRANT SELECT (id,owner_org_id,city_id,service_area_id,operating_zone_id,pricing_tier,service_type,amount_cents,tax_mode,active_from,active_to,status) ON pricing.tariff_rules TO paqueteria_master_data_executor;",
    "GRANT INSERT (id,owner_org_id,city_id,service_area_id,operating_zone_id,pricing_tier,service_type,amount_cents,tax_mode,active_from,active_to,status) ON pricing.tariff_rules TO paqueteria_master_data_executor;",
    "GRANT UPDATE (active_to,status) ON pricing.tariff_rules TO paqueteria_master_data_executor;",
    "GRANT SELECT (id,user_id,org_id,home_city_id,driver_type,vehicle_type,status) ON drivers.driver_profiles TO paqueteria_master_data_executor;",
    "GRANT INSERT (id,user_id,org_id,home_city_id,driver_type,vehicle_type,status) ON drivers.driver_profiles TO paqueteria_master_data_executor;",
    "GRANT UPDATE (home_city_id,driver_type,vehicle_type,status) ON drivers.driver_profiles TO paqueteria_master_data_executor;",
    "GRANT SELECT (driver_id,service_area_id,org_id,status) ON drivers.driver_service_areas TO paqueteria_master_data_executor;",
    "GRANT INSERT (driver_id,service_area_id,org_id,status) ON drivers.driver_service_areas TO paqueteria_master_data_executor;",
    "GRANT UPDATE (status) ON drivers.driver_service_areas TO paqueteria_master_data_executor;",
    "GRANT SELECT (deployment_class,gate_007_closed) ON platform.master_data_deployment_gate TO paqueteria_master_data_executor;",
    "GRANT INSERT (id,org_id,actor_id,action,entity_type,entity_id,request_id,payload_redacted,occurred_at) ON platform.audit_logs TO paqueteria_master_data_executor;",
]

# MDM-001-OPERATOR-LOADER: the operator grantee holds USAGE on schema security and nothing else in the
# baseline; its only EXECUTE is granted by the Pricing lane on the loader function.
MASTER_DATA_LOADER_GRANTS = [
    "GRANT USAGE ON SCHEMA security TO paqueteria_master_data_loader;",
]

MASTER_DATA_UPDATE_GRANTS = [
    "GRANT UPDATE (polygon,status) ON locations.service_areas TO paqueteria_master_data_executor;",
    "GRANT UPDATE (zone_type,polygon,status) ON locations.operating_zones TO paqueteria_master_data_executor;",
    "GRANT UPDATE (active_to,status) ON pricing.tariff_rules TO paqueteria_master_data_executor;",
    "GRANT UPDATE (home_city_id,driver_type,vehicle_type,status) ON drivers.driver_profiles TO paqueteria_master_data_executor;",
    "GRANT UPDATE (status) ON drivers.driver_service_areas TO paqueteria_master_data_executor;",
]

# DSP-OPERATOR-OWNER-OUTBOX-DEFINER-2026-10-03: the operator outbox executor reads only the evidence that ties an
# owner-tagged row to the operator's DSP-002 assignment and inserts only outbox and audit rows; its functions are
# installed and granted by the Dispatch lane, never by AI-18.
OPERATOR_OUTBOX_EXECUTOR_GRANTS = [
    "GRANT USAGE ON SCHEMA identity,organizations,orders,dispatch,platform TO paqueteria_operator_outbox_executor;",
    "GRANT SELECT (id,status) ON identity.users TO paqueteria_operator_outbox_executor;",
    "GRANT SELECT (user_id,organization_id,role,status) ON organizations.organization_memberships TO paqueteria_operator_outbox_executor;",
    "GRANT SELECT (id,public_id,owner_org_id,operator_org_id,status,version) ON orders.orders TO paqueteria_operator_outbox_executor;",
    "GRANT SELECT (id,order_id,owner_org_id,operator_org_id,aggregate_version,event_type,public_event_code,payload,actor_id,occurred_at) ON orders.order_events TO paqueteria_operator_outbox_executor;",
    "GRANT SELECT (id,order_id,owner_org_id,operator_org_id,driver_id,assignment_type,status,cost_cents) ON dispatch.assignments TO paqueteria_operator_outbox_executor;",
    "GRANT SELECT (owner_org_id,topic,aggregate_type,aggregate_id,aggregate_version) ON platform.outbox_events TO paqueteria_operator_outbox_executor;",
    "GRANT INSERT (id,owner_org_id,tenant_context,topic,aggregate_type,aggregate_id,aggregate_version,payload,priority,status,attempts,available_at,locked_at,locked_by,lease_token,lease_expires_at,last_error,created_at,processed_at) ON platform.outbox_events TO paqueteria_operator_outbox_executor;",
    "GRANT SELECT (org_id,action,entity_type,entity_id,payload_redacted) ON platform.audit_logs TO paqueteria_operator_outbox_executor;",
    "GRANT INSERT (id,org_id,actor_id,action,entity_type,entity_id,request_id,payload_redacted,occurred_at) ON platform.audit_logs TO paqueteria_operator_outbox_executor;",
]

# ORD-AUTO-CLOSE-2026-10-10: the auto-close executor only reads which owner organizations hold a DELIVERED order; its
# discovery function is installed and granted by the Orders lane, never by AI-18.
AUTO_CLOSE_EXECUTOR_GRANTS = [
    "GRANT USAGE ON SCHEMA orders TO paqueteria_auto_close_executor;",
    "GRANT SELECT (owner_org_id,status) ON orders.orders TO paqueteria_auto_close_executor;",
]

AUTO_CLOSE_FUNCTION = "security.list_auto_close_owner_organizations(uuid,integer)"

# RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006): the retention executor only reads which organizations exist; its
# discovery function is installed and granted by the Organizations lane, never by AI-18.
RETENTION_EXECUTOR_GRANTS = [
    "GRANT USAGE ON SCHEMA organizations TO paqueteria_retention_executor;",
    "GRANT SELECT (id) ON organizations.organizations TO paqueteria_retention_executor;",
]

RETENTION_FUNCTION = "security.list_retention_organizations(uuid,integer)"

OPERATOR_OUTBOX_FUNCTIONS = [
    "security.append_operator_order_outbox(uuid,uuid,jsonb,text,text,uuid,integer,jsonb,smallint,timestamptz,timestamptz)",
    "security.append_operator_order_audit(uuid,uuid,uuid,text,text,uuid,text,jsonb,timestamptz)",
]

BFF_TABLES = ["identity.bff_sessions", "identity.bff_logout_jtis"]

BFF_SESSION_FUNCTIONS = [
    "security.create_bff_session(bytea,text,text,bytea,timestamptz)",
    "security.resolve_bff_session(bytea)",
    "security.revoke_bff_session(bytea)",
    "security.revoke_bff_session(text)",
    "security.revoke_bff_session(text,timestamptz)",
    "security.register_bff_logout_jti(bytea,timestamptz)",
]


def executor_grant_errors(role_sql: str) -> list[str]:
    """ADR-034, OPS-003-CLEANUP-ROLE, REG-001, BFF-SESSION-TABLE-SHAPE, MDM-001, DSP-OPERATOR-OWNER-OUTBOX,
    ORD-AUTO-CLOSE and RETENTION-DELETIONS exact grant sets for the dedicated executors."""
    return (
        role_grant_errors(
            role_sql, "paqueteria_lifecycle_executor", LIFECYCLE_EXECUTOR_GRANTS, "Lifecycle executor (ADR-034)"
        )
        + role_grant_errors(
            role_sql, "paqueteria_cleanup_executor", CLEANUP_EXECUTOR_GRANTS, "Cleanup executor (OPS-003-CLEANUP-ROLE)"
        )
        + role_grant_errors(
            role_sql,
            "paqueteria_registration_executor",
            REGISTRATION_EXECUTOR_GRANTS,
            "Registration executor (REG-001)",
        )
        + role_grant_errors(
            role_sql,
            "paqueteria_session_executor",
            SESSION_EXECUTOR_GRANTS,
            "Session executor (BFF-SESSION-TABLE-SHAPE)",
        )
        + role_grant_errors(
            role_sql,
            "paqueteria_master_data_executor",
            MASTER_DATA_EXECUTOR_GRANTS,
            "Master data executor (MDM-001-OPERATOR-LOADER)",
        )
        + role_grant_errors(
            role_sql,
            "paqueteria_master_data_loader",
            MASTER_DATA_LOADER_GRANTS,
            "Master data loader (MDM-001-OPERATOR-LOADER)",
        )
        + role_grant_errors(
            role_sql,
            "paqueteria_operator_outbox_executor",
            OPERATOR_OUTBOX_EXECUTOR_GRANTS,
            "Operator outbox executor (DSP-OPERATOR-OWNER-OUTBOX-DEFINER-2026-10-03)",
        )
        + role_grant_errors(
            role_sql,
            "paqueteria_auto_close_executor",
            AUTO_CLOSE_EXECUTOR_GRANTS,
            "Auto-close executor (ORD-AUTO-CLOSE-2026-10-10)",
        )
        + role_grant_errors(
            role_sql,
            "paqueteria_retention_executor",
            RETENTION_EXECUTOR_GRANTS,
            "Retention executor (RETENTION-DELETIONS-2026-12-26)",
        )
    )


def bff_session_errors(schema_sql: str, role_sql: str) -> list[str]:
    """BFF-SESSION-TABLE-SHAPE and BFF-LOGOUT-JTI-PERSISTENCE: pre-tenant tables, no runtime grant,
    function-only access, no policy."""
    errors = []
    executable_roles = SQL_LINE_COMMENT.sub("", role_sql)
    executable_schema = SQL_LINE_COMMENT.sub("", schema_sql)
    for fragment in [
        "CREATE TABLE identity.bff_sessions (",
        "ALTER TABLE identity.bff_sessions ENABLE ROW LEVEL SECURITY;",
        "ALTER TABLE identity.bff_sessions FORCE ROW LEVEL SECURITY;",
        "CONSTRAINT bff_sessions_key_hash_ck CHECK (octet_length(session_key_hash)=32)",
        "CONSTRAINT bff_sessions_revocation_ck CHECK ((revoked_at IS NULL) = (ticket_ciphertext IS NOT NULL))",
        "CREATE TABLE identity.bff_logout_jtis (",
        "ALTER TABLE identity.bff_logout_jtis ENABLE ROW LEVEL SECURITY;",
        "ALTER TABLE identity.bff_logout_jtis FORCE ROW LEVEL SECURITY;",
        "CONSTRAINT bff_logout_jtis_hash_ck CHECK (octet_length(jti_hash)=32)",
    ]:
        if fragment not in executable_schema:
            errors.append(f"Missing BFF session table contract in AI-06: {fragment}")
    for table in BFF_TABLES:
        if re.search(r"CREATE\s+POLICY[^;]*ON\s+" + re.escape(table) + r"\b", executable_schema, re.S):
            errors.append(f"{table} must stay pre-tenant: no RLS policy")
    for fragment in [
        "CREATE ROLE paqueteria_session_executor NOLOGIN BYPASSRLS;",
        "REVOKE paqueteria_session_executor FROM paqueteria_app, paqueteria_worker, paqueteria_realtime;",
        "REVOKE ALL ON identity.bff_sessions FROM paqueteria_app,paqueteria_worker;",
        "REVOKE ALL ON identity.bff_logout_jtis FROM paqueteria_app,paqueteria_worker;",
        "BFF-SESSION-TABLE-SHAPE",
        "BFF-LOGOUT-JTI-PERSISTENCE",
        "security.purge_bff_sessions(integer)",
    ] + BFF_SESSION_FUNCTIONS:
        if fragment not in role_sql:
            errors.append(f"Missing BFF session contract in AI-18: {fragment}")
    if re.search(r"GRANT\s+paqueteria_session_executor\s+TO", executable_roles):
        errors.append("Session executor membership granted contrary to BFF-SESSION-TABLE-SHAPE")
    # Only the session executor may hold a baseline grant on the table; the cleanup purge grants live in
    # the Custody lane, because the OPS-003 lane asserts its own exact pre-BFF grant set.
    for statement in GRANT_STATEMENT.findall(executable_roles):
        normalized = " ".join(statement.split())
        for table in BFF_TABLES:
            if table in normalized and not normalized.endswith("TO paqueteria_session_executor;"):
                errors.append(f"{table} granted beyond paqueteria_session_executor: {normalized}")
        if ("_bff_session" in normalized or "_bff_logout_jti" in normalized) and "ON FUNCTION" in normalized:
            errors.append(f"BFF session functions are installed by their lane, not granted by AI-18: {normalized}")
    return errors


def operator_outbox_errors(schema_sql: str, role_sql: str) -> list[str]:
    """DSP-OPERATOR-OWNER-OUTBOX-DEFINER-2026-10-03: owner-tagged outbox and audit rows of an operator action are
    written only through the operator outbox executor's functions; the role is never granted to anyone and its
    functions are granted by the Dispatch lane, not by AI-18."""
    errors = []
    executable_roles = SQL_LINE_COMMENT.sub("", role_sql)
    for fragment in [
        "CREATE ROLE paqueteria_operator_outbox_executor NOLOGIN BYPASSRLS;",
        "REVOKE paqueteria_operator_outbox_executor FROM paqueteria_app, paqueteria_worker, paqueteria_realtime;",
        "DSP-OPERATOR-OWNER-OUTBOX-DEFINER-2026-10-03",
        "search_path=pg_catalog, pg_temp",
    ] + OPERATOR_OUTBOX_FUNCTIONS:
        if fragment not in role_sql:
            errors.append(f"Missing operator outbox executor contract in AI-18: {fragment}")
    if re.search(r"GRANT\s+paqueteria_operator_outbox_executor\s+TO", executable_roles):
        errors.append("Operator outbox executor membership granted contrary to DSP-OPERATOR-OWNER-OUTBOX-DEFINER-2026-10-03")
    if re.search(r"GRANT[^;]*append_operator_order_[^;]*;", executable_roles):
        errors.append("The operator outbox functions are granted by the Dispatch lane, not by AI-18")
    if re.search(r"GRANT[^;]*\b(UPDATE|DELETE|TRUNCATE)\b[^;]*TO\s+paqueteria_operator_outbox_executor", executable_roles):
        errors.append("The operator outbox executor may only read evidence and insert outbox and audit rows")
    for fragment in [
        "CREATE POLICY outbox_tenant ON platform.outbox_events USING (security.app_allowed_org(owner_org_id)) WITH CHECK (security.app_allowed_org(owner_org_id));",
        "CREATE POLICY audit_logs_tenant ON platform.audit_logs USING (security.app_allowed_org(org_id)) WITH CHECK (security.app_allowed_org(org_id));",
        "DSP-OPERATOR-OWNER-OUTBOX-DEFINER-2026-10-03",
    ]:
        if fragment not in schema_sql:
            errors.append(f"Missing operator outbox contract in AI-06: {fragment}")
    return errors


def auto_close_errors(role_sql: str) -> list[str]:
    """ORD-AUTO-CLOSE-2026-10-10: the only cross-tenant step of the automatic close lists owner organizations that hold
    a DELIVERED order; the executor reads two columns, is never granted to anyone, and its function is granted by the
    Orders lane, not by AI-18."""
    errors = []
    executable_roles = SQL_LINE_COMMENT.sub("", role_sql)
    for fragment in [
        "CREATE ROLE paqueteria_auto_close_executor NOLOGIN BYPASSRLS;",
        "REVOKE paqueteria_auto_close_executor FROM paqueteria_app, paqueteria_worker, paqueteria_realtime;",
        "ORD-AUTO-CLOSE-2026-10-10",
        "search_path=pg_catalog, orders, pg_temp",
        AUTO_CLOSE_FUNCTION,
    ]:
        if fragment not in role_sql:
            errors.append(f"Missing auto-close executor contract in AI-18: {fragment}")
    if re.search(r"GRANT\s+paqueteria_auto_close_executor\s+TO", executable_roles):
        errors.append("Auto-close executor membership granted contrary to ORD-AUTO-CLOSE-2026-10-10")
    if re.search(r"GRANT[^;]*list_auto_close_owner_organizations[^;]*;", executable_roles):
        errors.append("The auto-close discovery function is granted by the Orders lane, not by AI-18")
    if re.search(r"GRANT[^;]*\b(INSERT|UPDATE|DELETE|TRUNCATE)\b[^;]*TO\s+paqueteria_auto_close_executor", executable_roles):
        errors.append("The auto-close executor may only read owner_org_id and status of orders.orders")
    return errors


def retention_errors(role_sql: str) -> list[str]:
    """RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006): the only cross-tenant step of the retention deletions lists
    organization identifiers; the executor reads one column, is never granted to anyone, and its function is granted by
    the Organizations lane, not by AI-18."""
    errors = []
    executable_roles = SQL_LINE_COMMENT.sub("", role_sql)
    for fragment in [
        "CREATE ROLE paqueteria_retention_executor NOLOGIN BYPASSRLS;",
        "REVOKE paqueteria_retention_executor FROM paqueteria_app, paqueteria_worker, paqueteria_realtime;",
        "RETENTION-DELETIONS-2026-12-26",
        "search_path=pg_catalog, organizations, pg_temp",
        RETENTION_FUNCTION,
    ]:
        if fragment not in role_sql:
            errors.append(f"Missing retention executor contract in AI-18: {fragment}")
    if re.search(r"GRANT\s+paqueteria_retention_executor\s+TO", executable_roles):
        errors.append("Retention executor membership granted contrary to RETENTION-DELETIONS-2026-12-26")
    if re.search(r"GRANT[^;]*list_retention_organizations[^;]*;", executable_roles):
        errors.append("The retention discovery function is granted by the Organizations lane, not by AI-18")
    if re.search(r"GRANT[^;]*\b(INSERT|UPDATE|DELETE|TRUNCATE)\b[^;]*TO\s+paqueteria_retention_executor", executable_roles):
        errors.append("The retention executor may only read id of organizations.organizations")
    return errors


# RTM-API-REALTIME-DISPATCHER-ROLE-2026-10-12: the API's realtime dispatcher runtime role. AI-18 creates it with no
# privilege; every grant (six lease-token functions, seven schemas, the evidence columns) belongs to the Notifications
# lane step 20261012000100_AddRealtimeDispatcherRole, which verifies the exact set against the catalog.
REALTIME_DISPATCHER_FUNCTIONS = [
    "security.claim_realtime_outbox(text,integer,interval)",
    "security.requeue_stale_realtime_outbox(interval,integer,integer)",
    "security.settle_outbox(uuid,uuid,text,text,timestamptz)",
    "security.claim_location_outbox(text,integer,interval)",
    "security.settle_location_outbox(uuid,uuid,text,text,timestamptz)",
    "security.requeue_stale_location_outbox(interval,integer,integer)",
]


def realtime_dispatcher_errors(role_sql: str) -> list[str]:
    """RTM-API-REALTIME-DISPATCHER-ROLE-2026-10-12 ("Rol propio y mínimo"): the API's in-process realtime dispatchers
    have their own NOLOGIN NOBYPASSRLS runtime role, created by AI-18 with no privilege, never granted to a group role,
    and granted its exact privileges only by its Notifications lane step."""
    errors = []
    executable_roles = SQL_LINE_COMMENT.sub("", role_sql)
    for fragment in [
        "CREATE ROLE paqueteria_realtime NOLOGIN NOBYPASSRLS;",
        "REVOKE paqueteria_realtime FROM paqueteria_app, paqueteria_worker, paqueteria_bootstrap;",
        "REVOKE paqueteria_migrator, paqueteria_bootstrap, paqueteria_outbox_executor, paqueteria_maintenance\n"
        "  FROM paqueteria_app, paqueteria_worker, paqueteria_realtime;",
        "RTM-API-REALTIME-DISPATCHER-ROLE-2026-10-12",
        "Rol propio y mínimo (Recommended)",
        "20261012000100_AddRealtimeDispatcherRole",
        "SET LOCAL ROLE paqueteria_realtime",
        "Every\n-- column it reads is also readable by paqueteria_app",
        *REALTIME_DISPATCHER_FUNCTIONS,
    ]:
        if fragment not in role_sql:
            errors.append(f"Missing realtime dispatcher role contract in AI-18: {fragment}")
    if re.search(r"CREATE ROLE paqueteria_realtime\b[^;]*\bBYPASSRLS", executable_roles.replace("NOBYPASSRLS", "")):
        errors.append("The realtime dispatcher role must be NOBYPASSRLS")
    if re.search(r"GRANT\s+paqueteria_realtime\s+TO", executable_roles):
        errors.append("Realtime dispatcher role membership granted contrary to RTM-API-REALTIME-DISPATCHER-ROLE-2026-10-12")
    if grants_to_role(role_sql, "paqueteria_realtime"):
        errors.append("The realtime dispatcher role is granted by its Notifications lane step, never by AI-18: "
                      f"{grants_to_role(role_sql, 'paqueteria_realtime')}")
    if re.search(r"ALTER\s+(ROLE|FUNCTION|TABLE)[^;]*OWNER\s+TO\s+paqueteria_realtime", executable_roles):
        errors.append("The realtime dispatcher role must own nothing")
    return errors


# NTF-RECIPIENT-NOTICE-RECEIPTS-2026-10-25 (O5 "Ampliar AI-18", O10, O11 choice 10): the receipt executor of AI-08
# NTF-006. AI-18 declares the role as baseline DDL with no grant at all; its exact privileges are declared, as comments of
# recipient notices step 3, byte for byte as the Notifications lane step 20261029000100_AddRecipientNoticeReceipts
# issues and verifies them against the catalog.
RECEIPT_EXECUTOR = "paqueteria_notification_receipt_executor"

RECEIPT_EXECUTOR_GRANTS = [
    "GRANT USAGE ON SCHEMA notifications,security TO paqueteria_notification_receipt_executor;",
    "GRANT SELECT (id,owner_org_id,channel,status,provider_reference,version,attempts) ON notifications.notifications TO paqueteria_notification_receipt_executor;",
    "GRANT UPDATE (status,delivered_at,version,updated_at,last_provider_attempt_code) ON notifications.notifications TO paqueteria_notification_receipt_executor;",
    "GRANT INSERT (id,owner_org_id,notification_id,version,status,attempts,provider_attempt_code,occurred_at) ON notifications.notification_status_events TO paqueteria_notification_receipt_executor;",
    "GRANT SELECT (contact_hash,channel,source,recorded_at) ON notifications.recipient_opt_outs TO paqueteria_notification_receipt_executor;",
    "GRANT INSERT (contact_hash,channel,key_version,source,recorded_at) ON notifications.recipient_opt_outs TO paqueteria_notification_receipt_executor;",
    "GRANT SELECT (id,kind,contact_hash,sealed_number,number_key_version,received_at,status,attempts,available_at,lease_token,lease_expires_at) ON notifications.recipient_auto_replies TO paqueteria_notification_receipt_executor;",
    "GRANT INSERT (id,kind,contact_hash,contact_key_version,sealed_number,number_key_version,received_at,status,attempts,available_at) ON notifications.recipient_auto_replies TO paqueteria_notification_receipt_executor;",
    "GRANT UPDATE (status,attempts,available_at,lease_token,lease_expires_at,last_code,settled_at,sealed_number,number_key_version) ON notifications.recipient_auto_replies TO paqueteria_notification_receipt_executor;",
]

RECEIPT_EXECUTOR_EMIT_GRANT = (
    "GRANT EXECUTE ON FUNCTION security.emit_notification_status_changed(uuid,uuid,integer,text,text,integer,timestamptz) TO paqueteria_notification_receipt_executor;"
)

RECEIPT_EXECUTOR_FUNCTIONS = [
    "security.record_messaging_receipt(text,text,text,text,timestamptz)",
    "security.record_recipient_opt_out(text,text,bytea,integer,bytea[])",
    "security.request_recipient_auto_reply(uuid,text,bytea,integer,bytea[],bytea,text,timestamptz)",
    "security.claim_recipient_auto_replies(integer,interval)",
    "security.settle_recipient_auto_reply(uuid,uuid,text,text,timestamptz)",
]

AUTO_REPLY_STORE_FRAGMENTS = [
    "--   CREATE TABLE notifications.recipient_auto_replies (",
    "--   ALTER TABLE notifications.recipient_auto_replies ENABLE ROW LEVEL SECURITY;",
    "--   ALTER TABLE notifications.recipient_auto_replies FORCE ROW LEVEL SECURITY;",
    "--   REVOKE ALL ON notifications.recipient_auto_replies FROM PUBLIC,paqueteria_app,paqueteria_worker;",
    "20261029000100_AddRecipientNoticeReceipts",
]


def receipt_executor_errors(schema_sql: str, role_sql: str) -> list[str]:
    """NTF-RECIPIENT-NOTICE-RECEIPTS-2026-10-25: the receipt executor is a NOLOGIN BYPASSRLS role granted to no one,
    with no executable AI-18 grant; its declared step 3 privileges are exactly the column-limited set (plus EXECUTE on
    the existing status-changed writer, O5), and the automatic-reply store is a lane-installed AI-06 declaration."""
    errors = []
    executable_roles = SQL_LINE_COMMENT.sub("", role_sql)
    executable_schema = SQL_LINE_COMMENT.sub("", schema_sql)
    for fragment in [
        f"CREATE ROLE {RECEIPT_EXECUTOR} NOLOGIN BYPASSRLS;",
        f"REVOKE {RECEIPT_EXECUTOR} FROM paqueteria_app, paqueteria_worker, paqueteria_realtime;",
        "NTF-RECIPIENT-NOTICE-RECEIPTS-2026-10-25",
        "20261029000100_AddRecipientNoticeReceipts",
        "Ampliar AI-18 (Recommended)",
        *RECEIPT_EXECUTOR_FUNCTIONS,
    ]:
        if fragment not in role_sql:
            errors.append(f"Missing receipt executor contract in AI-18: {fragment}")
    for fragment in [f"CREATE ROLE {RECEIPT_EXECUTOR} NOLOGIN BYPASSRLS;",
                     f"REVOKE {RECEIPT_EXECUTOR} FROM paqueteria_app, paqueteria_worker, paqueteria_realtime;"]:
        if fragment not in executable_roles:
            errors.append(f"The receipt executor statement must be executable AI-18 DDL: {fragment}")
    if re.search(rf"GRANT\s+{RECEIPT_EXECUTOR}\s+TO", executable_roles):
        errors.append("Receipt executor membership granted contrary to NTF-RECIPIENT-NOTICE-RECEIPTS-2026-10-25")
    if grants_to_role(role_sql, RECEIPT_EXECUTOR):
        errors.append("The receipt executor is granted by its Notifications lane step, never by AI-18: "
                      f"{grants_to_role(role_sql, RECEIPT_EXECUTOR)}")
    declared = [
        " ".join(line[len("--      "):].split())
        for line in role_sql.splitlines()
        if line.startswith("--      GRANT ") and RECEIPT_EXECUTOR in line
    ]
    expected = RECEIPT_EXECUTOR_GRANTS + [RECEIPT_EXECUTOR_EMIT_GRANT]
    if declared != expected:
        errors.append(f"Receipt executor declared grants differ from the contract: {declared}")
    if re.search(rf"ALTER\s+(ROLE|TABLE)[^;]*OWNER\s+TO\s+{RECEIPT_EXECUTOR}", executable_roles):
        errors.append("The receipt executor owns only its lane functions")
    for fragment in AUTO_REPLY_STORE_FRAGMENTS:
        if fragment not in schema_sql:
            errors.append(f"Missing automatic-reply store declaration in AI-06: {fragment}")
    if re.search(r"CREATE\s+TABLE\s+notifications\.recipient_auto_replies\b", executable_schema):
        errors.append("The automatic-reply store is installed by its Notifications lane step, never by AI-06")
    return errors


def load_yaml(relative: str) -> Any:
    return yaml.safe_load((ROOT / relative).read_text(encoding="utf-8"))


def resolve_pointer(document: Any, ref: str) -> Any:
    current = document
    for part in ref[2:].split("/"):
        part = part.replace("~1", "/").replace("~0", "~")
        current = current[int(part)] if isinstance(current, list) else current[part]
    return current


def collect_refs(value: Any, output: list[str]) -> None:
    if isinstance(value, dict):
        for key, child in value.items():
            if key == "$ref" and isinstance(child, str) and child.startswith("#/"):
                output.append(child)
            collect_refs(child, output)
    elif isinstance(value, list):
        for child in value:
            collect_refs(child, output)


def write_integrity() -> None:
    manifest_path = ROOT / "MANIFEST.json"
    checksums_path = ROOT / "CHECKSUMS_SHA256.txt"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))

    checksum_files = sorted(
        path
        for path in ROOT.rglob("*")
        if path.is_file()
        and path not in {manifest_path, checksums_path}
        and "__pycache__" not in path.parts
        and path.suffix != ".pyc"
    )
    checksum_lines = [
        f"{hashlib.sha256(path.read_bytes()).hexdigest()}  {path.relative_to(ROOT).as_posix()}"
        for path in checksum_files
    ]
    checksums_path.write_text("\n".join(checksum_lines) + "\n", encoding="utf-8", newline="\n")

    identity_files = sorted(
        path
        for path in ROOT.rglob("*")
        if path.is_file()
        and path != manifest_path
        and "__pycache__" not in path.parts
        and path.suffix != ".pyc"
    )
    manifest["canonical_sql_sha256"] = hashlib.sha256(
        (ROOT / "database/AI-06_SCHEMA.sql").read_bytes()
    ).hexdigest()
    manifest["file_count"] = len(identity_files)
    manifest["files"] = [
        {
            "path": path.relative_to(ROOT).as_posix(),
            "bytes": path.stat().st_size,
            "sha256": hashlib.sha256(path.read_bytes()).hexdigest(),
        }
        for path in identity_files
    ]
    manifest_path.write_text(
        json.dumps(manifest, ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8",
        newline="\n",
    )
    print(f"INTEGRITY_WRITTEN: {len(identity_files)} files")


def main() -> int:
    errors: list[str] = []
    checks: list[str] = []

    parsed: dict[str, Any] = {}
    for path in sorted(ROOT.rglob("*.yaml")):
        rel = path.relative_to(ROOT).as_posix()
        try:
            parsed[rel] = yaml.safe_load(path.read_text(encoding="utf-8"))
        except Exception as exc:  # pragma: no cover - validation utility
            errors.append(f"YAML parse failed: {rel}: {exc}")
    checks.append(f"YAML parsed: {len(parsed)}")

    backlog = parsed["specs/AI-08_BACKLOG.yaml"]
    items = backlog["items"]
    ids = [item["id"] for item in items]
    if len(ids) != len(set(ids)):
        errors.append("Duplicate backlog IDs")
    id_set = set(ids)
    missing = [(item["id"], dep) for item in items for dep in item.get("depends_on", []) if dep not in id_set]
    if missing:
        errors.append(f"Missing backlog dependencies: {missing}")
    graph = {item["id"]: item.get("depends_on", []) for item in items}
    state: dict[str, int] = {}
    cycles: list[list[str]] = []

    def dfs(node: str, path: list[str]) -> None:
        state[node] = 1
        for dependency in graph[node]:
            if state.get(dependency) == 1:
                cycles.append(path + [node, dependency])
            elif state.get(dependency, 0) == 0:
                dfs(dependency, path + [node])
        state[node] = 2

    for node in graph:
        if state.get(node, 0) == 0:
            dfs(node, [])
    if cycles:
        errors.append(f"Backlog cycles: {cycles[:2]}")
    if backlog["meta"]["item_count"] != len(items):
        errors.append("Backlog item_count mismatch")
    checks.append(f"Backlog: {len(items)} tasks, DAG, dependencies resolved")

    api = parsed["contracts/AI-05_OPENAPI.yaml"]
    refs: list[str] = []
    collect_refs(api, refs)
    for ref in refs:
        try:
            resolve_pointer(api, ref)
        except Exception as exc:
            errors.append(f"Bad OpenAPI ref {ref}: {exc}")
    operation_ids: list[str] = []
    for path_item in api["paths"].values():
        for method, operation in path_item.items():
            if method.lower() in {"get", "post", "put", "patch", "delete"} and isinstance(operation, dict):
                operation_ids.append(operation.get("operationId"))
    duplicates = [key for key, count in collections.Counter(operation_ids).items() if key and count > 1]
    if duplicates:
        errors.append(f"Duplicate operationIds: {duplicates}")
    checks.append(
        f"OpenAPI: {len(api['paths'])} paths, {len(api['components']['schemas'])} schemas, {len(refs)} refs"
    )

    assign = api["paths"]["/orders/{orderId}/assignments"]["post"]
    expected_responses = {
        "401": "#/components/responses/Unauthorized",
        "403": "#/components/responses/Forbidden",
        "404": "#/components/responses/UniformNotFound",
        "409": "#/components/responses/DispatchAssignmentConflict",
        # AI05-DECLARE-EMITTED-ERRORS: identity resolution and the tenant middleware emit it.
        "503": "#/components/responses/ServiceUnavailable",
    }
    actual_responses = {str(status): response for status, response in assign["responses"].items()}
    if list(actual_responses) != ["201", "401", "403", "404", "409", "503"]:
        errors.append(f"DSP-002 response status matrix drift: {list(actual_responses)}")
    if (
        actual_responses.get("201", {})
        .get("content", {})
        .get("application/json", {})
        .get("schema", {})
        .get("$ref")
        != "#/components/schemas/Assignment"
    ):
        errors.append("DSP-002 201 response schema drift")
    actual_problem_refs = {
        status: actual_responses.get(status, {}).get("$ref")
        for status in expected_responses
    }
    if actual_problem_refs != expected_responses:
        errors.append(f"DSP-002 problem response refs drift: {actual_problem_refs}")
    if (
        assign.get("x-authorization-precedence")
        != "shape-validation-then-capability-before-persisted-state"
    ):
        errors.append("DSP-002 authorization precedence drift")
    if assign.get("x-shape-validation") != "invalid-request-without-productive-transaction":
        errors.append("DSP-002 request-shape validation precedence drift")
    if assign.get("x-capability-protected-state") != [
        "idempotency_lock",
        "idempotency_record",
        "replay_evidence",
        "order_packages",
        "driver_profile_documents",
    ]:
        errors.append("DSP-002 capability-protected state drift")
    if assign.get("x-authorized-visibility-plan") != [
        "order_packages",
        "driver_profile_documents",
    ]:
        errors.append("DSP-002 non-enumerable visibility plan drift")
    if (
        assign.get("x-non-enumeration")
        != "structural-postgresql-no-artificial-delay"
    ):
        errors.append("DSP-002 non-enumeration mechanism drift")

    assignment_request = api["components"]["schemas"]["CreateAssignmentRequest"]
    if assignment_request.get("additionalProperties") is not False:
        errors.append("DSP-002 request must reject undeclared properties")
    assignment_type = assignment_request["properties"]["assignment_type"]
    if assignment_type.get("enum") != ["OWN", "EXTERNAL", "ALLY_CAPACITY"]:
        errors.append("DSP-002 global assignment_type enum drift")
    if assignment_type.get("x-dsp-002-enabled-values") != ["OWN"]:
        errors.append("DSP-002 enabled assignment_type values drift")
    if assignment_type.get("x-reserved-for") != {
        "EXTERNAL": "EXT-001",
        "ALLY_CAPACITY": "ALY-004",
    }:
        errors.append("DSP-002 reserved assignment_type ownership drift")
    route_id = assignment_request["properties"]["route_id"]
    if route_id.get("type") != ["string", "null"] or route_id.get("format") != "uuid":
        errors.append("DSP-002 route_id must remain nullable UUID")
    if route_id.get("x-dsp-002-support") != "omitted-or-null-only":
        errors.append("DSP-002 route_id incremental support drift")

    dispatch_conflict = api["components"]["schemas"]["DispatchAssignmentConflictProblem"]
    if dispatch_conflict["properties"]["code"].get("enum") != [
        "INVALID_REQUEST",
        "CONFLICT",
        "DRIVER_INELIGIBLE",
        "DRIVER_DOCUMENT_EXPIRED",
    ]:
        errors.append("DSP-002 safe conflict-code set drift")
    checks.append(
        "DSP-002: shape validation, capability-before-state, structural visibility and 201/401/403/404/409/503 contract"
    )

    product = parsed["specs/AI-02_PRODUCT_CONTRACT.yaml"]
    domain = parsed["specs/AI-04_DOMAIN_MODEL.yaml"]
    signalr = parsed["contracts/AI-12_SIGNALR_CONTRACT.yaml"]
    sql = (ROOT / "database/AI-06_SCHEMA.sql").read_text(encoding="utf-8")
    role_sql = (ROOT / "database/AI-18_DATABASE_ROLE_MODEL.sql").read_text(encoding="utf-8")

    statuses = domain["order_state_machine"]["statuses"]
    status_match = re.search(
        r"status text NOT NULL CHECK \(status IN \(([^)]*'CANCELLED'[^)]*)\)\),\n  subtotal_cents",
        sql,
        re.S,
    )
    sql_statuses = re.findall(r"'([^']+)'", status_match.group(1)) if status_match else []
    api_statuses = api["components"]["schemas"]["OrderStatus"]["enum"]
    if not (statuses == product["authoritative_statuses"] == sql_statuses == api_statuses):
        errors.append("Internal order status drift")
    checks.append("Internal order statuses: 17 consistent")

    public_contract = domain["public_tracking_contract"]
    mapping = public_contract["internal_to_public"]
    map_match = re.search(
        r"FUNCTION security\.map_public_order_status[\s\S]*?SELECT CASE p_status([\s\S]*?)ELSE NULL", sql
    )
    sql_map = dict(re.findall(r"WHEN '([^']+)' THEN '([^']+)'", map_match.group(1))) if map_match else {}
    if set(mapping) != set(statuses):
        errors.append("Public status mapping does not cover exactly the internal statuses")
    if sql_map != mapping:
        errors.append("SQL public status mapping drift")
    if signalr["events"]["PublicOrderStatusChanged"]["public_status_enum"] != public_contract["public_statuses"]:
        errors.append("SignalR public status enum drift")
    if api["components"]["schemas"]["PublicOrderStatus"]["enum"] != public_contract["public_statuses"]:
        errors.append("OpenAPI public status enum drift")
    checks.append("Public status mapping: 17 contract/SQL/SignalR/OpenAPI entries consistent")

    tables = set(re.findall(r"CREATE TABLE\s+([a-z_]+\.[a-z_]+)", sql, re.I))
    references = re.findall(r"REFERENCES\s+([a-z_]+\.[a-z_]+)", sql, re.I)
    missing_tables = sorted(set(references) - tables)
    if missing_tables:
        errors.append(f"Missing FK target tables: {missing_tables}")
    checks.append(f"SQL tables: {len(tables)}; foreign-key targets resolved")

    required_sql = [
        "CREATE SCHEMA IF NOT EXISTS extensions",
        "CREATE EXTENSION IF NOT EXISTS postgis;",
        "CREATE EXTENSION IF NOT EXISTS pgcrypto WITH SCHEMA extensions;",
        "extensions.digest(pg_catalog.convert_to(p_token,'UTF8'),'sha256')",
        "CREATE TABLE orders.order_acceptances",
        "public_event_code text CHECK",
        "driver_position_id uuid NOT NULL UNIQUE",
        "lease_token uuid",
        "lease_expires_at timestamptz",
    ]
    for fragment in required_sql:
        if fragment not in sql:
            errors.append(f"Missing SQL contract: {fragment}")
    location_table = re.search(r"CREATE TABLE platform\.location_outbox_events \(([\s\S]*?)\n\);", sql)
    if location_table and "REFERENCES drivers.driver_positions" in location_table.group(1):
        errors.append("Location outbox foreign key still present")
    lifecycle = [
        "claim_outbox",
        "settle_outbox",
        "requeue_stale_outbox",
        "purge_outbox",
        "claim_location_outbox",
        "settle_location_outbox",
        "requeue_stale_location_outbox",
        "purge_location_outbox",
    ]
    for function in lifecycle:
        if f"FUNCTION security.{function}" not in sql:
            errors.append(f"Missing SQL function: {function}")
        if f"FUNCTION security.{function}" not in role_sql:
            errors.append(f"Missing role-model function binding: {function}")
    checks.append("SQL runtime hardening: extensions, acceptance, leases and eight lifecycle functions present")

    purge_contracts = {
        "purge_outbox": "platform.outbox_events",
        "purge_location_outbox": "platform.location_outbox_events",
    }
    for function, table in purge_contracts.items():
        function_match = re.search(
            rf"CREATE OR REPLACE FUNCTION security\.{function}\([\s\S]*?AS \$\$([\s\S]*?)END \$\$;",
            sql,
        )
        if not function_match:
            errors.append(f"Missing purge body: {function}")
            continue
        body = function_match.group(1)
        if "FOR UPDATE" in body or "SKIP LOCKED" in body:
            errors.append(f"{function} still requires UPDATE privilege for candidate locking")
        if f"DELETE FROM {table} o" not in body:
            errors.append(f"{function} does not delete from its canonical lane")
        if "o.status='PROCESSED'" not in body or "o.status='DEAD'" not in body:
            errors.append(f"{function} does not recheck terminal state in the DELETE target")
        if "o.processed_at < p_processed_before" not in body:
            errors.append(f"{function} does not recheck the processed cutoff in the DELETE target")
        if "COALESCE(o.processed_at,o.created_at) < p_dead_before" not in body:
            errors.append(f"{function} does not recheck the dead cutoff in the DELETE target")

    if "GRANT SELECT,DELETE ON platform.outbox_events,platform.location_outbox_events TO paqueteria_maintenance;" not in role_sql:
        errors.append("Maintenance no longer has the exact SELECT/DELETE outbox grant")
    if re.search(r"GRANT[^;]*UPDATE[^;]*TO paqueteria_maintenance", role_sql, re.S):
        errors.append("Maintenance was granted UPDATE contrary to ADR-030")
    checks.append("Purge remediation: target predicates rechecked; maintenance remains SELECT/DELETE without row locking")

    for line_number, line in enumerate(sql.splitlines(), start=1):
        stripped = line.strip()
        if re.match(r"^[a-z_][a-z0-9_]*_cents[a-z0-9_]*\s+", stripped):
            if " bigint" not in f" {stripped}":
                errors.append(f"Non-bigint cents column at SQL line {line_number}: {stripped}")
    bad_money: list[str] = []

    def inspect_money(value: Any, path: tuple[str, ...] = ()) -> None:
        if isinstance(value, dict):
            for key, child in value.items():
                if isinstance(child, dict) and "_cents" in key:
                    if not (child.get("type") == "integer" and child.get("format") == "int64"):
                        bad_money.append("/".join(path + (key,)))
                inspect_money(child, path + (key,))
        elif isinstance(value, list):
            for index, child in enumerate(value):
                inspect_money(child, path + (str(index),))

    inspect_money(api)
    if bad_money:
        errors.append(f"OpenAPI cents properties not int64: {bad_money}")
    checks.append("Money: SQL bigint cents and OpenAPI int64")

    required_roles = [
        "REVOKE SELECT,UPDATE,DELETE ON platform.outbox_events,platform.location_outbox_events",
        "GRANT INSERT ON platform.outbox_events,platform.location_outbox_events",
        "paqueteria_outbox_executor",
        "paqueteria_maintenance",
        "orders.order_acceptances",
        "REVOKE CREATE ON SCHEMA public",
        "GRANT USAGE ON SCHEMA public",
        "ALTER FUNCTION security.purge_outbox",
        "ALTER FUNCTION security.settle_outbox",
        "ALTER FUNCTION security.map_public_order_status",
        "ALTER TABLE %I.%I OWNER TO paqueteria_migrator",
    ]
    for fragment in required_roles:
        if fragment not in role_sql:
            errors.append(f"Missing role-model contract: {fragment}")
    # ADR-034, OPS-003-CLEANUP-ROLE, REG-001 and BFF-SESSION-TABLE-SHAPE: the only column-level UPDATE
    # grants are the lifecycle executor's finalized_at grant, the cleanup executor's upload-session status
    # grant, the registration executor's organization status and membership is_default grants and the
    # session executor's revocation grant; any other spelling or grantee is the legacy direct runtime
    # UPDATE grant returning.
    column_update_grants = [
        " ".join(statement.split())
        for statement in re.findall(r"GRANT[^;]*\bUPDATE\s*\([^;]*;", role_sql)
    ]
    if column_update_grants != [
        "GRANT UPDATE (finalized_at) ON orders.orders TO paqueteria_lifecycle_executor;",
        "GRANT UPDATE (status,updated_at) ON custody.proof_upload_sessions TO paqueteria_cleanup_executor;",
        "GRANT UPDATE (status) ON organizations.organizations TO paqueteria_registration_executor;",
        "GRANT UPDATE (is_default) ON organizations.organization_memberships TO paqueteria_registration_executor;",
        "GRANT UPDATE (status,expires_at,accepted_user_id,accepted_at,revoked_at) ON organizations.pending_memberships TO paqueteria_registration_executor;",
        "GRANT UPDATE (ticket_ciphertext,revoked_at) ON identity.bff_sessions TO paqueteria_session_executor;",
    ] + MASTER_DATA_UPDATE_GRANTS + [
        # NTF-RECIPIENT-NOTICE-RECEIPTS-2026-10-25: declared (comments of recipient notices step 3), issued by the lane.
        statement for statement in RECEIPT_EXECUTOR_GRANTS if statement.startswith("GRANT UPDATE (")
    ]:
        errors.append(
            f"Column UPDATE grants differ from the ADR-034, OPS-003, REG-001 and BFF session grants: {column_update_grants}"
        )
    # Exact grant sets for both dedicated executors, including any multi-grantee GRANT that names them.
    errors.extend(executor_grant_errors(role_sql))
    for fragment in [
        "CREATE ROLE paqueteria_lifecycle_executor NOLOGIN BYPASSRLS;",
        "REVOKE paqueteria_lifecycle_executor FROM paqueteria_app, paqueteria_worker, paqueteria_realtime;",
    ]:
        if fragment not in role_sql:
            errors.append(f"Missing lifecycle executor contract: {fragment}")
    if re.search(r"GRANT\s+paqueteria_lifecycle_executor\s+TO", role_sql):
        errors.append("Lifecycle executor membership granted contrary to ADR-034")
    if not (ROOT / "docs/adr/ADR-034_ORDER_LIFECYCLE_FINALIZATION_EXECUTOR.md").is_file():
        errors.append("ADR-034 lifecycle executor decision is missing")
    checks.append("Lifecycle executor: dedicated NOLOGIN role, column-limited grants, no runtime membership")
    for fragment in [
        "CREATE ROLE paqueteria_cleanup_executor NOLOGIN BYPASSRLS;",
        "REVOKE paqueteria_cleanup_executor FROM paqueteria_app, paqueteria_worker, paqueteria_realtime;",
        "OPS-003-CLEANUP-ROLE",
    ]:
        if fragment not in role_sql:
            errors.append(f"Missing cleanup executor contract: {fragment}")
    if re.search(r"GRANT\s+paqueteria_cleanup_executor\s+TO", role_sql):
        errors.append("Cleanup executor membership granted contrary to OPS-003-CLEANUP-ROLE")
    checks.append("Cleanup executor: dedicated NOLOGIN role, column-limited grants, no runtime membership")
    # REG-001 (AUTH-OPEN-REGISTRATION): the registration executor owns the only pre-tenant and
    # cross-tenant registration writes; it is never granted to a runtime role.
    for fragment in [
        "CREATE ROLE paqueteria_registration_executor NOLOGIN BYPASSRLS;",
        "REVOKE paqueteria_registration_executor FROM paqueteria_app, paqueteria_worker, paqueteria_realtime;",
        "AUTH-OPEN-REGISTRATION",
        "security.register_identity_subject(text,uuid)",
        "security.create_self_service_organization(uuid,uuid,uuid,uuid,text,text,text,text)",
        "security.list_own_organization_applications(uuid)",
        "security.list_pending_ally_organizations(uuid,uuid,integer)",
        "security.decide_ally_organization(uuid,uuid,uuid,boolean,text)",
        "security.add_pending_membership(uuid,uuid,uuid,bytea,integer,text,text,text)",
        "security.renew_pending_membership(uuid,uuid,uuid,text,text)",
        "security.revoke_pending_membership(uuid,uuid,uuid,text,text)",
        "security.apply_pending_memberships(text,bytea[],integer[])",
        "REVOKE INSERT,UPDATE,DELETE ON organizations.pending_memberships FROM paqueteria_app;",
        "REVOKE ALL ON organizations.pending_memberships FROM paqueteria_worker;",
    ]:
        if fragment not in role_sql:
            errors.append(f"Missing registration executor contract: {fragment}")
    if re.search(r"GRANT\s+paqueteria_registration_executor\s+TO", role_sql):
        errors.append("Registration executor membership granted contrary to REG-001")
    for fragment in [
        "CHECK (status IN ('ACTIVE','PENDING_APPROVAL','SUSPENDED','CLOSED'))",
        "ADD COLUMN self_service_creator_user_id uuid REFERENCES identity.users(id);",
        "WHERE self_service_creator_user_id IS NOT NULL AND status <> 'CLOSED';",
        "CREATE TABLE organizations.pending_memberships (",
        "CONSTRAINT pending_memberships_email_hmac_ck CHECK (octet_length(email_hmac)=32)",
        "CREATE POLICY pending_memberships_tenant ON organizations.pending_memberships",
    ]:
        if fragment not in sql:
            errors.append(f"Missing REG-001 schema contract: {fragment}")
    checks.append("Registration executor: dedicated NOLOGIN role, exact column grants, one open self-service organization per creator")
    errors.extend(bff_session_errors(sql, role_sql))
    # MDM-001-OPERATOR-LOADER: master data is written only through the executor-owned loader function,
    # executable only by the operator grantee; neither role is ever granted to a runtime role.
    for fragment in [
        "CREATE ROLE paqueteria_master_data_executor NOLOGIN BYPASSRLS;",
        "CREATE ROLE paqueteria_master_data_loader NOLOGIN NOBYPASSRLS;",
        "REVOKE paqueteria_master_data_executor FROM paqueteria_app, paqueteria_worker, paqueteria_realtime;",
        "REVOKE paqueteria_master_data_loader FROM paqueteria_app, paqueteria_worker, paqueteria_realtime;",
        "MDM-001-OPERATOR-LOADER",
        "security.load_master_data(uuid,uuid,json,bytea,boolean)",
        "search_path=pg_catalog, pg_temp",
        "REVOKE ALL ON platform.master_data_deployment_gate FROM paqueteria_app, paqueteria_worker;",
        "CREATE POLICY master_data_deployment_gate_migrator ON platform.master_data_deployment_gate\n  TO paqueteria_migrator USING (true) WITH CHECK (true);",
        "platform-operator capability, not a tenant boundary",
        "REVOKE INSERT,UPDATE,DELETE ON locations.cities FROM paqueteria_app,paqueteria_worker;",
    ]:
        if fragment not in role_sql:
            errors.append(f"Missing master data loader contract: {fragment}")
    if re.search(r"GRANT\s+paqueteria_master_data_(executor|loader)\s+TO", role_sql):
        errors.append("Master data role membership granted contrary to MDM-001-OPERATOR-LOADER")
    if re.search(r"GRANT[^;]*load_master_data[^;]*;", SQL_LINE_COMMENT.sub("", role_sql)):
        errors.append("The master data loader function is granted by its lane, not by AI-18")
    for fragment in [
        "CREATE TABLE platform.master_data_deployment_gate (",
        "ALTER TABLE platform.master_data_deployment_gate ENABLE ROW LEVEL SECURITY;",
        "ALTER TABLE platform.master_data_deployment_gate FORCE ROW LEVEL SECURITY;",
    ]:
        if fragment not in sql:
            errors.append(f"Missing master data deployment gate (GATE-007) contract in AI-06: {fragment}")
    if re.search(r"CREATE\s+POLICY[^;]*ON\s+platform\.master_data_deployment_gate\b", SQL_LINE_COMMENT.sub("", sql)):
        errors.append("The deployment gate policy belongs to AI-18 (it names paqueteria_migrator), not AI-06")
    checks.append("Master data loader: executor-owned function, operator-only EXECUTE, exact column grants, GATE-007 marker")
    errors.extend(operator_outbox_errors(sql, role_sql))
    checks.append("Operator outbox executor: dedicated NOLOGIN role, exact column grants, lane-granted API-only functions")
    errors.extend(auto_close_errors(role_sql))
    checks.append("Auto-close executor: dedicated NOLOGIN role, two column grants, lane-granted Worker-only discovery function")
    errors.extend(retention_errors(role_sql))
    checks.append("Retention executor: dedicated NOLOGIN role, one column grant, lane-granted Worker-only discovery function")
    errors.extend(realtime_dispatcher_errors(role_sql))
    checks.append("Realtime dispatcher role: dedicated NOLOGIN NOBYPASSRLS runtime role, no AI-18 grant, lane-granted lease-token functions")
    errors.extend(receipt_executor_errors(sql, role_sql))
    checks.append("Receipt executor: dedicated NOLOGIN role granted to no one, no AI-18 grant, exact declared column grants, lane-installed store")
    checks.append("BFF session store: pre-tenant table, session executor grants only, function-only runtime access")
    # D8-OUTBOX-LANE-DISPATCH: the DISPATCH lane is installed after the baseline by a module lane, so
    # the role model records its contract; it must never grant the lane to anyone but the Worker.
    for fragment in [
        "security.claim_dispatch_outbox(text,integer,interval)",
        "security.requeue_stale_dispatch_outbox(interval,integer,integer)",
        "dispatch.order-status-reaction-requested -> DISPATCH",
        "owned by paqueteria_outbox_executor",
    ]:
        if fragment not in role_sql:
            errors.append(f"Missing D8 DISPATCH lane contract: {fragment}")
    if re.search(r"GRANT[^;]*_dispatch_outbox[^;]*TO\s+(?!paqueteria_worker\b)", role_sql):
        errors.append("D8 DISPATCH lane functions granted beyond paqueteria_worker")
    checks.append("D8 DISPATCH lane: executor-owned claim/requeue, Worker-only EXECUTE")
    runtime_grant_block = re.search(r"-- Runtime table grants[\s\S]*?END \$\$;", role_sql)
    if runtime_grant_block and "'platform'" in runtime_grant_block.group(0):
        errors.append("platform remains in broad runtime grants")
    checks.append("Role model: ownership normalized; outbox access function-only; maintenance separated")

    runtime = parsed["specs/AI-24_RUNTIME_HARDENING_CONTRACT.yaml"]
    token_vector = runtime["tracking_token"]["test_vector"]
    if hashlib.sha256(token_vector["token"].encode("utf-8")).hexdigest() != token_vector["sha256_hex"]:
        errors.append("Tracking token hash vector invalid")
    acceptance_vector = runtime["legal_acceptance"]["test_vector"]
    if hashlib.sha256(acceptance_vector["canonical_utf8"].encode("utf-8")).hexdigest() != acceptance_vector["sha256_hex"]:
        errors.append("Legal acceptance canonical vector invalid")
    checks.append("Cryptographic test vectors recomputed successfully")

    gherkin = (ROOT / "tests/AI-09_ACCEPTANCE_TESTS.feature").read_text(encoding="utf-8")
    for feature in [
        "Extensiones y hash simétrico v0.6",
        "Lifecycle del outbox con lease v0.6",
        "Tracking público fail-closed v0.6",
        "Evidencia legal de aceptación v0.6",
        "Provisioning transaccional v0.6",
        "Dinero de 64 bits v0.6",
    ]:
        if feature not in gherkin:
            errors.append(f"Missing Gherkin feature: {feature}")
    checks.append("Acceptance tests include v0.6 runtime/security scenarios")

    if sql.count("$$") % 2 or role_sql.count("$$") % 2:
        errors.append("Unbalanced SQL dollar delimiters")
    checks.append("SQL dollar delimiters balanced")

    checksums_path = ROOT / "CHECKSUMS_SHA256.txt"
    checksum_entries = []
    for line in checksums_path.read_text(encoding="utf-8").splitlines():
        digest, relative = line.split("  ", maxsplit=1)
        checksum_entries.append((digest, relative))
        path = ROOT / relative
        if not path.exists():
            errors.append(f"Checksum file missing: {relative}")
            continue
        if hashlib.sha256(path.read_bytes()).hexdigest() != digest:
            errors.append(f"Checksum mismatch: {relative}")
    checks.append(f"Checksum entries checked: {len(checksum_entries)}")

    manifest_path = ROOT / "MANIFEST.json"
    if manifest_path.exists():
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        for entry in manifest.get("files", []):
            path = ROOT / entry["path"]
            if not path.exists():
                errors.append(f"Manifest file missing: {entry['path']}")
                continue
            digest = hashlib.sha256(path.read_bytes()).hexdigest()
            if digest != entry["sha256"]:
                errors.append(f"Manifest hash mismatch: {entry['path']}")
        checks.append(f"Manifest entries checked: {len(manifest.get('files', []))}")

    for check in checks:
        print(f"PASS: {check}")
    if errors:
        for error in errors:
            print(f"FAIL: {error}", file=sys.stderr)
        return 1
    print("VALIDATION_OK")
    return 0


if __name__ == "__main__":
    if sys.argv[1:] == ["--write-integrity"]:
        write_integrity()
        raise SystemExit(0)
    if sys.argv[1:]:
        print("Usage: validate_contracts.py [--write-integrity]", file=sys.stderr)
        raise SystemExit(2)
    raise SystemExit(main())
