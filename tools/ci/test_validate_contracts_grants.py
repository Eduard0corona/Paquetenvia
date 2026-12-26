"""Self-tests for the executor grant rules of docs/normative/v0.6/tools/validate_contracts.py.

The canonical AI-18 must satisfy the ADR-034, OPS-003-CLEANUP-ROLE and BFF-SESSION-TABLE-SHAPE grant
sets exactly, and any widening must fail validation, including a grant that names an executor next to
another grantee.
"""
from __future__ import annotations

import importlib.util
import pathlib
import sys
import unittest

REPOSITORY_ROOT = pathlib.Path(__file__).resolve().parents[2]
VALIDATOR_PATH = REPOSITORY_ROOT / "docs/normative/v0.6/tools/validate_contracts.py"
ROLE_MODEL_PATH = REPOSITORY_ROOT / "docs/normative/v0.6/database/AI-18_DATABASE_ROLE_MODEL.sql"
SCHEMA_PATH = REPOSITORY_ROOT / "docs/normative/v0.6/database/AI-06_SCHEMA.sql"


def load_validator():
    # The validator sits inside the hashed normative bundle; importing it must not leave a
    # __pycache__ directory there, or the manifest identity checks would see an undeclared file.
    previous = sys.dont_write_bytecode
    sys.dont_write_bytecode = True
    try:
        return _load_validator()
    finally:
        sys.dont_write_bytecode = previous


def _load_validator():
    spec = importlib.util.spec_from_file_location("validate_contracts", VALIDATOR_PATH)
    module = importlib.util.module_from_spec(spec)
    assert spec.loader is not None
    spec.loader.exec_module(module)
    return module


class ExecutorGrantRuleTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.validator = load_validator()
        cls.role_sql = ROLE_MODEL_PATH.read_text(encoding="utf-8")
        cls.schema_sql = SCHEMA_PATH.read_text(encoding="utf-8")

    def test_canonical_role_model_satisfies_both_executor_grant_sets(self) -> None:
        self.assertEqual([], self.validator.executor_grant_errors(self.role_sql))

    def test_operator_outbox_executor_contract_holds_and_any_widening_fails(self) -> None:
        self.assertEqual([], self.validator.operator_outbox_errors(self.schema_sql, self.role_sql))
        for widening in [
            "GRANT UPDATE (status) ON platform.outbox_events TO paqueteria_operator_outbox_executor;",
            "GRANT SELECT ON platform.outbox_events TO paqueteria_operator_outbox_executor;",
            "GRANT SELECT (payload) ON platform.outbox_events TO paqueteria_operator_outbox_executor;",
            "GRANT SELECT ON orders.orders TO paqueteria_app, paqueteria_operator_outbox_executor;",
            "GRANT paqueteria_operator_outbox_executor TO paqueteria_app;",
            "GRANT EXECUTE ON FUNCTION security.append_operator_order_outbox(uuid,uuid,jsonb,text,text,uuid,integer,jsonb,smallint,timestamptz,timestamptz) TO paqueteria_worker;",
        ]:
            with self.subTest(widening=widening):
                widened = self.role_sql + "\n" + widening + "\n"
                self.assertTrue(
                    self.validator.executor_grant_errors(widened)
                    or self.validator.operator_outbox_errors(self.schema_sql, widened)
                )
        missing = self.role_sql.replace(
            "GRANT SELECT (org_id,action,entity_type,entity_id,payload_redacted) ON platform.audit_logs TO paqueteria_operator_outbox_executor;",
            "",
        )
        self.assertTrue(self.validator.executor_grant_errors(missing))

    def test_auto_close_executor_contract_holds_and_any_widening_fails(self) -> None:
        """ORD-AUTO-CLOSE-2026-10-10: two column reads, no write, no membership, lane-granted function."""
        self.assertEqual([], self.validator.auto_close_errors(self.role_sql))
        for widening in [
            "GRANT SELECT (id) ON orders.orders TO paqueteria_auto_close_executor;",
            "GRANT SELECT ON orders.orders TO paqueteria_auto_close_executor;",
            "GRANT UPDATE (status) ON orders.orders TO paqueteria_auto_close_executor;",
            "GRANT SELECT ON orders.order_events TO paqueteria_app, paqueteria_auto_close_executor;",
            "GRANT USAGE ON SCHEMA security TO paqueteria_auto_close_executor;",
            "GRANT paqueteria_auto_close_executor TO paqueteria_worker;",
            "GRANT EXECUTE ON FUNCTION security.list_auto_close_owner_organizations(uuid,integer) TO paqueteria_app;",
        ]:
            with self.subTest(widening=widening):
                widened = self.role_sql + "\n" + widening + "\n"
                self.assertTrue(
                    self.validator.executor_grant_errors(widened)
                    or self.validator.auto_close_errors(widened)
                )
        missing = self.role_sql.replace(
            "GRANT SELECT (owner_org_id,status) ON orders.orders TO paqueteria_auto_close_executor;", ""
        )
        self.assertNotEqual(missing, self.role_sql)
        self.assertTrue(
            any("differ from the contract" in error for error in self.validator.executor_grant_errors(missing))
        )

    def test_retention_executor_contract_holds_and_any_widening_fails(self) -> None:
        """RETENTION-DELETIONS-2026-12-26: one column read, no write, no membership, lane-granted function."""
        self.assertEqual([], self.validator.retention_errors(self.role_sql))
        for widening in [
            "GRANT SELECT (status) ON organizations.organizations TO paqueteria_retention_executor;",
            "GRANT SELECT ON organizations.organizations TO paqueteria_retention_executor;",
            "GRANT UPDATE (id) ON organizations.organizations TO paqueteria_retention_executor;",
            "GRANT DELETE ON locations.locations TO paqueteria_retention_executor;",
            "GRANT SELECT ON orders.orders TO paqueteria_app, paqueteria_retention_executor;",
            "GRANT USAGE ON SCHEMA security TO paqueteria_retention_executor;",
            "GRANT paqueteria_retention_executor TO paqueteria_worker;",
            "GRANT EXECUTE ON FUNCTION security.list_retention_organizations(uuid,integer) TO paqueteria_app;",
        ]:
            with self.subTest(widening=widening):
                widened = self.role_sql + "\n" + widening + "\n"
                self.assertTrue(
                    self.validator.executor_grant_errors(widened)
                    or self.validator.retention_errors(widened)
                )
        missing = self.role_sql.replace(
            "GRANT SELECT (id) ON organizations.organizations TO paqueteria_retention_executor;", ""
        )
        self.assertNotEqual(missing, self.role_sql)
        self.assertTrue(
            any("differ from the contract" in error for error in self.validator.executor_grant_errors(missing))
        )
        unrevoked = self.role_sql.replace(
            "REVOKE paqueteria_retention_executor FROM paqueteria_app, paqueteria_worker, paqueteria_realtime;",
            "REVOKE paqueteria_retention_executor FROM paqueteria_app, paqueteria_worker;",
        )
        self.assertNotEqual(unrevoked, self.role_sql)
        self.assertTrue(self.validator.retention_errors(unrevoked))
        login = self.role_sql.replace(
            "CREATE ROLE paqueteria_retention_executor NOLOGIN BYPASSRLS;",
            "CREATE ROLE paqueteria_retention_executor LOGIN BYPASSRLS;",
        )
        self.assertNotEqual(login, self.role_sql)
        self.assertTrue(self.validator.retention_errors(login))
        commented = self.role_sql + "\n-- GRANT SELECT ON orders.orders TO paqueteria_retention_executor;\n"
        self.assertEqual([], self.validator.retention_errors(commented))
        self.assertEqual([], self.validator.executor_grant_errors(commented))

    def test_realtime_dispatcher_role_contract_holds_and_any_baseline_grant_fails(self) -> None:
        """RTM-API-REALTIME-DISPATCHER-ROLE-2026-10-12: NOLOGIN NOBYPASSRLS, no AI-18 grant, never a group member."""
        self.assertEqual([], self.validator.realtime_dispatcher_errors(self.role_sql))
        for widening in [
            "GRANT EXECUTE ON FUNCTION security.claim_realtime_outbox(text,integer,interval) TO paqueteria_realtime;",
            "GRANT EXECUTE ON FUNCTION security.claim_notifications_outbox(text,integer,interval) TO paqueteria_worker, paqueteria_realtime;",
            "GRANT SELECT ON orders.orders TO paqueteria_app, paqueteria_realtime;",
            "GRANT SELECT ON platform.outbox_events TO paqueteria_realtime;",
            "GRANT USAGE ON SCHEMA platform TO paqueteria_realtime;",
            "GRANT paqueteria_worker TO paqueteria_realtime;",
            "GRANT paqueteria_realtime TO paqueteria_app;",
            "GRANT paqueteria_realtime TO paqueteria_worker;",
            "ALTER FUNCTION security.settle_outbox(uuid,uuid,text,text,timestamptz) OWNER TO paqueteria_realtime;",
        ]:
            with self.subTest(widening=widening):
                widened = self.role_sql + "\n" + widening + "\n"
                self.assertTrue(self.validator.realtime_dispatcher_errors(widened))
        bypass = self.role_sql.replace(
            "CREATE ROLE paqueteria_realtime NOLOGIN NOBYPASSRLS;", "CREATE ROLE paqueteria_realtime NOLOGIN BYPASSRLS;"
        )
        self.assertNotEqual(bypass, self.role_sql)
        self.assertTrue(self.validator.realtime_dispatcher_errors(bypass))
        unrevoked = self.role_sql.replace(
            "REVOKE paqueteria_realtime FROM paqueteria_app, paqueteria_worker, paqueteria_bootstrap;", ""
        )
        self.assertNotEqual(unrevoked, self.role_sql)
        self.assertTrue(self.validator.realtime_dispatcher_errors(unrevoked))
        # The privileged roles are revoked from paqueteria_realtime too, like from the API and Worker runtime roles.
        privileged_unrevoked = self.role_sql.replace(
            "paqueteria_maintenance\n  FROM paqueteria_app, paqueteria_worker, paqueteria_realtime;",
            "paqueteria_maintenance\n  FROM paqueteria_app, paqueteria_worker;",
        )
        self.assertNotEqual(privileged_unrevoked, self.role_sql)
        self.assertTrue(self.validator.realtime_dispatcher_errors(privileged_unrevoked))
        executor_unrevoked = self.role_sql.replace(
            "REVOKE paqueteria_auto_close_executor FROM paqueteria_app, paqueteria_worker, paqueteria_realtime;",
            "REVOKE paqueteria_auto_close_executor FROM paqueteria_app, paqueteria_worker;",
        )
        self.assertNotEqual(executor_unrevoked, self.role_sql)
        self.assertTrue(self.validator.auto_close_errors(executor_unrevoked))
        commented = self.role_sql + "\n-- GRANT SELECT ON orders.orders TO paqueteria_realtime;\n"
        self.assertEqual([], self.validator.realtime_dispatcher_errors(commented))

    def test_receipt_executor_contract_holds_and_any_widening_fails(self) -> None:
        """NTF-RECIPIENT-NOTICE-RECEIPTS-2026-10-25: NOLOGIN BYPASSRLS, granted to no one, no AI-18 grant, and the
        declared step 3 grants are exactly the column-limited set plus EXECUTE on the status-changed writer (O5)."""
        self.assertEqual([], self.validator.receipt_executor_errors(self.schema_sql, self.role_sql))
        for widening in [
            "GRANT SELECT ON notifications.notifications TO paqueteria_notification_receipt_executor;",
            "GRANT INSERT ON platform.outbox_events TO paqueteria_notification_receipt_executor;",
            "GRANT SELECT ON orders.orders TO paqueteria_app, paqueteria_notification_receipt_executor;",
            "GRANT paqueteria_notification_receipt_executor TO paqueteria_app;",
            "GRANT paqueteria_notification_receipt_executor TO paqueteria_worker;",
            "ALTER TABLE notifications.recipient_opt_outs OWNER TO paqueteria_notification_receipt_executor;",
        ]:
            with self.subTest(widening=widening):
                widened = self.role_sql + "\n" + widening + "\n"
                self.assertTrue(self.validator.receipt_executor_errors(self.schema_sql, widened))
        # A widened declaration (a commented grant of the step) fails too: the declared set is exact.
        declared_widening = self.role_sql.replace(
            "--      GRANT SELECT (id,owner_org_id,channel,status,provider_reference,version,attempts) ON notifications.notifications",
            "--      GRANT SELECT (id,owner_org_id,channel,status,provider_reference,version,attempts,recipient_ciphertext) ON notifications.notifications",
        )
        self.assertNotEqual(declared_widening, self.role_sql)
        self.assertTrue(self.validator.receipt_executor_errors(self.schema_sql, declared_widening))
        bypass = self.role_sql.replace(
            "CREATE ROLE paqueteria_notification_receipt_executor NOLOGIN BYPASSRLS;",
            "CREATE ROLE paqueteria_notification_receipt_executor LOGIN BYPASSRLS;",
        )
        self.assertNotEqual(bypass, self.role_sql)
        self.assertTrue(self.validator.receipt_executor_errors(self.schema_sql, bypass))
        unrevoked = self.role_sql.replace(
            "REVOKE paqueteria_notification_receipt_executor FROM paqueteria_app, paqueteria_worker, paqueteria_realtime;",
            "",
        )
        self.assertNotEqual(unrevoked, self.role_sql)
        self.assertTrue(self.validator.receipt_executor_errors(self.schema_sql, unrevoked))
        installed_by_baseline = self.schema_sql + "\nCREATE TABLE notifications.recipient_auto_replies (id uuid);\n"
        self.assertTrue(self.validator.receipt_executor_errors(installed_by_baseline, self.role_sql))
        commented = self.role_sql + "\n-- GRANT SELECT ON orders.orders TO paqueteria_notification_receipt_executor;\n"
        self.assertEqual([], self.validator.receipt_executor_errors(self.schema_sql, commented))

    def test_multi_grantee_grants_fail_for_either_executor(self) -> None:
        for widening in [
            "GRANT SELECT ON orders.order_events TO paqueteria_app, paqueteria_cleanup_executor;",
            "GRANT SELECT ON platform.audit_logs TO paqueteria_cleanup_executor,paqueteria_worker;",
            "GRANT INSERT ON orders.orders TO paqueteria_worker, paqueteria_lifecycle_executor;",
            "GRANT USAGE ON SCHEMA dispatch\n  TO paqueteria_app,\n     paqueteria_lifecycle_executor;",
            "GRANT SELECT ON identity.users TO paqueteria_app, paqueteria_session_executor;",
            "GRANT DELETE ON identity.bff_sessions TO paqueteria_worker,paqueteria_session_executor;",
        ]:
            with self.subTest(widening=widening):
                errors = self.validator.executor_grant_errors(self.role_sql + "\n" + widening + "\n")
                self.assertTrue(
                    any("outside its contract" in error for error in errors),
                    f"widening was not detected: {errors}",
                )

    def test_widening_by_role_membership_or_grant_option_fails(self) -> None:
        for widening in [
            "GRANT paqueteria_worker TO paqueteria_cleanup_executor;",
            "GRANT DELETE ON custody.proof_upload_sessions TO paqueteria_cleanup_executor WITH GRANT OPTION;",
        ]:
            with self.subTest(widening=widening):
                self.assertNotEqual(
                    [], self.validator.executor_grant_errors(self.role_sql + "\n" + widening + "\n")
                )

    def test_a_missing_contract_grant_fails(self) -> None:
        narrowed = self.role_sql.replace(
            "GRANT DELETE ON platform.idempotency_keys TO paqueteria_cleanup_executor;", ""
        )
        self.assertNotEqual(narrowed, self.role_sql)
        self.assertTrue(
            any("differ from the contract" in error for error in self.validator.executor_grant_errors(narrowed))
        )

    def test_commented_grants_are_not_counted(self) -> None:
        commented = self.role_sql + "\n-- GRANT SELECT ON orders.order_events TO paqueteria_cleanup_executor;\n"
        self.assertEqual([], self.validator.executor_grant_errors(commented))


class BffSessionContractRuleTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.validator = load_validator()
        cls.role_sql = ROLE_MODEL_PATH.read_text(encoding="utf-8")
        cls.schema_sql = SCHEMA_PATH.read_text(encoding="utf-8")

    def test_canonical_contracts_satisfy_the_bff_session_shape(self) -> None:
        self.assertEqual([], self.validator.bff_session_errors(self.schema_sql, self.role_sql))

    def test_a_widened_or_missing_session_executor_grant_fails(self) -> None:
        widened = self.role_sql + "\nGRANT DELETE ON identity.bff_sessions TO paqueteria_session_executor;\n"
        self.assertTrue(
            any("outside its contract" in error for error in self.validator.executor_grant_errors(widened))
        )
        narrowed = self.role_sql.replace(
            "GRANT INSERT (jti_hash,created_at,expires_at) ON identity.bff_logout_jtis TO paqueteria_session_executor;", ""
        )
        self.assertNotEqual(narrowed, self.role_sql)
        self.assertTrue(
            any("differ from the contract" in error for error in self.validator.executor_grant_errors(narrowed))
        )

    def test_runtime_or_cleanup_grants_on_the_table_fail(self) -> None:
        for widening in [
            "GRANT SELECT ON identity.bff_sessions TO paqueteria_app;",
            "GRANT SELECT (session_key_hash,expires_at,revoked_at) ON identity.bff_sessions TO paqueteria_cleanup_executor;",
            "GRANT EXECUTE ON FUNCTION security.resolve_bff_session(bytea) TO paqueteria_worker;",
            "GRANT SELECT ON identity.bff_logout_jtis TO paqueteria_app;",
            "GRANT DELETE ON identity.bff_logout_jtis TO paqueteria_cleanup_executor;",
            "GRANT EXECUTE ON FUNCTION security.register_bff_logout_jti(bytea,timestamptz) TO paqueteria_worker;",
            "GRANT paqueteria_session_executor TO paqueteria_app;",
        ]:
            with self.subTest(widening=widening):
                self.assertNotEqual(
                    [], self.validator.bff_session_errors(self.schema_sql, self.role_sql + "\n" + widening + "\n")
                )

    def test_a_tenant_policy_or_missing_force_rls_fails(self) -> None:
        for table in ["identity.bff_sessions", "identity.bff_logout_jtis"]:
            with self.subTest(table=table):
                with_policy = self.schema_sql + f"\nCREATE POLICY bff_tenant ON {table} USING (true);\n"
                self.assertNotEqual([], self.validator.bff_session_errors(with_policy, self.role_sql))
        without_jti_force = self.schema_sql.replace("ALTER TABLE identity.bff_logout_jtis FORCE ROW LEVEL SECURITY;", "")
        self.assertNotEqual(without_jti_force, self.schema_sql)
        self.assertNotEqual([], self.validator.bff_session_errors(without_jti_force, self.role_sql))
        without_force = self.schema_sql.replace("ALTER TABLE identity.bff_sessions FORCE ROW LEVEL SECURITY;", "")
        self.assertNotEqual(without_force, self.schema_sql)
        self.assertNotEqual([], self.validator.bff_session_errors(without_force, self.role_sql))


class MasterDataLoaderContractRuleTests(unittest.TestCase):
    """MDM-001-OPERATOR-LOADER: exact executor and operator-grantee grants, never a runtime membership."""

    @classmethod
    def setUpClass(cls) -> None:
        cls.validator = load_validator()
        cls.role_sql = ROLE_MODEL_PATH.read_text(encoding="utf-8")

    def test_canonical_role_model_satisfies_the_master_data_grant_sets(self) -> None:
        self.assertEqual(
            [],
            [error for error in self.validator.executor_grant_errors(self.role_sql) if "Master data" in error],
        )
        self.assertEqual(
            self.validator.MASTER_DATA_UPDATE_GRANTS,
            [grant for grant in self.validator.MASTER_DATA_EXECUTOR_GRANTS if grant.startswith("GRANT UPDATE")],
        )

    def test_a_widened_master_data_grant_fails(self) -> None:
        for widening in [
            "GRANT DELETE ON pricing.tariff_rules TO paqueteria_master_data_executor;",
            "GRANT UPDATE (amount_cents) ON pricing.tariff_rules TO paqueteria_master_data_executor;",
            "GRANT SELECT ON orders.orders TO paqueteria_app, paqueteria_master_data_executor;",
            "GRANT SELECT ON locations.service_areas TO paqueteria_master_data_loader;",
            "GRANT USAGE ON SCHEMA pricing TO paqueteria_worker,paqueteria_master_data_loader;",
        ]:
            with self.subTest(widening=widening):
                errors = self.validator.executor_grant_errors(self.role_sql + "\n" + widening + "\n")
                self.assertTrue(
                    any("outside its contract" in error for error in errors),
                    f"widening was not detected: {errors}",
                )

    def test_the_deployment_marker_grants_and_revoke_are_required(self) -> None:
        # GATE-007: the executor may only read the marker's two columns; runtime roles lose every privilege.
        widened = self.role_sql + "\nGRANT UPDATE (gate_007_closed) ON platform.master_data_deployment_gate TO paqueteria_master_data_executor;\n"
        self.assertTrue(
            any("outside its contract" in error for error in self.validator.executor_grant_errors(widened))
        )
        self.assertIn(
            "GRANT SELECT (deployment_class,gate_007_closed) ON platform.master_data_deployment_gate TO paqueteria_master_data_executor;",
            self.validator.MASTER_DATA_EXECUTOR_GRANTS,
        )
        self.assertIn(
            "REVOKE ALL ON platform.master_data_deployment_gate FROM paqueteria_app, paqueteria_worker;",
            self.role_sql,
        )

    def test_a_missing_master_data_grant_fails(self) -> None:
        narrowed = self.role_sql.replace(
            "GRANT UPDATE (active_to,status) ON pricing.tariff_rules TO paqueteria_master_data_executor;", ""
        )
        self.assertNotEqual(narrowed, self.role_sql)
        self.assertTrue(
            any("differ from the contract" in error for error in self.validator.executor_grant_errors(narrowed))
        )


if __name__ == "__main__":
    unittest.main()
