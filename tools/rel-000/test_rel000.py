#!/usr/bin/env python3
"""Focused false-green tests for the REL-000 validator."""

from __future__ import annotations

import argparse
import contextlib
import copy
import hashlib
import importlib.util
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
import io
import zipfile
from pathlib import Path
from typing import Any
from unittest.mock import patch


MODULE_PATH = Path(__file__).with_name("rel000.py")
SPEC = importlib.util.spec_from_file_location("rel000", MODULE_PATH)
assert SPEC and SPEC.loader
rel000 = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = rel000
SPEC.loader.exec_module(rel000)

RUNNER_PATH = Path(__file__).with_name("run_focused_tests.py")
RUNNER_SPEC = importlib.util.spec_from_file_location("run_focused_tests", RUNNER_PATH)
assert RUNNER_SPEC and RUNNER_SPEC.loader
focused_runner = importlib.util.module_from_spec(RUNNER_SPEC)
RUNNER_SPEC.loader.exec_module(focused_runner)


REPOSITORY_ROOT = Path(__file__).resolve().parents[2]
# SEC-2026-17 merged (#372) and is historical; its minimatch escape acceptance stayed active after
# SEC-2026-16 until SEC-2026-18 retired both acceptances. Replays of that window put them back
# (replay_before_sec_2026_18), so SEC_2026_17_ACTIVE_IDS names what such a replay carries after
# SEC-2026-16.
SEC_2026_17_ACTIVE_IDS = [rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ID]
# SEC-2026-18 merged (#379) and is historical, like both minimatch acceptances it retired (status
# MERGED, the pull requests that accepted them, #325 and #372). Only SEC-2026-08 stays active, and
# the checkout's fixture binds no remediation and no known advisory Issue.
SEC_2026_18_ACTIVE_IDS: list[str] = []
CHECKOUT_REMEDIATION_ISSUES: dict[str, int] = {}
CHECKOUT_KNOWN_ADVISORY_ISSUES: dict[str, int] = {}


def lockfile_before_sec_2026_17() -> bytes:
    """The pnpm lockfile SEC-2026-17 replaced (its authorized base, f944eecd)."""

    return subprocess.check_output(
        ["git", "show", f"{rel000.DOTNET_WEB_BASE_SHA}:apps/web/pnpm-lock.yaml"],
        cwd=REPOSITORY_ROOT,
    )


def lockfile_before_sec_2026_18() -> bytes:
    """The pnpm lockfile SEC-2026-18 replaced (its authorized base, 9bac80f4, SEC-2026-17's)."""

    return subprocess.check_output(
        ["git", "show", f"{rel000.MINIMATCH_FIX_BASE_SHA}:apps/web/pnpm-lock.yaml"],
        cwd=REPOSITORY_ROOT,
    )

# The fields a retirement adds to an authorization; a replay drops them again.
RETIREMENT_FIELDS = ("status", "validated_target_sha", "tracked_pull_request")


def replay_before_sec_2026_18(policy_value: dict[str, Any]) -> list[dict[str, Any]]:
    """Undo SEC-2026-18 in place and return the two minimatch acceptances it retired.

    SEC-2026-18 fixed both minimatch advisories and retired SEC-2026-16-MINIMATCH-GLOBPARTS-TRACKED
    and SEC-2026-17-MINIMATCH-ESCAPE-TRACKED (historical, status MERGED, the pull requests that
    accepted them). Every replay of the window in which they were active reproduces them as the
    active authorizations they were: without the retirement fields, right after SEC-2026-08,
    SEC-2026-16 first, and without SEC-2026-18, which the policy forbids beside them.
    """

    acceptance_ids = (rel000.MINIMATCH_KNOWN_ADVISORY_ID, rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ID)
    historical = policy_value["historical_remediations"]
    acceptances = [
        copy.deepcopy(next(item for item in historical if item["id"] == identifier))
        for identifier in acceptance_ids
    ]
    policy_value["historical_remediations"] = [
        item
        for item in historical
        if item["id"] not in (*acceptance_ids, rel000.MINIMATCH_FIX_REMEDIATION_ID)
    ]
    for acceptance in acceptances:
        for field in RETIREMENT_FIELDS:
            acceptance.pop(field, None)
    active = [
        item
        for item in policy_value["active_remediations"]
        if item["id"] != rel000.MINIMATCH_FIX_REMEDIATION_ID
    ]
    slot = [item["id"] for item in active].index(rel000.WEB_TRANSITIVE_REMEDIATION_ID) + 1
    active[slot:slot] = acceptances
    policy_value["active_remediations"] = active
    return acceptances


def policy_before_sec_2026_18(directory: Path) -> Path:
    """The committed policy as main carried it right before SEC-2026-18 (d933451d)."""

    value = json.loads((REPOSITORY_ROOT / rel000.REMEDIATION_POLICY_PATH).read_text(encoding="utf-8"))
    replay_before_sec_2026_18(value)
    path = directory / "policy-before-sec-2026-18.json"
    path.write_text(json.dumps(value), encoding="utf-8")
    return path


def reactivate_retired_braces(policy_value: dict[str, Any]) -> dict[str, Any]:
    """Put the retired braces acceptance back in its active slot, in place, and return it.

    GitHub withdrew GHSA-vfj7-8cjw-p6xm on 2026-10-23, so SEC-2026-10-BRACES-DOS-TRACKED is
    historical: ``status`` MERGED (PR #181, which accepted it, merged), ``tracked_pull_request``
    181 and ``validated_target_sha`` b66d83c4. Every replay of an authorization validated while
    it was active (#181 itself and SEC-2026-11 to SEC-2026-15) reproduces it as the active
    authorization it was: without the retirement fields, right after SEC-2026-08.
    """

    historical = policy_value["historical_remediations"]
    braces = copy.deepcopy(
        next(item for item in historical if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID)
    )
    policy_value["historical_remediations"] = [
        item for item in historical if item["id"] != rel000.BRACES_KNOWN_ADVISORY_ID
    ]
    for field in RETIREMENT_FIELDS:
        braces.pop(field, None)
    active = policy_value["active_remediations"]
    slot = [item["id"] for item in active].index(rel000.WEB_TRANSITIVE_REMEDIATION_ID) + 1
    active.insert(slot, braces)
    return braces


def policy_before_braces_retirement(directory: Path) -> Path:
    """The committed policy with braces still active, as it stood right before its retirement."""

    value = json.loads((REPOSITORY_ROOT / rel000.REMEDIATION_POLICY_PATH).read_text(encoding="utf-8"))
    reactivate_retired_braces(value)
    path = directory / "policy-before-braces-retirement.json"
    path.write_text(json.dumps(value), encoding="utf-8")
    return path


class Rel000FocusedTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-tests-")
        self.root = Path(self.temp.name)
        normative = rel000.load_normative(REPOSITORY_ROOT)
        selected, by_id = rel000.normative_items(normative)
        self.selected = copy.deepcopy(selected)
        self.by_id = copy.deepcopy(by_id)
        self.all_items = list(self.by_id.values())
        self.gates = copy.deepcopy(normative["gates"])
        self.item_evidence = {
            "items": [
                {
                    "id": item_id,
                    "implementation_status": "BLOCKED",
                    "implementation_commits_or_prs": [],
                    "implementation_paths": [],
                    "required_test_sources": [],
                    "authoritative_ci_jobs": [],
                    "rollback_reference": None,
                    "known_limitations": [],
                    "open_gates": ["Issue #5"] if item_id == "REL-000" else [],
                }
                for item_id in [item["id"] for item in self.selected]
            ]
        }
        self.job_results = {job: "success" for job in rel000.REQUIRED_JOBS}
        self.execution_results = []

    def tearDown(self) -> None:
        self.temp.cleanup()

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        self.assertEqual(
            "REL000_TECHNICAL_VALIDATION_FAILED",
            raised.exception.as_dict()["result"],
        )
        return raised.exception

    def validate_items(self, evidence=None, selected=None, by_id=None):
        return rel000.validate_item_evidence(
            self.root,
            selected or self.selected,
            by_id or self.by_id,
            evidence or self.item_evidence,
            "a" * 40,
            self.job_results,
            self.execution_results,
            ancestor_checker=lambda *_: True,
        )

    def normative_with_fin001(self, **changes):
        items = copy.deepcopy(self.all_items)
        fin001 = next(item for item in items if item["id"] == "FIN-001")
        fin001.update(changes)
        return {"backlog": {"items": items}}

    @staticmethod
    def execution_result(
        *,
        job="dotnet",
        project="tests/example.csproj",
        name="Example.Tests.required",
        category="Example",
        outcome="PASSED",
        executed=True,
        skipped=False,
        run_id="100",
    ):
        return {
            "job": job,
            "test_project": project,
            "fully_qualified_test_name": name,
            "category": category,
            "outcome": outcome,
            "executed": executed,
            "skipped": skipped,
            "duration": "00:00:00.100",
            "trx_or_result_digest": "1" * 64,
            "artifact_id": 1,
            "artifact_name": f"rel000-execution-{job}",
            "artifact_digest": "2" * 64,
            "content_digest": "3" * 64,
            "source_head_sha": "b" * 40,
            "tested_git_sha": "b" * 40,
            "base_main_sha": "a" * 40,
            "workflow_run_id": run_id,
            "workflow_run_attempt": "1",
        }

    def make_audit(self):
        high = {
            "GHSA-6gpp-xcg3-4w24",
            "GHSA-89xv-2m56-2m9x",
            "GHSA-f88m-g3jw-g9cj",
            "GHSA-m99w-x7hq-7vfj",
            "GHSA-mh99-v99m-4gvg",
            "GHSA-p9j2-gv94-2wf4",
        }
        advisories = []
        for advisory_id in sorted(rel000.EXPECTED_BASE_ADVISORIES):
            package = (
                "sharp"
                if advisory_id == rel000.ISSUE5_ADVISORY
                else "brace-expansion"
                if advisory_id == "GHSA-mh99-v99m-4gvg"
                else "next"
            )
            versions = (
                ["0.34.5"]
                if package == "sharp"
                else ["1.1.16", "5.0.7"]
                if package == "brace-expansion"
                else ["16.2.10"]
            )
            advisories.append(
                {
                    "advisory_id": advisory_id,
                    "package": package,
                    "installed_versions": versions,
                    "severity": "high" if advisory_id in high else "moderate",
                    "affected_range": "<=affected",
                    "patched_range": ">=patched",
                    "direct_or_transitive": "direct" if package == "next" else "transitive",
                    "dependency_path_count": 1,
                    "fix_available": True,
                    "fix_compatibility": (
                        "compatible_patch_available"
                        if package == "next"
                        else "requires_compatibility_assessment"
                    ),
                }
            )
        return {
            "command_executed": True,
            "command_exit_code": 1,
            "parse_succeeded": True,
            "totals": copy.deepcopy(rel000.EXPECTED_BASE_AUDIT_TOTALS),
            "advisories": advisories,
        }

    def make_security_inputs(self):
        issue5 = {
            "number": 5,
            "state": "OPEN",
            "title": "sharp",
            "url": "https://github.com/example/issues/5",
            "tracked_advisory_ids": [rel000.ISSUE5_ADVISORY],
        }
        additional = {
            "number": 30,
            "state": "OPEN",
            "title": rel000.ADDITIONAL_SECURITY_ISSUE_TITLE,
            "url": "https://github.com/example/issues/30",
            "tracked_advisory_ids": sorted(
                rel000.EXPECTED_BASE_ADVISORIES - {rel000.ISSUE5_ADVISORY}
            ),
        }
        clean = {
            "dependency_manifest_changed": False,
            "dependency_lockfile_changed": False,
            "dependency_diff_against_base": "CLEAN",
        }
        return issue5, additional, self.make_audit(), self.make_audit(), clean

    def make_remediation_inputs(
        self,
        remaining_ids=None,
        *,
        issue5_state="OPEN",
        issue30_state="OPEN",
    ):
        issue5, issue30, base, _, _ = self.make_security_inputs()
        issue5["state"] = issue5_state
        issue30["state"] = issue30_state
        remaining = {
            value.lower()
            for value in (
                remaining_ids
                if remaining_ids is not None
                else {rel000.ISSUE5_ADVISORY}
            )
        }
        branch_advisories = [
            copy.deepcopy(item)
            for item in base["advisories"]
            if item["advisory_id"].lower() in remaining
        ]
        totals = {
            severity: sum(item["severity"] == severity for item in branch_advisories)
            for severity in ("critical", "high", "moderate", "low")
        }
        totals["total"] = len(branch_advisories)
        branch = {
            "command_executed": True,
            "command_exit_code": 1 if branch_advisories else 0,
            "parse_succeeded": True,
            "totals": totals,
            "advisories": branch_advisories,
        }
        dependency_diff = {
            "dependency_manifest_changed": True,
            "dependency_lockfile_changed": True,
            "dependency_workspace_changed": True,
            "dependency_diff_against_base": "AUTHORIZED_SECURITY_REMEDIATION",
            "changed_dependency_files": sorted(rel000.SECURITY_REMEDIATION_DEPENDENCY_FILES),
            "lockfile_consistency_verified": True,
            "vulnerable_lock_versions": (
                ["sharp@0.34.5"]
                if rel000.ISSUE5_ADVISORY.lower() in remaining
                else []
            ),
        }
        return issue5, issue30, base, branch, dependency_diff

    def make_dependency_repo(self):
        root = self.root / "dependency-repo"
        web = root / "apps/web"
        web.mkdir(parents=True)
        package = {
            "name": "@paquetenvia/web",
            "private": True,
            "dependencies": {
                "next": "16.2.10",
                "react": "19.2.7",
                "react-dom": "19.2.7",
            },
            "devDependencies": {
                "eslint": "9.39.5",
                "eslint-config-next": "16.2.10",
            },
        }
        (web / "package.json").write_text(json.dumps(package, indent=2) + "\n", encoding="utf-8")
        (web / "pnpm-workspace.yaml").write_text(
            "overrides:\n  postcss: 8.5.21\n", encoding="utf-8"
        )
        (web / "pnpm-lock.yaml").write_text(
            "lockfileVersion: '9.0'\n"
            "importers:\n  .:\n    dependencies:\n      next:\n"
            "        specifier: 16.2.10\n        version: 16.2.10\n"
            "    devDependencies:\n      eslint-config-next:\n"
            "        specifier: 16.2.10\n        version: 16.2.10\n"
            "packages:\n  next@16.2.10:\n    resolution: {}\n"
            "  eslint-config-next@16.2.10:\n    resolution: {}\n"
            "  brace-expansion@1.1.16:\n    resolution: {}\n"
            "  brace-expansion@5.0.7:\n    resolution: {}\n"
            "  sharp@0.34.5:\n    resolution: {}\n",
            encoding="utf-8",
        )
        subprocess.run(["git", "init", "-q"], cwd=root, check=True)
        subprocess.run(["git", "config", "user.email", "rel000@example.invalid"], cwd=root, check=True)
        subprocess.run(["git", "config", "user.name", "REL-000 Tests"], cwd=root, check=True)
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "base"], cwd=root, check=True)
        base = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        package["dependencies"]["next"] = "16.2.11"
        package["devDependencies"]["eslint-config-next"] = "16.2.11"
        (web / "package.json").write_text(json.dumps(package, indent=2) + "\n", encoding="utf-8")
        (web / "pnpm-workspace.yaml").write_text(
            "overrides:\n"
            "  postcss: 8.5.21\n"
            "  \"brace-expansion@<1.1.17\": 1.1.17\n"
            "  \"brace-expansion@>=4.0.0 <5.0.8\": 5.0.8\n",
            encoding="utf-8",
        )
        (web / "pnpm-lock.yaml").write_text(
            "lockfileVersion: '9.0'\n"
            "importers:\n  .:\n    dependencies:\n      next:\n"
            "        specifier: 16.2.11\n        version: 16.2.11\n"
            "    devDependencies:\n      eslint-config-next:\n"
            "        specifier: 16.2.11\n        version: 16.2.11\n"
            "packages:\n  next@16.2.11:\n    resolution: {}\n"
            "  eslint-config-next@16.2.11:\n    resolution: {}\n"
            "  brace-expansion@1.1.17:\n    resolution: {}\n"
            "  brace-expansion@5.0.8:\n    resolution: {}\n"
            "  sharp@0.34.5:\n    resolution: {}\n",
            encoding="utf-8",
        )
        return root, base

    def make_cross_tenant(self):
        source = self.root / "cross-tenant-tests.txt"
        source.write_text(
            "\n".join(sorted(rel000.REQUIRED_CROSS_TENANT_CATEGORIES)),
            encoding="utf-8",
        )
        manifest = {
            "sources": [
                {
                    "evidence_id": evidence_id,
                    "job": "dotnet",
                    "test_project": "tests/example.csproj",
                    "fully_qualified_test_name": f"Example.Tests.{evidence_id}",
                    "category": evidence_id,
                    "expected_presence": True,
                    "source_path": source.name,
                    "source_match": evidence_id,
                }
                for evidence_id in sorted(rel000.REQUIRED_CROSS_TENANT_CATEGORIES)
            ]
        }
        self.execution_results = [
            self.execution_result(
                name=source["fully_qualified_test_name"],
                category=source["category"],
            )
            for source in manifest["sources"]
        ]
        return manifest

    def make_verified_item(self):
        for name in ("implementation.txt", "required-test.txt", "rollback.md"):
            (self.root / name).write_text(name, encoding="utf-8")
        evidence = copy.deepcopy(self.item_evidence)
        item = next(entry for entry in evidence["items"] if entry["id"] == "FND-001")
        item.update(
            {
                "implementation_status": "VERIFIED",
                "implementation_commits_or_prs": ["a" * 40],
                "implementation_paths": ["implementation.txt"],
                "required_test_sources": ["required-test.txt"],
                "authoritative_ci_jobs": ["dotnet"],
                "required_tests": [
                    {
                        "source_path": "required-test.txt",
                        "job": "dotnet",
                        "test_project": "tests/example.csproj",
                        "fully_qualified_test_name": "Example.Tests.required",
                        "category": "Example",
                    }
                ],
                "rollback_reference": "rollback.md#fnd-001",
            }
        )
        self.execution_results = [self.execution_result()]
        return evidence, item

    def make_ops001(self) -> Path:
        directory = self.root / "ops001"
        directory.mkdir()
        report = {
            "orders_planned": 20,
            "orders_created": 20,
            "orders_delivered": 20,
            "assignments_created": 20,
            "pickup_proofs_expected": 20,
            "pickup_proofs_completed": 20,
            "delivery_proofs_expected": 20,
            "delivery_proofs_completed": 20,
            "domain_events_expected": 180,
            "domain_events_persisted": 180,
            "missing_aggregate_versions": 0,
            "realtime_events_expected": 160,
            "realtime_events_matched": 160,
            "realtime_events_missing": 0,
            "realtime_events_unexpected": 0,
            "realtime_events_mismatched": 0,
            "realtime_observation_percent": 100,
            "audits_expected": 340,
            "audits_exactly_matched": 340,
            "audits_missing": 0,
            "audits_duplicated": 0,
            "audits_mismatched": 0,
            "secondary_tenant_rows": 0,
            "outbox_dead_expected": 1,
            "outbox_dead_actual": 1,
            "stale_recoveries": 1,
            "stale_lease_rejections": 1,
            "newer_message_processed_after_poison": True,
        }
        rel000.write_json(directory / "ops001-delivery-simulation.json", report)
        (directory / "delivery-simulation.trx").write_text(
            """<?xml version="1.0" encoding="utf-8"?>
<TestRun><Results>
<UnitTestResult testName="Two_consecutive_runs_deliver_twenty_orders_with_worker_recovery" outcome="Passed" />
<UnitTestResult testName="Cancellation_of_real_runner_releases_owned_resources_and_allows_next_run" outcome="Passed" />
</Results></TestRun>
""",
            encoding="utf-8",
        )
        return directory

    @staticmethod
    def passing_rollback_execution():
        return {
            "rollback_scenarios_expected": 14,
            "rollback_scenarios_executed": 14,
            "rollback_scenarios_passed": 14,
            "rollback_scenarios_failed": 0,
            "rollback_cleanup_verified": True,
            "foreign_targets_preserved": True,
            "successful_report_after_failure": False,
        }

    @staticmethod
    def append_only(prefix=""):
        return {
            f"{prefix}tables_expected": 4,
            f"{prefix}permission_checks_verified": 4,
            f"{prefix}triggers_verified": 4,
            f"{prefix}update_guards_verified": 4,
            f"{prefix}delete_guards_verified": 4,
            f"{prefix}trigger_failures_verified": 8,
            f"{prefix}permission_failures": 0,
            f"{prefix}rows_intact_verified": 8,
            f"{prefix}contract_sqlstate": "42501",
            f"{prefix}contract_message": "qualified_table_is_append_only",
        }

    def make_ops002(self) -> Path:
        directory = self.root / "ops002"
        directory.mkdir()
        report = {
            "result": "RESTORE_DRILL_PASSED",
            "observed_data_loss": 0,
            "current_guaranteed_rpo": "NOT_ESTABLISHED",
            "source_destroyed_before_restore": True,
            "target_was_clean": True,
            "baseline_assertions_passed": True,
            "module_migrations_asserted": True,
            "rls_assertions_passed": True,
            "append_only_assertions_passed": True,
            "object_integrity_passed": True,
            "plaintext_residue_detected": False,
            "redis_restored": False,
            "mailpit_restored": False,
            **self.append_only("append_only_"),
            "append_only_before_restart": self.append_only(),
            "append_only_after_restart": self.append_only(),
        }
        negative = {
            "required_checks": 70,
            "passed_checks": 70,
            "checks": [{"name": f"check_{index}", "passed": True} for index in range(70)],
        }
        rel000.write_json(directory / "ops002-restore-drill-report.json", report)
        rel000.write_json(directory / "ops002-negative-tests.json", negative)
        (directory / "backup.tar.gz.age").write_bytes(b"encrypted")
        return directory

    def make_artifact(self, run_id="100", tested="b" * 40):
        directory = self.root / f"artifact-{len(list(self.root.iterdir()))}"
        directory.mkdir()
        (directory / "data.json").write_text("{}\n", encoding="utf-8")
        trace = {
            "source_head_sha": tested,
            "tested_git_sha": tested,
            "base_main_sha": "a" * 40,
            "git_relationship": "same_commit",
        }
        rel000.create_provenance(
            directory,
            "artifact-name",
            run_id,
            "1",
            **trace,
        )
        return directory, trace

    # 1-8: exact P0 inventory, FIN-001 classification and evidence.
    def test_01_rel000_omitted(self):
        evidence = copy.deepcopy(self.item_evidence)
        evidence["items"] = [item for item in evidence["items"] if item["id"] != "REL-000"]
        self.assert_reason("P0_ITEM_MISSING", lambda: self.validate_items(evidence))

    def test_02_duplicate_p0_item(self):
        evidence = copy.deepcopy(self.item_evidence)
        evidence["items"].append(copy.deepcopy(evidence["items"][0]))
        self.assert_reason("P0_ITEM_DUPLICATED", lambda: self.validate_items(evidence))

    def test_03_unknown_p0_item(self):
        evidence = copy.deepcopy(self.item_evidence)
        evidence["items"][0]["id"] = "UNKNOWN-001"
        self.assert_reason("P0_ITEM_UNKNOWN", lambda: self.validate_items(evidence))

    def test_04_fin001_in_mvp0_fails(self):
        self.assert_reason(
            "FIN001_RELEASE_CLASSIFICATION_INVALID",
            lambda: rel000.normative_items(self.normative_with_fin001(release="MVP-0")),
        )

    def test_04b_fin001_in_other_release_fails(self):
        self.assert_reason(
            "FIN001_RELEASE_CLASSIFICATION_INVALID",
            lambda: rel000.normative_items(self.normative_with_fin001(release="MVP-2")),
        )

    def test_04c_fin001_without_p0_priority_fails(self):
        self.assert_reason(
            "FIN001_PRIORITY_INVALID",
            lambda: rel000.normative_items(self.normative_with_fin001(priority="P1")),
        )

    def test_04d_fin001_without_ext001_fails(self):
        self.assert_reason(
            "FIN001_DEPENDENCY_SET_INVALID",
            lambda: rel000.normative_items(
                self.normative_with_fin001(depends_on=["DSP-002", "RTE-001"])
            ),
        )

    def test_04e_fin001_without_rte001_fails(self):
        self.assert_reason(
            "FIN001_DEPENDENCY_SET_INVALID",
            lambda: rel000.normative_items(
                self.normative_with_fin001(depends_on=["DSP-002", "EXT-001"])
            ),
        )

    def test_04f_fin001_without_dsp002_fails(self):
        self.assert_reason(
            "FIN001_DEPENDENCY_SET_INVALID",
            lambda: rel000.normative_items(
                self.normative_with_fin001(depends_on=["EXT-001", "RTE-001"])
            ),
        )

    def test_04g_fin001_with_unexpected_dependency_fails(self):
        self.assert_reason(
            "FIN001_DEPENDENCY_SET_INVALID",
            lambda: rel000.normative_items(
                self.normative_with_fin001(
                    depends_on=["DSP-002", "EXT-001", "RTE-001", "REL-000"]
                )
            ),
        )

    def test_05_fin001_in_mvp0_manifest_is_unknown(self):
        evidence = copy.deepcopy(self.item_evidence)
        evidence["items"].append(
            {
                "id": "FIN-001",
                "implementation_status": "BLOCKED",
                "implementation_commits_or_prs": [],
                "implementation_paths": [],
                "required_test_sources": [],
                "authoritative_ci_jobs": [],
                "rollback_reference": None,
                "known_limitations": [],
                "open_gates": [],
            }
        )
        self.assert_reason("P0_ITEM_UNKNOWN", lambda: self.validate_items(evidence))

    def test_05b_inventory_with_30_rows_fails(self):
        evidence = copy.deepcopy(self.item_evidence)
        evidence["items"].append(copy.deepcopy(evidence["items"][0]))
        self.assert_reason("P0_ITEM_DUPLICATED", lambda: self.validate_items(evidence))

    def test_05c_inventory_with_28_rows_fails(self):
        evidence = copy.deepcopy(self.item_evidence)
        evidence["items"].pop()
        self.assert_reason("P0_ITEM_MISSING", lambda: self.validate_items(evidence))

    def test_05d_exact_29_item_inventory_passes(self):
        result = self.validate_items(copy.deepcopy(self.item_evidence))
        self.assertEqual(29, result["mvp0_p0_items_expected"])
        self.assertEqual(29, result["mvp0_p0_items_evaluated"])
        self.assertNotIn("FIN-001", [item["id"] for item in result["items"]])

    def test_05e_rel000_falsely_verified_fails(self):
        evidence = copy.deepcopy(self.item_evidence)
        next(item for item in evidence["items"] if item["id"] == "REL-000")[
            "implementation_status"
        ] = "VERIFIED"
        self.assert_reason("OWNER_APPROVAL_FALSELY_ASSERTED", lambda: self.validate_items(evidence))

    def test_05f_rel000_verified_requires_valid_owner_and_focused_evidence(self):
        evidence = copy.deepcopy(self.item_evidence)
        implementation = self.root / "tools/rel-000/rel000.py"
        tests = self.root / "tools/rel-000/test_rel000.py"
        rollback = self.root / "docs/releases/mvp-0-internal-release-report.md"
        for path in (implementation, tests, rollback):
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text("evidence\n", encoding="utf-8")
        item = next(item for item in evidence["items"] if item["id"] == "REL-000")
        item.update(
            implementation_status="VERIFIED",
            implementation_commits_or_prs=["a" * 40],
            implementation_paths=["tools/rel-000/rel000.py"],
            required_test_sources=["tools/rel-000/test_rel000.py"],
            required_tests=[
                {
                    "source_path": "tools/rel-000/test_rel000.py",
                    "job": "rel000",
                    "test_project": "tools/rel-000/test_rel000.py",
                    "fully_qualified_test_name": "OwnerApprovalDecisionTests",
                    "category": "REL000_OWNER_APPROVAL",
                }
            ],
            authoritative_ci_jobs=["rel000"],
            rollback_reference="docs/releases/mvp-0-internal-release-report.md#rollback-rel-000",
            open_gates=[],
        )
        result = rel000.validate_item_evidence(
            self.root,
            self.selected,
            self.by_id,
            evidence,
            "a" * 40,
            self.job_results,
            self.execution_results,
            owner_approval={"record": {}},
            focused_tests={
                "focused_tests_expected": 1,
                "focused_tests_discovered": 1,
                "focused_tests_executed": 1,
                "focused_tests_passed": 1,
                "focused_tests_failed": 0,
                "focused_tests_skipped": 0,
            },
            ancestor_checker=lambda *_: True,
        )
        rel_item = next(item for item in result["items"] if item["id"] == "REL-000")
        self.assertEqual("VERIFIED", rel_item["implementation_status"])
        self.assertEqual("PASSED", rel_item["required_tests"][0]["outcome"])

    def test_06_dependency_missing(self):
        normative = {"backlog": {"items": copy.deepcopy(self.all_items)}}
        normative["backlog"]["items"][0]["depends_on"] = ["MISSING-001"]
        self.assert_reason("DEPENDENCY_NOT_FOUND", lambda: rel000.normative_items(normative))

    def test_07_evidence_path_missing(self):
        evidence = copy.deepcopy(self.item_evidence)
        evidence["items"][0]["implementation_paths"] = ["missing/implementation.cs"]
        self.assert_reason("EVIDENCE_PATH_NOT_FOUND", lambda: self.validate_items(evidence))

    def test_08_test_source_missing(self):
        evidence = copy.deepcopy(self.item_evidence)
        evidence["items"][0]["required_test_sources"] = ["missing/test.cs"]
        self.assert_reason("TEST_SOURCE_NOT_FOUND", lambda: self.validate_items(evidence))

    # 9-12: rollback and cross-tenant sources.
    def test_09_rollback_missing(self):
        self.assert_reason(
            "ROLLBACK_MISSING",
            lambda: rel000.validate_rollback(
                self.root,
                {"items": []},
                self.selected,
                self.passing_rollback_execution(),
            ),
        )

    def test_09b_fin001_rollback_row_is_unknown(self):
        self.assert_reason(
            "ROLLBACK_ITEM_UNKNOWN",
            lambda: rel000.validate_rollback(
                self.root,
                {"items": [{"owning_backlog_item": "FIN-001"}]},
                self.selected,
                self.passing_rollback_execution(),
            ),
        )

    def test_10_cross_tenant_category_missing(self):
        manifest = self.make_cross_tenant()
        manifest["sources"].pop()
        self.assert_reason(
            "CROSS_TENANT_CATEGORY_MISSING",
            lambda: rel000.validate_cross_tenant(
                self.root, manifest, self.job_results, self.execution_results
            ),
        )

    def test_11_cross_tenant_category_failed(self):
        manifest = self.make_cross_tenant()
        jobs = copy.deepcopy(self.job_results)
        jobs["dotnet"] = "failure"
        self.assert_reason(
            "CROSS_TENANT_SOURCE_FAILED",
            lambda: rel000.validate_cross_tenant(
                self.root, manifest, jobs, self.execution_results
            ),
        )

    def test_12_cross_tenant_required_skipped(self):
        manifest = self.make_cross_tenant()
        jobs = copy.deepcopy(self.job_results)
        jobs["dotnet"] = "skipped"
        self.assert_reason(
            "CROSS_TENANT_REQUIRED_SKIPPED",
            lambda: rel000.validate_cross_tenant(
                self.root, manifest, jobs, self.execution_results
            ),
        )

    def test_50_cross_tenant_job_success_required_test_missing(self):
        manifest = self.make_cross_tenant()
        self.execution_results.pop()
        self.assert_reason(
            "REQUIRED_TEST_RESULT_MISSING",
            lambda: rel000.validate_cross_tenant(
                self.root, manifest, self.job_results, self.execution_results
            ),
        )

    def test_51_cross_tenant_job_success_required_test_skipped(self):
        manifest = self.make_cross_tenant()
        self.execution_results[0].update(
            outcome="NOT_EXECUTED", executed=False, skipped=True
        )
        self.assert_reason(
            "REQUIRED_TEST_SKIPPED",
            lambda: rel000.validate_cross_tenant(
                self.root, manifest, self.job_results, self.execution_results
            ),
        )

    def test_52_cross_tenant_job_success_wrong_category(self):
        manifest = self.make_cross_tenant()
        manifest["sources"][0]["category"] = "WrongCategory"
        self.assert_reason(
            "REQUIRED_TEST_RESULT_MISSING",
            lambda: rel000.validate_cross_tenant(
                self.root, manifest, self.job_results, self.execution_results
            ),
        )

    def test_53_cross_tenant_job_success_wrong_project(self):
        manifest = self.make_cross_tenant()
        manifest["sources"][0]["test_project"] = "tests/wrong.csproj"
        self.assert_reason(
            "REQUIRED_TEST_RESULT_MISSING",
            lambda: rel000.validate_cross_tenant(
                self.root, manifest, self.job_results, self.execution_results
            ),
        )

    def test_54_cross_tenant_duplicate_contradictory_result(self):
        manifest = self.make_cross_tenant()
        contradictory = copy.deepcopy(self.execution_results[0])
        contradictory["outcome"] = "FAILED"
        self.execution_results.append(contradictory)
        self.assert_reason(
            "EXECUTION_RESULT_CONTRADICTORY",
            lambda: rel000.validate_cross_tenant(
                self.root, manifest, self.job_results, self.execution_results
            ),
        )

    def test_54b_cross_tenant_stale_trx_context(self):
        result = self.execution_result(run_id="99")
        self.assert_reason(
            "EXECUTION_RESULT_RUN_MISMATCH",
            lambda: rel000.validate_execution_context(
                result,
                {"source_head_sha": "b" * 40, "tested_git_sha": "b" * 40},
                "100",
                "1",
            ),
        )

    def test_55_verified_item_unknown_authoritative_job(self):
        evidence, item = self.make_verified_item()
        item["authoritative_ci_jobs"] = ["imaginary-job"]
        self.assert_reason("AUTHORITATIVE_JOB_UNKNOWN", lambda: self.validate_items(evidence))

    def test_56_verified_item_successful_unrelated_job(self):
        evidence, item = self.make_verified_item()
        item["authoritative_ci_jobs"].append("web")
        self.assert_reason(
            "AUTHORITATIVE_JOB_UNRELATED", lambda: self.validate_items(evidence)
        )

    def test_57_verified_item_required_test_absent(self):
        evidence, _ = self.make_verified_item()
        self.execution_results.clear()
        self.assert_reason(
            "REQUIRED_TEST_RESULT_MISSING", lambda: self.validate_items(evidence)
        )

    def test_58_verified_item_required_test_skipped(self):
        evidence, _ = self.make_verified_item()
        self.execution_results[0].update(
            outcome="NOT_EXECUTED", executed=False, skipped=True
        )
        self.assert_reason("REQUIRED_TEST_SKIPPED", lambda: self.validate_items(evidence))

    def test_59_verified_item_required_test_wrong_project(self):
        evidence, item = self.make_verified_item()
        item["required_tests"][0]["test_project"] = "tests/wrong.csproj"
        self.assert_reason(
            "REQUIRED_TEST_RESULT_MISSING", lambda: self.validate_items(evidence)
        )

    def test_60_verified_item_source_exists_but_test_not_executed(self):
        evidence, _ = self.make_verified_item()
        self.execution_results.clear()
        self.assert_reason(
            "REQUIRED_TEST_RESULT_MISSING", lambda: self.validate_items(evidence)
        )

    def test_60b_verified_item_required_test_from_another_run(self):
        result = self.execution_result(run_id="99")
        self.assert_reason(
            "EXECUTION_RESULT_RUN_MISMATCH",
            lambda: rel000.validate_execution_context(
                result,
                {"source_head_sha": "b" * 40, "tested_git_sha": "b" * 40},
                "100",
                "1",
            ),
        )

    def test_61_focused_runner_rejects_missing_discovered_case(self):
        suite = unittest.TestSuite([unittest.FunctionTestCase(lambda: None)])
        with self.assertRaises(focused_runner.FocusedTestCountMismatch) as raised:
            focused_runner.execute_suite(suite, 2, stream=io.StringIO())
        self.assertEqual(
            "REL000_FOCUSED_TEST_COUNT_MISMATCH",
            raised.exception.reason_code,
        )

    # 13-18: OPS-001 provenance and exact correlation.
    def test_13_ops001_artifact_missing(self):
        self.assert_reason(
            "ARTIFACT_MISSING",
            lambda: rel000.validate_artifact(
                self.root / "absent",
                "artifact-name",
                "1",
                "a" * 64,
                {},
                "1",
                "1",
                lambda _: True,
            ),
        )

    def test_14_ops001_artifact_from_other_sha(self):
        directory, trace = self.make_artifact()
        other_trace = copy.deepcopy(trace)
        other_trace["tested_git_sha"] = "c" * 40
        self.assert_reason(
            "ARTIFACT_SHA_MISMATCH",
            lambda: rel000.validate_artifact(
                directory,
                "artifact-name",
                "1",
                "d" * 64,
                other_trace,
                "100",
                "1",
                lambda path: path.endswith(".json"),
            ),
        )

    def test_15_ops001_metric_missing(self):
        directory = self.make_ops001()
        report = rel000.load_json(directory / "ops001-delivery-simulation.json")
        del report["orders_planned"]
        rel000.write_json(directory / "ops001-delivery-simulation.json", report)
        self.assert_reason("OPS_METRIC_MISSING", lambda: rel000.validate_ops001(directory))

    def test_16_missing_order_not_compensated_by_extra_count(self):
        directory = self.make_ops001()
        report = rel000.load_json(directory / "ops001-delivery-simulation.json")
        report["orders_created"] = 21
        report["orders_delivered"] = 19
        rel000.write_json(directory / "ops001-delivery-simulation.json", report)
        self.assert_reason("OPS001_METRIC_INVALID", lambda: rel000.validate_ops001(directory))

    def test_17_unexpected_realtime_does_not_compensate_missing(self):
        directory = self.make_ops001()
        report = rel000.load_json(directory / "ops001-delivery-simulation.json")
        report["realtime_events_missing"] = 1
        report["realtime_events_unexpected"] = 1
        rel000.write_json(directory / "ops001-delivery-simulation.json", report)
        self.assert_reason("OPS001_REALTIME_MISSING", lambda: rel000.validate_ops001(directory))

    def test_18_duplicate_audit_does_not_compensate_missing(self):
        directory = self.make_ops001()
        report = rel000.load_json(directory / "ops001-delivery-simulation.json")
        report["audits_missing"] = 1
        report["audits_duplicated"] = 1
        rel000.write_json(directory / "ops001-delivery-simulation.json", report)
        self.assert_reason("OPS001_AUDIT_MISSING", lambda: rel000.validate_ops001(directory))

    # 19-24: OPS-002 provenance, restore and append-only.
    def test_19_ops002_artifact_missing(self):
        self.assert_reason(
            "OPS002_REPORT_MISSING",
            lambda: rel000.validate_ops002(self.root / "absent"),
        )

    def test_20_ops002_artifact_from_other_run(self):
        directory, trace = self.make_artifact(run_id="99")
        self.assert_reason(
            "ARTIFACT_RUN_MISMATCH",
            lambda: rel000.validate_artifact(
                directory,
                "artifact-name",
                "1",
                "d" * 64,
                trace,
                "100",
                "1",
                lambda path: path.endswith(".json"),
            ),
        )

    def test_21_ops002_report_tampered(self):
        directory = self.make_ops002()
        report = rel000.load_json(directory / "ops002-restore-drill-report.json")
        report["result"] = "RESTORE_PASSED"
        rel000.write_json(directory / "ops002-restore-drill-report.json", report)
        self.assert_reason("OPS002_REPORT_TAMPERED", lambda: rel000.validate_ops002(directory))

    def test_22_append_only_permissions_insufficient(self):
        directory = self.make_ops002()
        report = rel000.load_json(directory / "ops002-restore-drill-report.json")
        report["append_only_permission_checks_verified"] = 3
        rel000.write_json(directory / "ops002-restore-drill-report.json", report)
        self.assert_reason("OPS002_APPEND_ONLY_INVALID", lambda: rel000.validate_ops002(directory))

    def test_23_restore_without_restart_evidence(self):
        directory = self.make_ops002()
        report = rel000.load_json(directory / "ops002-restore-drill-report.json")
        del report["append_only_after_restart"]
        rel000.write_json(directory / "ops002-restore-drill-report.json", report)
        self.assert_reason(
            "OPS002_RESTART_EVIDENCE_MISSING",
            lambda: rel000.validate_ops002(directory),
        )

    def test_24_plaintext_residue(self):
        directory = self.make_ops002()
        report = rel000.load_json(directory / "ops002-restore-drill-report.json")
        report["plaintext_residue_detected"] = True
        rel000.write_json(directory / "ops002-restore-drill-report.json", report)
        self.assert_reason("OPS002_PLAINTEXT_RESIDUE", lambda: rel000.validate_ops002(directory))

    # 25-29: Git, normative and stale-output traceability.
    def test_25_source_sha_malformed(self):
        self.assert_reason(
            "SOURCE_HEAD_SHA_MALFORMED",
            lambda: rel000.validate_sha("short", "SOURCE_HEAD_SHA_MALFORMED", "source_head_sha"),
        )

    def test_26_tested_sha_differs_from_checkout(self):
        repository = MODULE_PATH.parents[2]
        head = subprocess.check_output(
            ["git", "-C", str(repository), "rev-parse", "HEAD"], text=True
        ).strip()
        parent = subprocess.check_output(
            ["git", "-C", str(repository), "rev-parse", "HEAD^"], text=True
        ).strip()
        self.assert_reason(
            "TESTED_SHA_CHECKOUT_MISMATCH",
            lambda: rel000.validate_traceability(
                repository,
                parent,
                parent,
                parent,
                "same_commit",
            ),
        )
        self.assertNotEqual(head, parent)

    def test_27_source_head_not_ancestor(self):
        repository = MODULE_PATH.parents[2]
        head = subprocess.check_output(
            ["git", "-C", str(repository), "rev-parse", "HEAD"], text=True
        ).strip()
        tree = subprocess.check_output(
            ["git", "-C", str(repository), "rev-parse", "HEAD^{tree}"], text=True
        ).strip()
        environment = os.environ.copy()
        environment.update(
            {
                "GIT_AUTHOR_NAME": "REL000 synthetic guard",
                "GIT_AUTHOR_EMAIL": "rel000.invalid",
                "GIT_COMMITTER_NAME": "REL000 synthetic guard",
                "GIT_COMMITTER_EMAIL": "rel000.invalid",
            }
        )
        descendant = subprocess.check_output(
            [
                "git",
                "-C",
                str(repository),
                "commit-tree",
                tree,
                "-p",
                head,
                "-m",
                "REL000 synthetic non-ancestor",
            ],
            text=True,
            env=environment,
        ).strip()
        self.assert_reason(
            "SOURCE_HEAD_NOT_ANCESTOR",
            lambda: rel000.validate_traceability(
                repository,
                descendant,
                head,
                head,
                "source_head_is_ancestor_of_tested_commit",
            ),
        )

    def test_28_normative_modified(self):
        normative = self.root / "normative"
        normative.mkdir()
        (normative / "contract.txt").write_text("changed", encoding="utf-8")
        (normative / "CHECKSUMS_SHA256.txt").write_text(
            f"{'0' * 64}  contract.txt\n", encoding="utf-8"
        )
        self.assert_reason(
            "NORMATIVE_MODIFIED",
            lambda: rel000.validate_normative_checksums(normative),
        )

    def test_29_partial_report_reused(self):
        output = self.root / "prior-report"
        output.mkdir()
        (output / "rel000-internal-release-report.json").write_text("{}", encoding="utf-8")
        self.assert_reason("STALE_REPORT_REUSED", lambda: rel000.assert_output_is_fresh(output))

    # 30-35: owner state, gates, issue, cancellation.
    def test_30_resolved_scope_does_not_imply_owner_approval(self):
        report = {
            "owner_approval_status": "APPROVED",
            "release_candidate_status": "BLOCKED_BY_SECURITY_ADVISORIES_AND_OWNER_DECISION",
            "dependency_security_status": "BLOCKED",
            "rel000_def_001_status": "RESOLVED",
            "normative_scope_status": "RESOLVED",
            "normative_scope_decision": "FIN001_MOVED_TO_MVP1",
            "audit_tracking_gap_detected": False,
            "audit_tracking_gap_count": 0,
            "technical_evidence_status": "PASSED",
            "result": "REL000_EVIDENCE_GENERATED",
        }
        self.assert_reason(
            "OWNER_APPROVAL_FALSELY_ASSERTED",
            lambda: rel000.validate_owner_state(report),
        )

    def test_31_success_emitted_with_technical_failure(self):
        report = {
            "owner_approval_status": "PENDING",
            "release_candidate_status": "BLOCKED_BY_SECURITY_ADVISORIES_AND_OWNER_DECISION",
            "dependency_security_status": "BLOCKED",
            "rel000_def_001_status": "RESOLVED",
            "normative_scope_status": "RESOLVED",
            "normative_scope_decision": "FIN001_MOVED_TO_MVP1",
            "audit_tracking_gap_detected": False,
            "audit_tracking_gap_count": 0,
            "technical_evidence_status": "FAILED",
            "result": "REL000_EVIDENCE_GENERATED",
        }
        self.assert_reason(
            "SUCCESS_WITH_TECHNICAL_FAILURE",
            lambda: rel000.validate_owner_state(report),
        )

    def test_32_mvp0_item_evidence_rejects_ext001_started(self):
        self.assert_reason(
            "EXT001_ALREADY_STARTED",
            lambda: rel000.validate_mvp0_extension_state({"ext001_started": True}),
        )

    def test_32a_post_mvp0_ext_paths_do_not_change_historical_state(self):
        tracked = subprocess.run(
            ["git", "-C", str(REPOSITORY_ROOT), "ls-files"],
            check=True,
            capture_output=True,
            text=True,
            encoding="utf-8",
        ).stdout.splitlines()
        post_mvp0_ext_paths = [
            path
            for path in tracked
            if re.search(r"(^|[/_-])ext-?001([/_.-]|$)", path, re.IGNORECASE)
        ]

        self.assertGreaterEqual(len(post_mvp0_ext_paths), 1)
        rel000.validate_mvp0_extension_state({"ext001_started": False})

    def test_33_open_gate_removed(self):
        open_ids = sorted(rel000.REQUIRED_OPEN_DECISIONS - {"GATE-017"})
        gates = {
            "open_decisions": [{"id": gate, "severity": "BLOCKER"} for gate in open_ids],
            "resolved_decisions": [{"id": "GATE-002"}],
        }
        self.assert_reason("OPEN_GATE_OMITTED", lambda: rel000.validate_decisions(gates))

    def test_33b_rel000_def001_resolution_is_structurally_valid(self):
        result = rel000.validate_decisions(copy.deepcopy(self.gates))
        self.assertIn(
            "REL-000-DEF-001",
            [decision["id"] for decision in result["resolved_decisions"]],
        )

    def test_33c_rel000_def001_resolution_drift_fails(self):
        gates = copy.deepcopy(self.gates)
        decision = next(
            item for item in gates["resolved_decisions"] if item["id"] == "REL-000-DEF-001"
        )
        decision["ext001_authorized"] = True
        self.assert_reason(
            "REL000_DEF001_DECISION_INVALID",
            lambda: rel000.validate_decisions(gates),
        )

    def test_34_issue5_closed_while_present(self):
        issue, additional, base, branch, clean = self.make_security_inputs()
        issue["state"] = "CLOSED"
        self.assert_reason(
            "SECURITY_ISSUE_CLOSED_WHILE_ADVISORY_PRESENT",
            lambda: rel000.validate_issue_and_audit(
                issue, additional, base, branch, clean
            ),
        )

    def test_35_cancellation_before_publication(self):
        with patch.dict(
            os.environ,
            {
                "REL000_TEST_MODE": "true",
                "REL000_TEST_CANCEL_BEFORE_PUBLISH": "true",
            },
            clear=False,
        ):
            self.assert_reason(
                "GENERATION_CANCELLED",
                rel000.assert_generation_not_cancelled,
            )

    # 36-48: inherited audit comparison, tracking, and blocked release semantics.
    def test_36_exact_inherited_audit_is_reported_as_blocked(self):
        inputs = self.make_security_inputs()
        result = rel000.validate_issue_and_audit(*inputs)
        self.assertEqual(11, result["base_totals"]["total"])
        self.assertEqual(0, result["deltas"]["total"])
        self.assertEqual(11, len(result["dependency_advisories"]))

    def test_37_branch_total_increases(self):
        issue5, additional, base, branch, clean = self.make_security_inputs()
        branch["advisories"].append(
            {
                **copy.deepcopy(
                    next(item for item in branch["advisories"] if item["severity"] == "high")
                ),
                "advisory_id": "GHSA-1111-2222-3333",
            }
        )
        branch["totals"]["high"] += 1
        branch["totals"]["total"] += 1
        self.assert_reason(
            "NEW_DEPENDENCY_ADVISORY",
            lambda: rel000.validate_issue_and_audit(issue5, additional, base, branch, clean),
        )

    def test_38_branch_high_increases(self):
        issue5, additional, base, branch, clean = self.make_security_inputs()
        moderate = next(item for item in branch["advisories"] if item["severity"] == "moderate")
        moderate["severity"] = "high"
        branch["totals"]["high"] += 1
        branch["totals"]["moderate"] -= 1
        self.assert_reason(
            "DEPENDENCY_ADVISORY_SEVERITY_INCREASED",
            lambda: rel000.validate_issue_and_audit(issue5, additional, base, branch, clean),
        )

    def test_39_branch_moderate_increases(self):
        issue5, additional, base, branch, clean = self.make_security_inputs()
        high = next(item for item in branch["advisories"] if item["severity"] == "high")
        high["severity"] = "moderate"
        branch["totals"]["high"] -= 1
        branch["totals"]["moderate"] += 1
        self.assert_reason(
            "BRANCH_ADVISORY_SET_CHANGED",
            lambda: rel000.validate_issue_and_audit(issue5, additional, base, branch, clean),
        )

    def test_40_branch_critical_appears(self):
        issue5, additional, base, branch, clean = self.make_security_inputs()
        high = next(item for item in branch["advisories"] if item["severity"] == "high")
        high["severity"] = "critical"
        branch["totals"]["high"] -= 1
        branch["totals"]["critical"] += 1
        self.assert_reason(
            "AUDIT_CRITICAL_PRESENT",
            lambda: rel000.validate_issue_and_audit(issue5, additional, base, branch, clean),
        )

    def test_41_affected_package_set_changes(self):
        issue5, additional, base, branch, clean = self.make_security_inputs()
        branch["advisories"][0]["package"] = "unexpected-package"
        self.assert_reason(
            "NEW_AFFECTED_DEPENDENCY_PACKAGE",
            lambda: rel000.validate_issue_and_audit(issue5, additional, base, branch, clean),
        )

    def test_42_audit_command_omitted(self):
        issue5, additional, base, branch, clean = self.make_security_inputs()
        branch["command_executed"] = False
        self.assert_reason(
            "AUDIT_COMMAND_NOT_EXECUTED",
            lambda: rel000.validate_issue_and_audit(issue5, additional, base, branch, clean),
        )

    def test_43_audit_output_unparseable(self):
        issue5, additional, base, branch, clean = self.make_security_inputs()
        branch["parse_succeeded"] = False
        self.assert_reason(
            "AUDIT_PARSE_FAILED",
            lambda: rel000.validate_issue_and_audit(issue5, additional, base, branch, clean),
        )

    def test_44_dependency_lockfile_changed(self):
        issue5, additional, base, branch, clean = self.make_security_inputs()
        clean["dependency_lockfile_changed"] = True
        clean["dependency_diff_against_base"] = "DIRTY"
        self.assert_reason(
            "DEPENDENCY_FILES_CHANGED",
            lambda: rel000.validate_issue_and_audit(issue5, additional, base, branch, clean),
        )

    def test_44b_admitted_dependency_diff_is_accepted_in_normal_mode(self):
        issue5, additional, base, branch, admitted = self.make_security_inputs()
        admitted.update(
            {
                "dependency_manifest_changed": True,
                "dependency_lockfile_changed": True,
                "dependency_diff_against_base": rel000.ADMITTED_DEPENDENCY_DIFF,
            }
        )
        result = rel000.validate_issue_and_audit(issue5, additional, base, branch, admitted)
        self.assertEqual(0, result["deltas"]["total"])

    def test_45_passed_security_still_blocks_on_owner_decision(self):
        report = {
            "owner_approval_status": "PENDING",
            "dependency_security_status": "PASSED",
            "release_candidate_status": "BLOCKED_BY_OWNER_DECISION",
            "rel000_def_001_status": "RESOLVED",
            "normative_scope_status": "RESOLVED",
            "normative_scope_decision": "FIN001_MOVED_TO_MVP1",
            "audit_tracking_gap_detected": False,
            "audit_tracking_gap_count": 0,
            "technical_evidence_status": "PASSED",
            "result": "REL000_EVIDENCE_GENERATED",
        }
        rel000.validate_owner_state(report)

    def test_46_release_candidate_unblocked(self):
        report = {
            "owner_approval_status": "PENDING",
            "dependency_security_status": "BLOCKED",
            "release_candidate_status": "READY_FOR_RELEASE",
            "rel000_def_001_status": "RESOLVED",
            "normative_scope_status": "RESOLVED",
            "normative_scope_decision": "FIN001_MOVED_TO_MVP1",
            "audit_tracking_gap_detected": False,
            "audit_tracking_gap_count": 0,
            "technical_evidence_status": "PASSED",
            "result": "REL000_EVIDENCE_GENERATED",
        }
        self.assert_reason(
            "RELEASE_CANDIDATE_NOT_BLOCKED",
            lambda: rel000.validate_owner_state(report),
        )

    def test_47_tracking_gap_falsely_reported(self):
        report = {
            "owner_approval_status": "PENDING",
            "dependency_security_status": "BLOCKED",
            "release_candidate_status": "BLOCKED_BY_SECURITY_ADVISORIES_AND_OWNER_DECISION",
            "rel000_def_001_status": "RESOLVED",
            "normative_scope_status": "RESOLVED",
            "normative_scope_decision": "FIN001_MOVED_TO_MVP1",
            "audit_tracking_gap_detected": True,
            "audit_tracking_gap_count": 10,
            "technical_evidence_status": "PASSED",
            "result": "REL000_EVIDENCE_GENERATED",
        }
        self.assert_reason(
            "AUDIT_TRACKING_GAP_INVALID",
            lambda: rel000.validate_owner_state(report),
        )

    def test_48_issue5_claims_all_advisories(self):
        issue5, additional, base, branch, clean = self.make_security_inputs()
        issue5["tracked_advisory_ids"] = sorted(rel000.EXPECTED_BASE_ADVISORIES)
        self.assert_reason(
            "ISSUE5_SCOPE_MISREPRESENTED",
            lambda: rel000.validate_issue_and_audit(issue5, additional, base, branch, clean),
        )

    def test_49_sanitizer_preserves_dependency_path_classification(self):
        raw_path = self.root / "audit-raw.json"
        output_path = self.root / "audit-sanitized.json"
        rel000.write_json(
            raw_path,
            {
                "advisories": {
                    "1": {
                        "findings": [{"version": "16.2.10", "paths": [".>next"]}],
                        "github_advisory_id": "GHSA-1111-2222-3333",
                        "module_name": "next",
                        "vulnerable_versions": "<16.2.11",
                        "patched_versions": ">=16.2.11",
                        "severity": "high",
                    },
                    "2": {
                        "findings": [{"version": "0.34.5", "paths": [".>next>sharp"]}],
                        "github_advisory_id": "GHSA-4444-5555-6666",
                        "module_name": "sharp",
                        "vulnerable_versions": "<0.35.0",
                        "patched_versions": ">=0.35.0",
                        "severity": "high",
                    },
                },
                "metadata": {
                    "vulnerabilities": {
                        "critical": 0,
                        "high": 2,
                        "moderate": 0,
                        "low": 0,
                    }
                },
            },
        )
        rel000.sanitize_audit(raw_path, output_path, True, 1)
        advisories = {
            item["package"]: item
            for item in rel000.load_json(output_path)["advisories"]
        }
        self.assertEqual("direct", advisories["next"]["direct_or_transitive"])
        self.assertEqual("transitive", advisories["sharp"]["direct_or_transitive"])
        self.assertEqual(1, advisories["next"]["dependency_path_count"])

    # 62-85: controlled dependency-remediation states and fail-closed graph checks.
    def test_62_security_base_audit_not_executed(self):
        inputs = list(self.make_remediation_inputs())
        inputs[2]["command_executed"] = False
        self.assert_reason(
            "AUDIT_COMMAND_NOT_EXECUTED",
            lambda: rel000.validate_issue_and_audit(
                *inputs, rel000.SECURITY_REMEDIATION
            ),
        )

    def test_63_security_branch_audit_not_executed(self):
        inputs = list(self.make_remediation_inputs())
        inputs[3]["command_executed"] = False
        self.assert_reason(
            "AUDIT_COMMAND_NOT_EXECUTED",
            lambda: rel000.validate_issue_and_audit(
                *inputs, rel000.SECURITY_REMEDIATION
            ),
        )

    def test_64_security_audit_not_parseable(self):
        inputs = list(self.make_remediation_inputs())
        inputs[3]["parse_succeeded"] = False
        self.assert_reason(
            "AUDIT_PARSE_FAILED",
            lambda: rel000.validate_issue_and_audit(
                *inputs, rel000.SECURITY_REMEDIATION
            ),
        )

    def test_65_security_critical_advisory_rejected(self):
        inputs = list(self.make_remediation_inputs())
        inputs[3]["advisories"][0]["severity"] = "critical"
        inputs[3]["totals"].update(high=0, critical=1)
        self.assert_reason(
            "AUDIT_CRITICAL_PRESENT",
            lambda: rel000.validate_issue_and_audit(
                *inputs, rel000.SECURITY_REMEDIATION
            ),
        )

    def test_66_security_new_advisory_rejected(self):
        inputs = list(self.make_remediation_inputs())
        added = copy.deepcopy(inputs[3]["advisories"][0])
        added["advisory_id"] = "GHSA-1111-2222-3333"
        inputs[3]["advisories"].append(added)
        inputs[3]["totals"]["high"] += 1
        inputs[3]["totals"]["total"] += 1
        self.assert_reason(
            "NEW_DEPENDENCY_ADVISORY",
            lambda: rel000.validate_issue_and_audit(
                *inputs, rel000.SECURITY_REMEDIATION
            ),
        )

    def test_67_security_severity_increase_rejected(self):
        moderate_id = next(
            item["advisory_id"]
            for item in self.make_audit()["advisories"]
            if item["severity"] == "moderate"
        )
        inputs = list(self.make_remediation_inputs({moderate_id}))
        inputs[3]["advisories"][0]["severity"] = "high"
        inputs[3]["totals"].update(high=1, moderate=0)
        self.assert_reason(
            "DEPENDENCY_ADVISORY_SEVERITY_INCREASED",
            lambda: rel000.validate_issue_and_audit(
                *inputs, rel000.SECURITY_REMEDIATION
            ),
        )

    def test_68_security_new_affected_package_rejected(self):
        inputs = list(self.make_remediation_inputs())
        inputs[3]["advisories"][0]["package"] = "other-image-library"
        self.assert_reason(
            "NEW_AFFECTED_DEPENDENCY_PACKAGE",
            lambda: rel000.validate_issue_and_audit(
                *inputs, rel000.SECURITY_REMEDIATION
            ),
        )

    def test_69_unauthorized_dependency_file_rejected(self):
        root, base = self.make_dependency_repo()
        extra = root / "tools/package.json"
        extra.parent.mkdir()
        extra.write_text("{}\n", encoding="utf-8")
        self.assert_reason(
            "UNAUTHORIZED_DEPENDENCY_FILE_CHANGED",
            lambda: rel000.validate_dependency_diff(
                root, base, rel000.SECURITY_REMEDIATION
            ),
        )

    def test_70_inconsistent_lockfile_rejected(self):
        root, base = self.make_dependency_repo()
        lock = root / "apps/web/pnpm-lock.yaml"
        lock.write_text(
            lock.read_text(encoding="utf-8").replace("  next@16.2.11:\n", ""),
            encoding="utf-8",
        )
        self.assert_reason(
            "LOCKFILE_INCONSISTENT",
            lambda: rel000.validate_dependency_diff(
                root, base, rel000.SECURITY_REMEDIATION
            ),
        )

    def test_71_closed_issue_with_present_advisory_rejected(self):
        inputs = self.make_remediation_inputs(issue5_state="CLOSED")
        self.assert_reason(
            "SECURITY_ISSUE_CLOSED_WHILE_ADVISORY_PRESENT",
            lambda: rel000.validate_issue_and_audit(
                *inputs, rel000.SECURITY_REMEDIATION
            ),
        )

    def test_72_removed_advisory_open_issue_is_pending_merge(self):
        removed = "GHSA-4633-3j49-mh5q"
        remaining = rel000.EXPECTED_BASE_ADVISORIES - {removed}
        result = rel000.validate_issue_and_audit(
            *self.make_remediation_inputs(remaining),
            rel000.SECURITY_REMEDIATION,
        )
        record = next(
            item for item in result["remediated_advisories"]
            if item["advisory_id"] == removed
        )
        self.assertEqual("REMEDIATED_PENDING_MERGE", record["remediation_status"])

    def test_73_issue30_fully_remediated_pending_merge(self):
        result = rel000.validate_issue_and_audit(
            *self.make_remediation_inputs({rel000.ISSUE5_ADVISORY}),
            rel000.SECURITY_REMEDIATION,
        )
        self.assertEqual(
            "REMEDIATED_PENDING_MERGE", result["issue_30_remediation_status"]
        )

    def test_74_issue30_partial_when_only_brace_remains(self):
        result = rel000.validate_issue_and_audit(
            *self.make_remediation_inputs(
                {rel000.ISSUE5_ADVISORY, "GHSA-mh99-v99m-4gvg"}
            ),
            rel000.SECURITY_REMEDIATION,
        )
        self.assertEqual("PARTIALLY_REMEDIATED", result["issue_30_remediation_status"])

    def test_75_sharp_present_keeps_issue5_blocked(self):
        result = rel000.validate_issue_and_audit(
            *self.make_remediation_inputs(), rel000.SECURITY_REMEDIATION
        )
        self.assertEqual("UNRESOLVED", result["issue_5_remediation_status"])
        self.assertEqual(
            "BLOCKED_BY_UPSTREAM_COMPATIBILITY", result["sharp_remediation_status"]
        )

    def test_76_sharp_absent_open_issue_is_pending_merge(self):
        result = rel000.validate_issue_and_audit(
            *self.make_remediation_inputs(set()), rel000.SECURITY_REMEDIATION
        )
        self.assertEqual(
            "REMEDIATED_PENDING_MERGE", result["issue_5_remediation_status"]
        )

    def test_77_zero_advisories_open_issues_is_not_passed(self):
        result = rel000.validate_issue_and_audit(
            *self.make_remediation_inputs(set()), rel000.SECURITY_REMEDIATION
        )
        self.assertEqual("REMEDIATED_PENDING_MERGE", result["dependency_security_status"])

    def test_78_zero_advisories_closed_issues_is_passed(self):
        result = rel000.validate_issue_and_audit(
            *self.make_remediation_inputs(
                set(), issue5_state="CLOSED", issue30_state="CLOSED"
            ),
            rel000.SECURITY_REMEDIATION,
        )
        self.assertEqual("PASSED", result["dependency_security_status"])
        self.assertEqual("BLOCKED_BY_OWNER_DECISION", result["release_candidate_status"])

    def test_79_passed_security_does_not_imply_owner_approval(self):
        report = {
            "owner_approval_status": "APPROVED",
            "dependency_security_status": "PASSED",
            "release_candidate_status": "BLOCKED_BY_OWNER_DECISION",
            "rel000_def_001_status": "RESOLVED",
            "normative_scope_status": "RESOLVED",
            "normative_scope_decision": "FIN001_MOVED_TO_MVP1",
            "audit_tracking_gap_detected": False,
            "audit_tracking_gap_count": 0,
        }
        self.assert_reason(
            "OWNER_APPROVAL_FALSELY_ASSERTED",
            lambda: rel000.validate_owner_state(report),
        )

    def test_80_passed_security_does_not_verify_rel000(self):
        report = {
            "owner_approval_status": "PENDING",
            "dependency_security_status": "PASSED",
            "release_candidate_status": "BLOCKED_BY_OWNER_DECISION",
            "mvp0_p0_items_verified": 29,
            "mvp0_p0_items_blocked": 0,
            "rel000_def_001_status": "RESOLVED",
            "normative_scope_status": "RESOLVED",
            "normative_scope_decision": "FIN001_MOVED_TO_MVP1",
            "audit_tracking_gap_detected": False,
            "audit_tracking_gap_count": 0,
        }
        self.assert_reason(
            "REL000_FALSELY_VERIFIED", lambda: rel000.validate_owner_state(report)
        )

    def test_81_normal_mode_still_rejects_dependency_drift(self):
        dirty = {
            "dependency_manifest_changed": True,
            "dependency_lockfile_changed": True,
            "dependency_diff_against_base": "DIRTY",
        }
        issue5, issue30, base, branch, _ = self.make_security_inputs()
        self.assert_reason(
            "DEPENDENCY_FILES_CHANGED",
            lambda: rel000.validate_issue_and_audit(
                issue5,
                issue30,
                base,
                branch,
                dirty,
                rel000.NORMAL_RELEASE_EVIDENCE,
            ),
        )

    def test_82_incompatible_override_rejected(self):
        root, base = self.make_dependency_repo()
        workspace = root / "apps/web/pnpm-workspace.yaml"
        workspace.write_text(
            workspace.read_text(encoding="utf-8").replace(
                '"brace-expansion@>=4.0.0 <5.0.8": 5.0.8',
                '"brace-expansion@>=4.0.0 <5.0.8": 1.1.17',
            ),
            encoding="utf-8",
        )
        self.assert_reason(
            "INCOMPATIBLE_DEPENDENCY_OVERRIDE",
            lambda: rel000.validate_dependency_diff(
                root, base, rel000.SECURITY_REMEDIATION
            ),
        )

    def test_83_duplicate_vulnerable_lock_version_rejected(self):
        root, base = self.make_dependency_repo()
        lock = root / "apps/web/pnpm-lock.yaml"
        lock.write_text(
            lock.read_text(encoding="utf-8")
            + "  brace-expansion@5.0.7:\n    resolution: {}\n",
            encoding="utf-8",
        )
        self.assert_reason(
            "VULNERABLE_VERSION_RETAINED",
            lambda: rel000.validate_dependency_diff(
                root, base, rel000.SECURITY_REMEDIATION
            ),
        )

    def test_84_prerelease_dependency_rejected(self):
        root, base = self.make_dependency_repo()
        lock = root / "apps/web/pnpm-lock.yaml"
        lock.write_text(
            lock.read_text(encoding="utf-8")
            + "  brace-expansion@5.0.8-rc.0:\n    resolution: {}\n",
            encoding="utf-8",
        )
        self.assert_reason(
            "PRERELEASE_DEPENDENCY_REJECTED",
            lambda: rel000.validate_dependency_diff(
                root, base, rel000.SECURITY_REMEDIATION
            ),
        )

    def test_85_dynamic_focused_count_is_self_consistent(self):
        class PassingCase(unittest.TestCase):
            def runTest(self):
                self.assertTrue(True)

        suite = unittest.TestSuite([PassingCase()])
        discovered = focused_runner.count_cases(suite)
        result = focused_runner.execute_suite(suite, discovered, stream=io.StringIO())
        self.assertEqual(result["python_tests_expected"], result["python_tests_discovered"])
        self.assertEqual(result["python_tests_executed"], result["python_tests_discovered"])
        self.assertEqual(result["python_tests_passed"], result["python_tests_executed"])
        self.assertEqual(0, result["python_tests_failed"])
        self.assertEqual(0, result["python_tests_skipped"])


class OwnerApprovalDecisionTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-owner-tests-")
        self.root = Path(self.temp.name)
        self.record = json.loads(
            (REPOSITORY_ROOT / rel000.OWNER_DECISION_PATH).read_text(encoding="utf-8")
        )
        self.historical_source = subprocess.run(
            [
                "git",
                "-C",
                str(REPOSITORY_ROOT),
                "show",
                f"{rel000.APPROVED_EVIDENCE_MAIN_SHA}:{rel000.APPROVED_EXT001_SOURCE_PATH}",
            ],
            check=True,
            capture_output=True,
            text=True,
            encoding="utf-8",
        ).stdout

    def tearDown(self) -> None:
        self.temp.cleanup()

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def valid_metadata(self) -> dict:
        return {
            "id": rel000.APPROVED_ARTIFACT_ID,
            "name": rel000.APPROVED_ARTIFACT_NAME,
            "size_in_bytes": rel000.APPROVED_ARTIFACT_ZIP_SIZE,
            "digest": rel000.APPROVED_ARTIFACT_DIGEST,
            "expired": False,
            "created_at": rel000.APPROVED_ARTIFACT_CREATED_AT,
            "expires_at": "2026-08-16T13:38:41Z",
            "workflow_run": {
                "id": int(rel000.APPROVED_WORKFLOW_RUN_ID),
                "head_sha": rel000.APPROVED_EVIDENCE_MAIN_SHA,
            },
        }

    def valid_zip(self) -> Path:
        path = self.root / "approved.zip"
        source = REPOSITORY_ROOT / rel000.APPROVED_SNAPSHOT_DIRECTORY
        with zipfile.ZipFile(path, "w", compression=zipfile.ZIP_DEFLATED) as archive:
            for name in sorted(rel000.APPROVED_SNAPSHOT_FILES):
                archive.writestr(name, (source / name).read_bytes())
        return path

    def validate_artifact(self, metadata=None, zip_path=None):
        path = zip_path or self.valid_zip()
        value = metadata or self.valid_metadata()
        value["size_in_bytes"] = path.stat().st_size
        with patch.object(
            rel000,
            "sha256_file",
            return_value=rel000.APPROVED_ARTIFACT_DIGEST.removeprefix("sha256:"),
        ), patch.object(rel000, "APPROVED_ARTIFACT_ZIP_SIZE", path.stat().st_size):
            return rel000.validate_approved_artifact(
                value,
                path,
                now=rel000.dt.datetime(2026, 8, 2, tzinfo=rel000.dt.timezone.utc),
            )

    def approved_report(self) -> dict:
        return {
            "dependency_security_status": "PASSED",
            "technical_evidence_status": "PASSED",
            "mvp0_p0_items_expected": 29,
            "mvp0_p0_items_evaluated": 29,
            "mvp0_p0_items_verified": 29,
            "mvp0_p0_items_blocked": 0,
            "blocked_ids": [],
            "known_security_issues": [{"id": "Issue #5", "url": "https://example.invalid"}],
            "additional_security_tracking_issue": {"number": 30, "url": "https://example.invalid"},
        }

    def remediation_report(self) -> dict:
        report = self.approved_report()
        report.update(
            {
                "dependency_security_status": "REMEDIATED_PENDING_MERGE",
                "release_candidate_status": "BLOCKED_BY_SECURITY_REMEDIATION_MERGE_AND_OWNER_DECISION",
                "known_security_issues": [{"id": "Issue #38", "state": "OPEN", "url": "https://example.invalid"}],
                "additional_security_tracking_issue": {
                    "number": 40,
                    "state": "OPEN",
                    "url": "https://example.invalid",
                },
            }
        )
        return report

    def approval(self) -> dict:
        return {
            "record": self.record,
            "decision_record_sha": "d" * 40,
            "decision_record_blob_sha": "e" * 40,
            "artifact": {
                "technical_artifact_contains_ext001_started": False,
                "storage": "VERSIONED_REDACTED_SNAPSHOT",
                "manifest_path": rel000.APPROVED_SNAPSHOT_MANIFEST_PATH,
                "snapshot_file_count": 4,
                "live_artifact_required": False,
                "original_expires_at": rel000.APPROVED_ARTIFACT_EXPIRES_AT,
            },
            "ext001": {
                "path": rel000.APPROVED_EXT001_SOURCE_PATH,
                "blob_sha": rel000.APPROVED_EXT001_SOURCE_BLOB_SHA,
                "source_sha": rel000.APPROVED_EVIDENCE_MAIN_SHA,
                "ext001_started": False,
            },
        }

    def test_175_exact_owner_decision_is_valid(self):
        self.assertEqual("APPROVE", rel000.validate_owner_decision_record(self.record)["decision"])

    def test_176_missing_decision_record_fails(self):
        self.assert_reason("OWNER_DECISION_RECORD_MISSING", lambda: rel000.load_owner_decision(self.root / "missing.json"))

    def test_177_invalid_decision_json_fails(self):
        path = self.root / "invalid.json"
        path.write_text("{", encoding="utf-8")
        self.assert_reason("OWNER_DECISION_JSON_INVALID", lambda: rel000.load_owner_decision(path))

    def test_178_decision_scalar_fields_fail_closed(self):
        cases = {
            "format_version": ("wrong", "OWNER_DECISION_FORMAT_INVALID"),
            "decision_id": ("wrong", "OWNER_DECISION_ID_INVALID"),
            "decision": ("REJECT", "OWNER_DECISION_VALUE_INVALID"),
            "decision_statement": ("", "OWNER_DECISION_STATEMENT_EMPTY"),
            "decision_reason": ("", "OWNER_DECISION_REASON_EMPTY"),
            "decided_on": ("not-a-date", "OWNER_DECISION_DATE_INVALID"),
            "decided_by": ("automation", "OWNER_DECISION_ACTOR_INVALID"),
        }
        for field, (value, reason) in cases.items():
            with self.subTest(field=field):
                record = copy.deepcopy(self.record)
                record[field] = value
                self.assert_reason(reason, lambda record=record: rel000.validate_owner_decision_record(record))

    def test_179_modified_statement_fails(self):
        record = copy.deepcopy(self.record)
        record["decision_statement"] = "Apruebo MVP-0"
        self.assert_reason("OWNER_DECISION_STATEMENT_INVALID", lambda: rel000.validate_owner_decision_record(record))

    def test_180_evidence_anchor_fields_fail_closed(self):
        cases = {
            "main_sha": ("a" * 40, "EXT001_STATE_SOURCE_MAIN_MISMATCH"),
            "workflow_run_id": ("1", "OWNER_DECISION_RUN_ID_MISMATCH"),
            "workflow_run_attempt": (2, "OWNER_DECISION_RUN_ATTEMPT_MISMATCH"),
            "artifact_id": (1, "OWNER_DECISION_ARTIFACT_ID_MISMATCH"),
            "artifact_name": ("wrong", "OWNER_DECISION_ARTIFACT_NAME_MISMATCH"),
            "artifact_digest": ("sha256:" + "0" * 64, "OWNER_DECISION_ARTIFACT_DIGEST_MISMATCH"),
        }
        for field, (value, reason) in cases.items():
            with self.subTest(field=field):
                record = copy.deepcopy(self.record)
                record["approved_evidence"][field] = value
                self.assert_reason(reason, lambda record=record: rel000.validate_owner_decision_record(record))

    def test_181_unauthorized_scope_flags_fail(self):
        for field in rel000.OWNER_APPROVAL_SCOPE:
            with self.subTest(field=field):
                record = copy.deepcopy(self.record)
                record["scope"][field] = not rel000.OWNER_APPROVAL_SCOPE[field]
                expected = "EXT001_ALREADY_STARTED" if field == "ext001_started" else "OWNER_DECISION_SCOPE_INVALID"
                self.assert_reason(expected, lambda record=record: rel000.validate_owner_decision_record(record))

    def test_181b_evidence_preservation_anchor_is_exact(self):
        for field, value in {
            "mode": "LIVE_ARTIFACT",
            "manifest_path": "elsewhere.json",
            "snapshot_directory": "elsewhere",
            "historical_artifact_live_access_required": True,
        }.items():
            with self.subTest(field=field):
                record = copy.deepcopy(self.record)
                record["evidence_preservation"][field] = value
                self.assert_reason(
                    "OWNER_DECISION_EVIDENCE_PRESERVATION_INVALID",
                    lambda record=record: rel000.validate_owner_decision_record(record),
                )

    def test_182_historical_artifact_without_ext_and_versioned_false_passes(self):
        artifact = self.validate_artifact()
        ext001 = rel000.validate_ext001_state_document(
            rel000.APPROVED_EVIDENCE_MAIN_SHA,
            rel000.APPROVED_EXT001_SOURCE_BLOB_SHA,
            self.historical_source,
        )
        self.assertFalse(artifact["technical_artifact_contains_ext001_started"])
        self.assertFalse(ext001["ext001_started"])

    def test_183_versioned_ext_field_missing_fails(self):
        source = json.loads(self.historical_source)
        del source["ext001_started"]
        self.assert_reason(
            "EXT001_STARTED_FIELD_MISSING",
            lambda: rel000.validate_ext001_state_document(rel000.APPROVED_EVIDENCE_MAIN_SHA, rel000.APPROVED_EXT001_SOURCE_BLOB_SHA, json.dumps(source)),
        )

    def test_184_versioned_ext_true_fails(self):
        source = json.loads(self.historical_source)
        source["ext001_started"] = True
        self.assert_reason(
            "EXT001_ALREADY_STARTED",
            lambda: rel000.validate_ext001_state_document(rel000.APPROVED_EVIDENCE_MAIN_SHA, rel000.APPROVED_EXT001_SOURCE_BLOB_SHA, json.dumps(source)),
        )

    def test_185_versioned_ext_string_fails(self):
        source = json.loads(self.historical_source)
        source["ext001_started"] = "false"
        self.assert_reason(
            "EXT001_STARTED_FIELD_TYPE_INVALID",
            lambda: rel000.validate_ext001_state_document(rel000.APPROVED_EVIDENCE_MAIN_SHA, rel000.APPROVED_EXT001_SOURCE_BLOB_SHA, json.dumps(source)),
        )

    def test_186_ext_blob_mismatch_fails(self):
        self.assert_reason(
            "EXT001_STATE_SOURCE_BLOB_MISMATCH",
            lambda: rel000.validate_ext001_state_document(rel000.APPROVED_EVIDENCE_MAIN_SHA, "0" * 40, self.historical_source),
        )

    def test_187_ext_main_mismatch_fails(self):
        self.assert_reason(
            "EXT001_STATE_SOURCE_MAIN_MISMATCH",
            lambda: rel000.validate_ext001_state_document("0" * 40, rel000.APPROVED_EXT001_SOURCE_BLOB_SHA, self.historical_source),
        )

    def test_188_technical_artifact_missing_fails(self):
        self.assert_reason(
            "APPROVED_ARTIFACT_INACCESSIBLE",
            lambda: rel000.validate_approved_artifact(
                self.valid_metadata(), self.root / "missing.zip", now=rel000.dt.datetime(2026, 8, 2, tzinfo=rel000.dt.timezone.utc)
            ),
        )

    def test_189_artifact_expired_fails(self):
        metadata = self.valid_metadata()
        metadata["expired"] = True
        self.assert_reason("APPROVED_ARTIFACT_EXPIRED", lambda: self.validate_artifact(metadata=metadata))

    def test_190_artifact_content_allowlist_fails(self):
        path = self.valid_zip()
        with zipfile.ZipFile(path, "a") as archive:
            archive.writestr("fifth.json", "{}")
        self.assert_reason("APPROVED_ARTIFACT_CONTENT_INVALID", lambda: self.validate_artifact(zip_path=path))

    def test_191_artifact_digest_recalculation_fails(self):
        path = self.valid_zip()
        metadata = self.valid_metadata()
        metadata["size_in_bytes"] = path.stat().st_size
        self.assert_reason(
            "APPROVED_ARTIFACT_ZIP_DIGEST_MISMATCH",
            lambda: self._validate_digest_failure(metadata, path),
        )

    def _validate_digest_failure(self, metadata, path):
        with patch.object(rel000, "APPROVED_ARTIFACT_ZIP_SIZE", path.stat().st_size):
            return rel000.validate_approved_artifact(
                metadata,
                path,
                now=rel000.dt.datetime(2026, 8, 2, tzinfo=rel000.dt.timezone.utc),
            )

    def test_192_invalid_technical_evidence_fails(self):
        path = self.valid_zip()
        rewritten = self.root / "invalid-technical.zip"
        with zipfile.ZipFile(path) as source, zipfile.ZipFile(rewritten, "w") as target:
            for name in source.namelist():
                value = json.loads(source.read(name))
                if name == "rel000-internal-release-report.json":
                    value["technical_evidence_status"] = "FAILED"
                target.writestr(name, json.dumps(value))
        self.assert_reason("APPROVED_ARTIFACT_FILE_SIZE_MISMATCH", lambda: self.validate_artifact(zip_path=rewritten))

    def test_193_green_ci_merge_artifact_or_pr_metadata_do_not_infer_approval(self):
        base = {
            "owner_approval_status": "PENDING",
            "release_candidate_status": "BLOCKED_BY_OWNER_DECISION",
            "dependency_security_status": "PASSED",
            "rel000_def_001_status": "RESOLVED",
            "normative_scope_status": "RESOLVED",
            "normative_scope_decision": "FIN001_MOVED_TO_MVP1",
            "audit_tracking_gap_detected": False,
            "audit_tracking_gap_count": 0,
        }
        for irrelevant in ({"ci": "success"}, {"merged": True}, {"artifact_valid": True}, {"pr_body": "approved"}):
            with self.subTest(irrelevant=irrelevant):
                report = {**base, **irrelevant}
                rel000.validate_owner_state(report)
                self.assertEqual("PENDING", report["owner_approval_status"])

    def test_194_valid_approval_emits_internal_state_and_explicit_ext_false(self):
        report = rel000.apply_owner_approval(
            self.approved_report(), self.approval(), rel000.NORMAL_RELEASE_EVIDENCE
        )
        rel000.validate_approved_owner_state(report)
        self.assertEqual("APPROVED", report["owner_approval_status"])
        self.assertEqual("APPROVED_FOR_MVP0_INTERNAL", report["release_candidate_status"])
        self.assertFalse(report["ext001_started"])
        self.assertFalse(report["technical_artifact_contains_ext001_started"])
        self.assertEqual("VERSIONED_REDACTED_SNAPSHOT", report["approved_evidence_storage"])
        self.assertFalse(report["approved_evidence_live_artifact_required"])
        self.assertEqual(4, report["approved_evidence_snapshot_file_count"])
        self.assertNotIn("https://", json.dumps(report))

    def test_195_inventory_changes_only_rel000(self):
        historical = json.loads(self.historical_source)
        current = json.loads((REPOSITORY_ROOT / rel000.APPROVED_EXT001_SOURCE_PATH).read_text(encoding="utf-8"))
        old = {item["id"]: item for item in historical["items"]}
        new = {item["id"]: item for item in current["items"]}
        changed = [item_id for item_id in old if old[item_id] != new[item_id]]
        self.assertEqual(["REL-000"], changed)
        self.assertEqual(29, len(new))
        self.assertEqual(29, sum(item["implementation_status"] == "VERIFIED" for item in new.values()))
        self.assertEqual([], [item["id"] for item in new.values() if item["implementation_status"] == "BLOCKED"])

    def test_196_public_allowlist_stays_four_json(self):
        self.assertEqual(
            {
                "rel000-internal-release-report.json",
                "rel000-p0-evidence.json",
                "rel000-cross-tenant-evidence.json",
                "rel000-rollback-evidence.json",
            },
            rel000.OUTPUT_FILES,
        )
        self.assertNotIn("mvp-0-owner-decision.json", rel000.OUTPUT_FILES)

    def test_197_missing_versioned_ext_source_fails(self):
        self.assert_reason(
            "EXT001_STATE_SOURCE_MISSING",
            lambda: rel000.validate_ext001_state_source(self.root, rel000.APPROVED_EVIDENCE_MAIN_SHA),
        )

    def test_198_mvp0_ext_state_missing_or_wrong_type_fails(self):
        self.assert_reason(
            "EXT001_STARTED_FIELD_MISSING",
            lambda: rel000.validate_mvp0_extension_state({}),
        )
        self.assert_reason(
            "EXT001_STARTED_FIELD_TYPE_INVALID",
            lambda: rel000.validate_mvp0_extension_state({"ext001_started": "false"}),
        )

    def test_199_open_security_issues_fail(self):
        self.assert_reason(
            "OWNER_APPROVAL_ISSUE_5_OPEN",
            lambda: rel000.validate_owner_approval_issues({"state": "OPEN"}, {"state": "CLOSED"}),
        )
        self.assert_reason(
            "OWNER_APPROVAL_ISSUE_30_OPEN",
            lambda: rel000.validate_owner_approval_issues({"state": "CLOSED"}, {"state": "OPEN"}),
        )

    def test_200_security_or_technical_failure_blocks_transition(self):
        security = self.approved_report()
        security["dependency_security_status"] = "FAILED"
        self.assert_reason(
            "OWNER_APPROVAL_DEPENDENCY_SECURITY_NOT_PASSED",
            lambda: rel000.apply_owner_approval(
                security, self.approval(), rel000.NORMAL_RELEASE_EVIDENCE
            ),
        )
        pending = self.approved_report()
        pending["dependency_security_status"] = "REMEDIATED_PENDING_MERGE"
        self.assert_reason(
            "OWNER_APPROVAL_DEPENDENCY_SECURITY_NOT_PASSED",
            lambda: rel000.apply_owner_approval(
                pending, self.approval(), rel000.NORMAL_RELEASE_EVIDENCE
            ),
        )
        technical = self.approved_report()
        technical["technical_evidence_status"] = "FAILED"
        self.assert_reason(
            "OWNER_APPROVAL_TECHNICAL_EVIDENCE_NOT_PASSED",
            lambda: rel000.apply_owner_approval(
                technical, self.approval(), rel000.NORMAL_RELEASE_EVIDENCE
            ),
        )

    def test_200a_security_remediation_preserves_pending_merge_state(self):
        report = rel000.apply_owner_approval(
            self.remediation_report(), self.approval(), rel000.SECURITY_REMEDIATION
        )
        rel000.validate_security_remediation_owner_state(report)
        self.assertEqual("APPROVED", report["owner_approval_status"])
        self.assertEqual("REMEDIATED_PENDING_MERGE", report["dependency_security_status"])
        self.assertNotEqual("PASSED", report["dependency_security_status"])
        self.assertEqual("BLOCKED_BY_SECURITY_REMEDIATION_MERGE", report["release_candidate_status"])
        self.assertEqual("SECURITY_REMEDIATION_READY_FOR_MERGE", report["technical_gate_outcome"])
        self.assertEqual("REL000_SECURITY_REMEDIATION_READY_FOR_MERGE", report["result"])
        self.assertEqual("OPEN", report["known_security_issues"][0]["state"])
        self.assertEqual("OPEN", report["additional_security_tracking_issue"]["state"])

    def test_200b_security_remediation_rejects_other_dependency_states(self):
        for status in ("BLOCKED", "PASSED"):
            with self.subTest(status=status):
                report = self.remediation_report()
                report["dependency_security_status"] = status
                self.assert_reason(
                    "OWNER_APPROVAL_DEPENDENCY_SECURITY_NOT_PASSED",
                    lambda report=report: rel000.apply_owner_approval(
                        report, self.approval(), rel000.SECURITY_REMEDIATION
                    ),
                )

    def test_200c_security_remediation_rejects_failed_technical_evidence(self):
        report = self.remediation_report()
        report["technical_evidence_status"] = "FAILED"
        self.assert_reason(
            "OWNER_APPROVAL_TECHNICAL_EVIDENCE_NOT_PASSED",
            lambda: rel000.apply_owner_approval(
                report, self.approval(), rel000.SECURITY_REMEDIATION
            ),
        )

    def test_200d_security_remediation_rejects_invalid_durable_approval(self):
        approval = self.approval()
        approval["artifact"]["storage"] = "LIVE_ARTIFACT"
        self.assert_reason(
            "SECURITY_REMEDIATION_OWNER_STATE_INVALID",
            lambda: rel000.validate_security_remediation_owner_state(
                rel000.apply_owner_approval(
                    self.remediation_report(), approval, rel000.SECURITY_REMEDIATION
                )
            ),
        )

    def test_200e_owner_transition_rejects_unknown_mode(self):
        self.assert_reason(
            "REL000_MODE_INVALID",
            lambda: rel000.apply_owner_approval(
                self.approved_report(), self.approval(), "UNKNOWN"
            ),
        )

    def test_201_live_artifact_metadata_fields_fail_closed(self):
        cases = {
            "id": (1, "APPROVED_ARTIFACT_ID_MISMATCH"),
            "name": ("wrong", "APPROVED_ARTIFACT_NAME_MISMATCH"),
            "digest": ("sha256:" + "0" * 64, "APPROVED_ARTIFACT_DIGEST_MISMATCH"),
        }
        for field, (value, reason) in cases.items():
            with self.subTest(field=field):
                metadata = self.valid_metadata()
                metadata[field] = value
                self.assert_reason(reason, lambda metadata=metadata: self.validate_artifact(metadata=metadata))

    def test_202_live_artifact_run_and_source_fail_closed(self):
        run = self.valid_metadata()
        run["workflow_run"]["id"] = 1
        self.assert_reason("APPROVED_ARTIFACT_RUN_MISMATCH", lambda: self.validate_artifact(metadata=run))
        source = self.valid_metadata()
        source["workflow_run"]["head_sha"] = "0" * 40
        self.assert_reason("APPROVED_ARTIFACT_SOURCE_SHA_MISMATCH", lambda: self.validate_artifact(metadata=source))


class DurableApprovedEvidenceTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-durable-tests-")
        self.root = Path(self.temp.name) / "repository"
        self.snapshot = self.root / rel000.APPROVED_SNAPSHOT_DIRECTORY
        self.snapshot.parent.mkdir(parents=True)
        shutil.copytree(REPOSITORY_ROOT / rel000.APPROVED_SNAPSHOT_DIRECTORY, self.snapshot)
        self.manifest = self.root / rel000.APPROVED_SNAPSHOT_MANIFEST_PATH
        self.versioned = {
            relative: (self.root / relative).read_bytes()
            for relative in (
                rel000.APPROVED_SNAPSHOT_MANIFEST_PATH,
                *(f"{rel000.APPROVED_SNAPSHOT_DIRECTORY}/{name}" for name in rel000.APPROVED_SNAPSHOT_FILES),
            )
        }

    def tearDown(self) -> None:
        self.temp.cleanup()

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def validate_snapshot(self, *, loader=None):
        return rel000.validate_approved_evidence_snapshot(
            self.root,
            self.manifest,
            self.snapshot,
            "f" * 40,
            versioned_bytes_loader=loader or (lambda relative: self.versioned[relative]),
        )

    def metadata(self, zip_path: Path) -> dict:
        return {
            "id": rel000.APPROVED_ARTIFACT_ID,
            "name": rel000.APPROVED_ARTIFACT_NAME,
            "size_in_bytes": zip_path.stat().st_size,
            "digest": rel000.APPROVED_ARTIFACT_DIGEST,
            "expired": False,
            "created_at": rel000.APPROVED_ARTIFACT_CREATED_AT,
            "expires_at": rel000.APPROVED_ARTIFACT_EXPIRES_AT,
            "workflow_run": {
                "id": int(rel000.APPROVED_WORKFLOW_RUN_ID),
                "head_sha": rel000.APPROVED_EVIDENCE_MAIN_SHA,
            },
        }

    def zip_from_snapshot(self, *, omit=None, extra=None, overrides=None) -> Path:
        path = Path(self.temp.name) / f"capture-{len(list(Path(self.temp.name).glob('*.zip')))}.zip"
        overrides = overrides or {}
        with zipfile.ZipFile(path, "w", compression=zipfile.ZIP_DEFLATED) as archive:
            for name in sorted(rel000.APPROVED_SNAPSHOT_FILES):
                if name == omit:
                    continue
                archive.writestr(name, overrides.get(name, (self.snapshot / name).read_bytes()))
            if extra:
                archive.writestr(extra, b"{}")
        return path

    def capture(self, zip_path: Path, output: Path, metadata=None):
        value = metadata or self.metadata(zip_path)
        metadata_path = Path(self.temp.name) / f"metadata-{len(list(Path(self.temp.name).glob('metadata-*.json')))}.json"
        metadata_path.write_text(json.dumps(value), encoding="utf-8")
        with patch.object(rel000, "APPROVED_ARTIFACT_ZIP_SIZE", zip_path.stat().st_size), patch.object(
            rel000,
            "sha256_file",
            return_value=rel000.APPROVED_ARTIFACT_DIGEST.removeprefix("sha256:"),
        ):
            return rel000.capture_approved_evidence(
                metadata_path,
                zip_path,
                output,
                now=rel000.dt.datetime(2026, 8, 2, tzinfo=rel000.dt.timezone.utc),
            )

    def rewrite_snapshot_json(self, name: str, mutate) -> dict[str, dict[str, Any]]:
        value = json.loads((self.snapshot / name).read_text(encoding="utf-8"))
        mutate(value)
        raw = (json.dumps(value, ensure_ascii=False, indent=2) + "\n").encode("utf-8")
        (self.snapshot / name).write_bytes(raw)
        expected = copy.deepcopy(rel000.APPROVED_SNAPSHOT_FILES)
        expected[name] = {"size_bytes": len(raw), "sha256": rel000.hashlib.sha256(raw).hexdigest()}
        return expected

    def validate_semantic_mutation(self, name: str, mutate):
        expected = self.rewrite_snapshot_json(name, mutate)
        with patch.object(rel000, "APPROVED_SNAPSHOT_FILES", expected):
            rel000.write_json(self.manifest, rel000.approved_snapshot_manifest())
            return self.validate_snapshot(loader=lambda relative: (self.root / relative).read_bytes())

    def test_205_valid_snapshot_passes_without_live_artifact(self):
        with patch.object(rel000, "validate_approved_artifact", side_effect=AssertionError("network path used")):
            result = self.validate_snapshot()
        self.assertEqual("VERSIONED_REDACTED_SNAPSHOT", result["storage"])
        self.assertFalse(result["live_artifact_required"])

    def test_206_snapshot_validation_does_not_use_current_date(self):
        class ExplodingDateTime:
            @classmethod
            def now(cls, *_args, **_kwargs):
                raise AssertionError("current date must not be consulted")

        with patch.object(rel000.dt, "datetime", ExplodingDateTime):
            self.validate_snapshot()

    def test_207_capture_valid_metadata_and_zip_is_byte_exact(self):
        zip_path = self.zip_from_snapshot()
        output = Path(self.temp.name) / "captured"
        manifest = self.capture(zip_path, output)
        self.assertEqual(manifest, json.loads((output / "approved-evidence-manifest.json").read_text(encoding="utf-8")))
        self.assertEqual(zip_path.stat().st_size, manifest["capture"]["artifact_zip_size_bytes"])
        for name in rel000.APPROVED_SNAPSHOT_FILES:
            self.assertEqual((self.snapshot / name).read_bytes(), (output / name).read_bytes())

    def test_208_capture_metadata_digest_and_expiry_fail_closed(self):
        zip_path = self.zip_from_snapshot()
        for field, value, reason in (
            ("id", 1, "APPROVED_ARTIFACT_ID_MISMATCH"),
            ("digest", "sha256:" + "0" * 64, "APPROVED_ARTIFACT_DIGEST_MISMATCH"),
            ("expired", True, "APPROVED_ARTIFACT_EXPIRED"),
        ):
            with self.subTest(field=field):
                metadata = self.metadata(zip_path)
                metadata[field] = value
                self.assert_reason(reason, lambda metadata=metadata: self.capture(zip_path, Path(self.temp.name) / f"out-{field}", metadata))

    def test_209_capture_rejects_missing_and_additional_files(self):
        for zip_path in (
            self.zip_from_snapshot(omit="rel000-rollback-evidence.json"),
            self.zip_from_snapshot(extra="extra.json"),
        ):
            with self.subTest(zip=zip_path.name):
                self.assert_reason(
                    "APPROVED_ARTIFACT_CONTENT_INVALID",
                    lambda zip_path=zip_path: self.capture(zip_path, Path(self.temp.name) / f"out-{zip_path.stem}"),
                )

    def test_210_capture_rejects_file_hash_or_size_change(self):
        name = "rel000-cross-tenant-evidence.json"
        original = (self.snapshot / name).read_bytes()
        for changed, reason in ((original + b"\n", "APPROVED_ARTIFACT_FILE_SIZE_MISMATCH"), (b"!" + original[1:], "APPROVED_ARTIFACT_FILE_HASH_MISMATCH")):
            zip_path = self.zip_from_snapshot(overrides={name: changed})
            with self.subTest(reason=reason):
                self.assert_reason(reason, lambda zip_path=zip_path: self.capture(zip_path, Path(self.temp.name) / f"out-{reason}"))

    def test_211_capture_rejects_invalid_json_and_secret(self):
        name = "rel000-cross-tenant-evidence.json"
        invalid = b"!" + (self.snapshot / name).read_bytes()[1:]
        zip_path = self.zip_from_snapshot(overrides={name: invalid})
        expected = copy.deepcopy(rel000.APPROVED_SNAPSHOT_FILES)
        expected[name] = {"size_bytes": len(invalid), "sha256": rel000.hashlib.sha256(invalid).hexdigest()}
        with patch.object(rel000, "APPROVED_SNAPSHOT_FILES", expected):
            self.assert_reason(
                "APPROVED_ARTIFACT_CONTENT_INVALID",
                lambda: self.capture(zip_path, Path(self.temp.name) / "invalid-json"),
            )
        self.assert_reason(
            "REDACTION_FORBIDDEN_VALUE",
            lambda: rel000._assert_snapshot_redacted({"x.json": {"contact": "owner@example.com"}}),
        )

    def test_212_capture_rejects_existing_output_and_cleans_partial_failure(self):
        zip_path = self.zip_from_snapshot()
        existing = Path(self.temp.name) / "existing"
        existing.mkdir()
        (existing / "keep.txt").write_text("keep", encoding="utf-8")
        self.assert_reason("APPROVED_SNAPSHOT_OUTPUT_EXISTS", lambda: self.capture(zip_path, existing))
        output = Path(self.temp.name) / "partial"
        with patch.object(Path, "write_bytes", side_effect=OSError("synthetic write failure")):
            with self.assertRaises(OSError):
                self.capture(zip_path, output)
        self.assertFalse(output.exists())

    def test_213_capture_rejects_symlink_output(self):
        link = Path(self.temp.name) / "output-link"
        original = Path.is_symlink
        with patch.object(Path, "is_symlink", lambda path: True if path == link else original(path)):
            self.assert_reason("APPROVED_SNAPSHOT_OUTPUT_EXISTS", lambda: self.capture(self.zip_from_snapshot(), link))

    def test_214_snapshot_manifest_failures(self):
        cases = {
            "format_version": "wrong",
            "decision_id": "wrong",
        }
        for field, value in cases.items():
            with self.subTest(field=field):
                manifest = json.loads(self.manifest.read_text(encoding="utf-8"))
                manifest[field] = value
                self.manifest.write_text(json.dumps(manifest), encoding="utf-8")
                self.assert_reason("APPROVED_SNAPSHOT_MANIFEST_INVALID", self.validate_snapshot)
                self.manifest.write_bytes(self.versioned[rel000.APPROVED_SNAPSHOT_MANIFEST_PATH])

    def test_215_snapshot_anchor_and_file_list_failures(self):
        manifest = json.loads(self.manifest.read_text(encoding="utf-8"))
        manifest["capture"]["artifact_id"] = 1
        self.manifest.write_text(json.dumps(manifest), encoding="utf-8")
        self.assert_reason("APPROVED_SNAPSHOT_MANIFEST_INVALID", self.validate_snapshot)
        self.manifest.write_bytes(self.versioned[rel000.APPROVED_SNAPSHOT_MANIFEST_PATH])
        (self.snapshot / "extra.json").write_text("{}", encoding="utf-8")
        self.assert_reason("APPROVED_SNAPSHOT_FILE_LIST_INVALID", self.validate_snapshot)

    def test_216_snapshot_missing_modified_and_not_versioned_fail(self):
        target = self.snapshot / "rel000-rollback-evidence.json"
        original = target.read_bytes()
        target.unlink()
        self.assert_reason("APPROVED_SNAPSHOT_FILE_LIST_INVALID", self.validate_snapshot)
        target.write_bytes(original + b"\n")
        self.assert_reason("APPROVED_SNAPSHOT_FILE_SIZE_MISMATCH", self.validate_snapshot)
        target.write_bytes(original)
        self.assert_reason(
            "APPROVED_SNAPSHOT_NOT_VERSIONED",
            lambda: self.validate_snapshot(loader=lambda relative: b"wrong" if relative.endswith(target.name) else self.versioned[relative]),
        )

    def test_217_snapshot_rejects_path_traversal_and_symlink(self):
        manifest = json.loads(self.manifest.read_text(encoding="utf-8"))
        manifest["files"][0]["name"] = "../escape.json"
        self.manifest.write_text(json.dumps(manifest), encoding="utf-8")
        self.assert_reason("APPROVED_SNAPSHOT_MANIFEST_INVALID", self.validate_snapshot)
        self.manifest.write_bytes(self.versioned[rel000.APPROVED_SNAPSHOT_MANIFEST_PATH])
        target = self.snapshot / "rel000-rollback-evidence.json"
        original = Path.is_symlink
        with patch.object(Path, "is_symlink", lambda path: True if path == target else original(path)):
            self.assert_reason("APPROVED_SNAPSHOT_LINK_REJECTED", self.validate_snapshot)

    def test_218_snapshot_rejects_technical_provenance_inventory_and_ext_drift(self):
        report_name = "rel000-internal-release-report.json"
        self.assert_reason(
            "APPROVED_TECHNICAL_EVIDENCE_INVALID",
            lambda: self.validate_semantic_mutation(report_name, lambda value: value.__setitem__("technical_evidence_status", "FAILED")),
        )

    def test_219_snapshot_rejects_provenance_drift(self):
        self.assert_reason(
            "APPROVED_ARTIFACT_PROVENANCE_INVALID",
            lambda: self.validate_semantic_mutation(
                "rel000-internal-release-report.json",
                lambda value: value["execution_provenance"].__setitem__("mixed_attempt_evidence", True),
            ),
        )

    def test_220_snapshot_rejects_inventory_drift(self):
        self.assert_reason(
            "APPROVED_TECHNICAL_EVIDENCE_INVALID",
            lambda: self.validate_semantic_mutation(
                "rel000-internal-release-report.json",
                lambda value: value.__setitem__("mvp0_p0_items_verified", 29),
            ),
        )

    def test_221_snapshot_rejects_fabricated_historical_ext_state(self):
        self.assert_reason(
            "APPROVED_ARTIFACT_SCHEMA_DRIFT",
            lambda: self.validate_semantic_mutation(
                "rel000-internal-release-report.json",
                lambda value: value.__setitem__("ext001_started", False),
            ),
        )

    def test_222_snapshot_rejects_missing_or_invalid_manifest(self):
        original = self.manifest.read_bytes()
        self.manifest.unlink()
        self.assert_reason("APPROVED_SNAPSHOT_MISSING", self.validate_snapshot)
        self.manifest.write_text("{", encoding="utf-8")
        self.assert_reason("APPROVED_SNAPSHOT_MANIFEST_INVALID", self.validate_snapshot)
        self.manifest.write_bytes(original)

    def test_223_snapshot_rejects_historical_anchor_drift(self):
        cases = {
            "artifact_id": 1,
            "artifact_zip_sha256": "0" * 64,
            "source_sha": "0" * 40,
        }
        original = self.manifest.read_bytes()
        for field, value in cases.items():
            with self.subTest(field=field):
                manifest = json.loads(original)
                manifest["capture"][field] = value
                self.manifest.write_text(json.dumps(manifest), encoding="utf-8")
                self.assert_reason("APPROVED_SNAPSHOT_MANIFEST_INVALID", self.validate_snapshot)
        self.manifest.write_bytes(original)

    def test_224_snapshot_rejects_duplicate_or_incomplete_manifest_list(self):
        original = self.manifest.read_bytes()
        for mutate in (
            lambda files: files.append(copy.deepcopy(files[0])),
            lambda files: files.pop(),
        ):
            manifest = json.loads(original)
            mutate(manifest["files"])
            self.manifest.write_text(json.dumps(manifest), encoding="utf-8")
            self.assert_reason("APPROVED_SNAPSHOT_MANIFEST_INVALID", self.validate_snapshot)
        self.manifest.write_bytes(original)

    def test_225_snapshot_rejects_same_size_hash_change_and_invalid_json(self):
        target = self.snapshot / "rel000-cross-tenant-evidence.json"
        original = target.read_bytes()
        changed = b"!" + original[1:]
        target.write_bytes(changed)
        self.assert_reason("APPROVED_SNAPSHOT_FILE_HASH_MISMATCH", self.validate_snapshot)
        expected = copy.deepcopy(rel000.APPROVED_SNAPSHOT_FILES)
        expected[target.name] = {"size_bytes": len(changed), "sha256": rel000.hashlib.sha256(changed).hexdigest()}
        with patch.object(rel000, "APPROVED_SNAPSHOT_FILES", expected):
            rel000.write_json(self.manifest, rel000.approved_snapshot_manifest())
            self.assert_reason(
                "APPROVED_SNAPSHOT_JSON_INVALID",
                lambda: self.validate_snapshot(loader=lambda relative: (self.root / relative).read_bytes()),
            )


class WorkflowProvenanceTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-provenance-tests-")
        self.root = Path(self.temp.name)
        self.fixture = json.loads(
            (REPOSITORY_ROOT / "tests/fixtures/rel-000/partial-rerun-provenance.json").read_text(
                encoding="utf-8"
            )
        )
        self.sha = self.fixture["head_sha"]
        self.trace = {
            "source_head_sha": self.sha,
            "tested_git_sha": self.sha,
            "base_main_sha": self.sha,
        }

    def tearDown(self) -> None:
        self.temp.cleanup()

    def write_manifest(self, payload=None, name="provenance.json") -> Path:
        path = self.root / name
        path.write_text(json.dumps(payload if payload is not None else self.fixture), encoding="utf-8")
        return path

    def validate(self, payload=None, *, current_attempt=None):
        value = payload if payload is not None else self.fixture
        attempt = current_attempt if current_attempt is not None else value.get("current_attempt")
        return rel000.validate_workflow_provenance(
            self.write_manifest(value),
            self.trace,
            self.fixture["workflow_run_id"],
            attempt,
        )

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def attempt_one(self):
        payload = copy.deepcopy(self.fixture)
        payload["current_attempt"] = 1
        payload["jobs"] = [job for job in payload["jobs"] if job["run_attempt"] == 1]
        for job in payload["jobs"]:
            job["status"] = "completed"
            job["conclusion"] = "success"
        jobs = {job["job_key"]: job for job in payload["jobs"]}
        for artifact in payload["artifacts"]:
            artifact["producer_attempt"] = 1
            artifact["producer_job_id"] = jobs[artifact["job_key"]]["job_id"]
        return payload

    def full_rerun(self):
        payload = self.attempt_one()
        payload["current_attempt"] = 2
        first_attempt = copy.deepcopy(payload["jobs"])
        for job in first_attempt:
            rerun = copy.deepcopy(job)
            rerun["job_id"] += 100000000
            rerun["run_attempt"] = 2
            if rerun["job_key"] == "rel000":
                rerun["status"] = "in_progress"
                rerun["conclusion"] = ""
            payload["jobs"].append(rerun)
        jobs = {
            job["job_key"]: job for job in payload["jobs"] if job["run_attempt"] == 2
        }
        for index, artifact in enumerate(payload["artifacts"], start=1):
            artifact["producer_attempt"] = 2
            artifact["producer_job_id"] = jobs[artifact["job_key"]]["job_id"]
            artifact["artifact_id"] += 100000000
            artifact["artifact_digest"] = f"{index:x}" * 64
        return payload

    def write_partial_raw_metadata(self):
        raw = self.root / "raw"
        raw.mkdir()
        attempt_one_jobs = []
        for index, job in enumerate(item for item in self.fixture["jobs"] if item["run_attempt"] == 1):
            attempt_one_jobs.append(
                {
                    "id": job["job_id"],
                    "name": job["job_name"],
                    "run_attempt": 1,
                    "status": job["status"],
                    "conclusion": job["conclusion"],
                    "started_at": f"2026-08-02T08:25:{index:02d}Z",
                    "completed_at": f"2026-08-02T08:30:{index:02d}Z",
                }
            )
        (raw / "attempt-1-run.json").write_text(
            json.dumps(
                {
                    "id": int(self.fixture["workflow_run_id"]),
                    "run_attempt": 1,
                    "head_sha": self.sha,
                    "run_started_at": "2026-08-02T08:24:51Z",
                }
            ),
            encoding="utf-8",
        )
        (raw / "attempt-1-jobs.json").write_text(
            json.dumps({"total_count": 13, "jobs": attempt_one_jobs}), encoding="utf-8"
        )
        actual_attempt_two = {
            job["job_key"]: job for job in self.fixture["jobs"] if job["run_attempt"] == 2
        }
        attempt_two_jobs = []
        for index, prior in enumerate(attempt_one_jobs):
            key = next(
                key for key, name in rel000.AUTHORITATIVE_JOB_NAMES.items() if name == prior["name"]
            )
            if key in actual_attempt_two:
                actual = actual_attempt_two[key]
                attempt_two_jobs.append(
                    {
                        "id": actual["job_id"],
                        "name": actual["job_name"],
                        "run_attempt": 2,
                        "status": actual["status"],
                        "conclusion": actual["conclusion"],
                        "started_at": f"2026-08-02T09:00:{index:02d}Z",
                        "completed_at": f"2026-08-02T09:02:{index:02d}Z",
                    }
                )
            else:
                retained = copy.deepcopy(prior)
                retained["id"] += 100000000
                retained["run_attempt"] = 2
                attempt_two_jobs.append(retained)
        (raw / "attempt-2-run.json").write_text(
            json.dumps(
                {
                    "id": int(self.fixture["workflow_run_id"]),
                    "run_attempt": 2,
                    "head_sha": self.sha,
                    "run_started_at": "2026-08-02T08:59:34Z",
                }
            ),
            encoding="utf-8",
        )
        (raw / "attempt-2-jobs.json").write_text(
            json.dumps({"total_count": 13, "jobs": attempt_two_jobs}), encoding="utf-8"
        )
        raw_artifacts = {
            "artifacts": [
                {
                    "id": artifact["artifact_id"],
                    "name": artifact["artifact_name"],
                    "digest": artifact["artifact_digest"],
                    "expired": False,
                    "workflow_run": {
                        "id": int(self.fixture["workflow_run_id"]),
                        "head_sha": self.sha,
                    },
                }
                for artifact in self.fixture["artifacts"]
            ]
        }
        artifacts_path = raw / "artifacts.json"
        artifacts_path.write_text(json.dumps(raw_artifacts), encoding="utf-8")
        outputs = json.dumps(
            [
                {
                    "artifact_name": artifact["artifact_name"],
                    "artifact_id": str(artifact["artifact_id"]),
                    "artifact_digest": artifact["artifact_digest"],
                }
                for artifact in self.fixture["artifacts"]
            ]
        )
        return raw, artifacts_path, outputs

    def test_131_attempt_one_provenance_passes(self):
        result = self.validate(self.attempt_one())
        self.assertFalse(result["report"]["mixed_attempt_evidence"])

    def test_132_full_rerun_provenance_passes(self):
        attempt_one = self.attempt_one()
        rerun = self.full_rerun()
        result = self.validate(rerun)
        self.assertFalse(result["report"]["mixed_attempt_evidence"])
        self.assertTrue(all(item["producer_attempt"] == 2 for item in result["report"]["jobs"]))
        old_artifacts = {item["job_key"]: item for item in attempt_one["artifacts"]}
        new_artifacts = {item["job_key"]: item for item in rerun["artifacts"]}
        self.assertTrue(
            all(new_artifacts[key]["artifact_id"] != old_artifacts[key]["artifact_id"] for key in new_artifacts)
        )
        self.assertTrue(
            all(
                new_artifacts[key]["artifact_digest"] != old_artifacts[key]["artifact_digest"]
                for key in new_artifacts
            )
        )
        reported = {item["job"]: item for item in result["report"]["jobs"]}
        for key, artifact in new_artifacts.items():
            self.assertEqual(artifact["artifact_id"], reported[key]["artifact_id"])
            self.assertEqual(f"sha256:{artifact['artifact_digest']}", reported[key]["artifact_digest"])

    def test_133_partial_rerun_provenance_passes(self):
        result = self.validate()
        self.assertTrue(result["report"]["mixed_attempt_evidence"])
        attempts = {item["job"]: item["producer_attempt"] for item in result["report"]["jobs"]}
        self.assertEqual(2, attempts["realtime-e2e"])
        self.assertEqual(1, attempts["dotnet"])
        retained = next(item for item in result["report"]["jobs"] if item["job"] == "dotnet")
        expected = next(item for item in self.fixture["artifacts"] if item["job_key"] == "dotnet")
        self.assertEqual(expected["artifact_id"], retained["artifact_id"])
        self.assertEqual(expected["artifact_digest"], retained["artifact_digest"])

    def test_134_attempt_n_uses_each_latest_executed_job(self):
        payload = self.attempt_one()
        payload["current_attempt"] = 4
        next_id = 99000000000
        for attempt, keys in ((2, ("dotnet", "rel000")), (3, ("realtime-e2e", "rel000")), (4, ("outbox-signalr-delivery", "rel000"))):
            for key in keys:
                source = next(job for job in payload["jobs"] if job["job_key"] == key)
                job = copy.deepcopy(source)
                job["job_id"] = next_id
                next_id += 1
                job["run_attempt"] = attempt
                job["status"] = "in_progress" if key == "rel000" and attempt == 4 else "completed"
                job["conclusion"] = "" if key == "rel000" and attempt == 4 else "success"
                payload["jobs"].append(job)
        latest = {}
        for job in payload["jobs"]:
            if job["job_key"] not in latest or job["run_attempt"] > latest[job["job_key"]]["run_attempt"]:
                latest[job["job_key"]] = job
        for artifact in payload["artifacts"]:
            job = latest[artifact["job_key"]]
            artifact["producer_attempt"] = job["run_attempt"]
            artifact["producer_job_id"] = job["job_id"]
        result = self.validate(payload)
        attempts = {item["job"]: item["producer_attempt"] for item in result["report"]["jobs"]}
        self.assertEqual(2, attempts["dotnet"])
        self.assertEqual(3, attempts["realtime-e2e"])
        self.assertEqual(4, attempts["outbox-signalr-delivery"])

    def test_135_stale_signalr_artifact_after_rerun_fails(self):
        payload = copy.deepcopy(self.fixture)
        artifact = next(item for item in payload["artifacts"] if item["job_key"] == "realtime-e2e")
        artifact["producer_attempt"] = 1
        artifact["producer_job_id"] = 91474837038
        self.assert_reason("WORKFLOW_PROVENANCE_ARTIFACT_STALE_AFTER_RERUN", lambda: self.validate(payload))

    def test_136_full_rerun_rejects_attempt_one_artifact(self):
        payload = self.full_rerun()
        artifact = next(item for item in payload["artifacts"] if item["job_key"] == "dotnet")
        old_artifact = next(item for item in self.attempt_one()["artifacts"] if item["job_key"] == "dotnet")
        artifact.update(old_artifact)
        self.assert_reason("WORKFLOW_PROVENANCE_ARTIFACT_STALE_AFTER_RERUN", lambda: self.validate(payload))

    def test_137_latest_producer_failure_fails(self):
        payload = copy.deepcopy(self.fixture)
        latest = next(job for job in payload["jobs"] if job["job_key"] == "realtime-e2e" and job["run_attempt"] == 2)
        latest["conclusion"] = "failure"
        self.assert_reason("WORKFLOW_PROVENANCE_PRODUCER_NOT_SUCCESSFUL", lambda: self.validate(payload))

    def test_138_latest_producer_cancelled_fails(self):
        payload = copy.deepcopy(self.fixture)
        latest = next(job for job in payload["jobs"] if job["job_key"] == "realtime-e2e" and job["run_attempt"] == 2)
        latest["conclusion"] = "cancelled"
        self.assert_reason("WORKFLOW_PROVENANCE_PRODUCER_NOT_SUCCESSFUL", lambda: self.validate(payload))

    def test_139_latest_producer_skipped_fails(self):
        payload = copy.deepcopy(self.fixture)
        latest = next(job for job in payload["jobs"] if job["job_key"] == "realtime-e2e" and job["run_attempt"] == 2)
        latest["conclusion"] = "skipped"
        self.assert_reason("WORKFLOW_PROVENANCE_PRODUCER_NOT_SUCCESSFUL", lambda: self.validate(payload))

    def test_140_producer_attempt_future_fails(self):
        payload = copy.deepcopy(self.fixture)
        payload["artifacts"][0]["producer_attempt"] = 3
        self.assert_reason("WORKFLOW_PROVENANCE_PRODUCER_ATTEMPT_FUTURE", lambda: self.validate(payload))

    def test_141_producer_attempt_zero_fails(self):
        payload = copy.deepcopy(self.fixture)
        payload["artifacts"][0]["producer_attempt"] = 0
        self.assert_reason("WORKFLOW_PROVENANCE_PRODUCER_ATTEMPT_INVALID", lambda: self.validate(payload))

    def test_142_producer_attempt_missing_fails(self):
        payload = copy.deepcopy(self.fixture)
        del payload["artifacts"][0]["producer_attempt"]
        self.assert_reason("WORKFLOW_PROVENANCE_PRODUCER_ATTEMPT_MISSING", lambda: self.validate(payload))

    def test_143_producer_attempt_absent_from_jobs_fails(self):
        payload = copy.deepcopy(self.fixture)
        payload["artifacts"][0]["producer_attempt"] = 2
        self.assert_reason("WORKFLOW_PROVENANCE_PRODUCER_ATTEMPT_UNKNOWN", lambda: self.validate(payload))

    def test_144_wrong_run_id_fails(self):
        payload = copy.deepcopy(self.fixture)
        payload["workflow_run_id"] = "999"
        self.assert_reason("WORKFLOW_PROVENANCE_RUN_MISMATCH", lambda: self.validate(payload))

    def test_145_wrong_head_sha_fails(self):
        payload = copy.deepcopy(self.fixture)
        payload["head_sha"] = "d" * 40
        self.assert_reason("WORKFLOW_PROVENANCE_HEAD_SHA_MISMATCH", lambda: self.validate(payload))

    def test_146_current_attempt_zero_fails(self):
        payload = copy.deepcopy(self.fixture)
        payload["current_attempt"] = 0
        self.assert_reason("WORKFLOW_PROVENANCE_CURRENT_ATTEMPT_INVALID", lambda: self.validate(payload, current_attempt=0))

    def test_147_unknown_job_fails(self):
        payload = copy.deepcopy(self.fixture)
        payload["jobs"][0]["job_key"] = "unknown"
        self.assert_reason("WORKFLOW_PROVENANCE_JOB_UNKNOWN", lambda: self.validate(payload))

    def test_148_duplicate_job_attempt_fails(self):
        payload = copy.deepcopy(self.fixture)
        duplicate = copy.deepcopy(payload["jobs"][0])
        duplicate["job_id"] += 999999
        payload["jobs"].append(duplicate)
        self.assert_reason("WORKFLOW_PROVENANCE_JOB_AMBIGUOUS", lambda: self.validate(payload))

    def test_149_expected_job_missing_fails(self):
        payload = copy.deepcopy(self.fixture)
        payload["jobs"] = [job for job in payload["jobs"] if job["job_key"] != "dotnet"]
        self.assert_reason("WORKFLOW_PROVENANCE_JOB_MISSING", lambda: self.validate(payload))

    def test_150_artifact_missing_fails(self):
        payload = copy.deepcopy(self.fixture)
        payload["artifacts"] = payload["artifacts"][1:]
        self.assert_reason("WORKFLOW_PROVENANCE_ARTIFACT_MISSING", lambda: self.validate(payload))

    def test_151_artifact_id_invalid_fails(self):
        payload = copy.deepcopy(self.fixture)
        payload["artifacts"][0]["artifact_id"] = 0
        self.assert_reason("WORKFLOW_PROVENANCE_ARTIFACT_ID_INVALID", lambda: self.validate(payload))

    def test_152_artifact_digest_invalid_fails(self):
        payload = copy.deepcopy(self.fixture)
        payload["artifacts"][0]["artifact_digest"] = "not-a-digest"
        self.assert_reason("WORKFLOW_PROVENANCE_ARTIFACT_DIGEST_INVALID", lambda: self.validate(payload))

    def test_153_artifact_name_mismatch_fails(self):
        payload = copy.deepcopy(self.fixture)
        payload["artifacts"][0]["artifact_name"] = "wrong"
        self.assert_reason("WORKFLOW_PROVENANCE_ARTIFACT_NAME_MISMATCH", lambda: self.validate(payload))

    def test_154_artifact_producer_job_id_mismatch_fails(self):
        payload = copy.deepcopy(self.fixture)
        payload["artifacts"][0]["producer_job_id"] += 1
        self.assert_reason("WORKFLOW_PROVENANCE_ARTIFACT_JOB_MISMATCH", lambda: self.validate(payload))

    def test_155_artifact_other_run_fails(self):
        payload = copy.deepcopy(self.fixture)
        payload["artifacts"][0]["workflow_run_id"] = "999"
        self.assert_reason("WORKFLOW_PROVENANCE_ARTIFACT_RUN_MISMATCH", lambda: self.validate(payload))

    def test_156_artifact_other_sha_fails(self):
        payload = copy.deepcopy(self.fixture)
        payload["artifacts"][0]["head_sha"] = "d" * 40
        self.assert_reason("WORKFLOW_PROVENANCE_ARTIFACT_SHA_MISMATCH", lambda: self.validate(payload))

    def test_157_artifact_reused_fails(self):
        payload = copy.deepcopy(self.fixture)
        payload["artifacts"][1]["artifact_id"] = payload["artifacts"][0]["artifact_id"]
        self.assert_reason("WORKFLOW_PROVENANCE_ARTIFACT_REUSED", lambda: self.validate(payload))

    def test_158_multiple_artifacts_for_one_job_fails(self):
        payload = copy.deepcopy(self.fixture)
        duplicate = copy.deepcopy(payload["artifacts"][0])
        duplicate["artifact_id"] += 999999
        payload["artifacts"].append(duplicate)
        self.assert_reason("WORKFLOW_PROVENANCE_ARTIFACT_AMBIGUOUS", lambda: self.validate(payload))

    def test_159_diagnostic_signalr_artifact_cannot_be_authoritative(self):
        payload = copy.deepcopy(self.fixture)
        artifact = next(item for item in payload["artifacts"] if item["job_key"] == "realtime-e2e")
        artifact["artifact_name"] = "realtime-e2e-failure-results-attempt-2"
        self.assert_reason("WORKFLOW_PROVENANCE_ARTIFACT_NAME_MISMATCH", lambda: self.validate(payload))

    def test_160_manifest_missing_fails(self):
        self.assert_reason(
            "WORKFLOW_PROVENANCE_MANIFEST_MISSING",
            lambda: rel000.validate_workflow_provenance(
                self.root / "missing.json", self.trace, self.fixture["workflow_run_id"], 2
            ),
        )

    def test_161_manifest_nonparseable_fails(self):
        path = self.root / "broken.json"
        path.write_text("{", encoding="utf-8")
        self.assert_reason(
            "WORKFLOW_PROVENANCE_MANIFEST_INVALID",
            lambda: rel000.validate_workflow_provenance(path, self.trace, self.fixture["workflow_run_id"], 2),
        )

    def test_162_manifest_incomplete_fails(self):
        payload = copy.deepcopy(self.fixture)
        del payload["jobs"]
        self.assert_reason("WORKFLOW_PROVENANCE_MANIFEST_INCOMPLETE", lambda: self.validate(payload))

    def test_163_source_sha_mismatch_is_rejected(self):
        result = Rel000FocusedTests.execution_result()
        result["source_head_sha"] = "c" * 40
        self.assert_reason(
            "EXECUTION_RESULT_SHA_MISMATCH",
            lambda: rel000.validate_execution_context(result, self.trace, "100", "1"),
        )

    def test_164_tested_sha_mismatch_is_rejected(self):
        result = Rel000FocusedTests.execution_result()
        result["tested_git_sha"] = "c" * 40
        self.assert_reason(
            "EXECUTION_RESULT_SHA_MISMATCH",
            lambda: rel000.validate_execution_context(result, self.trace, "100", "1"),
        )

    def test_165_base_sha_mismatch_is_rejected(self):
        result = Rel000FocusedTests.execution_result()
        result["base_main_sha"] = "c" * 40
        self.assert_reason(
            "EXECUTION_RESULT_SHA_MISMATCH",
            lambda: rel000.validate_execution_context(result, self.trace, "100", "1"),
        )

    def test_165a_raw_partial_rerun_metadata_sanitizes_fail_closed(self):
        raw, artifacts, outputs = self.write_partial_raw_metadata()
        output = self.root / "sanitized.json"
        manifest = rel000.sanitize_workflow_provenance(
            raw,
            artifacts,
            outputs,
            output,
            self.fixture["workflow_run_id"],
            2,
            self.sha,
        )
        result = rel000.validate_workflow_provenance(
            output, self.trace, self.fixture["workflow_run_id"], 2
        )
        self.assertEqual(15, len(manifest["jobs"]))
        self.assertTrue(result["report"]["mixed_attempt_evidence"])

    def test_165b_unparseable_github_metadata_fails(self):
        raw, artifacts, outputs = self.write_partial_raw_metadata()
        (raw / "attempt-1-run.json").write_text("{", encoding="utf-8")
        self.assert_reason(
            "WORKFLOW_PROVENANCE_METADATA_INVALID",
            lambda: rel000.sanitize_workflow_provenance(
                raw,
                artifacts,
                outputs,
                self.root / "sanitized.json",
                self.fixture["workflow_run_id"],
                2,
                self.sha,
            ),
        )

    def test_165c_artifact_output_contradicting_github_metadata_fails(self):
        raw, artifacts, outputs = self.write_partial_raw_metadata()
        payload = json.loads(artifacts.read_text(encoding="utf-8"))
        payload["artifacts"][0]["digest"] = "sha256:" + "f" * 64
        artifacts.write_text(json.dumps(payload), encoding="utf-8")
        self.assert_reason(
            "WORKFLOW_PROVENANCE_ARTIFACT_DIGEST_MISMATCH",
            lambda: rel000.sanitize_workflow_provenance(
                raw,
                artifacts,
                outputs,
                self.root / "sanitized.json",
                self.fixture["workflow_run_id"],
                2,
                self.sha,
            ),
        )


class WorkflowProvenanceProfileTests(unittest.TestCase):
    """Workflow-provenance profiles: Foundation (exact 13) and PR Validation (exact 17).

    Raw GitHub-shaped attempt payloads are built deterministically here; no GitHub
    access is involved. Attempt 1 starts 08:24:51 and its jobs run 08:25–08:30;
    attempt 2 starts 08:59:34 and its re-executed jobs run from 09:00.
    """

    RUN_ID = "36000000001"
    SHA = "e" * 40
    ATTEMPT_STARTED = {1: "2026-09-21T08:24:51Z", 2: "2026-09-21T08:59:34Z"}
    JOB_HOUR = {1: "08:25", 2: "09:00"}
    FOUNDATION = rel000.WORKFLOW_PROVENANCE_PROFILE_FOUNDATION
    PR_VALIDATION = rel000.WORKFLOW_PROVENANCE_PROFILE_PR_VALIDATION

    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-profile-tests-")
        self.root = Path(self.temp.name)
        self.trace = {"source_head_sha": self.SHA, "tested_git_sha": self.SHA, "base_main_sha": self.SHA}

    def tearDown(self) -> None:
        self.temp.cleanup()

    # ----------------------------------------------------------------- fixtures

    def raw_job(self, profile, key, attempt, *, status="completed", conclusion="success", timestamps=True, job_id=None, name=None):
        names = rel000.WORKFLOW_PROVENANCE_PROFILES[profile].job_names
        index = list(names).index(key)
        job = {
            "id": job_id if job_id is not None else 90000000000 + attempt * 1000 + index,
            "name": name if name is not None else names[key],
            "run_attempt": attempt,
            "status": status,
            "conclusion": conclusion,
        }
        if timestamps:
            hour = self.JOB_HOUR[attempt]
            job["started_at"] = f"2026-09-21T{hour}:{index:02d}Z"
            job["completed_at"] = f"2026-09-21T{hour}:{index + 30:02d}Z" if status == "completed" else None
        else:
            job["started_at"] = None
            job["completed_at"] = None
        return job

    def attempt_jobs(self, profile, attempt, overrides=None):
        """Every job of the profile executed in `attempt` (aggregator in progress, downstream pending)."""
        spec = rel000.WORKFLOW_PROVENANCE_PROFILES[profile]
        jobs = []
        for key in spec.job_names:
            if key == spec.aggregator_job:
                kwargs = {"status": "in_progress", "conclusion": None}
            elif key in spec.downstream_jobs:
                kwargs = {"status": "queued", "conclusion": None, "timestamps": False}
            else:
                kwargs = {}
            kwargs.update((overrides or {}).get(key, {}))
            jobs.append(self.raw_job(profile, key, attempt, **kwargs))
        return jobs

    def artifacts(self):
        raw = []
        outputs = []
        for index, (key, name) in enumerate(rel000.EXECUTION_ARTIFACT_NAMES.items(), start=1):
            digest = f"{index:x}" * 64
            raw.append({"id": 8000 + index, "name": name, "digest": f"sha256:{digest}", "expired": False, "workflow_run": {"id": int(self.RUN_ID), "head_sha": self.SHA}})
            outputs.append({"artifact_name": name, "artifact_id": str(8000 + index), "artifact_digest": f"sha256:{digest}"})
        return raw, outputs

    def write_raw(self, profile, attempts, *, run_extra=None):
        """attempts: {attempt: jobs list}. Returns (raw_dir, artifacts_path, outputs_json)."""
        raw = self.root / f"raw-{len(list(self.root.iterdir()))}"
        raw.mkdir()
        spec = rel000.WORKFLOW_PROVENANCE_PROFILES[profile]
        for attempt, jobs in attempts.items():
            run = {"id": int(self.RUN_ID), "run_attempt": attempt, "head_sha": self.SHA, "run_started_at": self.ATTEMPT_STARTED[attempt], "name": spec.workflow_name, "event": "pull_request"}
            run.update(run_extra or {})
            (raw / f"attempt-{attempt}-run.json").write_text(json.dumps(run), encoding="utf-8")
            (raw / f"attempt-{attempt}-jobs.json").write_text(json.dumps({"total_count": len(jobs), "jobs": jobs}), encoding="utf-8")
        artifacts, outputs = self.artifacts()
        artifacts_path = raw / "artifacts.json"
        artifacts_path.write_text(json.dumps({"artifacts": artifacts}), encoding="utf-8")
        return raw, artifacts_path, json.dumps(outputs)

    def sanitize(self, profile, attempts, *, current_attempt=None, run_extra=None, workflow_profile=None):
        raw, artifacts_path, outputs = self.write_raw(profile, attempts, run_extra=run_extra)
        output = raw / "sanitized.json"
        manifest = rel000.sanitize_workflow_provenance(
            raw,
            artifacts_path,
            outputs,
            output,
            self.RUN_ID,
            current_attempt if current_attempt is not None else max(attempts),
            self.SHA,
            workflow_profile if workflow_profile is not None else profile,
        )
        return manifest, output

    def validate(self, path, current_attempt):
        return rel000.validate_workflow_provenance(path, self.trace, self.RUN_ID, current_attempt)

    def assert_reason(self, expected, action):
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def partial_rerun_attempts(self, profile, *, second_attempt_overrides=None):
        """Attempt 1: producers succeed, aggregator (and downstream) fail. Attempt 2: producers
        retained with their original timestamps, aggregator re-executes, downstream pending."""
        spec = rel000.WORKFLOW_PROVENANCE_PROFILES[profile]
        first_overrides = {spec.aggregator_job: {"status": "completed", "conclusion": "failure"}}
        for key in spec.downstream_jobs:
            first_overrides[key] = {"status": "completed", "conclusion": "failure", "timestamps": True}
        first = self.attempt_jobs(profile, 1, first_overrides)
        second = []
        for job in first:
            key = next(k for k, name in spec.job_names.items() if name == job["name"])
            if key == spec.aggregator_job:
                second.append(self.raw_job(profile, key, 2, status="in_progress", conclusion=None))
            elif key in spec.downstream_jobs:
                second.append(self.raw_job(profile, key, 2, status="queued", conclusion=None, timestamps=False))
            elif key in (second_attempt_overrides or {}):
                second.append(self.raw_job(profile, key, 2, **second_attempt_overrides[key]))
            else:
                retained = copy.deepcopy(job)
                retained["id"] += 100000000
                retained["run_attempt"] = 2
                second.append(retained)
        return {1: first, 2: second}

    # ------------------------------------------------------- Foundation regression

    def test_170_foundation_exact_thirteen_jobs_pass_by_default(self):
        manifest, output = self.sanitize(self.FOUNDATION, {1: self.attempt_jobs(self.FOUNDATION, 1)}, workflow_profile=rel000.DEFAULT_WORKFLOW_PROVENANCE_PROFILE)
        self.assertEqual("foundation", manifest["workflow_profile"])
        self.assertEqual(13, len(manifest["jobs"]))
        self.assertEqual(13, len(rel000.AUTHORITATIVE_JOB_NAMES))
        result = self.validate(output, 1)
        self.assertEqual("foundation", result["workflow_profile"])
        self.assertEqual(10, len(result["artifacts_by_job"]))

    def test_171_foundation_rejects_twelve_fourteen_unknown_and_duplicate_jobs(self):
        base = self.attempt_jobs(self.FOUNDATION, 1)
        twelve = [job for job in base if job["name"] != "Validate web workspace"]
        fourteen = base + [self.raw_job(self.FOUNDATION, "web", 1, job_id=1, name="PR Gate")]
        unknown = copy.deepcopy(base)
        unknown[3]["name"] = "Secret scan"
        duplicate = copy.deepcopy(base)
        duplicate[3]["name"] = duplicate[4]["name"]
        for reason, jobs in (
            ("WORKFLOW_PROVENANCE_JOB_SET_INVALID", twelve),
            ("WORKFLOW_PROVENANCE_JOB_SET_INVALID", fourteen),
            ("WORKFLOW_PROVENANCE_JOB_UNKNOWN", unknown),
            ("WORKFLOW_PROVENANCE_JOB_AMBIGUOUS", duplicate),
        ):
            with self.subTest(reason=reason):
                self.assert_reason(reason, lambda jobs=jobs: self.sanitize(self.FOUNDATION, {1: jobs}))

    def test_172_foundation_producer_failure_and_aggregator_attempt_fail(self):
        for key, conclusion in (("normative", "failure"), ("dotnet", "skipped"), ("backup-restore", "cancelled")):
            with self.subTest(job=key):
                jobs = self.attempt_jobs(self.FOUNDATION, 1, {key: {"conclusion": conclusion}})
                self.assert_reason("WORKFLOW_PROVENANCE_PRODUCER_NOT_SUCCESSFUL", lambda jobs=jobs: self.sanitize(self.FOUNDATION, {1: jobs}))
        attempts = self.partial_rerun_attempts(self.FOUNDATION)
        stale = copy.deepcopy(attempts)
        stale[2] = [job if job["name"] != "Validate MVP-0 internal release evidence" else {**next(j for j in stale[1] if j["name"] == job["name"]), "id": job["id"], "run_attempt": 2} for job in stale[2]]
        self.assert_reason("WORKFLOW_PROVENANCE_AGGREGATOR_ATTEMPT_MISMATCH", lambda: self.sanitize(self.FOUNDATION, stale))

    def test_173_foundation_partial_rerun_semantics_unchanged(self):
        manifest, output = self.sanitize(self.FOUNDATION, self.partial_rerun_attempts(self.FOUNDATION))
        self.assertEqual(14, len(manifest["jobs"]))
        self.assertEqual({1: 13, 2: 1}, {a: sum(1 for j in manifest["jobs"] if j["run_attempt"] == a) for a in (1, 2)})
        result = self.validate(output, 2)
        self.assertFalse(result["report"]["mixed_attempt_evidence"])
        self.assertTrue(all(item["producer_attempt"] == 1 for item in result["report"]["jobs"]))
        rerun = self.partial_rerun_attempts(self.FOUNDATION, second_attempt_overrides={"dotnet": {"conclusion": "failure"}})
        self.assert_reason("WORKFLOW_PROVENANCE_PRODUCER_NOT_SUCCESSFUL", lambda: self.sanitize(self.FOUNDATION, rerun))

    def test_174_foundation_run_identity_is_checked_only_when_present(self):
        jobs = {1: self.attempt_jobs(self.FOUNDATION, 1)}
        manifest, _ = self.sanitize(self.FOUNDATION, jobs, run_extra={"name": None, "event": None})
        self.assertEqual("foundation", manifest["workflow_profile"])
        for run_extra in ({"event": "push"}, {"event": "pull_request"}):
            self.sanitize(self.FOUNDATION, jobs, run_extra=run_extra)
        self.assert_reason("WORKFLOW_PROVENANCE_WORKFLOW_MISMATCH", lambda: self.sanitize(self.FOUNDATION, jobs, run_extra={"name": "PR Validation"}))
        self.assert_reason("WORKFLOW_PROVENANCE_EVENT_INVALID", lambda: self.sanitize(self.FOUNDATION, jobs, run_extra={"event": "schedule"}))

    def test_175_foundation_pending_job_without_start_time_still_fails(self):
        jobs = self.attempt_jobs(self.FOUNDATION, 1, {"rel000": {"status": "queued", "conclusion": None, "timestamps": False}})
        self.assert_reason("WORKFLOW_PROVENANCE_METADATA_INCOMPLETE", lambda: self.sanitize(self.FOUNDATION, {1: jobs}))

    # ------------------------------------------------------- PR Validation profile

    def test_176_pr_validation_exact_seventeen_jobs_with_queued_pr_gate_pass(self):
        manifest, output = self.sanitize(self.PR_VALIDATION, {1: self.attempt_jobs(self.PR_VALIDATION, 1)})
        self.assertEqual("pr-validation", manifest["workflow_profile"])
        self.assertEqual(rel000.WORKFLOW_PROVENANCE_VERSION, manifest["format_version"])
        self.assertEqual(17, len(manifest["jobs"]))
        self.assertEqual(sorted(rel000.PR_VALIDATION_JOB_NAMES), sorted(job["job_key"] for job in manifest["jobs"]))
        gate = next(job for job in manifest["jobs"] if job["job_key"] == "pr-gate")
        self.assertEqual({"status": "queued", "conclusion": "", "run_attempt": 1}, {k: gate[k] for k in ("status", "conclusion", "run_attempt")})
        self.assertNotIn("normative", {job["job_key"] for job in manifest["jobs"]})
        self.assertEqual(10, len(manifest["artifacts"]))
        result = self.validate(output, 1)
        self.assertEqual("pr-validation", result["workflow_profile"])
        self.assertEqual("pr-validation", result["report"]["workflow_profile"])
        self.assertEqual(sorted(rel000.EXECUTION_ARTIFACT_NAMES), sorted(result["artifacts_by_job"]))

    def test_177_pr_validation_rejects_missing_observable_and_extra_jobs(self):
        base = self.attempt_jobs(self.PR_VALIDATION, 1)
        sixteen = [job for job in base if job["name"] != "Validate web workspace"]
        missing_classify = [job for job in base if job["name"] != "Classify PR impact"]
        eighteen = base + [self.raw_job(self.PR_VALIDATION, "web", 1, job_id=1, name="Validate normative baseline")]
        for jobs in (sixteen, missing_classify, eighteen):
            with self.subTest(count=len(jobs)):
                self.assert_reason("WORKFLOW_PROVENANCE_JOB_SET_INVALID", lambda jobs=jobs: self.sanitize(self.PR_VALIDATION, {1: jobs}))

    def test_178_pr_validation_rejects_unknown_renamed_and_duplicate_jobs(self):
        base = self.attempt_jobs(self.PR_VALIDATION, 1)
        unknown = copy.deepcopy(base)
        unknown[1]["name"] = "Validate normative baseline"
        renamed = copy.deepcopy(base)
        renamed[16]["name"] = "PR gate"
        duplicate = copy.deepcopy(base)
        duplicate[1]["name"] = "PR Gate"
        for reason, jobs in (
            ("WORKFLOW_PROVENANCE_JOB_UNKNOWN", unknown),
            ("WORKFLOW_PROVENANCE_JOB_UNKNOWN", renamed),
            ("WORKFLOW_PROVENANCE_JOB_AMBIGUOUS", duplicate),
        ):
            with self.subTest(reason=reason):
                self.assert_reason(reason, lambda jobs=jobs: self.sanitize(self.PR_VALIDATION, {1: jobs}))

    def test_179_pr_validation_every_upstream_control_must_succeed(self):
        for key in sorted(rel000.PR_VALIDATION_PRODUCER_JOBS):
            for conclusion in ("failure", "cancelled", "skipped"):
                with self.subTest(job=key, conclusion=conclusion):
                    jobs = self.attempt_jobs(self.PR_VALIDATION, 1, {key: {"conclusion": conclusion}})
                    exc = self.assert_reason("WORKFLOW_PROVENANCE_PRODUCER_NOT_SUCCESSFUL", lambda jobs=jobs: self.sanitize(self.PR_VALIDATION, {1: jobs}))
                    self.assertEqual(key, exc.details["job"])
        self.assertEqual(
            {"classify", "secret-scan", "normative-contracts", "azr-static"} | rel000.REQUIRED_JOBS - {"normative"},
            set(rel000.PR_VALIDATION_PRODUCER_JOBS),
        )

    def test_180_pr_validation_aggregator_must_be_current_attempt(self):
        attempts = self.partial_rerun_attempts(self.PR_VALIDATION)
        old_rel000 = next(j for j in attempts[1] if j["name"] == "Validate MVP-0 internal release evidence")
        attempts[2] = [job if job["name"] != old_rel000["name"] else {**old_rel000, "id": job["id"], "run_attempt": 2} for job in attempts[2]]
        self.assert_reason("WORKFLOW_PROVENANCE_AGGREGATOR_ATTEMPT_MISMATCH", lambda: self.sanitize(self.PR_VALIDATION, attempts))

    # -------------------------------------------------------- downstream PR Gate

    def test_181_pr_gate_is_topology_only_and_never_required_to_succeed(self):
        for overrides in (
            {"status": "queued", "conclusion": None, "timestamps": False},
            {"status": "waiting", "conclusion": None, "timestamps": False},
            {"status": "in_progress", "conclusion": None, "timestamps": False},
            {"status": "in_progress", "conclusion": None, "timestamps": True},
            {"status": "completed", "conclusion": "failure", "timestamps": True},
        ):
            with self.subTest(overrides=overrides):
                jobs = self.attempt_jobs(self.PR_VALIDATION, 1, {"pr-gate": overrides})
                manifest, output = self.sanitize(self.PR_VALIDATION, {1: jobs})
                self.assertEqual(17, len(manifest["jobs"]))
                self.validate(output, 1)

    def test_182_absent_pr_gate_is_the_expected_runtime_topology(self):
        # GitHub does not create the downstream job record until the aggregator
        # concludes, so while REL-000 sanitizes provenance only 16 jobs exist.
        without = [job for job in self.attempt_jobs(self.PR_VALIDATION, 1) if job["name"] != "PR Gate"]
        self.assertEqual(16, len(without))
        manifest, output = self.sanitize(self.PR_VALIDATION, {1: without})
        self.assertEqual(16, len(manifest["jobs"]))
        self.assertNotIn("pr-gate", {job["job_key"] for job in manifest["jobs"]})
        self.assertEqual(10, len(manifest["artifacts"]))
        self.assertEqual("pr-validation", self.validate(output, 1)["workflow_profile"])
        # the downstream job is optional, never a licence for a foreign job
        replaced = without + [self.raw_job(self.PR_VALIDATION, "pr-gate", 1, name="Validate normative baseline")]
        self.assert_reason("WORKFLOW_PROVENANCE_JOB_UNKNOWN", lambda: self.sanitize(self.PR_VALIDATION, {1: replaced}))

    def test_182b_absent_pr_gate_still_enforces_the_observable_job_set(self):
        without = [job for job in self.attempt_jobs(self.PR_VALIDATION, 1) if job["name"] != "PR Gate"]
        # a missing observable control is still fail-closed at 15 jobs
        missing = [job for job in without if job["name"] != "Validate backup and restore"]
        self.assert_reason("WORKFLOW_PROVENANCE_JOB_SET_INVALID", lambda: self.sanitize(self.PR_VALIDATION, {1: missing}))
        missing_classify = [job for job in without if job["name"] != "Classify PR impact"]
        self.assert_reason("WORKFLOW_PROVENANCE_JOB_SET_INVALID", lambda: self.sanitize(self.PR_VALIDATION, {1: missing_classify}))
        # an unknown extra job is rejected even though the count reaches 17
        unknown = without + [self.raw_job(self.PR_VALIDATION, "web", 1, job_id=1, name="Validate normative baseline")]
        self.assertEqual(17, len(unknown))
        self.assert_reason("WORKFLOW_PROVENANCE_JOB_UNKNOWN", lambda: self.sanitize(self.PR_VALIDATION, {1: unknown}))
        # producers are still required to have succeeded
        failed = [job for job in without if job["name"] != "Validate web workspace"]
        failed = failed + [self.raw_job(self.PR_VALIDATION, "web", 1, status="completed", conclusion="failure")]
        self.assert_reason("WORKFLOW_PROVENANCE_PRODUCER_NOT_SUCCESSFUL", lambda: self.sanitize(self.PR_VALIDATION, {1: failed}))

    def test_182c_foundation_profile_topology_is_unchanged(self):
        # Foundation has no downstream job: all 13 jobs stay mandatory.
        profile = rel000.WORKFLOW_PROVENANCE_PROFILES[rel000.WORKFLOW_PROVENANCE_PROFILE_FOUNDATION]
        self.assertEqual(frozenset(), profile.downstream_jobs)
        self.assertEqual(frozenset(rel000.AUTHORITATIVE_JOB_NAMES), profile.observable_jobs)
        self.assertEqual(13, len(profile.observable_jobs))
        base = self.attempt_jobs(self.FOUNDATION, 1)
        self.assertEqual(13, len(self.sanitize(self.FOUNDATION, {1: base})[0]["jobs"]))
        for name in ("Validate backup and restore", "Validate MVP-0 internal release evidence"):
            twelve = [job for job in base if job["name"] != name]
            self.assert_reason("WORKFLOW_PROVENANCE_JOB_SET_INVALID", lambda jobs=twelve: self.sanitize(self.FOUNDATION, {1: jobs}))

    def test_182d_pr_validation_observable_set_is_exactly_sixteen(self):
        profile = rel000.WORKFLOW_PROVENANCE_PROFILES[rel000.WORKFLOW_PROVENANCE_PROFILE_PR_VALIDATION]
        # the real workflow topology stays at 17 jobs
        self.assertEqual(17, len(profile.job_names))
        self.assertEqual(frozenset({"pr-gate"}), profile.downstream_jobs)
        self.assertEqual(16, len(profile.observable_jobs))
        self.assertNotIn("pr-gate", profile.observable_jobs)
        self.assertNotIn("PR Gate", profile.observable_job_names)

    def test_183_malformed_pending_pr_gate_metadata_fails(self):
        cases = (
            ("WORKFLOW_PROVENANCE_METADATA_INVALID", {"status": "queued", "conclusion": "success", "timestamps": False}),
            ("WORKFLOW_PROVENANCE_METADATA_INVALID", {"status": "completed", "conclusion": None, "timestamps": False}),
            ("WORKFLOW_PROVENANCE_METADATA_INVALID", {"status": "", "conclusion": None, "timestamps": False}),
        )
        for reason, overrides in cases:
            with self.subTest(overrides=overrides):
                jobs = self.attempt_jobs(self.PR_VALIDATION, 1, {"pr-gate": overrides})
                self.assert_reason(reason, lambda jobs=jobs: self.sanitize(self.PR_VALIDATION, {1: jobs}))
        # completed_at without started_at is contradictory
        jobs = self.attempt_jobs(self.PR_VALIDATION, 1)
        gate = next(j for j in jobs if j["name"] == "PR Gate")
        gate["completed_at"] = "2026-09-21T08:40:00Z"
        self.assert_reason("WORKFLOW_PROVENANCE_METADATA_INVALID", lambda: self.sanitize(self.PR_VALIDATION, {1: jobs}))
        # a pending downstream job is only legitimate in the current attempt
        attempts = self.partial_rerun_attempts(self.PR_VALIDATION)
        attempts[1] = self.attempt_jobs(self.PR_VALIDATION, 1, {"rel000": {"status": "completed", "conclusion": "failure"}})
        self.assert_reason("WORKFLOW_PROVENANCE_METADATA_INCOMPLETE", lambda: self.sanitize(self.PR_VALIDATION, attempts))
        # an invalid or reused job id on the downstream job still fails
        for job_id, reason in ((0, "WORKFLOW_PROVENANCE_JOB_ID_INVALID"), (90000001000, "WORKFLOW_PROVENANCE_JOB_ID_REUSED")):
            jobs = self.attempt_jobs(self.PR_VALIDATION, 1, {"pr-gate": {"job_id": job_id}})
            self.assert_reason(reason, lambda jobs=jobs: self.sanitize(self.PR_VALIDATION, {1: jobs}))

    # ------------------------------------------------------------ run identity

    def test_184_pr_validation_run_identity_is_mandatory(self):
        jobs = {1: self.attempt_jobs(self.PR_VALIDATION, 1)}
        self.assert_reason("WORKFLOW_PROVENANCE_RUN_IDENTITY_MISSING", lambda: self.sanitize(self.PR_VALIDATION, jobs, run_extra={"name": None}))
        self.assert_reason("WORKFLOW_PROVENANCE_RUN_IDENTITY_MISSING", lambda: self.sanitize(self.PR_VALIDATION, jobs, run_extra={"event": None}))
        self.assert_reason("WORKFLOW_PROVENANCE_WORKFLOW_MISMATCH", lambda: self.sanitize(self.PR_VALIDATION, jobs, run_extra={"name": "Foundation CI"}))
        self.assert_reason("WORKFLOW_PROVENANCE_EVENT_INVALID", lambda: self.sanitize(self.PR_VALIDATION, jobs, run_extra={"event": "push"}))

    # ------------------------------------------------------------- partial rerun

    def test_185_pr_validation_partial_rerun_passes(self):
        manifest, output = self.sanitize(self.PR_VALIDATION, self.partial_rerun_attempts(self.PR_VALIDATION))
        self.assertEqual("pr-validation", manifest["workflow_profile"])
        self.assertEqual(19, len(manifest["jobs"]))
        second = {job["job_key"]: job for job in manifest["jobs"] if job["run_attempt"] == 2}
        self.assertEqual({"rel000", "pr-gate"}, set(second))
        self.assertEqual("in_progress", second["rel000"]["status"])
        self.assertEqual("queued", second["pr-gate"]["status"])
        first_gate = next(job for job in manifest["jobs"] if job["job_key"] == "pr-gate" and job["run_attempt"] == 1)
        self.assertEqual("failure", first_gate["conclusion"])
        self.assertTrue(all(artifact["producer_attempt"] == 1 for artifact in manifest["artifacts"]))
        result = self.validate(output, 2)
        self.assertFalse(result["report"]["mixed_attempt_evidence"])
        self.assertEqual(2, result["latest_jobs"]["rel000"]["run_attempt"])

    def test_186_pr_validation_partial_rerun_negative_cases(self):
        rerun_failed = self.partial_rerun_attempts(self.PR_VALIDATION, second_attempt_overrides={"secret-scan": {"conclusion": "failure"}})
        self.assert_reason("WORKFLOW_PROVENANCE_PRODUCER_NOT_SUCCESSFUL", lambda: self.sanitize(self.PR_VALIDATION, rerun_failed))
        reused = self.partial_rerun_attempts(self.PR_VALIDATION)
        reused[2][4]["id"] = reused[1][4]["id"]
        self.assert_reason("WORKFLOW_PROVENANCE_JOB_ID_REUSED", lambda: self.sanitize(self.PR_VALIDATION, reused))
        mismatch = self.partial_rerun_attempts(self.PR_VALIDATION)
        mismatch[2][4]["run_attempt"] = 1
        self.assert_reason("WORKFLOW_PROVENANCE_ATTEMPT_METADATA_INVALID", lambda: self.sanitize(self.PR_VALIDATION, mismatch))
        ambiguous = self.partial_rerun_attempts(self.PR_VALIDATION)
        ambiguous[2][4]["conclusion"] = "cancelled"  # retained record no longer matches its attempt-1 execution
        self.assert_reason("WORKFLOW_PROVENANCE_RETAINED_JOB_AMBIGUOUS", lambda: self.sanitize(self.PR_VALIDATION, ambiguous))
        # a producer re-executed in attempt 2 whose artifact still points at attempt 1 is stale
        _, output = self.sanitize(self.PR_VALIDATION, self.partial_rerun_attempts(self.PR_VALIDATION, second_attempt_overrides={"dotnet": {}}))
        payload = json.loads(output.read_text(encoding="utf-8"))
        artifact = next(item for item in payload["artifacts"] if item["job_key"] == "dotnet")
        self.assertEqual(2, artifact["producer_attempt"])
        artifact["producer_attempt"] = 1
        artifact["producer_job_id"] = next(j["job_id"] for j in payload["jobs"] if j["job_key"] == "dotnet" and j["run_attempt"] == 1)
        output.write_text(json.dumps(payload), encoding="utf-8")
        self.assert_reason("WORKFLOW_PROVENANCE_ARTIFACT_STALE_AFTER_RERUN", lambda: self.validate(output, 2))

    # ------------------------------------------------------------ manifest profile

    def test_187_manifest_profile_semantics(self):
        _, foundation = self.sanitize(self.FOUNDATION, {1: self.attempt_jobs(self.FOUNDATION, 1)})
        _, pr = self.sanitize(self.PR_VALIDATION, {1: self.attempt_jobs(self.PR_VALIDATION, 1)})
        foundation_payload = json.loads(foundation.read_text(encoding="utf-8"))
        pr_payload = json.loads(pr.read_text(encoding="utf-8"))

        def write(payload):
            path = self.root / f"manifest-{len(list(self.root.iterdir()))}.json"
            path.write_text(json.dumps(payload), encoding="utf-8")
            return path

        legacy = {k: v for k, v in foundation_payload.items() if k != "workflow_profile"}
        self.assertEqual("foundation", self.validate(write(legacy), 1)["workflow_profile"])
        self.assertEqual("pr-validation", self.validate(write(pr_payload), 1)["workflow_profile"])
        self.assert_reason("WORKFLOW_PROVENANCE_PROFILE_INVALID", lambda: self.validate(write({**pr_payload, "workflow_profile": "nightly"}), 1))
        self.assert_reason("WORKFLOW_PROVENANCE_PROFILE_INVALID", lambda: self.validate(write({**pr_payload, "workflow_profile": None}), 1))
        self.assert_reason("WORKFLOW_PROVENANCE_JOB_UNKNOWN", lambda: self.validate(write({**pr_payload, "workflow_profile": "foundation"}), 1))
        self.assert_reason("WORKFLOW_PROVENANCE_JOB_UNKNOWN", lambda: self.validate(write({**foundation_payload, "workflow_profile": "pr-validation"}), 1))
        legacy_pr = {k: v for k, v in pr_payload.items() if k != "workflow_profile"}
        self.assert_reason("WORKFLOW_PROVENANCE_JOB_UNKNOWN", lambda: self.validate(write(legacy_pr), 1))
        # a pr-validation manifest sanitized before GitHub created the downstream job
        # is the expected topology and must validate
        truncated = {**pr_payload, "jobs": [job for job in pr_payload["jobs"] if job["job_key"] != "pr-gate"]}
        self.assertEqual("pr-validation", self.validate(write(truncated), 1)["workflow_profile"])
        # an observable job is still mandatory in the manifest
        no_producer = {**pr_payload, "jobs": [job for job in pr_payload["jobs"] if job["job_key"] != "web"]}
        self.assert_reason("WORKFLOW_PROVENANCE_JOB_MISSING", lambda: self.validate(write(no_producer), 1))

    def test_188_unknown_profile_argument_fails_closed(self):
        jobs = {1: self.attempt_jobs(self.PR_VALIDATION, 1)}
        self.assert_reason("WORKFLOW_PROVENANCE_PROFILE_INVALID", lambda: self.sanitize(self.PR_VALIDATION, jobs, workflow_profile="nightly"))
        self.assert_reason("WORKFLOW_PROVENANCE_PROFILE_INVALID", lambda: self.sanitize(self.PR_VALIDATION, jobs, workflow_profile=""))
        # profile/topology mismatch at sanitize time
        self.assert_reason("WORKFLOW_PROVENANCE_JOB_SET_INVALID", lambda: self.sanitize(self.PR_VALIDATION, jobs, workflow_profile=self.FOUNDATION, run_extra={"name": "Foundation CI"}))
        self.assert_reason("WORKFLOW_PROVENANCE_JOB_SET_INVALID", lambda: self.sanitize(self.FOUNDATION, {1: self.attempt_jobs(self.FOUNDATION, 1)}, workflow_profile=self.PR_VALIDATION, run_extra={"name": "PR Validation"}))

    def test_189_cli_accepts_profile_and_rejects_unknown(self):
        raw, artifacts_path, outputs = self.write_raw(self.PR_VALIDATION, {1: self.attempt_jobs(self.PR_VALIDATION, 1)})
        output = raw / "cli.json"
        argv = [
            "sanitize-workflow-provenance",
            "--attempts-directory", str(raw),
            "--artifacts", str(artifacts_path),
            "--artifact-outputs-json", outputs,
            "--output", str(output),
            "--workflow-run-id", self.RUN_ID,
            "--current-attempt", "1",
            "--head-sha", self.SHA,
        ]
        with patch.object(sys, "argv", ["rel000.py", *argv, "--workflow-profile", "pr-validation"]):
            self.assertEqual(0, rel000.main())
        self.assertEqual("pr-validation", json.loads(output.read_text(encoding="utf-8"))["workflow_profile"])
        with patch.object(sys, "argv", ["rel000.py", *argv, "--workflow-profile", "nightly"]), patch("sys.stderr", new=io.StringIO()) as stderr:
            self.assertEqual(1, rel000.main())
        self.assertIn("WORKFLOW_PROVENANCE_PROFILE_INVALID", stderr.getvalue())
        # Omitting the argument keeps the Foundation default, which rejects a PR Validation run.
        with patch.object(sys, "argv", ["rel000.py", *argv]), patch("sys.stderr", new=io.StringIO()) as stderr:
            self.assertEqual(1, rel000.main())
        self.assertIn("WORKFLOW_PROVENANCE_WORKFLOW_MISMATCH", stderr.getvalue())


class WorkflowPhysicalGuardsTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.path = REPOSITORY_ROOT / ".github/workflows/ci.yml"
        cls.text = cls.path.read_text(encoding="utf-8")
        import yaml

        cls.workflow = yaml.safe_load(cls.text)

    def test_166_foundation_ci_keeps_exactly_thirteen_jobs(self):
        self.assertEqual(13, len(self.workflow["jobs"]))

    def test_167_rel000_permissions_are_read_only(self):
        self.assertEqual(
            {"actions": "read", "contents": "read", "issues": "read"},
            self.workflow["jobs"]["rel000"]["permissions"],
        )

    def test_168_workflow_queries_every_attempt_and_artifact_metadata(self):
        self.assertIn("/attempts/${attempt}/jobs?per_page=100", self.text)
        self.assertIn("/attempts/${attempt}", self.text)
        self.assertIn("/artifacts?per_page=100", self.text)

    def test_169_raw_metadata_is_cleaned_and_not_published(self):
        self.assertGreaterEqual(self.text.count("rel000-workflow-provenance-raw"), 2)
        publication = next(
            step
            for step in self.workflow["jobs"]["rel000"]["steps"]
            if step.get("name") == "Publish only redacted REL-000 evidence"
        )
        self.assertEqual("${{ runner.temp }}/rel000-output", publication["with"]["path"])

    def test_170_failed_signalr_junit_uses_non_authoritative_name(self):
        steps = self.workflow["jobs"]["realtime-e2e"]["steps"]
        diagnostic = next(step for step in steps if step.get("name") == "Publish failed realtime JUnit evidence")
        self.assertEqual("failure()", diagnostic["if"])
        self.assertEqual("actions/upload-artifact@v4", diagnostic["uses"])
        self.assertEqual(7, diagnostic["with"]["retention-days"])
        self.assertEqual("ignore", diagnostic["with"]["if-no-files-found"])
        self.assertFalse(diagnostic["with"]["name"].startswith("rel000-execution-"))
        self.assertNotIn("overwrite", diagnostic["with"])

    def test_171_successful_signalr_artifact_remains_authoritative(self):
        steps = self.workflow["jobs"]["realtime-e2e"]["steps"]
        authoritative = next(step for step in steps if step.get("name") == "Publish structured realtime execution evidence")
        self.assertEqual("rel000-execution-realtime-e2e", authoritative["with"]["name"])

    def test_172_signalr_execution_has_no_retry_or_timeout_change(self):
        job = self.workflow["jobs"]["realtime-e2e"]
        execute = next(step for step in job["steps"] if step.get("name") == "Execute real reconnect lifecycle")
        # A job-level wall-clock cap is allowed (it can only fail the job, never mask a reconnect
        # failure); it is pinned exactly so it cannot drift. The execution step itself stays free
        # of retry/sleep/timeout logic.
        self.assertEqual(20, job.get("timeout-minutes"))
        self.assertNotIn("timeout-minutes", execute)
        self.assertNotRegex(execute["run"].lower(), r"retry|sleep|timeout")

    def test_173_exact_authoritative_artifacts_replace_and_keep_outputs(self):
        expected_upload_steps = {
            "dotnet": "upload-dotnet-execution",
            "runtime-contracts": "upload-runtime-execution",
            "realtime-e2e": "upload-realtime-execution",
            "outbox-signalr-delivery": "upload-outbox-execution",
            "driver-stops-pwa": "upload-driver-execution",
            "public-tracking": "upload-tracking-execution",
            "operations-dashboard": "upload-operations-execution",
            "delivery-simulation": "upload-delivery-simulation",
            "infrastructure": "upload-infrastructure-execution",
            "backup-restore": "upload-backup-restore",
        }
        expected_names = rel000.EXECUTION_ARTIFACT_NAMES
        authoritative = []
        for job_key, job in self.workflow["jobs"].items():
            for step in job.get("steps", []):
                if (
                    step.get("uses") == "actions/upload-artifact@v4"
                    and step.get("with", {}).get("name") in expected_names.values()
                ):
                    authoritative.append((job_key, step))

        self.assertEqual(10, len(authoritative))
        self.assertEqual(set(expected_names), {job_key for job_key, _ in authoritative})
        self.assertEqual(
            set(expected_names.values()),
            {step["with"]["name"] for _, step in authoritative},
        )
        self.assertEqual(10, len({job_key for job_key, _ in authoritative}))

        for job_key, step in authoritative:
            self.assertEqual(expected_names[job_key], step["with"]["name"])
            self.assertEqual(expected_upload_steps[job_key], step["id"])
            self.assertEqual("actions/upload-artifact@v4", step["uses"])
            self.assertIs(True, step["with"].get("overwrite"))
            output_prefix = "artifact" if job_key in {"delivery-simulation", "backup-restore"} else "execution-artifact"
            outputs = self.workflow["jobs"][job_key]["outputs"]
            self.assertEqual(
                f"${{{{ steps.{step['id']}.outputs.artifact-id }}}}",
                outputs[f"{output_prefix}-id"],
            )
            self.assertEqual(
                f"${{{{ steps.{step['id']}.outputs.artifact-digest }}}}",
                outputs[f"{output_prefix}-digest"],
            )

        configured = json.loads(
            self.workflow["jobs"]["rel000"]["env"]["REL000_EXECUTION_ARTIFACT_OUTPUTS_JSON"]
        )
        self.assertEqual(set(expected_names.values()), {item["artifact_name"] for item in configured})
        self.assertTrue(all(item["artifact_id"] and item["artifact_digest"] for item in configured))

    def test_174_retry_timeout_and_assertion_policy_is_unchanged(self):
        expected_timeouts = {
            "normative": 15,
            "dotnet": 30,
            "runtime-contracts": 20,
            "web": 15,
            "realtime-e2e": 20,
            "outbox-signalr-delivery": 25,
            "driver-stops-pwa": 25,
            "public-tracking": 25,
            "operations-dashboard": 25,
            "delivery-simulation": 30,
            "infrastructure": 20,
            "backup-restore": 60,
            "rel000": 15,
        }
        self.assertEqual(
            expected_timeouts,
            {job_key: job.get("timeout-minutes") for job_key, job in self.workflow["jobs"].items()},
        )
        self.assertNotRegex(self.text.lower(), r"\bretry\b|\bsleep\b")
        self.assertEqual(1, self.text.count("Assert-ProjectResourcesAbsent"))
        self.assertEqual(1, self.text.count("Assert-Ops002IdentityFile"))
        upstream_guard = next(
            step
            for step in self.workflow["jobs"]["rel000"]["steps"]
            if step.get("name") == "Verify every authoritative upstream job succeeded"
        )
        self.assertIn('Where-Object { $_.Value -cne "success" }', upstream_guard["run"])
        self.assertIn('throw "REL000_AUTHORITATIVE_UPSTREAM_FAILED:', upstream_guard["run"])

    def test_203_owner_decision_and_durable_snapshot_are_explicit_inputs(self):
        validation = next(
            step
            for step in self.workflow["jobs"]["rel000"]["steps"]
            if step.get("name") == "Validate and generate redacted REL-000 evidence"
        )
        self.assertEqual(
            "docs/releases/mvp-0-owner-decision.json",
            validation["env"]["REL000_DECISION_RECORD_PATH"],
        )
        self.assertEqual(
            rel000.APPROVED_SNAPSHOT_MANIFEST_PATH,
            validation["env"]["REL000_APPROVED_EVIDENCE_MANIFEST_PATH"],
        )
        self.assertEqual(
            rel000.APPROVED_SNAPSHOT_DIRECTORY,
            validation["env"]["REL000_APPROVED_EVIDENCE_DIRECTORY"],
        )
        self.assertNotIn("/actions/artifacts/8834236041", self.text)
        self.assertNotIn("/artifacts/8834236041/zip", self.text)
        self.assertNotIn("REL000_APPROVED_ARTIFACT_METADATA_PATH", self.text)
        self.assertNotIn("REL000_APPROVED_ARTIFACT_ZIP_PATH", self.text)

    def test_204_owner_decision_is_not_a_published_fifth_file(self):
        publication = next(
            step
            for step in self.workflow["jobs"]["rel000"]["steps"]
            if step.get("name") == "Publish only redacted REL-000 evidence"
        )
        self.assertEqual("${{ runner.temp }}/rel000-output", publication["with"]["path"])
        self.assertNotIn("mvp-0-owner-decision.json", publication["with"]["path"])
        self.assertNotIn("rel000-approved-evidence", self.text)
        self.assertNotIn("retry", self.text.lower())


class SharpRemediationPolicyTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-sharp-tests-")
        self.root = Path(self.temp.name)
        current_policy = json.loads(
            (REPOSITORY_ROOT / "tools/rel-000/security-remediation-policy.json").read_text(
                encoding="utf-8"
            )
        )
        sharp = copy.deepcopy(
            next(
                item
                for item in current_policy["historical_remediations"]
                if item["id"] == rel000.SHARP_REMEDIATION_ID
            )
        )
        sharp.pop("status", None)
        self.policy_value = copy.deepcopy(current_policy)
        self.policy_value["historical_remediations"] = [
            item
            for item in self.policy_value["historical_remediations"]
            if item["id"] != rel000.SHARP_REMEDIATION_ID
        ]
        self.policy_value["active_remediations"] = [sharp]

    def tearDown(self) -> None:
        self.temp.cleanup()

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def write_policy(self, value=None) -> Path:
        path = self.root / "policy.json"
        path.write_text(json.dumps(value or self.policy_value), encoding="utf-8")
        return path

    def policy(self):
        return rel000.load_remediation_policy(self.write_policy())

    def authorization(self):
        return copy.deepcopy(self.policy_value["active_remediations"][0])

    @staticmethod
    def sharp_advisory(advisory_id=rel000.ISSUE5_ADVISORY, package="sharp", severity="high"):
        return {
            "advisory_id": advisory_id,
            "package": package,
            "installed_versions": ["0.34.5"],
            "severity": severity,
            "affected_range": "<0.35.0",
            "patched_range": ">=0.35.0",
            "direct_or_transitive": "transitive",
            "dependency_path_count": 1,
            "fix_available": True,
            "fix_compatibility": "requires_compatibility_assessment",
        }

    def audit(self, advisories, *, executed=True, parsed=True):
        totals = {
            key: sum(item["severity"] == key for item in advisories)
            for key in ("critical", "high", "moderate", "low")
        }
        totals["total"] = len(advisories)
        return {
            "command_executed": executed,
            "command_exit_code": 1 if advisories else 0,
            "parse_succeeded": parsed,
            "totals": totals,
            "advisories": copy.deepcopy(advisories),
        }

    def security_inputs(self, *, branch=None, issue5="OPEN", issue30="CLOSED"):
        base = self.audit([self.sharp_advisory()])
        return (
            {
                "number": 5,
                "state": issue5,
                "title": "sharp",
                "url": "https://github.com/example/issues/5",
                "tracked_advisory_ids": [rel000.ISSUE5_ADVISORY],
            },
            {
                "number": 30,
                "state": issue30,
                "title": rel000.ADDITIONAL_SECURITY_ISSUE_TITLE,
                "url": "https://github.com/example/issues/30",
                "tracked_advisory_ids": sorted(rel000.ISSUE30_ADVISORIES),
            },
            base,
            branch if branch is not None else self.audit([]),
            {
                "dependency_diff_against_base": "AUTHORIZED_SECURITY_REMEDIATION",
                "vulnerable_lock_versions": [],
            },
        )

    def validate_security(self, **kwargs):
        return rel000.validate_issue_and_audit(
            *self.security_inputs(**kwargs),
            rel000.SECURITY_REMEDIATION,
            self.authorization(),
        )

    @staticmethod
    def passing_smoke(version="0.35.3"):
        return {
            "result": "SHARP_RUNTIME_SMOKE_PASSED",
            "sharp_version": version,
            "dependency_parent": "next",
            "node_version": "24.13.0",
            "platform": "linux",
            "architecture": "x64",
            "output_format": "png",
            "output_bytes": 95,
        }

    def dependency_repo(self):
        root = self.root / "repo"
        web = root / "apps/web"
        web.mkdir(parents=True)
        package = {
            "name": "@paquetenvia/web",
            "private": True,
            "dependencies": {
                "next": "16.2.11",
                "react": "19.2.7",
                "react-dom": "19.2.7",
            },
            "devDependencies": {"eslint-config-next": "16.2.11"},
        }
        workspace = (
            "overrides:\n"
            "  postcss: 8.5.21\n"
            "  \"brace-expansion@<1.1.17\": 1.1.17\n"
            "  \"brace-expansion@>=4.0.0 <5.0.8\": 5.0.8\n"
        )
        base_lock = (
            "lockfileVersion: '9.0'\n"
            "overrides:\n"
            "  postcss: 8.5.21\n"
            "importers:\n  .:\n    dependencies:\n      next:\n"
            "        specifier: 16.2.11\n        version: 16.2.11\n"
            "    devDependencies:\n      eslint-config-next:\n"
            "        specifier: 16.2.11\n        version: 16.2.11\n"
            "packages:\n  next@16.2.11:\n    resolution: {}\n"
            "  eslint-config-next@16.2.11:\n    resolution: {}\n"
            "  sharp@0.34.5:\n    resolution: {}\n"
            "snapshots:\n  next@16.2.11:\n    optionalDependencies:\n      sharp: 0.34.5\n"
        )
        (web / "package.json").write_text(json.dumps(package), encoding="utf-8")
        (web / "pnpm-workspace.yaml").write_text(workspace, encoding="utf-8")
        (web / "pnpm-lock.yaml").write_text(base_lock, encoding="utf-8")
        subprocess.run(["git", "init", "-q"], cwd=root, check=True)
        subprocess.run(["git", "config", "user.email", "rel000@example.invalid"], cwd=root, check=True)
        subprocess.run(["git", "config", "user.name", "REL-000 Tests"], cwd=root, check=True)
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "base"], cwd=root, check=True)
        base = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        (web / "pnpm-workspace.yaml").write_text(
            workspace + '  "next@16.2.11>sharp": 0.35.3\n', encoding="utf-8"
        )
        (web / "pnpm-lock.yaml").write_text(
            base_lock.replace("  postcss: 8.5.21\n", "  postcss: 8.5.21\n  next@16.2.11>sharp: 0.35.3\n")
            .replace("sharp@0.34.5", "sharp@0.35.3")
            .replace("sharp: 0.34.5", "sharp: 0.35.3"),
            encoding="utf-8",
        )
        return root, base, self.authorization()

    def validate_dependency(self, root, base, authorization=None):
        return rel000.validate_dependency_diff(
            root,
            base,
            rel000.SECURITY_REMEDIATION,
            authorization or self.authorization(),
        )

    def test_86_policy_v1_rejected(self):
        value = copy.deepcopy(self.policy_value); value["format_version"] = "paquetenvia-rel000-security-remediation-policy-v1"
        self.assert_reason("REMEDIATION_POLICY_FORMAT_INVALID", lambda: rel000.load_remediation_policy(self.write_policy(value)))

    def test_87_policy_missing_rejected(self):
        self.assert_reason("JSON_INPUT_INVALID", lambda: rel000.load_remediation_policy(self.root / "missing.json"))

    def test_88_unknown_policy_format_rejected(self):
        value = copy.deepcopy(self.policy_value); value["format_version"] = "unknown"
        self.assert_reason("REMEDIATION_POLICY_FORMAT_INVALID", lambda: rel000.load_remediation_policy(self.write_policy(value)))

    def test_89_unknown_remediation_id_rejected(self):
        self.assert_reason("REMEDIATION_ID_UNKNOWN", lambda: rel000.resolve_rel000_mode(self.policy(), "fix/security-sharp-035-override", "UNKNOWN"))

    def test_90_wrong_branch_resolves_normal(self):
        self.assertEqual(rel000.NORMAL_RELEASE_EVIDENCE, rel000.resolve_rel000_mode(self.policy(), "fix/other", rel000.SHARP_REMEDIATION_ID))

    def test_91_wrong_base_rejected(self):
        self.assert_reason("SECURITY_REMEDIATION_BASE_MISMATCH", lambda: rel000.validate_mode_authorization(rel000.SECURITY_REMEDIATION, self.policy(), "fix/security-sharp-035-override", "a" * 40, rel000.SHARP_REMEDIATION_ID))

    def test_92_wrong_issue_rejected(self):
        auth = self.authorization(); auth["tracked_issue"] = 6
        self.assert_reason("REMEDIATION_TRACKED_ISSUE_INVALID", lambda: rel000.validate_issue_and_audit(*self.security_inputs(), rel000.SECURITY_REMEDIATION, auth))

    def test_93_wrong_base_advisory_rejected(self):
        auth = self.authorization(); auth["expected_base_advisories"] = ["GHSA-1111-2222-3333"]
        self.assert_reason("BASE_ADVISORY_SET_UNEXPECTED", lambda: rel000.validate_issue_and_audit(*self.security_inputs(), rel000.SECURITY_REMEDIATION, auth))

    def test_94_zero_base_advisories_rejected(self):
        inputs = list(self.security_inputs()); inputs[2] = self.audit([])
        self.assert_reason("BASE_AUDIT_UNEXPECTED", lambda: rel000.validate_issue_and_audit(*inputs, rel000.SECURITY_REMEDIATION, self.authorization()))

    def test_95_multiple_base_advisories_rejected(self):
        inputs = list(self.security_inputs()); inputs[2] = self.audit([self.sharp_advisory(), self.sharp_advisory("GHSA-1111-2222-3333")])
        self.assert_reason("BASE_AUDIT_UNEXPECTED", lambda: rel000.validate_issue_and_audit(*inputs, rel000.SECURITY_REMEDIATION, self.authorization()))

    def test_96_base_audit_not_executed(self):
        inputs = list(self.security_inputs()); inputs[2]["command_executed"] = False
        self.assert_reason("AUDIT_COMMAND_NOT_EXECUTED", lambda: rel000.validate_issue_and_audit(*inputs, rel000.SECURITY_REMEDIATION, self.authorization()))

    def test_97_branch_audit_not_executed(self):
        inputs = list(self.security_inputs()); inputs[3]["command_executed"] = False
        self.assert_reason("AUDIT_COMMAND_NOT_EXECUTED", lambda: rel000.validate_issue_and_audit(*inputs, rel000.SECURITY_REMEDIATION, self.authorization()))

    def test_98_unparseable_audit_rejected(self):
        inputs = list(self.security_inputs()); inputs[3]["parse_succeeded"] = False
        self.assert_reason("AUDIT_PARSE_FAILED", lambda: rel000.validate_issue_and_audit(*inputs, rel000.SECURITY_REMEDIATION, self.authorization()))

    def test_99_new_advisory_rejected(self):
        branch = self.audit([self.sharp_advisory("GHSA-1111-2222-3333")])
        self.assert_reason("NEW_DEPENDENCY_ADVISORY", lambda: self.validate_security(branch=branch))

    def test_100_new_affected_package_rejected(self):
        branch = self.audit([self.sharp_advisory(package="other")])
        self.assert_reason("NEW_AFFECTED_DEPENDENCY_PACKAGE", lambda: self.validate_security(branch=branch))

    def test_101_severity_increase_rejected(self):
        inputs = list(self.security_inputs(branch=self.audit([self.sharp_advisory(severity="high")]))); inputs[2]["advisories"][0]["severity"] = "moderate"; inputs[2]["totals"].update(high=0, moderate=1)
        auth = self.authorization(); auth["expected_base_totals"].update(high=0, moderate=1)
        self.assert_reason("DEPENDENCY_ADVISORY_SEVERITY_INCREASED", lambda: rel000.validate_issue_and_audit(*inputs, rel000.SECURITY_REMEDIATION, auth))

    def test_102_critical_advisory_rejected(self):
        self.assert_reason("AUDIT_CRITICAL_PRESENT", lambda: self.validate_security(branch=self.audit([self.sharp_advisory(severity="critical")])))

    def test_103_vulnerable_sharp_retained_rejected(self):
        root, base, auth = self.dependency_repo(); lock = root / "apps/web/pnpm-lock.yaml"; lock.write_text(lock.read_text().replace("sharp@0.35.3", "sharp@0.34.5"), encoding="utf-8")
        self.assert_reason("SHARP_LOCK_VERSION_INVALID", lambda: self.validate_dependency(root, base, auth))

    def test_104_duplicate_sharp_versions_rejected(self):
        root, base, auth = self.dependency_repo(); lock = root / "apps/web/pnpm-lock.yaml"; lock.write_text(lock.read_text() + "  sharp@0.34.5:\n    resolution: {}\n", encoding="utf-8")
        self.assert_reason("SHARP_LOCK_VERSION_INVALID", lambda: self.validate_dependency(root, base, auth))

    def test_105_direct_sharp_dependency_rejected(self):
        root, base, auth = self.dependency_repo(); path = root / "apps/web/package.json"; value = json.loads(path.read_text()); value["dependencies"]["sharp"] = "0.35.3"; path.write_text(json.dumps(value), encoding="utf-8")
        auth["allowed_dependency_files"].append("apps/web/package.json"); auth["required_dependency_files"].append("apps/web/package.json")
        self.assert_reason("DIRECT_SHARP_DEPENDENCY_REJECTED", lambda: self.validate_dependency(root, base, auth))

    def test_106_required_override_missing(self):
        root, base, auth = self.dependency_repo(); path = root / "apps/web/pnpm-workspace.yaml"; path.write_text(path.read_text().replace('  "next@16.2.11>sharp": 0.35.3\n', '# required Sharp override intentionally absent\n'), encoding="utf-8")
        self.assert_reason("SECURITY_REMEDIATION_OVERRIDE_INVALID", lambda: self.validate_dependency(root, base, auth))

    def test_107_broad_override_rejected(self):
        root, base, auth = self.dependency_repo(); path = root / "apps/web/pnpm-workspace.yaml"; path.write_text(path.read_text().replace("next@16.2.11>sharp", "sharp"), encoding="utf-8")
        self.assert_reason("SECURITY_REMEDIATION_OVERRIDE_INVALID", lambda: self.validate_dependency(root, base, auth))

    def test_108_wrong_parent_override_rejected(self):
        root, base, auth = self.dependency_repo(); path = root / "apps/web/pnpm-workspace.yaml"; path.write_text(path.read_text().replace("next@16.2.11>sharp", "other@1.0.0>sharp"), encoding="utf-8")
        self.assert_reason("SECURITY_REMEDIATION_OVERRIDE_INVALID", lambda: self.validate_dependency(root, base, auth))

    def test_109_wrong_override_version_rejected(self):
        root, base, auth = self.dependency_repo(); path = root / "apps/web/pnpm-workspace.yaml"; path.write_text(path.read_text().replace("0.35.3", "0.35.2"), encoding="utf-8")
        self.assert_reason("SECURITY_REMEDIATION_OVERRIDE_INVALID", lambda: self.validate_dependency(root, base, auth))

    def test_110_prerelease_sharp_rejected(self):
        root, base, auth = self.dependency_repo(); auth["target_sharp_version"] = "0.35.4-rc.1"; auth["allowed_overrides"]["next@16.2.11>sharp"] = "0.35.4-rc.1"
        for relative in ("apps/web/pnpm-workspace.yaml", "apps/web/pnpm-lock.yaml"):
            path = root / relative; path.write_text(path.read_text().replace("0.35.3", "0.35.4-rc.1"), encoding="utf-8")
        self.assert_reason("SHARP_TARGET_VERSION_INVALID", lambda: self.validate_dependency(root, base, auth))

    def test_111_prerelease_next_rejected(self):
        root, base, auth = self.dependency_repo(); path = root / "apps/web/package.json"; value = json.loads(path.read_text()); value["dependencies"]["next"] = "16.3.0-rc.1"; value["devDependencies"]["eslint-config-next"] = "16.3.0-rc.1"; path.write_text(json.dumps(value), encoding="utf-8"); auth["allowed_dependency_files"].append("apps/web/package.json"); auth["required_dependency_files"].append("apps/web/package.json")
        self.assert_reason("PRERELEASE_DEPENDENCY_REJECTED", lambda: self.validate_dependency(root, base, auth))

    def test_112_next_alignment_rejected(self):
        root, base, auth = self.dependency_repo(); path = root / "apps/web/package.json"; value = json.loads(path.read_text()); value["devDependencies"]["eslint-config-next"] = "16.2.12"; path.write_text(json.dumps(value), encoding="utf-8"); auth["allowed_dependency_files"].append("apps/web/package.json"); auth["required_dependency_files"].append("apps/web/package.json")
        self.assert_reason("NEXT_DEPENDENCY_ALIGNMENT_INVALID", lambda: self.validate_dependency(root, base, auth))

    def test_113_unauthorized_dependency_file_rejected(self):
        root, base, auth = self.dependency_repo(); path = root / "tools/package.json"; path.parent.mkdir(); path.write_text("{}", encoding="utf-8")
        self.assert_reason("UNAUTHORIZED_DEPENDENCY_FILE_CHANGED", lambda: self.validate_dependency(root, base, auth))

    def test_114_existing_override_change_rejected(self):
        root, base, auth = self.dependency_repo(); path = root / "apps/web/pnpm-workspace.yaml"; path.write_text(path.read_text().replace("postcss: 8.5.21", "postcss: 8.5.20"), encoding="utf-8")
        self.assert_reason("SECURITY_REMEDIATION_OVERRIDE_INVALID", lambda: self.validate_dependency(root, base, auth))

    def test_115_inconsistent_lockfile_rejected(self):
        root, base, auth = self.dependency_repo(); path = root / "apps/web/pnpm-lock.yaml"; path.write_text(path.read_text().replace("      sharp: 0.35.3\n", ""), encoding="utf-8")
        self.assert_reason("LOCKFILE_INCONSISTENT", lambda: self.validate_dependency(root, base, auth))

    def test_116_smoke_not_executed_rejected(self):
        self.assert_reason("SHARP_RUNTIME_SMOKE_NOT_EXECUTED", lambda: rel000.validate_sharp_runtime_smoke(None, rel000.SECURITY_REMEDIATION, self.authorization()))

    def test_117_failed_smoke_rejected(self):
        smoke = self.passing_smoke(); smoke["result"] = "FAILED"
        self.assert_reason("SHARP_RUNTIME_SMOKE_FAILED", lambda: rel000.validate_sharp_runtime_smoke(smoke, rel000.SECURITY_REMEDIATION, self.authorization()))

    def test_118_vulnerable_smoke_version_rejected(self):
        self.assert_reason("SHARP_RUNTIME_SMOKE_VERSION_INVALID", lambda: rel000.validate_sharp_runtime_smoke(self.passing_smoke("0.34.5"), rel000.SECURITY_REMEDIATION, self.authorization()))

    def test_119_closed_issue5_with_advisory_rejected(self):
        branch = self.audit([self.sharp_advisory()])
        self.assert_reason("SECURITY_ISSUE_CLOSED_WHILE_ADVISORY_PRESENT", lambda: self.validate_security(branch=branch, issue5="CLOSED"))

    def test_120_open_issue30_rejected(self):
        self.assert_reason("ADDITIONAL_SECURITY_ISSUE_STATE_INVALID", lambda: self.validate_security(issue30="OPEN"))

    def test_121_zero_audit_open_issue5_pending_merge(self):
        self.assertEqual("REMEDIATED_PENDING_MERGE", self.validate_security()["dependency_security_status"])

    def test_122_zero_audit_closed_issues_passed(self):
        self.assertEqual("PASSED", self.validate_security(issue5="CLOSED")["dependency_security_status"])

    def test_123_passed_security_keeps_owner_pending(self):
        report = {"owner_approval_status": "PENDING", "dependency_security_status": "PASSED", "release_candidate_status": "BLOCKED_BY_OWNER_DECISION", "rel000_def_001_status": "RESOLVED", "normative_scope_status": "RESOLVED", "normative_scope_decision": "FIN001_MOVED_TO_MVP1", "audit_tracking_gap_detected": False, "audit_tracking_gap_count": 0}
        rel000.validate_owner_state(report)

    def test_124_passed_security_does_not_verify_rel000(self):
        report = {"owner_approval_status": "PENDING", "dependency_security_status": "PASSED", "release_candidate_status": "BLOCKED_BY_OWNER_DECISION", "mvp0_p0_items_verified": 29, "mvp0_p0_items_blocked": 0, "rel000_def_001_status": "RESOLVED", "normative_scope_status": "RESOLVED", "normative_scope_decision": "FIN001_MOVED_TO_MVP1", "audit_tracking_gap_detected": False, "audit_tracking_gap_count": 0}
        self.assert_reason("REL000_FALSELY_VERIFIED", lambda: rel000.validate_owner_state(report))

    def test_125_normal_mode_rejects_dependency_drift(self):
        root, base, _ = self.dependency_repo()
        self.assert_reason("DEPENDENCY_FILES_CHANGED", lambda: rel000.validate_dependency_diff(root, base, rel000.NORMAL_RELEASE_EVIDENCE))

    def test_126_historical_authorization_not_active(self):
        historical = self.policy_value["historical_remediations"][0]
        self.assert_reason("REMEDIATION_ID_NOT_ACTIVE", lambda: rel000.resolve_rel000_mode(self.policy(), historical["authorized_source_branch"], historical["id"]))

    def test_127_new_authorization_does_not_match_historical_branch(self):
        historical_branch = self.policy_value["historical_remediations"][0]["authorized_source_branch"]
        self.assertEqual(rel000.NORMAL_RELEASE_EVIDENCE, rel000.resolve_rel000_mode(self.policy(), historical_branch, rel000.SHARP_REMEDIATION_ID))

    def test_128_dynamic_counts_equal(self):
        suite = unittest.TestSuite([unittest.FunctionTestCase(lambda: None)]); count = focused_runner.count_cases(suite); result = focused_runner.execute_suite(suite, count, stream=io.StringIO())
        self.assertEqual(result["python_tests_expected"], result["python_tests_discovered"]); self.assertEqual(result["python_tests_executed"], result["python_tests_discovered"]); self.assertEqual(result["python_tests_passed"], result["python_tests_executed"])

    def test_129_dynamic_failed_zero(self):
        suite = unittest.TestSuite([unittest.FunctionTestCase(lambda: None)]); result = focused_runner.execute_suite(suite, 1, stream=io.StringIO()); self.assertEqual(0, result["python_tests_failed"])

    def test_130_dynamic_skipped_zero(self):
        suite = unittest.TestSuite([unittest.FunctionTestCase(lambda: None)]); result = focused_runner.execute_suite(suite, 1, stream=io.StringIO()); self.assertEqual(0, result["python_tests_skipped"])


class BaselinePackageGraphLockfileTests(unittest.TestCase):
    baseline = "988926c7892af98015be2be9559682f156b2748b"

    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-project-lock-tests-")

    def tearDown(self) -> None:
        self.temp.cleanup()

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def test_k_changed_lockfiles_preserve_the_baseline_package_graph(self):
        all_changed = sorted(
            {
                path.replace("\\", "/")
                for output in (
                    rel000.run_git(
                        REPOSITORY_ROOT, "diff", "--name-only", self.baseline
                    ),
                    rel000.run_git(
                        REPOSITORY_ROOT,
                        "ls-files",
                        "--others",
                        "--exclude-standard",
                    ),
                )
                for path in output.splitlines()
                if path.strip()
            }
        )
        changed_lockfiles = sorted(
            path for path in all_changed if Path(path).name == "packages.lock.json"
        )
        # The permanent MVP-0 freeze is baseline + owner-admitted packages
        # (GOV-DEPENDENCY-ADMISSION-001) + the exact NuGet graphs that owner-authorized
        # security remediations moved (SEC-2026-12, SEC-2026-13). ACTIVE and MERGED entries
        # both count; anything else still fails closed.
        policy = rel000.load_remediation_policy(REPOSITORY_ROOT / rel000.REMEDIATION_POLICY_PATH)
        admissions = policy["dependency_admissions"]
        nuget_remediations = rel000.security_remediation_nuget_graphs(policy)
        lockfiles, usage = rel000.package_graph_lockfile_diff(
            REPOSITORY_ROOT,
            self.baseline,
            all_changed,
            admissions,
            nuget_remediations,
        )
        self.assertTrue(changed_lockfiles)
        self.assertEqual(changed_lockfiles, lockfiles)
        self.assertEqual(
            lockfiles,
            rel000.validate_baseline_package_graph_lockfile_diff(
                REPOSITORY_ROOT, self.baseline, all_changed, admissions, nuget_remediations
            ),
        )
        catalog = rel000.admitted_package_catalog(admissions)
        amendments = rel000.admission_amendments(admissions)
        for package, files in usage.items():
            # A package id or a declared, exact amendment of an admission.
            self.assertTrue(rel000.usage_admission_id(package, catalog, amendments))
            self.assertTrue(set(files).issubset(changed_lockfiles))
        central = rel000.validate_admitted_central_packages(
            REPOSITORY_ROOT, self.baseline, admissions, nuget_remediations
        )
        self.assertEqual(
            rel000.CENTRAL_PACKAGES_PATH in all_changed, central["changed"]
        )
        for package in central["admitted"]:
            self.assertTrue(catalog[package.casefold()]["direct"])
        if not usage and not central["changed"]:
            # Without admitted packages in the tree the historical byte-identical
            # baseline check must still hold on its own.
            self.assertEqual(
                lockfiles,
                rel000.validate_baseline_package_graph_lockfile_diff(
                    REPOSITORY_ROOT,
                    self.baseline,
                    all_changed,
                    nuget_remediations=nuget_remediations,
                ),
            )

    def existing_lock_repo(self):
        root = Path(self.temp.name) / "repo"
        project = root / "sample/Sample.csproj"
        lock = root / "sample/packages.lock.json"
        project.parent.mkdir(parents=True)
        (root / "Directory.Packages.props").write_text(
            "<Project><PropertyGroup>"
            "<ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>"
            "</PropertyGroup></Project>\n",
            encoding="utf-8",
        )
        project.write_text("<Project Sdk=\"Microsoft.NET.Sdk\" />\n", encoding="utf-8")
        source = REPOSITORY_ROOT / "tests/Paqueteria.UnitTests/packages.lock.json"
        baseline_lock = subprocess.check_output(
            ["git", "show", f"{self.baseline}:tests/Paqueteria.UnitTests/packages.lock.json"],
            cwd=REPOSITORY_ROOT,
            text=True,
        )
        lock.write_text(baseline_lock, encoding="utf-8")
        subprocess.run(["git", "init", "-q"], cwd=root, check=True)
        subprocess.run(["git", "config", "user.email", "rel000@example.invalid"], cwd=root, check=True)
        subprocess.run(["git", "config", "user.name", "REL-000 Tests"], cwd=root, check=True)
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "base"], cwd=root, check=True)
        base = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        return root, base, lock, source

    def new_project_repo(self):
        root = Path(self.temp.name) / "repo"
        catalog = root / "catalog"
        catalog.mkdir(parents=True)
        (root / "Directory.Packages.props").write_text(
            "<Project><PropertyGroup>"
            "<ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>"
            "</PropertyGroup><ItemGroup>"
            '<PackageVersion Include="Baseline.Direct" Version="1.2.3" />'
            "</ItemGroup></Project>\n",
            encoding="utf-8",
        )
        (catalog / "Catalog.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk" />\n', encoding="utf-8"
        )
        direct = {
            "type": "Direct",
            "requested": "[1.2.3, )",
            "resolved": "1.2.3",
            "contentHash": "baseline-direct-hash",
            "dependencies": {"Baseline.Transitive": "4.5.6"},
        }
        transitive = {
            "type": "Transitive",
            "resolved": "4.5.6",
            "contentHash": "baseline-transitive-hash",
        }
        baseline_lock = {
            "version": 2,
            "dependencies": {
                "net10.0": {
                    "Baseline.Direct": direct,
                    "Baseline.Transitive": transitive,
                }
            },
        }
        (catalog / "packages.lock.json").write_text(
            json.dumps(baseline_lock, indent=2) + "\n", encoding="utf-8"
        )
        subprocess.run(["git", "init", "-q"], cwd=root, check=True)
        subprocess.run(["git", "config", "user.email", "rel000@example.invalid"], cwd=root, check=True)
        subprocess.run(["git", "config", "user.name", "REL-000 Tests"], cwd=root, check=True)
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "base"], cwd=root, check=True)
        base = subprocess.check_output(
            ["git", "rev-parse", "HEAD"], cwd=root, text=True
        ).strip()
        project = root / "new/New.csproj"
        lock = root / "new/packages.lock.json"
        project.parent.mkdir(parents=True)
        return root, base, project, lock, copy.deepcopy(baseline_lock)

    @staticmethod
    def write_new_project(project: Path, package_body: str = "") -> None:
        project.write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>'
            f"{package_body}"
            '<ProjectReference Include="../catalog/Catalog.csproj" />'
            "</ItemGroup></Project>\n",
            encoding="utf-8",
        )

    @staticmethod
    def write_lock(lock: Path, value: dict[str, Any]) -> None:
        lock.write_text(json.dumps(value, indent=2) + "\n", encoding="utf-8")

    def test_a_existing_lock_allows_only_project_node_changes(self):
        root, base, lock, source = self.existing_lock_repo()
        current = json.loads(lock.read_text(encoding="utf-8"))
        current["dependencies"]["net10.0"]["notifications.domain"] = {
            "type": "Project",
            "dependencies": {"Paqueteria.Domain": "[1.0.0, )"},
        }
        lock.write_text(json.dumps(current, indent=2) + "\n", encoding="utf-8")
        result = rel000.validate_dependency_diff(root, base, rel000.NORMAL_RELEASE_EVIDENCE)
        self.assertEqual("CLEAN", result["dependency_diff_against_base"])
        self.assertEqual(
            ["sample/packages.lock.json"],
            result["baseline_package_graph_lockfiles"],
        )

    def test_b_existing_lock_package_node_drift_fails_closed(self):
        root, base, lock, source = self.existing_lock_repo()
        current = json.loads(lock.read_text(encoding="utf-8"))
        package = next(
            node
            for node in current["dependencies"]["net10.0"].values()
            if node.get("type") != "Project" and "resolved" in node
        )
        package["resolved"] = "999.0.0"
        lock.write_text(json.dumps(current, indent=2) + "\n", encoding="utf-8")
        with self.assertRaises(rel000.ValidationFailure) as raised:
            rel000.validate_dependency_diff(root, base, rel000.NORMAL_RELEASE_EVIDENCE)
        self.assertEqual("UNAUTHORIZED_DEPENDENCY_FILE_CHANGED", raised.exception.reason_code)

    def test_c_new_project_with_only_project_references_is_clean(self):
        root, base, project, lock, current = self.new_project_repo()
        self.write_new_project(project)
        current["dependencies"]["net10.0"] = {
            "catalog": {"type": "Project"}
        }
        self.write_lock(lock, current)
        result = rel000.validate_dependency_diff(root, base, rel000.NORMAL_RELEASE_EVIDENCE)
        self.assertEqual(
            ["new/packages.lock.json"],
            result["baseline_package_graph_lockfiles"],
        )

    def test_d_new_project_allows_baseline_central_direct_package(self):
        root, base, project, lock, current = self.new_project_repo()
        self.write_new_project(
            project, '<PackageReference Include="Baseline.Direct" />'
        )
        self.write_lock(lock, current)
        result = rel000.validate_dependency_diff(root, base, rel000.NORMAL_RELEASE_EVIDENCE)
        self.assertEqual("CLEAN", result["dependency_diff_against_base"])
        self.assertEqual(
            ["new/packages.lock.json"],
            result["baseline_package_graph_lockfiles"],
        )

    def test_e_transitive_baseline_package_cannot_be_promoted_to_direct(self):
        root, base, project, lock, current = self.new_project_repo()
        self.write_new_project(
            project, '<PackageReference Include="Baseline.Transitive" />'
        )
        nodes = current["dependencies"]["net10.0"]
        nodes.pop("Baseline.Direct")
        nodes["Baseline.Transitive"]["type"] = "Direct"
        nodes["Baseline.Transitive"]["requested"] = "[4.5.6, )"
        self.write_lock(lock, current)
        self.assert_reason(
            "NUGET_NEW_PROJECT_DIRECT_PACKAGE_NOT_BASELINE_CENTRAL",
            lambda: rel000.validate_dependency_diff(root, base, rel000.NORMAL_RELEASE_EVIDENCE),
        )

    def test_f_new_direct_package_id_fails_closed(self):
        root, base, project, lock, current = self.new_project_repo()
        self.write_new_project(project, '<PackageReference Include="New.Package" />')
        current["dependencies"]["net10.0"] = {
            "New.Package": {
                "type": "Direct",
                "requested": "[1.0.0, )",
                "resolved": "1.0.0",
                "contentHash": "new-hash",
            }
        }
        self.write_lock(lock, current)
        self.assert_reason(
            "NUGET_NEW_PROJECT_DIRECT_PACKAGE_NOT_BASELINE_CENTRAL",
            lambda: rel000.validate_dependency_diff(root, base, rel000.NORMAL_RELEASE_EVIDENCE),
        )

    def test_g_local_package_reference_version_fails_closed(self):
        root, base, project, lock, current = self.new_project_repo()
        self.write_new_project(
            project,
            '<PackageReference Include="Baseline.Direct" Version="1.2.3" />',
        )
        self.write_lock(lock, current)
        self.assert_reason(
            "NUGET_NEW_PROJECT_LOCAL_VERSION",
            lambda: rel000.validate_dependency_diff(root, base, rel000.NORMAL_RELEASE_EVIDENCE),
        )

    def test_h_package_reference_version_override_fails_closed(self):
        root, base, project, lock, current = self.new_project_repo()
        self.write_new_project(
            project,
            '<PackageReference Include="Baseline.Direct" VersionOverride="1.2.3" />',
        )
        self.write_lock(lock, current)
        self.assert_reason(
            "NUGET_NEW_PROJECT_LOCAL_VERSION",
            lambda: rel000.validate_dependency_diff(root, base, rel000.NORMAL_RELEASE_EVIDENCE),
        )

    def test_i_new_lock_package_metadata_drift_fails_closed(self):
        root, base, project, lock, current = self.new_project_repo()
        self.write_new_project(
            project, '<PackageReference Include="Baseline.Direct" />'
        )
        current["dependencies"]["net10.0"]["Baseline.Transitive"][
            "contentHash"
        ] = "altered-hash"
        self.write_lock(lock, current)
        self.assert_reason(
            "UNAUTHORIZED_DEPENDENCY_FILE_CHANGED",
            lambda: rel000.validate_dependency_diff(root, base, rel000.NORMAL_RELEASE_EVIDENCE),
        )

    def test_j_custom_restore_source_fails_closed(self):
        root, base, project, lock, current = self.new_project_repo()
        project.write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            "<RestoreAdditionalProjectSources>https://packages.invalid/v3/index.json"
            "</RestoreAdditionalProjectSources></PropertyGroup><ItemGroup>"
            '<PackageReference Include="Baseline.Direct" />'
            "</ItemGroup></Project>\n",
            encoding="utf-8",
        )
        self.write_lock(lock, current)
        self.assert_reason(
            "NUGET_NEW_PROJECT_SOURCE_OVERRIDE",
            lambda: rel000.validate_dependency_diff(root, base, rel000.NORMAL_RELEASE_EVIDENCE),
        )


class DependencyAdmissionTests(unittest.TestCase):
    """GOV-DEPENDENCY-ADMISSION-001: baseline + exactly the admitted packages, nothing else."""

    DIRECT_HASH = "D" * 86 + "=="
    TRANSITIVE_HASH = "T" * 86 + "=="
    TODAY = "2026-09-27"
    PROPS_BASE = (
        "<Project>\n"
        "  <PropertyGroup>\n"
        "    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>\n"
        "  </PropertyGroup>\n"
        "  <ItemGroup>\n"
        '    <PackageVersion Include="Baseline.Direct" Version="1.2.3" />\n'
        '    <PackageVersion Include="Zeta.Direct" Version="9.0.0" />\n'
        "  </ItemGroup>\n"
        "</Project>\n"
    )
    ADMITTED_LINE = '    <PackageVersion Include="Admitted.Direct" Version="2.0.0" />\n'

    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-admission-tests-")
        self.root = Path(self.temp.name) / "repo"
        self.root.mkdir()
        (self.root / "Directory.Packages.props").write_text(self.PROPS_BASE, encoding="utf-8")
        (self.root / "app").mkdir()
        (self.root / "host").mkdir()
        self.write_project()
        baseline_direct = {
            "type": "Direct",
            "requested": "[1.2.3, )",
            "resolved": "1.2.3",
            "contentHash": "baseline-direct-hash",
            "dependencies": {"Baseline.Transitive": "4.5.6"},
        }
        baseline_transitive = {
            "type": "Transitive",
            "resolved": "4.5.6",
            "contentHash": "baseline-transitive-hash",
        }
        self.write_lock(
            "app",
            {
                "Baseline.Direct": baseline_direct,
                "Baseline.Transitive": baseline_transitive,
            },
        )
        self.write_lock(
            "host",
            {
                "Baseline.Transitive": dict(baseline_transitive),
                "app": {"type": "Project", "dependencies": {"Baseline.Direct": "[1.2.3, )"}},
            },
        )
        self.git("init", "-q")
        self.git("config", "user.email", "rel000@example.invalid")
        self.git("config", "user.name", "REL-000 Tests")
        self.git("config", "commit.gpgsign", "false")
        self.git("add", ".")
        self.git("commit", "-qm", "base")
        self.base = self.git("rev-parse", "HEAD")

    def tearDown(self) -> None:
        self.temp.cleanup()

    def git(self, *arguments: str) -> str:
        return subprocess.check_output(
            ["git", "-C", str(self.root), *arguments], text=True
        ).strip()

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def write_project(self, package_body: str = "") -> None:
        (self.root / "app/App.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>'
            '<PackageReference Include="Baseline.Direct" />'
            f"{package_body}"
            "</ItemGroup></Project>\n",
            encoding="utf-8",
        )

    def write_lock(self, directory: str, nodes: dict[str, Any]) -> None:
        (self.root / directory / "packages.lock.json").write_text(
            json.dumps({"version": 2, "dependencies": {"net10.0": nodes}}, indent=2) + "\n",
            encoding="utf-8",
        )

    def read_nodes(self, directory: str) -> dict[str, Any]:
        return json.loads(
            (self.root / directory / "packages.lock.json").read_text(encoding="utf-8")
        )["dependencies"]["net10.0"]

    def admission(self, **overrides: Any) -> dict[str, Any]:
        value = {
            "id": "DEP-TEST",
            "mode": rel000.DEPENDENCY_ADMISSION,
            "status": "ACTIVE",
            "owner_decision_id": "GOV-DEPENDENCY-ADMISSION-001",
            "authorized_source_branch": "deps/test",
            "ecosystem": "nuget",
            "admitted_direct_packages": [
                {"id": "Admitted.Direct", "version": "2.0.0", "content_hash": self.DIRECT_HASH}
            ],
            "admitted_transitive_packages": [
                {"id": "Admitted.Transitive", "version": "3.1.0", "content_hash": self.TRANSITIVE_HASH}
            ],
            "allowed_dependency_files": [
                "Directory.Packages.props",
                "app/packages.lock.json",
                "host/packages.lock.json",
            ],
            "required_dependency_files": [
                "Directory.Packages.props",
                "app/packages.lock.json",
                "host/packages.lock.json",
            ],
            "allowed_project_files": ["app/App.csproj"],
        }
        value.update(overrides)
        return value

    def direct_node(self, node_type: str = "Direct", version: str = "2.0.0") -> dict[str, Any]:
        return {
            "type": node_type,
            "requested": f"[{version}, )",
            "resolved": version,
            "contentHash": self.DIRECT_HASH,
            "dependencies": {"Admitted.Transitive": "3.1.0"},
        }

    def transitive_node(self, version: str = "3.1.0") -> dict[str, Any]:
        return {"type": "Transitive", "resolved": version, "contentHash": self.TRANSITIVE_HASH}

    def apply_admission(self) -> None:
        (self.root / "Directory.Packages.props").write_text(
            self.PROPS_BASE.replace(
                '    <PackageVersion Include="Zeta.Direct"',
                self.ADMITTED_LINE + '    <PackageVersion Include="Zeta.Direct"',
            ),
            encoding="utf-8",
        )
        self.write_project('<PackageReference Include="Admitted.Direct" />')
        app = self.read_nodes("app")
        app["Admitted.Direct"] = self.direct_node()
        app["Admitted.Transitive"] = self.transitive_node()
        self.write_lock("app", app)
        host = self.read_nodes("host")
        host["Admitted.Direct"] = self.direct_node("CentralTransitive")
        host["Admitted.Transitive"] = self.transitive_node()
        host["app"]["dependencies"]["Admitted.Direct"] = "[2.0.0, )"
        self.write_lock("host", host)

    def diff(self, admissions=None, branch="deps/test", today=TODAY):
        return rel000.validate_dependency_diff(
            self.root,
            self.base,
            rel000.NORMAL_RELEASE_EVIDENCE,
            None,
            [self.admission()] if admissions is None else admissions,
            branch,
            today,
        )

    def changed(self) -> list[str]:
        return sorted(
            set(self.git("diff", "--name-only", self.base).splitlines())
            | set(self.git("ls-files", "--others", "--exclude-standard").splitlines())
        )

    def graph(self, admissions=None):
        return rel000.validate_baseline_package_graph_lockfile_diff(
            self.root,
            self.base,
            self.changed(),
            [self.admission()] if admissions is None else admissions,
        )

    # --- accepted graph -------------------------------------------------------

    def test_admitted_packages_pass_from_the_authorized_branch(self):
        self.apply_admission()
        result = self.diff()
        self.assertEqual(rel000.ADMITTED_DEPENDENCY_DIFF, result["dependency_diff_against_base"])
        self.assertEqual(["DEP-TEST"], result["dependency_admission_ids"])
        self.assertTrue(result["dependency_manifest_changed"])
        self.assertEqual(
            ["Directory.Packages.props", "app/packages.lock.json", "host/packages.lock.json"],
            result["changed_dependency_files"],
        )
        self.assertEqual(
            ["app/packages.lock.json", "host/packages.lock.json"],
            result["baseline_package_graph_lockfiles"],
        )

    def test_merged_admission_is_permanent_in_the_graph_check(self):
        self.apply_admission()
        merged = [self.admission(status="MERGED")]
        self.assertEqual(
            ["app/packages.lock.json", "host/packages.lock.json"], self.graph(merged)
        )
        central = rel000.validate_admitted_central_packages(self.root, self.base, merged)
        self.assertEqual(["Admitted.Direct"], central["admitted"])
        self.assertEqual(["DEP-TEST"], central["admission_ids"])

    def test_admissions_without_admitted_changes_stay_clean(self):
        result = self.diff(branch="feature/unrelated")
        self.assertEqual("CLEAN", result["dependency_diff_against_base"])
        self.assertEqual([], result["dependency_admission_ids"])
        self.assertFalse(result["dependency_manifest_changed"])

    def test_new_project_may_reference_an_admitted_central_package(self):
        self.apply_admission()
        (self.root / "new").mkdir()
        (self.root / "new/New.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>'
            '<PackageReference Include="Admitted.Direct" />'
            "</ItemGroup></Project>\n",
            encoding="utf-8",
        )
        self.write_lock(
            "new",
            {"Admitted.Direct": self.direct_node(), "Admitted.Transitive": self.transitive_node()},
        )
        self.assertIn("new/packages.lock.json", self.graph([self.admission(status="MERGED")]))

    # --- rejected graph -------------------------------------------------------

    def test_extra_unadmitted_transitive_fails(self):
        self.apply_admission()
        app = self.read_nodes("app")
        app["Sneaky.Transitive"] = {"type": "Transitive", "resolved": "1.0.0", "contentHash": "x"}
        self.write_lock("app", app)
        failure = self.assert_reason("DEPENDENCY_ADMISSION_UNREGISTERED_PACKAGE", self.diff)
        self.assertEqual("Sneaky.Transitive", failure.details["package"])
        self.assert_reason(
            "DEPENDENCY_ADMISSION_UNREGISTERED_PACKAGE",
            lambda: self.graph([self.admission(status="MERGED")]),
        )

    def test_extra_unadmitted_transitive_in_new_project_fails(self):
        self.apply_admission()
        (self.root / "new").mkdir()
        (self.root / "new/New.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>'
            '<PackageReference Include="Admitted.Direct" />'
            "</ItemGroup></Project>\n",
            encoding="utf-8",
        )
        self.write_lock(
            "new",
            {
                "Admitted.Direct": self.direct_node(),
                "Admitted.Transitive": self.transitive_node(),
                "Sneaky.Transitive": {"type": "Transitive", "resolved": "1.0.0", "contentHash": "x"},
            },
        )
        self.assert_reason(
            "DEPENDENCY_ADMISSION_UNREGISTERED_PACKAGE",
            lambda: self.graph([self.admission(status="MERGED")]),
        )

    def test_version_bump_of_an_admitted_package_fails(self):
        self.apply_admission()
        app = self.read_nodes("app")
        app["Admitted.Transitive"] = self.transitive_node("3.1.1")
        self.write_lock("app", app)
        self.assert_reason("DEPENDENCY_ADMISSION_VERSION_MISMATCH", self.diff)

    def test_central_version_bump_of_an_admitted_package_fails(self):
        self.apply_admission()
        props = self.root / "Directory.Packages.props"
        props.write_text(
            props.read_text(encoding="utf-8").replace('Version="2.0.0"', 'Version="2.0.1"'),
            encoding="utf-8",
        )
        self.assert_reason("DEPENDENCY_ADMISSION_VERSION_MISMATCH", self.diff)

    def test_admitted_package_with_another_content_hash_fails(self):
        self.apply_admission()
        host = self.read_nodes("host")
        host["Admitted.Transitive"]["contentHash"] = "X" * 86 + "=="
        self.write_lock("host", host)
        self.assert_reason("DEPENDENCY_ADMISSION_CONTENT_HASH_MISMATCH", self.diff)

    def test_transitive_only_admission_cannot_become_central(self):
        self.apply_admission()
        host = self.read_nodes("host")
        host["Admitted.Transitive"] = {
            **self.transitive_node(),
            "type": "CentralTransitive",
            "requested": "[3.1.0, )",
        }
        self.write_lock("host", host)
        self.assert_reason("DEPENDENCY_ADMISSION_DIRECT_PACKAGE_NOT_ADMITTED", self.diff)

    def test_changed_existing_package_fails(self):
        self.apply_admission()
        app = self.read_nodes("app")
        app["Baseline.Transitive"]["contentHash"] = "tampered-hash"
        self.write_lock("app", app)
        self.assert_reason("DEPENDENCY_ADMISSION_BASELINE_PACKAGE_CHANGED", self.diff)

    def test_changed_existing_central_package_fails(self):
        self.apply_admission()
        props = self.root / "Directory.Packages.props"
        props.write_text(
            props.read_text(encoding="utf-8").replace('Version="1.2.3"', 'Version="1.2.4"'),
            encoding="utf-8",
        )
        self.assert_reason("BASELINE_CENTRAL_PACKAGES_CHANGED", self.diff)

    def test_removal_fails(self):
        self.apply_admission()
        host = self.read_nodes("host")
        del host["Baseline.Transitive"]
        self.write_lock("host", host)
        self.assert_reason("DEPENDENCY_ADMISSION_BASELINE_PACKAGE_REMOVED", self.diff)

    def test_central_removal_fails(self):
        self.apply_admission()
        props = self.root / "Directory.Packages.props"
        props.write_text(
            props.read_text(encoding="utf-8").replace(
                '    <PackageVersion Include="Zeta.Direct" Version="9.0.0" />\n', ""
            ),
            encoding="utf-8",
        )
        self.assert_reason("BASELINE_CENTRAL_PACKAGES_CHANGED", self.diff)

    def test_props_changed_without_an_admission_fails(self):
        self.apply_admission()
        self.assert_reason("UNAUTHORIZED_DEPENDENCY_FILE_CHANGED", lambda: self.diff(admissions=[]))
        self.assert_reason(
            "BASELINE_CENTRAL_PACKAGES_CHANGED",
            lambda: rel000.validate_admitted_central_packages(self.root, self.base, []),
        )

    def test_unregistered_central_package_fails(self):
        props = self.root / "Directory.Packages.props"
        props.write_text(
            self.PROPS_BASE.replace(
                '    <PackageVersion Include="Zeta.Direct"',
                '    <PackageVersion Include="Other.Direct" Version="1.0.0" />\n'
                '    <PackageVersion Include="Zeta.Direct"',
            ),
            encoding="utf-8",
        )
        self.assert_reason("DEPENDENCY_ADMISSION_UNREGISTERED_PACKAGE", self.diff)

    def test_props_edit_beyond_admitted_lines_fails(self):
        self.apply_admission()
        props = self.root / "Directory.Packages.props"
        props.write_text(
            props.read_text(encoding="utf-8").replace(
                "<PropertyGroup>",
                "<PropertyGroup>\n    <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>",
            ),
            encoding="utf-8",
        )
        self.assert_reason("BASELINE_CENTRAL_PACKAGES_CHANGED", self.diff)

    # --- branch binding on the tested base -----------------------------------

    def test_admitted_packages_from_another_branch_fail(self):
        self.apply_admission()
        for branch in ("development", "feature/other", "deps/test2"):
            with self.subTest(branch=branch):
                self.assert_reason(
                    "DEPENDENCY_ADMISSION_BRANCH_NOT_AUTHORIZED", lambda: self.diff(branch=branch)
                )

    def test_merged_admission_cannot_introduce_packages_again(self):
        self.apply_admission()
        self.assert_reason(
            "DEPENDENCY_ADMISSION_NOT_ACTIVE",
            lambda: self.diff(admissions=[self.admission(status="MERGED")]),
        )

    def test_expired_admission_fails(self):
        self.apply_admission()
        expiring = [self.admission(expires="2026-09-26")]
        self.assert_reason("DEPENDENCY_ADMISSION_EXPIRED", lambda: self.diff(admissions=expiring))
        self.assertEqual(
            rel000.ADMITTED_DEPENDENCY_DIFF,
            self.diff(admissions=expiring, today="2026-09-26")["dependency_diff_against_base"],
        )

    def test_file_outside_the_admission_allowlist_fails(self):
        self.apply_admission()
        (self.root / "app/Program.cs").write_text("// code belongs in development\n", encoding="utf-8")
        self.assert_reason("DEPENDENCY_ADMISSION_FILE_NOT_ALLOWED", self.diff)

    def test_incomplete_admission_fails(self):
        self.apply_admission()
        host = self.read_nodes("host")
        del host["Admitted.Direct"], host["Admitted.Transitive"]
        del host["app"]["dependencies"]["Admitted.Direct"]
        self.write_lock("host", host)
        failure = self.assert_reason("DEPENDENCY_ADMISSION_INCOMPLETE", self.diff)
        self.assertEqual(["host/packages.lock.json"], failure.details["missing_files"])

    def test_without_admissions_the_legacy_graph_rejects_admitted_packages(self):
        self.apply_admission()
        self.assertEqual(
            [],
            rel000.package_graph_lockfile_diff(self.root, self.base, self.changed(), None)[0],
        )

    # --- policy registry -------------------------------------------------------

    def policy(self, admissions) -> dict[str, Any]:
        value = json.loads(
            (REPOSITORY_ROOT / rel000.REMEDIATION_POLICY_PATH).read_text(encoding="utf-8")
        )
        value["dependency_admissions"] = admissions
        return value

    def test_committed_policy_registers_auth_001_oidc(self):
        policy = rel000.load_remediation_policy(REPOSITORY_ROOT / rel000.REMEDIATION_POLICY_PATH)
        (entry,) = [
            item for item in policy["dependency_admissions"] if item["id"] == "AUTH-001-OIDC"
        ]
        self.assertEqual("deps/auth-001-oidc", entry["authorized_source_branch"])
        self.assertEqual("GOV-DEPENDENCY-ADMISSION-001", entry["owner_decision_id"])
        self.assertEqual(
            [("Microsoft.AspNetCore.Authentication.OpenIdConnect", "10.0.10")],
            [(item["id"], item["version"]) for item in entry["admitted_direct_packages"]],
        )
        self.assertEqual(
            {
                ("Microsoft.Bcl.Cryptography", "10.0.2"),
                ("Microsoft.IdentityModel.Abstractions", "8.19.2"),
                ("Microsoft.IdentityModel.JsonWebTokens", "8.19.2"),
                ("Microsoft.IdentityModel.Logging", "8.19.2"),
                ("Microsoft.IdentityModel.Protocols", "8.19.2"),
                ("Microsoft.IdentityModel.Protocols.OpenIdConnect", "8.19.2"),
                ("Microsoft.IdentityModel.Tokens", "8.19.2"),
                ("System.IdentityModel.Tokens.Jwt", "8.19.2"),
            },
            {(item["id"], item["version"]) for item in entry["admitted_transitive_packages"]},
        )
        self.assertEqual(
            ["src/Modules/Identity/Identity.Endpoints/Identity.Endpoints.csproj"],
            entry["allowed_project_files"],
        )
        self.assertNotIn(
            "deps/auth-001-oidc",
            {item["authorized_source_branch"] for item in policy["active_remediations"]},
        )
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(policy, "deps/auth-001-oidc"),
        )

    def test_committed_policy_registers_adp_001_azure_with_exact_amendments(self):
        policy = rel000.load_remediation_policy(REPOSITORY_ROOT / rel000.REMEDIATION_POLICY_PATH)
        (entry,) = [item for item in policy["dependency_admissions"] if item["id"] == "ADP-001-AZURE"]
        self.assertEqual("deps/adp-001-azure", entry["authorized_source_branch"])
        self.assertEqual(124, entry["tracked_pull_request"])
        # #124 landed on main and reached development through MAIN_BACKSYNC #134.
        self.assertEqual("MERGED", entry["status"])
        self.assertEqual(
            [
                ("Azure.Extensions.AspNetCore.DataProtection.Keys", "1.6.4"),
                ("Azure.Identity", "1.21.0"),
                ("Azure.Security.KeyVault.Keys", "4.10.1"),
                ("Azure.Security.KeyVault.Secrets", "4.11.1"),
                ("Azure.Storage.Blobs", "12.29.2"),
            ],
            [(item["id"], item["version"]) for item in entry["admitted_direct_packages"]],
        )
        self.assertEqual(
            [("Microsoft.IdentityModel.Abstractions", "8.14.0")],
            [(item["id"], item["version"]) for item in entry["additional_package_versions"]],
        )
        self.assertEqual(
            [("tests/Paqueteria.IntegrationTests/packages.lock.json", "Microsoft.Bcl.AsyncInterfaces", "6.0.0", "10.0.9")],
            [
                (item["lock_file"], item["id"], item["from_version"], item["to_version"])
                for item in entry["baseline_package_upgrades"]
            ],
        )
        self.assertEqual(
            {
                "src/BuildingBlocks/Paqueteria.Infrastructure/packages.lock.json",
                "src/Modules/Pricing/Pricing.Infrastructure/packages.lock.json",
            },
            {item["lock_file"] for item in entry["baseline_package_removals"]},
        )
        self.assertTrue(
            all(item["id"].startswith("Microsoft.Extensions.") for item in entry["baseline_package_removals"])
        )

    def test_committed_policy_registers_obs_003_opentelemetry_with_exact_amendments(self):
        policy = rel000.load_remediation_policy(REPOSITORY_ROOT / rel000.REMEDIATION_POLICY_PATH)
        (entry,) = [item for item in policy["dependency_admissions"] if item["id"] == "OBS-003-OPENTELEMETRY"]
        self.assertEqual("deps/obs-003-opentelemetry", entry["authorized_source_branch"])
        self.assertEqual(247, entry["tracked_pull_request"])
        # #247 landed on main and reached development through MAIN_BACKSYNC #249.
        self.assertEqual("MERGED", entry["status"])
        self.assertEqual("GOV-DEPENDENCY-ADMISSION-001", entry["owner_decision_id"])
        for decision in (
            "OBS-003-TELEMETRY-APPINSIGHTS-2026-10-12",
            "GOV-REL000-CHAINED-UPGRADES-2026-10-12",
            "OBS-003-TEST-EXTENSIONS-ADMISSION-2026-10-12",
        ):
            self.assertIn(decision, entry["description"])
        self.assertEqual(
            [("Azure.Monitor.OpenTelemetry.Exporter", "1.10.0"), ("OpenTelemetry.Extensions.Hosting", "1.19.1")],
            [(item["id"], item["version"]) for item in entry["admitted_direct_packages"]],
        )
        self.assertEqual(
            [
                ("Microsoft.Extensions.Configuration", "10.0.0"),
                ("Microsoft.Extensions.Configuration.Binder", "10.0.0"),
                ("Microsoft.Extensions.Configuration.EnvironmentVariables", "10.0.0"),
                ("Microsoft.Extensions.Logging.Configuration", "10.0.0"),
                ("Microsoft.Extensions.Options.ConfigurationExtensions", "10.0.0"),
                ("OpenTelemetry", "1.19.1"),
                ("OpenTelemetry.Api", "1.19.1"),
                ("OpenTelemetry.Api.ProviderBuilderExtensions", "1.19.1"),
                ("OpenTelemetry.PersistentStorage.Abstractions", "1.1.1"),
                ("OpenTelemetry.PersistentStorage.FileSystem", "1.1.1"),
            ],
            [(item["id"], item["version"]) for item in entry["admitted_transitive_packages"]],
        )
        locks = [
            "src/Paqueteria.Api/packages.lock.json",
            "src/Paqueteria.Worker/packages.lock.json",
            "tests/Paqueteria.ArchitectureTests/packages.lock.json",
            "tests/Paqueteria.IntegrationTests/packages.lock.json",
        ]
        self.assertEqual(["Directory.Packages.props", *locks], entry["allowed_dependency_files"])
        self.assertEqual(entry["allowed_dependency_files"], entry["required_dependency_files"])
        self.assertNotIn("tests/Paqueteria.RealtimeTestHost/packages.lock.json", entry["allowed_dependency_files"])
        self.assertEqual(
            ["src/Paqueteria.Api/Paqueteria.Api.csproj", "src/Paqueteria.Worker/Paqueteria.Worker.csproj"],
            entry["allowed_project_files"],
        )
        # Azure.Core 1.63.0 and the five moves it forces: new versions of ADP-001-AZURE packages,
        # each reached by one exact upgrade step in each of the four lockfiles.
        moves = {
            "Azure.Core": ("1.61.0", "1.63.0"),
            "Microsoft.Bcl.AsyncInterfaces": ("10.0.9", "10.0.10"),
            "Microsoft.Identity.Client": ("4.84.2", "4.90.0"),
            "Microsoft.Identity.Client.Extensions.Msal": ("4.84.2", "4.90.0"),
            "System.ClientModel": ("1.15.0", "1.16.0"),
            "System.Memory.Data": ("10.0.9", "10.0.10"),
        }
        self.assertEqual(
            {package: (target, locks) for package, (_, target) in moves.items()},
            {item["id"]: (item["version"], item["lock_files"]) for item in entry["additional_package_versions"]},
        )
        adp = {
            item["id"]: item
            for item in next(
                admission for admission in policy["dependency_admissions"] if admission["id"] == "ADP-001-AZURE"
            )["admitted_transitive_packages"]
        }
        self.assertEqual(
            sorted((lock, package, *versions) for lock in locks for package, versions in moves.items()),
            sorted(
                (item["lock_file"], item["id"], item["from_version"], item["to_version"])
                for item in entry["baseline_package_upgrades"]
            ),
        )
        for item in entry["baseline_package_upgrades"]:
            self.assertEqual(adp[item["id"]]["content_hash"], item["from_content_hash"])
        self.assertNotIn("baseline_package_removals", entry)
        # The IntegrationTests Microsoft.Bcl.AsyncInterfaces step continues ADP-001-AZURE's chain.
        chain = rel000.admission_amendments(policy["dependency_admissions"])["upgrades"][
            ("tests/Paqueteria.IntegrationTests/packages.lock.json", "net10.0", "microsoft.bcl.asyncinterfaces")
        ]
        self.assertEqual(
            [("ADP-001-AZURE", "6.0.0", "10.0.9"), ("OBS-003-OPENTELEMETRY", "10.0.9", "10.0.10")],
            [(step["admission_id"], step["from_version"], step["to_version"]) for step in chain],
        )
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(policy, "deps/obs-003-opentelemetry"),
        )

    def test_v2_policy_is_rejected_from_the_tree(self):
        value = self.policy([])
        value["format_version"] = "paquetenvia-rel000-security-remediation-policy-v2"
        self.assert_reason(
            "REMEDIATION_POLICY_FORMAT_INVALID", lambda: rel000.validate_remediation_policy(value)
        )
        del value["dependency_admissions"]
        value["format_version"] = rel000.REMEDIATION_POLICY_FORMAT
        self.assert_reason(
            "DEPENDENCY_ADMISSION_POLICY_INVALID", lambda: rel000.validate_remediation_policy(value)
        )

    def test_invalid_admissions_are_rejected(self):
        duplicate_package = self.admission(
            id="DEP-OTHER",
            authorized_source_branch="deps/other",
            admitted_transitive_packages=[],
        )
        cases = {
            "missing decision": self.admission(owner_decision_id=""),
            "bad status": self.admission(status="PENDING"),
            "bad mode": self.admission(mode=rel000.SECURITY_REMEDIATION),
            "no direct package": self.admission(admitted_direct_packages=[]),
            "range version": self.admission(
                admitted_direct_packages=[
                    {"id": "Admitted.Direct", "version": "[2.0.0, )", "content_hash": self.DIRECT_HASH}
                ]
            ),
            "prerelease": self.admission(
                admitted_direct_packages=[
                    {"id": "Admitted.Direct", "version": "2.0.0-rc.1", "content_hash": self.DIRECT_HASH}
                ]
            ),
            "missing hash": self.admission(
                admitted_direct_packages=[{"id": "Admitted.Direct", "version": "2.0.0"}]
            ),
            "remediation branch": self.admission(
                authorized_source_branch="fix/security-2026-09-next-critical"
            ),
            "development branch": self.admission(authorized_source_branch="development"),
            "props not allowed": self.admission(
                allowed_dependency_files=["app/packages.lock.json"],
                required_dependency_files=["app/packages.lock.json"],
            ),
            "required outside allowed": self.admission(
                required_dependency_files=["Directory.Packages.props", "other/packages.lock.json"]
            ),
            "project file is not a csproj": self.admission(allowed_project_files=["app/Program.cs"]),
            "bad expiry": self.admission(expires="2026-02-30"),
            "unknown field": self.admission(authorized_base_sha="0" * 40),
        }
        for label, entry in cases.items():
            with self.subTest(label=label):
                self.assert_reason(
                    "DEPENDENCY_ADMISSION_POLICY_INVALID",
                    lambda: rel000.validate_remediation_policy(self.policy([entry])),
                )
        with self.subTest(label="package admitted twice"):
            self.assert_reason(
                "DEPENDENCY_ADMISSION_POLICY_INVALID",
                lambda: rel000.validate_remediation_policy(
                    self.policy([self.admission(), duplicate_package])
                ),
            )
        with self.subTest(label="duplicate id"):
            self.assert_reason(
                "DEPENDENCY_ADMISSION_POLICY_INVALID",
                lambda: rel000.validate_remediation_policy(
                    self.policy(
                        [
                            self.admission(),
                            self.admission(
                                authorized_source_branch="deps/other",
                                admitted_direct_packages=[
                                    {"id": "Other.Direct", "version": "1.0.0", "content_hash": self.DIRECT_HASH}
                                ],
                                admitted_transitive_packages=[],
                            ),
                        ]
                    )
                ),
            )
        self.assert_reason(
            "DEPENDENCY_ADMISSION_ECOSYSTEM_UNSUPPORTED",
            lambda: rel000.validate_remediation_policy(self.policy([self.admission(ecosystem="pnpm")])),
        )

    def test_base_admissions_are_read_from_the_tested_base_only(self):
        self.assertEqual([], rel000.load_base_dependency_admissions(self.root, self.base))
        policy_path = self.root / rel000.REMEDIATION_POLICY_PATH
        policy_path.parent.mkdir(parents=True)
        legacy = self.policy([])
        legacy["format_version"] = "paquetenvia-rel000-security-remediation-policy-v2"
        del legacy["dependency_admissions"]
        policy_path.write_text(json.dumps(legacy), encoding="utf-8")
        self.git("add", ".")
        self.git("commit", "-qm", "legacy policy")
        legacy_base = self.git("rev-parse", "HEAD")
        self.assertEqual([], rel000.load_base_dependency_admissions(self.root, legacy_base))
        policy_path.write_text(json.dumps(self.policy([self.admission()])), encoding="utf-8")
        # Uncommitted: the tree admits, the base does not.
        self.assertEqual([], rel000.load_base_dependency_admissions(self.root, legacy_base))
        self.git("add", ".")
        self.git("commit", "-qm", "admission")
        admitted_base = self.git("rev-parse", "HEAD")
        self.assertEqual(
            ["DEP-TEST"],
            [item["id"] for item in rel000.load_base_dependency_admissions(self.root, admitted_base)],
        )


class DependencyAdmissionAmendmentTests(unittest.TestCase):
    """GOV-DEPENDENCY-ADMISSION-001 amendments: exact upgrades, removals and extra versions only."""

    H = {name: (name[0] * 86 + "==") for name in ("Direct", "Transitive", "New", "Shared", "Other", "Xtra")}
    TODAY = "2026-09-28"
    PROPS_BASE = (
        "<Project>\n"
        "  <PropertyGroup>\n"
        "    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>\n"
        "  </PropertyGroup>\n"
        "  <ItemGroup>\n"
        '    <PackageVersion Include="Baseline.Direct" Version="1.2.3" />\n'
        "  </ItemGroup>\n"
        "</Project>\n"
    )
    OLD_HASH = "O" * 86 + "=="
    PRUNED_HASH = "P" * 86 + "=="

    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-amendment-tests-")
        self.root = Path(self.temp.name) / "repo"
        self.root.mkdir()
        (self.root / "Directory.Packages.props").write_text(self.PROPS_BASE, encoding="utf-8")
        for directory in ("app", "host"):
            (self.root / directory).mkdir()
        self.write_project()
        self.write_lock(
            "app",
            {
                "Baseline.Direct": {
                    "type": "Direct",
                    "requested": "[1.2.3, )",
                    "resolved": "1.2.3",
                    "contentHash": "baseline-direct-hash",
                    "dependencies": {"Baseline.Transitive": "4.5.6", "Pruned.Transitive": "1.0.0"},
                },
                "Baseline.Transitive": {"type": "Transitive", "resolved": "4.5.6", "contentHash": "bt"},
                "Pruned.Transitive": {"type": "Transitive", "resolved": "1.0.0", "contentHash": self.PRUNED_HASH},
                "Old.Async": {"type": "Transitive", "resolved": "6.0.0", "contentHash": self.OLD_HASH},
            },
        )
        self.write_lock(
            "host",
            {
                "Baseline.Transitive": {"type": "Transitive", "resolved": "4.5.6", "contentHash": "bt"},
                "Old.Async": {"type": "Transitive", "resolved": "6.0.0", "contentHash": self.OLD_HASH},
            },
        )
        self.git("init", "-q")
        self.git("config", "user.email", "rel000@example.invalid")
        self.git("config", "user.name", "REL-000 Tests")
        self.git("config", "commit.gpgsign", "false")
        self.git("add", ".")
        self.git("commit", "-qm", "base")
        self.base = self.git("rev-parse", "HEAD")

    def tearDown(self) -> None:
        self.temp.cleanup()

    def git(self, *arguments: str) -> str:
        return subprocess.check_output(["git", "-C", str(self.root), *arguments], text=True).strip()

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def write_project(self, package_body: str = "") -> None:
        (self.root / "app/App.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>'
            '<PackageReference Include="Baseline.Direct" />'
            f"{package_body}"
            "</ItemGroup></Project>\n",
            encoding="utf-8",
        )

    def write_lock(self, directory: str, nodes: dict[str, Any]) -> None:
        (self.root / directory / "packages.lock.json").write_text(
            json.dumps({"version": 2, "dependencies": {"net10.0": nodes}}, indent=2) + "\n",
            encoding="utf-8",
        )

    def read_nodes(self, directory: str) -> dict[str, Any]:
        return json.loads((self.root / directory / "packages.lock.json").read_text(encoding="utf-8"))[
            "dependencies"
        ]["net10.0"]

    def other(self) -> dict[str, Any]:
        """A merged admission that already admits Shared.Abstractions 8.19.2."""
        return {
            "id": "DEP-OTHER",
            "mode": rel000.DEPENDENCY_ADMISSION,
            "status": "MERGED",
            "owner_decision_id": "GOV-DEPENDENCY-ADMISSION-001",
            "authorized_source_branch": "deps/other",
            "ecosystem": "nuget",
            "admitted_direct_packages": [
                {"id": "Other.Direct", "version": "1.0.0", "content_hash": self.H["Other"]}
            ],
            "admitted_transitive_packages": [
                {"id": "Shared.Abstractions", "version": "8.19.2", "content_hash": self.H["Shared"]}
            ],
            "allowed_dependency_files": ["Directory.Packages.props"],
            "required_dependency_files": ["Directory.Packages.props"],
            "allowed_project_files": [],
        }

    def admission(self, **overrides: Any) -> dict[str, Any]:
        value = {
            "id": "DEP-AMEND",
            "mode": rel000.DEPENDENCY_ADMISSION,
            "status": "ACTIVE",
            "owner_decision_id": "GOV-DEPENDENCY-ADMISSION-001",
            "authorized_source_branch": "deps/amend",
            "ecosystem": "nuget",
            "admitted_direct_packages": [
                {"id": "Admitted.Direct", "version": "2.0.0", "content_hash": self.H["Direct"]}
            ],
            "admitted_transitive_packages": [
                {"id": "Admitted.Transitive", "version": "3.1.0", "content_hash": self.H["Transitive"]},
                {"id": "Old.Async", "version": "10.0.9", "content_hash": self.H["New"]},
            ],
            "additional_package_versions": [
                {
                    "id": "Shared.Abstractions",
                    "version": "8.14.0",
                    "content_hash": self.H["Xtra"],
                    "lock_files": ["host/packages.lock.json"],
                }
            ],
            "baseline_package_upgrades": [
                {
                    "lock_file": "app/packages.lock.json",
                    "framework": "net10.0",
                    "id": "Old.Async",
                    "from_version": "6.0.0",
                    "from_content_hash": self.OLD_HASH,
                    "to_version": "10.0.9",
                    "to_content_hash": self.H["New"],
                }
            ],
            "baseline_package_removals": [
                {
                    "lock_file": "app/packages.lock.json",
                    "framework": "net10.0",
                    "id": "Pruned.Transitive",
                    "version": "1.0.0",
                    "content_hash": self.PRUNED_HASH,
                }
            ],
            "allowed_dependency_files": [
                "Directory.Packages.props",
                "app/packages.lock.json",
                "host/packages.lock.json",
            ],
            "required_dependency_files": [
                "Directory.Packages.props",
                "app/packages.lock.json",
                "host/packages.lock.json",
            ],
            "allowed_project_files": ["app/App.csproj"],
        }
        value.update(overrides)
        return value

    def admissions(self, **overrides: Any) -> list[dict[str, Any]]:
        return [self.other(), self.admission(**overrides)]

    def apply(self) -> None:
        (self.root / "Directory.Packages.props").write_text(
            self.PROPS_BASE.replace(
                '    <PackageVersion Include="Baseline.Direct" Version="1.2.3" />\n',
                '    <PackageVersion Include="Admitted.Direct" Version="2.0.0" />\n'
                '    <PackageVersion Include="Baseline.Direct" Version="1.2.3" />\n',
            ),
            encoding="utf-8",
        )
        self.write_project('<PackageReference Include="Admitted.Direct" />')
        app = self.read_nodes("app")
        app["Admitted.Direct"] = {
            "type": "Direct",
            "requested": "[2.0.0, )",
            "resolved": "2.0.0",
            "contentHash": self.H["Direct"],
            "dependencies": {"Admitted.Transitive": "3.1.0"},
        }
        app["Admitted.Transitive"] = {"type": "Transitive", "resolved": "3.1.0", "contentHash": self.H["Transitive"]}
        app["Old.Async"] = {"type": "Transitive", "resolved": "10.0.9", "contentHash": self.H["New"]}
        del app["Pruned.Transitive"]
        del app["Baseline.Direct"]["dependencies"]["Pruned.Transitive"]
        self.write_lock("app", app)
        host = self.read_nodes("host")
        host["Admitted.Transitive"] = {"type": "Transitive", "resolved": "3.1.0", "contentHash": self.H["Transitive"]}
        host["Shared.Abstractions"] = {"type": "Transitive", "resolved": "8.14.0", "contentHash": self.H["Xtra"]}
        self.write_lock("host", host)

    def diff(self, admissions=None, branch="deps/amend"):
        return rel000.validate_dependency_diff(
            self.root,
            self.base,
            rel000.NORMAL_RELEASE_EVIDENCE,
            None,
            self.admissions() if admissions is None else admissions,
            branch,
            self.TODAY,
        )

    def changed(self) -> list[str]:
        return sorted(
            set(self.git("diff", "--name-only", self.base).splitlines())
            | set(self.git("ls-files", "--others", "--exclude-standard").splitlines())
        )

    def graph(self, admissions=None):
        return rel000.package_graph_lockfile_diff(
            self.root, self.base, self.changed(), self.admissions() if admissions is None else admissions
        )

    def edit(self, directory: str, change) -> None:
        nodes = self.read_nodes(directory)
        change(nodes)
        self.write_lock(directory, nodes)

    # --- accepted -------------------------------------------------------------

    def test_declared_amendments_pass_and_belong_to_their_own_admission(self):
        self.apply()
        result = self.diff()
        self.assertEqual(["DEP-AMEND"], result["dependency_admission_ids"])
        self.assertEqual(
            ["app/packages.lock.json", "host/packages.lock.json"],
            result["baseline_package_graph_lockfiles"],
        )
        lockfiles, usage = self.graph(
            [self.other(), self.admission(status="MERGED")]
        )
        self.assertEqual(["app/packages.lock.json", "host/packages.lock.json"], lockfiles)
        self.assertEqual(["host/packages.lock.json"], usage["Shared.Abstractions@8.14.0"])
        self.assertEqual(
            ["app/packages.lock.json"], usage["upgrade:app/packages.lock.json:net10.0:Old.Async@10.0.9"]
        )
        self.assertEqual(
            ["app/packages.lock.json"], usage["removal:app/packages.lock.json:net10.0:Pruned.Transitive"]
        )

    # --- anything undeclared still fails ---------------------------------------

    def test_undeclared_removal_fails(self):
        self.apply()
        self.edit("host", lambda nodes: nodes.pop("Baseline.Transitive"))
        self.assert_reason("DEPENDENCY_ADMISSION_BASELINE_PACKAGE_REMOVED", self.diff)

    def test_removal_of_a_different_version_than_declared_fails(self):
        self.apply()
        removal = dict(self.admission()["baseline_package_removals"][0], version="1.0.1")
        self.assert_reason(
            "DEPENDENCY_ADMISSION_BASELINE_PACKAGE_REMOVED",
            lambda: self.diff(self.admissions(baseline_package_removals=[removal])),
        )

    def test_upgrade_to_an_undeclared_version_fails(self):
        self.apply()
        self.edit("app", lambda nodes: nodes["Old.Async"].update(resolved="10.0.8"))
        self.assert_reason("DEPENDENCY_ADMISSION_BASELINE_PACKAGE_CHANGED", self.diff)

    def test_upgrade_in_an_undeclared_lockfile_fails(self):
        self.apply()
        self.edit(
            "host",
            lambda nodes: nodes.__setitem__(
                "Old.Async", {"type": "Transitive", "resolved": "10.0.9", "contentHash": self.H["New"]}
            ),
        )
        self.assert_reason("DEPENDENCY_ADMISSION_BASELINE_PACKAGE_CHANGED", self.diff)

    def test_upgrade_that_also_changes_the_node_type_fails(self):
        self.apply()
        self.edit(
            "app",
            lambda nodes: nodes["Old.Async"].update(type="CentralTransitive", requested="[10.0.9, )"),
        )
        self.assert_reason("DEPENDENCY_ADMISSION_BASELINE_PACKAGE_CHANGED", self.diff)

    def test_dropping_an_edge_to_a_node_that_was_not_removed_fails(self):
        self.apply()
        self.edit("app", lambda nodes: nodes["Baseline.Direct"]["dependencies"].pop("Baseline.Transitive"))
        self.assert_reason("DEPENDENCY_ADMISSION_BASELINE_PACKAGE_CHANGED", self.diff)

    def test_pruned_edges_do_not_excuse_any_other_change(self):
        self.apply()
        self.edit("app", lambda nodes: nodes["Baseline.Direct"].update(contentHash="tampered"))
        self.assert_reason("DEPENDENCY_ADMISSION_BASELINE_PACKAGE_CHANGED", self.diff)

    def test_edge_pruning_without_the_declared_removal_fails(self):
        self.apply()
        self.assert_reason(
            "DEPENDENCY_ADMISSION_BASELINE_PACKAGE_REMOVED",
            lambda: self.diff(self.admissions(baseline_package_removals=[])),
        )

    def test_additional_version_outside_its_lockfiles_fails(self):
        self.apply()
        self.edit(
            "app",
            lambda nodes: nodes.__setitem__(
                "Shared.Abstractions", {"type": "Transitive", "resolved": "8.14.0", "contentHash": self.H["Xtra"]}
            ),
        )
        self.assert_reason("DEPENDENCY_ADMISSION_VERSION_MISMATCH", self.diff)

    def test_additional_version_with_another_hash_fails(self):
        self.apply()
        self.edit("host", lambda nodes: nodes["Shared.Abstractions"].update(contentHash="Z" * 86 + "=="))
        self.assert_reason("DEPENDENCY_ADMISSION_CONTENT_HASH_MISMATCH", self.diff)

    def test_additional_version_cannot_be_central(self):
        self.apply()
        self.edit(
            "host",
            lambda nodes: nodes["Shared.Abstractions"].update(type="CentralTransitive", requested="[8.14.0, )"),
        )
        self.assert_reason("DEPENDENCY_ADMISSION_DIRECT_PACKAGE_NOT_ADMITTED", self.diff)

    def test_a_third_version_of_the_shared_package_fails(self):
        self.apply()
        self.edit("host", lambda nodes: nodes["Shared.Abstractions"].update(resolved="8.15.0"))
        self.assert_reason("DEPENDENCY_ADMISSION_VERSION_MISMATCH", self.diff)

    def test_every_declared_amendment_must_be_delivered(self):
        self.apply()
        self.edit(
            "app",
            lambda nodes: (
                nodes.__setitem__(
                    "Pruned.Transitive", {"type": "Transitive", "resolved": "1.0.0", "contentHash": self.PRUNED_HASH}
                ),
                nodes["Baseline.Direct"]["dependencies"].__setitem__("Pruned.Transitive", "1.0.0"),
            ),
        )
        failure = self.assert_reason("DEPENDENCY_ADMISSION_INCOMPLETE", self.diff)
        self.assertEqual(
            ["removal:app/packages.lock.json:net10.0:Pruned.Transitive"],
            failure.details["missing_lock_packages"],
        )

    def test_amendments_of_other_branches_or_merged_admissions_cannot_be_introduced(self):
        self.apply()
        self.assert_reason("DEPENDENCY_ADMISSION_BRANCH_NOT_AUTHORIZED", lambda: self.diff(branch="deps/other"))
        self.assert_reason(
            "DEPENDENCY_ADMISSION_NOT_ACTIVE",
            lambda: self.diff([self.other(), self.admission(status="MERGED")]),
        )

    def test_without_the_admission_the_amendments_are_not_applied(self):
        self.apply()
        with self.assertRaises(rel000.ValidationFailure) as raised:
            self.diff([self.other()])
        self.assertIn(
            raised.exception.reason_code,
            {"DEPENDENCY_ADMISSION_UNREGISTERED_PACKAGE", "UNAUTHORIZED_DEPENDENCY_FILE_CHANGED"},
        )
        with self.assertRaises(rel000.ValidationFailure):
            self.graph([self.other()])

    # --- upgrade chains across admissions (GOV-REL000-CHAINED-UPGRADES-2026-10-12) --
    #
    # DEP-AMEND (merged) moved app Old.Async 6.0.0 -> 10.0.9 and admits Admitted.Transitive
    # 3.1.0. DEP-CHAIN, a later admission, continues the chain 10.0.9 -> 10.0.10 and moves
    # the non-baseline host Admitted.Transitive 3.1.0 -> 3.2.0, both onto its own declared
    # additional versions.

    CHAIN_DIRECT_HASH = "C" * 86 + "=="
    NEWER_HASH = "W" * 86 + "=="
    MOVED_HASH = "M" * 86 + "=="

    def chain_admission(self, **overrides: Any) -> dict[str, Any]:
        value = {
            "id": "DEP-CHAIN",
            "mode": rel000.DEPENDENCY_ADMISSION,
            "status": "ACTIVE",
            "owner_decision_id": "GOV-DEPENDENCY-ADMISSION-001",
            "authorized_source_branch": "deps/chain",
            "ecosystem": "nuget",
            "admitted_direct_packages": [
                {"id": "Chain.Direct", "version": "1.0.0", "content_hash": self.CHAIN_DIRECT_HASH}
            ],
            "admitted_transitive_packages": [],
            "additional_package_versions": [
                {
                    "id": "Admitted.Transitive",
                    "version": "3.2.0",
                    "content_hash": self.MOVED_HASH,
                    "lock_files": ["host/packages.lock.json"],
                },
                {
                    "id": "Old.Async",
                    "version": "10.0.10",
                    "content_hash": self.NEWER_HASH,
                    "lock_files": ["app/packages.lock.json"],
                },
            ],
            "baseline_package_upgrades": [
                {
                    "lock_file": "app/packages.lock.json",
                    "framework": "net10.0",
                    "id": "Old.Async",
                    "from_version": "10.0.9",
                    "from_content_hash": self.H["New"],
                    "to_version": "10.0.10",
                    "to_content_hash": self.NEWER_HASH,
                },
                {
                    "lock_file": "host/packages.lock.json",
                    "framework": "net10.0",
                    "id": "Admitted.Transitive",
                    "from_version": "3.1.0",
                    "from_content_hash": self.H["Transitive"],
                    "to_version": "3.2.0",
                    "to_content_hash": self.MOVED_HASH,
                },
            ],
            "allowed_dependency_files": [
                "Directory.Packages.props",
                "app/packages.lock.json",
                "host/packages.lock.json",
            ],
            "required_dependency_files": [
                "Directory.Packages.props",
                "app/packages.lock.json",
                "host/packages.lock.json",
            ],
            "allowed_project_files": ["app/App.csproj"],
        }
        value.update(overrides)
        return value

    def chained(self, **overrides: Any) -> list[dict[str, Any]]:
        return [self.other(), self.admission(status="MERGED"), self.chain_admission(**overrides)]

    def promote_first_admission(self) -> str:
        """Deliver DEP-AMEND and commit it: the tested base of the chained pull request."""

        self.apply()
        self.git("add", ".")
        self.git("commit", "-qm", "DEP-AMEND delivered")
        return self.git("rev-parse", "HEAD")

    def apply_chain(self) -> None:
        props = (self.root / "Directory.Packages.props").read_text(encoding="utf-8")
        (self.root / "Directory.Packages.props").write_text(
            props.replace(
                '    <PackageVersion Include="Baseline.Direct" Version="1.2.3" />\n',
                '    <PackageVersion Include="Baseline.Direct" Version="1.2.3" />\n'
                '    <PackageVersion Include="Chain.Direct" Version="1.0.0" />\n',
            ),
            encoding="utf-8",
        )
        self.write_project(
            '<PackageReference Include="Admitted.Direct" /><PackageReference Include="Chain.Direct" />'
        )
        self.edit(
            "app",
            lambda nodes: (
                nodes.__setitem__(
                    "Chain.Direct",
                    {
                        "type": "Direct",
                        "requested": "[1.0.0, )",
                        "resolved": "1.0.0",
                        "contentHash": self.CHAIN_DIRECT_HASH,
                    },
                ),
                nodes["Old.Async"].update(resolved="10.0.10", contentHash=self.NEWER_HASH),
            ),
        )
        self.edit(
            "host",
            lambda nodes: nodes["Admitted.Transitive"].update(resolved="3.2.0", contentHash=self.MOVED_HASH),
        )

    def chain_diff(self, tested_base: str, admissions=None, branch: str = "deps/chain"):
        return rel000.validate_dependency_diff(
            self.root,
            tested_base,
            rel000.NORMAL_RELEASE_EVIDENCE,
            None,
            self.chained() if admissions is None else admissions,
            branch,
            self.TODAY,
        )

    def test_chained_upgrade_is_accepted_against_the_tested_base_and_the_baseline(self):
        rel000.validate_remediation_policy(self.policy(self.chained()))
        tested_base = self.promote_first_admission()
        # While the chained admission is registered but not delivered, the baseline graph
        # holds through the first declared step only.
        lockfiles, usage = self.graph(self.chained())
        self.assertEqual(["app/packages.lock.json", "host/packages.lock.json"], lockfiles)
        self.assertEqual(["app/packages.lock.json"], usage["upgrade:app/packages.lock.json:net10.0:Old.Async@10.0.9"])
        self.assertNotIn("upgrade:app/packages.lock.json:net10.0:Old.Async@10.0.10", usage)

        self.apply_chain()
        result = self.chain_diff(tested_base)
        self.assertEqual("ADMITTED_DEPENDENCIES", result["dependency_diff_against_base"])
        self.assertEqual(["DEP-CHAIN"], result["dependency_admission_ids"])
        self.assertEqual(
            ["app/packages.lock.json", "host/packages.lock.json"], result["baseline_package_graph_lockfiles"]
        )
        _, introduced = rel000.package_graph_lockfile_diff(
            self.root, tested_base, self.changed_since(tested_base), self.chained()
        )
        # Each upgrade that lands on a declared additional version delivers it in that lockfile.
        self.assertEqual(["app/packages.lock.json"], introduced["Old.Async@10.0.10"])
        self.assertEqual(["host/packages.lock.json"], introduced["Admitted.Transitive@3.2.0"])
        self.assertEqual(
            ["app/packages.lock.json"], introduced["upgrade:app/packages.lock.json:net10.0:Old.Async@10.0.10"]
        )
        self.assertNotIn("upgrade:app/packages.lock.json:net10.0:Old.Async@10.0.9", introduced)

        # Against the MVP-0 style baseline the node moves 6.0.0 -> 10.0.9 -> 10.0.10 through
        # both exact declared steps, each credited to its own admission.
        lockfiles, usage = self.graph(self.chained(status="MERGED"))
        self.assertEqual(["app/packages.lock.json", "host/packages.lock.json"], lockfiles)
        amendments = rel000.admission_amendments(self.chained())
        catalog = rel000.admitted_package_catalog(self.chained())
        for key, admission_id in (
            ("upgrade:app/packages.lock.json:net10.0:Old.Async@10.0.9", "DEP-AMEND"),
            ("upgrade:app/packages.lock.json:net10.0:Old.Async@10.0.10", "DEP-CHAIN"),
            ("Admitted.Transitive@3.2.0", "DEP-CHAIN"),
        ):
            with self.subTest(key=key):
                self.assertIn(key, usage)
                self.assertEqual(admission_id, rel000.usage_admission_id(key, catalog, amendments))
        self.assertEqual(
            [("6.0.0", "10.0.9", "DEP-AMEND"), ("10.0.9", "10.0.10", "DEP-CHAIN")],
            [
                (step["from_version"], step["to_version"], step["admission_id"])
                for step in amendments["upgrades"][("app/packages.lock.json", "net10.0", "old.async")]
            ],
        )

    def changed_since(self, tested_base: str) -> list[str]:
        return sorted(
            set(self.git("diff", "--name-only", tested_base).splitlines())
            | set(self.git("ls-files", "--others", "--exclude-standard").splitlines())
        )

    def test_chained_step_with_a_from_version_mismatch_is_rejected(self):
        step = self.chain_admission()["baseline_package_upgrades"][0]
        cases = {
            "another from version": dict(step, from_version="10.0.8"),
            "another from content hash": dict(step, from_content_hash=self.OLD_HASH),
            "competing step from the chain start": dict(step, from_version="6.0.0", from_content_hash=self.OLD_HASH),
        }
        for label, upgrade in cases.items():
            with self.subTest(label=label):
                upgrades = [upgrade, self.chain_admission()["baseline_package_upgrades"][1]]
                self.assert_reason(
                    "DEPENDENCY_ADMISSION_AMENDMENT_CONFLICT",
                    lambda: rel000.validate_remediation_policy(
                        self.policy(self.chained(baseline_package_upgrades=upgrades))
                    ),
                )

    def test_overlapping_declarations_across_admissions_are_rejected(self):
        upgrades = self.chain_admission()["baseline_package_upgrades"]
        additional = self.chain_admission()["additional_package_versions"]
        removal = self.admission()["baseline_package_removals"][0]
        cases = {
            "removal of a node another admission upgraded": {
                "baseline_package_upgrades": upgrades[1:],
                "additional_package_versions": additional[:1],
                "baseline_package_removals": [
                    dict(removal, id="Old.Async", version="10.0.9", content_hash=self.H["New"])
                ],
            },
            "removal of a node another admission removed": {"baseline_package_removals": [removal]},
            "chain that revisits a version": {
                "baseline_package_upgrades": [
                    dict(upgrades[0], to_version="6.0.0", to_content_hash=self.OLD_HASH),
                    upgrades[1],
                ],
                "additional_package_versions": [
                    additional[0],
                    dict(additional[1], version="6.0.0", content_hash=self.OLD_HASH),
                ],
            },
            # Another spelling of a visited version still carries the visited content hash.
            "chain that revisits a content hash": {
                "baseline_package_upgrades": [
                    dict(upgrades[0], to_version="6.0.0.0", to_content_hash=self.OLD_HASH),
                    upgrades[1],
                ],
                "additional_package_versions": [
                    additional[0],
                    dict(additional[1], version="6.0.0.0", content_hash=self.OLD_HASH),
                ],
            },
        }
        for label, overrides in cases.items():
            with self.subTest(label=label):
                self.assert_reason(
                    "DEPENDENCY_ADMISSION_AMENDMENT_CONFLICT",
                    lambda: rel000.validate_remediation_policy(self.policy(self.chained(**overrides))),
                )
        # The index itself never lets a later declaration replace an earlier one.
        competing = self.chained(
            baseline_package_upgrades=[dict(upgrades[0], from_version="6.0.0", from_content_hash=self.OLD_HASH)]
        )
        self.assert_reason(
            "DEPENDENCY_ADMISSION_AMENDMENT_CONFLICT", lambda: rel000.admission_amendments(competing)
        )

    def test_chained_upgrade_onto_an_undeclared_version_is_rejected(self):
        tested_base = self.promote_first_admission()
        for label, change in {
            "undeclared version": lambda nodes: nodes["Old.Async"].update(resolved="10.0.11"),
            "declared version with another hash": lambda nodes: nodes["Old.Async"].update(
                contentHash="Z" * 86 + "=="
            ),
            "back to the intermediate version with the final hash": lambda nodes: nodes["Old.Async"].update(
                resolved="10.0.9"
            ),
        }.items():
            with self.subTest(label=label):
                self.git("checkout", "--", ".")
                self.apply_chain()
                self.edit("app", change)
                self.assert_reason(
                    "DEPENDENCY_ADMISSION_BASELINE_PACKAGE_CHANGED", lambda: self.chain_diff(tested_base)
                )
                self.assert_reason(
                    "DEPENDENCY_ADMISSION_BASELINE_PACKAGE_CHANGED",
                    lambda: self.graph(self.chained(status="MERGED")),
                )
        # The registry still refuses a step onto a version its admission does not declare.
        step = dict(self.chain_admission()["baseline_package_upgrades"][0], to_version="10.0.11")
        self.assert_reason(
            "DEPENDENCY_ADMISSION_POLICY_INVALID",
            lambda: rel000.validate_remediation_policy(
                self.policy(
                    self.chained(
                        baseline_package_upgrades=[step, self.chain_admission()["baseline_package_upgrades"][1]]
                    )
                )
            ),
        )

    def test_chained_upgrade_needs_its_admission_branch_and_full_delivery(self):
        tested_base = self.promote_first_admission()
        self.apply_chain()
        self.assert_reason(
            "DEPENDENCY_ADMISSION_BRANCH_NOT_AUTHORIZED", lambda: self.chain_diff(tested_base, branch="deps/amend")
        )
        self.assert_reason(
            "DEPENDENCY_ADMISSION_NOT_ACTIVE", lambda: self.chain_diff(tested_base, self.chained(status="MERGED"))
        )
        with self.assertRaises(rel000.ValidationFailure):
            self.chain_diff(tested_base, [self.other(), self.admission(status="MERGED")])
        # The credit is per lockfile: an additional version named for a lockfile whose node
        # was not upgraded is not delivered.
        additional = self.chain_admission()["additional_package_versions"]
        widened = [additional[0], dict(additional[1], lock_files=["app/packages.lock.json", "host/packages.lock.json"])]
        failure = self.assert_reason(
            "DEPENDENCY_ADMISSION_INCOMPLETE",
            lambda: self.chain_diff(tested_base, self.chained(additional_package_versions=widened)),
        )
        self.assertEqual(["Old.Async@10.0.10"], failure.details["missing_lock_packages"])

    def test_the_same_additional_version_twice_is_rejected_when_the_policy_loads(self):
        # DEP-AMEND already declares Shared.Abstractions 8.14.0; the registry rejects a
        # second declaration (any casing) before the amendment index is built.
        shared = self.admission()["additional_package_versions"][0]
        for spelling in ("Shared.Abstractions", "shared.abstractions"):
            with self.subTest(spelling=spelling):
                duplicated = [
                    *self.chain_admission()["additional_package_versions"],
                    dict(shared, id=spelling),
                ]
                admissions = self.chained(additional_package_versions=duplicated)
                self.assert_reason(
                    "DEPENDENCY_ADMISSION_POLICY_INVALID",
                    lambda: rel000.validate_remediation_policy(self.policy(admissions)),
                )
                # The index's own branch is defensive: reachable only by a direct call.
                self.assert_reason(
                    "DEPENDENCY_ADMISSION_AMENDMENT_CONFLICT", lambda: rel000.admission_amendments(admissions)
                )

    # The single-step limit against a tested base comes from the single-admission rule of
    # validate_dependency_admission_source: every step is credited to its own admission.

    THIRD_DIRECT_HASH = "K" * 86 + "=="
    THIRD_HASH = "J" * 86 + "=="

    def third_admission(self) -> dict[str, Any]:
        """A third admission that continues the Old.Async chain 10.0.10 -> 10.0.11."""

        return {
            "id": "DEP-THIRD",
            "mode": rel000.DEPENDENCY_ADMISSION,
            "status": "ACTIVE",
            "owner_decision_id": "GOV-DEPENDENCY-ADMISSION-001",
            "authorized_source_branch": "deps/third",
            "ecosystem": "nuget",
            "admitted_direct_packages": [
                {"id": "Third.Direct", "version": "1.0.0", "content_hash": self.THIRD_DIRECT_HASH}
            ],
            "admitted_transitive_packages": [],
            "additional_package_versions": [
                {
                    "id": "Old.Async",
                    "version": "10.0.11",
                    "content_hash": self.THIRD_HASH,
                    "lock_files": ["app/packages.lock.json"],
                }
            ],
            "baseline_package_upgrades": [
                {
                    "lock_file": "app/packages.lock.json",
                    "framework": "net10.0",
                    "id": "Old.Async",
                    "from_version": "10.0.10",
                    "from_content_hash": self.NEWER_HASH,
                    "to_version": "10.0.11",
                    "to_content_hash": self.THIRD_HASH,
                }
            ],
            "allowed_dependency_files": ["Directory.Packages.props", "app/packages.lock.json"],
            "required_dependency_files": ["Directory.Packages.props", "app/packages.lock.json"],
            "allowed_project_files": ["app/App.csproj"],
        }

    def move_old_async(self, version: str, content_hash: str) -> None:
        self.edit("app", lambda nodes: nodes["Old.Async"].update(resolved=version, contentHash=content_hash))

    def test_a_jump_over_two_admissions_steps_is_rejected(self):
        # Against the original base, 6.0.0 -> 10.0.10 would deliver DEP-AMEND's and DEP-CHAIN's steps.
        self.move_old_async("10.0.10", self.NEWER_HASH)
        for status in ("ACTIVE", "MERGED"):
            for branch in ("deps/amend", "deps/chain"):
                with self.subTest(first_admission=status, branch=branch):
                    failure = self.assert_reason(
                        "DEPENDENCY_ADMISSION_BRANCH_NOT_AUTHORIZED",
                        lambda: self.chain_diff(
                            self.base,
                            [self.other(), self.admission(status=status), self.chain_admission()],
                            branch,
                        ),
                    )
                    self.assertEqual(["DEP-AMEND", "DEP-CHAIN"], failure.details["admission_ids"])

    def test_a_three_step_chain_cannot_skip_the_middle_admission(self):
        admissions = [*self.chained(), self.third_admission()]
        rel000.validate_remediation_policy(self.policy(admissions))
        self.assertEqual(
            ["DEP-AMEND", "DEP-CHAIN", "DEP-THIRD"],
            [
                step["admission_id"]
                for step in rel000.admission_amendments(admissions)["upgrades"][
                    ("app/packages.lock.json", "net10.0", "old.async")
                ]
            ],
        )
        tested_base = self.promote_first_admission()
        # 10.0.9 -> 10.0.11 from DEP-THIRD's branch would also deliver DEP-CHAIN's step.
        self.move_old_async("10.0.11", self.THIRD_HASH)
        for branch in ("deps/third", "deps/chain"):
            with self.subTest(branch=branch):
                failure = self.assert_reason(
                    "DEPENDENCY_ADMISSION_BRANCH_NOT_AUTHORIZED",
                    lambda: self.chain_diff(tested_base, admissions, branch),
                )
                self.assertEqual(["DEP-CHAIN", "DEP-THIRD"], failure.details["admission_ids"])

    def test_the_later_branch_cannot_deliver_only_the_earlier_step(self):
        # Against the original base, 6.0.0 -> 10.0.9 is DEP-AMEND's step only.
        self.move_old_async("10.0.9", self.H["New"])
        for status in ("ACTIVE", "MERGED"):
            with self.subTest(first_admission=status):
                failure = self.assert_reason(
                    "DEPENDENCY_ADMISSION_BRANCH_NOT_AUTHORIZED",
                    lambda: self.chain_diff(
                        self.base,
                        [self.other(), self.admission(status=status), self.chain_admission()],
                        "deps/chain",
                    ),
                )
                self.assertEqual("DEP-AMEND", failure.details["admission_id"])

    def test_committed_admissions_index_as_single_step_chains(self):
        policy = rel000.load_remediation_policy(REPOSITORY_ROOT / rel000.REMEDIATION_POLICY_PATH)
        earlier = [
            item for item in policy["dependency_admissions"] if item["id"] in {"AUTH-001-OIDC", "ADP-001-AZURE"}
        ]
        self.assertEqual(["AUTH-001-OIDC", "ADP-001-AZURE"], [item["id"] for item in earlier])
        amendments = rel000.admission_amendments(earlier)
        self.assertEqual(
            {
                ("tests/Paqueteria.IntegrationTests/packages.lock.json", "net10.0", "microsoft.bcl.asyncinterfaces"): [
                    ("ADP-001-AZURE", "6.0.0", "10.0.9")
                ]
            },
            {
                node: [(step["admission_id"], step["from_version"], step["to_version"]) for step in chain]
                for node, chain in amendments["upgrades"].items()
            },
        )
        self.assertEqual(18, len(amendments["removals"]))
        self.assertEqual({"ADP-001-AZURE"}, {entry["admission_id"] for entry in amendments["extras"].values()})

    # --- registry ---------------------------------------------------------------

    def policy(self, admissions) -> dict[str, Any]:
        value = json.loads((REPOSITORY_ROOT / rel000.REMEDIATION_POLICY_PATH).read_text(encoding="utf-8"))
        value["dependency_admissions"] = admissions
        return value

    def test_registry_accepts_the_exact_amendments(self):
        rel000.validate_remediation_policy(self.policy(self.admissions()))

    def test_registry_rejects_inexact_or_unscoped_amendments(self):
        extra = self.admission()["additional_package_versions"][0]
        upgrade = self.admission()["baseline_package_upgrades"][0]
        removal = self.admission()["baseline_package_removals"][0]
        cases = {
            "wildcard version": {"additional_package_versions": [dict(extra, version="8.*")]},
            "range version": {"baseline_package_upgrades": [dict(upgrade, to_version="[10.0.9, )")]},
            "missing hash": {"baseline_package_removals": [{k: v for k, v in removal.items() if k != "content_hash"}]},
            "unknown key": {"baseline_package_removals": [dict(removal, reason="stale")]},
            "lockfile not allowed": {"baseline_package_removals": [dict(removal, lock_file="other/packages.lock.json")]},
            "not a lockfile": {"baseline_package_removals": [dict(removal, lock_file="Directory.Packages.props")]},
            "wildcard framework": {"baseline_package_removals": [dict(removal, framework="*")]},
            "wildcard package": {"baseline_package_removals": [dict(removal, id="Microsoft.*")]},
            "empty lockfile scope": {"additional_package_versions": [dict(extra, lock_files=[])]},
            "extra of an unadmitted package": {"additional_package_versions": [dict(extra, id="Nobody.Admits")]},
            "extra of a package admitted here": {"additional_package_versions": [dict(extra, id="Admitted.Transitive")]},
            "extra equal to the admitted version": {"additional_package_versions": [dict(extra, version="8.19.2")]},
            "duplicate extra": {"additional_package_versions": [extra, dict(extra)]},
            "upgrade to an unadmitted version": {"baseline_package_upgrades": [dict(upgrade, to_version="10.0.8")]},
            "upgrade without a version change": {"baseline_package_upgrades": [dict(upgrade, from_version="10.0.9")]},
            "node amended twice": {
                "baseline_package_removals": [removal, dict(removal)],
            },
            "upgrade and removal of the same node": {
                "baseline_package_removals": [dict(removal, id="Old.Async", version="6.0.0", content_hash=self.OLD_HASH)],
            },
            "amendments not an array": {"baseline_package_removals": {"app": removal}},
        }
        for label, overrides in cases.items():
            with self.subTest(label=label):
                self.assert_reason(
                    "DEPENDENCY_ADMISSION_POLICY_INVALID",
                    lambda: rel000.validate_remediation_policy(self.policy(self.admissions(**overrides))),
                )


class WebTransitiveRemediationPolicyTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-web-transitive-tests-")
        self.root = Path(self.temp.name)
        self.policy_path = REPOSITORY_ROOT / "tools/rel-000/security-remediation-policy.json"
        self.policy_value = json.loads(self.policy_path.read_text(encoding="utf-8"))

    def tearDown(self) -> None:
        self.temp.cleanup()

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def policy(self):
        return rel000.load_remediation_policy(self.policy_path)

    def authorization(self):
        return copy.deepcopy(
            next(
                item
                for item in self.policy_value["active_remediations"]
                if item["id"] == rel000.WEB_TRANSITIVE_REMEDIATION_ID
            )
        )

    @staticmethod
    def advisory(advisory_id: str, package: str, severity: str, version: str):
        return {
            "advisory_id": advisory_id,
            "package": package,
            "installed_versions": [version],
            "severity": severity,
            "affected_range": "authorized-base-range",
            "patched_range": "authorized-target-range",
            "direct_or_transitive": "transitive",
            "dependency_path_count": 1,
            "fix_available": True,
            "fix_compatibility": "compatible_patch_available",
        }

    def base_advisories(self):
        return [
            self.advisory("GHSA-fxqj-rqcc-2cmp", "postcss", "moderate", "8.5.21"),
            self.advisory(
                "GHSA-rgw5-rvv9-x895",
                "brace-expansion",
                "high",
                "1.1.17,5.0.8",
            ),
            self.advisory("GHSA-2v37-7h3g-55p8", "nanoid", "high", "3.3.16"),
            self.advisory("GHSA-5p4m-2wfm-xmqj", "js-yaml", "high", "4.3.0"),
            self.advisory("GHSA-q939-rpr3-3284", "SSH.NET", "high", "2025.1.0"),
        ]

    @staticmethod
    def audit(advisories):
        values = copy.deepcopy(advisories)
        totals = {
            key: sum(item["severity"] == key for item in values)
            for key in ("critical", "high", "moderate", "low")
        }
        totals["total"] = len(values)
        return {
            "command_executed": True,
            "command_exit_code": 1 if values else 0,
            "parse_succeeded": True,
            "totals": totals,
            "advisories": values,
        }

    def security_inputs(self, *, branch=None, issue_state="OPEN", tracked_ids=None):
        authorization = self.authorization()
        return (
            {
                "number": 5,
                "state": "CLOSED",
                "title": "Sharp historical remediation",
                "url": "https://github.com/example/issues/5",
                "tracked_advisory_ids": [rel000.ISSUE5_ADVISORY],
            },
            {
                "number": 38,
                "state": issue_state,
                "title": authorization["tracked_issue_title"],
                "url": "https://github.com/example/issues/38",
                "tracked_advisory_ids": tracked_ids
                if tracked_ids is not None
                else authorization["issue_advisories"]["38"],
                "related_issue": {
                    "number": 40,
                    "state": issue_state,
                    "title": authorization["related_tracked_issue_title"],
                    "url": "https://github.com/example/issues/40",
                    "tracked_advisory_ids": authorization["issue_advisories"]["40"],
                },
            },
            self.audit(self.base_advisories()),
            branch if branch is not None else self.audit([]),
            {
                "dependency_diff_against_base": "AUTHORIZED_SECURITY_REMEDIATION",
                "vulnerable_lock_versions": [],
            },
        )

    def dependency_repo(self, source_sha=None):
        authorization = self.authorization()
        source_sha = source_sha or authorization["validated_target_sha"]
        root = self.root / "repo"
        authorized_files = sorted(
            set(authorization["allowed_dependency_files"])
            | set(authorization["allowed_non_dependency_files"])
        )
        input_files = sorted(set(authorized_files) | {"apps/web/package.json"})
        for relative in input_files:
            path = root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            content = subprocess.check_output(
                ["git", "show", f"{authorization['authorized_base_sha']}:{relative}"],
                cwd=REPOSITORY_ROOT,
                text=True,
            )
            path.write_text(content, encoding="utf-8")
        subprocess.run(["git", "init", "-q"], cwd=root, check=True)
        subprocess.run(
            ["git", "config", "user.email", "rel000@example.invalid"], cwd=root, check=True
        )
        subprocess.run(
            ["git", "config", "user.name", "REL-000 Tests"], cwd=root, check=True
        )
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "base"], cwd=root, check=True)
        base = subprocess.check_output(
            ["git", "rev-parse", "HEAD"], cwd=root, text=True
        ).strip()
        for relative in authorized_files:
            source = (
                subprocess.check_output(
                    ["git", "show", f"{source_sha}:{relative}"],
                    cwd=REPOSITORY_ROOT,
                    text=True,
                )
                if source_sha
                else (REPOSITORY_ROOT / relative).read_text(encoding="utf-8")
            )
            (root / relative).write_text(
                source,
                encoding="utf-8",
            )
        return root, base, authorization

    def validate_dependency(self, root, base, authorization=None):
        return rel000.validate_dependency_diff(
            root,
            base,
            rel000.SECURITY_REMEDIATION,
            authorization or self.authorization(),
        )

    def test_web_transitive_authorization_remains_active_and_unchanged(self):
        policy = self.policy()
        # SEC-2026-18 retired both minimatch acceptances (SEC-2026-16 and SEC-2026-17's escape
        # acceptance) and merged (#379); all three are historical now.
        self.assertEqual(
            {rel000.WEB_TRANSITIVE_REMEDIATION_ID, *SEC_2026_18_ACTIVE_IDS},
            {item["id"] for item in policy["active_remediations"]},
        )
        historical = {item["id"]: item for item in policy["historical_remediations"]}
        self.assertEqual("MERGED", historical[rel000.SHARP_REMEDIATION_ID]["status"])
        self.assertEqual(
            "MERGED", historical[rel000.SIGNALR_CRYPTOGRAPHY_REMEDIATION_ID]["status"]
        )
        self.assertEqual(
            "MERGED", historical[rel000.OPENAPI_YAMLREADER_REMEDIATION_ID]["status"]
        )
        self.assertEqual("MERGED", historical[rel000.NEXT_CRITICAL_REMEDIATION_ID]["status"])
        self.assertEqual("MERGED", historical[rel000.NEXT_OG_CRITICAL_REMEDIATION_ID]["status"])
        self.assertEqual(
            "MERGED", historical[rel000.NEXT_SHARP_SOURCEMAP_REMEDIATION_ID]["status"]
        )
        self.assertEqual("MERGED", historical[rel000.VITE_REMEDIATION_ID]["status"])
        self.assertEqual("MERGED", historical[rel000.ZOD_REMEDIATION_ID]["status"])
        self.assertEqual("MERGED", historical[rel000.BRACES_KNOWN_ADVISORY_ID]["status"])
        self.assertEqual("MERGED", historical[rel000.DOTNET_WEB_REMEDIATION_ID]["status"])
        self.assertEqual("MERGED", historical[rel000.MINIMATCH_FIX_REMEDIATION_ID]["status"])

    def test_web_transitive_mode_requires_exact_branch_and_id(self):
        policy = self.policy()
        authorization = self.authorization()
        self.assertEqual(
            rel000.SECURITY_REMEDIATION,
            rel000.resolve_rel000_mode(
                policy,
                authorization["authorized_source_branch"],
                authorization["id"],
            ),
        )
        self.assert_reason(
            "REMEDIATION_ID_REQUIRED",
            lambda: rel000.resolve_rel000_mode(
                policy, authorization["authorized_source_branch"]
            ),
        )

    def test_validated_target_matches_exact_dependency_authorization(self):
        authorization = self.authorization()
        self.assertEqual(
            "988926c7892af98015be2be9559682f156b2748b",
            authorization["validated_target_sha"],
        )
        root, base, authorization = self.dependency_repo(
            authorization["validated_target_sha"]
        )
        result = rel000.validate_dependency_diff(
            root,
            base,
            rel000.SECURITY_REMEDIATION,
            authorization,
        )
        self.assertEqual(475, result["lock_package_count"])
        self.assertEqual(["nanoid@3.3.18"], [key for key in result["added_lock_package_keys"] if key.startswith("nanoid@")])
        self.assertEqual("2026.0.0", result["nuget_versions"]["SSH.NET"])

    def test_nanoid_source_reconciliation_is_exact(self):
        reconciliation = self.authorization()["nanoid_source_reconciliation"]
        self.assertEqual("<3.3.18", reconciliation["github_advisory_affected_range"])
        self.assertEqual("3.3.18", reconciliation["github_advisory_first_patched_version"])
        self.assertEqual("ONE_HIGH_ADVISORY", reconciliation["pnpm_3_3_17_result"])
        self.assertEqual("AUDIT_ZERO", reconciliation["pnpm_3_3_18_result"])

    def test_exact_dependency_files_and_non_dependency_allowlist(self):
        authorization = self.authorization()
        self.assertEqual(
            {
                "apps/web/pnpm-lock.yaml",
                "apps/web/pnpm-workspace.yaml",
                "Directory.Packages.props",
                "tests/Paqueteria.ContractTests/packages.lock.json",
                "tests/Paqueteria.IntegrationTests/packages.lock.json",
            },
            set(authorization["required_dependency_files"]),
        )
        self.assertEqual(
            {
                ".github/workflows/ci.yml",
                "tests/fixtures/rel-000/security-tracking.json",
                "tools/rel-000/rel000.py",
                "tools/rel-000/security-remediation-policy.json",
                "tools/rel-000/test_rel000.py",
            },
            set(authorization["allowed_non_dependency_files"]),
        )

    def test_package_manifest_change_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        path = root / "apps/web/package.json"
        value = json.loads(path.read_text(encoding="utf-8"))
        value["dependencies"]["nanoid"] = "3.3.18"
        path.write_text(json.dumps(value), encoding="utf-8")
        self.assert_reason(
            "UNAUTHORIZED_DEPENDENCY_FILE_CHANGED",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_nanoid_3_3_17_target_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        workspace = root / "apps/web/pnpm-workspace.yaml"
        workspace.write_text(
            workspace.read_text(encoding="utf-8")
            .replace("nanoid@>=3.0.0 <3.3.18", "nanoid@>=3.0.0 <3.3.17")
            .replace(": 3.3.18", ": 3.3.17"),
            encoding="utf-8",
        )
        lock = root / "apps/web/pnpm-lock.yaml"
        lock.write_text(lock.read_text(encoding="utf-8").replace("nanoid@3.3.18", "nanoid@3.3.17").replace("nanoid: 3.3.18", "nanoid: 3.3.17"), encoding="utf-8")
        self.assert_reason(
            "SECURITY_REMEDIATION_OVERRIDE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_release_age_exclusion_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        workspace = root / "apps/web/pnpm-workspace.yaml"
        workspace.write_text(
            workspace.read_text(encoding="utf-8").replace(
                "overrides:\n",
                "minimumReleaseAgeExclude:\n  - postcss@8.5.23\noverrides:\n",
            ),
            encoding="utf-8",
        )
        self.assert_reason(
            "RELEASE_AGE_EXCLUSION_RETAINED",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_sharp_integrity_drift_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        lock = root / "apps/web/pnpm-lock.yaml"
        lock.write_text(
            lock.read_text(encoding="utf-8").replace(
                "sha512-ej0zVHuZGHCiABXcNxeYhpRnPNPAcvbG8RMdBAhDAxLKkCRVSpK3Iyu7qbqw3JMzoj0REeM6f3tJLtVwl0023Q==",
                "sha512-unauthorized-integrity",
            ),
            encoding="utf-8",
        )
        self.assert_reason(
            "SHARP_LOCK_INTEGRITY_CHANGED",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_unexpected_file_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        path = root / "unexpected.txt"
        path.write_text("outside allowlist", encoding="utf-8")
        self.assert_reason(
            "SECURITY_REMEDIATION_FILE_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_issue_38_and_zero_audit_are_pending_merge(self):
        result = rel000.validate_issue_and_audit(
            *self.security_inputs(),
            rel000.SECURITY_REMEDIATION,
            self.authorization(),
        )
        self.assertEqual("REMEDIATED_PENDING_MERGE", result["dependency_security_status"])
        self.assertEqual("Issue #38", result["known_security_issues"][1]["id"])
        self.assertEqual(4, result["known_security_issues"][1]["tracked_advisories"])
        self.assertEqual("Issue #40", result["known_security_issues"][2]["id"])
        self.assertEqual(1, result["known_security_issues"][2]["tracked_advisories"])

    def test_issue_38_wrong_advisory_set_is_rejected(self):
        self.assert_reason(
            "ADDITIONAL_SECURITY_TRACKING_INVALID",
            lambda: rel000.validate_issue_and_audit(
                *self.security_inputs(tracked_ids=["GHSA-1111-2222-3333"]),
                rel000.SECURITY_REMEDIATION,
                self.authorization(),
            ),
        )

    def test_issue_40_is_required_with_exact_ssh_net_advisory(self):
        inputs = list(self.security_inputs())
        inputs[1].pop("related_issue")
        self.assert_reason(
            "RELATED_SECURITY_TRACKING_INVALID",
            lambda: rel000.validate_issue_and_audit(
                *inputs,
                rel000.SECURITY_REMEDIATION,
                self.authorization(),
            ),
        )

    def test_nuget_lock_drift_outside_exact_graph_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        lock = root / "tests/Paqueteria.ContractTests/packages.lock.json"
        lock.write_text(
            lock.read_text(encoding="utf-8").replace(
                '"resolved": "2.7.0"', '"resolved": "2.6.2"', 1
            ),
            encoding="utf-8",
        )
        self.assert_reason(
            "NUGET_LOCK_VERSION_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_combined_audit_sanitizer_deduplicates_nuget_projects(self):
        web_input = self.root / "web-audit.json"
        nuget_input = self.root / "nuget-audit.json"
        output = self.root / "combined-audit.json"
        web_input.write_text('{"vulnerabilities": {}}', encoding="utf-8")
        package = {
            "id": "SSH.NET",
            "resolvedVersion": "2025.1.0",
            "vulnerabilities": [
                {
                    "severity": "High",
                    "advisoryurl": "https://github.com/advisories/GHSA-q939-rpr3-3284",
                }
            ],
        }
        nuget_input.write_text(
            json.dumps(
                {
                    "version": 1,
                    "projects": [
                        {
                            "frameworks": [
                                {"transitivePackages": [package]},
                                {"transitivePackages": [package]},
                            ]
                        }
                    ],
                }
            ),
            encoding="utf-8",
        )
        rel000.sanitize_audit(web_input, output, True, 0, [nuget_input])
        audit = json.loads(output.read_text(encoding="utf-8"))
        self.assertEqual(1, audit["totals"]["total"])
        self.assertEqual("GHSA-Q939-RPR3-3284", audit["advisories"][0]["advisory_id"])
        self.assertEqual(2, audit["advisories"][0]["dependency_path_count"])

    def test_closed_consolidated_tracking_passes_zero_audit_on_main(self):
        inputs = list(self.security_inputs(issue_state="CLOSED"))
        inputs[2] = self.audit([])
        inputs[3] = self.audit([])
        inputs[4] = {
            "dependency_diff_against_base": "CLEAN",
            "vulnerable_lock_versions": [],
        }
        result = rel000.validate_issue_and_audit(
            *inputs,
            rel000.NORMAL_RELEASE_EVIDENCE,
            None,
        )
        self.assertEqual("PASSED", result["dependency_security_status"])

    def test_issue_38_must_remain_open_until_merge(self):
        self.assert_reason(
            "ADDITIONAL_SECURITY_ISSUE_STATE_INVALID",
            lambda: rel000.validate_issue_and_audit(
                *self.security_inputs(issue_state="CLOSED"),
                rel000.SECURITY_REMEDIATION,
                self.authorization(),
            ),
        )

    def test_nanoid_3_3_17_branch_audit_is_rejected(self):
        nanoid = self.advisory(
            "GHSA-2v37-7h3g-55p8", "nanoid", "high", "3.3.17"
        )
        self.assert_reason(
            "BRANCH_AUDIT_NOT_ZERO",
            lambda: rel000.validate_issue_and_audit(
                *self.security_inputs(branch=self.audit([nanoid])),
                rel000.SECURITY_REMEDIATION,
                self.authorization(),
            ),
        )

    def test_fixture_and_ci_bind_exact_issue_branch_and_remediation(self):
        fixture = json.loads(
            (REPOSITORY_ROOT / "tests/fixtures/rel-000/security-tracking.json").read_text(
                encoding="utf-8"
            )
        )
        workflow = (REPOSITORY_ROOT / ".github/workflows/ci.yml").read_text(
            encoding="utf-8"
        )
        self.assertEqual(38, fixture["issue_number"])
        self.assertNotIn(rel000.NEXT_CRITICAL_REMEDIATION_ID, fixture["remediation_issues"])
        self.assertNotIn(
            rel000.NEXT_OG_CRITICAL_REMEDIATION_ID, fixture["remediation_issues"]
        )
        self.assertNotIn(
            rel000.NEXT_SHARP_SOURCEMAP_REMEDIATION_ID, fixture["remediation_issues"]
        )
        self.assertNotIn(
            rel000.SIGNALR_CRYPTOGRAPHY_REMEDIATION_ID, fixture["remediation_issues"]
        )
        self.assertNotIn(
            rel000.OPENAPI_YAMLREADER_REMEDIATION_ID, fixture["remediation_issues"]
        )
        self.assertNotIn(rel000.BRACES_KNOWN_ADVISORY_ID, fixture["remediation_issues"])
        # No remediation or acceptance binds an Issue any more: SEC-2026-18 merged and was retired
        # (see MinimatchFixRemediationPolicyTests).
        self.assertEqual(CHECKOUT_REMEDIATION_ISSUES, fixture["remediation_issues"])
        self.assertEqual(CHECKOUT_KNOWN_ADVISORY_ISSUES, fixture["known_advisory_issues"])
        self.assertIn("fix/security-2026-08-web-transitives", workflow)
        self.assertIn("SEC-2026-08-SECURITY-BASELINE", workflow)
        self.assertNotIn("github.head_ref == 'fix/security-sharp-035-override'", workflow)
        for name in ("ci.yml", "pr-validation.yml"):
            retired = (REPOSITORY_ROOT / ".github/workflows" / name).read_text(encoding="utf-8")
            with self.subTest(workflow=name):
                self.assertNotIn(
                    "github.head_ref == 'fix/security-2026-10-next-og-critical'", retired
                )
                self.assertNotIn("SEC-2026-10-NEXT-OG-CRITICAL", retired)
                self.assertNotIn(
                    "github.head_ref == 'fix/security-2026-09-next-critical'", retired
                )
                self.assertNotIn("SEC-2026-09-NEXT-CRITICAL", retired)
                self.assertNotIn(
                    "github.head_ref == 'fix/security-2026-11-next-sharp-source-map'", retired
                )
                self.assertNotIn("SEC-2026-11-NEXT-SHARP-SOURCEMAP", retired)
                self.assertNotIn(
                    "github.head_ref == 'fix/security-2026-12-signalr-common'", retired
                )
                self.assertNotIn("SEC-2026-12-SIGNALR-CRYPTOGRAPHY", retired)
                self.assertNotIn(
                    "github.head_ref == 'fix/security-2026-13-openapi-yamlreader'", retired
                )
                self.assertNotIn("SEC-2026-13-OPENAPI-YAMLREADER", retired)
                self.assertNotIn(
                    "github.head_ref == 'fix/security-2026-10-braces-dos-tracked'", retired
                )
                self.assertNotIn("SEC-2026-10-BRACES-DOS-TRACKED", retired)


class NextCriticalRemediationPolicyTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-next-critical-tests-")
        self.root = Path(self.temp.name)
        self.repository_policy_path = (
            REPOSITORY_ROOT / "tools/rel-000/security-remediation-policy.json"
        )
        current_policy = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
        # PR #51 merged, so the authorization is historical; the regression suite replays it
        # as the active authorization it was while the remediation branch was open.
        next_critical = copy.deepcopy(
            next(
                item
                for item in current_policy["historical_remediations"]
                if item["id"] == rel000.NEXT_CRITICAL_REMEDIATION_ID
            )
        )
        next_critical.pop("status", None)
        self.policy_value = copy.deepcopy(current_policy)
        self.policy_value["historical_remediations"] = [
            item
            for item in self.policy_value["historical_remediations"]
            if item["id"] != rel000.NEXT_CRITICAL_REMEDIATION_ID
        ]
        # Its original slot was the last active authorization (it predates the braces one).
        self.policy_value["active_remediations"].append(next_critical)
        self.policy_path = self.root / "active-policy.json"
        self.policy_path.write_text(json.dumps(self.policy_value), encoding="utf-8")

    def tearDown(self) -> None:
        self.temp.cleanup()

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def policy(self):
        return rel000.load_remediation_policy(self.policy_path)

    def authorization(self):
        return copy.deepcopy(
            next(
                item
                for item in self.policy_value["active_remediations"]
                if item["id"] == rel000.NEXT_CRITICAL_REMEDIATION_ID
            )
        )

    def dependency_repo(self):
        authorization = self.authorization()
        root = self.root / "repo"
        files = authorization["required_dependency_files"]
        for relative in files:
            path = root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(
                subprocess.check_output(
                    ["git", "show", f"{authorization['authorized_base_sha']}:{relative}"],
                    cwd=REPOSITORY_ROOT,
                )
            )
        subprocess.run(["git", "init", "-q"], cwd=root, check=True)
        subprocess.run(
            ["git", "config", "user.email", "rel000@example.invalid"], cwd=root, check=True
        )
        subprocess.run(
            ["git", "config", "user.name", "REL-000 Tests"], cwd=root, check=True
        )
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "base"], cwd=root, check=True)
        base = subprocess.check_output(
            ["git", "rev-parse", "HEAD"], cwd=root, text=True
        ).strip()
        # SEC-2026-10 moved the checkout past this graph, so the regression suite
        # replays the exact target that PR #51 validated (validated_target_sha).
        for relative in files:
            (root / relative).write_bytes(
                subprocess.check_output(
                    ["git", "show", f"{authorization['validated_target_sha']}:{relative}"],
                    cwd=REPOSITORY_ROOT,
                )
            )
        return root, base, authorization

    def validate_dependency(self, root, base, authorization=None):
        return rel000.validate_dependency_diff(
            root,
            base,
            rel000.SECURITY_REMEDIATION,
            authorization or self.authorization(),
        )

    @staticmethod
    def advisory(advisory_id: str, package: str, severity: str, version: str):
        return {
            "advisory_id": advisory_id,
            "package": package,
            "installed_versions": [version],
            "severity": severity,
            "affected_range": "authorized-base-range",
            "patched_range": "authorized-target-range",
            "direct_or_transitive": "direct" if package in {"next", "vitest"} else "transitive",
            "dependency_path_count": 1,
            "fix_available": True,
            "fix_compatibility": "compatible_patch_available",
        }

    def base_advisories(self):
        return [
            self.advisory("GHSA-p293-qw3h-jr36", "next", "critical", "16.2.11"),
            self.advisory("GHSA-2xp9-vwfh-vxw4", "next", "critical", "16.2.11"),
            self.advisory("GHSA-c83g-rgw3-j3cx", "browserslist", "high", "4.28.6"),
            self.advisory("GHSA-73wf-gq98-2v4g", "browserslist", "high", "4.28.6"),
            self.advisory("GHSA-rgj7-g3m4-5g8c", "sharp", "high", "0.35.3"),
            self.advisory("GHSA-2883-xcg3-v3hh", "js-yaml", "high", "4.3.1"),
            self.advisory("GHSA-82fw-gwwq-j7x9", "vitest", "moderate", "4.1.10"),
            self.advisory("GHSA-82fw-gwwq-j7x9", "@vitest/mocker", "moderate", "4.1.10"),
            self.advisory(
                "GHSA-w5vr-8v7q-w6rv", "baseline-browser-mapping", "moderate", "2.10.43"
            ),
        ]

    @staticmethod
    def audit(advisories):
        values = copy.deepcopy(advisories)
        totals = {
            key: sum(item["severity"] == key for item in values)
            for key in ("critical", "high", "moderate", "low")
        }
        totals["total"] = len(values)
        return {
            "command_executed": True,
            "command_exit_code": 1 if values else 0,
            "parse_succeeded": True,
            "totals": totals,
            "advisories": values,
        }

    def test_merged_authorization_is_historical_and_not_active(self):
        policy = rel000.load_remediation_policy(self.repository_policy_path)
        historical = {item["id"]: item for item in policy["historical_remediations"]}
        self.assertEqual("MERGED", historical[rel000.NEXT_CRITICAL_REMEDIATION_ID]["status"])
        self.assertEqual(
            "4745b71751189fc63abb95cba1284ad4604b5b7c",
            historical[rel000.NEXT_CRITICAL_REMEDIATION_ID]["validated_target_sha"],
        )
        self.assertNotIn(
            rel000.NEXT_CRITICAL_REMEDIATION_ID,
            {item["id"] for item in policy["active_remediations"]},
        )
        self.assert_reason(
            "REMEDIATION_ID_NOT_ACTIVE",
            lambda: rel000.resolve_rel000_mode(
                policy,
                "fix/security-2026-09-next-critical",
                rel000.NEXT_CRITICAL_REMEDIATION_ID,
            ),
        )
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(policy, "fix/security-2026-09-next-critical"),
        )

    def test_next_critical_mode_requires_exact_branch_id_and_base(self):
        policy = self.policy()
        authorization = self.authorization()
        self.assertEqual(
            rel000.SECURITY_REMEDIATION,
            rel000.resolve_rel000_mode(
                policy, authorization["authorized_source_branch"], authorization["id"]
            ),
        )
        self.assertIsNotNone(
            rel000.validate_mode_authorization(
                rel000.SECURITY_REMEDIATION,
                policy,
                authorization["authorized_source_branch"],
                authorization["authorized_base_sha"],
                authorization["id"],
            )
        )

    def test_wrong_base_sha_is_rejected(self):
        authorization = self.authorization()
        self.assert_reason(
            "SECURITY_REMEDIATION_BASE_MISMATCH",
            lambda: rel000.validate_mode_authorization(
                rel000.SECURITY_REMEDIATION,
                self.policy(),
                authorization["authorized_source_branch"],
                "0" * 40,
                authorization["id"],
            ),
        )

    def test_expected_advisory_ids_and_cve_are_exact(self):
        authorization = self.authorization()
        self.assertEqual(
            set(authorization["expected_base_advisories"]),
            set(authorization["issue_advisories"]["48"]),
        )
        self.assertEqual(
            "CVE-2026-75604", authorization["expected_cves"]["GHSA-p293-qw3h-jr36"]
        )

    def test_vulnerable_and_target_versions_are_exact(self):
        changes = self.authorization()["expected_direct_version_changes"]
        self.assertEqual({"from": "16.2.11", "to": "16.3.3"}, changes["next"])
        self.assertEqual(changes["next"], changes["eslint-config-next"])
        self.assertEqual("16.3.3", self.authorization()["next_first_patched_version"])

    def test_previous_next_version_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        path = root / "apps/web/package.json"
        value = json.loads(path.read_text(encoding="utf-8"))
        value["dependencies"]["next"] = "16.3.2"
        value["devDependencies"]["eslint-config-next"] = "16.3.2"
        path.write_text(json.dumps(value), encoding="utf-8")
        self.assert_reason(
            "SECURITY_REMEDIATION_VERSION_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_prerelease_next_version_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        path = root / "apps/web/package.json"
        value = json.loads(path.read_text(encoding="utf-8"))
        value["dependencies"]["next"] = "16.3.3-rc.0"
        value["devDependencies"]["eslint-config-next"] = "16.3.3-rc.0"
        path.write_text(json.dumps(value), encoding="utf-8")
        self.assert_reason(
            "PRERELEASE_DEPENDENCY_REJECTED",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_file_outside_allowlist_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        (root / "unexpected.txt").write_text("outside allowlist", encoding="utf-8")
        self.assert_reason(
            "SECURITY_REMEDIATION_FILE_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_generated_lockfile_drift_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        path = root / "apps/web/pnpm-lock.yaml"
        path.write_bytes(path.read_bytes() + b"\n")
        self.assert_reason(
            "LOCKFILE_GENERATED_GRAPH_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_unauthorized_package_manifest_drift_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        path = root / "apps/web/package.json"
        value = json.loads(path.read_text(encoding="utf-8"))
        value["dependencies"]["unauthorized"] = "1.0.0"
        path.write_text(json.dumps(value), encoding="utf-8")
        self.assert_reason(
            "UNAUTHORIZED_DEPENDENCY_MANIFEST_CHANGE",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_next_and_eslint_config_alignment_is_required(self):
        root, base, authorization = self.dependency_repo()
        path = root / "apps/web/package.json"
        value = json.loads(path.read_text(encoding="utf-8"))
        value["devDependencies"]["eslint-config-next"] = "16.3.2"
        path.write_text(json.dumps(value), encoding="utf-8")
        self.assert_reason(
            "NEXT_DEPENDENCY_ALIGNMENT_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_exact_generated_dependency_graph_is_accepted(self):
        root, base, authorization = self.dependency_repo()
        result = self.validate_dependency(root, base, authorization)
        self.assertEqual(475, result["lock_package_count"])
        self.assertEqual("0.35.4", result["sharp_override_version"])

    def test_zero_target_audit_has_no_critical_and_is_pending_merge(self):
        authorization = self.authorization()
        issue5 = {
            "number": 5,
            "state": "CLOSED",
            "title": "Sharp historical remediation",
            "url": "https://github.com/example/issues/5",
            "tracked_advisory_ids": [rel000.ISSUE5_ADVISORY],
        }
        tracking = {
            "number": 48,
            "state": "OPEN",
            "title": authorization["tracked_issue_title"],
            "url": "https://github.com/example/issues/48",
            "tracked_advisory_ids": authorization["issue_advisories"]["48"],
        }
        result = rel000.validate_issue_and_audit(
            issue5,
            tracking,
            self.audit(self.base_advisories()),
            self.audit([]),
            {
                "dependency_diff_against_base": "AUTHORIZED_SECURITY_REMEDIATION",
                "vulnerable_lock_versions": [],
            },
            rel000.SECURITY_REMEDIATION,
            authorization,
        )
        self.assertEqual(0, result["branch_totals"]["critical"])
        self.assertEqual("REMEDIATED_PENDING_MERGE", result["dependency_security_status"])


class NextOgCriticalRemediationPolicyTests(unittest.TestCase):
    """SEC-2026-10: Next.js next/og RCE and brace-expansion DoS, mirroring SEC-2026-09."""

    ISSUE = "175"

    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-next-og-critical-tests-")
        self.root = Path(self.temp.name)
        self.repository_policy_path = (
            REPOSITORY_ROOT / "tools/rel-000/security-remediation-policy.json"
        )
        current_policy = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
        # PR #176 merged, so the authorization is historical; the regression suite replays it
        # as the active authorization it was while the remediation branch was open.
        next_og = copy.deepcopy(
            next(
                item
                for item in current_policy["historical_remediations"]
                if item["id"] == rel000.NEXT_OG_CRITICAL_REMEDIATION_ID
            )
        )
        next_og.pop("status", None)
        self.policy_value = copy.deepcopy(current_policy)
        self.policy_value["historical_remediations"] = [
            item
            for item in self.policy_value["historical_remediations"]
            if item["id"] != rel000.NEXT_OG_CRITICAL_REMEDIATION_ID
        ]
        # Its original slot was the last active authorization (it predates the braces one).
        self.policy_value["active_remediations"].append(next_og)
        self.policy_path = self.root / "active-policy.json"
        self.policy_path.write_text(json.dumps(self.policy_value), encoding="utf-8")

    def tearDown(self) -> None:
        self.temp.cleanup()

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def policy(self):
        return rel000.load_remediation_policy(self.policy_path)

    def authorization(self):
        return copy.deepcopy(
            next(
                item
                for item in self.policy_value["active_remediations"]
                if item["id"] == rel000.NEXT_OG_CRITICAL_REMEDIATION_ID
            )
        )

    def dependency_repo(self):
        authorization = self.authorization()
        root = self.root / "repo"
        files = authorization["required_dependency_files"]
        for relative in files:
            path = root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(
                subprocess.check_output(
                    ["git", "show", f"{authorization['authorized_base_sha']}:{relative}"],
                    cwd=REPOSITORY_ROOT,
                )
            )
        subprocess.run(["git", "init", "-q"], cwd=root, check=True)
        subprocess.run(
            ["git", "config", "user.email", "rel000@example.invalid"], cwd=root, check=True
        )
        subprocess.run(
            ["git", "config", "user.name", "REL-000 Tests"], cwd=root, check=True
        )
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "base"], cwd=root, check=True)
        base = subprocess.check_output(
            ["git", "rev-parse", "HEAD"], cwd=root, text=True
        ).strip()
        # Later remediations may move the checkout past this graph, so the regression
        # suite replays the exact target that PR #176 validated (validated_target_sha).
        for relative in files:
            (root / relative).write_bytes(
                subprocess.check_output(
                    ["git", "show", f"{authorization['validated_target_sha']}:{relative}"],
                    cwd=REPOSITORY_ROOT,
                )
            )
        return root, base, authorization

    def validate_dependency(self, root, base, authorization=None):
        return rel000.validate_dependency_diff(
            root,
            base,
            rel000.SECURITY_REMEDIATION,
            authorization or self.authorization(),
        )

    @staticmethod
    def rewrite(path: Path, old: str, new: str) -> None:
        text = path.read_text(encoding="utf-8")
        assert old in text, old
        path.write_text(text.replace(old, new, 1), encoding="utf-8")

    def policy_with(self, mutate) -> Path:
        value = copy.deepcopy(self.policy_value)
        for item in value["active_remediations"]:
            if item["id"] == rel000.NEXT_OG_CRITICAL_REMEDIATION_ID:
                mutate(item)
        path = self.root / "policy.json"
        path.write_text(json.dumps(value), encoding="utf-8")
        return path

    @staticmethod
    def advisory(advisory_id: str, package: str, severity: str, versions: list[str]):
        return {
            "advisory_id": advisory_id,
            "package": package,
            "installed_versions": versions,
            "severity": severity,
            "affected_range": "authorized-base-range",
            "patched_range": "authorized-target-range",
            "direct_or_transitive": "direct" if package == "next" else "transitive",
            "dependency_path_count": 1,
            "fix_available": True,
            "fix_compatibility": "compatible_patch_available",
        }

    def base_advisories(self):
        brace = ["1.1.18", "5.0.9"]
        return [
            self.advisory("GHSA-vcvr-r3jv-pc5j", "next", "critical", ["16.3.3"]),
            self.advisory("GHSA-qhr7-859c-m2p7", "brace-expansion", "high", brace),
            self.advisory("GHSA-6j4f-fj2g-mc7p", "brace-expansion", "high", brace),
            self.advisory("GHSA-q2hr-2g5m-vwhr", "brace-expansion", "moderate", brace),
        ]

    @staticmethod
    def audit(advisories):
        values = copy.deepcopy(advisories)
        totals = {
            key: sum(item["severity"] == key for item in values)
            for key in ("critical", "high", "moderate", "low")
        }
        totals["total"] = len(values)
        return {
            "command_executed": True,
            "command_exit_code": 1 if values else 0,
            "parse_succeeded": True,
            "totals": totals,
            "advisories": values,
        }

    def security_inputs(self, tracking_state="OPEN", base=None, branch=None):
        authorization = self.authorization()
        issue5 = {
            "number": 5,
            "state": "CLOSED",
            "title": "Sharp historical remediation",
            "url": "https://github.com/example/issues/5",
            "tracked_advisory_ids": [rel000.ISSUE5_ADVISORY],
        }
        tracking = {
            "number": 175,
            "state": tracking_state,
            "title": authorization["tracked_issue_title"],
            "url": "https://github.com/example/issues/175",
            "tracked_advisory_ids": authorization["issue_advisories"][self.ISSUE],
            # CI always attaches the SEC-2026-08 related issue; SEC-2026-10 ignores it.
            "related_issue": {
                "number": 40,
                "state": "CLOSED",
                "title": "SEC-2026-08: remediate transitive SSH.NET advisory",
                "url": "https://github.com/example/issues/40",
                "tracked_advisory_ids": ["GHSA-q939-rpr3-3284"],
            },
        }
        return (
            issue5,
            tracking,
            base if base is not None else self.audit(self.base_advisories()),
            branch if branch is not None else self.audit([]),
            {
                "dependency_diff_against_base": "AUTHORIZED_SECURITY_REMEDIATION",
                "vulnerable_lock_versions": [],
            },
        )

    def test_merged_authorization_is_historical_and_not_active(self):
        policy = rel000.load_remediation_policy(self.repository_policy_path)
        historical = {item["id"]: item for item in policy["historical_remediations"]}
        self.assertEqual("MERGED", historical[rel000.NEXT_OG_CRITICAL_REMEDIATION_ID]["status"])
        self.assertEqual(
            "1ade580ac762cd0d1acdb4cc4d593c2cf5757c10",
            historical[rel000.NEXT_OG_CRITICAL_REMEDIATION_ID]["validated_target_sha"],
        )
        self.assertNotIn(
            rel000.NEXT_OG_CRITICAL_REMEDIATION_ID,
            {item["id"] for item in policy["active_remediations"]},
        )
        self.assert_reason(
            "REMEDIATION_ID_NOT_ACTIVE",
            lambda: rel000.resolve_rel000_mode(
                policy,
                "fix/security-2026-10-next-og-critical",
                rel000.NEXT_OG_CRITICAL_REMEDIATION_ID,
            ),
        )
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(policy, "fix/security-2026-10-next-og-critical"),
        )

    def test_policy_loads_and_mode_requires_exact_branch_id_and_base(self):
        policy = self.policy()
        authorization = self.authorization()
        self.assertEqual("fix/security-2026-10-next-og-critical", authorization["authorized_source_branch"])
        self.assertEqual(
            rel000.SECURITY_REMEDIATION,
            rel000.resolve_rel000_mode(
                policy, authorization["authorized_source_branch"], authorization["id"]
            ),
        )
        self.assertIsNotNone(
            rel000.validate_mode_authorization(
                rel000.SECURITY_REMEDIATION,
                policy,
                authorization["authorized_source_branch"],
                authorization["authorized_base_sha"],
                authorization["id"],
            )
        )
        self.assert_reason(
            "REMEDIATION_ID_REQUIRED",
            lambda: rel000.resolve_rel000_mode(policy, authorization["authorized_source_branch"]),
        )
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(policy, "feature/other", authorization["id"]),
        )

    def test_wrong_base_sha_is_rejected(self):
        authorization = self.authorization()
        self.assert_reason(
            "SECURITY_REMEDIATION_BASE_MISMATCH",
            lambda: rel000.validate_mode_authorization(
                rel000.SECURITY_REMEDIATION,
                self.policy(),
                authorization["authorized_source_branch"],
                "0" * 40,
                authorization["id"],
            ),
        )

    def test_authorization_is_exact_and_tampering_is_rejected(self):
        authorization = self.authorization()
        self.assertEqual(
            authorization["expected_base_advisories"],
            authorization["issue_advisories"][self.ISSUE],
        )
        self.assertEqual(
            {"from": "16.3.3", "to": "16.3.6"},
            authorization["expected_direct_version_changes"]["next"],
        )
        self.assertEqual("16.3.6", authorization["next_first_patched_version"])
        self.assertEqual("0.35.4", authorization["allowed_overrides"]["next@16.3.6>sharp"])
        mutations = [
            lambda item: item.update(tracked_issue=48),
            lambda item: item["expected_base_advisories"].pop(),
            lambda item: item["expected_branch_totals"].update(high=1, total=1),
            lambda item: item["allowed_direct_packages"].append("vitest"),
            lambda item: item["allowed_non_dependency_files"].append("apps/web/next.config.ts"),
            lambda item: item["expected_direct_version_changes"]["next"].update(to="16.3.7"),
            lambda item: item["allowed_overrides"].update({"brace-expansion@<1.1.21": "1.1.20"}),
            lambda item: item["expected_lock_version_replacements"].update(
                {"react": {"from": ["19.2.7"], "to": ["19.2.8"]}}
            ),
            lambda item: item["allowed_lock_metadata_additions"].append(
                {"package": "next@16.3.6", "line": "    deprecated: anything"}
            ),
            lambda item: item.update(related_tracked_issue=40),
            lambda item: item.update(manual_lockfile_edits_allowed=True),
        ]
        for mutate in mutations:
            path = self.policy_with(mutate)
            self.assert_reason(
                "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
            )

    def test_exact_generated_dependency_graph_is_accepted(self):
        root, base, authorization = self.dependency_repo()
        result = self.validate_dependency(root, base, authorization)
        self.assertEqual("AUTHORIZED_SECURITY_REMEDIATION", result["dependency_diff_against_base"])
        self.assertEqual(475, result["lock_package_count"])
        self.assertEqual(authorization["expected_lockfile_sha256"], result["lockfile_sha256"])
        self.assertEqual("next@16.3.6>sharp", result["sharp_override_selector"])
        self.assertEqual("0.35.4", result["sharp_override_version"])

    def test_previous_next_version_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        path = root / "apps/web/package.json"
        value = json.loads(path.read_text(encoding="utf-8"))
        value["dependencies"]["next"] = "16.3.5"
        value["devDependencies"]["eslint-config-next"] = "16.3.5"
        path.write_text(json.dumps(value), encoding="utf-8")
        self.assert_reason(
            "SECURITY_REMEDIATION_VERSION_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_prerelease_next_version_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        path = root / "apps/web/package.json"
        value = json.loads(path.read_text(encoding="utf-8"))
        value["dependencies"]["next"] = "16.3.6-canary.0"
        value["devDependencies"]["eslint-config-next"] = "16.3.6-canary.0"
        path.write_text(json.dumps(value), encoding="utf-8")
        self.assert_reason(
            "PRERELEASE_DEPENDENCY_REJECTED",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_next_and_eslint_config_alignment_is_required(self):
        root, base, authorization = self.dependency_repo()
        path = root / "apps/web/package.json"
        value = json.loads(path.read_text(encoding="utf-8"))
        value["devDependencies"]["eslint-config-next"] = "16.3.3"
        path.write_text(json.dumps(value), encoding="utf-8")
        self.assert_reason(
            "NEXT_DEPENDENCY_ALIGNMENT_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_unauthorized_package_manifest_drift_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        path = root / "apps/web/package.json"
        value = json.loads(path.read_text(encoding="utf-8"))
        value["devDependencies"]["vitest"] = "4.1.12"
        path.write_text(json.dumps(value), encoding="utf-8")
        self.assert_reason(
            "UNAUTHORIZED_DEPENDENCY_MANIFEST_CHANGE",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_file_outside_allowlist_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        (root / "apps/web/next.config.ts").write_text("export default {};\n", encoding="utf-8")
        self.assert_reason(
            "SECURITY_REMEDIATION_FILE_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_override_drift_is_rejected(self):
        for old, new in (
            ('"brace-expansion@<1.1.21": 1.1.21', '"brace-expansion@<1.1.20": 1.1.20'),
            ('"next@16.3.6>sharp": 0.35.4', '"next@16.3.3>sharp": 0.35.4'),
            ("  postcss: 8.5.23\n", "  postcss: 8.5.23\n  \"react@<19.2.8\": 19.2.8\n"),
        ):
            with self.subTest(old=old):
                root, base, authorization = self.dependency_repo()
                self.rewrite(root / "apps/web/pnpm-workspace.yaml", old, new)
                self.assert_reason(
                    "SECURITY_REMEDIATION_OVERRIDE_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )
                shutil.rmtree(root)

    def test_lock_change_outside_the_authorized_graph_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        # Any package outside next/@next/*/eslint-config-next/brace-expansion is pinned.
        self.rewrite(
            root / "apps/web/pnpm-lock.yaml", "\n  react@19.2.7:\n", "\n  react@19.2.8:\n"
        )
        failure = self.assert_reason(
            "LOCKFILE_GRAPH_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )
        self.assertEqual("react@19.2.8", failure.details["package"])

    def test_integrity_change_of_an_unmoved_package_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        path = root / "apps/web/pnpm-lock.yaml"
        text = path.read_text(encoding="utf-8")
        marker = "\n  react@19.2.7:\n    resolution: {integrity: sha512-"
        start = text.index(marker) + len(marker)
        path.write_text(
            text[:start] + ("B" if text[start] != "B" else "C") + text[start + 1 :],
            encoding="utf-8",
        )
        self.assert_reason(
            "LOCKFILE_GRAPH_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_deprecation_metadata_is_admitted_only_on_eslint(self):
        root, base, authorization = self.dependency_repo()
        line = rel000.NEXT_OG_ESLINT_DEPRECATION
        path = root / "apps/web/pnpm-lock.yaml"
        self.assertEqual(1, path.read_text(encoding="utf-8").count(line))
        # Moving the notice to another package is outside the admitted metadata.
        self.rewrite(path, line + "\n", "")
        self.rewrite(
            path,
            "\n  react@19.2.7:\n    resolution:",
            "\n  react@19.2.7:\n" + line + "\n    resolution:",
        )
        self.assert_reason(
            "LOCKFILE_GRAPH_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_generated_lockfile_drift_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        path = root / "apps/web/pnpm-lock.yaml"
        path.write_bytes(path.read_bytes() + b"\n")
        self.assert_reason(
            "LOCKFILE_GRAPH_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )
        authorization["expected_lockfile_sha256"] = "0" * 64
        root2 = self.root / "second"
        shutil.copytree(root, root2)
        (root2 / "apps/web/pnpm-lock.yaml").write_bytes(
            subprocess.check_output(
                [
                    "git",
                    "show",
                    f"{authorization['validated_target_sha']}:apps/web/pnpm-lock.yaml",
                ],
                cwd=REPOSITORY_ROOT,
            )
        )
        self.assert_reason(
            "LOCKFILE_GENERATED_GRAPH_INVALID",
            lambda: self.validate_dependency(root2, base, authorization),
        )

    def test_vulnerable_brace_expansion_cannot_be_retained(self):
        root, base, authorization = self.dependency_repo()
        path = root / "apps/web/pnpm-workspace.yaml"
        self.rewrite(path, '"brace-expansion@>=4.0.0 <5.0.12": 5.0.12', '"brace-expansion@>=4.0.0 <5.0.9": 5.0.9')
        self.assert_reason(
            "SECURITY_REMEDIATION_OVERRIDE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_zero_target_audit_has_no_critical_and_is_pending_merge(self):
        result = rel000.validate_issue_and_audit(
            *self.security_inputs(),
            rel000.SECURITY_REMEDIATION,
            self.authorization(),
        )
        self.assertEqual(0, result["branch_totals"]["critical"])
        self.assertEqual("REMEDIATED_PENDING_MERGE", result["dependency_security_status"])
        self.assertIsNone(result["related_security_issue"])

    def test_retained_critical_is_rejected(self):
        self.assert_reason(
            "AUDIT_CRITICAL_PRESENT",
            lambda: rel000.validate_issue_and_audit(
                *self.security_inputs(branch=self.audit(self.base_advisories()[:1])),
                rel000.SECURITY_REMEDIATION,
                self.authorization(),
            ),
        )

    def test_retained_brace_expansion_advisory_is_rejected(self):
        self.assert_reason(
            "BRANCH_AUDIT_NOT_ZERO",
            lambda: rel000.validate_issue_and_audit(
                *self.security_inputs(branch=self.audit(self.base_advisories()[3:])),
                rel000.SECURITY_REMEDIATION,
                self.authorization(),
            ),
        )

    def test_base_audit_must_match_the_authorized_baseline(self):
        self.assert_reason(
            "BASE_AUDIT_UNEXPECTED",
            lambda: rel000.validate_issue_and_audit(
                *self.security_inputs(base=self.audit(self.base_advisories()[1:])),
                rel000.SECURITY_REMEDIATION,
                self.authorization(),
            ),
        )

    def test_tracking_issue_must_be_open_and_exact(self):
        self.assert_reason(
            "ADDITIONAL_SECURITY_ISSUE_STATE_INVALID",
            lambda: rel000.validate_issue_and_audit(
                *self.security_inputs(tracking_state="CLOSED"),
                rel000.SECURITY_REMEDIATION,
                self.authorization(),
            ),
        )
        issue5, tracking, base, branch, diff = self.security_inputs()
        tracking["tracked_advisory_ids"] = tracking["tracked_advisory_ids"][:3]
        self.assert_reason(
            "ADDITIONAL_SECURITY_TRACKING_INVALID",
            lambda: rel000.validate_issue_and_audit(
                issue5, tracking, base, branch, diff,
                rel000.SECURITY_REMEDIATION,
                self.authorization(),
            ),
        )


class BracesKnownAdvisoryTests(unittest.TestCase):
    """SEC-2026-10: braces GHSA-vfj7-8cjw-p6xm accepted as a tracked known advisory, now retired.

    No braces release patched the advisory, so the owner accepted it ("Registrarlo
    como aviso conocido") only on its exact package, severity, dev-only lock path,
    pinned lock graph and open Issue #180. Everything else fails closed.

    GitHub withdrew the advisory on 2026-10-23T12:53:02Z, and the owner retired the acceptance
    (decision SEC-2026-10-BRACES-RETIREMENT-2026-10-29): it is historical with status MERGED
    (PR #181, which accepted it, merged), tracked_pull_request 181 and validated_target_sha
    b66d83c4, and every recorded value stays as it was. The suite replays #181 as the active
    authorization it was, reading braces as b66d83c4's policy declared it (the 16.3.6 graph),
    as the SEC-2026-11 and SEC-2026-14 replays do. Reported again, braces now fails closed.
    """

    ADVISORY = "GHSA-vfj7-8cjw-p6xm"
    # Sanitized pnpm 11.15.1 base audit of the development base (REL000_BASE_MAIN_SHA
    # 84420a1), byte-for-byte the shape the REL-000 job produced for that run.
    REAL_DEVELOPMENT_BASE_AUDIT = {
        "format_version": "paquetenvia-rel000-audit-v1",
        "command_executed": True,
        "command_exit_code": 1,
        "parse_succeeded": True,
        "totals": {"critical": 0, "high": 1, "moderate": 0, "low": 0, "total": 1},
        "affected_packages": ["braces"],
        "advisories": [
            {
                "advisory_id": "GHSA-vfj7-8cjw-p6xm",
                "package": "braces",
                "installed_versions": ["3.0.3"],
                "severity": "high",
                "affected_range": "<=3.0.3",
                "patched_range": ">=3.0.4",
                "direct_or_transitive": "transitive",
                "dependency_path_count": 1,
                "fix_available": True,
                "fix_compatibility": "requires_compatibility_assessment",
            }
        ],
    }
    # Raw `pnpm audit --json` advisory for the same run (findings carry the dev path).
    REAL_RAW_AUDIT = {
        "actions": [],
        "advisories": {
            "1240992": {
                "findings": [
                    {
                        "version": "3.0.3",
                        "paths": [
                            ".>eslint-config-next>@next/eslint-plugin-next>fast-glob>micromatch>braces"
                        ],
                        "dev": True,
                        "optional": False,
                        "bundled": False,
                    }
                ],
                "id": 1240992,
                "title": "braces vulnerable to stack-exhaustion denial of service through deeply nested patterns",
                "module_name": "braces",
                "vulnerable_versions": "<=3.0.3",
                "patched_versions": ">=3.0.4",
                "severity": "high",
                "cwe": "CWE-674",
                "github_advisory_id": "GHSA-vfj7-8cjw-p6xm",
                "url": "https://github.com/advisories/GHSA-vfj7-8cjw-p6xm",
            }
        },
        "muted": [],
        "metadata": {
            "vulnerabilities": {"info": 0, "low": 0, "moderate": 0, "high": 1, "critical": 0},
            "dependencies": 75,
            "devDependencies": 363,
            "optionalDependencies": 94,
            "totalDependencies": 475,
        },
    }

    # The head of PR #181, whose 15 checks passed (REL-000 among them), and its merge commit
    # on main; both have the same tree.
    VALIDATED_TARGET = "b66d83c43ceee6498268a16bcd3a98fab45b67c9"
    MERGE_COMMIT = "1799568325dea3844a204b45a728044686ca1dd0"

    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-braces-known-tests-")
        self.root = Path(self.temp.name)
        self.repository_policy_path = REPOSITORY_ROOT / rel000.REMEDIATION_POLICY_PATH
        # The acceptance is retired; the regression suite replays it as the active
        # authorization it was while PR #181 was open.
        self.policy_value = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
        reactivate_retired_braces(self.policy_value)
        self.policy_path = self.root / "active-policy.json"
        self.policy_path.write_text(json.dumps(self.policy_value), encoding="utf-8")

    def tearDown(self) -> None:
        self.temp.cleanup()

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def policy(self):
        return rel000.load_remediation_policy(self.policy_path)

    def retired(self) -> dict[str, Any]:
        """The historical entry exactly as the committed policy records it."""

        policy = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
        return copy.deepcopy(
            next(
                item
                for item in policy["historical_remediations"]
                if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
            )
        )

    def target_file(self, relative: str) -> bytes:
        """The file exactly as PR #181 validated it (validated_target_sha), not the checkout."""

        return subprocess.check_output(
            ["git", "show", f"{self.retired()['validated_target_sha']}:{relative}"],
            cwd=REPOSITORY_ROOT,
        )

    def target_braces_advisory(self) -> dict[str, Any]:
        """The accepted known advisory exactly as the validated target declared it.

        SEC-2026-11, SEC-2026-14 and SEC-2026-15 later rebound its path and hash, so the replay
        reads braces on the graph PR #181 validated, as the SEC-2026-11 replay does.
        """

        target_policy = json.loads(self.target_file(rel000.REMEDIATION_POLICY_PATH))
        return copy.deepcopy(
            next(
                entry["accepted_known_advisory"]
                for entry in target_policy["active_remediations"]
                if entry["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
            )
        )

    def replay_policy(self):
        """The loaded policy with braces bound as it was when PR #181 was validated."""

        policy = self.policy()
        for item in policy["active_remediations"]:
            if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID:
                item["accepted_known_advisory"] = self.target_braces_advisory()
        return policy

    def authorization(self):
        """The authorization as PR #181 validated it: the recorded entry, bound as it was."""

        authorization = copy.deepcopy(
            next(
                item
                for item in self.policy_value["active_remediations"]
                if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
            )
        )
        authorization["accepted_known_advisory"] = self.target_braces_advisory()
        return authorization

    def policy_with(self, mutate) -> Path:
        value = copy.deepcopy(self.policy_value)
        mutate(value)
        path = self.root / "policy.json"
        path.write_text(json.dumps(value), encoding="utf-8")
        return path

    def base_lock(self) -> bytes:
        """The graph the advisory was accepted on: the validated target's lockfile, by hash.

        The acceptance changed no dependency file, so it is also the authorized base's.
        """
        accepted = self.authorization()["accepted_known_advisory"]
        lock = self.target_file(accepted["lockfile"])
        self.assertEqual(accepted["expected_lockfile_sha256"], hashlib.sha256(lock).hexdigest())
        return lock

    def repo(self, base_lock: bytes | None = None, branch_lock: bytes | None = None):
        authorization = self.authorization()
        root = Path(tempfile.mkdtemp(prefix="repo-", dir=self.root))
        files = ["apps/web/pnpm-lock.yaml", *authorization["allowed_non_dependency_files"]]
        for relative in files:
            path = root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(
                (base_lock if base_lock is not None else self.base_lock())
                if relative == "apps/web/pnpm-lock.yaml"
                else subprocess.check_output(
                    ["git", "show", f"{authorization['authorized_base_sha']}:{relative}"],
                    cwd=REPOSITORY_ROOT,
                )
            )
        subprocess.run(["git", "init", "-q"], cwd=root, check=True)
        subprocess.run(
            ["git", "config", "user.email", "rel000@example.invalid"], cwd=root, check=True
        )
        subprocess.run(["git", "config", "user.name", "REL-000 Tests"], cwd=root, check=True)
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "base"], cwd=root, check=True)
        base = subprocess.check_output(
            ["git", "rev-parse", "HEAD"], cwd=root, text=True
        ).strip()
        for relative in authorization["allowed_non_dependency_files"]:
            (root / relative).write_bytes(self.target_file(relative))
        if branch_lock is not None:
            (root / "apps/web/pnpm-lock.yaml").write_bytes(branch_lock)
        return root, base

    def known_issue(self, **changes):
        authorization = self.authorization()
        issue = {
            "number": 180,
            "state": "OPEN",
            "title": authorization["tracked_issue_title"],
            "url": "https://github.com/example/issues/180",
            "tracked_advisory_ids": [self.ADVISORY.upper()],
        }
        issue.update(changes)
        return issue

    def normal_tracking(self, known_issues=None):
        """The development PR tracking input: closed #38/#40 plus the known Issue."""

        web = next(
            item
            for item in self.policy_value["active_remediations"]
            if item["id"] == rel000.WEB_TRANSITIVE_REMEDIATION_ID
        )
        return {
            "number": 38,
            "state": "CLOSED",
            "title": web["tracked_issue_title"],
            "url": "https://github.com/example/issues/38",
            "tracked_advisory_ids": web["issue_advisories"]["38"],
            "related_issue": {
                "number": 40,
                "state": "CLOSED",
                "title": web["related_tracked_issue_title"],
                "url": "https://github.com/example/issues/40",
                "tracked_advisory_ids": web["issue_advisories"]["40"],
            },
            "known_advisory_issues": [self.known_issue()] if known_issues is None else known_issues,
        }

    def remediation_tracking(self, **changes):
        tracking = self.known_issue(**changes)
        tracking["related_issue"] = self.normal_tracking()["related_issue"]
        tracking["known_advisory_issues"] = [self.known_issue(**changes)]
        return tracking

    @staticmethod
    def issue5():
        return {
            "number": 5,
            "state": "CLOSED",
            "title": "Sharp historical remediation",
            "url": "https://github.com/example/issues/5",
            "tracked_advisory_ids": [rel000.ISSUE5_ADVISORY],
        }

    def real_audit(self, mutate=None):
        audit = copy.deepcopy(self.REAL_DEVELOPMENT_BASE_AUDIT)
        if mutate is not None:
            mutate(audit["advisories"][0])
        return audit

    @staticmethod
    def with_advisory(audit, advisory):
        audit = copy.deepcopy(audit)
        audit["advisories"].append(advisory)
        audit["totals"][advisory["severity"]] += 1
        audit["totals"]["total"] += 1
        return audit

    def accepted(self, root, base, tracking, base_audit=None, branch_audit=None):
        return rel000.resolve_accepted_known_advisories(
            root,
            base,
            self.replay_policy(),
            tracking,
            base_audit if base_audit is not None else self.real_audit(),
            branch_audit if branch_audit is not None else self.real_audit(),
        )

    def normal(self, base_audit=None, branch_audit=None, tracking=None, accepted=None):
        root, base = self.repo()
        tracking = tracking if tracking is not None else self.normal_tracking()
        base_audit = base_audit if base_audit is not None else self.real_audit()
        branch_audit = branch_audit if branch_audit is not None else self.real_audit()
        if accepted is None:
            accepted = self.accepted(root, base, tracking, base_audit, branch_audit)
        return rel000.validate_issue_and_audit(
            self.issue5(),
            tracking,
            base_audit,
            branch_audit,
            {"dependency_diff_against_base": "CLEAN", "vulnerable_lock_versions": []},
            rel000.NORMAL_RELEASE_EVIDENCE,
            None,
            accepted,
        )

    @staticmethod
    def empty_audit():
        return {
            "format_version": "paquetenvia-rel000-audit-v1",
            "command_executed": True,
            "command_exit_code": 0,
            "parse_succeeded": True,
            "totals": {"critical": 0, "high": 0, "moderate": 0, "low": 0, "total": 0},
            "affected_packages": [],
            "advisories": [],
        }

    def test_acceptance_is_historical_with_its_recorded_values(self):
        policy = rel000.load_remediation_policy(self.repository_policy_path)
        # Retired at the end of the list, right after the last retired remediation of that day.
        historical = [item["id"] for item in policy["historical_remediations"]]
        self.assertEqual(
            historical.index(rel000.OPENAPI_YAMLREADER_REMEDIATION_ID) + 1,
            historical.index(rel000.BRACES_KNOWN_ADVISORY_ID),
        )
        retired = policy["historical_remediations"][historical.index(rel000.BRACES_KNOWN_ADVISORY_ID)]
        # MERGED records that PR #181, which accepted the advisory, merged; the acceptance was
        # retired because GitHub withdrew the advisory, not because a remediation merged.
        self.assertEqual("MERGED", retired["status"])
        self.assertEqual(181, retired["tracked_pull_request"])
        self.assertEqual(self.VALIDATED_TARGET, retired["validated_target_sha"])
        self.assertEqual(
            retired["validated_target_sha"],
            subprocess.check_output(
                ["git", "rev-parse", f"{self.MERGE_COMMIT}^2"], cwd=REPOSITORY_ROOT, text=True
            ).strip(),
        )
        self.assertEqual(
            *(
                subprocess.check_output(
                    ["git", "rev-parse", f"{commit}^{{tree}}"], cwd=REPOSITORY_ROOT, text=True
                ).strip()
                for commit in (retired["validated_target_sha"], self.MERGE_COMMIT)
            )
        )
        # The retirement fields sit where the earlier retirements put them.
        self.assertEqual(
            [
                "id",
                "mode",
                "status",
                "authorized_base_sha",
                "authorized_source_branch",
                "validated_target_sha",
                "tracked_pull_request",
                "tracked_issue",
            ],
            list(retired)[:8],
        )
        # The minimatch acceptances were separate; SEC-2026-18 retired them too and is retired
        # itself, so only SEC-2026-08 stays active.
        self.assertEqual(
            [rel000.WEB_TRANSITIVE_REMEDIATION_ID, *SEC_2026_18_ACTIVE_IDS],
            [item["id"] for item in policy["active_remediations"]],
        )
        self.assert_reason(
            "REMEDIATION_ID_NOT_ACTIVE",
            lambda: rel000.resolve_rel000_mode(
                policy, "fix/security-2026-10-braces-dos-tracked", rel000.BRACES_KNOWN_ADVISORY_ID
            ),
        )
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(policy, "fix/security-2026-10-braces-dos-tracked"),
        )
        # Every recorded value stays: without the retirement fields, the entry is exactly the
        # authorization the exact braces check accepts (the replay loads it), on the graph
        # SEC-2026-15 bound it to, with its original exit condition.
        reactivated = next(
            item
            for item in self.policy()["active_remediations"]
            if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
        )
        self.assertEqual(
            {key: value for key, value in retired.items() if key not in RETIREMENT_FIELDS},
            reactivated,
        )
        self.assertEqual(
            {
                **rel000.BRACES_KNOWN_ADVISORY,
                "expected_lockfile_sha256": (
                    "f944eecd2b6dd09f39fbe06677be038e6e38bdbcaca901da330353f02f0b5aa4"
                ),
                "exit_condition": self.target_braces_advisory()["exit_condition"],
            },
            retired["accepted_known_advisory"],
        )
        # Apart from the path and hash that SEC-2026-11, -14 and -15 rebound, it is the entry
        # PR #181 validated.
        target_policy = json.loads(self.target_file(rel000.REMEDIATION_POLICY_PATH))
        self.assertEqual(
            next(
                entry
                for entry in target_policy["active_remediations"]
                if entry["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
            ),
            self.authorization(),
        )

    def test_braces_reported_again_fails_closed_as_an_untracked_advisory(self):
        """Retired, the acceptance never accepts braces again: REL-000 fails closed."""

        policy = rel000.load_remediation_policy(self.repository_policy_path)
        # A real report still passes the capture step (sanitize-audit fails only on a failed
        # audit, #309), so the advisory reaches the evaluation.
        (self.root / "raw.json").write_text(json.dumps(self.REAL_RAW_AUDIT), encoding="utf-8")
        rel000.sanitize_audit(self.root / "raw.json", self.root / "sanitized.json", True, 1)
        audit = json.loads((self.root / "sanitized.json").read_text(encoding="utf-8"))
        self.assertEqual(self.REAL_DEVELOPMENT_BASE_AUDIT, audit)
        clean = {"dependency_diff_against_base": "CLEAN", "vulnerable_lock_versions": []}
        # Nothing accepts it, not even with Issue #180 open and consulted.
        for issues in ([self.known_issue()], []):
            with self.subTest(known_issues=len(issues)):
                tracking = self.normal_tracking(issues)
                accepted = rel000.resolve_accepted_known_advisories(
                    REPOSITORY_ROOT, "HEAD", policy, tracking, audit, audit
                )
                self.assertEqual([], accepted)
                failure = self.assert_reason(
                    "UNTRACKED_DEPENDENCY_ADVISORY",
                    lambda: rel000.validate_issue_and_audit(
                        self.issue5(),
                        tracking,
                        audit,
                        audit,
                        clean,
                        rel000.NORMAL_RELEASE_EVIDENCE,
                        None,
                        accepted,
                    ),
                )
                self.assertEqual([self.ADVISORY.lower()], failure.details["advisories"])
        # Reported in the branch alone, it is a new advisory.
        self.assert_reason(
            "NEW_DEPENDENCY_ADVISORY",
            lambda: rel000.validate_issue_and_audit(
                self.issue5(),
                self.normal_tracking([]),
                self.empty_audit(),
                audit,
                clean,
                rel000.NORMAL_RELEASE_EVIDENCE,
                None,
                [],
            ),
        )

    def test_normal_mode_on_the_current_lockfile_is_clean(self):
        """After the retirement a change that leaves the web dependencies alone stays clean."""

        policy = rel000.load_remediation_policy(self.repository_policy_path)
        root = Path(tempfile.mkdtemp(prefix="repo-", dir=self.root))
        for relative in (
            "apps/web/package.json",
            "apps/web/pnpm-lock.yaml",
            "apps/web/pnpm-workspace.yaml",
        ):
            path = root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes((REPOSITORY_ROOT / relative).read_bytes())
        subprocess.run(["git", "init", "-q"], cwd=root, check=True)
        subprocess.run(
            ["git", "config", "user.email", "rel000@example.invalid"], cwd=root, check=True
        )
        subprocess.run(["git", "config", "user.name", "REL-000 Tests"], cwd=root, check=True)
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "base"], cwd=root, check=True)
        base = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        (root / "README.md").write_text("unrelated\n", encoding="utf-8")
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE, rel000.resolve_rel000_mode(policy, "development")
        )
        diff = rel000.validate_dependency_diff(root, base, rel000.NORMAL_RELEASE_EVIDENCE, None, [])
        self.assertEqual("CLEAN", diff["dependency_diff_against_base"])
        # npm no longer reports the withdrawn advisory, and the fixture consults no Issue.
        tracking = self.normal_tracking([])
        accepted = rel000.resolve_accepted_known_advisories(
            root, base, policy, tracking, self.empty_audit(), self.empty_audit()
        )
        self.assertEqual([], accepted)
        result = rel000.validate_issue_and_audit(
            self.issue5(),
            tracking,
            self.empty_audit(),
            self.empty_audit(),
            diff,
            rel000.NORMAL_RELEASE_EVIDENCE,
            None,
            accepted,
        )
        self.assertEqual("PASSED", result["dependency_security_status"])
        self.assertEqual([], result["accepted_known_advisories"])
        self.assertEqual(
            ["Issue #5", "Issue #38", "Issue #40"],
            [item["id"] for item in result["known_security_issues"]],
        )

    def test_policy_loads_and_mode_requires_exact_branch_id_and_base(self):
        policy = self.policy()
        authorization = self.authorization()
        self.assertEqual(
            "fix/security-2026-10-braces-dos-tracked", authorization["authorized_source_branch"]
        )
        self.assertEqual(
            rel000.SECURITY_REMEDIATION,
            rel000.resolve_rel000_mode(
                policy, authorization["authorized_source_branch"], authorization["id"]
            ),
        )
        self.assertIsNotNone(
            rel000.validate_mode_authorization(
                rel000.SECURITY_REMEDIATION,
                policy,
                authorization["authorized_source_branch"],
                authorization["authorized_base_sha"],
                authorization["id"],
            )
        )
        self.assert_reason(
            "REMEDIATION_ID_REQUIRED",
            lambda: rel000.resolve_rel000_mode(policy, authorization["authorized_source_branch"]),
        )
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(policy, "feature/other", ""),
        )
        self.assert_reason(
            "SECURITY_REMEDIATION_BASE_MISMATCH",
            lambda: rel000.validate_mode_authorization(
                rel000.SECURITY_REMEDIATION,
                policy,
                authorization["authorized_source_branch"],
                "0" * 40,
                authorization["id"],
            ),
        )

    def test_authorization_is_exact_and_tampering_is_rejected(self):
        accepted = self.authorization()["accepted_known_advisory"]
        self.assertEqual(self.ADVISORY, accepted["advisory_id"])
        self.assertEqual("braces", accepted["package"])
        self.assertEqual("high", accepted["severity"])
        self.assertEqual("dev", accepted["dependency_scope"])
        self.assertEqual(180, accepted["tracked_issue"])

        def braces(value):
            return next(
                item
                for item in value["active_remediations"]
                if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
            )

        mutations = [
            lambda value: braces(value).update(tracked_issue=175),
            lambda value: braces(value).update(tracked_issue_title="other"),
            lambda value: braces(value)["expected_base_advisories"].append("GHSA-aaaa-bbbb-cccc"),
            lambda value: braces(value)["expected_branch_totals"].update(high=2, total=2),
            lambda value: braces(value)["allowed_dependency_files"].append("apps/web/package.json"),
            lambda value: braces(value)["required_dependency_files"].append("apps/web/pnpm-lock.yaml"),
            lambda value: braces(value)["allowed_non_dependency_files"].append("apps/web/next.config.ts"),
            lambda value: braces(value).update(related_tracked_issue=40),
            lambda value: braces(value)["accepted_known_advisory"].update(severity="critical"),
            lambda value: braces(value)["accepted_known_advisory"].update(package="micromatch"),
            lambda value: braces(value)["accepted_known_advisory"].update(dependency_scope="prod"),
            lambda value: braces(value)["accepted_known_advisory"].update(dependency_path_count=2),
            lambda value: braces(value)["accepted_known_advisory"].update(installed_versions=["3.0.2"]),
            lambda value: braces(value)["accepted_known_advisory"]["lock_path"].pop(1),
            lambda value: braces(value)["accepted_known_advisory"].update(
                lock_path=[
                    "eslint-config-next@16.3.6",
                    "@next/eslint-plugin-next@16.3.6",
                    "fast-glob@3.3.1",
                    "micromatch@4.0.8",
                    "braces@3.0.3",
                ]
            ),
            lambda value: braces(value)["accepted_known_advisory"].update(tracked_issue=38),
            lambda value: braces(value)["accepted_known_advisory"].update(expected_lockfile_sha256="x"),
            lambda value: braces(value)["accepted_known_advisory"].update(exit_condition="never"),
            lambda value: braces(value)["accepted_known_advisory"].update(extra=True),
            lambda value: braces(value).pop("accepted_known_advisory"),
            lambda value: braces(value).update(manual_lockfile_edits_allowed=True),
            lambda value: value["active_remediations"][0].update(
                accepted_known_advisory=copy.deepcopy(braces(value)["accepted_known_advisory"])
            ),
        ]
        for mutate in mutations:
            path = self.policy_with(mutate)
            self.assert_reason(
                "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
            )

    def test_accepted_graph_is_rebound_to_the_next_16_4_1_lockfile(self):
        # The recorded values: the retirement changed none of them.
        accepted = self.retired()["accepted_known_advisory"]
        self.assertEqual(
            [
                "eslint-config-next@16.4.1",
                "@next/eslint-plugin-next@16.4.1",
                "fast-glob@3.3.1",
                "micromatch@4.0.8",
                "braces@3.0.3",
            ],
            accepted["lock_path"],
        )
        # SEC-2026-14 (vite 8.1.6, vitest 4.1.12, next 16.4.1) regenerated the lockfile and
        # rebound the path heads and the hash; SEC-2026-15 (zod 4.6.6) regenerated it again
        # and rebound only this hash. Package, version and path shape are unchanged.
        self.assertEqual(
            "f944eecd2b6dd09f39fbe06677be038e6e38bdbcaca901da330353f02f0b5aa4",
            accepted["expected_lockfile_sha256"],
        )
        zod = next(
            item
            for item in [
                *self.policy_value["historical_remediations"],
                *self.policy_value["active_remediations"],
            ]
            if item["id"] == rel000.ZOD_REMEDIATION_ID
        )
        # It is the graph of the lockfile SEC-2026-15 merged (its validated_target_sha).
        zod_target = subprocess.check_output(
            ["git", "show", f"{zod['validated_target_sha']}:apps/web/pnpm-lock.yaml"],
            cwd=REPOSITORY_ROOT,
        )
        self.assertEqual(
            accepted["expected_lockfile_sha256"],
            rel000.validate_known_advisory_lock_graph(zod_target, accepted, "branch"),
        )
        # The zod 4.4.3 bytes of the SEC-2026-15 base keep the path but no longer satisfy the
        # binding: their hash is the one SEC-2026-15 declares as its base binding.
        zod_base = subprocess.check_output(
            ["git", "show", f"{zod['authorized_base_sha']}:apps/web/pnpm-lock.yaml"],
            cwd=REPOSITORY_ROOT,
        )
        rel000.validate_known_advisory_lock_path(zod_base.decode("utf-8"), accepted)
        self.assert_reason(
            "KNOWN_ADVISORY_LOCK_GRAPH_CHANGED",
            lambda: rel000.validate_known_advisory_lock_graph(zod_base, accepted, "base"),
        )
        self.assertEqual(accepted["lock_path"], zod["known_advisory_base_binding"]["lock_path"])
        rel000.validate_known_advisory_lock_graph(
            zod_base,
            {
                **accepted,
                "expected_lockfile_sha256": zod["known_advisory_base_binding"][
                    "expected_lockfile_sha256"
                ],
            },
            "base",
        )
        # The 16.3.8 graph of the SEC-2026-14 base no longer satisfies the binding: its path
        # is the one SEC-2026-14 declares as its base binding.
        vite = next(
            item
            for item in [
                *self.policy_value["historical_remediations"],
                *self.policy_value["active_remediations"],
            ]
            if item["id"] == rel000.VITE_REMEDIATION_ID
        )
        vite_base = subprocess.check_output(
            ["git", "show", f"{vite['authorized_base_sha']}:apps/web/pnpm-lock.yaml"],
            cwd=REPOSITORY_ROOT,
        )
        self.assert_reason(
            "KNOWN_ADVISORY_LOCK_PATH_INVALID",
            lambda: rel000.validate_known_advisory_lock_graph(vite_base, accepted, "base"),
        )
        rel000.validate_known_advisory_lock_graph(
            vite_base,
            {
                **accepted,
                "lock_path": vite["known_advisory_base_binding"]["lock_path"],
                "expected_lockfile_sha256": vite["known_advisory_base_binding"][
                    "expected_lockfile_sha256"
                ],
            },
            "base",
        )
        # The 16.3.6 graph the advisory was first accepted on no longer satisfies the binding;
        # it is the graph PR #181 validated, on which the replay reads braces.
        previous = subprocess.check_output(
            [
                "git",
                "show",
                f"{self.authorization()['authorized_base_sha']}:apps/web/pnpm-lock.yaml",
            ],
            cwd=REPOSITORY_ROOT,
        )
        self.assert_reason(
            "KNOWN_ADVISORY_LOCK_PATH_INVALID",
            lambda: rel000.validate_known_advisory_lock_graph(previous, accepted, "base"),
        )
        self.assertEqual(previous, self.base_lock())
        target = self.authorization()["accepted_known_advisory"]
        self.assertEqual(
            rel000.NEXT_SHARP_SOURCEMAP_KNOWN_ADVISORY_BASE_BINDING["lock_path"],
            target["lock_path"],
        )
        self.assertEqual(
            target["expected_lockfile_sha256"],
            rel000.validate_known_advisory_lock_graph(previous, target, "base"),
        )

    def test_exit_condition_is_recorded_in_the_policy(self):
        # The recorded exit condition is unchanged: a patched release never shipped, and the
        # acceptance was retired because GitHub withdrew the advisory.
        exit_condition = self.retired()["accepted_known_advisory"]["exit_condition"]
        self.assertIn("braces>=3.0.4", exit_condition)
        self.assertIn('"braces@<3.0.4": 3.0.4', exit_condition)
        self.assertIn("close Issue #180", exit_condition)
        self.assertEqual(
            self.authorization()["accepted_known_advisory"]["exit_condition"], exit_condition
        )

    def test_fixture_and_both_workflows_bind_issue_branch_and_remediation(self):
        # The retirement removed this binding from the checkout (see the web-transitive
        # binding test); the tree PR #181 validated (validated_target_sha) carried it in the
        # fixture and in both workflows.
        fixture = json.loads(self.target_file("tests/fixtures/rel-000/security-tracking.json"))
        self.assertEqual(180, fixture["remediation_issues"][rel000.BRACES_KNOWN_ADVISORY_ID])
        self.assertEqual(
            {rel000.BRACES_KNOWN_ADVISORY_ID: 180}, fixture["known_advisory_issues"]
        )
        for name in ("ci.yml", "pr-validation.yml"):
            workflow = self.target_file(f".github/workflows/{name}").decode("utf-8")
            with self.subTest(workflow=name):
                self.assertIn(
                    "github.head_ref == 'fix/security-2026-10-braces-dos-tracked' "
                    "&& 'SEC-2026-10-BRACES-DOS-TRACKED'",
                    workflow,
                )
        # The checkout keeps the known-advisory plumbing; braces is gone from it, and since
        # SEC-2026-18 retired both minimatch acceptances no known advisory Issue is consulted.
        fixture = json.loads(
            (REPOSITORY_ROOT / "tests/fixtures/rel-000/security-tracking.json").read_text(
                encoding="utf-8"
            )
        )
        self.assertEqual(CHECKOUT_REMEDIATION_ISSUES, fixture["remediation_issues"])
        self.assertEqual(CHECKOUT_KNOWN_ADVISORY_ISSUES, fixture["known_advisory_issues"])
        for name in ("ci.yml", "pr-validation.yml"):
            workflow = (REPOSITORY_ROOT / ".github/workflows" / name).read_text(encoding="utf-8")
            with self.subTest(workflow=name, braces_unbound=True):
                self.assertNotIn("fix/security-2026-10-braces-dos-tracked", workflow)
                self.assertNotIn(rel000.BRACES_KNOWN_ADVISORY_ID, workflow)
        for name in ("ci.yml", "pr-validation.yml"):
            workflow = (REPOSITORY_ROOT / ".github/workflows" / name).read_text(encoding="utf-8")
            with self.subTest(workflow=name, checkout=True):
                self.assertIn('data.get("known_advisory_issues", {})', workflow)
                self.assertIn("--known-advisory-input", workflow)
                self.assertIn('${known_advisory_inputs[@]+"${known_advisory_inputs[@]}"}', workflow)
                self.assertIn("rel000-known-advisory-tracking-raw-*.json", workflow)

    def test_sanitize_issue_attaches_the_known_advisory_issue(self):
        raw = {
            "number": 180,
            "state": "open",
            "title": self.authorization()["tracked_issue_title"],
            "html_url": "https://github.com/example/issues/180",
            "updated_at": "2026-10-03T00:00:00Z",
            "body": f"Tracks `{self.ADVISORY}` until braces 3.0.4 ships.",
        }
        tracking = dict(raw, number=38, title="tracking", body="none")
        (self.root / "known.json").write_text(json.dumps(raw), encoding="utf-8")
        (self.root / "tracking.json").write_text(json.dumps(tracking), encoding="utf-8")
        rel000.sanitize_issue(
            self.root / "tracking.json",
            self.root / "out.json",
            None,
            [self.root / "known.json"],
        )
        sanitized = json.loads((self.root / "out.json").read_text(encoding="utf-8"))
        self.assertEqual(
            [
                {
                    "number": 180,
                    "state": "OPEN",
                    "title": raw["title"],
                    "url": raw["html_url"],
                    "updated_at": raw["updated_at"],
                    "tracked_advisory_ids": [self.ADVISORY.upper()],
                }
            ],
            sanitized["known_advisory_issues"],
        )
        self.assertEqual(
            {"active-policy.json", "known.json", "out.json", "tracking.json"},
            {path.name for path in self.root.iterdir()},
        )
        rel000.sanitize_issue(self.root / "tracking.json", self.root / "plain.json")
        self.assertNotIn(
            "known_advisory_issues",
            json.loads((self.root / "plain.json").read_text(encoding="utf-8")),
        )

    def test_real_audit_shape_is_what_the_sanitizer_produces(self):
        (self.root / "raw.json").write_text(json.dumps(self.REAL_RAW_AUDIT), encoding="utf-8")
        rel000.sanitize_audit(self.root / "raw.json", self.root / "sanitized.json", True, 1)
        self.assertEqual(
            self.REAL_DEVELOPMENT_BASE_AUDIT,
            json.loads((self.root / "sanitized.json").read_text(encoding="utf-8")),
        )

    def test_real_development_base_audit_passes_normal_release_evidence(self):
        result = self.normal()
        self.assertEqual(rel000.NORMAL_RELEASE_EVIDENCE, result["mode"])
        self.assertEqual("PASSED", result["dependency_security_status"])
        self.assertEqual("BLOCKED_BY_OWNER_DECISION", result["release_candidate_status"])
        self.assertEqual([self.ADVISORY], result["remaining_advisory_ids"])
        self.assertEqual("Issue #180", result["dependency_advisories"][0]["tracking_issue"])
        self.assertEqual(
            [
                {
                    "advisory_id": self.ADVISORY,
                    "package": "braces",
                    "severity": "high",
                    "dependency_scope": "dev",
                    "tracking_issue": "Issue #180",
                    "remediation_id": rel000.BRACES_KNOWN_ADVISORY_ID,
                    "lockfile_sha256": self.authorization()["accepted_known_advisory"][
                        "expected_lockfile_sha256"
                    ],
                }
            ],
            result["accepted_known_advisories"],
        )
        known = result["known_security_issues"][-1]
        self.assertEqual(
            ("Issue #180", "OPEN", "ACCEPTED_KNOWN_ADVISORY"),
            (known["id"], known["state"], known["remediation_status"]),
        )
        rel000.assert_redacted(result["accepted_known_advisories"])

    def test_real_development_base_audit_without_acceptance_still_fails(self):
        self.assert_reason(
            "UNTRACKED_DEPENDENCY_ADVISORY",
            lambda: self.normal(accepted=[]),
        )

    def test_acceptance_is_unused_when_the_advisory_is_absent(self):
        root, base = self.repo()
        empty = self.real_audit()
        empty["advisories"] = []
        empty["totals"] = {"critical": 0, "high": 0, "moderate": 0, "low": 0, "total": 0}
        self.assertEqual([], self.accepted(root, base, self.normal_tracking([]), empty, empty))
        self.assertEqual(
            "PASSED", self.normal(empty, empty, accepted=[])["dependency_security_status"]
        )

    def test_any_other_new_advisory_fails_closed(self):
        other = {
            **copy.deepcopy(self.REAL_DEVELOPMENT_BASE_AUDIT["advisories"][0]),
            "advisory_id": "GHSA-aaaa-bbbb-cccc",
            "package": "micromatch",
            "installed_versions": ["4.0.8"],
        }
        self.assert_reason(
            "UNTRACKED_DEPENDENCY_ADVISORY",
            lambda: self.normal(
                self.with_advisory(self.real_audit(), other),
                self.with_advisory(self.real_audit(), other),
            ),
        )
        self.assert_reason(
            "NEW_DEPENDENCY_ADVISORY",
            lambda: self.normal(branch_audit=self.with_advisory(self.real_audit(), other)),
        )

    def test_same_advisory_outside_its_exact_scope_fails_closed(self):
        cases = {
            "another package": lambda item: item.update(package="micromatch"),
            "higher severity": lambda item: item.update(severity="critical"),
            "other version": lambda item: item.update(installed_versions=["3.0.2"]),
            "direct path": lambda item: item.update(direct_or_transitive="direct"),
            "second path": lambda item: item.update(dependency_path_count=2),
            "other range": lambda item: item.update(affected_range="<=3.0.9"),
        }
        for name, mutate in cases.items():
            audit = self.real_audit(mutate)
            if name == "higher severity":
                audit["totals"].update(high=0, critical=1)
            for label, inputs in (
                ("base", {"base_audit": audit, "branch_audit": audit}),
                ("branch", {"branch_audit": audit}),
            ):
                with self.subTest(case=name, audit=label):
                    self.assert_reason(
                        "KNOWN_ADVISORY_SCOPE_INVALID", lambda: self.normal(**inputs)
                    )

    def test_lock_path_outside_the_dev_only_chain_fails_closed(self):
        lock = self.base_lock().decode("utf-8")
        production = lock.replace(
            "    dependencies:\n      '@microsoft/signalr':",
            "    dependencies:\n      braces:\n        specifier: 3.0.3\n        version: 3.0.3\n"
            "      '@microsoft/signalr':",
            1,
        )
        second_parent = lock.replace(
            "      micromatch: 4.0.8\n", "      micromatch: 4.0.8\n      braces: 3.0.3\n", 1
        )
        moved_root = lock.replace(
            "    devDependencies:\n", "    devDependencies:\n      fast-glob:\n"
            "        specifier: 3.3.1\n        version: 3.3.1\n", 1
        )
        other_version = lock.replace("\n  braces@3.0.3:\n", "\n  braces@3.0.3:\n\n  braces@3.0.2:\n", 1)
        for name, text in {
            "production dependency": production,
            "second parent": second_parent,
            "direct chain member": moved_root,
            "second version": other_version,
        }.items():
            self.assertNotEqual(lock, text, name)
            with self.subTest(case=name):
                accepted = self.authorization()["accepted_known_advisory"]
                self.assert_reason(
                    "KNOWN_ADVISORY_LOCK_PATH_INVALID",
                    lambda: rel000.validate_known_advisory_lock_graph(
                        text.encode("utf-8"), accepted, "branch"
                    ),
                )
                root, base = self.repo(branch_lock=text.encode("utf-8"))
                self.assert_reason(
                    "KNOWN_ADVISORY_LOCK_PATH_INVALID",
                    lambda: self.accepted(root, base, self.normal_tracking()),
                )
                shutil.rmtree(root)

    def test_changed_lock_graph_fails_closed(self):
        changed = self.base_lock() + b"\n"
        for name, kwargs in {
            "branch": {"branch_lock": changed},
            "base": {"base_lock": changed},
        }.items():
            with self.subTest(lock=name):
                root, base = self.repo(**kwargs)
                failure = self.assert_reason(
                    "KNOWN_ADVISORY_LOCK_GRAPH_CHANGED",
                    lambda: self.accepted(root, base, self.normal_tracking()),
                )
                self.assertIn(name, str(failure))
                shutil.rmtree(root)

    def test_tracking_issue_must_be_open_exact_and_consulted(self):
        root, base = self.repo()
        self.assert_reason(
            "KNOWN_ADVISORY_ISSUE_STATE_INVALID",
            lambda: self.accepted(
                root, base, self.normal_tracking([self.known_issue(state="CLOSED")])
            ),
        )
        for issues in (
            [self.known_issue(title="SEC-2026-10: something else")],
            [self.known_issue(tracked_advisory_ids=[self.ADVISORY, "GHSA-aaaa-bbbb-cccc"])],
            [self.known_issue(number=175)],
            [self.known_issue(), self.known_issue()],
            [],
        ):
            with self.subTest(issues=issues):
                self.assert_reason(
                    "KNOWN_ADVISORY_TRACKING_INVALID",
                    lambda: self.accepted(root, base, self.normal_tracking(issues)),
                )
        tracking = self.normal_tracking()
        tracking.pop("known_advisory_issues")
        self.assert_reason(
            "KNOWN_ADVISORY_TRACKING_INVALID", lambda: self.accepted(root, base, tracking)
        )

    def test_tracking_only_dependency_diff_is_accepted(self):
        root, base = self.repo()
        result = rel000.validate_dependency_diff(
            root, base, rel000.SECURITY_REMEDIATION, self.authorization()
        )
        self.assertEqual("AUTHORIZED_SECURITY_REMEDIATION", result["dependency_diff_against_base"])
        self.assertEqual([], result["changed_dependency_files"])
        self.assertFalse(result["dependency_lockfile_changed"])

    def test_dependency_or_out_of_scope_change_is_rejected(self):
        root, base = self.repo(branch_lock=self.base_lock().replace(b"braces@3.0.3", b"braces@3.0.4"))
        self.assert_reason(
            "SECURITY_REMEDIATION_DEPENDENCY_SCOPE_INVALID",
            lambda: rel000.validate_dependency_diff(
                root, base, rel000.SECURITY_REMEDIATION, self.authorization()
            ),
        )
        shutil.rmtree(root)
        root, base = self.repo()
        (root / "apps/web/package.json").parent.mkdir(parents=True, exist_ok=True)
        (root / "apps/web/package.json").write_text("{}\n", encoding="utf-8")
        self.assert_reason(
            "UNAUTHORIZED_DEPENDENCY_FILE_CHANGED",
            lambda: rel000.validate_dependency_diff(
                root, base, rel000.SECURITY_REMEDIATION, self.authorization()
            ),
        )
        (root / "apps/web/package.json").unlink()
        (root / "docs").mkdir()
        (root / "docs/other.md").write_text("x\n", encoding="utf-8")
        self.assert_reason(
            "SECURITY_REMEDIATION_FILE_SCOPE_INVALID",
            lambda: rel000.validate_dependency_diff(
                root, base, rel000.SECURITY_REMEDIATION, self.authorization()
            ),
        )

    def test_remediation_mode_is_ready_for_merge_with_the_open_issue(self):
        root, base = self.repo()
        tracking = self.remediation_tracking()
        accepted = self.accepted(root, base, tracking)
        diff = rel000.validate_dependency_diff(
            root, base, rel000.SECURITY_REMEDIATION, self.authorization()
        )
        result = rel000.validate_issue_and_audit(
            self.issue5(),
            tracking,
            self.real_audit(),
            self.real_audit(),
            diff,
            rel000.SECURITY_REMEDIATION,
            self.authorization(),
            accepted,
        )
        self.assertEqual("REMEDIATED_PENDING_MERGE", result["dependency_security_status"])
        self.assertEqual("ACCEPTED_KNOWN_ADVISORY", result["additional_security_remediation_status"])
        self.assertEqual(
            ["Issue #5", "Issue #180"], [item["id"] for item in result["known_security_issues"]]
        )
        self.assert_reason(
            "ADDITIONAL_SECURITY_ISSUE_STATE_INVALID",
            lambda: rel000.validate_issue_and_audit(
                self.issue5(),
                self.remediation_tracking(state="CLOSED"),
                self.real_audit(),
                self.real_audit(),
                diff,
                rel000.SECURITY_REMEDIATION,
                self.authorization(),
                accepted,
            ),
        )
        self.assert_reason(
            "KNOWN_ADVISORY_ISSUE_STATE_INVALID",
            lambda: self.accepted(root, base, self.remediation_tracking(state="CLOSED")),
        )
        # Without the accepted advisory the open finding keeps the remediation blocked.
        blocked = rel000.validate_issue_and_audit(
            self.issue5(),
            tracking,
            self.real_audit(),
            self.real_audit(),
            diff,
            rel000.SECURITY_REMEDIATION,
            self.authorization(),
            [],
        )
        self.assertEqual("BLOCKED", blocked["dependency_security_status"])


class MinimatchKnownAdvisoryTests(unittest.TestCase):
    """SEC-2026-16: minimatch GHSA-g3hv-75wg-m249 accepted as a tracked known advisory.

    No minimatch 3.x or 10.x release patched the advisory and no dependent accepted minimatch 11,
    so the owner accepted it (decision X1, "Aceptarlo como conocido", 2026-10-31) on minimatch
    3.1.5 and 10.2.5 and their 96 development-only paths. On 2026-11-04 GitHub narrowed it to
    >=7.0.0 <11.0.1, and the owner narrowed the acceptance to exactly that (decision X3, "Ajustar
    la aceptación"): its package, severity, the single installed version 10.2.5, its exact
    lockfile parent @typescript-eslint/typescript-estree@8.64.0, its 11 development-only paths,
    the pinned lockfile and open Issue #324. minimatch 3.1.5 stays in the lockfile outside the
    advisory (unaffected_lock_versions). REL-000 proves the affected version is outside the
    production graph with the web image smoke's own module. Everything else fails closed: the
    X1 scope, 3.1.5 reported again, any other version, parent, range or count.
    """

    ADVISORY = "GHSA-g3hv-75wg-m249"
    LOCKFILE = "apps/web/pnpm-lock.yaml"
    # Sanitized pnpm 11.15.1 audit of the development lockfile (f944eecd), byte-for-byte what
    # `rel000.py sanitize-audit` produces for the REL-000 base audit since GitHub narrowed the
    # advisory on 2026-11-04 (development a243e78e, PR #354 run 41924303312).
    REAL_DEVELOPMENT_BASE_AUDIT = {
        "format_version": "paquetenvia-rel000-audit-v1",
        "command_executed": True,
        "command_exit_code": 1,
        "parse_succeeded": True,
        "totals": {"critical": 0, "high": 0, "moderate": 1, "low": 0, "total": 1},
        "affected_packages": ["minimatch"],
        "advisories": [
            {
                "advisory_id": "GHSA-g3hv-75wg-m249",
                "package": "minimatch",
                "installed_versions": ["10.2.5"],
                "severity": "moderate",
                "affected_range": ">=7.0.0 <11.0.1",
                "patched_range": ">=11.0.1",
                "direct_or_transitive": "transitive",
                "dependency_path_count": 11,
                "fix_available": True,
                "fix_compatibility": "requires_compatibility_assessment",
            }
        ],
    }
    # The same audit before the narrowing (2026-10-31, decision X1): 3.1.5 and 10.2.5, 96 paths.
    X1_DEVELOPMENT_BASE_AUDIT = {
        "format_version": "paquetenvia-rel000-audit-v1",
        "command_executed": True,
        "command_exit_code": 1,
        "parse_succeeded": True,
        "totals": {"critical": 0, "high": 0, "moderate": 1, "low": 0, "total": 1},
        "affected_packages": ["minimatch"],
        "advisories": [
            {
                "advisory_id": "GHSA-g3hv-75wg-m249",
                "package": "minimatch",
                "installed_versions": ["10.2.5", "3.1.5"],
                "severity": "moderate",
                "affected_range": "<11.0.1",
                "patched_range": ">=11.0.1",
                "direct_or_transitive": "transitive",
                "dependency_path_count": 96,
                "fix_available": True,
                "fix_compatibility": "requires_compatibility_assessment",
            }
        ],
    }
    # The 96 paths of the X1 raw `pnpm audit --json` report for that lockfile (all `dev: true`):
    # 85 to 3.1.5, which the narrowed advisory no longer affects, and the 11 to 10.2.5 the audit
    # still reports.
    MINIMATCH_3_1_5_AUDIT_PATHS = [
        ".>eslint>@eslint/config-array>minimatch",
        ".>eslint>@eslint/eslintrc>minimatch",
        ".>eslint>minimatch",
        ".>eslint-config-next>@next/eslint-plugin-next>@eslint-community/eslint-utils>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>@next/eslint-plugin-next>@eslint-community/eslint-utils>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>@next/eslint-plugin-next>@eslint-community/eslint-utils>eslint>minimatch",
        ".>eslint-config-next>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>eslint>minimatch",
        ".>eslint-config-next>eslint-import-resolver-typescript>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>eslint-import-resolver-typescript>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>eslint-import-resolver-typescript>eslint>minimatch",
        ".>eslint-config-next>eslint-import-resolver-typescript>eslint-plugin-import>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>eslint-import-resolver-typescript>eslint-plugin-import>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>eslint-import-resolver-typescript>eslint-plugin-import>eslint>minimatch",
        ".>eslint-config-next>eslint-import-resolver-typescript>eslint-plugin-import>eslint-module-utils>@typescript-eslint/parser>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>eslint-import-resolver-typescript>eslint-plugin-import>eslint-module-utils>@typescript-eslint/parser>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>eslint-import-resolver-typescript>eslint-plugin-import>eslint-module-utils>@typescript-eslint/parser>eslint>minimatch",
        ".>eslint-config-next>eslint-import-resolver-typescript>eslint-plugin-import>eslint-module-utils>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>eslint-import-resolver-typescript>eslint-plugin-import>eslint-module-utils>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>eslint-import-resolver-typescript>eslint-plugin-import>eslint-module-utils>eslint>minimatch",
        ".>eslint-config-next>eslint-import-resolver-typescript>eslint-plugin-import>minimatch",
        ".>eslint-config-next>eslint-import-resolver-typescript>eslint-plugin-import>@typescript-eslint/parser>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>eslint-import-resolver-typescript>eslint-plugin-import>@typescript-eslint/parser>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>eslint-import-resolver-typescript>eslint-plugin-import>@typescript-eslint/parser>eslint>minimatch",
        ".>eslint-config-next>eslint-plugin-import>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>eslint-plugin-import>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>eslint-plugin-import>eslint>minimatch",
        ".>eslint-config-next>eslint-plugin-import>eslint-module-utils>@typescript-eslint/parser>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>eslint-plugin-import>eslint-module-utils>@typescript-eslint/parser>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>eslint-plugin-import>eslint-module-utils>@typescript-eslint/parser>eslint>minimatch",
        ".>eslint-config-next>eslint-plugin-import>eslint-module-utils>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>eslint-plugin-import>eslint-module-utils>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>eslint-plugin-import>eslint-module-utils>eslint>minimatch",
        ".>eslint-config-next>eslint-plugin-import>eslint-module-utils>eslint-import-resolver-typescript>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>eslint-plugin-import>eslint-module-utils>eslint-import-resolver-typescript>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>eslint-plugin-import>eslint-module-utils>eslint-import-resolver-typescript>eslint>minimatch",
        ".>eslint-config-next>eslint-plugin-import>minimatch",
        ".>eslint-config-next>eslint-plugin-import>@typescript-eslint/parser>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>eslint-plugin-import>@typescript-eslint/parser>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>eslint-plugin-import>@typescript-eslint/parser>eslint>minimatch",
        ".>eslint-config-next>eslint-plugin-jsx-a11y>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>eslint-plugin-jsx-a11y>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>eslint-plugin-jsx-a11y>eslint>minimatch",
        ".>eslint-config-next>eslint-plugin-jsx-a11y>minimatch",
        ".>eslint-config-next>eslint-plugin-react>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>eslint-plugin-react>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>eslint-plugin-react>eslint>minimatch",
        ".>eslint-config-next>eslint-plugin-react>minimatch",
        ".>eslint-config-next>eslint-plugin-react-hooks>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>eslint-plugin-react-hooks>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>eslint-plugin-react-hooks>eslint>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/parser>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/parser>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/parser>eslint>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/type-utils>@typescript-eslint/utils>@eslint-community/eslint-utils>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/type-utils>@typescript-eslint/utils>@eslint-community/eslint-utils>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/type-utils>@typescript-eslint/utils>@eslint-community/eslint-utils>eslint>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/type-utils>@typescript-eslint/utils>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/type-utils>@typescript-eslint/utils>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/type-utils>@typescript-eslint/utils>eslint>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/type-utils>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/type-utils>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/type-utils>eslint>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/utils>@eslint-community/eslint-utils>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/utils>@eslint-community/eslint-utils>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/utils>@eslint-community/eslint-utils>eslint>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/utils>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/utils>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/utils>eslint>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>eslint>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/parser>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/parser>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/parser>eslint>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/utils>@eslint-community/eslint-utils>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/utils>@eslint-community/eslint-utils>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/utils>@eslint-community/eslint-utils>eslint>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/utils>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/utils>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/utils>eslint>minimatch",
        ".>eslint-config-next>typescript-eslint>eslint>@eslint/config-array>minimatch",
        ".>eslint-config-next>typescript-eslint>eslint>@eslint/eslintrc>minimatch",
        ".>eslint-config-next>typescript-eslint>eslint>minimatch",
    ]
    MINIMATCH_10_2_5_AUDIT_PATHS = [
        ".>eslint-config-next>eslint-import-resolver-typescript>eslint-plugin-import>eslint-module-utils>@typescript-eslint/parser>@typescript-eslint/typescript-estree>minimatch",
        ".>eslint-config-next>eslint-import-resolver-typescript>eslint-plugin-import>@typescript-eslint/parser>@typescript-eslint/typescript-estree>minimatch",
        ".>eslint-config-next>eslint-plugin-import>eslint-module-utils>@typescript-eslint/parser>@typescript-eslint/typescript-estree>minimatch",
        ".>eslint-config-next>eslint-plugin-import>@typescript-eslint/parser>@typescript-eslint/typescript-estree>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/parser>@typescript-eslint/typescript-estree>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/type-utils>@typescript-eslint/typescript-estree>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/type-utils>@typescript-eslint/utils>@typescript-eslint/typescript-estree>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/eslint-plugin>@typescript-eslint/utils>@typescript-eslint/typescript-estree>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/parser>@typescript-eslint/typescript-estree>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/typescript-estree>minimatch",
        ".>eslint-config-next>typescript-eslint>@typescript-eslint/utils>@typescript-eslint/typescript-estree>minimatch",
    ]

    @classmethod
    def real_raw_audit(cls) -> dict[str, Any]:
        """The raw `pnpm audit --json` report since the narrowing: 10.2.5 and its 11 paths."""

        raw = cls.x1_raw_audit()
        advisory = raw["advisories"].pop("1244012")
        advisory.update(
            id=1244623,
            vulnerable_versions=">=7.0.0 <11.0.1",
            findings=[item for item in advisory["findings"] if item["version"] == "10.2.5"],
        )
        raw["advisories"]["1244623"] = advisory
        return raw

    @classmethod
    def x1_raw_audit(cls) -> dict[str, Any]:
        return {
            "advisories": {
                "1244012": {
                    "findings": [
                        {
                            "version": version,
                            "paths": list(paths),
                            "dev": True,
                            "optional": False,
                            "bundled": False,
                        }
                        for version, paths in (
                            ("3.1.5", cls.MINIMATCH_3_1_5_AUDIT_PATHS),
                            ("10.2.5", cls.MINIMATCH_10_2_5_AUDIT_PATHS),
                        )
                    ],
                    "id": 1244012,
                    "title": "minimatch has potential denial of service via globparts amplification",
                    "module_name": "minimatch",
                    "vulnerable_versions": "<11.0.1",
                    "patched_versions": ">=11.0.1",
                    "severity": "moderate",
                    "cwe": "CWE-405",
                    "github_advisory_id": "GHSA-g3hv-75wg-m249",
                    "url": "https://github.com/advisories/GHSA-g3hv-75wg-m249",
                }
            },
            "metadata": {
                "vulnerabilities": {"info": 0, "low": 0, "moderate": 1, "high": 0, "critical": 0},
                "dependencies": 75,
                "devDependencies": 363,
                "optionalDependencies": 94,
                "totalDependencies": 475,
            },
        }

    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-minimatch-known-tests-")
        self.root = Path(self.temp.name)
        # SEC-2026-18 fixed the advisory and retired the acceptance; the regression suite replays
        # it as the active authorization it was until then (main d933451d), on that lockfile.
        self.repository_policy_path = policy_before_sec_2026_18(self.root)
        self.policy_value = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))

    def tearDown(self) -> None:
        self.temp.cleanup()

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def policy(self):
        return rel000.load_remediation_policy(self.repository_policy_path)

    def authorization(self) -> dict[str, Any]:
        return copy.deepcopy(
            next(
                item
                for item in self.policy_value["active_remediations"]
                if item["id"] == rel000.MINIMATCH_KNOWN_ADVISORY_ID
            )
        )

    def accepted_advisory(self) -> dict[str, Any]:
        return self.authorization()["accepted_known_advisory"]

    def policy_with(self, mutate) -> Path:
        value = copy.deepcopy(self.policy_value)
        mutate(value)
        path = self.root / "policy.json"
        path.write_text(json.dumps(value), encoding="utf-8")
        return path

    def lock(self) -> bytes:
        """The graph the advisory was accepted on: the lockfile SEC-2026-18 replaced, by its pinned
        hash."""

        lock = lockfile_before_sec_2026_18()
        self.assertEqual(
            self.accepted_advisory()["expected_lockfile_sha256"], hashlib.sha256(lock).hexdigest()
        )
        return lock

    def mutated_lock(self, old: str, new: str) -> bytes:
        text = self.lock().decode("utf-8")
        self.assertEqual(1, text.count(old), old)
        return text.replace(old, new).encode("utf-8")

    def repo(self, base_lock: bytes | None = None, branch_lock: bytes | None = None):
        """A repository whose base is the authorized base and whose branch is the checkout."""

        authorization = self.authorization()
        root = Path(tempfile.mkdtemp(prefix="repo-", dir=self.root))
        for relative in [self.LOCKFILE, *authorization["allowed_non_dependency_files"]]:
            path = root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(
                (base_lock if base_lock is not None else self.lock())
                if relative == self.LOCKFILE
                else subprocess.check_output(
                    ["git", "show", f"{authorization['authorized_base_sha']}:{relative}"],
                    cwd=REPOSITORY_ROOT,
                )
            )
        subprocess.run(["git", "init", "-q"], cwd=root, check=True)
        subprocess.run(
            ["git", "config", "user.email", "rel000@example.invalid"], cwd=root, check=True
        )
        subprocess.run(["git", "config", "user.name", "REL-000 Tests"], cwd=root, check=True)
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "base"], cwd=root, check=True)
        base = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        for relative in authorization["allowed_non_dependency_files"]:
            (root / relative).write_bytes((REPOSITORY_ROOT / relative).read_bytes())
        (root / self.LOCKFILE).write_bytes(branch_lock if branch_lock is not None else self.lock())
        return root, base

    def known_issue(self, **changes):
        issue = {
            "number": rel000.MINIMATCH_KNOWN_ADVISORY_ISSUE,
            "state": "OPEN",
            "title": rel000.MINIMATCH_KNOWN_ADVISORY_ISSUE_TITLE,
            "url": "https://github.com/example/issues/324",
            "tracked_advisory_ids": [self.ADVISORY.upper()],
        }
        issue.update(changes)
        return issue

    def normal_tracking(self, known_issues=None):
        """The development PR tracking input: Issues #38 and #40 (both CLOSED) plus the known Issue."""

        web = next(
            item
            for item in self.policy_value["active_remediations"]
            if item["id"] == rel000.WEB_TRANSITIVE_REMEDIATION_ID
        )
        return {
            "number": 38,
            "state": "CLOSED",
            "title": web["tracked_issue_title"],
            "url": "https://github.com/example/issues/38",
            "tracked_advisory_ids": web["issue_advisories"]["38"],
            "related_issue": {
                "number": 40,
                "state": "CLOSED",
                "title": web["related_tracked_issue_title"],
                "url": "https://github.com/example/issues/40",
                "tracked_advisory_ids": web["issue_advisories"]["40"],
            },
            "known_advisory_issues": [self.known_issue()] if known_issues is None else known_issues,
        }

    def remediation_tracking(self, **changes):
        """The tracking input of this branch: the remediation Issue is #324 itself."""

        tracking = self.known_issue(**changes)
        tracking["related_issue"] = self.normal_tracking()["related_issue"]
        tracking["known_advisory_issues"] = [self.known_issue(**changes)]
        return tracking

    @staticmethod
    def issue5():
        return {
            "number": 5,
            "state": "CLOSED",
            "title": "Sharp historical remediation",
            "url": "https://github.com/example/issues/5",
            "tracked_advisory_ids": [rel000.ISSUE5_ADVISORY],
        }

    def real_audit(self, mutate=None):
        audit = copy.deepcopy(self.REAL_DEVELOPMENT_BASE_AUDIT)
        if mutate is not None:
            mutate(audit["advisories"][0])
        return audit

    def x1_audit(self):
        return copy.deepcopy(self.X1_DEVELOPMENT_BASE_AUDIT)

    def x1_policy_value(self) -> dict[str, Any]:
        """The repository policy as it stood before the narrowing: the X1 acceptance."""

        value = copy.deepcopy(self.policy_value)
        next(
            item
            for item in value["active_remediations"]
            if item["id"] == rel000.MINIMATCH_KNOWN_ADVISORY_ID
        )["accepted_known_advisory"] = copy.deepcopy(rel000.MINIMATCH_KNOWN_ADVISORY_X1)
        return value

    @staticmethod
    def with_advisory(audit, advisory):
        audit = copy.deepcopy(audit)
        audit["advisories"].append(advisory)
        audit["affected_packages"] = sorted({*audit["affected_packages"], advisory["package"]})
        audit["totals"][advisory["severity"]] += 1
        audit["totals"]["total"] += 1
        return audit

    @staticmethod
    def empty_audit():
        return {
            "format_version": "paquetenvia-rel000-audit-v1",
            "command_executed": True,
            "command_exit_code": 0,
            "parse_succeeded": True,
            "totals": {"critical": 0, "high": 0, "moderate": 0, "low": 0, "total": 0},
            "affected_packages": [],
            "advisories": [],
        }

    def accepted(self, root, base, tracking, base_audit=None, branch_audit=None, policy=None):
        return rel000.resolve_accepted_known_advisories(
            root,
            base,
            policy if policy is not None else self.policy(),
            tracking,
            base_audit if base_audit is not None else self.real_audit(),
            branch_audit if branch_audit is not None else self.real_audit(),
        )

    def normal(self, base_audit=None, branch_audit=None, tracking=None, accepted=None):
        root, base = self.repo()
        tracking = tracking if tracking is not None else self.normal_tracking()
        base_audit = base_audit if base_audit is not None else self.real_audit()
        branch_audit = branch_audit if branch_audit is not None else self.real_audit()
        if accepted is None:
            accepted = self.accepted(root, base, tracking, base_audit, branch_audit)
        return rel000.validate_issue_and_audit(
            self.issue5(),
            tracking,
            base_audit,
            branch_audit,
            {"dependency_diff_against_base": "CLEAN", "vulnerable_lock_versions": []},
            rel000.NORMAL_RELEASE_EVIDENCE,
            None,
            accepted,
        )

    def test_policy_carries_the_exact_active_authorization(self):
        policy = self.policy()
        authorization = self.authorization()
        self.assertEqual(
            [
                rel000.WEB_TRANSITIVE_REMEDIATION_ID,
                rel000.MINIMATCH_KNOWN_ADVISORY_ID,
                *SEC_2026_17_ACTIVE_IDS,
            ],
            [item["id"] for item in policy["active_remediations"]],
        )
        self.assertEqual(rel000.MINIMATCH_KNOWN_ADVISORY_AUTHORIZATION_FIELDS, set(authorization))
        self.assertEqual(rel000.MINIMATCH_KNOWN_ADVISORY, authorization["accepted_known_advisory"])
        accepted = authorization["accepted_known_advisory"]
        # X3: exactly the narrowed advisory, 10.2.5 from 7.0.0 to before 11.0.1 and its 11 paths.
        self.assertEqual(
            (
                self.ADVISORY,
                "minimatch",
                "moderate",
                ["10.2.5"],
                ">=7.0.0 <11.0.1",
                ">=11.0.1",
                "transitive",
                11,
                "dev",
            ),
            (
                accepted["advisory_id"],
                accepted["package"],
                accepted["severity"],
                accepted["installed_versions"],
                accepted["affected_range"],
                accepted["patched_range"],
                accepted["direct_or_transitive"],
                accepted["dependency_path_count"],
                accepted["dependency_scope"],
            ),
        )
        self.assertEqual(
            {"10.2.5": ["@typescript-eslint/typescript-estree@8.64.0"]}, accepted["lock_parents"]
        )
        self.assertEqual(["3.1.5"], accepted["unaffected_lock_versions"])
        # Each field the audit reports is exactly what today's sanitized audit carries.
        for field in rel000.KNOWN_ADVISORY_AUDIT_FIELDS:
            with self.subTest(field=field):
                self.assertEqual(
                    self.REAL_DEVELOPMENT_BASE_AUDIT["advisories"][0][field], accepted[field]
                )
        # SEC-2026-17 rebound the hash to the lockfile it generated; nothing else changed.
        self.assertEqual(
            "9bac80f4bd54831148719eb1138e59c1d879495086f24fe61cc1acfe232a4a0b",
            accepted["expected_lockfile_sha256"],
        )
        self.assertEqual(
            {**accepted, "expected_lockfile_sha256": rel000.DOTNET_WEB_PREVIOUS_LOCKFILE_SHA256},
            rel000.MINIMATCH_KNOWN_ADVISORY_BEFORE_SEC_2026_17,
        )
        self.assertEqual(
            (324, "SEC-2026-16: track minimatch globparts advisory until a compatible patched release ships"),
            (accepted["tracked_issue"], accepted["tracked_issue_title"]),
        )
        self.assertEqual(
            (authorization["tracked_issue"], authorization["tracked_issue_title"]),
            (accepted["tracked_issue"], accepted["tracked_issue_title"]),
        )
        self.assertEqual("fix/security-2026-16-minimatch-tracked", authorization["authorized_source_branch"])
        # The acceptance changes no dependency file: the lockfile is the only dependency file it
        # names, and it must stay as it is.
        self.assertEqual(["apps/web/pnpm-lock.yaml"], authorization["allowed_dependency_files"])
        self.assertEqual([], authorization["required_dependency_files"])

    def test_mode_requires_the_exact_branch_id_and_base(self):
        policy = self.policy()
        authorization = self.authorization()
        branch = authorization["authorized_source_branch"]
        self.assertEqual(
            rel000.SECURITY_REMEDIATION,
            rel000.resolve_rel000_mode(policy, branch, authorization["id"]),
        )
        self.assertIsNotNone(
            rel000.validate_mode_authorization(
                rel000.SECURITY_REMEDIATION,
                policy,
                branch,
                authorization["authorized_base_sha"],
                authorization["id"],
            )
        )
        self.assert_reason(
            "REMEDIATION_ID_REQUIRED", lambda: rel000.resolve_rel000_mode(policy, branch)
        )
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE, rel000.resolve_rel000_mode(policy, "feature/other", "")
        )
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(policy, "feature/other", authorization["id"]),
        )
        self.assert_reason(
            "SECURITY_REMEDIATION_BASE_MISMATCH",
            lambda: rel000.validate_mode_authorization(
                rel000.SECURITY_REMEDIATION, policy, branch, "0" * 40, authorization["id"]
            ),
        )

    def test_authorization_is_exact_and_tampering_is_rejected(self):
        def minimatch(value):
            return next(
                item
                for item in value["active_remediations"]
                if item["id"] == rel000.MINIMATCH_KNOWN_ADVISORY_ID
            )

        def accepted(value):
            return minimatch(value)["accepted_known_advisory"]

        def move_to_historical(value, mutate=None):
            entry = minimatch(value)
            value["active_remediations"].remove(entry)
            if mutate is not None:
                mutate(entry)
            value["historical_remediations"].append(entry)

        mutations = {
            "other Issue": lambda value: minimatch(value).update(tracked_issue=180),
            "retitled Issue": lambda value: minimatch(value).update(tracked_issue_title="other"),
            "other branch": lambda value: minimatch(value).update(
                authorized_source_branch="fix/security-2026-16-other"
            ),
            "Issue tracks another GHSA": lambda value: minimatch(value)["issue_advisories"]["324"].append(
                "GHSA-aaaa-bbbb-cccc"
            ),
            "another base advisory": lambda value: minimatch(value)["expected_base_advisories"].append(
                "GHSA-aaaa-bbbb-cccc"
            ),
            "another base package": lambda value: minimatch(value)["expected_base_packages"].update(
                {self.ADVISORY: "brace-expansion"}
            ),
            "other base totals": lambda value: minimatch(value)["expected_base_totals"].update(
                moderate=2, total=2
            ),
            "other branch totals": lambda value: minimatch(value)["expected_branch_totals"].update(
                moderate=0, total=0
            ),
            "direct package": lambda value: minimatch(value)["allowed_direct_packages"].append(
                "minimatch"
            ),
            "manifest allowed": lambda value: minimatch(value)["allowed_dependency_files"].append(
                "apps/web/package.json"
            ),
            "lockfile required": lambda value: minimatch(value)["required_dependency_files"].append(
                "apps/web/pnpm-lock.yaml"
            ),
            "another file": lambda value: minimatch(value)["allowed_non_dependency_files"].append(
                "apps/web/next.config.ts"
            ),
            "related Issue": lambda value: minimatch(value).update(related_tracked_issue=40),
            "base severities": lambda value: minimatch(value).update(
                expected_base_severities={self.ADVISORY: "moderate"}
            ),
            "base binding": lambda value: minimatch(value).update(
                known_advisory_base_binding=copy.deepcopy(rel000.ZOD_KNOWN_ADVISORY_BASE_BINDING)
            ),
            "other Sharp version": lambda value: minimatch(value).update(target_sharp_version="0.35.4"),
            "no Sharp smoke": lambda value: minimatch(value).update(require_sharp_runtime_smoke=False),
            "prereleases": lambda value: minimatch(value).update(prohibited_prereleases=False),
            "manual lockfile edits": lambda value: minimatch(value).update(
                manual_lockfile_edits_allowed=True
            ),
            "accepted: another package": lambda value: accepted(value).update(package="brace-expansion"),
            "accepted: other advisory": lambda value: accepted(value).update(
                advisory_id="GHSA-aaaa-bbbb-cccc"
            ),
            "accepted: higher severity": lambda value: accepted(value).update(severity="high"),
            "accepted: lower severity": lambda value: accepted(value).update(severity="low"),
            "accepted: another version added": lambda value: accepted(value)["installed_versions"].append(
                "9.0.5"
            ),
            "accepted: 3.1.5 back": lambda value: accepted(value).update(
                installed_versions=["10.2.5", "3.1.5"]
            ),
            "accepted: no version": lambda value: accepted(value).update(installed_versions=[]),
            "accepted: only 3.1.5": lambda value: accepted(value).update(installed_versions=["3.1.5"]),
            "accepted: other version": lambda value: accepted(value).update(
                installed_versions=["10.2.6"]
            ),
            "accepted: the X1 affected range": lambda value: accepted(value).update(
                affected_range="<11.0.1"
            ),
            "accepted: other affected range": lambda value: accepted(value).update(
                affected_range="<10.2.7"
            ),
            "accepted: affected from 8": lambda value: accepted(value).update(
                affected_range=">=8.0.0 <11.0.1"
            ),
            "accepted: other patched range": lambda value: accepted(value).update(
                patched_range=">=10.2.7"
            ),
            "accepted: direct": lambda value: accepted(value).update(direct_or_transitive="direct"),
            "accepted: path count 10": lambda value: accepted(value).update(dependency_path_count=10),
            "accepted: path count 12": lambda value: accepted(value).update(dependency_path_count=12),
            "accepted: the X1 path count": lambda value: accepted(value).update(dependency_path_count=96),
            "accepted: production scope": lambda value: accepted(value).update(dependency_scope="prod"),
            "accepted: extra parent": lambda value: accepted(value)["lock_parents"]["10.2.5"].append(
                "glob@7.2.3"
            ),
            "accepted: missing parent": lambda value: accepted(value)["lock_parents"]["10.2.5"].remove(
                "@typescript-eslint/typescript-estree@8.64.0"
            ),
            "accepted: other parent": lambda value: accepted(value)["lock_parents"].update(
                {"10.2.5": ["@typescript-eslint/typescript-estree@8.72.1"]}
            ),
            "accepted: parent of another version": lambda value: accepted(value)["lock_parents"].update(
                {"9.0.5": ["eslint@9.39.5"]}
            ),
            "accepted: the X1 parents of 3.1.5": lambda value: accepted(value)["lock_parents"].update(
                {"3.1.5": copy.deepcopy(rel000.MINIMATCH_KNOWN_ADVISORY_X1["lock_parents"]["3.1.5"])}
            ),
            "accepted: no unaffected version": lambda value: accepted(value).pop("unaffected_lock_versions"),
            "accepted: other unaffected version": lambda value: accepted(value).update(
                unaffected_lock_versions=["3.1.4"]
            ),
            "accepted: another unaffected version": lambda value: accepted(value)[
                "unaffected_lock_versions"
            ].append("9.0.5"),
            "accepted: 10.2.5 also unaffected": lambda value: accepted(value)[
                "unaffected_lock_versions"
            ].append("10.2.5"),
            "accepted: the X1 exit": lambda value: accepted(value).update(
                exit_condition=rel000.MINIMATCH_KNOWN_ADVISORY_X1["exit_condition"]
            ),
            "accepted: the X1 acceptance in the tree": lambda value: minimatch(value).update(
                accepted_known_advisory=copy.deepcopy(rel000.MINIMATCH_KNOWN_ADVISORY_X1)
            ),
            "accepted: linear path": lambda value: accepted(value).update(
                lock_path=["eslint@9.39.5", "minimatch@3.1.5"]
            ),
            "accepted: other lockfile": lambda value: accepted(value).update(lockfile="pnpm-lock.yaml"),
            "accepted: other hash": lambda value: accepted(value).update(
                expected_lockfile_sha256="0" * 64
            ),
            "accepted: other Issue": lambda value: accepted(value).update(tracked_issue=180),
            "accepted: retitled Issue": lambda value: accepted(value).update(tracked_issue_title="other"),
            "accepted: other exit": lambda value: accepted(value).update(exit_condition="never"),
            "accepted: extra field": lambda value: accepted(value).update(extra=True),
            "accepted: removed": lambda value: minimatch(value).pop("accepted_known_advisory"),
            "accepted on another authorization": lambda value: value["active_remediations"][0].update(
                accepted_known_advisory=copy.deepcopy(accepted(value))
            ),
            "accepted on a historical remediation": lambda value: value["historical_remediations"][0].update(
                accepted_known_advisory=copy.deepcopy(accepted(value))
            ),
            "historical with another accepted advisory": lambda value: move_to_historical(
                value,
                lambda entry: entry["accepted_known_advisory"].update(installed_versions=["3.1.5"]),
            ),
        }
        for name, mutate in mutations.items():
            with self.subTest(mutation=name):
                path = self.policy_with(mutate)
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                )

    def test_braces_history_still_loads_and_replays(self):
        """Braces stays historical and exact; its replays and its path validator are unchanged."""

        policy = self.policy()
        retired = next(
            item
            for item in policy["historical_remediations"]
            if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
        )
        self.assertEqual("MERGED", retired["status"])
        self.assertTrue(
            rel000._retired_braces_accepted_known_advisory_is_exact(retired["accepted_known_advisory"])
        )
        # Its recorded graph (the 16.4.1 path on f944eecd) still validates, through the
        # unchanged linear-path validator, on the lockfile it was bound to: the one SEC-2026-17
        # replaced with Next.js 16.4.5.
        self.assertNotIn("lock_parents", retired["accepted_known_advisory"])
        self.assertEqual(
            retired["accepted_known_advisory"]["expected_lockfile_sha256"],
            rel000.validate_known_advisory_lock_graph(
                lockfile_before_sec_2026_17(), retired["accepted_known_advisory"], "branch"
            ),
        )
        # The replays reactivate braces right after SEC-2026-08; with the minimatch acceptances
        # replayed as they were active before SEC-2026-18, both acceptances then load.
        value = copy.deepcopy(self.policy_value)
        reactivate_retired_braces(value)
        path = self.root / "policy-with-braces-and-minimatch.json"
        path.write_text(json.dumps(value), encoding="utf-8")
        replay = rel000.load_remediation_policy(path)
        self.assertEqual(
            [
                rel000.WEB_TRANSITIVE_REMEDIATION_ID,
                rel000.BRACES_KNOWN_ADVISORY_ID,
                rel000.MINIMATCH_KNOWN_ADVISORY_ID,
                *SEC_2026_17_ACTIVE_IDS,
            ],
            [item["id"] for item in replay["active_remediations"]],
        )
        # Braces replayed in the committed policy loads beside SEC-2026-08 alone too.
        self.assertEqual(
            [
                rel000.WEB_TRANSITIVE_REMEDIATION_ID,
                rel000.BRACES_KNOWN_ADVISORY_ID,
                *SEC_2026_18_ACTIVE_IDS,
            ],
            [
                item["id"]
                for item in rel000.load_remediation_policy(
                    policy_before_braces_retirement(self.root)
                )["active_remediations"]
            ],
        )

        def braces(value):
            return next(
                item
                for item in value["historical_remediations"]
                if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
            )

        for name, mutate in {
            "other version": lambda value: braces(value)["accepted_known_advisory"].update(
                installed_versions=["3.0.2"]
            ),
            "other path": lambda value: braces(value)["accepted_known_advisory"]["lock_path"].pop(1),
            "no hash": lambda value: braces(value)["accepted_known_advisory"].pop(
                "expected_lockfile_sha256"
            ),
            "other exit": lambda value: braces(value)["accepted_known_advisory"].update(
                exit_condition="never"
            ),
            "removed": lambda value: braces(value).pop("accepted_known_advisory"),
        }.items():
            with self.subTest(retired_braces=name):
                path = self.policy_with(mutate)
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                )

    def test_lock_graph_is_exact_on_the_current_lockfile(self):
        accepted = self.accepted_advisory()
        self.assertEqual(
            accepted["expected_lockfile_sha256"],
            rel000.validate_known_advisory_lock_graph(self.lock(), accepted, "branch"),
        )
        # The production graph is the web image smoke's own module, not a second reading.
        graph = rel000.web_image_dependencies()
        self.assertEqual(
            (REPOSITORY_ROOT / "tools/ci/web_image_dependencies.py").resolve(),
            Path(graph.__file__).resolve(),
        )
        import yaml

        lockfile = yaml.safe_load(self.lock().decode("utf-8"))
        production = graph.production_graph(lockfile)
        self.assertEqual(112, len(production))
        self.assertEqual([], [key for key in production if graph.package_of(key)[0] == "minimatch"])
        # The image smoke itself would reject either version in a production image.
        manifest = json.loads((REPOSITORY_ROOT / "apps/web/package.json").read_text(encoding="utf-8"))
        smoke = graph.check(["minimatch@3.1.5", "minimatch@10.2.5"], manifest, lockfile)
        self.assertIn("minimatch@3.1.5: outside the production graph", smoke.problems)
        self.assertIn("minimatch@10.2.5: outside the production graph", smoke.problems)
        # Every path to the affected 10.2.5 starts at a development dependency, and the lockfile
        # walk reproduces the audit's 11 paths exactly.
        roots, paths = rel000.known_advisory_dev_paths(lockfile, "minimatch", 11, {"10.2.5"})
        self.assertEqual({("devDependencies", "eslint-config-next")}, roots)
        self.assertEqual(sorted(self.MINIMATCH_10_2_5_AUDIT_PATHS), sorted(paths))
        self.assertEqual(11, len(self.MINIMATCH_10_2_5_AUDIT_PATHS))
        # The lockfile still carries 3.1.5 and the 85 paths the narrowed advisory no longer
        # counts: the walk over every version reproduces the X1 audit's 96.
        roots, paths = rel000.known_advisory_dev_paths(lockfile, "minimatch", 96)
        self.assertEqual(
            {("devDependencies", "eslint"), ("devDependencies", "eslint-config-next")}, roots
        )
        self.assertEqual(
            sorted([*self.MINIMATCH_3_1_5_AUDIT_PATHS, *self.MINIMATCH_10_2_5_AUDIT_PATHS]),
            sorted(paths),
        )
        self.assertEqual(85, len(self.MINIMATCH_3_1_5_AUDIT_PATHS))
        _, paths = rel000.known_advisory_dev_paths(lockfile, "minimatch", 85, {"3.1.5"})
        self.assertEqual(sorted(self.MINIMATCH_3_1_5_AUDIT_PATHS), sorted(paths))

    def test_real_audit_shape_is_what_the_sanitizer_produces(self):
        for name, raw, expected in (
            ("narrowed", self.real_raw_audit(), self.REAL_DEVELOPMENT_BASE_AUDIT),
            ("X1", self.x1_raw_audit(), self.X1_DEVELOPMENT_BASE_AUDIT),
        ):
            with self.subTest(audit=name):
                (self.root / f"raw-{name}.json").write_text(json.dumps(raw), encoding="utf-8")
                rel000.sanitize_audit(
                    self.root / f"raw-{name}.json", self.root / f"sanitized-{name}.json", True, 1
                )
                self.assertEqual(
                    expected,
                    json.loads((self.root / f"sanitized-{name}.json").read_text(encoding="utf-8")),
                )

    def assert_lock_rejected(self, text: bytes, message: str) -> None:
        """Rejected by the validator itself and through the resolver, on the branch or base."""

        accepted = self.accepted_advisory()
        failure = self.assert_reason(
            "KNOWN_ADVISORY_LOCK_PATH_INVALID",
            lambda: rel000.validate_known_advisory_lock_graph(text, accepted, "branch"),
        )
        self.assertIn(message, failure.message)
        for name, kwargs in {"branch": {"branch_lock": text}, "base": {"base_lock": text}}.items():
            with self.subTest(lock=name):
                root, base = self.repo(**kwargs)
                failure = self.assert_reason(
                    "KNOWN_ADVISORY_LOCK_PATH_INVALID",
                    lambda: self.accepted(root, base, self.normal_tracking()),
                )
                self.assertIn(message, failure.message)
                shutil.rmtree(root)

    def test_another_minimatch_version_fails_closed(self):
        cases = {
            # A third version in the packages section.
            "third package version": self.mutated_lock(
                "\n  minimatch@3.1.5:\n    resolution:",
                "\n  minimatch@9.0.5:\n    resolution: {integrity: sha512-x}\n\n"
                "  minimatch@3.1.5:\n    resolution:",
            ),
            # The typescript-estree edge resolving to another 10.x.
            "other linked version": self.mutated_lock(
                "      minimatch: 10.2.5\n", "      minimatch: 10.2.6\n"
            ),
        }
        for name, text in cases.items():
            with self.subTest(case=name):
                self.assert_lock_rejected(text, "resolves to a different version set")
        # Reported by the audit, another version breaks the exact audit identity.
        for versions in (["10.2.5", "9.0.5"], ["9.0.5"], ["10.2.6"], ["3.1.5"]):
            with self.subTest(audit_versions=versions):
                self.assert_reason(
                    "KNOWN_ADVISORY_SCOPE_INVALID",
                    lambda: self.normal(
                        branch_audit=self.real_audit(
                            lambda item: item.update(installed_versions=versions)
                        )
                    ),
                )

    def test_extra_or_missing_parent_fails_closed(self):
        resolver_node = "  eslint-import-resolver-node@0.3.10(supports-color@7.2.0):\n    dependencies:\n"
        # A new parent of the affected 10.2.5.
        self.assert_lock_rejected(
            self.mutated_lock(resolver_node, resolver_node + "      minimatch: 10.2.5\n"),
            "parents changed",
        )
        # Without its only parent, 10.2.5 is no longer linked at all.
        self.assert_lock_rejected(
            self.mutated_lock("      minimatch: 10.2.5\n", ""),
            "resolves to a different version set",
        )
        # The parents of 3.1.5 are no longer part of the accepted graph, which the advisory no
        # longer affects there; the pinned lockfile hash still refuses any change to them.
        for name, text in {
            "extra parent of 3.1.5": self.mutated_lock(
                resolver_node, resolver_node + "      minimatch: 3.1.5\n"
            ),
            "missing parent of 3.1.5": self.mutated_lock(
                "      js-yaml: 4.3.2\n      minimatch: 3.1.5\n      strip-json-comments: 3.1.1\n",
                "      js-yaml: 4.3.2\n      strip-json-comments: 3.1.1\n",
            ),
        }.items():
            with self.subTest(case=name):
                rel000.validate_known_advisory_dev_graph(text, self.accepted_advisory())
                self.assert_reason(
                    "KNOWN_ADVISORY_LOCK_GRAPH_CHANGED",
                    lambda: rel000.validate_known_advisory_lock_graph(
                        text, self.accepted_advisory(), "branch"
                    ),
                )

    def test_production_path_fails_closed(self):
        signalr = "  '@microsoft/signalr@10.0.0':\n    dependencies:\n"
        estree = "      '@typescript-eslint/typescript-estree': 8.64.0(supports-color@7.2.0)(typescript@5.9.3)\n"
        import yaml

        graph = rel000.web_image_dependencies()
        # The parent of 10.2.5 stays exact, but a production package now links it.
        production = self.mutated_lock(signalr, signalr + estree)
        self.assert_lock_rejected(production, "is in the production graph")
        # The image smoke would ship it: the production graph reaches minimatch 10.2.5.
        self.assertIn(
            "minimatch@10.2.5", graph.production_graph(yaml.safe_load(production.decode("utf-8")))
        )
        # minimatch 3.1.5 in the production graph fails too, although the advisory no longer
        # covers it: no version of the package may reach a production image.
        production = self.mutated_lock(
            signalr, signalr + "      '@eslint/eslintrc': 3.3.6(supports-color@7.2.0)\n"
        )
        self.assert_lock_rejected(production, "is in the production graph")
        reached = graph.production_graph(yaml.safe_load(production.decode("utf-8")))
        self.assertIn("minimatch@3.1.5", reached)
        # minimatch itself as a direct dependency of the importer.
        direct = self.mutated_lock(
            "    devDependencies:\n      '@types/node':\n",
            "    devDependencies:\n      minimatch:\n        specifier: 3.1.5\n"
            "        version: 3.1.5\n      '@types/node':\n",
        )
        self.assert_lock_rejected(direct, "became a direct dependency")
        # A snapshot outside the importer graph linking the parent of 10.2.5.
        orphan = self.mutated_lock(
            "  '@eslint/js@9.39.5': {}\n",
            "  '@eslint/js@9.39.5': {}\n\n  orphan@1.0.0:\n    dependencies:\n" + estree,
        )
        self.assert_lock_rejected(orphan, "outside the importer graph")

    def test_changed_path_count_fails_closed(self):
        eslint_config_next = (
            "  eslint-config-next@16.4.5(@typescript-eslint/parser@8.64.0(eslint@9.39.5("
            "supports-color@7.2.0))(supports-color@7.2.0)(typescript@5.9.3))(eslint@9.39.5("
            "supports-color@7.2.0))(supports-color@7.2.0)(typescript@5.9.3):\n    dependencies:\n"
        )
        # A development-only edge adds one path to 10.2.5; parents, versions and roots stay exact.
        more = self.mutated_lock(
            eslint_config_next,
            eslint_config_next
            + "      '@typescript-eslint/typescript-estree': 8.64.0(supports-color@7.2.0)(typescript@5.9.3)\n",
        )
        import yaml

        _, paths = rel000.known_advisory_dev_paths(
            yaml.safe_load(more.decode("utf-8")), "minimatch", 1000, {"10.2.5"}
        )
        self.assertEqual(12, len(paths))
        self.assert_lock_rejected(more, "dependency path count changed")
        # The audit reporting another count breaks the exact audit identity, the X1 96 included.
        for count in (10, 12, 96):
            for label, inputs in (
                ("base", lambda count=count: {"base_audit": self.count_audit(count), "branch_audit": self.count_audit(count)}),
                ("branch", lambda count=count: {"branch_audit": self.count_audit(count)}),
            ):
                with self.subTest(count=count, audit=label):
                    self.assert_reason(
                        "KNOWN_ADVISORY_SCOPE_INVALID", lambda: self.normal(**inputs())
                    )

    def count_audit(self, count: int) -> dict[str, Any]:
        return self.real_audit(lambda item: item.update(dependency_path_count=count))

    def test_changed_lockfile_hash_fails_closed(self):
        changed = self.lock() + b"\n"
        accepted = self.accepted_advisory()
        # The graph is still exact; only the bytes differ.
        rel000.validate_known_advisory_dev_graph(changed, accepted)
        for name, kwargs in {"branch": {"branch_lock": changed}, "base": {"base_lock": changed}}.items():
            with self.subTest(lock=name):
                root, base = self.repo(**kwargs)
                failure = self.assert_reason(
                    "KNOWN_ADVISORY_LOCK_GRAPH_CHANGED",
                    lambda: self.accepted(root, base, self.normal_tracking()),
                )
                self.assertIn(name, str(failure))
                shutil.rmtree(root)

    def test_tracking_issue_must_stay_open_exact_and_consulted(self):
        root, base = self.repo()
        self.assert_reason(
            "KNOWN_ADVISORY_ISSUE_STATE_INVALID",
            lambda: self.accepted(root, base, self.normal_tracking([self.known_issue(state="CLOSED")])),
        )
        for name, issues in {
            "retitled": [self.known_issue(title="SEC-2026-16: something else")],
            "tracks another GHSA": [self.known_issue(tracked_advisory_ids=["GHSA-AAAA-BBBB-CCCC"])],
            "tracks another GHSA too": [
                self.known_issue(tracked_advisory_ids=[self.ADVISORY.upper(), "GHSA-AAAA-BBBB-CCCC"])
            ],
            "tracks nothing": [self.known_issue(tracked_advisory_ids=[])],
            "other number": [self.known_issue(number=180)],
            "duplicated": [self.known_issue(), self.known_issue()],
            "not consulted": [],
        }.items():
            with self.subTest(issues=name):
                self.assert_reason(
                    "KNOWN_ADVISORY_TRACKING_INVALID",
                    lambda: self.accepted(root, base, self.normal_tracking(issues)),
                )
        tracking = self.normal_tracking()
        tracking.pop("known_advisory_issues")
        self.assert_reason(
            "KNOWN_ADVISORY_TRACKING_INVALID", lambda: self.accepted(root, base, tracking)
        )

    def test_advisory_with_changed_audit_fields_fails_closed(self):
        self.assertEqual(
            (
                "package",
                "severity",
                "installed_versions",
                "affected_range",
                "patched_range",
                "direct_or_transitive",
                "dependency_path_count",
            ),
            rel000.KNOWN_ADVISORY_AUDIT_FIELDS,
        )
        cases = {
            "package": lambda item: item.update(package="brace-expansion"),
            "severity": lambda item: item.update(severity="low"),
            "installed_versions": lambda item: item.update(installed_versions=["10.2.5", "3.1.5"]),
            "affected_range": lambda item: item.update(affected_range="<11.0.1"),
            "patched_range": lambda item: item.update(patched_range=">=10.2.7"),
            "direct_or_transitive": lambda item: item.update(direct_or_transitive="direct"),
            "dependency_path_count": lambda item: item.update(dependency_path_count=96),
        }
        self.assertEqual(set(rel000.KNOWN_ADVISORY_AUDIT_FIELDS), set(cases))
        for field, mutate in cases.items():
            audit = self.real_audit(mutate)
            if field == "severity":
                audit["totals"].update(moderate=0, low=1)
            for label, inputs in (
                ("base", {"base_audit": audit, "branch_audit": audit}),
                ("branch", {"branch_audit": audit}),
            ):
                with self.subTest(field=field, audit=label):
                    failure = self.assert_reason(
                        "KNOWN_ADVISORY_SCOPE_INVALID", lambda: self.normal(**inputs)
                    )
                    self.assertEqual([field], failure.details["fields"])
        # A higher severity breaks the identity too, before any severity comparison.
        higher = self.real_audit(lambda item: item.update(severity="high"))
        higher["totals"].update(moderate=0, high=1)
        self.assert_reason(
            "KNOWN_ADVISORY_SCOPE_INVALID", lambda: self.normal(higher, higher)
        )

    def test_the_x1_wide_scope_is_refused_against_todays_audit(self):
        """What PR #354 hit: the X1 acceptance against the narrowed audit fails closed, and so
        does the narrowed acceptance against the X1 audit, should the advisory widen again."""

        tracking = self.normal_tracking()
        # The X1 policy, as development carried it, resolved without the tree's policy check on
        # the lockfile it was pinned to (the one SEC-2026-17 replaced).
        previous = lockfile_before_sec_2026_17()
        root, base = self.repo(base_lock=previous, branch_lock=previous)
        x1_accepted = self.accepted(root, base, tracking, policy=self.x1_policy_value())
        self.assertEqual(rel000.MINIMATCH_KNOWN_ADVISORY_X1, x1_accepted[0]["accepted"])
        expected_fields = ["affected_range", "dependency_path_count", "installed_versions"]
        for label, inputs in (
            ("base", {"base_audit": self.real_audit(), "branch_audit": self.real_audit()}),
            ("branch", {"base_audit": self.x1_audit(), "branch_audit": self.real_audit()}),
        ):
            with self.subTest(acceptance="X1", audit=label):
                failure = self.assert_reason(
                    "KNOWN_ADVISORY_SCOPE_INVALID", lambda: self.normal(accepted=x1_accepted, **inputs)
                )
                self.assertEqual(expected_fields, failure.details["fields"])
                self.assertIn(label, failure.message)
        for label, inputs in (
            ("base", {"base_audit": self.x1_audit(), "branch_audit": self.x1_audit()}),
            ("branch", {"base_audit": self.real_audit(), "branch_audit": self.x1_audit()}),
        ):
            with self.subTest(acceptance="narrowed", audit=label):
                failure = self.assert_reason(
                    "KNOWN_ADVISORY_SCOPE_INVALID", lambda: self.normal(**inputs)
                )
                self.assertEqual(expected_fields, failure.details["fields"])
        # And the tree under test can no longer declare the X1 scope at all.
        path = self.root / "x1-policy.json"
        path.write_text(json.dumps(self.x1_policy_value()), encoding="utf-8")
        self.assert_reason("REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path))

    def test_a_returning_3_1_5_fails_closed(self):
        """3.1.5 reported by an audit again, alone or with the X1 range and count, fails closed."""

        cases = {
            "3.1.5 alongside": (
                lambda item: item.update(installed_versions=["10.2.5", "3.1.5"]),
                ["installed_versions"],
            ),
            "3.1.5 with its paths": (
                lambda item: item.update(
                    installed_versions=["10.2.5", "3.1.5"], dependency_path_count=96
                ),
                ["dependency_path_count", "installed_versions"],
            ),
            "only 3.1.5": (
                lambda item: item.update(installed_versions=["3.1.5"], dependency_path_count=85),
                ["dependency_path_count", "installed_versions"],
            ),
        }
        for name, (mutate, fields) in cases.items():
            audit = self.real_audit(mutate)
            for label, inputs in (
                ("base", {"base_audit": audit, "branch_audit": audit}),
                ("branch", {"branch_audit": audit}),
            ):
                with self.subTest(case=name, audit=label):
                    failure = self.assert_reason(
                        "KNOWN_ADVISORY_SCOPE_INVALID", lambda: self.normal(**inputs)
                    )
                    self.assertEqual(fields, failure.details["fields"])
        # 3.1.5 declared as affected without being affected in the lockfile graph is refused by
        # the graph validator itself, before any audit: it has no accepted parents.
        accepted = {
            **self.accepted_advisory(),
            "installed_versions": ["10.2.5", "3.1.5"],
            "unaffected_lock_versions": [],
        }
        failure = self.assert_reason(
            "KNOWN_ADVISORY_LOCK_PATH_INVALID",
            lambda: rel000.validate_known_advisory_dev_graph(self.lock(), accepted),
        )
        self.assertIn("resolves to a different version set", failure.message)
        # Declared both affected and unaffected is refused too.
        accepted = {**self.accepted_advisory(), "unaffected_lock_versions": ["10.2.5", "3.1.5"]}
        self.assert_reason(
            "KNOWN_ADVISORY_LOCK_PATH_INVALID",
            lambda: rel000.validate_known_advisory_dev_graph(self.lock(), accepted),
        )

    def test_x1_acceptance_loads_only_in_a_base_policy_that_predates_the_narrowing(self):
        """A tested base whose policy still carries the X1 acceptance judges dependency admissions
        as before; the X1 acceptance is accepted there exactly, and nowhere else."""

        x1 = self.x1_policy_value()
        # The X1 constant is exactly what development recorded when #325 merged (974a11cf).
        merged = json.loads(
            subprocess.check_output(
                ["git", "show", f"974a11cf9b5814cff0c83f9ca8e5de6ecbed08a9:{rel000.REMEDIATION_POLICY_PATH}"],
                cwd=REPOSITORY_ROOT,
            )
        )
        self.assertEqual(
            rel000.MINIMATCH_KNOWN_ADVISORY_X1,
            next(
                item
                for item in merged["active_remediations"]
                if item["id"] == rel000.MINIMATCH_KNOWN_ADVISORY_ID
            )["accepted_known_advisory"],
        )
        self.assertEqual(
            self.policy()["dependency_admissions"],
            rel000.validate_remediation_policy(copy.deepcopy(x1), base_policy=True)[
                "dependency_admissions"
            ],
        )
        self.assert_reason(
            "REMEDIATION_POLICY_INVALID", lambda: rel000.validate_remediation_policy(copy.deepcopy(x1))
        )
        # The narrowed acceptance loads as a base too.
        rel000.validate_remediation_policy(copy.deepcopy(self.policy_value), base_policy=True)

        def x1_entry(value):
            return next(
                item
                for item in value["active_remediations"]
                if item["id"] == rel000.MINIMATCH_KNOWN_ADVISORY_ID
            )["accepted_known_advisory"]

        for name, mutate in {
            "X1 with the narrowed versions": lambda value: x1_entry(value).update(
                installed_versions=["10.2.5"]
            ),
            "X1 with the narrowed range": lambda value: x1_entry(value).update(
                affected_range=">=7.0.0 <11.0.1"
            ),
            "X1 with another count": lambda value: x1_entry(value).update(dependency_path_count=95),
            "X1 without a 3.1.5 parent": lambda value: x1_entry(value)["lock_parents"]["3.1.5"].pop(),
            "X1 with the unaffected version": lambda value: x1_entry(value).update(
                unaffected_lock_versions=["3.1.5"]
            ),
            "X1 with the narrowed exit": lambda value: x1_entry(value).update(
                exit_condition=rel000.MINIMATCH_KNOWN_ADVISORY_EXIT_CONDITION
            ),
        }.items():
            with self.subTest(base_policy=name):
                value = copy.deepcopy(x1)
                mutate(value)
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID",
                    lambda: rel000.validate_remediation_policy(value, base_policy=True),
                )
        # Through the real reader: a base commit that carries the X1 policy still yields its
        # admissions, which are the only thing a base policy decides.
        root = Path(tempfile.mkdtemp(prefix="repo-x1-", dir=self.root))
        policy_path = root / rel000.REMEDIATION_POLICY_PATH
        policy_path.parent.mkdir(parents=True)
        policy_path.write_text(json.dumps(x1), encoding="utf-8")
        subprocess.run(["git", "init", "-q"], cwd=root, check=True)
        subprocess.run(["git", "config", "user.email", "rel000@example.invalid"], cwd=root, check=True)
        subprocess.run(["git", "config", "user.name", "REL-000 Tests"], cwd=root, check=True)
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "x1 base"], cwd=root, check=True)
        base = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        self.assertEqual(
            self.policy()["dependency_admissions"],
            rel000.load_base_dependency_admissions(root, base),
        )

    def test_another_package_advisory_fails_closed(self):
        other = {
            **copy.deepcopy(self.REAL_DEVELOPMENT_BASE_AUDIT["advisories"][0]),
            "advisory_id": "GHSA-aaaa-bbbb-cccc",
            "package": "brace-expansion",
            "installed_versions": ["1.1.21"],
            "dependency_path_count": 1,
        }
        same_package = {**copy.deepcopy(other), "package": "minimatch", "installed_versions": ["3.1.5"]}
        for name, advisory in {"another package": other, "another minimatch advisory": same_package}.items():
            with self.subTest(advisory=name, audit="both"):
                self.assert_reason(
                    "UNTRACKED_DEPENDENCY_ADVISORY",
                    lambda: self.normal(
                        self.with_advisory(self.real_audit(), advisory),
                        self.with_advisory(self.real_audit(), advisory),
                    ),
                )
            with self.subTest(advisory=name, audit="branch"):
                self.assert_reason(
                    "NEW_DEPENDENCY_ADVISORY",
                    lambda: self.normal(branch_audit=self.with_advisory(self.real_audit(), advisory)),
                )
        # The accepted advisory moved to another package is never accepted.
        moved = self.real_audit(lambda item: item.update(package="brace-expansion"))
        self.assert_reason("KNOWN_ADVISORY_SCOPE_INVALID", lambda: self.normal(moved, moved))

    def test_todays_base_audit_passes_normal_release_evidence(self):
        """Once merged, a PR that leaves the web dependencies alone passes normal mode."""

        policy = self.policy()
        root, base = self.repo()
        # The branch of an unrelated PR: the acceptance files are the base, a README changes.
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "accepted"], cwd=root, check=True)
        base = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        (root / "README.md").write_text("unrelated\n", encoding="utf-8")
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE, rel000.resolve_rel000_mode(policy, "feature/ntf-008")
        )
        diff = rel000.validate_dependency_diff(root, base, rel000.NORMAL_RELEASE_EVIDENCE, None, [])
        self.assertEqual("CLEAN", diff["dependency_diff_against_base"])
        tracking = self.normal_tracking()
        accepted = self.accepted(root, base, tracking, policy=policy)
        self.assertEqual([rel000.MINIMATCH_KNOWN_ADVISORY_ID], [item["remediation_id"] for item in accepted])
        result = rel000.validate_issue_and_audit(
            self.issue5(),
            tracking,
            self.real_audit(),
            self.real_audit(),
            diff,
            rel000.NORMAL_RELEASE_EVIDENCE,
            None,
            accepted,
        )
        self.assertEqual("PASSED", result["dependency_security_status"])
        self.assertEqual("BLOCKED_BY_OWNER_DECISION", result["release_candidate_status"])
        self.assertEqual([self.ADVISORY], result["remaining_advisory_ids"])
        self.assertEqual("Issue #324", result["dependency_advisories"][0]["tracking_issue"])
        self.assertEqual(
            [
                {
                    "advisory_id": self.ADVISORY,
                    "package": "minimatch",
                    "severity": "moderate",
                    "dependency_scope": "dev",
                    "tracking_issue": "Issue #324",
                    "remediation_id": rel000.MINIMATCH_KNOWN_ADVISORY_ID,
                    "lockfile_sha256": rel000.DOTNET_WEB_LOCKFILE_SHA256,
                }
            ],
            result["accepted_known_advisories"],
        )
        self.assertEqual(
            ["Issue #5", "Issue #38", "Issue #40", "Issue #324"],
            [item["id"] for item in result["known_security_issues"]],
        )
        known = result["known_security_issues"][-1]
        self.assertEqual(("OPEN", "ACCEPTED_KNOWN_ADVISORY"), (known["state"], known["remediation_status"]))
        rel000.assert_redacted(result["accepted_known_advisories"])
        # Without the acceptance the same audit is what PR #323 hit.
        failure = self.assert_reason(
            "UNTRACKED_DEPENDENCY_ADVISORY", lambda: self.normal(accepted=[])
        )
        self.assertEqual([self.ADVISORY.lower()], failure.details["advisories"])
        # Unused when the advisory is absent: an empty audit stays clean and consults nothing.
        self.assertEqual(
            [], self.accepted(root, base, self.normal_tracking([]), self.empty_audit(), self.empty_audit())
        )
        self.assertEqual(
            "PASSED",
            self.normal(self.empty_audit(), self.empty_audit(), accepted=[])["dependency_security_status"],
        )

    def test_tracking_only_dependency_diff_is_accepted(self):
        root, base = self.repo()
        result = rel000.validate_dependency_diff(
            root, base, rel000.SECURITY_REMEDIATION, self.authorization()
        )
        self.assertEqual("AUTHORIZED_SECURITY_REMEDIATION", result["dependency_diff_against_base"])
        self.assertEqual([], result["changed_dependency_files"])
        self.assertFalse(result["dependency_lockfile_changed"])
        self.assertEqual(rel000.MINIMATCH_KNOWN_ADVISORY_ID, result["remediation_id"])
        self.assertEqual(rel000.DOTNET_WEB_LOCKFILE_SHA256, result["lockfile_sha256"])

    def test_dependency_or_out_of_scope_change_is_rejected(self):
        for name, lock in {
            "lockfile bytes": self.lock() + b"\n",
            "lockfile graph": self.lock().replace(b"minimatch: 10.2.5", b"minimatch: 10.2.6"),
        }.items():
            with self.subTest(lockfile=name):
                root, base = self.repo(branch_lock=lock)
                self.assert_reason(
                    "SECURITY_REMEDIATION_DEPENDENCY_SCOPE_INVALID",
                    lambda: rel000.validate_dependency_diff(
                        root, base, rel000.SECURITY_REMEDIATION, self.authorization()
                    ),
                )
                shutil.rmtree(root)
        root, base = self.repo()
        for relative in ("apps/web/package.json", "apps/web/pnpm-workspace.yaml"):
            with self.subTest(dependency_file=relative):
                (root / relative).write_text("{}\n", encoding="utf-8")
                self.assert_reason(
                    "UNAUTHORIZED_DEPENDENCY_FILE_CHANGED",
                    lambda: rel000.validate_dependency_diff(
                        root, base, rel000.SECURITY_REMEDIATION, self.authorization()
                    ),
                )
                (root / relative).unlink()
        (root / "docs").mkdir(exist_ok=True)
        (root / "docs/other.md").write_text("x\n", encoding="utf-8")
        self.assert_reason(
            "SECURITY_REMEDIATION_FILE_SCOPE_INVALID",
            lambda: rel000.validate_dependency_diff(
                root, base, rel000.SECURITY_REMEDIATION, self.authorization()
            ),
        )

    def test_remediation_mode_is_ready_for_merge_with_the_open_issue(self):
        root, base = self.repo()
        tracking = self.remediation_tracking()
        accepted = self.accepted(root, base, tracking)
        diff = rel000.validate_dependency_diff(
            root, base, rel000.SECURITY_REMEDIATION, self.authorization()
        )
        result = rel000.validate_issue_and_audit(
            self.issue5(),
            tracking,
            self.real_audit(),
            self.real_audit(),
            diff,
            rel000.SECURITY_REMEDIATION,
            self.authorization(),
            accepted,
        )
        self.assertEqual("REMEDIATED_PENDING_MERGE", result["dependency_security_status"])
        self.assertEqual("ACCEPTED_KNOWN_ADVISORY", result["additional_security_remediation_status"])
        self.assertEqual(
            ["Issue #5", "Issue #324"], [item["id"] for item in result["known_security_issues"]]
        )
        self.assertEqual(
            {"executed": False, "status": "NOT_REQUIRED"},
            rel000.validate_sharp_runtime_smoke(None, rel000.NORMAL_RELEASE_EVIDENCE, None),
        )
        self.assert_reason(
            "SHARP_RUNTIME_SMOKE_NOT_EXECUTED",
            lambda: rel000.validate_sharp_runtime_smoke(
                None, rel000.SECURITY_REMEDIATION, self.authorization()
            ),
        )
        self.assert_reason(
            "ADDITIONAL_SECURITY_ISSUE_STATE_INVALID",
            lambda: rel000.validate_issue_and_audit(
                self.issue5(),
                self.remediation_tracking(state="CLOSED"),
                self.real_audit(),
                self.real_audit(),
                diff,
                rel000.SECURITY_REMEDIATION,
                self.authorization(),
                accepted,
            ),
        )
        self.assert_reason(
            "KNOWN_ADVISORY_ISSUE_STATE_INVALID",
            lambda: self.accepted(root, base, self.remediation_tracking(state="CLOSED")),
        )
        # The base audit must be exactly the accepted advisory.
        self.assert_reason(
            "BASE_AUDIT_UNEXPECTED",
            lambda: rel000.validate_issue_and_audit(
                self.issue5(),
                tracking,
                self.with_advisory(
                    self.real_audit(),
                    {
                        **copy.deepcopy(self.REAL_DEVELOPMENT_BASE_AUDIT["advisories"][0]),
                        "advisory_id": "GHSA-aaaa-bbbb-cccc",
                        "severity": "low",
                    },
                ),
                self.real_audit(),
                diff,
                rel000.SECURITY_REMEDIATION,
                self.authorization(),
                accepted,
            ),
        )
        # Without the accepted advisory the open finding keeps the remediation blocked.
        blocked = rel000.validate_issue_and_audit(
            self.issue5(),
            tracking,
            self.real_audit(),
            self.real_audit(),
            diff,
            rel000.SECURITY_REMEDIATION,
            self.authorization(),
            [],
        )
        self.assertEqual("BLOCKED", blocked["dependency_security_status"])

    def test_exit_condition_records_the_owner_exit(self):
        exit_condition = self.accepted_advisory()["exit_condition"]
        self.assertEqual(rel000.MINIMATCH_KNOWN_ADVISORY_EXIT_CONDITION, exit_condition)
        # X3: Issue #324 stays open until typescript-eslint accepts minimatch 11.
        for fragment in (
            "typescript-eslint release accepts minimatch>=11.0.1",
            "patched minimatch 10.x",
            "SEC-2026-15 (zod) route",
            "When GitHub withdraws GHSA-g3hv-75wg-m249",
            "SEC-2026-10 (braces)",
            "verify a zero audit",
            "retire this accepted known advisory",
            "close Issue #324",
        ):
            self.assertIn(fragment, exit_condition)
        # The X1 exits that no longer apply: 3.x and its dependents, and a narrowing.
        for fragment in ("3.x", "narrows", "eslint-plugin-react"):
            self.assertNotIn(fragment, exit_condition)

    def test_fixture_and_both_workflows_bind_issue_branch_and_remediation(self):
        """While active (until main d933451d) the acceptance bound its branch and Issue #324;
        SEC-2026-18 dropped both bindings when it retired the acceptance."""

        def show(relative: str) -> str:
            return subprocess.check_output(
                ["git", "show", f"{rel000.MINIMATCH_FIX_BASE_SHA}:{relative}"],
                cwd=REPOSITORY_ROOT,
                text=True,
            )

        fixture = json.loads(show("tests/fixtures/rel-000/security-tracking.json"))
        self.assertEqual(38, fixture["issue_number"])
        self.assertEqual({rel000.MINIMATCH_KNOWN_ADVISORY_ID: 324}, fixture["remediation_issues"])
        self.assertEqual(324, fixture["known_advisory_issues"][rel000.MINIMATCH_KNOWN_ADVISORY_ID])
        lines = []
        for name in ("ci.yml", "pr-validation.yml"):
            workflow = show(f".github/workflows/{name}")
            line = [item for item in workflow.splitlines() if "REL000_REMEDIATION_ID:" in item]
            with self.subTest(workflow=name):
                self.assertEqual(1, len(line))
                self.assertIn(
                    "github.head_ref == 'fix/security-2026-16-minimatch-tracked' "
                    "&& 'SEC-2026-16-MINIMATCH-GLOBPARTS-TRACKED'",
                    line[0],
                )
            lines.append(line[0])
        self.assertEqual(lines[0], lines[1])
        # The checkout keeps the known-advisory plumbing, but no longer binds the acceptance.
        fixture = json.loads(
            (REPOSITORY_ROOT / "tests/fixtures/rel-000/security-tracking.json").read_text(
                encoding="utf-8"
            )
        )
        self.assertEqual(38, fixture["issue_number"])
        self.assertEqual(CHECKOUT_REMEDIATION_ISSUES, fixture["remediation_issues"])
        self.assertEqual(CHECKOUT_KNOWN_ADVISORY_ISSUES, fixture["known_advisory_issues"])
        for name in ("ci.yml", "pr-validation.yml"):
            workflow = (REPOSITORY_ROOT / ".github/workflows" / name).read_text(encoding="utf-8")
            with self.subTest(workflow=name, checkout=True):
                self.assertNotIn("fix/security-2026-16-minimatch-tracked", workflow)
                self.assertNotIn(rel000.MINIMATCH_KNOWN_ADVISORY_ID, workflow)
                self.assertIn('data.get("known_advisory_issues", {})', workflow)
                self.assertIn("--known-advisory-input", workflow)

    def test_sanitize_issue_attaches_the_known_advisory_issue(self):
        raw = {
            "number": 324,
            "state": "open",
            "title": rel000.MINIMATCH_KNOWN_ADVISORY_ISSUE_TITLE,
            "html_url": "https://github.com/example/issues/324",
            "updated_at": "2026-10-31T00:00:00Z",
            "body": f"Tracks `{self.ADVISORY}` (CVE-2026-118764) in minimatch 3.1.5 and 10.2.5.",
        }
        tracking = dict(raw, number=38, title="tracking", body="none")
        (self.root / "known.json").write_text(json.dumps(raw), encoding="utf-8")
        (self.root / "tracking.json").write_text(json.dumps(tracking), encoding="utf-8")
        rel000.sanitize_issue(
            self.root / "tracking.json", self.root / "out.json", None, [self.root / "known.json"]
        )
        sanitized = json.loads((self.root / "out.json").read_text(encoding="utf-8"))
        self.assertEqual([self.known_issue(url=raw["html_url"], updated_at=raw["updated_at"])], sanitized["known_advisory_issues"])


class NextSharpSourcemapRemediationPolicyTests(unittest.TestCase):
    """SEC-2026-11: Next.js, Sharp and source-map-js advisories, mirroring SEC-2026-10.

    The same remediation rebinds the braces accepted known advisory (Issue #180): the
    authorized base still carries the 16.3.6 graph, the branch the 16.3.8 graph, and
    Issue #205 cites the braces advisory that Issue #180 keeps tracking.
    """

    ISSUE = "205"
    KNOWN_ADVISORY = "GHSA-vfj7-8cjw-p6xm"

    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-next-sharp-sourcemap-tests-")
        self.root = Path(self.temp.name)
        self.repository_policy_path = (
            REPOSITORY_ROOT / "tools/rel-000/security-remediation-policy.json"
        )
        current_policy = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
        # PR #206 merged, so the authorization is historical; the regression suite replays it
        # as the active authorization it was while the remediation branch was open.
        next_sharp_sourcemap = copy.deepcopy(
            next(
                item
                for item in current_policy["historical_remediations"]
                if item["id"] == rel000.NEXT_SHARP_SOURCEMAP_REMEDIATION_ID
            )
        )
        next_sharp_sourcemap.pop("status", None)
        self.policy_value = copy.deepcopy(current_policy)
        self.policy_value["historical_remediations"] = [
            item
            for item in self.policy_value["historical_remediations"]
            if item["id"] != rel000.NEXT_SHARP_SOURCEMAP_REMEDIATION_ID
        ]
        # The braces acceptance it rebound was active too.
        reactivate_retired_braces(self.policy_value)
        active = self.policy_value["active_remediations"]
        # Its original slot is right after the braces authorization it rebound.
        braces_index = [item["id"] for item in active].index(rel000.BRACES_KNOWN_ADVISORY_ID)
        active.insert(braces_index + 1, next_sharp_sourcemap)
        self.policy_path = self.root / "active-policy.json"
        self.policy_path.write_text(json.dumps(self.policy_value), encoding="utf-8")

    def tearDown(self) -> None:
        self.temp.cleanup()

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def policy(self):
        return rel000.load_remediation_policy(self.policy_path)

    def authorization(self):
        return copy.deepcopy(
            next(
                item
                for item in self.policy_value["active_remediations"]
                if item["id"] == rel000.NEXT_SHARP_SOURCEMAP_REMEDIATION_ID
            )
        )

    def base_file(self, relative: str) -> bytes:
        return subprocess.check_output(
            ["git", "show", f"{self.authorization()['authorized_base_sha']}:{relative}"],
            cwd=REPOSITORY_ROOT,
        )

    def target_file(self, relative: str) -> bytes:
        """The file exactly as PR #206 validated it (validated_target_sha), not the checkout."""

        return subprocess.check_output(
            ["git", "show", f"{self.authorization()['validated_target_sha']}:{relative}"],
            cwd=REPOSITORY_ROOT,
        )

    def dependency_repo(self):
        authorization = self.authorization()
        root = Path(tempfile.mkdtemp(prefix="repo-", dir=self.root))
        files = authorization["required_dependency_files"]
        for relative in files:
            path = root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(self.base_file(relative))
        subprocess.run(["git", "init", "-q"], cwd=root, check=True)
        subprocess.run(
            ["git", "config", "user.email", "rel000@example.invalid"], cwd=root, check=True
        )
        subprocess.run(["git", "config", "user.name", "REL-000 Tests"], cwd=root, check=True)
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "base"], cwd=root, check=True)
        base = subprocess.check_output(
            ["git", "rev-parse", "HEAD"], cwd=root, text=True
        ).strip()
        # Later changes may move the checkout past this graph, so the regression suite
        # replays the exact target that PR #206 validated (validated_target_sha).
        for relative in files:
            (root / relative).write_bytes(self.target_file(relative))
        return root, base, authorization

    def validate_dependency(self, root, base, authorization=None):
        return rel000.validate_dependency_diff(
            root,
            base,
            rel000.SECURITY_REMEDIATION,
            authorization or self.authorization(),
        )

    @staticmethod
    def rewrite(path: Path, old: str, new: str) -> None:
        text = path.read_text(encoding="utf-8")
        assert old in text, old
        path.write_text(text.replace(old, new, 1), encoding="utf-8")

    def policy_with(self, mutate) -> Path:
        value = copy.deepcopy(self.policy_value)
        for item in value["active_remediations"]:
            if item["id"] == rel000.NEXT_SHARP_SOURCEMAP_REMEDIATION_ID:
                mutate(item)
        path = self.root / "policy.json"
        path.write_text(json.dumps(value), encoding="utf-8")
        return path

    @staticmethod
    def real_advisory(
        advisory_id: str,
        package: str,
        severity: str,
        version: str,
        affected: str,
        patched: str,
        direct_or_transitive: str = "transitive",
        path_count: int = 1,
    ):
        return {
            "advisory_id": advisory_id,
            "package": package,
            "installed_versions": [version],
            "severity": severity,
            "affected_range": affected,
            "patched_range": patched,
            "direct_or_transitive": direct_or_transitive,
            "dependency_path_count": path_count,
            "fix_available": True,
            "fix_compatibility": "requires_compatibility_assessment",
        }

    def braces_advisory(self):
        return self.real_advisory(
            self.KNOWN_ADVISORY, "braces", "high", "3.0.3", "<=3.0.3", ">=3.0.4"
        )

    def base_advisories(self):
        """The sanitized pnpm 11.15.1 audit of the authorized base bd588de, field for field."""

        next_range = ">=16.0.0 <16.3.8"
        return [
            self.real_advisory(
                "GHSA-39w2-rjm5-chcv", "next", "low", "16.3.6", next_range, ">=16.3.8", "direct"
            ),
            self.real_advisory(
                "GHSA-3w37-wq28-93x7",
                "next",
                "moderate",
                "16.3.6",
                ">=16.3.0 <16.3.8",
                ">=16.3.8",
                "direct",
            ),
            self.real_advisory(
                "GHSA-4jqv-mc3x-m676", "next", "moderate", "16.3.6", next_range, ">=16.3.8", "direct"
            ),
            self.real_advisory(
                "GHSA-68fv-2mgg-jv7q",
                "source-map-js",
                "high",
                "1.2.1",
                ">=1.0.0 <1.2.2",
                ">=1.2.2",
                path_count=3,
            ),
            self.real_advisory(
                "GHSA-cjq9-62q9-8jv4", "next", "high", "16.3.6", next_range, ">=16.3.8", "direct"
            ),
            self.real_advisory(
                "GHSA-f87g-xv8r-7p7x", "next", "moderate", "16.3.6", next_range, ">=16.3.8", "direct"
            ),
            self.real_advisory(
                "GHSA-mcj8-r9mp-w47p", "next", "moderate", "16.3.6", next_range, ">=16.3.8", "direct"
            ),
            self.braces_advisory(),
            self.real_advisory(
                "GHSA-wq5f-xc86-pv6w", "sharp", "high", "0.35.4", "<0.35.5", ">=0.35.5"
            ),
        ]

    @staticmethod
    def audit(advisories):
        values = copy.deepcopy(advisories)
        totals = {
            key: sum(item["severity"] == key for item in values)
            for key in ("critical", "high", "moderate", "low")
        }
        totals["total"] = len(values)
        return {
            "format_version": "paquetenvia-rel000-audit-v1",
            "command_executed": True,
            "command_exit_code": 1 if values else 0,
            "parse_succeeded": True,
            "totals": totals,
            "affected_packages": sorted({item["package"] for item in values}),
            "advisories": values,
        }

    def known_issue(self, **changes):
        braces = next(
            item
            for item in self.policy_value["active_remediations"]
            if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
        )
        issue = {
            "number": 180,
            "state": "OPEN",
            "title": braces["tracked_issue_title"],
            "url": "https://github.com/example/issues/180",
            "tracked_advisory_ids": [self.KNOWN_ADVISORY.upper()],
        }
        issue.update(changes)
        return issue

    def tracking(self, state="OPEN", tracked=None, known_issues=None):
        authorization = self.authorization()
        # The sanitizer keeps every GHSA in the body, and Issue #205 also cites braces.
        cited = [*authorization["issue_advisories"][self.ISSUE], self.KNOWN_ADVISORY]
        return {
            "number": 205,
            "state": state,
            "title": authorization["tracked_issue_title"],
            "url": "https://github.com/example/issues/205",
            "tracked_advisory_ids": sorted(
                value.upper() for value in (cited if tracked is None else tracked)
            ),
            # CI always attaches the SEC-2026-08 related Issue; SEC-2026-11 ignores it.
            "related_issue": {
                "number": 40,
                "state": "CLOSED",
                "title": "SEC-2026-08: remediate transitive SSH.NET advisory",
                "url": "https://github.com/example/issues/40",
                "tracked_advisory_ids": ["GHSA-Q939-RPR3-3284"],
            },
            "known_advisory_issues": [self.known_issue()] if known_issues is None else known_issues,
        }

    @staticmethod
    def issue5():
        return {
            "number": 5,
            "state": "CLOSED",
            "title": "Sharp historical remediation",
            "url": "https://github.com/example/issues/5",
            "tracked_advisory_ids": [rel000.ISSUE5_ADVISORY],
        }

    def replay_policy(self):
        """The loaded policy with braces bound as it was when PR #206 was validated.

        SEC-2026-14 later rebound the braces path and graph to the lockfile it generated, so
        the replay reads braces on the graph this remediation bound it to: the accepted known
        advisory exactly as the validated target's policy declared it.
        """

        policy = self.policy()
        target_policy = json.loads(self.target_file(rel000.REMEDIATION_POLICY_PATH))
        for item in policy["active_remediations"]:
            if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID:
                item["accepted_known_advisory"] = next(
                    entry["accepted_known_advisory"]
                    for entry in target_policy["active_remediations"]
                    if entry["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
                )
        return policy

    def accepted(self, root, base, tracking=None, remediation=None, base_audit=None):
        return rel000.resolve_accepted_known_advisories(
            root,
            base,
            self.replay_policy(),
            tracking if tracking is not None else self.tracking(),
            base_audit if base_audit is not None else self.audit(self.base_advisories()),
            self.audit([self.braces_advisory()]),
            remediation if remediation is not None else self.authorization(),
        )

    def security(self, tracking=None, base=None, branch=None, accepted=None):
        tracking = tracking if tracking is not None else self.tracking()
        base = base if base is not None else self.audit(self.base_advisories())
        branch = branch if branch is not None else self.audit([self.braces_advisory()])
        if accepted is None:
            root, base_sha, _ = self.dependency_repo()
            accepted = self.accepted(root, base_sha, self.tracking())
        return rel000.validate_issue_and_audit(
            self.issue5(),
            tracking,
            base,
            branch,
            {
                "dependency_diff_against_base": "AUTHORIZED_SECURITY_REMEDIATION",
                "vulnerable_lock_versions": [],
            },
            rel000.SECURITY_REMEDIATION,
            self.authorization(),
            accepted,
        )

    def test_merged_authorization_is_historical_and_not_active(self):
        policy = rel000.load_remediation_policy(self.repository_policy_path)
        historical = {item["id"]: item for item in policy["historical_remediations"]}
        retired = historical[rel000.NEXT_SHARP_SOURCEMAP_REMEDIATION_ID]
        self.assertEqual("MERGED", retired["status"])
        self.assertEqual(
            "b28d2bafe0e1417f5b9f6571df4bf61c464d262a", retired["validated_target_sha"]
        )
        # The policy still loads, so the rebinding and citation stay admitted on the
        # historical entry of this exact ID.
        self.assertEqual(
            rel000.NEXT_SHARP_SOURCEMAP_KNOWN_ADVISORY_BASE_BINDING,
            retired["known_advisory_base_binding"],
        )
        self.assertEqual(
            {self.ISSUE: [self.KNOWN_ADVISORY]}, retired["issue_cited_known_advisories"]
        )
        self.assertNotIn(
            rel000.NEXT_SHARP_SOURCEMAP_REMEDIATION_ID,
            {item["id"] for item in policy["active_remediations"]},
        )
        self.assert_reason(
            "REMEDIATION_ID_NOT_ACTIVE",
            lambda: rel000.resolve_rel000_mode(
                policy,
                "fix/security-2026-11-next-sharp-source-map",
                rel000.NEXT_SHARP_SOURCEMAP_REMEDIATION_ID,
            ),
        )
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(policy, "fix/security-2026-11-next-sharp-source-map"),
        )

    def test_policy_loads_and_mode_requires_exact_branch_id_and_base(self):
        policy = self.policy()
        authorization = self.authorization()
        self.assertEqual(
            "fix/security-2026-11-next-sharp-source-map", authorization["authorized_source_branch"]
        )
        self.assertEqual(
            "bd588de36d2b5888404d483009b693d19d8090c3", authorization["authorized_base_sha"]
        )
        self.assertEqual(
            rel000.SECURITY_REMEDIATION,
            rel000.resolve_rel000_mode(
                policy, authorization["authorized_source_branch"], authorization["id"]
            ),
        )
        self.assertIsNotNone(
            rel000.validate_mode_authorization(
                rel000.SECURITY_REMEDIATION,
                policy,
                authorization["authorized_source_branch"],
                authorization["authorized_base_sha"],
                authorization["id"],
            )
        )
        self.assert_reason(
            "REMEDIATION_ID_REQUIRED",
            lambda: rel000.resolve_rel000_mode(policy, authorization["authorized_source_branch"]),
        )
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(policy, "feature/other", authorization["id"]),
        )

    def test_wrong_base_sha_is_rejected(self):
        authorization = self.authorization()
        self.assert_reason(
            "SECURITY_REMEDIATION_BASE_MISMATCH",
            lambda: rel000.validate_mode_authorization(
                rel000.SECURITY_REMEDIATION,
                self.policy(),
                authorization["authorized_source_branch"],
                "0" * 40,
                authorization["id"],
            ),
        )

    def test_authorization_is_exact_and_tampering_is_rejected(self):
        authorization = self.authorization()
        self.assertEqual(
            authorization["expected_base_advisories"],
            [
                *authorization["issue_advisories"][self.ISSUE],
                *authorization["issue_cited_known_advisories"][self.ISSUE],
            ],
        )
        self.assertEqual(
            {"from": "16.3.6", "to": "16.3.8"},
            authorization["expected_direct_version_changes"]["next"],
        )
        self.assertEqual("16.3.8", authorization["next_first_patched_version"])
        self.assertEqual("0.35.5", authorization["allowed_overrides"]["next@16.3.8>sharp"])
        self.assertEqual("1.2.2", authorization["allowed_overrides"]["source-map-js@<1.2.2"])
        self.assertEqual(40, len(authorization["expected_lock_version_replacements"]))
        self.assertEqual([], authorization["allowed_lock_metadata_additions"])
        mutations = [
            lambda item: item.update(tracked_issue=175),
            lambda item: item.update(tracked_issue_title="SEC-2026-11: something else"),
            lambda item: item["expected_base_advisories"].pop(),
            lambda item: item["issue_advisories"][self.ISSUE].append(self.KNOWN_ADVISORY),
            lambda item: item["issue_cited_known_advisories"].update({self.ISSUE: []}),
            lambda item: item["expected_base_packages"].update({self.KNOWN_ADVISORY: "micromatch"}),
            lambda item: item["expected_base_severities"].update({"GHSA-39w2-rjm5-chcv": "moderate"}),
            lambda item: item["expected_base_totals"].update(high=3, total=8),
            lambda item: item["expected_branch_totals"].update(high=0, total=0),
            lambda item: item["allowed_direct_packages"].append("vitest"),
            lambda item: item["allowed_non_dependency_files"].append("apps/web/next.config.ts"),
            lambda item: item["allowed_non_dependency_files"].remove(
                "tools/security/sharp-runtime-smoke.mjs"
            ),
            lambda item: item["expected_direct_version_changes"]["next"].update(to="16.4.0"),
            lambda item: item.update(next_affected_range=">=16.2.0 <16.3.8"),
            lambda item: item["expected_override_changes"]["next@16.3.6>sharp"].update(to="0.35.4"),
            lambda item: item["expected_override_additions"][0].update(selector="source-map-js@<1.2.3"),
            lambda item: item["allowed_overrides"].update({"source-map-js@<1.2.2": "1.2.1"}),
            lambda item: item["expected_lock_version_replacements"].update(
                {"react": {"from": ["19.2.7"], "to": ["19.2.8"]}}
            ),
            lambda item: item["expected_lock_version_replacements"].pop("@img/sharp-wasm32"),
            lambda item: item["allowed_lock_metadata_additions"].append(
                {"package": "next@16.3.8", "line": "    deprecated: anything"}
            ),
            lambda item: item["known_advisory_base_binding"]["lock_path"].pop(1),
            lambda item: item["known_advisory_base_binding"].update(
                expected_lockfile_sha256="0" * 64
            ),
            lambda item: item["known_advisory_base_binding"].update(
                remediation_id=rel000.WEB_TRANSITIVE_REMEDIATION_ID
            ),
            lambda item: item.update(expected_lockfile_sha256="x"),
            lambda item: item.update(expected_lock_package_count=476),
            lambda item: item.update(related_tracked_issue=40),
            lambda item: item.update(target_sharp_version="0.35.4"),
            lambda item: item.update(manual_lockfile_edits_allowed=True),
        ]
        for mutate in mutations:
            path = self.policy_with(mutate)
            self.assert_reason(
                "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
            )

    def test_rebinding_and_citation_belong_only_to_this_authorization(self):
        authorization = self.authorization()
        for field in ("known_advisory_base_binding", "issue_cited_known_advisories"):
            # A retired authorization of another ID cannot carry them either.
            for target in (
                rel000.WEB_TRANSITIVE_REMEDIATION_ID,
                rel000.BRACES_KNOWN_ADVISORY_ID,
                rel000.NEXT_OG_CRITICAL_REMEDIATION_ID,
            ):
                with self.subTest(field=field, target=target):
                    value = copy.deepcopy(self.policy_value)
                    for item in [*value["historical_remediations"], *value["active_remediations"]]:
                        if item["id"] == target:
                            item[field] = copy.deepcopy(authorization[field])
                    path = self.root / "policy.json"
                    path.write_text(json.dumps(value), encoding="utf-8")
                    self.assert_reason(
                        "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                    )

    def test_exact_generated_dependency_graph_is_accepted(self):
        root, base, authorization = self.dependency_repo()
        result = self.validate_dependency(root, base, authorization)
        self.assertEqual("AUTHORIZED_SECURITY_REMEDIATION", result["dependency_diff_against_base"])
        self.assertEqual(
            ["apps/web/package.json", "apps/web/pnpm-lock.yaml", "apps/web/pnpm-workspace.yaml"],
            result["changed_dependency_files"],
        )
        self.assertEqual(475, result["lock_package_count"])
        self.assertEqual(authorization["expected_lockfile_sha256"], result["lockfile_sha256"])
        self.assertEqual("next@16.3.8>sharp", result["sharp_override_selector"])
        self.assertEqual("0.35.5", result["sharp_override_version"])
        self.assertEqual(["1.2.2"], result["source_map_js_versions"])

    def test_previous_next_version_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        path = root / "apps/web/package.json"
        value = json.loads(path.read_text(encoding="utf-8"))
        value["dependencies"]["next"] = "16.3.7"
        value["devDependencies"]["eslint-config-next"] = "16.3.7"
        path.write_text(json.dumps(value), encoding="utf-8")
        self.assert_reason(
            "SECURITY_REMEDIATION_VERSION_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_prerelease_next_version_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        path = root / "apps/web/package.json"
        value = json.loads(path.read_text(encoding="utf-8"))
        value["dependencies"]["next"] = "16.3.8-canary.0"
        value["devDependencies"]["eslint-config-next"] = "16.3.8-canary.0"
        path.write_text(json.dumps(value), encoding="utf-8")
        self.assert_reason(
            "PRERELEASE_DEPENDENCY_REJECTED",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_next_and_eslint_config_alignment_is_required(self):
        root, base, authorization = self.dependency_repo()
        path = root / "apps/web/package.json"
        value = json.loads(path.read_text(encoding="utf-8"))
        value["devDependencies"]["eslint-config-next"] = "16.3.6"
        path.write_text(json.dumps(value), encoding="utf-8")
        self.assert_reason(
            "NEXT_DEPENDENCY_ALIGNMENT_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_unauthorized_package_manifest_drift_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        path = root / "apps/web/package.json"
        value = json.loads(path.read_text(encoding="utf-8"))
        value["devDependencies"]["vitest"] = "4.1.12"
        path.write_text(json.dumps(value), encoding="utf-8")
        self.assert_reason(
            "UNAUTHORIZED_DEPENDENCY_MANIFEST_CHANGE",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_file_outside_allowlist_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        (root / "apps/web/next.config.ts").write_text("export default {};\n", encoding="utf-8")
        self.assert_reason(
            "SECURITY_REMEDIATION_FILE_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_override_drift_is_rejected(self):
        source_map = '  "source-map-js@<1.2.2": 1.2.2\n'
        sharp = '  "next@16.3.8>sharp": 0.35.5\n'
        for old, new in (
            # The Sharp edge keeps the vulnerable 0.35.4.
            ('"next@16.3.8>sharp": 0.35.5', '"next@16.3.8>sharp": 0.35.4'),
            # The source-map-js override is widened, dropped or moved after the Sharp edge.
            ('"source-map-js@<1.2.2": 1.2.2', '"source-map-js@<1.2.3": 1.2.3'),
            (source_map, ""),
            (source_map + sharp, sharp + source_map),
            ("  postcss: 8.5.23\n", "  postcss: 8.5.23\n  \"react@<19.2.8\": 19.2.8\n"),
        ):
            with self.subTest(old=old):
                root, base, authorization = self.dependency_repo()
                self.rewrite(root / "apps/web/pnpm-workspace.yaml", old, new)
                self.assert_reason(
                    "SECURITY_REMEDIATION_OVERRIDE_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )

    def test_lock_change_outside_the_authorized_graph_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        # Any package outside next/@next/*/eslint-config-next/sharp/@img/*/source-map-js
        # is pinned to its base bytes.
        self.rewrite(
            root / "apps/web/pnpm-lock.yaml", "\n  react@19.2.7:\n", "\n  react@19.2.8:\n"
        )
        failure = self.assert_reason(
            "LOCKFILE_GRAPH_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )
        self.assertEqual("react@19.2.8", failure.details["package"])

    def test_unrelated_packages_sharing_a_moved_version_keep_their_base_bytes(self):
        base_lock = self.base_file("apps/web/pnpm-lock.yaml").decode("utf-8")
        for key in ("define-properties@1.2.1", "array.prototype.flat@1.3.3"):
            self.assertIn(f"\n  {key}:\n", base_lock)
        for old, new in (
            ("\n  define-properties@1.2.1:\n", "\n  define-properties@1.2.2:\n"),
            ("      define-properties: 1.2.1\n", "      define-properties: 1.2.2\n"),
            ("\n  array.prototype.flat@1.3.3:\n", "\n  array.prototype.flat@1.3.4:\n"),
        ):
            with self.subTest(old=old):
                root, base, authorization = self.dependency_repo()
                self.rewrite(root / "apps/web/pnpm-lock.yaml", old, new)
                self.assert_reason(
                    "LOCKFILE_GRAPH_SCOPE_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )

    def test_integrity_change_of_an_unmoved_package_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        path = root / "apps/web/pnpm-lock.yaml"
        text = path.read_text(encoding="utf-8")
        marker = "\n  react@19.2.7:\n    resolution: {integrity: sha512-"
        start = text.index(marker) + len(marker)
        path.write_text(
            text[:start] + ("B" if text[start] != "B" else "C") + text[start + 1 :],
            encoding="utf-8",
        )
        self.assert_reason(
            "LOCKFILE_GRAPH_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_no_lock_metadata_change_is_admitted(self):
        line = rel000.NEXT_OG_ESLINT_DEPRECATION
        for old, new in (
            # A new deprecation notice, even on a moved package, is outside the graph.
            ("\n  next@16.3.8:\n", "\n  next@16.3.8:\n    deprecated: anything\n"),
            # The base eslint notice stays exactly where it was.
            (line + "\n", ""),
        ):
            with self.subTest(old=old):
                root, base, authorization = self.dependency_repo()
                self.rewrite(root / "apps/web/pnpm-lock.yaml", old, new)
                self.assert_reason(
                    "LOCKFILE_GRAPH_SCOPE_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )

    def test_generated_lockfile_drift_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        path = root / "apps/web/pnpm-lock.yaml"
        path.write_bytes(path.read_bytes() + b"\n")
        self.assert_reason(
            "LOCKFILE_GRAPH_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )
        root, base, authorization = self.dependency_repo()
        authorization["expected_lockfile_sha256"] = "0" * 64
        self.assert_reason(
            "LOCKFILE_GENERATED_GRAPH_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_vulnerable_sharp_or_source_map_js_cannot_be_retained(self):
        for package, old, new in (
            ("source-map-js", "1.2.2", "1.2.1"),
            ("sharp", "0.35.5", "0.35.4"),
        ):
            with self.subTest(package=package):
                root, base, authorization = self.dependency_repo()
                path = root / "apps/web/pnpm-lock.yaml"
                text = path.read_text(encoding="utf-8")
                path.write_text(
                    text.replace(f"  {package}@{old}", f"  {package}@{new}").replace(
                        f"      {package}: {old}", f"      {package}: {new}"
                    ),
                    encoding="utf-8",
                )
                self.assert_reason(
                    "LOCKFILE_GRAPH_SCOPE_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )

    def test_new_lock_override_must_precede_the_sharp_edge(self):
        root, base, authorization = self.dependency_repo()
        self.rewrite(
            root / "apps/web/pnpm-lock.yaml",
            "  source-map-js@<1.2.2: 1.2.2\n  next@16.3.8>sharp: 0.35.5\n",
            "  next@16.3.8>sharp: 0.35.5\n  source-map-js@<1.2.2: 1.2.2\n",
        )
        self.assert_reason(
            "LOCKFILE_GRAPH_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_base_lockfile_must_be_the_authorized_vulnerable_graph(self):
        authorization = self.authorization()
        base_lock = self.base_file("apps/web/pnpm-lock.yaml").decode("utf-8")
        lock = self.target_file("apps/web/pnpm-lock.yaml").decode("utf-8")
        rel000.validate_next_sharp_sourcemap_exact_lock_graph(base_lock, lock, authorization)
        for old, new in (
            ("\n  source-map-js@1.2.1:\n", "\n  source-map-js@1.2.0:\n"),
            (
                "  next@16.3.6>sharp: 0.35.4\n",
                "  source-map-js@<1.2.2: 1.2.2\n  next@16.3.6>sharp: 0.35.4\n",
            ),
        ):
            with self.subTest(old=old):
                self.assertIn(old, base_lock)
                self.assert_reason(
                    "BASE_LOCK_GRAPH_UNEXPECTED",
                    lambda: rel000.validate_next_sharp_sourcemap_exact_lock_graph(
                        base_lock.replace(old, new, 1), lock, authorization
                    ),
                )

    def test_real_audits_and_issues_are_pending_merge_with_braces_accepted(self):
        authorization = self.authorization()
        result = self.security()
        self.assertEqual(rel000.SECURITY_REMEDIATION, result["mode"])
        self.assertEqual("REMEDIATED_PENDING_MERGE", result["dependency_security_status"])
        self.assertEqual(
            "BLOCKED_BY_SECURITY_REMEDIATION_MERGE_AND_OWNER_DECISION",
            result["release_candidate_status"],
        )
        self.assertEqual(
            [
                ("Issue #5", "CLOSED", 1, "REMEDIATED"),
                ("Issue #205", "OPEN", 8, "REMEDIATED_PENDING_MERGE"),
                ("Issue #180", "OPEN", 1, "ACCEPTED_KNOWN_ADVISORY"),
            ],
            [
                (item["id"], item["state"], item["tracked_advisories"], item["remediation_status"])
                for item in result["known_security_issues"]
            ],
        )
        self.assertEqual([self.KNOWN_ADVISORY], result["remaining_advisory_ids"])
        self.assertEqual(
            sorted(authorization["issue_advisories"][self.ISSUE]), result["removed_advisory_ids"]
        )
        self.assertEqual(
            {"Issue #205"}, {item["tracking_issue"] for item in result["remediated_advisories"]}
        )
        self.assertEqual("Issue #180", result["dependency_advisories"][0]["tracking_issue"])
        self.assertEqual(
            [
                {
                    "advisory_id": self.KNOWN_ADVISORY,
                    "package": "braces",
                    "severity": "high",
                    "dependency_scope": "dev",
                    "tracking_issue": "Issue #180",
                    "remediation_id": rel000.BRACES_KNOWN_ADVISORY_ID,
                    "lockfile_sha256": authorization["expected_lockfile_sha256"],
                }
            ],
            result["accepted_known_advisories"],
        )
        self.assertEqual(
            {"total": 1, "critical": 0, "high": 1, "moderate": 0, "low": 0},
            result["branch_totals"],
        )
        rel000.assert_redacted(result["accepted_known_advisories"])

    def test_retained_advisory_is_rejected_or_blocks(self):
        sharp = self.base_advisories()[-1]
        self.assert_reason(
            "BRANCH_AUDIT_NOT_ZERO",
            lambda: self.security(branch=self.audit([self.braces_advisory(), sharp])),
        )
        # A retained advisory that replaces braces in the totals still blocks the gate.
        self.assertEqual(
            "BLOCKED", self.security(branch=self.audit([sharp]))["dependency_security_status"]
        )

    def test_base_audit_must_match_the_authorized_baseline(self):
        self.assert_reason(
            "BASE_AUDIT_UNEXPECTED",
            lambda: self.security(base=self.audit(self.base_advisories()[:-1])),
        )

    def test_base_severity_drift_is_rejected(self):
        advisories = self.base_advisories()
        by_id = {item["advisory_id"]: item for item in advisories}
        # Swapping two severities keeps every total, so only the exact mapping catches it.
        by_id["GHSA-cjq9-62q9-8jv4"]["severity"] = "moderate"
        by_id["GHSA-3w37-wq28-93x7"]["severity"] = "high"
        self.assert_reason(
            "BASE_ADVISORY_SEVERITIES_UNEXPECTED",
            lambda: self.security(base=self.audit(advisories)),
        )

    def test_tracking_issue_must_be_open_and_exact(self):
        self.assert_reason(
            "ADDITIONAL_SECURITY_ISSUE_STATE_INVALID",
            lambda: self.security(tracking=self.tracking(state="CLOSED")),
        )
        tracked = self.authorization()["issue_advisories"][self.ISSUE]
        for ids in (
            tracked,
            [*tracked[1:], self.KNOWN_ADVISORY],
            [*tracked, self.KNOWN_ADVISORY, "GHSA-aaaa-bbbb-cccc"],
        ):
            with self.subTest(ids=ids):
                self.assert_reason(
                    "ADDITIONAL_SECURITY_TRACKING_INVALID",
                    lambda: self.security(tracking=self.tracking(tracked=ids)),
                )

    def test_cited_braces_advisory_must_stay_accepted_under_issue_180(self):
        failure = self.assert_reason(
            "ADDITIONAL_SECURITY_TRACKING_INVALID", lambda: self.security(accepted=[])
        )
        self.assertEqual([self.KNOWN_ADVISORY.lower()], failure.details["advisories"])
        root, base, _ = self.dependency_repo()
        self.assert_reason(
            "KNOWN_ADVISORY_ISSUE_STATE_INVALID",
            lambda: self.accepted(
                root, base, self.tracking(known_issues=[self.known_issue(state="CLOSED")])
            ),
        )

    def test_base_binding_reads_the_16_3_6_graph_only_in_this_remediation(self):
        root, base, authorization = self.dependency_repo()
        accepted = self.accepted(root, base)
        self.assertEqual([rel000.BRACES_KNOWN_ADVISORY_ID], [item["remediation_id"] for item in accepted])
        self.assertEqual(authorization["expected_lockfile_sha256"], accepted[0]["lockfile_sha256"])
        braces = next(
            item
            for item in self.policy_value["active_remediations"]
            if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
        )
        # Normal mode and any other remediation read the base against the rebound graph.
        for remediation in ({}, braces):
            with self.subTest(remediation=remediation.get("id")):
                self.assert_reason(
                    "KNOWN_ADVISORY_LOCK_PATH_INVALID",
                    lambda: self.accepted(root, base, remediation=remediation),
                )
        tampered = copy.deepcopy(authorization)
        tampered["known_advisory_base_binding"]["expected_lockfile_sha256"] = "0" * 64
        self.assert_reason(
            "KNOWN_ADVISORY_LOCK_GRAPH_CHANGED",
            lambda: self.accepted(root, base, remediation=tampered),
        )
        tampered = copy.deepcopy(authorization)
        tampered["known_advisory_base_binding"]["advisory_id"] = "GHSA-aaaa-bbbb-cccc"
        self.assert_reason(
            "KNOWN_ADVISORY_LOCK_GRAPH_CHANGED",
            lambda: self.accepted(root, base, remediation=tampered),
        )
        # The branch can never keep the 16.3.6 graph: it is read against the rebound graph.
        (root / "apps/web/pnpm-lock.yaml").write_bytes(self.base_file("apps/web/pnpm-lock.yaml"))
        self.assert_reason(
            "KNOWN_ADVISORY_LOCK_PATH_INVALID", lambda: self.accepted(root, base)
        )

    def test_tested_base_policy_predating_the_rebinding_still_loads(self):
        authorization = self.authorization()
        base_policy = json.loads(self.base_file(rel000.REMEDIATION_POLICY_PATH))
        self.assertNotIn(
            rel000.NEXT_SHARP_SOURCEMAP_REMEDIATION_ID,
            {item["id"] for item in base_policy["active_remediations"]},
        )
        self.assertEqual(
            ["AUTH-001-OIDC", "ADP-001-AZURE"],
            [
                item["id"]
                for item in rel000.load_base_dependency_admissions(
                    REPOSITORY_ROOT, authorization["authorized_base_sha"]
                )
            ],
        )
        # The tree under test must carry the rebound graph; only a tested base may not.
        self.assert_reason(
            "REMEDIATION_POLICY_INVALID",
            lambda: rel000.validate_remediation_policy(copy.deepcopy(base_policy)),
        )
        rel000.validate_remediation_policy(copy.deepcopy(self.policy_value), base_policy=True)
        # Retired, the authorization still counts: a tested base that records SEC-2026-11 as
        # MERGED while braces is still active (every base after this retirement and before the
        # braces retirement) loads only with the rebound graph. The committed policy, with both
        # retired, loads too.
        rel000.validate_remediation_policy(
            json.loads(self.repository_policy_path.read_text(encoding="utf-8")), base_policy=True
        )
        retired_policy = json.loads(
            policy_before_braces_retirement(self.root).read_text(encoding="utf-8")
        )
        rel000.validate_remediation_policy(copy.deepcopy(retired_policy), base_policy=True)

        def braces(value):
            return next(
                item
                for item in value["active_remediations"]
                if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
            )["accepted_known_advisory"]

        with_remediation = copy.deepcopy(base_policy)
        with_remediation["active_remediations"].append(copy.deepcopy(authorization))
        mutations = {
            "other path": lambda value: braces(value)["lock_path"].pop(1),
            "other hash": lambda value: braces(value).update(expected_lockfile_sha256="0" * 64),
            "rebound path on an older base": lambda value: braces(value).update(
                lock_path=rel000.BRACES_KNOWN_ADVISORY["lock_path"]
            ),
        }
        for label, mutate in mutations.items():
            with self.subTest(case=label):
                value = copy.deepcopy(base_policy)
                mutate(value)
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID",
                    lambda: rel000.validate_remediation_policy(value, base_policy=True),
                )
        with self.subTest(case="old path beside the rebinding authorization"):
            self.assert_reason(
                "REMEDIATION_POLICY_INVALID",
                lambda: rel000.validate_remediation_policy(with_remediation, base_policy=True),
            )
        with self.subTest(case="old graph beside the retired rebinding authorization"):
            old_graph = rel000.NEXT_SHARP_SOURCEMAP_KNOWN_ADVISORY_BASE_BINDING
            value = copy.deepcopy(retired_policy)
            braces(value).update(
                lock_path=copy.deepcopy(old_graph["lock_path"]),
                expected_lockfile_sha256=old_graph["expected_lockfile_sha256"],
            )
            self.assert_reason(
                "REMEDIATION_POLICY_INVALID",
                lambda: rel000.validate_remediation_policy(value, base_policy=True),
            )

    def test_sharp_runtime_smoke_requires_the_0_35_5_target(self):
        authorization = self.authorization()

        def smoke(version):
            return {
                "result": "SHARP_RUNTIME_SMOKE_PASSED",
                "sharp_version": version,
                "dependency_parent": "next",
                "node_version": "24.13.0",
                "platform": "linux",
                "architecture": "x64",
                "output_format": "png",
                "output_bytes": 95,
            }

        result = rel000.validate_sharp_runtime_smoke(
            smoke("0.35.5"), rel000.SECURITY_REMEDIATION, authorization
        )
        self.assertEqual(("PASSED", "0.35.5"), (result["status"], result["sharp_version"]))
        self.assert_reason(
            "SHARP_RUNTIME_SMOKE_VERSION_INVALID",
            lambda: rel000.validate_sharp_runtime_smoke(
                smoke("0.35.4"), rel000.SECURITY_REMEDIATION, authorization
            ),
        )

    def test_fixture_and_both_workflows_bind_issue_branch_and_remediation(self):
        # The retirement removed this binding from the checkout (see the web-transitive
        # binding test); the tree PR #206 validated (validated_target_sha) carried it in the
        # fixture and in both workflows.
        fixture = json.loads(self.target_file("tests/fixtures/rel-000/security-tracking.json"))
        self.assertEqual(
            205, fixture["remediation_issues"][rel000.NEXT_SHARP_SOURCEMAP_REMEDIATION_ID]
        )
        self.assertEqual(
            {rel000.BRACES_KNOWN_ADVISORY_ID: 180}, fixture["known_advisory_issues"]
        )
        for name in ("ci.yml", "pr-validation.yml"):
            workflow = self.target_file(f".github/workflows/{name}").decode("utf-8")
            with self.subTest(workflow=name):
                self.assertIn(
                    "github.head_ref == 'fix/security-2026-11-next-sharp-source-map' "
                    "&& 'SEC-2026-11-NEXT-SHARP-SOURCEMAP'",
                    workflow,
                )


class ViteRemediationPolicyTests(unittest.TestCase):
    """SEC-2026-14: the vite 8.1.5, @vitest/mocker 4.1.11 and next 16.3.8 advisories.

    The owner admitted an exact table (2026-10-21/22, "Remediar con la tabla", "Incluir los
    3", "Agregar vitest 4.1.12" and "Sumar next 16.4.1"): vite 8.1.5 -> 8.1.6 (transitive
    through vitest); vitest 4.1.11 -> 4.1.12 and the seven @vitest/* packages it pins; next
    and eslint-config-next 16.3.8 -> 16.4.1 and the ten @next/* packages; the Sharp edge
    renamed to next@16.4.1>sharp with Sharp unchanged at 0.35.5. No new package. Nine
    advisories: five on vite, two on @vitest/mocker, two on next. The regenerated lockfile
    moves the braces accepted known advisory (Issue #180) to eslint-config-next 16.4.1, so the
    same remediation rebinds its path heads and hash, as SEC-2026-11 did: its authorized base
    still carries the previous graph.
    """

    ISSUE = "304"
    KNOWN_ADVISORY = "GHSA-vfj7-8cjw-p6xm"
    ADVISORIES = (
        "GHSA-698v-4r3x-3vcv",
        "GHSA-587h-7wmj-h5pm",
        "GHSA-r825-w8mm-5pxw",
        "GHSA-rq7h-c2jc-7f22",
        "GHSA-9jrq-w75r-8gcw",
        "GHSA-xp26-3454-mjgp",
        "GHSA-qxg6-89mg-rqv8",
        "GHSA-p3m5-59mp-jv5r",
        "GHSA-2464-fhr4-w9xw",
    )
    LOCK = "apps/web/pnpm-lock.yaml"
    MANIFEST = "apps/web/package.json"
    WORKSPACE = "apps/web/pnpm-workspace.yaml"
    VITEST_FAMILY = (
        "vitest",
        "@vitest/expect",
        "@vitest/mocker",
        "@vitest/pretty-format",
        "@vitest/runner",
        "@vitest/snapshot",
        "@vitest/spy",
        "@vitest/utils",
    )
    NEXT_FAMILY = (
        "next",
        "eslint-config-next",
        "@next/env",
        "@next/eslint-plugin-next",
        "@next/swc-darwin-arm64",
        "@next/swc-darwin-x64",
        "@next/swc-linux-arm64-gnu",
        "@next/swc-linux-arm64-musl",
        "@next/swc-linux-x64-gnu",
        "@next/swc-linux-x64-musl",
        "@next/swc-win32-arm64-msvc",
        "@next/swc-win32-x64-msvc",
    )

    VALIDATED_HEAD = "325f2bbc7fb74d38585dec429da0ecd74e2137c0"

    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-vite-tests-")
        self.root = Path(self.temp.name)
        self.repository_policy_path = REPOSITORY_ROOT / rel000.REMEDIATION_POLICY_PATH
        current_policy = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
        # PR #305 merged, so the authorization is historical; the regression suite replays it
        # as the active authorization it was while the remediation branch was open.
        vite = copy.deepcopy(
            next(
                item
                for item in current_policy["historical_remediations"]
                if item["id"] == rel000.VITE_REMEDIATION_ID
            )
        )
        for field in ("status", "validated_target_sha", "tracked_pull_request"):
            vite.pop(field, None)
        self.policy_value = copy.deepcopy(current_policy)
        self.policy_value["historical_remediations"] = [
            item
            for item in self.policy_value["historical_remediations"]
            if item["id"] != rel000.VITE_REMEDIATION_ID
        ]
        # The braces acceptance was active too, and its original slot was the last active
        # authorization.
        reactivate_retired_braces(self.policy_value)
        self.policy_value["active_remediations"].append(vite)
        self.policy_path = self.root / "active-policy.json"
        self.policy_path.write_text(json.dumps(self.policy_value), encoding="utf-8")

    def tearDown(self) -> None:
        self.temp.cleanup()

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def policy(self):
        return rel000.load_remediation_policy(self.policy_path)

    def authorization(self):
        return copy.deepcopy(
            next(
                item
                for item in self.policy_value["active_remediations"]
                if item["id"] == rel000.VITE_REMEDIATION_ID
            )
        )

    def target_braces_advisory(self) -> dict[str, Any]:
        """The braces accepted known advisory exactly as the validated target declared it.

        SEC-2026-15 later rebound its hash to the lockfile it generated, so the replay reads
        braces on the graph this remediation bound it to, as the SEC-2026-11 replay does.
        """

        target_policy = json.loads(self.target_file(rel000.REMEDIATION_POLICY_PATH))
        return copy.deepcopy(
            next(
                entry["accepted_known_advisory"]
                for entry in target_policy["active_remediations"]
                if entry["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
            )
        )

    def braces(self):
        braces = copy.deepcopy(
            next(
                item
                for item in self.policy_value["active_remediations"]
                if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
            )
        )
        braces["accepted_known_advisory"] = self.target_braces_advisory()
        return braces

    def replay_policy(self):
        """The loaded policy with braces bound as it was when PR #305 was validated."""

        policy = self.policy()
        for item in policy["active_remediations"]:
            if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID:
                item["accepted_known_advisory"] = self.target_braces_advisory()
        return policy

    def base_file(self, relative: str) -> bytes:
        return subprocess.check_output(
            ["git", "show", f"{self.authorization()['authorized_base_sha']}:{relative}"],
            cwd=REPOSITORY_ROOT,
        )

    def retired(self) -> dict[str, Any]:
        policy = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
        return next(
            item
            for item in policy["historical_remediations"]
            if item["id"] == rel000.VITE_REMEDIATION_ID
        )

    def target_file(self, relative: str) -> bytes:
        """The file exactly as it merged (validated_target_sha), not the checkout.

        Later changes may move the checkout past this graph, so the regression suite replays
        the merge commit, whose tree is the head Foundation CI passed 13/13 on.
        """

        return subprocess.check_output(
            ["git", "show", f"{self.retired()['validated_target_sha']}:{relative}"],
            cwd=REPOSITORY_ROOT,
        )

    def dependency_repo(self):
        """A repository at the authorized base web files, then the remediation's three files."""

        authorization = self.authorization()
        root = Path(tempfile.mkdtemp(prefix="repo-", dir=self.root))
        for relative in (self.LOCK, self.MANIFEST, self.WORKSPACE):
            path = root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(self.base_file(relative))
        subprocess.run(["git", "init", "-q"], cwd=root, check=True)
        subprocess.run(
            ["git", "config", "user.email", "rel000@example.invalid"], cwd=root, check=True
        )
        subprocess.run(["git", "config", "user.name", "REL-000 Tests"], cwd=root, check=True)
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "base"], cwd=root, check=True)
        base = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        for relative in authorization["required_dependency_files"]:
            (root / relative).write_bytes(self.target_file(relative))
        return root, base, authorization

    def validate_dependency(self, root, base, authorization=None):
        return rel000.validate_dependency_diff(
            root,
            base,
            rel000.SECURITY_REMEDIATION,
            authorization or self.authorization(),
        )

    @staticmethod
    def rewrite(path: Path, old: str, new: str, count: int = 1) -> None:
        text = path.read_text(encoding="utf-8")
        assert old in text, old
        path.write_text(text.replace(old, new, count), encoding="utf-8")

    def policy_with(self, mutate) -> Path:
        value = copy.deepcopy(self.policy_value)
        for item in value["active_remediations"]:
            if item["id"] == rel000.VITE_REMEDIATION_ID:
                mutate(item)
        path = self.root / "policy.json"
        path.write_text(json.dumps(value), encoding="utf-8")
        return path

    @staticmethod
    def advisory(advisory_id, package, severity, version, affected, patched, paths, direct=False):
        """One advisory exactly as sanitize-audit records the base finding."""

        return {
            "advisory_id": advisory_id,
            "package": package,
            "installed_versions": [version],
            "severity": severity,
            "affected_range": affected,
            "patched_range": patched,
            "direct_or_transitive": "direct" if direct else "transitive",
            "dependency_path_count": paths,
            "fix_available": True,
            "fix_compatibility": "requires_compatibility_assessment",
        }

    def vite_advisory(self, advisory_id: str, severity: str):
        return self.advisory(
            advisory_id, "vite", severity, "8.1.5", ">=8.0.0 <=8.1.5", ">=8.1.6", 2
        )

    def mocker_advisory(self, advisory_id: str, affected: str):
        return self.advisory(
            advisory_id, "@vitest/mocker", "moderate", "4.1.11", affected, ">=4.1.12", 1
        )

    def next_advisory(self, advisory_id: str, severity: str):
        return self.advisory(
            advisory_id, "next", severity, "16.3.8", ">=16.0.0 <=16.4.0", ">=16.4.1", 1, True
        )

    def braces_advisory(self):
        return self.advisory(
            self.KNOWN_ADVISORY, "braces", "high", "3.0.3", "<=3.0.3", ">=3.0.4", 1
        )

    def base_advisories(self):
        """The sanitized pnpm 11.15.1 audit of the authorized base c84ef92, field for field.

        npm's audit data listed the two next advisories a few hours after the owner admitted
        them (osv.dev already did); the base audit then has all ten.
        """

        return [
            self.next_advisory("GHSA-2464-fhr4-w9xw", "critical"),
            self.vite_advisory("GHSA-587h-7wmj-h5pm", "high"),
            self.vite_advisory("GHSA-698v-4r3x-3vcv", "moderate"),
            self.vite_advisory("GHSA-9jrq-w75r-8gcw", "low"),
            self.next_advisory("GHSA-p3m5-59mp-jv5r", "high"),
            self.mocker_advisory("GHSA-qxg6-89mg-rqv8", ">=2.1.0-beta.7 <4.1.12"),
            self.vite_advisory("GHSA-r825-w8mm-5pxw", "moderate"),
            self.vite_advisory("GHSA-rq7h-c2jc-7f22", "moderate"),
            self.braces_advisory(),
            self.mocker_advisory("GHSA-xp26-3454-mjgp", ">=4.1.11 <4.1.12"),
        ]

    @staticmethod
    def audit(advisories):
        values = copy.deepcopy(advisories)
        totals = {
            key: sum(item["severity"] == key for item in values)
            for key in ("critical", "high", "moderate", "low")
        }
        totals["total"] = len(values)
        return {
            "format_version": "paquetenvia-rel000-audit-v1",
            "command_executed": True,
            "command_exit_code": 1 if values else 0,
            "parse_succeeded": True,
            "totals": totals,
            "affected_packages": sorted({item["package"] for item in values}),
            "advisories": values,
        }

    def known_issue(self, **changes):
        issue = {
            "number": 180,
            "state": "OPEN",
            "title": self.braces()["tracked_issue_title"],
            "url": "https://github.com/example/issues/180",
            "tracked_advisory_ids": [self.KNOWN_ADVISORY.upper()],
        }
        issue.update(changes)
        return issue

    def tracking(self, state="OPEN", tracked=None, known_issues=None):
        authorization = self.authorization()
        return {
            "number": 304,
            "state": state,
            "title": authorization["tracked_issue_title"],
            "url": "https://github.com/example/issues/304",
            "tracked_advisory_ids": sorted(
                value.upper()
                for value in (
                    authorization["issue_advisories"][self.ISSUE] if tracked is None else tracked
                )
            ),
            # CI always attaches the SEC-2026-08 related Issue; SEC-2026-14 ignores it.
            "related_issue": {
                "number": 40,
                "state": "CLOSED",
                "title": "SEC-2026-08: remediate transitive SSH.NET advisory",
                "url": "https://github.com/example/issues/40",
                "tracked_advisory_ids": ["GHSA-Q939-RPR3-3284"],
            },
            "known_advisory_issues": [self.known_issue()] if known_issues is None else known_issues,
        }

    @staticmethod
    def issue5():
        return {
            "number": 5,
            "state": "CLOSED",
            "title": "Sharp historical remediation",
            "url": "https://github.com/example/issues/5",
            "tracked_advisory_ids": [rel000.ISSUE5_ADVISORY],
        }

    def accepted(self, root, base, tracking=None, remediation=None):
        return rel000.resolve_accepted_known_advisories(
            root,
            base,
            self.replay_policy(),
            tracking if tracking is not None else self.tracking(),
            self.audit(self.base_advisories()),
            self.audit([self.braces_advisory()]),
            remediation if remediation is not None else self.authorization(),
        )

    def security(self, tracking=None, base=None, branch=None, accepted=None, authorization=None):
        tracking = tracking if tracking is not None else self.tracking()
        base = base if base is not None else self.audit(self.base_advisories())
        branch = branch if branch is not None else self.audit([self.braces_advisory()])
        if accepted is None:
            root, base_sha, _ = self.dependency_repo()
            accepted = self.accepted(root, base_sha)
        return rel000.validate_issue_and_audit(
            self.issue5(),
            tracking,
            base,
            branch,
            {
                "dependency_diff_against_base": "AUTHORIZED_SECURITY_REMEDIATION",
                "vulnerable_lock_versions": [],
            },
            rel000.SECURITY_REMEDIATION,
            authorization or self.authorization(),
            accepted,
        )

    def test_merged_authorization_is_historical_and_not_active(self):
        policy = rel000.load_remediation_policy(self.repository_policy_path)
        retired = {item["id"]: item for item in policy["historical_remediations"]}[
            rel000.VITE_REMEDIATION_ID
        ]
        self.assertEqual("MERGED", retired["status"])
        self.assertEqual(305, retired["tracked_pull_request"])
        # The merge commit of PR #305 on main; its tree is the head Foundation CI passed
        # 13/13 on.
        self.assertEqual(
            "059e2e9d3067663e76c37d2e619938ce2f1bc67a", retired["validated_target_sha"]
        )
        self.assertEqual(
            *(
                subprocess.check_output(
                    ["git", "rev-parse", f"{commit}^{{tree}}"], cwd=REPOSITORY_ROOT, text=True
                ).strip()
                for commit in (retired["validated_target_sha"], self.VALIDATED_HEAD)
            )
        )
        # The policy still loads, so the exact table, metadata lines and braces base binding
        # stay declared on the historical entry of this id.
        self.assertEqual(
            rel000.VITE_LOCK_VERSION_REPLACEMENTS, retired["expected_lock_version_replacements"]
        )
        self.assertEqual(
            rel000.VITE_LOCK_METADATA_CHANGES, retired["expected_lock_metadata_changes"]
        )
        self.assertEqual(
            rel000.VITE_KNOWN_ADVISORY_BASE_BINDING, retired["known_advisory_base_binding"]
        )
        self.assertNotIn(
            rel000.VITE_REMEDIATION_ID, {item["id"] for item in policy["active_remediations"]}
        )
        self.assert_reason(
            "REMEDIATION_ID_NOT_ACTIVE",
            lambda: rel000.resolve_rel000_mode(
                policy, "fix/security-2026-14-vite", rel000.VITE_REMEDIATION_ID
            ),
        )
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(policy, "fix/security-2026-14-vite"),
        )
        # Retired with another binding or other metadata lines, the policy no longer loads.
        for field, mutate in (
            (
                "known_advisory_base_binding",
                lambda item: item["known_advisory_base_binding"].update(
                    expected_lockfile_sha256="0" * 64
                ),
            ),
            ("expected_lock_metadata_changes", lambda item: item["expected_lock_metadata_changes"].pop()),
        ):
            with self.subTest(field=field):
                value = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
                for item in value["historical_remediations"]:
                    if item["id"] == rel000.VITE_REMEDIATION_ID:
                        mutate(item)
                path = self.root / "tampered-retired.json"
                path.write_text(json.dumps(value), encoding="utf-8")
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                )

    def test_normal_mode_judges_the_merged_table_clean_and_any_move_back_closed(self):
        """Once retired, the merged graph is plain base content for normal release evidence."""

        # The committed policy as it stood after this retirement, with braces still active
        # (the braces retirement came later). Braces is read on the graph this remediation
        # bound it to (SEC-2026-15 later rebound its hash), as replay_policy reads it.
        policy = rel000.load_remediation_policy(policy_before_braces_retirement(self.root))
        for item in policy["active_remediations"]:
            if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID:
                item["accepted_known_advisory"] = self.target_braces_advisory()
        # A later commit on top of the merged tree that leaves the web dependencies alone is
        # clean, with braces accepted on the rebound graph in both audits.
        root, _, _ = self.dependency_repo()
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "merged"], cwd=root, check=True)
        merged = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        (root / "README.md").write_text("unrelated\n", encoding="utf-8")
        self.assertEqual(
            "CLEAN",
            rel000.validate_dependency_diff(
                root, merged, rel000.NORMAL_RELEASE_EVIDENCE, None, []
            )["dependency_diff_against_base"],
        )
        accepted = rel000.resolve_accepted_known_advisories(
            root,
            merged,
            policy,
            self.tracking(),
            self.audit([self.braces_advisory()]),
            self.audit([self.braces_advisory()]),
            None,
        )
        self.assertEqual([rel000.BRACES_KNOWN_ADVISORY_ID], [item["remediation_id"] for item in accepted])
        # Since the braces retirement the committed policy accepts nothing there.
        self.assertEqual(
            [],
            rel000.resolve_accepted_known_advisories(
                root,
                merged,
                rel000.load_remediation_policy(self.repository_policy_path),
                self.tracking(),
                self.audit([self.braces_advisory()]),
                self.audit([self.braces_advisory()]),
                None,
            ),
        )
        # Moving vite back to 8.1.5 now fails closed: normal mode admits no dependency drift.
        path = root / self.LOCK
        path.write_text(
            path.read_text(encoding="utf-8").replace("vite@8.1.6", "vite@8.1.5"), encoding="utf-8"
        )
        self.assert_reason(
            "DEPENDENCY_FILES_CHANGED",
            lambda: rel000.validate_dependency_diff(
                root, merged, rel000.NORMAL_RELEASE_EVIDENCE, None, []
            ),
        )

    def test_policy_loads_and_mode_requires_exact_branch_id_and_base(self):
        policy = self.policy()
        authorization = self.authorization()
        self.assertEqual("fix/security-2026-14-vite", authorization["authorized_source_branch"])
        self.assertEqual(
            "c84ef92ef32fb8517f7625ea7933c65940348345", authorization["authorized_base_sha"]
        )
        self.assertEqual(
            rel000.SECURITY_REMEDIATION,
            rel000.resolve_rel000_mode(
                policy, authorization["authorized_source_branch"], authorization["id"]
            ),
        )
        self.assertIsNotNone(
            rel000.validate_mode_authorization(
                rel000.SECURITY_REMEDIATION,
                policy,
                authorization["authorized_source_branch"],
                authorization["authorized_base_sha"],
                authorization["id"],
            )
        )
        self.assert_reason(
            "REMEDIATION_ID_REQUIRED",
            lambda: rel000.resolve_rel000_mode(policy, authorization["authorized_source_branch"]),
        )
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(policy, "feature/other", authorization["id"]),
        )
        # The other active route does not accept this branch, nor this id another one.
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(
                policy, "fix/security-2026-13-openapi-yamlreader", authorization["id"]
            ),
        )

    def test_wrong_base_sha_is_rejected(self):
        authorization = self.authorization()
        self.assert_reason(
            "SECURITY_REMEDIATION_BASE_MISMATCH",
            lambda: rel000.validate_mode_authorization(
                rel000.SECURITY_REMEDIATION,
                self.policy(),
                authorization["authorized_source_branch"],
                "0" * 40,
                authorization["id"],
            ),
        )

    def test_authorization_is_exact_and_tampering_is_rejected(self):
        authorization = self.authorization()
        self.assertEqual(
            [*self.ADVISORIES, self.KNOWN_ADVISORY], authorization["expected_base_advisories"]
        )
        self.assertEqual({self.ISSUE: list(self.ADVISORIES)}, authorization["issue_advisories"])
        self.assertEqual(
            {
                "vite": {"from": ["8.1.5"], "to": ["8.1.6"]},
                **{
                    package: {"from": ["4.1.11"], "to": ["4.1.12"]}
                    for package in self.VITEST_FAMILY
                },
                **{
                    package: {"from": ["16.3.8"], "to": ["16.4.1"]}
                    for package in self.NEXT_FAMILY
                },
            },
            authorization["expected_lock_version_replacements"],
        )
        self.assertEqual(
            {
                "next": {"from": "16.3.8", "to": "16.4.1"},
                "eslint-config-next": {"from": "16.3.8", "to": "16.4.1"},
                "vitest": {"from": "4.1.11", "to": "4.1.12"},
            },
            authorization["expected_direct_version_changes"],
        )
        self.assertEqual(
            {"next@16.3.8>sharp": {"selector": "next@16.4.1>sharp", "from": "0.35.5", "to": "0.35.5"}},
            authorization["expected_override_changes"],
        )
        self.assertEqual("0.35.5", authorization["target_sharp_version"])
        self.assertEqual(
            "sha512-aRAHIxx5SW5zc1sMqFwJU/t5qaFfXb5Hj0J7W0VXihu/X99+346tz6080tO1T1xVIJORX/b3zVTXGFqUXh35uw==",
            authorization["expected_lock_integrities"]["vite@8.1.6"],
        )
        self.assertEqual(
            {"total": 10, "critical": 1, "high": 3, "moderate": 5, "low": 1},
            authorization["expected_base_totals"],
        )
        self.assertIsNone(authorization["expected_cves"]["GHSA-2464-fhr4-w9xw"])
        self.assertEqual(
            [self.MANIFEST, self.LOCK, self.WORKSPACE], authorization["required_dependency_files"]
        )
        mutations = [
            lambda item: item.update(tracked_issue=280),
            lambda item: item.update(tracked_issue_title="SEC-2026-14: something else"),
            lambda item: item["issue_advisories"][self.ISSUE].pop(),
            lambda item: item["issue_advisories"][self.ISSUE].append(self.KNOWN_ADVISORY),
            lambda item: item.update(
                issue_cited_known_advisories={self.ISSUE: [self.KNOWN_ADVISORY]}
            ),
            lambda item: item["expected_base_advisories"].pop(),
            lambda item: item["expected_base_packages"].update(
                {"GHSA-qxg6-89mg-rqv8": "vitest"}
            ),
            lambda item: item["expected_base_severities"].update(
                {"GHSA-9jrq-w75r-8gcw": "moderate"}
            ),
            lambda item: item["expected_base_totals"].update(low=0, moderate=6),
            lambda item: item["expected_branch_totals"].update(high=0, total=0),
            lambda item: item["expected_cves"].update({"GHSA-698v-4r3x-3vcv": "CVE-2026-112944"}),
            lambda item: item["advisory_affected_ranges"].update(
                {"GHSA-xp26-3454-mjgp": ">=4.1.0 <4.1.12"}
            ),
            lambda item: item["first_patched_versions"].update({"vite": "8.2.4"}),
            lambda item: item["first_patched_versions"].update({"next": "16.4.2"}),
            lambda item: item["expected_cves"].update({"GHSA-2464-fhr4-w9xw": "CVE-2026-00000"}),
            lambda item: item["expected_base_severities"].update(
                {"GHSA-2464-fhr4-w9xw": "high"}
            ),
            lambda item: item["allowed_direct_packages"].append("vite"),
            lambda item: item["allowed_dependency_files"].append("apps/web/tsconfig.json"),
            lambda item: item["required_dependency_files"].remove(self.WORKSPACE),
            lambda item: item["allowed_non_dependency_files"].append("apps/web/next.config.ts"),
            lambda item: item["allowed_non_dependency_files"].append(
                "docs/normative/v0.6/decision-log.md"
            ),
            lambda item: item["expected_direct_version_changes"]["vitest"].update(to="4.1.13"),
            lambda item: item["expected_direct_version_changes"].update(
                {"vite": {"from": "8.1.5", "to": "8.1.6"}}
            ),
            lambda item: item["expected_direct_version_changes"]["next"].update(to="16.4.2"),
            lambda item: item["expected_override_changes"].update(
                {"vite": {"selector": "vite", "from": "8.1.5", "to": "8.1.6"}}
            ),
            lambda item: item["expected_override_changes"]["next@16.3.8>sharp"].update(
                to="0.35.6"
            ),
            lambda item: item["allowed_overrides"].update({"next@16.4.1>sharp": "0.35.4"}),
            lambda item: item["expected_lock_version_replacements"]["next"].update(to=["16.4.2"]),
            lambda item: item["expected_override_additions"].append(
                {"selector": "vite", "to": "8.1.6", "before": "next@16.3.8>sharp"}
            ),
            lambda item: item["expected_lock_version_replacements"]["vite"].update(to=["8.2.4"]),
            lambda item: item["expected_lock_version_replacements"].pop("@vitest/spy"),
            lambda item: item["expected_lock_version_replacements"].update(
                {"chai": {"from": ["6.2.2"], "to": ["6.2.3"]}}
            ),
            lambda item: item["allowed_lock_metadata_additions"].append(
                {"package": "vite@8.1.6", "line": "    deprecated: anything"}
            ),
            lambda item: item["expected_lock_metadata_changes"].pop(),
            lambda item: item["expected_lock_metadata_changes"][2].update(
                to="      '@vitest/browser-webdriverio': 4.1.12"
            ),
            lambda item: item["expected_lock_metadata_changes"][0].update(package="vite@8.1.6"),
            lambda item: item["expected_lock_integrities"].update(
                {"vite@8.1.6": "sha512-" + "A" * 86 + "=="}
            ),
            lambda item: item["expected_lock_integrities"].pop("@vitest/mocker@4.1.12"),
            lambda item: item["known_advisory_base_binding"].update(
                expected_lockfile_sha256="0" * 64
            ),
            lambda item: item["known_advisory_base_binding"]["lock_path"].pop(1),
            lambda item: item.pop("known_advisory_base_binding"),
            lambda item: item.update(expected_lockfile_sha256="x"),
            lambda item: item.update(expected_lock_package_count=476),
            lambda item: item.update(related_tracked_issue=40),
            lambda item: item.update(require_sharp_runtime_smoke=False),
            lambda item: item.update(target_sharp_version="0.35.4"),
            lambda item: item.update(prohibited_prereleases=False),
            lambda item: item.update(manual_lockfile_edits_allowed=True),
        ]
        for mutate in mutations:
            path = self.policy_with(mutate)
            self.assert_reason(
                "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
            )

    def test_rebinding_and_metadata_changes_belong_only_to_this_authorization(self):
        authorization = self.authorization()
        self.assertEqual(
            rel000.VITE_KNOWN_ADVISORY_BASE_BINDING, authorization["known_advisory_base_binding"]
        )
        # The braces path keeps its shape; only its two heads move from 16.3.8 to 16.4.1.
        accepted_path = self.braces()["accepted_known_advisory"]["lock_path"]
        self.assertEqual(
            [node.replace("@16.4.1", "@16.3.8") for node in accepted_path],
            authorization["known_advisory_base_binding"]["lock_path"],
        )
        self.assertEqual(
            ["eslint-config-next@16.4.1", "@next/eslint-plugin-next@16.4.1"], accepted_path[:2]
        )
        self.assertEqual(
            authorization["known_advisory_base_binding"]["expected_lockfile_sha256"],
            hashlib.sha256(self.base_file(self.LOCK)).hexdigest(),
        )
        self.assertEqual(
            authorization["expected_lockfile_sha256"],
            self.braces()["accepted_known_advisory"]["expected_lockfile_sha256"],
        )
        binding = authorization["known_advisory_base_binding"]
        metadata = authorization["expected_lock_metadata_changes"]
        cases = {
            # This binding on another authorization, active or retired.
            "binding on web transitive": (
                rel000.WEB_TRANSITIVE_REMEDIATION_ID, "known_advisory_base_binding", binding
            ),
            "binding on braces": (
                rel000.BRACES_KNOWN_ADVISORY_ID, "known_advisory_base_binding", binding
            ),
            "binding on SEC-2026-13": (
                rel000.OPENAPI_YAMLREADER_REMEDIATION_ID, "known_advisory_base_binding", binding
            ),
            "binding on retired SEC-2026-10": (
                rel000.NEXT_OG_CRITICAL_REMEDIATION_ID, "known_advisory_base_binding", binding
            ),
            # The two rebinding authorizations cannot swap their bindings.
            "SEC-2026-11 binding here": (
                rel000.VITE_REMEDIATION_ID,
                "known_advisory_base_binding",
                rel000.NEXT_SHARP_SOURCEMAP_KNOWN_ADVISORY_BASE_BINDING,
            ),
            "this binding on SEC-2026-11": (
                rel000.NEXT_SHARP_SOURCEMAP_REMEDIATION_ID, "known_advisory_base_binding", binding
            ),
            # Metadata line changes exist only here, active or retired.
            "metadata on SEC-2026-11": (
                rel000.NEXT_SHARP_SOURCEMAP_REMEDIATION_ID,
                "expected_lock_metadata_changes",
                metadata,
            ),
            "metadata on braces": (
                rel000.BRACES_KNOWN_ADVISORY_ID, "expected_lock_metadata_changes", metadata
            ),
        }
        for label, (target, field, value) in cases.items():
            with self.subTest(case=label):
                policy = copy.deepcopy(self.policy_value)
                for item in [*policy["historical_remediations"], *policy["active_remediations"]]:
                    if item["id"] == target:
                        item[field] = copy.deepcopy(value)
                path = self.root / "policy.json"
                path.write_text(json.dumps(policy), encoding="utf-8")
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                )

    def test_exact_generated_dependency_graph_is_accepted(self):
        root, base, authorization = self.dependency_repo()
        result = self.validate_dependency(root, base, authorization)
        self.assertEqual("AUTHORIZED_SECURITY_REMEDIATION", result["dependency_diff_against_base"])
        self.assertEqual(
            [self.MANIFEST, self.LOCK, self.WORKSPACE], result["changed_dependency_files"]
        )
        self.assertTrue(result["dependency_manifest_changed"])
        self.assertTrue(result["dependency_workspace_changed"])
        self.assertEqual(["16.4.1"], result["next_versions"])
        self.assertEqual("next@16.4.1>sharp", result["sharp_override_selector"])
        self.assertEqual(["0.35.5"], result["sharp_versions"])
        self.assertEqual(475, result["lock_package_count"])
        self.assertEqual(authorization["expected_lockfile_sha256"], result["lockfile_sha256"])
        self.assertEqual(["8.1.6"], result["vite_versions"])
        self.assertEqual(["4.1.12"], result["vitest_versions"])
        self.assertEqual(["4.1.12"], result["vitest_mocker_versions"])

    def test_generated_graph_is_exactly_the_owner_table(self):
        """Every changed line is a table move, a moved integrity or a declared line."""

        authorization = self.authorization()
        # The manifest moves exactly the three pins; the workspace only renames the Sharp edge.
        for relative, expected in (
            (
                self.MANIFEST,
                [
                    ('    "next": "16.3.8",', '    "next": "16.4.1",'),
                    ('    "eslint-config-next": "16.3.8",', '    "eslint-config-next": "16.4.1",'),
                    ('    "vitest": "4.1.11"', '    "vitest": "4.1.12"'),
                ],
            ),
            (
                self.WORKSPACE,
                [('  "next@16.3.8>sharp": 0.35.5', '  "next@16.4.1>sharp": 0.35.5')],
            ),
        ):
            with self.subTest(file=relative):
                base_lines = self.base_file(relative).decode("utf-8").splitlines()
                lines = self.target_file(relative).decode("utf-8").splitlines()
                self.assertEqual(
                    expected,
                    [(old, new) for old, new in zip(base_lines, lines, strict=True) if old != new],
                )
        base_lines = self.base_file(self.LOCK).decode("utf-8").splitlines()
        lines = self.target_file(self.LOCK).decode("utf-8").splitlines()
        changed = [
            (old, new) for old, new in zip(base_lines, lines, strict=True) if old != new
        ]
        self.assertEqual(102, len(changed))
        metadata = {
            (item["from"], item["to"]) for item in authorization["expected_lock_metadata_changes"]
        }
        integrities = {
            f"    resolution: {{integrity: {value}}}"
            for value in authorization["expected_lock_integrities"].values()
        }
        moves = [("vite", "8.1.5", "8.1.6")]
        moves += [(package, "4.1.11", "4.1.12") for package in self.VITEST_FAMILY]
        moves += [(package, "16.3.8", "16.4.1") for package in self.NEXT_FAMILY]

        def moved_back(line: str) -> str:
            for package, old, new in moves:
                escaped = re.escape(package)
                line = re.sub(
                    rf"(?<![\w/.-]){escaped}@{re.escape(new)}(?=[:'\"(>]|$)",
                    f"{package}@{old}",
                    line,
                )
                line = re.sub(
                    rf"^(\s+'?){escaped}('?: ){re.escape(new)}(?=\(|$)",
                    rf"\g<1>{package}\g<2>{old}",
                    line,
                )
            for old, new in (("4.1.11", "4.1.12"), ("16.3.8", "16.4.1")):
                line = re.sub(
                    rf"^(        (?:specifier|version): ){re.escape(new)}",
                    rf"\g<1>{old}",
                    line,
                )
            return line

        kinds = {"move": 0, "integrity": 0, "metadata": 0, "sharp edge": 0}
        for old, new in changed:
            if (old, new) in metadata:
                kinds["metadata"] += 1
            elif new in integrities:
                kinds["integrity"] += 1
            elif (old, new) == ("  next@16.3.8>sharp: 0.35.5", "  next@16.4.1>sharp: 0.35.5"):
                kinds["sharp edge"] += 1
            else:
                self.assertEqual(old, moved_back(new))
                kinds["move"] += 1
        self.assertEqual({"move": 74, "integrity": 21, "metadata": 6, "sharp edge": 1}, kinds)
        self.assertNotIn("launch-editor", self.target_file(self.LOCK).decode("utf-8"))

    def test_file_outside_allowlist_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        (root / "apps/web/next.config.ts").write_text("export default {};\n", encoding="utf-8")
        self.assert_reason(
            "SECURITY_REMEDIATION_FILE_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_workspace_only_renames_the_sharp_edge(self):
        sharp = '  "next@16.4.1>sharp": 0.35.5\n'
        for label, old, new, reason in (
            (
                "Sharp moved",
                sharp,
                '  "next@16.4.1>sharp": 0.35.4\n',
                "SECURITY_REMEDIATION_OVERRIDE_INVALID",
            ),
            (
                "new vite override",
                sharp,
                "  vite: 8.1.6\n" + sharp,
                "SECURITY_REMEDIATION_OVERRIDE_INVALID",
            ),
            (
                "override dropped",
                '  "source-map-js@<1.2.2": 1.2.2\n',
                "",
                "SECURITY_REMEDIATION_OVERRIDE_INVALID",
            ),
            # Left on next@16.3.8, the workspace is no longer a changed, required file.
            (
                "edge left on 16.3.8",
                sharp,
                '  "next@16.3.8>sharp": 0.35.5\n',
                "SECURITY_REMEDIATION_DEPENDENCY_SCOPE_INVALID",
            ),
        ):
            with self.subTest(case=label):
                root, base, authorization = self.dependency_repo()
                self.rewrite(root / self.WORKSPACE, old, new)
                self.assert_reason(
                    reason, lambda: self.validate_dependency(root, base, authorization)
                )

    def test_manifest_moves_only_the_exact_pins(self):
        for label, old, new, reason in (
            (
                "another dependency",
                '"typescript": "5.9.3"',
                '"typescript": "5.9.4"',
                "UNAUTHORIZED_DEPENDENCY_MANIFEST_CHANGE",
            ),
            (
                "a direct vite pin",
                '"vitest": "4.1.12"',
                '"vitest": "4.1.12",\n    "vite": "8.1.6"',
                "UNAUTHORIZED_DEPENDENCY_MANIFEST_CHANGE",
            ),
            (
                "a range instead of the pin",
                '"vitest": "4.1.12"',
                '"vitest": "^4.1.12"',
                "SECURITY_REMEDIATION_VERSION_INVALID",
            ),
            (
                "another vitest version",
                '"vitest": "4.1.12"',
                '"vitest": "4.1.13"',
                "SECURITY_REMEDIATION_VERSION_INVALID",
            ),
            (
                "another next version",
                '"next": "16.4.1"',
                '"next": "16.4.2"',
                "SECURITY_REMEDIATION_VERSION_INVALID",
            ),
            (
                "a direct sharp dependency",
                '"react-dom": "19.2.7"',
                '"react-dom": "19.2.7",\n    "sharp": "0.35.5"',
                "UNAUTHORIZED_DEPENDENCY_MANIFEST_CHANGE",
            ),
            (
                "reformatted manifest",
                '  "private": true,\n',
                '  "private": true ,\n',
                "UNAUTHORIZED_DEPENDENCY_MANIFEST_CHANGE",
            ),
        ):
            with self.subTest(case=label):
                root, base, authorization = self.dependency_repo()
                self.rewrite(root / self.MANIFEST, old, new)
                self.assert_reason(
                    reason, lambda: self.validate_dependency(root, base, authorization)
                )

    def test_every_dependency_file_must_change(self):
        for relative in (self.LOCK, self.MANIFEST, self.WORKSPACE):
            with self.subTest(unchanged=relative):
                root, base, authorization = self.dependency_repo()
                (root / relative).write_bytes(self.base_file(relative))
                self.assert_reason(
                    "SECURITY_REMEDIATION_DEPENDENCY_SCOPE_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )

    def test_lock_change_outside_the_authorized_graph_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        # Any package outside vite, vitest, @vitest/*, next and @next/* keeps its base bytes.
        self.rewrite(root / self.LOCK, "\n  react@19.2.7:\n", "\n  react@19.2.8:\n")
        failure = self.assert_reason(
            "LOCKFILE_GRAPH_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )
        self.assertEqual("react@19.2.8", failure.details["package"])

    def test_every_moved_reference_must_follow_the_table(self):
        for label, old, new in (
            # The vitest snapshot keeps the vulnerable vite peer key.
            (
                "vitest snapshot key",
                "  vitest@4.1.12(@types/node@26.1.1)(vite@8.1.6(@types/node@26.1.1)):",
                "  vitest@4.1.12(@types/node@26.1.1)(vite@8.1.5(@types/node@26.1.1)):",
            ),
            # The importer still resolves vitest against vite 8.1.5.
            (
                "importer",
                "        version: 4.1.12(@types/node@26.1.1)(vite@8.1.6(@types/node@26.1.1))",
                "        version: 4.1.12(@types/node@26.1.1)(vite@8.1.5(@types/node@26.1.1))",
            ),
            # vitest keeps the vulnerable @vitest/mocker.
            (
                "mocker reference",
                "      '@vitest/mocker': 4.1.12(vite@8.1.6(@types/node@26.1.1))",
                "      '@vitest/mocker': 4.1.11(vite@8.1.6(@types/node@26.1.1))",
            ),
            # A committed override would add a lockfile override line.
            (
                "lockfile override",
                "  source-map-js@<1.2.2: 1.2.2\n",
                "  source-map-js@<1.2.2: 1.2.2\n  vite: 8.1.6\n",
            ),
            # A peer range rewritten by an override is metadata outside the graph.
            ("peer range", "      vite: ^6.0.0 || ^7.0.0 || ^8.0.0\n", "      vite: 8.1.6\n"),
            # The lockfile keeps the Sharp edge on next 16.3.8.
            (
                "lockfile Sharp edge",
                "  next@16.4.1>sharp: 0.35.5\n",
                "  next@16.3.8>sharp: 0.35.5\n",
            ),
            # eslint-config-next keeps the vulnerable-era plugin.
            (
                "eslint plugin reference",
                "      '@next/eslint-plugin-next': 16.4.1(",
                "      '@next/eslint-plugin-next': 16.3.8(",
            ),
        ):
            with self.subTest(case=label):
                root, base, authorization = self.dependency_repo()
                self.rewrite(root / self.LOCK, old, new)
                self.assert_reason(
                    "LOCKFILE_GRAPH_SCOPE_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )

    def test_metadata_lines_change_only_as_declared(self):
        for label, old, new in (
            (
                "another peer value",
                "      '@vitest/browser-webdriverio': ^4.1.11\n",
                "      '@vitest/browser-webdriverio': 4.1.12\n",
            ),
            ("a peer dropped", "      '@vitest/ui': 4.1.12\n", ""),
            (
                "a new deprecation",
                "\n  vitest@4.1.12:\n",
                "\n  vitest@4.1.12:\n    deprecated: anything\n",
            ),
        ):
            with self.subTest(case=label):
                root, base, authorization = self.dependency_repo()
                self.rewrite(root / self.LOCK, old, new)
                self.assert_reason(
                    "LOCKFILE_GRAPH_SCOPE_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )
        # A declared metadata line the base no longer carries means a different base graph.
        authorization = self.authorization()
        base_lock = self.base_file(self.LOCK).decode("utf-8")
        self.assert_reason(
            "BASE_LOCK_GRAPH_UNEXPECTED",
            lambda: rel000.validate_next_sharp_sourcemap_exact_lock_graph(
                base_lock.replace(
                    "      '@vitest/ui': 4.1.11\n", "      '@vitest/ui': 4.1.10\n", 1
                ),
                self.target_file(self.LOCK).decode("utf-8"),
                authorization,
                "vite, vitest and Next.js",
            ),
        )

    def test_another_target_version_is_rejected(self):
        for label, replacements in (
            ("vite 8.1.5", (("vite@8.1.6", "vite@8.1.5"), ("vite: 8.1.6(", "vite: 8.1.5("))),
            ("vite 8.2.4", (("vite@8.1.6", "vite@8.2.4"), ("vite: 8.1.6(", "vite: 8.2.4("))),
            ("mocker 4.1.11", (("@vitest/mocker@4.1.12", "@vitest/mocker@4.1.11"),)),
            ("next 16.4.2", (("  next@16.4.1", "  next@16.4.2"),)),
        ):
            with self.subTest(case=label):
                root, base, authorization = self.dependency_repo()
                path = root / self.LOCK
                text = path.read_text(encoding="utf-8")
                for old, new in replacements:
                    text = text.replace(old, new)
                path.write_text(text, encoding="utf-8")
                self.assert_reason(
                    "LOCKFILE_GRAPH_SCOPE_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )
        root, base, authorization = self.dependency_repo()
        authorization["expected_lock_version_replacements"]["vite"]["to"] = ["8.1.6-beta.0"]
        self.assert_reason(
            "PRERELEASE_DEPENDENCY_REJECTED",
            lambda: self.validate_dependency(root, base, authorization),
        )
        root, base, authorization = self.dependency_repo()
        authorization["expected_direct_version_changes"]["next"]["to"] = "16.4.1-canary.1"
        self.assert_reason(
            "PRERELEASE_DEPENDENCY_REJECTED",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_moved_integrities_are_exactly_the_registry_ones(self):
        for key, marker in (
            ("vite@8.1.6", "\n  vite@8.1.6:\n    resolution: {integrity: sha512-"),
            (
                "@vitest/mocker@4.1.12",
                "\n  '@vitest/mocker@4.1.12':\n    resolution: {integrity: sha512-",
            ),
            ("next@16.4.1", "\n  next@16.4.1:\n    resolution: {integrity: sha512-"),
        ):
            with self.subTest(package=key):
                root, base, authorization = self.dependency_repo()
                path = root / self.LOCK
                text = path.read_text(encoding="utf-8")
                start = text.index(marker) + len(marker)
                path.write_text(
                    text[:start] + ("B" if text[start] != "B" else "C") + text[start + 1 :],
                    encoding="utf-8",
                )
                failure = self.assert_reason(
                    "LOCKFILE_GENERATED_GRAPH_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )
                self.assertEqual(key, failure.details["package"])
        # The integrity of a package that does not move keeps its base bytes.
        root, base, authorization = self.dependency_repo()
        path = root / self.LOCK
        text = path.read_text(encoding="utf-8")
        marker = "\n  chai@6.2.2:\n    resolution: {integrity: sha512-"
        start = text.index(marker) + len(marker)
        path.write_text(
            text[:start] + ("B" if text[start] != "B" else "C") + text[start + 1 :],
            encoding="utf-8",
        )
        self.assert_reason(
            "LOCKFILE_GRAPH_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_lockfile_keeps_sharp_on_its_exact_target(self):
        root, base, authorization = self.dependency_repo()
        authorization["target_sharp_version"] = "0.35.4"
        failure = self.assert_reason(
            "LOCKFILE_INCONSISTENT",
            lambda: self.validate_dependency(root, base, authorization),
        )
        self.assertEqual(["0.35.5"], failure.details["actual"])

    def test_generated_lockfile_drift_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        path = root / self.LOCK
        path.write_bytes(path.read_bytes() + b"\n")
        self.assert_reason(
            "LOCKFILE_GRAPH_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )
        root, base, authorization = self.dependency_repo()
        authorization["expected_lockfile_sha256"] = "0" * 64
        self.assert_reason(
            "LOCKFILE_GENERATED_GRAPH_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )
        root, base, authorization = self.dependency_repo()
        authorization["expected_lock_package_count"] = 476
        self.assert_reason(
            "LOCKFILE_PACKAGE_COUNT_CHANGED",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_base_lockfile_must_be_the_authorized_vulnerable_graph(self):
        authorization = self.authorization()
        base_lock = self.base_file(self.LOCK).decode("utf-8")
        lock = self.target_file(self.LOCK).decode("utf-8")
        rel000.validate_next_sharp_sourcemap_exact_lock_graph(
            base_lock, lock, authorization, "vite, vitest and Next.js"
        )
        for old, new in (
            ("\n  vite@8.1.5:\n", "\n  vite@8.1.4:\n"),
            ("\n  '@vitest/spy@4.1.11':\n", "\n  '@vitest/spy@4.1.10':\n"),
            ("\n  '@next/env@16.3.8':\n", "\n  '@next/env@16.3.7':\n"),
        ):
            with self.subTest(old=old):
                self.assert_reason(
                    "BASE_LOCK_GRAPH_UNEXPECTED",
                    lambda: rel000.validate_next_sharp_sourcemap_exact_lock_graph(
                        base_lock.replace(old, new, 1),
                        lock,
                        authorization,
                        "vite, vitest and Next.js",
                    ),
                )

    def test_real_audits_and_issue_are_pending_merge_with_braces_accepted(self):
        authorization = self.authorization()
        result = self.security()
        self.assertEqual(rel000.SECURITY_REMEDIATION, result["mode"])
        self.assertEqual("REMEDIATED_PENDING_MERGE", result["dependency_security_status"])
        self.assertEqual(
            "BLOCKED_BY_SECURITY_REMEDIATION_MERGE_AND_OWNER_DECISION",
            result["release_candidate_status"],
        )
        self.assertEqual(
            [
                ("Issue #5", "CLOSED", 1, "REMEDIATED"),
                ("Issue #304", "OPEN", 9, "REMEDIATED_PENDING_MERGE"),
                ("Issue #180", "OPEN", 1, "ACCEPTED_KNOWN_ADVISORY"),
            ],
            [
                (item["id"], item["state"], item["tracked_advisories"], item["remediation_status"])
                for item in result["known_security_issues"]
            ],
        )
        self.assertEqual([self.KNOWN_ADVISORY], result["remaining_advisory_ids"])
        self.assertEqual(
            sorted(authorization["issue_advisories"][self.ISSUE]), result["removed_advisory_ids"]
        )
        self.assertEqual(
            {"Issue #304"}, {item["tracking_issue"] for item in result["remediated_advisories"]}
        )
        self.assertEqual(
            [
                {
                    "advisory_id": self.KNOWN_ADVISORY,
                    "package": "braces",
                    "severity": "high",
                    "dependency_scope": "dev",
                    "tracking_issue": "Issue #180",
                    "remediation_id": rel000.BRACES_KNOWN_ADVISORY_ID,
                    "lockfile_sha256": authorization["expected_lockfile_sha256"],
                }
            ],
            result["accepted_known_advisories"],
        )
        self.assertEqual(
            {"total": 1, "critical": 0, "high": 1, "moderate": 0, "low": 0},
            result["branch_totals"],
        )
        self.assertIsNone(result["related_security_issue"])
        rel000.assert_redacted(result["accepted_known_advisories"])

    def test_sanitized_pnpm_audit_matches_the_authorized_baseline(self):
        """sanitize-audit turns the real pnpm 11.15.1 base audit of c84ef92 into the authorized set."""

        def raw(number, advisory_id, package, severity, cwe, title, affected, patched, finding):
            return {
                "findings": [
                    {
                        "version": finding[0],
                        "paths": finding[1],
                        "dev": True,
                        "optional": False,
                        "bundled": False,
                    }
                ],
                "id": number,
                "title": title,
                "module_name": package,
                "vulnerable_versions": affected,
                "patched_versions": patched,
                "severity": severity,
                "cwe": cwe,
                "github_advisory_id": advisory_id,
                "url": f"https://github.com/advisories/{advisory_id}",
            }

        vite = ("8.1.5", [".>vitest>@vitest/mocker>vite", ".>vitest>vite"])
        mocker = ("4.1.11", [".>vitest>@vitest/mocker"])
        vite_range = (">=8.0.0 <=8.1.5", ">=8.1.6")
        entries = [
            raw(
                1240992,
                self.KNOWN_ADVISORY,
                "braces",
                "high",
                "CWE-674",
                "braces vulnerable to stack-exhaustion denial of service through deeply "
                "nested patterns",
                "<=3.0.3",
                ">=3.0.4",
                (
                    "3.0.3",
                    [".>eslint-config-next>@next/eslint-plugin-next>fast-glob>micromatch>braces"],
                ),
            ),
            raw(1242624, "GHSA-698v-4r3x-3vcv", "vite", "moderate", "CWE-78",
                "launch-editor: escapeCmdArgs() omits % escaping on Windows", *vite_range, vite),
            raw(1242653, "GHSA-r825-w8mm-5pxw", "vite", "moderate", "CWE-88",
                "launch-editor: Editor CLI flag misinterpretation causing arbitrary command "
                "execution for some editors", *vite_range, vite),
            raw(1242660, "GHSA-587h-7wmj-h5pm", "vite", "high", "CWE-77",
                "launch-editor: `fs.existsSync()` existence check can be bypassed on Windows",
                *vite_range, vite),
            raw(1242726, "GHSA-9jrq-w75r-8gcw", "vite", "low", "CWE-80",
                "Vite: Cross origin script execution through Vite custom middleware",
                *vite_range, vite),
            raw(1242732, "GHSA-rq7h-c2jc-7f22", "vite", "moderate", "CWE-22, CWE-284",
                "Vite: Files outside `server.fs.allow` could be served when project paths "
                "match system paths on non-Windows machine", *vite_range, vite),
            raw(1242767, "GHSA-qxg6-89mg-rqv8", "@vitest/mocker", "moderate",
                "CWE-94, CWE-116, CWE-306",
                "Vitest: Code injection via unauthenticated manual mock registration",
                ">=2.1.0-beta.7 <4.1.12", ">=4.1.12", mocker),
            raw(1242769, "GHSA-xp26-3454-mjgp", "@vitest/mocker", "moderate", "CWE-22",
                "Vitest: Windows backslash traversal bypasses the @vitest/mocker redirect "
                "allowlist fix", ">=4.1.11 <4.1.12", ">=4.1.12", mocker),
            raw(1242816, "GHSA-2464-fhr4-w9xw", "next", "critical", "CWE-1395",
                "Next.js: Unauthenticated Remote Code Execution in Image Optimization API "
                "when SVG files are used", ">=16.0.0 <=16.4.0", ">=16.4.1", ("16.3.8", [".>next"])),
            raw(1242818, "GHSA-p3m5-59mp-jv5r", "next", "high", "CWE-770",
                "Next.js: Denial of Service in App Router using Server Actions",
                ">=16.0.0 <=16.4.0", ">=16.4.1", ("16.3.8", [".>next"])),
        ]
        source = self.root / "pnpm.json"
        source.write_text(
            json.dumps(
                {
                    "advisories": {str(entry["id"]): entry for entry in entries},
                    "metadata": {
                        "vulnerabilities": {
                            "info": 0,
                            "low": 1,
                            "moderate": 5,
                            "high": 3,
                            "critical": 1,
                        },
                        "dependencies": 75,
                        "devDependencies": 363,
                        "optionalDependencies": 94,
                        "totalDependencies": 475,
                    },
                }
            ),
            encoding="utf-8",
        )
        output = self.root / "base-audit.json"
        rel000.sanitize_audit(source, output, True, 1)
        sanitized = json.loads(output.read_text(encoding="utf-8"))
        self.assertEqual(self.audit(self.base_advisories()), sanitized)
        authorization = self.authorization()
        self.assertEqual(authorization["expected_base_totals"], sanitized["totals"])
        self.assertEqual(
            authorization["expected_base_packages"],
            {item["advisory_id"]: item["package"] for item in sanitized["advisories"]},
        )

    def by_id(self, *advisory_ids):
        advisories = {item["advisory_id"]: item for item in self.base_advisories()}
        return [advisories[advisory_id] for advisory_id in advisory_ids]

    def test_retained_advisory_is_rejected_or_blocks(self):
        for advisory_id in ("GHSA-587h-7wmj-h5pm", "GHSA-qxg6-89mg-rqv8", "GHSA-p3m5-59mp-jv5r"):
            with self.subTest(advisory=advisory_id):
                self.assert_reason(
                    "BRANCH_AUDIT_NOT_ZERO",
                    lambda: self.security(
                        branch=self.audit([*self.by_id(advisory_id), self.braces_advisory()])
                    ),
                )
        # The critical Next.js advisory can never stay on the branch.
        self.assert_reason(
            "AUDIT_CRITICAL_PRESENT",
            lambda: self.security(
                branch=self.audit([*self.by_id("GHSA-2464-fhr4-w9xw"), self.braces_advisory()])
            ),
        )
        # A retained advisory that replaces braces in the totals still blocks the gate.
        self.assertEqual(
            "BLOCKED",
            self.security(branch=self.audit(self.by_id("GHSA-587h-7wmj-h5pm")))[
                "dependency_security_status"
            ],
        )

    def test_base_audit_must_match_the_authorized_baseline(self):
        # The earlier sets (K1 and K3: four, K5: eight) are not the authorized baseline.
        for ids in (
            ("GHSA-587h-7wmj-h5pm", "GHSA-698v-4r3x-3vcv", "GHSA-r825-w8mm-5pxw", self.KNOWN_ADVISORY),
            tuple(
                item["advisory_id"]
                for item in self.base_advisories()
                if item["package"] != "next"
            ),
        ):
            with self.subTest(advisories=len(ids)):
                self.assert_reason(
                    "BASE_AUDIT_UNEXPECTED",
                    lambda: self.security(base=self.audit(self.by_id(*ids))),
                )
        advisories = self.base_advisories()
        next(item for item in advisories if item["advisory_id"] == "GHSA-qxg6-89mg-rqv8")[
            "package"
        ] = "vitest"
        self.assert_reason(
            "BASE_AFFECTED_PACKAGES_UNEXPECTED",
            lambda: self.security(base=self.audit(advisories)),
        )
        # Swapping two severities keeps every total, so only the exact mapping catches it.
        advisories = self.base_advisories()
        by_id = {item["advisory_id"]: item for item in advisories}
        by_id["GHSA-587h-7wmj-h5pm"]["severity"] = "moderate"
        by_id["GHSA-698v-4r3x-3vcv"]["severity"] = "high"
        self.assert_reason(
            "BASE_ADVISORY_SEVERITIES_UNEXPECTED",
            lambda: self.security(base=self.audit(advisories)),
        )

    def test_tracking_issue_must_be_open_exact_and_not_cite_braces(self):
        self.assert_reason(
            "ADDITIONAL_SECURITY_ISSUE_STATE_INVALID",
            lambda: self.security(tracking=self.tracking(state="CLOSED")),
        )
        tracked = self.authorization()["issue_advisories"][self.ISSUE]
        for ids in (
            tracked[:3],
            tracked[:5],
            tracked[:7],
            [*tracked, self.KNOWN_ADVISORY],
            [*tracked, "GHSA-aaaa-bbbb-cccc"],
        ):
            with self.subTest(ids=ids):
                self.assert_reason(
                    "ADDITIONAL_SECURITY_TRACKING_INVALID",
                    lambda: self.security(tracking=self.tracking(tracked=ids)),
                )
        root, base, _ = self.dependency_repo()
        self.assert_reason(
            "KNOWN_ADVISORY_ISSUE_STATE_INVALID",
            lambda: self.accepted(
                root, base, self.tracking(known_issues=[self.known_issue(state="CLOSED")])
            ),
        )

    def test_base_binding_reads_the_16_3_8_graph_only_in_this_remediation(self):
        root, base, authorization = self.dependency_repo()
        accepted = self.accepted(root, base)
        self.assertEqual(
            [rel000.BRACES_KNOWN_ADVISORY_ID], [item["remediation_id"] for item in accepted]
        )
        self.assertEqual(authorization["expected_lockfile_sha256"], accepted[0]["lockfile_sha256"])
        # Normal mode and any other remediation read the base against the rebound graph.
        for remediation in ({}, self.braces()):
            with self.subTest(remediation=remediation.get("id")):
                self.assert_reason(
                    "KNOWN_ADVISORY_LOCK_PATH_INVALID",
                    lambda: self.accepted(root, base, remediation=remediation),
                )
        for field, value in (
            ("expected_lockfile_sha256", "0" * 64),
            ("advisory_id", "GHSA-aaaa-bbbb-cccc"),
        ):
            with self.subTest(tampered=field):
                tampered = copy.deepcopy(authorization)
                tampered["known_advisory_base_binding"][field] = value
                self.assert_reason(
                    "KNOWN_ADVISORY_LOCK_GRAPH_CHANGED",
                    lambda: self.accepted(root, base, remediation=tampered),
                )
        # The branch can never keep the base graph: it is read against the rebound one.
        (root / self.LOCK).write_bytes(self.base_file(self.LOCK))
        self.assert_reason("KNOWN_ADVISORY_LOCK_PATH_INVALID", lambda: self.accepted(root, base))

    def test_tested_base_policy_predating_the_rebinding_still_loads(self):
        authorization = self.authorization()
        base_policy = json.loads(self.base_file(rel000.REMEDIATION_POLICY_PATH))
        self.assertNotIn(
            rel000.VITE_REMEDIATION_ID,
            {
                item["id"]
                for item in [
                    *base_policy["historical_remediations"],
                    *base_policy["active_remediations"],
                ]
            },
        )
        braces = next(
            item
            for item in base_policy["active_remediations"]
            if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
        )["accepted_known_advisory"]
        for field in ("lock_path", "expected_lockfile_sha256"):
            self.assertEqual(authorization["known_advisory_base_binding"][field], braces[field])
        # The tree under test must carry the rebound graph; only a tested base may not.
        self.assert_reason(
            "REMEDIATION_POLICY_INVALID",
            lambda: rel000.validate_remediation_policy(copy.deepcopy(base_policy)),
        )
        rel000.validate_remediation_policy(copy.deepcopy(base_policy), base_policy=True)
        # Such a base carries exactly the 16.3.8 graph; the rebound path or another hash fails.
        for label, changes in (
            ("rebound path", {"lock_path": rel000.BRACES_KNOWN_ADVISORY["lock_path"]}),
            ("other hash", {"expected_lockfile_sha256": "0" * 64}),
        ):
            with self.subTest(case=label):
                value = copy.deepcopy(base_policy)
                next(
                    item
                    for item in value["active_remediations"]
                    if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
                )["accepted_known_advisory"].update(copy.deepcopy(changes))
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID",
                    lambda: rel000.validate_remediation_policy(value, base_policy=True),
                )
        self.assertEqual(
            ["AUTH-001-OIDC", "ADP-001-AZURE", "OBS-003-OPENTELEMETRY"],
            [
                item["id"]
                for item in rel000.load_base_dependency_admissions(
                    REPOSITORY_ROOT, authorization["authorized_base_sha"]
                )
            ],
        )

    def test_release_evidence_after_merge_is_clean_with_braces_on_the_new_graph(self):
        """The push run on main tests the merged commit against itself (base = tested)."""

        root, _, _ = self.dependency_repo()
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "merged"], cwd=root, check=True)
        merged = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        result = rel000.validate_dependency_diff(
            root, merged, rel000.NORMAL_RELEASE_EVIDENCE, None, []
        )
        self.assertEqual("CLEAN", result["dependency_diff_against_base"])
        accepted = self.accepted(root, merged, remediation={})
        self.assertEqual(
            self.braces()["accepted_known_advisory"]["expected_lockfile_sha256"],
            accepted[0]["lockfile_sha256"],
        )
        # Against the vulnerable base, normal mode rejects the three dependency files.
        root, base, _ = self.dependency_repo()
        failure = self.assert_reason(
            "DEPENDENCY_FILES_CHANGED",
            lambda: rel000.validate_dependency_diff(
                root, base, rel000.NORMAL_RELEASE_EVIDENCE, None, []
            ),
        )
        self.assertEqual([self.MANIFEST, self.LOCK, self.WORKSPACE], failure.details["files"])

    def test_sharp_runtime_smoke_requires_the_0_35_5_target(self):
        authorization = self.authorization()

        def smoke(version):
            return {
                "result": "SHARP_RUNTIME_SMOKE_PASSED",
                "sharp_version": version,
                "dependency_parent": "next",
                "node_version": "24.13.0",
                "platform": "linux",
                "architecture": "x64",
                "output_format": "png",
                "output_bytes": 95,
            }

        result = rel000.validate_sharp_runtime_smoke(
            smoke("0.35.5"), rel000.SECURITY_REMEDIATION, authorization
        )
        self.assertEqual(("PASSED", "0.35.5"), (result["status"], result["sharp_version"]))
        self.assert_reason(
            "SHARP_RUNTIME_SMOKE_VERSION_INVALID",
            lambda: rel000.validate_sharp_runtime_smoke(
                smoke("0.35.4"), rel000.SECURITY_REMEDIATION, authorization
            ),
        )
        self.assert_reason(
            "SHARP_RUNTIME_SMOKE_NOT_EXECUTED",
            lambda: rel000.validate_sharp_runtime_smoke(
                None, rel000.SECURITY_REMEDIATION, authorization
            ),
        )

    def test_fixture_and_both_workflows_bind_issue_branch_and_remediation(self):
        # The retirement removed this binding from the checkout (K4: the line is back to its
        # c84ef92 form); the tree PR #305 merged (validated_target_sha) carried it in the
        # fixture and in both workflows.
        fixture = json.loads(self.target_file("tests/fixtures/rel-000/security-tracking.json"))
        self.assertEqual(304, fixture["remediation_issues"][rel000.VITE_REMEDIATION_ID])
        self.assertEqual({rel000.BRACES_KNOWN_ADVISORY_ID: 180}, fixture["known_advisory_issues"])
        for name in ("ci.yml", "pr-validation.yml"):
            workflow = self.target_file(f".github/workflows/{name}").decode("utf-8")
            with self.subTest(workflow=name):
                self.assertIn(
                    "github.head_ref == 'fix/security-2026-14-vite' && 'SEC-2026-14-VITE'",
                    workflow,
                )
        checkout = json.loads(
            (REPOSITORY_ROOT / "tests/fixtures/rel-000/security-tracking.json").read_text(
                encoding="utf-8"
            )
        )
        self.assertNotIn(rel000.VITE_REMEDIATION_ID, checkout["remediation_issues"])
        for name in ("ci.yml", "pr-validation.yml"):
            path = f".github/workflows/{name}"
            with self.subTest(retired=name):
                self.assertNotIn(
                    "SEC-2026-14-VITE", (REPOSITORY_ROOT / path).read_text(encoding="utf-8")
                )


class ZodRemediationPolicyTests(unittest.TestCase):
    """SEC-2026-15: the zod 4.4.3 advisory, reached only through the lint tooling.

    The owner admitted an exact table (2026-10-24, "Remediar con la tabla"): zod 4.4.3 ->
    4.6.6 (transitive, development only, through eslint-config-next -> eslint-plugin-react-hooks
    7.1.1 and its zod-validation-error 4.0.2) and the new workspace override
    "zod@<4.6.6": 4.6.6. No manifest change and no new package. pnpm applies the override to
    peer ranges too, so the peer range the lockfile records for zod-validation-error@4.0.2
    becomes 4.6.6: one declared metadata line. The regenerated lockfile changes the bytes the
    braces accepted known advisory (Issue #180) is pinned to, so the same remediation rebinds
    that hash, as SEC-2026-11 and SEC-2026-14 did. That advisory was withdrawn upstream on
    2026-10-23, so npm's audit no longer reports it and the authorized base set is zod alone.
    """

    ISSUE = "315"
    ADVISORY = "GHSA-mrhx-c7xc-m3w5"
    KNOWN_ADVISORY = "GHSA-vfj7-8cjw-p6xm"
    LOCK = "apps/web/pnpm-lock.yaml"
    MANIFEST = "apps/web/package.json"
    WORKSPACE = "apps/web/pnpm-workspace.yaml"
    OVERRIDE = '  "zod@<4.6.6": 4.6.6\n'
    LOCK_OVERRIDE = "  zod@<4.6.6: 4.6.6\n"
    SHARP_EDGE = '  "next@16.4.1>sharp": 0.35.5\n'

    MERGE_COMMIT = "2f39bcc7e503ee48fad1b8e87f53d70923ed1b09"

    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-zod-tests-")
        self.root = Path(self.temp.name)
        self.repository_policy_path = REPOSITORY_ROOT / rel000.REMEDIATION_POLICY_PATH
        current_policy = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
        # PR #316 merged, so the authorization is historical; the regression suite replays it
        # as the active authorization it was while the remediation branch was open.
        zod = copy.deepcopy(
            next(
                item
                for item in current_policy["historical_remediations"]
                if item["id"] == rel000.ZOD_REMEDIATION_ID
            )
        )
        for field in ("status", "validated_target_sha", "tracked_pull_request"):
            zod.pop(field, None)
        self.policy_value = copy.deepcopy(current_policy)
        self.policy_value["historical_remediations"] = [
            item
            for item in self.policy_value["historical_remediations"]
            if item["id"] != rel000.ZOD_REMEDIATION_ID
        ]
        # The braces acceptance was active too, and its original slot was the last active
        # authorization.
        reactivate_retired_braces(self.policy_value)
        self.policy_value["active_remediations"].append(zod)
        self.policy_path = self.root / "active-policy.json"
        self.policy_path.write_text(json.dumps(self.policy_value), encoding="utf-8")

    def tearDown(self) -> None:
        self.temp.cleanup()

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def policy(self):
        return rel000.load_remediation_policy(self.policy_path)

    def authorization(self):
        return copy.deepcopy(
            next(
                item
                for item in self.policy_value["active_remediations"]
                if item["id"] == rel000.ZOD_REMEDIATION_ID
            )
        )

    def braces(self):
        return copy.deepcopy(
            next(
                item
                for item in self.policy_value["active_remediations"]
                if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
            )
        )

    def base_file(self, relative: str) -> bytes:
        return subprocess.check_output(
            ["git", "show", f"{self.authorization()['authorized_base_sha']}:{relative}"],
            cwd=REPOSITORY_ROOT,
        )

    def retired(self) -> dict[str, Any]:
        policy = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
        return next(
            item
            for item in policy["historical_remediations"]
            if item["id"] == rel000.ZOD_REMEDIATION_ID
        )

    def target_file(self, relative: str) -> bytes:
        """The file exactly as it merged (validated_target_sha), not the checkout.

        Later changes may move the checkout past this graph, so the regression suite replays
        the head Foundation CI passed 13/13 on, whose tree is the merge commit's.
        """

        return subprocess.check_output(
            ["git", "show", f"{self.retired()['validated_target_sha']}:{relative}"],
            cwd=REPOSITORY_ROOT,
        )

    def dependency_repo(self):
        """A repository at the authorized base web files, then the remediation's two files."""

        authorization = self.authorization()
        root = Path(tempfile.mkdtemp(prefix="repo-", dir=self.root))
        for relative in (self.LOCK, self.MANIFEST, self.WORKSPACE):
            path = root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(self.base_file(relative))
        subprocess.run(["git", "init", "-q"], cwd=root, check=True)
        subprocess.run(
            ["git", "config", "user.email", "rel000@example.invalid"], cwd=root, check=True
        )
        subprocess.run(["git", "config", "user.name", "REL-000 Tests"], cwd=root, check=True)
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "base"], cwd=root, check=True)
        base = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        for relative in authorization["required_dependency_files"]:
            (root / relative).write_bytes(self.target_file(relative))
        return root, base, authorization

    def validate_dependency(self, root, base, authorization=None):
        return rel000.validate_dependency_diff(
            root,
            base,
            rel000.SECURITY_REMEDIATION,
            authorization or self.authorization(),
        )

    @staticmethod
    def rewrite(path: Path, old: str, new: str, count: int = 1) -> None:
        text = path.read_text(encoding="utf-8")
        assert old in text, old
        path.write_text(text.replace(old, new, count), encoding="utf-8")

    def policy_with(self, mutate) -> Path:
        value = copy.deepcopy(self.policy_value)
        for item in value["active_remediations"]:
            if item["id"] == rel000.ZOD_REMEDIATION_ID:
                mutate(item)
        path = self.root / "policy.json"
        path.write_text(json.dumps(value), encoding="utf-8")
        return path

    def zod_advisory(self):
        """The advisory exactly as sanitize-audit records the base finding."""

        return {
            "advisory_id": self.ADVISORY,
            "package": "zod",
            "installed_versions": ["4.4.3"],
            "severity": "high",
            "affected_range": "<4.6.6",
            "patched_range": ">=4.6.6",
            "direct_or_transitive": "transitive",
            "dependency_path_count": 2,
            "fix_available": True,
            "fix_compatibility": "requires_compatibility_assessment",
        }

    def braces_advisory(self):
        """The withdrawn braces advisory as npm's audit reported it until 2026-10-23."""

        return {
            "advisory_id": self.KNOWN_ADVISORY,
            "package": "braces",
            "installed_versions": ["3.0.3"],
            "severity": "high",
            "affected_range": "<=3.0.3",
            "patched_range": ">=3.0.4",
            "direct_or_transitive": "transitive",
            "dependency_path_count": 1,
            "fix_available": True,
            "fix_compatibility": "requires_compatibility_assessment",
        }

    @staticmethod
    def audit(advisories):
        values = copy.deepcopy(advisories)
        totals = {
            key: sum(item["severity"] == key for item in values)
            for key in ("critical", "high", "moderate", "low")
        }
        totals["total"] = len(values)
        return {
            "format_version": "paquetenvia-rel000-audit-v1",
            "command_executed": True,
            "command_exit_code": 1 if values else 0,
            "parse_succeeded": True,
            "totals": totals,
            "affected_packages": sorted({item["package"] for item in values}),
            "advisories": values,
        }

    def known_issue(self, **changes):
        issue = {
            "number": 180,
            "state": "OPEN",
            "title": self.braces()["tracked_issue_title"],
            "url": "https://github.com/example/issues/180",
            "tracked_advisory_ids": [self.KNOWN_ADVISORY.upper()],
        }
        issue.update(changes)
        return issue

    def tracking(self, state="OPEN", tracked=None, known_issues=None):
        authorization = self.authorization()
        return {
            "number": 315,
            "state": state,
            "title": authorization["tracked_issue_title"],
            "url": "https://github.com/example/issues/315",
            "tracked_advisory_ids": sorted(
                value.upper()
                for value in (
                    authorization["issue_advisories"][self.ISSUE] if tracked is None else tracked
                )
            ),
            # CI always attaches the SEC-2026-08 related Issue; SEC-2026-15 ignores it.
            "related_issue": {
                "number": 40,
                "state": "CLOSED",
                "title": "SEC-2026-08: remediate transitive SSH.NET advisory",
                "url": "https://github.com/example/issues/40",
                "tracked_advisory_ids": ["GHSA-Q939-RPR3-3284"],
            },
            # CI still consults Issue #180 through the fixture's known advisory Issues.
            "known_advisory_issues": [self.known_issue()] if known_issues is None else known_issues,
        }

    @staticmethod
    def issue5():
        return {
            "number": 5,
            "state": "CLOSED",
            "title": "Sharp historical remediation",
            "url": "https://github.com/example/issues/5",
            "tracked_advisory_ids": [rel000.ISSUE5_ADVISORY],
        }

    def accepted(self, root, base, tracking=None, remediation=None, base_audit=None, branch_audit=None):
        return rel000.resolve_accepted_known_advisories(
            root,
            base,
            self.policy(),
            tracking if tracking is not None else self.tracking(),
            base_audit if base_audit is not None else self.audit([self.zod_advisory()]),
            branch_audit if branch_audit is not None else self.audit([]),
            remediation if remediation is not None else self.authorization(),
        )

    def security(self, tracking=None, base=None, branch=None, accepted=None, authorization=None):
        tracking = tracking if tracking is not None else self.tracking()
        base = base if base is not None else self.audit([self.zod_advisory()])
        branch = branch if branch is not None else self.audit([])
        if accepted is None:
            root, base_sha, _ = self.dependency_repo()
            accepted = self.accepted(root, base_sha, tracking, base_audit=base, branch_audit=branch)
        return rel000.validate_issue_and_audit(
            self.issue5(),
            tracking,
            base,
            branch,
            {
                "dependency_diff_against_base": "AUTHORIZED_SECURITY_REMEDIATION",
                "vulnerable_lock_versions": [],
            },
            rel000.SECURITY_REMEDIATION,
            authorization or self.authorization(),
            accepted,
        )

    def test_merged_authorization_is_historical_and_not_active(self):
        policy = rel000.load_remediation_policy(self.repository_policy_path)
        retired = {item["id"]: item for item in policy["historical_remediations"]}[
            rel000.ZOD_REMEDIATION_ID
        ]
        self.assertEqual("MERGED", retired["status"])
        self.assertEqual(316, retired["tracked_pull_request"])
        # The head Foundation CI passed 13/13 on; PR #316 merged it into main as 2f39bcc,
        # whose tree is the same.
        self.assertEqual(
            "da7bfa128bd6164da5607a251d274fa0181433b5", retired["validated_target_sha"]
        )
        self.assertEqual(
            retired["validated_target_sha"],
            subprocess.check_output(
                ["git", "rev-parse", f"{self.MERGE_COMMIT}^2"], cwd=REPOSITORY_ROOT, text=True
            ).strip(),
        )
        self.assertEqual(
            *(
                subprocess.check_output(
                    ["git", "rev-parse", f"{commit}^{{tree}}"], cwd=REPOSITORY_ROOT, text=True
                ).strip()
                for commit in (retired["validated_target_sha"], self.MERGE_COMMIT)
            )
        )
        # The policy still loads, so the exact table, metadata line and braces base binding
        # stay declared on the historical entry of this id.
        self.assertEqual(
            rel000.ZOD_LOCK_VERSION_REPLACEMENTS, retired["expected_lock_version_replacements"]
        )
        self.assertEqual(rel000.ZOD_OVERRIDE_ADDITIONS, retired["expected_override_additions"])
        self.assertEqual(
            rel000.ZOD_LOCK_METADATA_CHANGES, retired["expected_lock_metadata_changes"]
        )
        self.assertEqual(
            rel000.ZOD_KNOWN_ADVISORY_BASE_BINDING, retired["known_advisory_base_binding"]
        )
        self.assertNotIn(
            rel000.ZOD_REMEDIATION_ID, {item["id"] for item in policy["active_remediations"]}
        )
        self.assert_reason(
            "REMEDIATION_ID_NOT_ACTIVE",
            lambda: rel000.resolve_rel000_mode(
                policy, "fix/security-2026-15-zod", rel000.ZOD_REMEDIATION_ID
            ),
        )
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(policy, "fix/security-2026-15-zod"),
        )
        # Retired with another binding or other metadata lines, the policy no longer loads.
        for field, mutate in (
            (
                "known_advisory_base_binding",
                lambda item: item["known_advisory_base_binding"].update(
                    expected_lockfile_sha256="0" * 64
                ),
            ),
            ("expected_lock_metadata_changes", lambda item: item["expected_lock_metadata_changes"].pop()),
        ):
            with self.subTest(field=field):
                value = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
                for item in value["historical_remediations"]:
                    if item["id"] == rel000.ZOD_REMEDIATION_ID:
                        mutate(item)
                path = self.root / "tampered-retired.json"
                path.write_text(json.dumps(value), encoding="utf-8")
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                )

    def test_normal_mode_judges_the_merged_table_clean_and_any_move_back_closed(self):
        """Once retired, the merged graph is plain base content for normal release evidence."""

        # The committed policy as it stood after this retirement, with braces still active
        # (the braces retirement came later).
        policy = rel000.load_remediation_policy(policy_before_braces_retirement(self.root))
        # A later commit on top of the merged tree that leaves the web dependencies alone is
        # clean. Were the withdrawn braces advisory reported again in both audits, it would have
        # been accepted on the rebound graph.
        root, _, _ = self.dependency_repo()
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "merged"], cwd=root, check=True)
        merged = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        (root / "README.md").write_text("unrelated\n", encoding="utf-8")
        self.assertEqual(
            "CLEAN",
            rel000.validate_dependency_diff(
                root, merged, rel000.NORMAL_RELEASE_EVIDENCE, None, []
            )["dependency_diff_against_base"],
        )
        accepted = rel000.resolve_accepted_known_advisories(
            root,
            merged,
            policy,
            self.tracking(),
            self.audit([self.braces_advisory()]),
            self.audit([self.braces_advisory()]),
            None,
        )
        self.assertEqual([rel000.BRACES_KNOWN_ADVISORY_ID], [item["remediation_id"] for item in accepted])
        # Since the braces retirement the committed policy accepts nothing there.
        self.assertEqual(
            [],
            rel000.resolve_accepted_known_advisories(
                root,
                merged,
                rel000.load_remediation_policy(self.repository_policy_path),
                self.tracking(),
                self.audit([self.braces_advisory()]),
                self.audit([self.braces_advisory()]),
                None,
            ),
        )
        # Moving zod back to 4.4.3, or dropping its override, now fails closed: normal mode
        # admits no dependency drift.
        for label, relative, old, new in (
            ("zod moved back", self.LOCK, "zod@4.6.6", "zod@4.4.3"),
            ("override dropped", self.WORKSPACE, self.OVERRIDE, ""),
        ):
            with self.subTest(case=label):
                path = root / relative
                original = path.read_bytes()
                self.rewrite(path, old, new, count=-1)
                failure = self.assert_reason(
                    "DEPENDENCY_FILES_CHANGED",
                    lambda: rel000.validate_dependency_diff(
                        root, merged, rel000.NORMAL_RELEASE_EVIDENCE, None, []
                    ),
                )
                self.assertEqual([relative], failure.details["files"])
                path.write_bytes(original)

    def test_policy_loads_and_mode_requires_exact_branch_id_and_base(self):
        policy = self.policy()
        authorization = self.authorization()
        self.assertEqual("fix/security-2026-15-zod", authorization["authorized_source_branch"])
        self.assertEqual(
            "9e55771e572689bd475d81bfbda098593a17748a", authorization["authorized_base_sha"]
        )
        self.assertEqual(
            rel000.SECURITY_REMEDIATION,
            rel000.resolve_rel000_mode(
                policy, authorization["authorized_source_branch"], authorization["id"]
            ),
        )
        self.assertIsNotNone(
            rel000.validate_mode_authorization(
                rel000.SECURITY_REMEDIATION,
                policy,
                authorization["authorized_source_branch"],
                authorization["authorized_base_sha"],
                authorization["id"],
            )
        )
        self.assert_reason(
            "REMEDIATION_ID_REQUIRED",
            lambda: rel000.resolve_rel000_mode(policy, authorization["authorized_source_branch"]),
        )
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(policy, "feature/other", authorization["id"]),
        )
        # Another active route does not accept this branch, nor this id another one.
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(
                policy, "fix/security-2026-13-openapi-yamlreader", authorization["id"]
            ),
        )
        self.assert_reason(
            "REMEDIATION_ID_NOT_ACTIVE",
            lambda: rel000.resolve_rel000_mode(
                policy, authorization["authorized_source_branch"], rel000.VITE_REMEDIATION_ID
            ),
        )

    def test_wrong_base_sha_is_rejected(self):
        authorization = self.authorization()
        self.assert_reason(
            "SECURITY_REMEDIATION_BASE_MISMATCH",
            lambda: rel000.validate_mode_authorization(
                rel000.SECURITY_REMEDIATION,
                self.policy(),
                authorization["authorized_source_branch"],
                "0" * 40,
                authorization["id"],
            ),
        )

    def test_authorization_is_exact_and_tampering_is_rejected(self):
        authorization = self.authorization()
        self.assertEqual([self.ADVISORY], authorization["expected_base_advisories"])
        self.assertEqual({self.ISSUE: [self.ADVISORY]}, authorization["issue_advisories"])
        self.assertEqual(
            {"zod": {"from": ["4.4.3"], "to": ["4.6.6"]}},
            authorization["expected_lock_version_replacements"],
        )
        self.assertEqual({}, authorization["expected_direct_version_changes"])
        self.assertEqual([], authorization["allowed_direct_packages"])
        self.assertEqual({}, authorization["expected_override_changes"])
        self.assertEqual(
            [{"selector": "zod@<4.6.6", "to": "4.6.6", "before": "next@16.4.1>sharp"}],
            authorization["expected_override_additions"],
        )
        self.assertEqual("4.6.6", authorization["allowed_overrides"]["zod@<4.6.6"])
        self.assertEqual("0.35.5", authorization["target_sharp_version"])
        self.assertEqual(
            "sha512-4UmzQUF5fxvfcYHlbjBmejU+w+hbDnWFx4aS8kBx7nPBHcO2SqPbpAG8snbdg+Xse4pRefR98hgjFgIMCI/UhA==",
            authorization["expected_lock_integrities"]["zod@4.6.6"],
        )
        self.assertEqual(
            {"total": 1, "critical": 0, "high": 1, "moderate": 0, "low": 0},
            authorization["expected_base_totals"],
        )
        self.assertEqual(
            {"total": 0, "critical": 0, "high": 0, "moderate": 0, "low": 0},
            authorization["expected_branch_totals"],
        )
        self.assertEqual({self.ADVISORY: "CVE-2023-54404"}, authorization["expected_cves"])
        self.assertEqual([self.LOCK, self.WORKSPACE], authorization["required_dependency_files"])
        self.assertEqual(
            "f944eecd2b6dd09f39fbe06677be038e6e38bdbcaca901da330353f02f0b5aa4",
            authorization["expected_lockfile_sha256"],
        )
        mutations = [
            lambda item: item.update(tracked_issue=304),
            lambda item: item.update(tracked_issue_title="SEC-2026-15: something else"),
            lambda item: item["issue_advisories"][self.ISSUE].append(self.KNOWN_ADVISORY),
            lambda item: item.update(issue_advisories={"304": [self.ADVISORY]}),
            lambda item: item.update(
                issue_cited_known_advisories={self.ISSUE: [self.KNOWN_ADVISORY]}
            ),
            # The withdrawn braces advisory is no longer part of the authorized base set.
            lambda item: item["expected_base_advisories"].append(self.KNOWN_ADVISORY),
            lambda item: item["expected_base_packages"].update({self.KNOWN_ADVISORY: "braces"}),
            lambda item: item["expected_base_packages"].update({self.ADVISORY: "zod-validation-error"}),
            lambda item: item["expected_base_severities"].update({self.ADVISORY: "moderate"}),
            lambda item: item["expected_base_totals"].update(high=2, total=2),
            lambda item: item["expected_branch_totals"].update(high=1, total=1),
            lambda item: item["expected_cves"].update({self.ADVISORY: None}),
            lambda item: item["advisory_affected_ranges"].update({self.ADVISORY: "<=4.6.6"}),
            lambda item: item["first_patched_versions"].update({"zod": "4.6.7"}),
            lambda item: item["allowed_direct_packages"].append("zod"),
            lambda item: item["allowed_dependency_files"].append(self.MANIFEST),
            lambda item: item["required_dependency_files"].remove(self.WORKSPACE),
            lambda item: item["allowed_non_dependency_files"].append("apps/web/eslint.config.mjs"),
            lambda item: item["allowed_non_dependency_files"].append(
                "docs/normative/v0.6/decision-log.md"
            ),
            lambda item: item["expected_direct_version_changes"].update(
                {"eslint-config-next": {"from": "16.4.1", "to": "16.4.2"}}
            ),
            lambda item: item["expected_override_changes"].update(
                {"next@16.4.1>sharp": {"selector": "next@16.4.1>sharp", "from": "0.35.5", "to": "0.35.6"}}
            ),
            lambda item: item["expected_override_additions"][0].update(to="4.6.7"),
            lambda item: item["expected_override_additions"][0].update(selector="zod"),
            lambda item: item["expected_override_additions"][0].update(before="postcss"),
            lambda item: item["expected_override_additions"].append(
                {"selector": "zod-validation-error", "to": "4.0.2", "before": "next@16.4.1>sharp"}
            ),
            lambda item: item["allowed_overrides"].update({"zod@<4.6.6": "4.6.7"}),
            lambda item: item["allowed_overrides"].pop("source-map-js@<1.2.2"),
            lambda item: item["expected_lock_version_replacements"]["zod"].update(to=["4.6.7"]),
            lambda item: item["expected_lock_version_replacements"].update(
                {"zod-validation-error": {"from": ["4.0.2"], "to": ["4.0.3"]}}
            ),
            lambda item: item["allowed_lock_metadata_additions"].append(
                {"package": "zod@4.6.6", "line": "    deprecated: anything"}
            ),
            lambda item: item["expected_lock_metadata_changes"].pop(),
            lambda item: item["expected_lock_metadata_changes"][0].update(to="      zod: ^4.6.6"),
            lambda item: item["expected_lock_metadata_changes"][0].update(
                package="eslint-plugin-react-hooks@7.1.1"
            ),
            lambda item: item["expected_lock_integrities"].update(
                {"zod@4.6.6": "sha512-" + "A" * 86 + "=="}
            ),
            lambda item: item["expected_lock_integrities"].pop("zod@4.6.6"),
            lambda item: item["known_advisory_base_binding"].update(
                expected_lockfile_sha256="0" * 64
            ),
            lambda item: item["known_advisory_base_binding"]["lock_path"].pop(1),
            lambda item: item.pop("known_advisory_base_binding"),
            lambda item: item.update(expected_lockfile_sha256="x"),
            lambda item: item.update(expected_lock_package_count=476),
            lambda item: item.update(related_tracked_issue=40),
            lambda item: item.update(require_sharp_runtime_smoke=False),
            lambda item: item.update(target_sharp_version="0.35.4"),
            lambda item: item.update(prohibited_prereleases=False),
            lambda item: item.update(manual_lockfile_edits_allowed=True),
        ]
        for index, mutate in enumerate(mutations):
            with self.subTest(mutation=index):
                path = self.policy_with(mutate)
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                )

    def test_rebinding_and_metadata_changes_belong_only_to_this_authorization(self):
        authorization = self.authorization()
        self.assertEqual(
            rel000.ZOD_KNOWN_ADVISORY_BASE_BINDING, authorization["known_advisory_base_binding"]
        )
        self.assertEqual(
            rel000.ZOD_LOCK_METADATA_CHANGES, authorization["expected_lock_metadata_changes"]
        )
        # The braces path keeps its shape and its heads; only the pinned bytes move.
        accepted = self.braces()["accepted_known_advisory"]
        self.assertEqual(accepted["lock_path"], authorization["known_advisory_base_binding"]["lock_path"])
        self.assertEqual(
            authorization["known_advisory_base_binding"]["expected_lockfile_sha256"],
            hashlib.sha256(self.base_file(self.LOCK)).hexdigest(),
        )
        self.assertEqual(authorization["expected_lockfile_sha256"], accepted["expected_lockfile_sha256"])
        binding = authorization["known_advisory_base_binding"]
        metadata = authorization["expected_lock_metadata_changes"]
        cases = {
            # This binding on another authorization, active or retired.
            "binding on braces": (
                rel000.BRACES_KNOWN_ADVISORY_ID, "known_advisory_base_binding", binding
            ),
            "binding on SEC-2026-13": (
                rel000.OPENAPI_YAMLREADER_REMEDIATION_ID, "known_advisory_base_binding", binding
            ),
            "binding on retired SEC-2026-14": (
                rel000.VITE_REMEDIATION_ID, "known_advisory_base_binding", binding
            ),
            # The rebinding authorizations cannot swap their bindings.
            "SEC-2026-14 binding here": (
                rel000.ZOD_REMEDIATION_ID,
                "known_advisory_base_binding",
                rel000.VITE_KNOWN_ADVISORY_BASE_BINDING,
            ),
            # Metadata line changes exist only on SEC-2026-14 and here, each with its own lines.
            "metadata on retired SEC-2026-14": (
                rel000.VITE_REMEDIATION_ID, "expected_lock_metadata_changes", metadata
            ),
            "SEC-2026-14 metadata here": (
                rel000.ZOD_REMEDIATION_ID,
                "expected_lock_metadata_changes",
                rel000.VITE_LOCK_METADATA_CHANGES,
            ),
            "metadata on braces": (
                rel000.BRACES_KNOWN_ADVISORY_ID, "expected_lock_metadata_changes", metadata
            ),
            "metadata on SEC-2026-11": (
                rel000.NEXT_SHARP_SOURCEMAP_REMEDIATION_ID,
                "expected_lock_metadata_changes",
                metadata,
            ),
        }
        for label, (target, field, value) in cases.items():
            with self.subTest(case=label):
                policy = copy.deepcopy(self.policy_value)
                for item in [*policy["historical_remediations"], *policy["active_remediations"]]:
                    if item["id"] == target:
                        item[field] = copy.deepcopy(value)
                path = self.root / "policy.json"
                path.write_text(json.dumps(policy), encoding="utf-8")
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                )

    def test_exact_generated_dependency_graph_is_accepted(self):
        root, base, authorization = self.dependency_repo()
        result = self.validate_dependency(root, base, authorization)
        self.assertEqual("AUTHORIZED_SECURITY_REMEDIATION", result["dependency_diff_against_base"])
        self.assertEqual([self.LOCK, self.WORKSPACE], result["changed_dependency_files"])
        self.assertFalse(result["dependency_manifest_changed"])
        self.assertTrue(result["dependency_workspace_changed"])
        self.assertEqual(["4.6.6"], result["zod_versions"])
        self.assertEqual(["zod@<4.6.6"], result["zod_override_selectors"])
        self.assertEqual("next@16.4.1>sharp", result["sharp_override_selector"])
        self.assertEqual(["0.35.5"], result["sharp_versions"])
        self.assertEqual(475, result["lock_package_count"])
        self.assertEqual(authorization["expected_lockfile_sha256"], result["lockfile_sha256"])

    def test_generated_graph_is_exactly_the_owner_table(self):
        """Every changed line is the zod move, its integrity, the override or the peer line."""

        authorization = self.authorization()
        self.assertEqual(self.base_file(self.MANIFEST), self.target_file(self.MANIFEST))
        # The workspace is the base plus the one override line, right before the Sharp edge.
        base_workspace = self.base_file(self.WORKSPACE).decode("utf-8").splitlines()
        workspace = self.target_file(self.WORKSPACE).decode("utf-8").splitlines()
        added = workspace.index(self.OVERRIDE.rstrip("\n"))
        self.assertEqual(self.SHARP_EDGE.rstrip("\n"), workspace[added + 1])
        self.assertEqual(base_workspace, workspace[:added] + workspace[added + 1 :])
        # The lockfile is the base plus the same override line, with lines changed in place.
        base_lines = self.base_file(self.LOCK).decode("utf-8").splitlines()
        lines = self.target_file(self.LOCK).decode("utf-8").splitlines()
        added = lines.index(self.LOCK_OVERRIDE.rstrip("\n"))
        self.assertEqual("  next@16.4.1>sharp: 0.35.5", lines[added + 1])
        self.assertEqual(1, lines.count(self.LOCK_OVERRIDE.rstrip("\n")))
        lines = lines[:added] + lines[added + 1 :]
        changed = [
            (old, new) for old, new in zip(base_lines, lines, strict=True) if old != new
        ]
        self.assertEqual(8, len(changed))
        metadata = {
            (item["from"], item["to"]) for item in authorization["expected_lock_metadata_changes"]
        }
        integrity = (
            "    resolution: {integrity: "
            f"{authorization['expected_lock_integrities']['zod@4.6.6']}}}"
        )

        def moved_back(line: str) -> str:
            line = re.sub(r"(?<![\w/.-])zod@4\.6\.6(?=[:'\"()]|$)", "zod@4.4.3", line)
            return re.sub(r"^(\s+'?)zod('?: )4\.6\.6(?=\(|$)", r"\g<1>zod\g<2>4.4.3", line)

        kinds = {"move": 0, "integrity": 0, "metadata": 0}
        for old, new in changed:
            if (old, new) in metadata:
                kinds["metadata"] += 1
            elif new == integrity:
                kinds["integrity"] += 1
            else:
                self.assertEqual(old, moved_back(new))
                kinds["move"] += 1
        self.assertEqual({"move": 6, "integrity": 1, "metadata": 1}, kinds)

    def test_file_outside_allowlist_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        (root / "apps/web/eslint.config.mjs").write_text("export default [];\n", encoding="utf-8")
        self.assert_reason(
            "SECURITY_REMEDIATION_FILE_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_manifest_never_changes(self):
        for label, old, new in (
            ("a direct zod pin", '"typescript": "5.9.3",', '"typescript": "5.9.3",\n    "zod": "4.6.6",'),
            ("another dependency", '"typescript": "5.9.3"', '"typescript": "5.9.4"'),
            ("eslint-config-next moved", '"eslint-config-next": "16.4.1"', '"eslint-config-next": "16.4.2"'),
        ):
            with self.subTest(case=label):
                root, base, authorization = self.dependency_repo()
                self.rewrite(root / self.MANIFEST, old, new)
                failure = self.assert_reason(
                    "UNAUTHORIZED_DEPENDENCY_FILE_CHANGED",
                    lambda: self.validate_dependency(root, base, authorization),
                )
                self.assertEqual([self.MANIFEST], failure.details["files"])
        # Even an authorization that listed the manifest could not move it.
        root, base, authorization = self.dependency_repo()
        self.rewrite(root / self.MANIFEST, '"typescript": "5.9.3"', '"typescript": "5.9.4"')
        authorization["allowed_dependency_files"].append(self.MANIFEST)
        authorization["required_dependency_files"].append(self.MANIFEST)
        self.assert_reason(
            "UNAUTHORIZED_DEPENDENCY_MANIFEST_CHANGE",
            lambda: self.validate_dependency(root, base, authorization),
        )
        root, base, authorization = self.dependency_repo()
        authorization["allowed_direct_packages"] = ["zod"]
        self.assert_reason(
            "SECURITY_REMEDIATION_DIRECT_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_workspace_adds_only_the_zod_override(self):
        for label, old, new, reason in (
            ("another target", self.OVERRIDE, '  "zod@<4.6.6": 4.6.7\n', "SECURITY_REMEDIATION_OVERRIDE_INVALID"),
            ("unscoped selector", self.OVERRIDE, "  zod: 4.6.6\n", "SECURITY_REMEDIATION_OVERRIDE_INVALID"),
            ("after the Sharp edge", self.OVERRIDE + self.SHARP_EDGE, self.SHARP_EDGE + self.OVERRIDE, "SECURITY_REMEDIATION_OVERRIDE_INVALID"),
            ("Sharp moved", self.SHARP_EDGE, '  "next@16.4.1>sharp": 0.35.4\n', "SECURITY_REMEDIATION_OVERRIDE_INVALID"),
            ("override dropped", '  "source-map-js@<1.2.2": 1.2.2\n', "", "SECURITY_REMEDIATION_OVERRIDE_INVALID"),
            ("a second new override", self.OVERRIDE, self.OVERRIDE + '  "zod-validation-error": 4.0.2\n', "SECURITY_REMEDIATION_OVERRIDE_INVALID"),
            # Without the new override, the workspace is no longer a changed, required file.
            ("override missing", self.OVERRIDE, "", "SECURITY_REMEDIATION_DEPENDENCY_SCOPE_INVALID"),
        ):
            with self.subTest(case=label):
                root, base, authorization = self.dependency_repo()
                self.rewrite(root / self.WORKSPACE, old, new)
                self.assert_reason(
                    reason, lambda: self.validate_dependency(root, base, authorization)
                )
        # A selector the base already carries is not a new override.
        root, base, authorization = self.dependency_repo()
        authorization["expected_override_additions"][0]["selector"] = "postcss"
        self.assert_reason(
            "SECURITY_REMEDIATION_OVERRIDE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )
        # Nor is one the base workspace already declared, even with the line added again:
        # commit a base whose workspace has it (the lockfile stays the base's), then add it
        # a second time on top of the generated lockfile.
        root, _, authorization = self.dependency_repo()
        workspace = self.target_file(self.WORKSPACE).decode("utf-8")
        (root / self.LOCK).write_bytes(self.base_file(self.LOCK))
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "base with override"], cwd=root, check=True)
        base = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        (root / self.LOCK).write_bytes(self.target_file(self.LOCK))
        (root / self.WORKSPACE).write_text(
            workspace.replace(self.OVERRIDE, self.OVERRIDE * 2), encoding="utf-8"
        )
        self.assert_reason(
            "SECURITY_REMEDIATION_OVERRIDE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )
        # The workspace must also equal the declared override set, not only the base lines.
        root, base, authorization = self.dependency_repo()
        authorization["allowed_overrides"]["postcss"] = "8.5.24"
        self.assert_reason(
            "SECURITY_REMEDIATION_OVERRIDE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_defense_in_depth_checks_hold_without_the_exact_graph(self):
        """Each lockfile check after the exact graph still fails closed on its own."""

        def tampered(old: str, new: str, count_delta: int = 0):
            root, base, authorization = self.dependency_repo()
            self.rewrite(root / self.LOCK, old, new)
            lock = (root / self.LOCK).read_bytes()
            authorization["expected_lockfile_sha256"] = hashlib.sha256(lock).hexdigest()
            authorization["expected_lock_package_count"] += count_delta
            return root, base, authorization

        cases = (
            # The vulnerable zod kept next to the patched one.
            (
                "vulnerable zod kept",
                "\n  zod@4.6.6:\n",
                "\n  zod@4.4.3:\n    resolution: {integrity: sha512-"
                + "A" * 86
                + "==}\n\n  zod@4.6.6:\n",
                1,
                "SECURITY_REMEDIATION_LOCK_VERSION_INVALID",
            ),
            # Sharp off its protected version.
            ("Sharp moved", "\n  sharp@0.35.5:\n", "\n  sharp@0.35.6:\n", 0, "LOCKFILE_INCONSISTENT"),
            # The lockfile without the new override or the Sharp edge.
            ("override missing", self.LOCK_OVERRIDE, "", 0, "LOCKFILE_INCONSISTENT"),
            ("Sharp edge missing", "  next@16.4.1>sharp: 0.35.5\n", "", 0, "LOCKFILE_INCONSISTENT"),
        )
        for label, old, new, count_delta, reason in cases:
            with self.subTest(case=label):
                root, base, authorization = tampered(old, new, count_delta)
                with patch.object(rel000, "validate_next_sharp_sourcemap_exact_lock_graph"):
                    self.assert_reason(
                        reason, lambda: self.validate_dependency(root, base, authorization)
                    )

    def test_every_dependency_file_must_change(self):
        for relative in (self.LOCK, self.WORKSPACE):
            with self.subTest(unchanged=relative):
                root, base, authorization = self.dependency_repo()
                (root / relative).write_bytes(self.base_file(relative))
                self.assert_reason(
                    "SECURITY_REMEDIATION_DEPENDENCY_SCOPE_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )

    def test_lock_change_outside_the_authorized_graph_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        # Any package other than zod keeps its base bytes.
        self.rewrite(root / self.LOCK, "\n  react@19.2.7:\n", "\n  react@19.2.8:\n")
        failure = self.assert_reason(
            "LOCKFILE_GRAPH_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )
        self.assertEqual("react@19.2.8", failure.details["package"])

    def test_every_moved_reference_must_follow_the_table(self):
        for label, old, new in (
            # The react-hooks snapshot keeps the vulnerable zod.
            (
                "react-hooks zod reference",
                "      zod: 4.6.6\n      zod-validation-error: 4.0.2(zod@4.6.6)\n",
                "      zod: 4.4.3\n      zod-validation-error: 4.0.2(zod@4.6.6)\n",
            ),
            # The reference that closes the peer suffix keeps the vulnerable zod.
            (
                "peer suffix reference",
                "      zod-validation-error: 4.0.2(zod@4.6.6)\n",
                "      zod-validation-error: 4.0.2(zod@4.4.3)\n",
            ),
            # The zod-validation-error snapshot key keeps the vulnerable peer.
            (
                "peer suffix snapshot key",
                "  zod-validation-error@4.0.2(zod@4.6.6):\n",
                "  zod-validation-error@4.0.2(zod@4.4.3):\n",
            ),
            # The lockfile does not apply the new override.
            ("lockfile override missing", self.LOCK_OVERRIDE, ""),
            # The lockfile applies it somewhere else.
            (
                "lockfile override moved",
                self.LOCK_OVERRIDE + "  next@16.4.1>sharp: 0.35.5\n",
                "  next@16.4.1>sharp: 0.35.5\n" + self.LOCK_OVERRIDE,
            ),
            # A wider override would add another lockfile override line.
            ("unscoped lockfile override", self.LOCK_OVERRIDE, "  zod: 4.6.6\n"),
            # Another peer range rewritten by an override is metadata outside the table.
            (
                "another peer range",
                "      eslint: ^3.0.0 || ^4.0.0 || ^5.0.0 || ^6.0.0 || ^7.0.0 || ^8.0.0-0 || "
                "^9.0.0 || ^10.0.0\n",
                "      eslint: 9.39.5\n",
            ),
        ):
            with self.subTest(case=label):
                root, base, authorization = self.dependency_repo()
                self.rewrite(root / self.LOCK, old, new)
                self.assert_reason(
                    "LOCKFILE_GRAPH_SCOPE_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )

    def test_metadata_line_changes_only_as_declared(self):
        for label, old, new in (
            # The recorded peer range left as the package declares it.
            ("peer range kept", "    peerDependencies:\n      zod: 4.6.6\n", "    peerDependencies:\n      zod: ^3.25.0 || ^4.0.0\n"),
            ("another peer value", "    peerDependencies:\n      zod: 4.6.6\n", "    peerDependencies:\n      zod: ^4.6.6\n"),
            ("peer dropped", "    peerDependencies:\n      zod: 4.6.6\n", ""),
            ("a new deprecation", "\n  zod@4.6.6:\n", "\n  zod@4.6.6:\n    deprecated: anything\n"),
        ):
            with self.subTest(case=label):
                root, base, authorization = self.dependency_repo()
                self.rewrite(root / self.LOCK, old, new)
                self.assert_reason(
                    "LOCKFILE_GRAPH_SCOPE_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )
        # A declared metadata line the base no longer carries means a different base graph.
        authorization = self.authorization()
        base_lock = self.base_file(self.LOCK).decode("utf-8")
        self.assertEqual(1, base_lock.count("      zod: ^3.25.0 || ^4.0.0\n"))
        self.assert_reason(
            "BASE_LOCK_GRAPH_UNEXPECTED",
            lambda: rel000.validate_next_sharp_sourcemap_exact_lock_graph(
                base_lock.replace(
                    "      zod: ^3.25.0 || ^4.0.0\n", "      zod: ^4.0.0\n", 1
                ),
                self.target_file(self.LOCK).decode("utf-8"),
                authorization,
                "zod",
            ),
        )

    def test_another_target_version_is_rejected(self):
        for label, replacements in (
            ("zod 4.6.7", (("zod@4.6.6", "zod@4.6.7"), ("zod: 4.6.6", "zod: 4.6.7"))),
            ("zod 4.4.3 kept", (("zod@4.6.6", "zod@4.4.3"), ("      zod: 4.6.6\n      zod-validation-error", "      zod: 4.4.3\n      zod-validation-error"))),
        ):
            with self.subTest(case=label):
                root, base, authorization = self.dependency_repo()
                path = root / self.LOCK
                text = path.read_text(encoding="utf-8")
                for old, new in replacements:
                    text = text.replace(old, new)
                path.write_text(text, encoding="utf-8")
                self.assert_reason(
                    "LOCKFILE_GRAPH_SCOPE_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )
        root, base, authorization = self.dependency_repo()
        authorization["expected_lock_version_replacements"]["zod"]["to"] = ["4.6.6-beta.0"]
        self.assert_reason(
            "PRERELEASE_DEPENDENCY_REJECTED",
            lambda: self.validate_dependency(root, base, authorization),
        )
        root, base, authorization = self.dependency_repo()
        authorization["expected_override_additions"][0]["to"] = "4.6.6-canary.1"
        self.assert_reason(
            "PRERELEASE_DEPENDENCY_REJECTED",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_moved_integrity_is_exactly_the_registry_one(self):
        root, base, authorization = self.dependency_repo()
        path = root / self.LOCK
        text = path.read_text(encoding="utf-8")
        marker = "\n  zod@4.6.6:\n    resolution: {integrity: sha512-"
        start = text.index(marker) + len(marker)
        path.write_text(
            text[:start] + ("B" if text[start] != "B" else "C") + text[start + 1 :],
            encoding="utf-8",
        )
        failure = self.assert_reason(
            "LOCKFILE_GENERATED_GRAPH_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )
        self.assertEqual("zod@4.6.6", failure.details["package"])
        # The integrity of a package that does not move keeps its base bytes.
        root, base, authorization = self.dependency_repo()
        path = root / self.LOCK
        text = path.read_text(encoding="utf-8")
        marker = "\n  zod-validation-error@4.0.2:\n    resolution: {integrity: sha512-"
        start = text.index(marker) + len(marker)
        path.write_text(
            text[:start] + ("B" if text[start] != "B" else "C") + text[start + 1 :],
            encoding="utf-8",
        )
        self.assert_reason(
            "LOCKFILE_GRAPH_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_lockfile_keeps_sharp_on_its_exact_target(self):
        root, base, authorization = self.dependency_repo()
        authorization["target_sharp_version"] = "0.35.4"
        failure = self.assert_reason(
            "LOCKFILE_INCONSISTENT",
            lambda: self.validate_dependency(root, base, authorization),
        )
        self.assertEqual(["0.35.5"], failure.details["actual"])

    def test_generated_lockfile_drift_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        path = root / self.LOCK
        path.write_bytes(path.read_bytes() + b"\n")
        self.assert_reason(
            "LOCKFILE_GRAPH_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )
        root, base, authorization = self.dependency_repo()
        authorization["expected_lockfile_sha256"] = "0" * 64
        self.assert_reason(
            "LOCKFILE_GENERATED_GRAPH_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )
        root, base, authorization = self.dependency_repo()
        authorization["expected_lock_package_count"] = 476
        self.assert_reason(
            "LOCKFILE_PACKAGE_COUNT_CHANGED",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_base_lockfile_must_be_the_authorized_vulnerable_graph(self):
        authorization = self.authorization()
        base_lock = self.base_file(self.LOCK).decode("utf-8")
        lock = self.target_file(self.LOCK).decode("utf-8")
        rel000.validate_next_sharp_sourcemap_exact_lock_graph(base_lock, lock, authorization, "zod")
        for label, old, new in (
            ("another zod", "\n  zod@4.4.3:\n", "\n  zod@4.4.2:\n"),
            ("override already there", "  next@16.4.1>sharp: 0.35.5\n", self.LOCK_OVERRIDE + "  next@16.4.1>sharp: 0.35.5\n"),
            ("no Sharp anchor", "  next@16.4.1>sharp: 0.35.5\n", "  next@16.4.2>sharp: 0.35.5\n"),
        ):
            with self.subTest(case=label):
                self.assert_reason(
                    "BASE_LOCK_GRAPH_UNEXPECTED",
                    lambda: rel000.validate_next_sharp_sourcemap_exact_lock_graph(
                        base_lock.replace(old, new, 1), lock, authorization, "zod"
                    ),
                )

    def test_real_audits_and_issue_are_pending_merge(self):
        authorization = self.authorization()
        result = self.security()
        self.assertEqual(rel000.SECURITY_REMEDIATION, result["mode"])
        self.assertEqual("REMEDIATED_PENDING_MERGE", result["dependency_security_status"])
        self.assertEqual(
            "BLOCKED_BY_SECURITY_REMEDIATION_MERGE_AND_OWNER_DECISION",
            result["release_candidate_status"],
        )
        # The braces advisory is in neither audit, so nothing binds Issue #180 in this run.
        self.assertEqual(
            [
                ("Issue #5", "CLOSED", 1, "REMEDIATED"),
                ("Issue #315", "OPEN", 1, "REMEDIATED_PENDING_MERGE"),
            ],
            [
                (item["id"], item["state"], item["tracked_advisories"], item["remediation_status"])
                for item in result["known_security_issues"]
            ],
        )
        self.assertEqual([], result["accepted_known_advisories"])
        self.assertEqual([], result["remaining_advisory_ids"])
        self.assertEqual([self.ADVISORY], result["removed_advisory_ids"])
        self.assertEqual(
            [
                {
                    "advisory_id": self.ADVISORY,
                    "package": "zod",
                    "severity": "high",
                    "tracking_issue": "Issue #315",
                    "remediation_status": "REMEDIATED_PENDING_MERGE",
                }
            ],
            result["remediated_advisories"],
        )
        self.assertEqual(authorization["expected_base_totals"], result["base_totals"])
        self.assertEqual(authorization["expected_branch_totals"], result["branch_totals"])
        self.assertIsNone(result["related_security_issue"])
        rel000.assert_redacted(result["remediated_advisories"])

    def test_sanitized_pnpm_audit_matches_the_authorized_baseline(self):
        """sanitize-audit turns the real pnpm 11.15.1 audits into the authorized sets."""

        base_source = self.root / "pnpm-base.json"
        base_source.write_text(
            json.dumps(
                {
                    "advisories": {
                        "1243066": {
                            "findings": [
                                {
                                    "version": "4.4.3",
                                    "paths": [
                                        ".>eslint-config-next>eslint-plugin-react-hooks>zod",
                                        ".>eslint-config-next>eslint-plugin-react-hooks>"
                                        "zod-validation-error>zod",
                                    ],
                                    "dev": True,
                                    "optional": False,
                                    "bundled": False,
                                }
                            ],
                            "id": 1243066,
                            "title": "Zod can exhaust memory while validating oversized "
                            "constrained collections",
                            "module_name": "zod",
                            "vulnerable_versions": "<4.6.6",
                            "patched_versions": ">=4.6.6",
                            "severity": "high",
                            "cwe": "CWE-770",
                            "github_advisory_id": self.ADVISORY,
                            "url": f"https://github.com/advisories/{self.ADVISORY}",
                        }
                    },
                    "metadata": {
                        "vulnerabilities": {
                            "info": 0,
                            "low": 0,
                            "moderate": 0,
                            "high": 1,
                            "critical": 0,
                        },
                        "dependencies": 75,
                        "devDependencies": 363,
                        "optionalDependencies": 94,
                        "totalDependencies": 475,
                    },
                }
            ),
            encoding="utf-8",
        )
        output = self.root / "base-audit.json"
        rel000.sanitize_audit(base_source, output, True, 1)
        sanitized = json.loads(output.read_text(encoding="utf-8"))
        self.assertEqual(self.audit([self.zod_advisory()]), sanitized)
        authorization = self.authorization()
        self.assertEqual(authorization["expected_base_totals"], sanitized["totals"])
        self.assertEqual(
            authorization["expected_base_packages"],
            {item["advisory_id"]: item["package"] for item in sanitized["advisories"]},
        )
        # The branch audit is pnpm's clean report, exit code 0.
        branch_source = self.root / "pnpm-branch.json"
        branch_source.write_text(
            json.dumps(
                {
                    "advisories": {},
                    "metadata": {
                        "vulnerabilities": {
                            "info": 0,
                            "low": 0,
                            "moderate": 0,
                            "high": 0,
                            "critical": 0,
                        },
                        "dependencies": 75,
                        "devDependencies": 363,
                        "optionalDependencies": 94,
                        "totalDependencies": 475,
                    },
                }
            ),
            encoding="utf-8",
        )
        output = self.root / "branch-audit.json"
        rel000.sanitize_audit(branch_source, output, True, 0)
        sanitized = json.loads(output.read_text(encoding="utf-8"))
        self.assertEqual(self.audit([]), sanitized)
        self.assertEqual(authorization["expected_branch_totals"], sanitized["totals"])

    def test_retained_advisory_is_rejected_or_blocks(self):
        self.assert_reason(
            "BRANCH_AUDIT_NOT_ZERO",
            lambda: self.security(branch=self.audit([self.zod_advisory()])),
        )
        # A different advisory on the branch is new, whatever the totals say.
        other = {**self.zod_advisory(), "advisory_id": "GHSA-aaaa-bbbb-cccc"}
        self.assert_reason(
            "BRANCH_AUDIT_NOT_ZERO",
            lambda: self.security(branch=self.audit([other])),
        )

    def test_base_audit_must_match_the_authorized_baseline(self):
        # An empty base or the earlier base with the withdrawn braces advisory back.
        for label, advisories in (
            ("empty", []),
            ("braces back", [self.zod_advisory(), self.braces_advisory()]),
        ):
            with self.subTest(case=label):
                self.assert_reason(
                    "BASE_AUDIT_UNEXPECTED",
                    lambda: self.security(base=self.audit(advisories)),
                )
        advisory = {**self.zod_advisory(), "package": "zod-validation-error"}
        self.assert_reason(
            "BASE_AFFECTED_PACKAGES_UNEXPECTED",
            lambda: self.security(base=self.audit([advisory])),
        )
        advisory = {**self.zod_advisory(), "advisory_id": "GHSA-aaaa-bbbb-cccc"}
        self.assert_reason(
            "BASE_ADVISORY_SET_UNEXPECTED",
            lambda: self.security(base=self.audit([advisory])),
        )

    def test_tracking_issue_must_be_open_exact_and_not_cite_braces(self):
        self.assert_reason(
            "ADDITIONAL_SECURITY_ISSUE_STATE_INVALID",
            lambda: self.security(tracking=self.tracking(state="CLOSED")),
        )
        for ids in (
            [],
            [self.ADVISORY, self.KNOWN_ADVISORY],
            [self.ADVISORY, "GHSA-aaaa-bbbb-cccc"],
            [self.KNOWN_ADVISORY],
        ):
            with self.subTest(ids=ids):
                self.assert_reason(
                    "ADDITIONAL_SECURITY_TRACKING_INVALID",
                    lambda: self.security(tracking=self.tracking(tracked=ids)),
                )
        tracking = self.tracking()
        tracking["title"] = "SEC-2026-15: remediate zod advisory"
        self.assert_reason(
            "ADDITIONAL_SECURITY_TRACKING_INVALID", lambda: self.security(tracking=tracking)
        )

    def test_withdrawn_braces_advisory_binds_nothing_while_absent(self):
        root, base, _ = self.dependency_repo()
        # Absent from both audits, braces is not resolved, whatever Issue #180 says.
        for known_issues in ([self.known_issue()], [self.known_issue(state="CLOSED")], []):
            with self.subTest(known_issues=len(known_issues)):
                self.assertEqual(
                    [], self.accepted(root, base, self.tracking(known_issues=known_issues))
                )

    def test_base_binding_reads_the_previous_bytes_only_in_this_remediation(self):
        """Were braces reported again, this run would read the base against its old bytes."""

        root, base, authorization = self.dependency_repo()
        with_braces = self.audit([self.zod_advisory(), self.braces_advisory()])
        branch_braces = self.audit([self.braces_advisory()])
        accepted = self.accepted(root, base, base_audit=with_braces, branch_audit=branch_braces)
        self.assertEqual(
            [rel000.BRACES_KNOWN_ADVISORY_ID], [item["remediation_id"] for item in accepted]
        )
        self.assertEqual(authorization["expected_lockfile_sha256"], accepted[0]["lockfile_sha256"])
        # Normal mode and any other remediation read the base against the rebound bytes.
        for remediation in ({}, self.braces()):
            with self.subTest(remediation=remediation.get("id")):
                self.assert_reason(
                    "KNOWN_ADVISORY_LOCK_GRAPH_CHANGED",
                    lambda: self.accepted(
                        root,
                        base,
                        remediation=remediation,
                        base_audit=with_braces,
                        branch_audit=branch_braces,
                    ),
                )
        for field, value in (
            ("expected_lockfile_sha256", "0" * 64),
            ("advisory_id", "GHSA-aaaa-bbbb-cccc"),
        ):
            with self.subTest(tampered=field):
                tampered = copy.deepcopy(authorization)
                tampered["known_advisory_base_binding"][field] = value
                self.assert_reason(
                    "KNOWN_ADVISORY_LOCK_GRAPH_CHANGED",
                    lambda: self.accepted(
                        root,
                        base,
                        remediation=tampered,
                        base_audit=with_braces,
                        branch_audit=branch_braces,
                    ),
                )
        # The branch can never keep the base bytes: it is read against the rebound ones.
        (root / self.LOCK).write_bytes(self.base_file(self.LOCK))
        self.assert_reason(
            "KNOWN_ADVISORY_LOCK_GRAPH_CHANGED",
            lambda: self.accepted(root, base, base_audit=with_braces, branch_audit=branch_braces),
        )
        # And the authorized base set no longer holds, so the run fails closed anyway.
        self.assert_reason(
            "BASE_AUDIT_UNEXPECTED",
            lambda: self.security(base=with_braces, branch=branch_braces),
        )

    def test_tested_base_policy_predating_the_rebinding_still_loads(self):
        authorization = self.authorization()
        base_policy = json.loads(self.base_file(rel000.REMEDIATION_POLICY_PATH))
        self.assertNotIn(
            rel000.ZOD_REMEDIATION_ID,
            {
                item["id"]
                for item in [
                    *base_policy["historical_remediations"],
                    *base_policy["active_remediations"],
                ]
            },
        )
        braces = next(
            item
            for item in base_policy["active_remediations"]
            if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
        )["accepted_known_advisory"]
        for field in ("lock_path", "expected_lockfile_sha256"):
            self.assertEqual(authorization["known_advisory_base_binding"][field], braces[field])
        # Only the hash moved, and the loader pins no hash value: the base policy loads both
        # as a tested base and as a tree policy.
        rel000.validate_remediation_policy(copy.deepcopy(base_policy), base_policy=True)
        rel000.validate_remediation_policy(copy.deepcopy(base_policy))
        self.assertEqual(
            ["AUTH-001-OIDC", "ADP-001-AZURE", "OBS-003-OPENTELEMETRY"],
            [
                item["id"]
                for item in rel000.load_base_dependency_admissions(
                    REPOSITORY_ROOT, authorization["authorized_base_sha"]
                )
            ],
        )

    def test_release_evidence_after_merge_is_clean(self):
        """The push run on main tests the merged commit against itself (base = tested)."""

        root, _, _ = self.dependency_repo()
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "merged"], cwd=root, check=True)
        merged = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        result = rel000.validate_dependency_diff(
            root, merged, rel000.NORMAL_RELEASE_EVIDENCE, None, []
        )
        self.assertEqual("CLEAN", result["dependency_diff_against_base"])
        # Were braces reported again, normal mode would accept it on the rebound bytes.
        accepted = self.accepted(
            root,
            merged,
            remediation={},
            base_audit=self.audit([self.braces_advisory()]),
            branch_audit=self.audit([self.braces_advisory()]),
        )
        self.assertEqual(
            self.braces()["accepted_known_advisory"]["expected_lockfile_sha256"],
            accepted[0]["lockfile_sha256"],
        )
        # Against the vulnerable base, normal mode rejects the two dependency files.
        root, base, _ = self.dependency_repo()
        failure = self.assert_reason(
            "DEPENDENCY_FILES_CHANGED",
            lambda: rel000.validate_dependency_diff(
                root, base, rel000.NORMAL_RELEASE_EVIDENCE, None, []
            ),
        )
        self.assertEqual([self.LOCK, self.WORKSPACE], failure.details["files"])

    def test_sharp_runtime_smoke_requires_the_0_35_5_target(self):
        authorization = self.authorization()

        def smoke(version):
            return {
                "result": "SHARP_RUNTIME_SMOKE_PASSED",
                "sharp_version": version,
                "dependency_parent": "next",
                "node_version": "24.13.0",
                "platform": "linux",
                "architecture": "x64",
                "output_format": "png",
                "output_bytes": 95,
            }

        result = rel000.validate_sharp_runtime_smoke(
            smoke("0.35.5"), rel000.SECURITY_REMEDIATION, authorization
        )
        self.assertEqual(("PASSED", "0.35.5"), (result["status"], result["sharp_version"]))
        self.assert_reason(
            "SHARP_RUNTIME_SMOKE_VERSION_INVALID",
            lambda: rel000.validate_sharp_runtime_smoke(
                smoke("0.35.4"), rel000.SECURITY_REMEDIATION, authorization
            ),
        )
        self.assert_reason(
            "SHARP_RUNTIME_SMOKE_NOT_EXECUTED",
            lambda: rel000.validate_sharp_runtime_smoke(
                None, rel000.SECURITY_REMEDIATION, authorization
            ),
        )

    def test_fixture_and_both_workflows_bind_issue_branch_and_remediation(self):
        # The retirement removed this binding from the checkout (K4: the line is back to its
        # 9e55771 form); the tree PR #316 merged (validated_target_sha) carried it in the
        # fixture and in both workflows.
        fixture = json.loads(self.target_file("tests/fixtures/rel-000/security-tracking.json"))
        self.assertEqual(315, fixture["remediation_issues"][rel000.ZOD_REMEDIATION_ID])
        self.assertEqual({rel000.BRACES_KNOWN_ADVISORY_ID: 180}, fixture["known_advisory_issues"])
        for name in ("ci.yml", "pr-validation.yml"):
            workflow = self.target_file(f".github/workflows/{name}").decode("utf-8")
            with self.subTest(workflow=name):
                self.assertIn(
                    "github.head_ref == 'fix/security-2026-15-zod' && 'SEC-2026-15-ZOD'",
                    workflow,
                )
        checkout = json.loads(
            (REPOSITORY_ROOT / "tests/fixtures/rel-000/security-tracking.json").read_text(
                encoding="utf-8"
            )
        )
        self.assertNotIn(rel000.ZOD_REMEDIATION_ID, checkout["remediation_issues"])
        for name in ("ci.yml", "pr-validation.yml"):
            path = f".github/workflows/{name}"
            with self.subTest(retired=name):
                self.assertNotIn(
                    "SEC-2026-15-ZOD", (REPOSITORY_ROOT / path).read_text(encoding="utf-8")
                )


class SignalrCryptographyRemediationPolicyTests(unittest.TestCase):
    """SEC-2026-12: the SignalR.Common, Cryptography.Pkcs and Cryptography.Xml advisories.

    The first NuGet-only security remediation since the MVP-0 freeze. The owner admitted an
    exact graph (2026-10-13): the SignalR client to 10.0.13, transitive pinning repo-wide,
    and Xml and Pkcs pinned to 10.0.13. The 14 SignalR packages move in the integration
    tests only; Xml and Pkcs move in four lock files and become CentralTransitive. Six
    advisories: one SignalR, two Pkcs and three Xml (the last two admitted later the same
    day, "Incluir los 6"), all fixed by that graph.
    """

    ISSUE = "260"
    KNOWN_ADVISORY = "GHSA-vfj7-8cjw-p6xm"
    INTEGRATION_LOCK = "tests/Paqueteria.IntegrationTests/packages.lock.json"
    MIGRATOR_LOCK = "tools/Paqueteria.DatabaseMigrator/packages.lock.json"
    MVP0_BASELINE = "988926c7892af98015be2be9559682f156b2748b"

    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-signalr-cryptography-tests-")
        self.root = Path(self.temp.name)
        self.repository_policy_path = REPOSITORY_ROOT / rel000.REMEDIATION_POLICY_PATH
        current_policy = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
        # PR #261 merged, so the authorization is historical; the regression suite replays it
        # as the active authorization it was while the remediation branch was open.
        signalr_cryptography = copy.deepcopy(
            next(
                item
                for item in current_policy["historical_remediations"]
                if item["id"] == rel000.SIGNALR_CRYPTOGRAPHY_REMEDIATION_ID
            )
        )
        for field in ("status", "validated_target_sha", "tracked_pull_request"):
            signalr_cryptography.pop(field, None)
        self.policy_value = copy.deepcopy(current_policy)
        self.policy_value["historical_remediations"] = [
            item
            for item in self.policy_value["historical_remediations"]
            if item["id"] != rel000.SIGNALR_CRYPTOGRAPHY_REMEDIATION_ID
        ]
        # The braces acceptance was active too, and its original slot was the last active
        # authorization.
        reactivate_retired_braces(self.policy_value)
        self.policy_value["active_remediations"].append(signalr_cryptography)
        self.policy_path = self.root / "active-policy.json"
        self.policy_path.write_text(json.dumps(self.policy_value), encoding="utf-8")

    def tearDown(self) -> None:
        self.temp.cleanup()

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def policy(self):
        return rel000.load_remediation_policy(self.policy_path)

    def authorization(self):
        return copy.deepcopy(
            next(
                item
                for item in self.policy_value["active_remediations"]
                if item["id"] == rel000.SIGNALR_CRYPTOGRAPHY_REMEDIATION_ID
            )
        )

    def base_file(self, relative: str) -> bytes:
        return subprocess.check_output(
            ["git", "show", f"{self.authorization()['authorized_base_sha']}:{relative}"],
            cwd=REPOSITORY_ROOT,
        )

    def retired(self) -> dict[str, Any]:
        policy = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
        return next(
            item
            for item in policy["historical_remediations"]
            if item["id"] == rel000.SIGNALR_CRYPTOGRAPHY_REMEDIATION_ID
        )

    def target_file(self, relative: str) -> bytes:
        """The file exactly as PR #261 validated it (validated_target_sha), not the checkout.

        Later changes may move the checkout past this graph, so the regression suite replays
        the exact target that Foundation CI passed 13/13 on.
        """

        return subprocess.check_output(
            ["git", "show", f"{self.retired()['validated_target_sha']}:{relative}"],
            cwd=REPOSITORY_ROOT,
        )

    def dependency_repo(self):
        """A repository at the authorized base files, then the remediation's files on top.

        The web lockfile is committed unchanged, so the braces accepted known advisory can
        be resolved against the same repository. It is the validated target's, the graph
        braces was bound to when this remediation was validated (SEC-2026-11 bound it), as
        target_braces_advisory reads braces.
        """

        authorization = self.authorization()
        root = Path(tempfile.mkdtemp(prefix="repo-", dir=self.root))
        files = [*authorization["required_dependency_files"], "apps/web/pnpm-lock.yaml"]
        for relative in files:
            path = root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(
                self.target_file(relative)
                if relative == "apps/web/pnpm-lock.yaml"
                else self.base_file(relative)
            )
        subprocess.run(["git", "init", "-q"], cwd=root, check=True)
        subprocess.run(
            ["git", "config", "user.email", "rel000@example.invalid"], cwd=root, check=True
        )
        subprocess.run(["git", "config", "user.name", "REL-000 Tests"], cwd=root, check=True)
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "base"], cwd=root, check=True)
        base = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        for relative in authorization["required_dependency_files"]:
            (root / relative).write_bytes(self.target_file(relative))
        return root, base, authorization

    def validate_dependency(self, root, base, authorization=None):
        return rel000.validate_dependency_diff(
            root,
            base,
            rel000.SECURITY_REMEDIATION,
            authorization or self.authorization(),
        )

    @staticmethod
    def rewrite(path: Path, old: str, new: str) -> None:
        text = path.read_text(encoding="utf-8")
        assert old in text, old
        path.write_text(text.replace(old, new, 1), encoding="utf-8")

    @staticmethod
    def edit_lock(path: Path, mutate) -> None:
        """Mutate a lockfile and write it back exactly as NuGet formats it."""

        value = json.loads(path.read_text(encoding="utf-8"))
        mutate(value["dependencies"]["net10.0"])
        path.write_text(json.dumps(value, indent=2) + "\n", encoding="utf-8")

    def policy_with(self, mutate) -> Path:
        value = copy.deepcopy(self.policy_value)
        for item in value["active_remediations"]:
            if item["id"] == rel000.SIGNALR_CRYPTOGRAPHY_REMEDIATION_ID:
                mutate(item)
        path = self.root / "policy.json"
        path.write_text(json.dumps(value), encoding="utf-8")
        return path

    @staticmethod
    def nuget_advisory(advisory_id, package, severity, path_count):
        """One advisory exactly as sanitize-audit records a NuGet finding."""

        return {
            "advisory_id": advisory_id.upper(),
            "package": package,
            "installed_versions": ["10.0.10"],
            "severity": severity,
            "affected_range": "10.0.10",
            "patched_range": "consult-advisory",
            "direct_or_transitive": "transitive",
            "dependency_path_count": path_count,
            "fix_available": False,
            "fix_compatibility": "requires_compatibility_assessment",
        }

    def braces_advisory(self):
        return {
            "advisory_id": self.KNOWN_ADVISORY,
            "package": "braces",
            "installed_versions": ["3.0.3"],
            "severity": "high",
            "affected_range": "<=3.0.3",
            "patched_range": ">=3.0.4",
            "direct_or_transitive": "transitive",
            "dependency_path_count": 1,
            "fix_available": True,
            "fix_compatibility": "requires_compatibility_assessment",
        }

    def base_advisories(self):
        """The sanitized base audit of fbc77db: six NuGet (contract and integration) + braces."""

        return [
            self.nuget_advisory(
                "GHSA-2fmv-rv2c-59x7", "System.Security.Cryptography.Pkcs", "moderate", 2
            ),
            self.nuget_advisory(
                "GHSA-334f-vvp4-7g6p", "Microsoft.AspNetCore.SignalR.Common", "high", 1
            ),
            self.nuget_advisory(
                "GHSA-7hqp-7c5m-4vq6", "System.Security.Cryptography.Xml", "high", 2
            ),
            self.nuget_advisory(
                "GHSA-846f-f764-76mx", "System.Security.Cryptography.Pkcs", "high", 2
            ),
            self.nuget_advisory(
                "GHSA-c399-9853-6jmj", "System.Security.Cryptography.Xml", "high", 2
            ),
            self.nuget_advisory(
                "GHSA-r955-8q5j-3h83", "System.Security.Cryptography.Xml", "high", 2
            ),
            self.braces_advisory(),
        ]

    @staticmethod
    def audit(advisories):
        values = copy.deepcopy(advisories)
        totals = {
            key: sum(item["severity"] == key for item in values)
            for key in ("critical", "high", "moderate", "low")
        }
        totals["total"] = len(values)
        return {
            "format_version": "paquetenvia-rel000-audit-v1",
            "command_executed": True,
            "command_exit_code": 1 if values else 0,
            "parse_succeeded": True,
            "totals": totals,
            "affected_packages": sorted({item["package"] for item in values}),
            "advisories": values,
        }

    def known_issue(self, **changes):
        braces = next(
            item
            for item in self.policy_value["active_remediations"]
            if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
        )
        issue = {
            "number": 180,
            "state": "OPEN",
            "title": braces["tracked_issue_title"],
            "url": "https://github.com/example/issues/180",
            "tracked_advisory_ids": [self.KNOWN_ADVISORY.upper()],
        }
        issue.update(changes)
        return issue

    def tracking(self, state="OPEN", tracked=None, known_issues=None):
        authorization = self.authorization()
        return {
            "number": 260,
            "state": state,
            "title": authorization["tracked_issue_title"],
            "url": "https://github.com/example/issues/260",
            "tracked_advisory_ids": sorted(
                value.upper()
                for value in (
                    authorization["issue_advisories"][self.ISSUE] if tracked is None else tracked
                )
            ),
            # CI always attaches the SEC-2026-08 related Issue; SEC-2026-12 ignores it.
            "related_issue": {
                "number": 40,
                "state": "CLOSED",
                "title": "SEC-2026-08: remediate transitive SSH.NET advisory",
                "url": "https://github.com/example/issues/40",
                "tracked_advisory_ids": ["GHSA-Q939-RPR3-3284"],
            },
            "known_advisory_issues": [self.known_issue()] if known_issues is None else known_issues,
        }

    @staticmethod
    def issue5():
        return {
            "number": 5,
            "state": "CLOSED",
            "title": "Sharp historical remediation",
            "url": "https://github.com/example/issues/5",
            "tracked_advisory_ids": [rel000.ISSUE5_ADVISORY],
        }

    def target_braces_advisory(self) -> dict[str, Any]:
        """The braces accepted known advisory exactly as the validated target declared it.

        SEC-2026-14 and SEC-2026-15 later rebound it and the advisory was then retired, so the
        replay reads braces on the graph it had when this remediation was validated, as the
        SEC-2026-11 and SEC-2026-14 replays do.
        """

        target_policy = json.loads(self.target_file(rel000.REMEDIATION_POLICY_PATH))
        return copy.deepcopy(
            next(
                entry["accepted_known_advisory"]
                for entry in target_policy["active_remediations"]
                if entry["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
            )
        )

    def replay_policy(self):
        """The loaded policy with braces bound as it was when this remediation was validated."""

        policy = self.policy()
        for item in policy["active_remediations"]:
            if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID:
                item["accepted_known_advisory"] = self.target_braces_advisory()
        return policy

    def accepted(self, root, base, tracking=None):
        return rel000.resolve_accepted_known_advisories(
            root,
            base,
            self.replay_policy(),
            tracking if tracking is not None else self.tracking(),
            self.audit(self.base_advisories()),
            self.audit([self.braces_advisory()]),
            self.authorization(),
        )

    def security(self, tracking=None, base=None, branch=None, accepted=None):
        tracking = tracking if tracking is not None else self.tracking()
        base = base if base is not None else self.audit(self.base_advisories())
        branch = branch if branch is not None else self.audit([self.braces_advisory()])
        if accepted is None:
            root, base_sha, _ = self.dependency_repo()
            accepted = self.accepted(root, base_sha)
        return rel000.validate_issue_and_audit(
            self.issue5(),
            tracking,
            base,
            branch,
            {
                "dependency_diff_against_base": "AUTHORIZED_SECURITY_REMEDIATION",
                "vulnerable_lock_versions": [],
            },
            rel000.SECURITY_REMEDIATION,
            self.authorization(),
            accepted,
        )

    def test_merged_authorization_is_historical_and_not_active(self):
        policy = rel000.load_remediation_policy(self.repository_policy_path)
        retired = {item["id"]: item for item in policy["historical_remediations"]}[
            rel000.SIGNALR_CRYPTOGRAPHY_REMEDIATION_ID
        ]
        self.assertEqual("MERGED", retired["status"])
        self.assertEqual(261, retired["tracked_pull_request"])
        # The head Foundation CI passed 13/13 on, as #208 pinned PR #206's head; its tree is
        # the one main got from merge commit a29ab4a.
        self.assertEqual(
            "bfe9c1b671caa29aacd0db9eb2a2656a2fcd92fd", retired["validated_target_sha"]
        )
        self.assertEqual(
            b"",
            subprocess.check_output(
                ["git", "diff", "--name-only", retired["validated_target_sha"], "a29ab4a"],
                cwd=REPOSITORY_ROOT,
            ),
        )
        # The policy still loads, so the exact graph stays declared on the historical entry.
        self.assertEqual(
            rel000.SIGNALR_CRYPTOGRAPHY_NUGET_PACKAGE_MOVES,
            retired["expected_nuget_package_moves"],
        )
        self.assertNotIn(
            rel000.SIGNALR_CRYPTOGRAPHY_REMEDIATION_ID,
            {item["id"] for item in policy["active_remediations"]},
        )
        self.assert_reason(
            "REMEDIATION_ID_NOT_ACTIVE",
            lambda: rel000.resolve_rel000_mode(
                policy,
                "fix/security-2026-12-signalr-common",
                rel000.SIGNALR_CRYPTOGRAPHY_REMEDIATION_ID,
            ),
        )
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(policy, "fix/security-2026-12-signalr-common"),
        )

    def test_permanent_graph_reads_the_retired_authorization(self):
        """test_k keeps accepting exactly the 16 moves once the entry is historical."""

        policy = rel000.load_remediation_policy(self.repository_policy_path)
        graphs = rel000.security_remediation_nuget_graphs(policy)
        # SEC-2026-13 and SEC-2026-17 are retired too and declare their own graphs, which the
        # checkout also carries.
        self.assertEqual(
            [
                (rel000.SIGNALR_CRYPTOGRAPHY_REMEDIATION_ID, "MERGED"),
                (rel000.OPENAPI_YAMLREADER_REMEDIATION_ID, "MERGED"),
                (rel000.DOTNET_WEB_REMEDIATION_ID, "MERGED"),
            ],
            [(item["id"], item.get("status")) for item in graphs],
        )
        self.assertEqual(
            rel000.SIGNALR_CRYPTOGRAPHY_NUGET_PACKAGE_MOVES,
            graphs[0]["expected_nuget_package_moves"],
        )
        admissions = policy["dependency_admissions"]
        changed = sorted(
            {
                path
                for output in (
                    rel000.run_git(REPOSITORY_ROOT, "diff", "--name-only", self.MVP0_BASELINE),
                    rel000.run_git(REPOSITORY_ROOT, "ls-files", "--others", "--exclude-standard"),
                )
                for path in output.splitlines()
                if path.strip()
            }
        )
        lockfiles = sorted(path for path in changed if Path(path).name == "packages.lock.json")
        self.assertTrue(set(rel000.SIGNALR_CRYPTOGRAPHY_LOCK_FILES) <= set(lockfiles))
        # With the retired graph the checkout passes the permanent check; without it, it fails.
        self.assertEqual(
            lockfiles,
            rel000.package_graph_lockfile_diff(
                REPOSITORY_ROOT, self.MVP0_BASELINE, changed, admissions, graphs
            )[0],
        )
        self.assertTrue(
            rel000.validate_admitted_central_packages(
                REPOSITORY_ROOT, self.MVP0_BASELINE, admissions, graphs
            )["changed"]
        )
        self.assert_reason(
            "BASELINE_CENTRAL_PACKAGES_CHANGED",
            lambda: rel000.validate_admitted_central_packages(
                REPOSITORY_ROOT, self.MVP0_BASELINE, admissions
            ),
        )
        # Retired with any other move, the policy no longer loads (see the exclusivity test).
        value = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
        for item in value["historical_remediations"]:
            if item["id"] == rel000.SIGNALR_CRYPTOGRAPHY_REMEDIATION_ID:
                item["expected_nuget_package_moves"]["System.Security.Cryptography.Pkcs"][
                    "lock_files"
                ].append("tests/Paqueteria.UnitTests/packages.lock.json")
        path = self.root / "tampered-retired.json"
        path.write_text(json.dumps(value), encoding="utf-8")
        self.assert_reason(
            "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
        )

    def test_release_evidence_never_undoes_the_remediation_graph(self):
        """Normal mode judges the moves as plain drift: only test_k passes the graph."""

        root, base, _ = self.dependency_repo()
        admissions = rel000.load_remediation_policy(self.repository_policy_path)[
            "dependency_admissions"
        ]
        calls: list[Any] = []
        original_lock = rel000._nuget_remediations_reverted_lock
        original_props = rel000._nuget_remediations_reverted_props

        def record_lock(relative, lock, remediations):
            calls.append(remediations)
            return original_lock(relative, lock, remediations)

        def record_props(text, remediations):
            calls.append(remediations)
            return original_props(text, remediations)

        # This is what PR Validation saw on the uncertified back-sync attempt of #262: against
        # a base without the remediation, the moved Xml and Pkcs nodes are not ADP-001's.
        with patch.object(rel000, "_nuget_remediations_reverted_lock", record_lock), patch.object(
            rel000, "_nuget_remediations_reverted_props", record_props
        ):
            failure = self.assert_reason(
                "DEPENDENCY_ADMISSION_VERSION_MISMATCH",
                lambda: rel000.validate_dependency_diff(
                    root,
                    base,
                    rel000.NORMAL_RELEASE_EVIDENCE,
                    None,
                    admissions,
                    "feature/other",
                    "2026-10-13",
                ),
            )
        self.assertIn(
            failure.details["package"],
            {"System.Security.Cryptography.Pkcs", "System.Security.Cryptography.Xml"},
        )
        self.assertTrue(calls)
        self.assertFalse([value for value in calls if value])

    def test_policy_loads_and_mode_requires_exact_branch_id_and_base(self):
        policy = self.policy()
        authorization = self.authorization()
        self.assertEqual(
            "fix/security-2026-12-signalr-common", authorization["authorized_source_branch"]
        )
        self.assertEqual(
            "fbc77db841a5ea32598b48d98a2ad95df0c28d6c", authorization["authorized_base_sha"]
        )
        self.assertEqual(
            rel000.SECURITY_REMEDIATION,
            rel000.resolve_rel000_mode(
                policy, authorization["authorized_source_branch"], authorization["id"]
            ),
        )
        self.assertIsNotNone(
            rel000.validate_mode_authorization(
                rel000.SECURITY_REMEDIATION,
                policy,
                authorization["authorized_source_branch"],
                authorization["authorized_base_sha"],
                authorization["id"],
            )
        )
        self.assert_reason(
            "REMEDIATION_ID_REQUIRED",
            lambda: rel000.resolve_rel000_mode(policy, authorization["authorized_source_branch"]),
        )
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(policy, "feature/other", authorization["id"]),
        )

    def test_wrong_base_sha_is_rejected(self):
        authorization = self.authorization()
        self.assert_reason(
            "SECURITY_REMEDIATION_BASE_MISMATCH",
            lambda: rel000.validate_mode_authorization(
                rel000.SECURITY_REMEDIATION,
                self.policy(),
                authorization["authorized_source_branch"],
                "0" * 40,
                authorization["id"],
            ),
        )

    def test_authorization_is_exact_and_tampering_is_rejected(self):
        authorization = self.authorization()
        self.assertEqual(
            [*authorization["issue_advisories"][self.ISSUE], self.KNOWN_ADVISORY],
            authorization["expected_base_advisories"],
        )
        moves = authorization["expected_nuget_package_moves"]
        self.assertEqual(16, len(moves))
        self.assertEqual(
            14,
            sum(move["lock_files"] == [self.INTEGRATION_LOCK] for move in moves.values()),
        )
        self.assertEqual(
            {"System.Security.Cryptography.Pkcs", "System.Security.Cryptography.Xml"},
            {package for package, move in moves.items() if move["pinned_centrally"]},
        )
        self.assertEqual(
            {("10.0.10", "10.0.13")},
            {(move["from_version"], move["to_version"]) for move in moves.values()},
        )
        self.assertFalse(
            [
                path
                for path in authorization["allowed_non_dependency_files"]
                if path.startswith("docs/normative/") or path.endswith(".cs")
            ]
        )
        mutations = [
            lambda item: item.update(tracked_issue=205),
            lambda item: item.update(tracked_issue_title="SEC-2026-12: something else"),
            lambda item: item["issue_advisories"][self.ISSUE].append(self.KNOWN_ADVISORY),
            lambda item: item["issue_advisories"][self.ISSUE].pop(),
            lambda item: item["expected_base_advisories"].pop(),
            lambda item: item["expected_base_packages"].update(
                {"GHSA-334f-vvp4-7g6p": "Microsoft.AspNetCore.SignalR.Client"}
            ),
            lambda item: item["expected_base_severities"].update(
                {"GHSA-2fmv-rv2c-59x7": "high"}
            ),
            lambda item: item["expected_base_totals"].update(high=5, total=6),
            lambda item: item["issue_advisories"][self.ISSUE].remove("GHSA-c399-9853-6jmj"),
            lambda item: item["expected_base_packages"].update(
                {"GHSA-7hqp-7c5m-4vq6": "System.Security.Cryptography.Pkcs"}
            ),
            lambda item: item["expected_cves"].update({"GHSA-c399-9853-6jmj": "CVE-2026-96960"}),
            lambda item: item["expected_branch_totals"].update(high=0, total=0),
            lambda item: item["expected_cves"].update({"GHSA-r955-8q5j-3h83": "CVE-2026-0000"}),
            lambda item: item.update(nuget_first_patched_version="10.0.14"),
            lambda item: item["allowed_direct_packages"].append("System.Security.Cryptography.Xml"),
            lambda item: item["allowed_dependency_files"].append(
                "src/Paqueteria.Api/packages.lock.json"
            ),
            lambda item: item["required_dependency_files"].pop(),
            lambda item: item["allowed_non_dependency_files"].append(
                "src/Paqueteria.Api/Program.cs"
            ),
            lambda item: item["allowed_non_dependency_files"].append(
                "docs/normative/v0.6/decision-log.md"
            ),
            lambda item: item["expected_central_version_changes"][
                "Microsoft.AspNetCore.SignalR.Client"
            ].update(to="10.0.14"),
            lambda item: item["expected_central_version_additions"].pop(),
            lambda item: item["expected_central_version_additions"][0].update(
                before="xunit"
            ),
            lambda item: item.update(central_package_transitive_pinning_required=False),
            lambda item: item["expected_nuget_package_moves"].pop(
                "Microsoft.Extensions.Primitives"
            ),
            lambda item: item["expected_nuget_package_moves"][
                "System.Security.Cryptography.Xml"
            ].update(to_content_hash="A" * 86 + "=="),
            lambda item: item["expected_nuget_package_moves"][
                "Microsoft.AspNetCore.SignalR.Common"
            ]["lock_files"].append("tests/Paqueteria.ContractTests/packages.lock.json"),
            lambda item: item["expected_nuget_package_moves"][
                "Microsoft.AspNetCore.SignalR.Client"
            ].update(pinned_centrally=True),
            lambda item: item["expected_lockfile_sha256"].update({self.MIGRATOR_LOCK: "x"}),
            lambda item: item["expected_lockfile_sha256"].pop(self.MIGRATOR_LOCK),
            lambda item: item.update(related_tracked_issue=40),
            lambda item: item.update(require_sharp_runtime_smoke=True),
            lambda item: item.update(target_sharp_version="0.35.5"),
            lambda item: item.update(manual_lockfile_edits_allowed=True),
        ]
        for index, mutate in enumerate(mutations):
            with self.subTest(mutation=index):
                path = self.policy_with(mutate)
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                )

    def test_nuget_graph_fields_belong_only_to_this_exact_authorization(self):
        authorization = self.authorization()
        for field in rel000.NUGET_REMEDIATION_GRAPH_FIELDS:
            # Neither another active authorization nor a retired one may carry them.
            for target in (
                rel000.WEB_TRANSITIVE_REMEDIATION_ID,
                rel000.BRACES_KNOWN_ADVISORY_ID,
                rel000.NEXT_SHARP_SOURCEMAP_REMEDIATION_ID,
            ):
                with self.subTest(field=field, target=target):
                    value = copy.deepcopy(self.policy_value)
                    for item in [*value["historical_remediations"], *value["active_remediations"]]:
                        if item["id"] == target:
                            item[field] = copy.deepcopy(authorization[field])
                    path = self.root / "policy.json"
                    path.write_text(json.dumps(value), encoding="utf-8")
                    self.assert_reason(
                        "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                    )
        # Retired, the entry still declares exactly this graph (the permanent check reads
        # it), so a historical copy with any other move or central edit fails closed too.
        def retired_policy(mutate) -> Path:
            retired = copy.deepcopy(authorization)
            retired["status"] = "MERGED"
            mutate(retired)
            value = copy.deepcopy(self.policy_value)
            value["active_remediations"] = [
                item
                for item in value["active_remediations"]
                if item["id"] != rel000.SIGNALR_CRYPTOGRAPHY_REMEDIATION_ID
            ]
            # Back in its own historical slot, just before the retired SEC-2026-13.
            historical = value["historical_remediations"]
            historical.insert(
                [item["id"] for item in historical].index(
                    rel000.OPENAPI_YAMLREADER_REMEDIATION_ID
                ),
                retired,
            )
            path = self.root / "retired.json"
            path.write_text(json.dumps(value), encoding="utf-8")
            return path

        for name, mutate in (
            (
                "other move",
                lambda item: item["expected_nuget_package_moves"][
                    "Microsoft.Extensions.Options"
                ].update(to_version="10.0.14"),
            ),
            (
                "other central change",
                lambda item: item["expected_central_version_changes"][
                    "Microsoft.AspNetCore.SignalR.Client"
                ].update(to="10.0.14"),
            ),
            (
                "other central addition",
                lambda item: item["expected_central_version_additions"][1].update(
                    version="10.0.14"
                ),
            ),
            (
                "pinning not required",
                lambda item: item.update(central_package_transitive_pinning_required=False),
            ),
        ):
            with self.subTest(retired=name):
                path = retired_policy(mutate)
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                )
        path = retired_policy(lambda item: None)
        self.assertEqual(
            [
                rel000.SIGNALR_CRYPTOGRAPHY_REMEDIATION_ID,
                rel000.OPENAPI_YAMLREADER_REMEDIATION_ID,
                rel000.DOTNET_WEB_REMEDIATION_ID,
            ],
            [
                item["id"]
                for item in rel000.security_remediation_nuget_graphs(
                    rel000.load_remediation_policy(path)
                )
            ],
        )

    def test_exact_generated_dependency_graph_is_accepted(self):
        root, base, authorization = self.dependency_repo()
        result = self.validate_dependency(root, base, authorization)
        self.assertEqual("AUTHORIZED_SECURITY_REMEDIATION", result["dependency_diff_against_base"])
        self.assertEqual(authorization["required_dependency_files"], result["changed_dependency_files"])
        self.assertEqual(authorization["expected_lockfile_sha256"], result["nuget_lockfile_sha256"])
        self.assertEqual({"10.0.13"}, set(result["nuget_versions"].values()))
        self.assertTrue(result["central_package_transitive_pinning"])
        self.assertFalse(result["dependency_workspace_changed"])

    def test_file_outside_allowlist_is_rejected(self):
        for relative in (
            "src/Paqueteria.Api/Program.cs",
            # A main-direct remediation never touches docs/normative/**, so the back-sync
            # merges cleanly; the decision-log row goes in with the retirement.
            "docs/normative/v0.6/decision-log.md",
        ):
            with self.subTest(file=relative):
                root, base, authorization = self.dependency_repo()
                path = root / relative
                path.parent.mkdir(parents=True)
                path.write_text("drift\n", encoding="utf-8")
                self.assert_reason(
                    "SECURITY_REMEDIATION_FILE_SCOPE_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )
        # Another lockfile is a dependency file outside the authorization.
        root, base, authorization = self.dependency_repo()
        path = root / "src/Paqueteria.Api/packages.lock.json"
        path.parent.mkdir(parents=True)
        path.write_text('{"version": 2, "dependencies": {"net10.0": {}}}\n', encoding="utf-8")
        self.assert_reason(
            "UNAUTHORIZED_DEPENDENCY_FILE_CHANGED",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_every_authorized_dependency_file_must_change(self):
        root, base, authorization = self.dependency_repo()
        (root / self.MIGRATOR_LOCK).write_bytes(self.base_file(self.MIGRATOR_LOCK))
        self.assert_reason(
            "SECURITY_REMEDIATION_DEPENDENCY_SCOPE_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_central_manifest_drift_is_rejected(self):
        pinning = rel000.CENTRAL_TRANSITIVE_PINNING_LINE
        signalr = '<PackageVersion Include="Microsoft.AspNetCore.SignalR.Client" Version="10.0.13" />'
        pkcs = '    <PackageVersion Include="System.Security.Cryptography.Pkcs" Version="10.0.13" />\n'
        xml = '    <PackageVersion Include="System.Security.Cryptography.Xml" Version="10.0.13" />\n'
        for old, new in (
            # The client stays vulnerable, or jumps past the authorized patch.
            (signalr, signalr.replace("10.0.13", "10.0.10")),
            (signalr, signalr.replace("10.0.13", "10.0.14")),
            # Transitive pinning is dropped or turned off.
            (f"    {pinning}\n", ""),
            (pinning, pinning.replace(">true<", ">false<")),
            # A pin is dropped, kept vulnerable, reordered or joined by another one.
            (xml, ""),
            (xml, xml.replace("10.0.13", "10.0.10")),
            (pkcs + xml, xml + pkcs),
            (xml, xml + '    <PackageVersion Include="System.Text.Json" Version="10.0.13" />\n'),
            # NuGet audit suppression is outside the exact edits.
            (f"    {pinning}\n", f"    {pinning}\n    <NuGetAuditMode>direct</NuGetAuditMode>\n"),
        ):
            with self.subTest(old=old, new=new):
                root, base, authorization = self.dependency_repo()
                self.rewrite(root / rel000.CENTRAL_PACKAGES_PATH, old, new)
                self.assert_reason(
                    "NUGET_CENTRAL_VERSION_CHANGE_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )

    def test_lock_change_outside_the_authorized_graph_is_rejected(self):
        def unrelated(nodes):
            nodes["Npgsql"]["contentHash"] = "A" * 86 + "=="

        def stale_edge(nodes):
            nodes["Microsoft.AspNetCore.SignalR.Client"]["dependencies"][
                "Microsoft.AspNetCore.SignalR.Client.Core"
            ] = "10.0.10"

        def other_hash(nodes):
            nodes["Microsoft.AspNetCore.SignalR.Common"]["contentHash"] = "A" * 86 + "=="

        def not_pinned(nodes):
            nodes["System.Security.Cryptography.Xml"]["type"] = "Transitive"
            del nodes["System.Security.Cryptography.Xml"]["requested"]

        def vulnerable_pkcs(nodes):
            base = json.loads(self.base_file(self.INTEGRATION_LOCK))
            nodes["System.Security.Cryptography.Pkcs"] = base["dependencies"]["net10.0"][
                "System.Security.Cryptography.Pkcs"
            ]

        def added(nodes):
            nodes["System.Text.Json"] = {
                "type": "Transitive",
                "resolved": "10.0.13",
                "contentHash": "A" * 86 + "==",
            }

        for name, mutate, package in (
            ("unrelated node", unrelated, "Npgsql"),
            ("stale edge", stale_edge, "Microsoft.AspNetCore.SignalR.Client"),
            ("other content hash", other_hash, "Microsoft.AspNetCore.SignalR.Common"),
            ("Xml not pinned", not_pinned, "System.Security.Cryptography.Xml"),
            ("vulnerable Pkcs retained", vulnerable_pkcs, "System.Security.Cryptography.Pkcs"),
            ("added package", added, "System.Text.Json"),
        ):
            with self.subTest(case=name):
                root, base, authorization = self.dependency_repo()
                self.edit_lock(root / self.INTEGRATION_LOCK, mutate)
                failure = self.assert_reason(
                    "NUGET_LOCK_GRAPH_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )
                self.assertEqual(package, failure.details["package"])
                self.assertEqual(self.INTEGRATION_LOCK, failure.details["file"])

    def test_signalr_packages_never_move_outside_the_integration_tests(self):
        root, base, authorization = self.dependency_repo()

        def move_signalr(nodes):
            nodes["Microsoft.Extensions.Primitives"] = {
                "type": "Transitive",
                "resolved": "10.0.13",
                "contentHash": authorization["expected_nuget_package_moves"][
                    "Microsoft.Extensions.Primitives"
                ]["to_content_hash"],
            }

        self.edit_lock(root / self.MIGRATOR_LOCK, move_signalr)
        failure = self.assert_reason(
            "NUGET_LOCK_GRAPH_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )
        self.assertEqual(self.MIGRATOR_LOCK, failure.details["file"])

    def test_generated_lockfile_drift_is_rejected(self):
        # Same graph, other bytes: only the generated file is accepted.
        root, base, authorization = self.dependency_repo()
        path = root / self.MIGRATOR_LOCK
        path.write_bytes(path.read_bytes() + b"\n")
        self.assert_reason(
            "LOCKFILE_GENERATED_GRAPH_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )
        root, base, authorization = self.dependency_repo()
        authorization["expected_lockfile_sha256"][self.INTEGRATION_LOCK] = "0" * 64
        self.assert_reason(
            "LOCKFILE_GENERATED_GRAPH_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_prerelease_target_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        authorization["expected_nuget_package_moves"]["System.Security.Cryptography.Xml"][
            "to_version"
        ] = "10.0.13-rc.1"
        self.assert_reason(
            "PRERELEASE_DEPENDENCY_REJECTED",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_base_must_be_the_authorized_vulnerable_graph(self):
        authorization = self.authorization()
        moves = authorization["expected_nuget_package_moves"]
        base_lock = json.loads(self.base_file(self.MIGRATOR_LOCK))
        self.assertEqual(
            json.loads(self.target_file(self.MIGRATOR_LOCK)),
            rel000.nuget_remediation_expected_lock(self.MIGRATOR_LOCK, base_lock, moves),
        )
        for name, mutate in (
            ("other start", lambda nodes: nodes["System.Security.Cryptography.Pkcs"].update(resolved="10.0.9")),
            ("other hash", lambda nodes: nodes["System.Security.Cryptography.Xml"].update(contentHash="x")),
            ("already central", lambda nodes: nodes["System.Security.Cryptography.Xml"].update(type="CentralTransitive", requested="[10.0.10, )")),
            ("missing", lambda nodes: nodes.pop("System.Security.Cryptography.Pkcs")),
        ):
            with self.subTest(case=name):
                tampered = copy.deepcopy(base_lock)
                mutate(tampered["dependencies"]["net10.0"])
                self.assert_reason(
                    "BASE_LOCK_GRAPH_UNEXPECTED",
                    lambda: rel000.nuget_remediation_expected_lock(
                        self.MIGRATOR_LOCK, tampered, moves
                    ),
                )
        base_props = self.base_file(rel000.CENTRAL_PACKAGES_PATH).decode("utf-8")
        self.assertEqual(
            self.target_file(rel000.CENTRAL_PACKAGES_PATH).decode("utf-8").splitlines(),
            rel000.nuget_remediation_expected_props(base_props, authorization),
        )
        signalr = '"Microsoft.AspNetCore.SignalR.Client" Version="10.0.10"'
        for old, new in (
            (signalr, signalr.replace("10.0.10", "10.0.9")),
            (
                "</ManagePackageVersionsCentrally>",
                "</ManagePackageVersionsCentrally>\n    " + rel000.CENTRAL_TRANSITIVE_PINNING_LINE,
            ),
            ('Include="Testcontainers.PostgreSql"', 'Include="Testcontainers.MsSql"'),
            ('Include="xunit"', 'Include="System.Security.Cryptography.Xml"'),
        ):
            with self.subTest(old=old):
                self.assertIn(old, base_props)
                self.assert_reason(
                    "BASE_CENTRAL_PACKAGES_UNEXPECTED",
                    lambda: rel000.nuget_remediation_expected_props(
                        base_props.replace(old, new, 1), authorization
                    ),
                )

    def test_permanent_graph_admits_exactly_this_remediation(self):
        """The MVP-0 freeze accepts these exact moves, and nothing near them."""

        policy = self.policy()
        authorization = self.authorization()
        moves = authorization["expected_nuget_package_moves"]
        graphs = rel000.security_remediation_nuget_graphs(policy)
        # The replay puts SEC-2026-12 back among the active authorizations, which come after
        # the historical ones, the retired SEC-2026-13 and SEC-2026-17 included; the checkout
        # carries all three graphs.
        self.assertEqual(
            [
                rel000.OPENAPI_YAMLREADER_REMEDIATION_ID,
                rel000.DOTNET_WEB_REMEDIATION_ID,
                rel000.SIGNALR_CRYPTOGRAPHY_REMEDIATION_ID,
            ],
            [item["id"] for item in graphs],
        )
        # Undoing the exact moves restores every authorized base lockfile and the manifest.
        for relative in rel000.SIGNALR_CRYPTOGRAPHY_LOCK_FILES:
            with self.subTest(lock=relative):
                self.assertEqual(
                    json.loads(self.base_file(relative)),
                    rel000.nuget_remediation_reverted_lock(
                        relative, json.loads(self.target_file(relative)), moves
                    ),
                )
        self.assertEqual(
            self.base_file(rel000.CENTRAL_PACKAGES_PATH).decode("utf-8"),
            rel000.nuget_remediation_reverted_props(
                self.target_file(rel000.CENTRAL_PACKAGES_PATH).decode("utf-8"), authorization
            ),
        )
        # A node that is not exactly at its target is never undone, so the freeze judges it.
        current = json.loads(self.target_file(self.INTEGRATION_LOCK))
        current["dependencies"]["net10.0"]["Microsoft.Extensions.Logging"]["contentHash"] = "x"
        reverted = rel000.nuget_remediation_reverted_lock(self.INTEGRATION_LOCK, current, moves)
        self.assertEqual(
            "x", reverted["dependencies"]["net10.0"]["Microsoft.Extensions.Logging"]["contentHash"]
        )
        # A pinned package that a later change turns Direct, or requests differently, is not
        # this remediation's node: it stays as it is, so test_k judges it and fails closed.
        for name, changes in (
            ("later Direct", {"type": "Direct"}),
            ("other request", {"requested": "[10.0.12, )"}),
        ):
            with self.subTest(xml=name):
                current = json.loads(self.target_file(self.INTEGRATION_LOCK))
                xml = current["dependencies"]["net10.0"]["System.Security.Cryptography.Xml"]
                xml.update(changes)
                kept = copy.deepcopy(xml)
                reverted = rel000.nuget_remediation_reverted_lock(
                    self.INTEGRATION_LOCK, current, moves
                )
                self.assertEqual(
                    kept,
                    reverted["dependencies"]["net10.0"]["System.Security.Cryptography.Xml"],
                )
                self.assertEqual(
                    "10.0.10",
                    reverted["dependencies"]["net10.0"]["System.Security.Cryptography.Pkcs"][
                        "resolved"
                    ],
                )
        self.assertEqual(
            "10.0.10",
            reverted["dependencies"]["net10.0"]["Microsoft.Extensions.Options"]["resolved"],
        )
        # A manifest missing any one edit is left as it is.
        props = self.target_file(rel000.CENTRAL_PACKAGES_PATH).decode("utf-8")
        partial = props.replace(f"    {rel000.CENTRAL_TRANSITIVE_PINNING_LINE}\n", "")
        self.assertEqual(
            partial, rel000.nuget_remediation_reverted_props(partial, authorization)
        )
        # Against the MVP-0 baseline, the checkout passes only with the remediation graph.
        admissions = policy["dependency_admissions"]
        self.assert_reason(
            "BASELINE_CENTRAL_PACKAGES_CHANGED",
            lambda: rel000.validate_admitted_central_packages(
                REPOSITORY_ROOT, self.MVP0_BASELINE, admissions
            ),
        )
        self.assertTrue(
            rel000.validate_admitted_central_packages(
                REPOSITORY_ROOT, self.MVP0_BASELINE, admissions, graphs
            )["changed"]
        )

    def test_real_audits_and_issue_are_pending_merge_with_braces_accepted(self):
        authorization = self.authorization()
        result = self.security()
        self.assertEqual(rel000.SECURITY_REMEDIATION, result["mode"])
        self.assertEqual("REMEDIATED_PENDING_MERGE", result["dependency_security_status"])
        self.assertEqual(
            "BLOCKED_BY_SECURITY_REMEDIATION_MERGE_AND_OWNER_DECISION",
            result["release_candidate_status"],
        )
        self.assertEqual(
            [
                ("Issue #5", "CLOSED", 1, "REMEDIATED"),
                ("Issue #260", "OPEN", 6, "REMEDIATED_PENDING_MERGE"),
                ("Issue #180", "OPEN", 1, "ACCEPTED_KNOWN_ADVISORY"),
            ],
            [
                (item["id"], item["state"], item["tracked_advisories"], item["remediation_status"])
                for item in result["known_security_issues"]
            ],
        )
        self.assertEqual([self.KNOWN_ADVISORY], result["remaining_advisory_ids"])
        self.assertEqual(
            sorted(value.upper() for value in authorization["issue_advisories"][self.ISSUE]),
            result["removed_advisory_ids"],
        )
        self.assertEqual(
            {"Issue #260"}, {item["tracking_issue"] for item in result["remediated_advisories"]}
        )
        self.assertEqual(
            {"total": 1, "critical": 0, "high": 1, "moderate": 0, "low": 0},
            result["branch_totals"],
        )
        self.assertIsNone(result["related_security_issue"])
        rel000.assert_redacted(result["accepted_known_advisories"])

    def test_sanitized_nuget_audit_matches_the_authorized_baseline(self):
        """sanitize-audit merges the contract and integration findings as CI produces them."""

        def project(name, packages):
            return {
                "version": 1,
                "parameters": "--vulnerable --include-transitive",
                "sources": ["https://api.nuget.org/v3/index.json"],
                "projects": [
                    {
                        "path": f"tests/{name}/{name}.csproj",
                        "frameworks": [
                            {"framework": "net10.0", "transitivePackages": packages}
                        ],
                    }
                ],
            }

        def package(package_id, *advisories):
            return {
                "id": package_id,
                "resolvedVersion": "10.0.10",
                "vulnerabilities": [
                    {"severity": severity, "advisoryurl": f"https://github.com/advisories/{value}"}
                    for value, severity in advisories
                ],
            }

        crypto = [
            package(
                "System.Security.Cryptography.Pkcs",
                ("GHSA-846f-f764-76mx", "High"),
                ("GHSA-2fmv-rv2c-59x7", "Moderate"),
            ),
            package(
                "System.Security.Cryptography.Xml",
                ("GHSA-r955-8q5j-3h83", "High"),
                ("GHSA-7hqp-7c5m-4vq6", "High"),
                ("GHSA-c399-9853-6jmj", "High"),
            ),
        ]
        signalr = package("Microsoft.AspNetCore.SignalR.Common", ("GHSA-334f-vvp4-7g6p", "High"))
        paths = {
            "pnpm": {"advisories": {}},
            "contract": project("Paqueteria.ContractTests", crypto),
            "integration": project("Paqueteria.IntegrationTests", [signalr, *crypto]),
        }
        for name, value in paths.items():
            (self.root / f"{name}.json").write_text(json.dumps(value), encoding="utf-8")
        output = self.root / "base-audit.json"
        rel000.sanitize_audit(
            self.root / "pnpm.json",
            output,
            True,
            # pnpm lists no advisory here, so it exits 0 (exit 1 without one fails closed).
            0,
            [self.root / "contract.json", self.root / "integration.json"],
        )
        sanitized = json.loads(output.read_text(encoding="utf-8"))
        self.assertEqual(self.base_advisories()[:-1], sanitized["advisories"])
        authorization = self.authorization()
        nuget_ids = {item["advisory_id"].lower() for item in sanitized["advisories"]}
        self.assertEqual(
            {value.lower() for value in authorization["issue_advisories"][self.ISSUE]}, nuget_ids
        )

    def test_retained_advisory_is_rejected_or_blocks(self):
        pkcs = self.base_advisories()[0]
        self.assert_reason(
            "BRANCH_AUDIT_NOT_ZERO",
            lambda: self.security(branch=self.audit([self.braces_advisory(), pkcs])),
        )
        # A retained advisory that replaces braces in the totals still blocks the gate.
        signalr = self.base_advisories()[1]
        self.assertEqual(
            "BLOCKED", self.security(branch=self.audit([signalr]))["dependency_security_status"]
        )

    def test_base_audit_must_match_the_authorized_baseline(self):
        self.assert_reason(
            "BASE_AUDIT_UNEXPECTED",
            lambda: self.security(base=self.audit(self.base_advisories()[1:])),
        )
        advisories = self.base_advisories()
        by_id = {item["advisory_id"]: item for item in advisories}
        # Swapping the two Pkcs severities keeps every total; only the exact mapping catches it.
        by_id["GHSA-846F-F764-76MX"]["severity"] = "moderate"
        by_id["GHSA-2FMV-RV2C-59X7"]["severity"] = "high"
        self.assert_reason(
            "BASE_ADVISORY_SEVERITIES_UNEXPECTED",
            lambda: self.security(base=self.audit(advisories)),
        )
        advisories = self.base_advisories()
        advisories[1]["package"] = "Microsoft.AspNetCore.SignalR.Core"
        self.assert_reason(
            "BASE_AFFECTED_PACKAGES_UNEXPECTED",
            lambda: self.security(base=self.audit(advisories)),
        )

    def test_tracking_issue_must_be_open_exact_and_not_cite_braces(self):
        self.assert_reason(
            "ADDITIONAL_SECURITY_ISSUE_STATE_INVALID",
            lambda: self.security(tracking=self.tracking(state="CLOSED")),
        )
        tracked = self.authorization()["issue_advisories"][self.ISSUE]
        for ids in (
            tracked[1:],
            [*tracked, self.KNOWN_ADVISORY],
            [*tracked, "GHSA-aaaa-bbbb-cccc"],
        ):
            with self.subTest(ids=ids):
                self.assert_reason(
                    "ADDITIONAL_SECURITY_TRACKING_INVALID",
                    lambda: self.security(tracking=self.tracking(tracked=ids)),
                )
        root, base, _ = self.dependency_repo()
        self.assert_reason(
            "KNOWN_ADVISORY_ISSUE_STATE_INVALID",
            lambda: self.accepted(
                root, base, self.tracking(known_issues=[self.known_issue(state="CLOSED")])
            ),
        )

    def test_sharp_runtime_smoke_is_not_required(self):
        self.assertEqual(
            {"executed": False, "status": "NOT_REQUIRED"},
            rel000.validate_sharp_runtime_smoke(
                None, rel000.SECURITY_REMEDIATION, self.authorization()
            ),
        )

    def test_fixture_and_both_workflows_bind_issue_branch_and_remediation(self):
        # The retirement removed this binding from the checkout (see the web-transitive
        # binding test); the tree PR #261 validated (validated_target_sha) carried it in the
        # fixture and in both workflows.
        fixture = json.loads(self.target_file("tests/fixtures/rel-000/security-tracking.json"))
        self.assertEqual(
            260, fixture["remediation_issues"][rel000.SIGNALR_CRYPTOGRAPHY_REMEDIATION_ID]
        )
        self.assertEqual({rel000.BRACES_KNOWN_ADVISORY_ID: 180}, fixture["known_advisory_issues"])
        for name in ("ci.yml", "pr-validation.yml"):
            workflow = self.target_file(f".github/workflows/{name}").decode("utf-8")
            with self.subTest(workflow=name):
                self.assertIn(
                    "github.head_ref == 'fix/security-2026-12-signalr-common' "
                    "&& 'SEC-2026-12-SIGNALR-CRYPTOGRAPHY'",
                    workflow,
                )


class OpenApiYamlReaderRemediationPolicyTests(unittest.TestCase):
    """SEC-2026-13: the Microsoft.OpenApi.YamlReader advisory GHSA-7pxr-59rr-hqj2.

    The second NuGet-only security remediation since the MVP-0 freeze, on the SEC-2026-12
    route. The owner admitted an exact table (2026-10-19, "Remediar con la tabla"):
    Microsoft.OpenApi and Microsoft.OpenApi.YamlReader from 2.7.5 to 2.12.0, SharpYaml 2.1.4
    unchanged. Microsoft.OpenApi moves in four lock files and keeps its node type (Direct in
    the API and ContractTests, CentralTransitive in ArchitectureTests and IntegrationTests);
    YamlReader moves only in ContractTests. Transitive pinning is already on and no pin is
    added.
    """

    ISSUE = "280"
    KNOWN_ADVISORY = "GHSA-vfj7-8cjw-p6xm"
    ADVISORY = "GHSA-7pxr-59rr-hqj2"
    API_LOCK = "src/Paqueteria.Api/packages.lock.json"
    ARCHITECTURE_LOCK = "tests/Paqueteria.ArchitectureTests/packages.lock.json"
    CONTRACT_LOCK = "tests/Paqueteria.ContractTests/packages.lock.json"
    INTEGRATION_LOCK = "tests/Paqueteria.IntegrationTests/packages.lock.json"
    MVP0_BASELINE = "988926c7892af98015be2be9559682f156b2748b"

    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-openapi-yamlreader-tests-")
        self.root = Path(self.temp.name)
        self.repository_policy_path = REPOSITORY_ROOT / rel000.REMEDIATION_POLICY_PATH
        current_policy = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
        # PR #282 merged, so the authorization is historical; the regression suite replays it
        # as the active authorization it was while the remediation branch was open.
        openapi_yamlreader = copy.deepcopy(
            next(
                item
                for item in current_policy["historical_remediations"]
                if item["id"] == rel000.OPENAPI_YAMLREADER_REMEDIATION_ID
            )
        )
        for field in ("status", "validated_target_sha", "tracked_pull_request"):
            openapi_yamlreader.pop(field, None)
        self.policy_value = copy.deepcopy(current_policy)
        self.policy_value["historical_remediations"] = [
            item
            for item in self.policy_value["historical_remediations"]
            if item["id"] != rel000.OPENAPI_YAMLREADER_REMEDIATION_ID
        ]
        # The braces acceptance was active too, and its original slot was the last active
        # authorization.
        reactivate_retired_braces(self.policy_value)
        self.policy_value["active_remediations"].append(openapi_yamlreader)
        self.policy_path = self.root / "active-policy.json"
        self.policy_path.write_text(json.dumps(self.policy_value), encoding="utf-8")

    def tearDown(self) -> None:
        self.temp.cleanup()

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def policy(self):
        return rel000.load_remediation_policy(self.policy_path)

    def authorization(self):
        return copy.deepcopy(
            next(
                item
                for item in self.policy_value["active_remediations"]
                if item["id"] == rel000.OPENAPI_YAMLREADER_REMEDIATION_ID
            )
        )

    def base_file(self, relative: str) -> bytes:
        return subprocess.check_output(
            ["git", "show", f"{self.authorization()['authorized_base_sha']}:{relative}"],
            cwd=REPOSITORY_ROOT,
        )

    def retired(self) -> dict[str, Any]:
        policy = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
        return next(
            item
            for item in policy["historical_remediations"]
            if item["id"] == rel000.OPENAPI_YAMLREADER_REMEDIATION_ID
        )

    def target_file(self, relative: str) -> bytes:
        """The file exactly as PR #282 validated it (validated_target_sha), not the checkout.

        Later changes may move the checkout past this graph, so the regression suite replays
        the exact target that Foundation CI passed 13/13 on.
        """

        return subprocess.check_output(
            ["git", "show", f"{self.retired()['validated_target_sha']}:{relative}"],
            cwd=REPOSITORY_ROOT,
        )

    def dependency_repo(self):
        """A repository at the authorized base files, then the remediation's files on top.

        The web lockfile is committed unchanged, so the braces accepted known advisory can
        be resolved against the same repository. It is the validated target's, the graph
        braces was bound to when this remediation was validated (SEC-2026-11 bound it), as
        target_braces_advisory reads braces.
        """

        authorization = self.authorization()
        root = Path(tempfile.mkdtemp(prefix="repo-", dir=self.root))
        files = [*authorization["required_dependency_files"], "apps/web/pnpm-lock.yaml"]
        for relative in files:
            path = root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(
                self.target_file(relative)
                if relative == "apps/web/pnpm-lock.yaml"
                else self.base_file(relative)
            )
        subprocess.run(["git", "init", "-q"], cwd=root, check=True)
        subprocess.run(
            ["git", "config", "user.email", "rel000@example.invalid"], cwd=root, check=True
        )
        subprocess.run(["git", "config", "user.name", "REL-000 Tests"], cwd=root, check=True)
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "base"], cwd=root, check=True)
        base = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        for relative in authorization["required_dependency_files"]:
            (root / relative).write_bytes(self.target_file(relative))
        return root, base, authorization

    def validate_dependency(self, root, base, authorization=None):
        return rel000.validate_dependency_diff(
            root,
            base,
            rel000.SECURITY_REMEDIATION,
            authorization or self.authorization(),
        )

    @staticmethod
    def rewrite(path: Path, old: str, new: str) -> None:
        text = path.read_text(encoding="utf-8")
        assert old in text, old
        path.write_text(text.replace(old, new, 1), encoding="utf-8")

    @staticmethod
    def edit_lock(path: Path, mutate) -> None:
        """Mutate a lockfile and write it back exactly as NuGet formats it."""

        value = json.loads(path.read_text(encoding="utf-8"))
        mutate(value["dependencies"]["net10.0"])
        path.write_text(json.dumps(value, indent=2) + "\n", encoding="utf-8")

    def policy_with(self, mutate) -> Path:
        value = copy.deepcopy(self.policy_value)
        for item in value["active_remediations"]:
            if item["id"] == rel000.OPENAPI_YAMLREADER_REMEDIATION_ID:
                mutate(item)
        path = self.root / "policy.json"
        path.write_text(json.dumps(value), encoding="utf-8")
        return path

    def yamlreader_advisory(self):
        """The advisory exactly as sanitize-audit records the ContractTests finding."""

        return {
            "advisory_id": self.ADVISORY.upper(),
            "package": "Microsoft.OpenApi.YamlReader",
            "installed_versions": ["2.7.5"],
            "severity": "high",
            "affected_range": "2.7.5",
            "patched_range": "consult-advisory",
            "direct_or_transitive": "direct",
            "dependency_path_count": 1,
            "fix_available": False,
            "fix_compatibility": "requires_compatibility_assessment",
        }

    def braces_advisory(self):
        return {
            "advisory_id": self.KNOWN_ADVISORY,
            "package": "braces",
            "installed_versions": ["3.0.3"],
            "severity": "high",
            "affected_range": "<=3.0.3",
            "patched_range": ">=3.0.4",
            "direct_or_transitive": "transitive",
            "dependency_path_count": 1,
            "fix_available": True,
            "fix_compatibility": "requires_compatibility_assessment",
        }

    def base_advisories(self):
        """The sanitized base audit of 13765fb: YamlReader (contract tests) + braces."""

        return [self.yamlreader_advisory(), self.braces_advisory()]

    @staticmethod
    def audit(advisories):
        values = copy.deepcopy(advisories)
        totals = {
            key: sum(item["severity"] == key for item in values)
            for key in ("critical", "high", "moderate", "low")
        }
        totals["total"] = len(values)
        return {
            "format_version": "paquetenvia-rel000-audit-v1",
            "command_executed": True,
            "command_exit_code": 1 if values else 0,
            "parse_succeeded": True,
            "totals": totals,
            "affected_packages": sorted({item["package"] for item in values}),
            "advisories": values,
        }

    def known_issue(self, **changes):
        braces = next(
            item
            for item in self.policy_value["active_remediations"]
            if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
        )
        issue = {
            "number": 180,
            "state": "OPEN",
            "title": braces["tracked_issue_title"],
            "url": "https://github.com/example/issues/180",
            "tracked_advisory_ids": [self.KNOWN_ADVISORY.upper()],
        }
        issue.update(changes)
        return issue

    def tracking(self, state="OPEN", tracked=None, known_issues=None):
        authorization = self.authorization()
        return {
            "number": 280,
            "state": state,
            "title": authorization["tracked_issue_title"],
            "url": "https://github.com/example/issues/280",
            "tracked_advisory_ids": sorted(
                value.upper()
                for value in (
                    authorization["issue_advisories"][self.ISSUE] if tracked is None else tracked
                )
            ),
            # CI always attaches the SEC-2026-08 related Issue; SEC-2026-13 ignores it.
            "related_issue": {
                "number": 40,
                "state": "CLOSED",
                "title": "SEC-2026-08: remediate transitive SSH.NET advisory",
                "url": "https://github.com/example/issues/40",
                "tracked_advisory_ids": ["GHSA-Q939-RPR3-3284"],
            },
            "known_advisory_issues": [self.known_issue()] if known_issues is None else known_issues,
        }

    @staticmethod
    def issue5():
        return {
            "number": 5,
            "state": "CLOSED",
            "title": "Sharp historical remediation",
            "url": "https://github.com/example/issues/5",
            "tracked_advisory_ids": [rel000.ISSUE5_ADVISORY],
        }

    def target_braces_advisory(self) -> dict[str, Any]:
        """The braces accepted known advisory exactly as the validated target declared it.

        SEC-2026-14 and SEC-2026-15 later rebound it and the advisory was then retired, so the
        replay reads braces on the graph it had when this remediation was validated, as the
        SEC-2026-11 and SEC-2026-14 replays do.
        """

        target_policy = json.loads(self.target_file(rel000.REMEDIATION_POLICY_PATH))
        return copy.deepcopy(
            next(
                entry["accepted_known_advisory"]
                for entry in target_policy["active_remediations"]
                if entry["id"] == rel000.BRACES_KNOWN_ADVISORY_ID
            )
        )

    def replay_policy(self):
        """The loaded policy with braces bound as it was when this remediation was validated."""

        policy = self.policy()
        for item in policy["active_remediations"]:
            if item["id"] == rel000.BRACES_KNOWN_ADVISORY_ID:
                item["accepted_known_advisory"] = self.target_braces_advisory()
        return policy

    def accepted(self, root, base, tracking=None):
        return rel000.resolve_accepted_known_advisories(
            root,
            base,
            self.replay_policy(),
            tracking if tracking is not None else self.tracking(),
            self.audit(self.base_advisories()),
            self.audit([self.braces_advisory()]),
            self.authorization(),
        )

    def security(self, tracking=None, base=None, branch=None, accepted=None, authorization=None):
        tracking = tracking if tracking is not None else self.tracking()
        base = base if base is not None else self.audit(self.base_advisories())
        branch = branch if branch is not None else self.audit([self.braces_advisory()])
        if accepted is None:
            root, base_sha, _ = self.dependency_repo()
            accepted = self.accepted(root, base_sha)
        return rel000.validate_issue_and_audit(
            self.issue5(),
            tracking,
            base,
            branch,
            {
                "dependency_diff_against_base": "AUTHORIZED_SECURITY_REMEDIATION",
                "vulnerable_lock_versions": [],
            },
            rel000.SECURITY_REMEDIATION,
            authorization or self.authorization(),
            accepted,
        )

    def test_merged_authorization_is_historical_and_not_active(self):
        policy = rel000.load_remediation_policy(self.repository_policy_path)
        retired = {item["id"]: item for item in policy["historical_remediations"]}[
            rel000.OPENAPI_YAMLREADER_REMEDIATION_ID
        ]
        self.assertEqual("MERGED", retired["status"])
        self.assertEqual(282, retired["tracked_pull_request"])
        # The head Foundation CI passed 13/13 on, as #263 pinned PR #261's head; its tree is
        # the one main got from merge commit b949dd8.
        self.assertEqual(
            "39252f466e7e7f352faa0c12c03ba74a3d541400", retired["validated_target_sha"]
        )
        self.assertEqual(
            *(
                subprocess.check_output(
                    ["git", "rev-parse", f"{commit}^{{tree}}"], cwd=REPOSITORY_ROOT, text=True
                ).strip()
                for commit in (retired["validated_target_sha"], "b949dd8")
            )
        )
        # The policy still loads, so the exact graph stays declared on the historical entry.
        self.assertEqual(
            rel000.OPENAPI_YAMLREADER_NUGET_PACKAGE_MOVES,
            retired["expected_nuget_package_moves"],
        )
        self.assertNotIn(
            rel000.OPENAPI_YAMLREADER_REMEDIATION_ID,
            {item["id"] for item in policy["active_remediations"]},
        )
        self.assert_reason(
            "REMEDIATION_ID_NOT_ACTIVE",
            lambda: rel000.resolve_rel000_mode(
                policy,
                "fix/security-2026-13-openapi-yamlreader",
                rel000.OPENAPI_YAMLREADER_REMEDIATION_ID,
            ),
        )
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(policy, "fix/security-2026-13-openapi-yamlreader"),
        )

    def test_permanent_graph_reads_the_retired_authorization(self):
        """test_k keeps accepting exactly the 2 moves once the entry is historical."""

        policy = rel000.load_remediation_policy(self.repository_policy_path)
        graphs = rel000.security_remediation_nuget_graphs(policy)
        # The three NuGet remediations are retired, in the order they merged.
        self.assertEqual(
            [
                (rel000.SIGNALR_CRYPTOGRAPHY_REMEDIATION_ID, "MERGED"),
                (rel000.OPENAPI_YAMLREADER_REMEDIATION_ID, "MERGED"),
                (rel000.DOTNET_WEB_REMEDIATION_ID, "MERGED"),
            ],
            [(item["id"], item.get("status")) for item in graphs],
        )
        self.assertEqual(
            rel000.OPENAPI_YAMLREADER_NUGET_PACKAGE_MOVES,
            graphs[1]["expected_nuget_package_moves"],
        )
        admissions = policy["dependency_admissions"]
        changed = sorted(
            {
                path
                for output in (
                    rel000.run_git(REPOSITORY_ROOT, "diff", "--name-only", self.MVP0_BASELINE),
                    rel000.run_git(REPOSITORY_ROOT, "ls-files", "--others", "--exclude-standard"),
                )
                for path in output.splitlines()
                if path.strip()
            }
        )
        lockfiles = sorted(path for path in changed if Path(path).name == "packages.lock.json")
        self.assertTrue(set(rel000.OPENAPI_YAMLREADER_LOCK_FILES) <= set(lockfiles))
        # With the retired graph the checkout passes the permanent check; without it (alone
        # or next to SEC-2026-12's), it fails.
        self.assertEqual(
            lockfiles,
            rel000.package_graph_lockfile_diff(
                REPOSITORY_ROOT, self.MVP0_BASELINE, changed, admissions, graphs
            )[0],
        )
        self.assertTrue(
            rel000.validate_admitted_central_packages(
                REPOSITORY_ROOT, self.MVP0_BASELINE, admissions, graphs
            )["changed"]
        )
        for name, subset in (("none", None), ("SEC-2026-12 only", graphs[:1])):
            with self.subTest(graphs=name):
                self.assert_reason(
                    "BASELINE_CENTRAL_PACKAGES_CHANGED",
                    lambda: rel000.validate_admitted_central_packages(
                        REPOSITORY_ROOT, self.MVP0_BASELINE, admissions, subset
                    ),
                )
                self.assert_reason(
                    "BASELINE_CENTRAL_PACKAGES_CHANGED",
                    lambda: rel000.package_graph_lockfile_diff(
                        REPOSITORY_ROOT, self.MVP0_BASELINE, changed, admissions, subset
                    ),
                )
        # Retired with any other move, the policy no longer loads (see the exclusivity test).
        value = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
        for item in value["historical_remediations"]:
            if item["id"] == rel000.OPENAPI_YAMLREADER_REMEDIATION_ID:
                item["expected_nuget_package_moves"]["Microsoft.OpenApi.YamlReader"][
                    "lock_files"
                ].append(self.INTEGRATION_LOCK)
        path = self.root / "tampered-retired.json"
        path.write_text(json.dumps(value), encoding="utf-8")
        self.assert_reason(
            "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
        )

    def test_release_evidence_never_undoes_the_remediation_graph(self):
        """Normal mode judges the moves as plain drift: only test_k passes the graph."""

        root, base, _ = self.dependency_repo()
        admissions = rel000.load_remediation_policy(self.repository_policy_path)[
            "dependency_admissions"
        ]
        calls: list[Any] = []
        original_lock = rel000._nuget_remediations_reverted_lock
        original_props = rel000._nuget_remediations_reverted_props

        def record_lock(relative, lock, remediations):
            calls.append(remediations)
            return original_lock(relative, lock, remediations)

        def record_props(text, remediations):
            calls.append(remediations)
            return original_props(text, remediations)

        # Against a base without the remediation (13765fb), normal mode finds the two central
        # versions moved from the MVP-0 freeze and fails closed; it never undoes the graph.
        with patch.object(rel000, "_nuget_remediations_reverted_lock", record_lock), patch.object(
            rel000, "_nuget_remediations_reverted_props", record_props
        ):
            failure = self.assert_reason(
                "BASELINE_CENTRAL_PACKAGES_CHANGED",
                lambda: rel000.validate_dependency_diff(
                    root,
                    base,
                    rel000.NORMAL_RELEASE_EVIDENCE,
                    None,
                    admissions,
                    "feature/other",
                    "2026-10-20",
                ),
            )
        self.assertEqual(
            ["Microsoft.OpenApi", "Microsoft.OpenApi.YamlReader"], failure.details["packages"]
        )
        self.assertTrue(calls)
        self.assertFalse([value for value in calls if value])

    def test_policy_loads_and_mode_requires_exact_branch_id_and_base(self):
        policy = self.policy()
        authorization = self.authorization()
        self.assertEqual(
            "fix/security-2026-13-openapi-yamlreader", authorization["authorized_source_branch"]
        )
        self.assertEqual(
            "13765fbb252ee9d0b9fb13a9a5a8527efda4e79c", authorization["authorized_base_sha"]
        )
        self.assertEqual(
            rel000.SECURITY_REMEDIATION,
            rel000.resolve_rel000_mode(
                policy, authorization["authorized_source_branch"], authorization["id"]
            ),
        )
        self.assertIsNotNone(
            rel000.validate_mode_authorization(
                rel000.SECURITY_REMEDIATION,
                policy,
                authorization["authorized_source_branch"],
                authorization["authorized_base_sha"],
                authorization["id"],
            )
        )
        self.assert_reason(
            "REMEDIATION_ID_REQUIRED",
            lambda: rel000.resolve_rel000_mode(policy, authorization["authorized_source_branch"]),
        )
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(policy, "feature/other", authorization["id"]),
        )
        # The other active NuGet route does not accept this branch, nor this id another one.
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(
                policy, "fix/security-2026-12-signalr-common", authorization["id"]
            ),
        )

    def test_wrong_base_sha_is_rejected(self):
        authorization = self.authorization()
        self.assert_reason(
            "SECURITY_REMEDIATION_BASE_MISMATCH",
            lambda: rel000.validate_mode_authorization(
                rel000.SECURITY_REMEDIATION,
                self.policy(),
                authorization["authorized_source_branch"],
                "0" * 40,
                authorization["id"],
            ),
        )

    def test_authorization_is_exact_and_tampering_is_rejected(self):
        authorization = self.authorization()
        self.assertEqual(
            [*authorization["issue_advisories"][self.ISSUE], self.KNOWN_ADVISORY],
            authorization["expected_base_advisories"],
        )
        moves = authorization["expected_nuget_package_moves"]
        # Exactly the owner's table: two packages, SharpYaml unchanged and therefore absent.
        self.assertEqual(
            {
                "Microsoft.OpenApi": [
                    self.API_LOCK,
                    self.ARCHITECTURE_LOCK,
                    self.CONTRACT_LOCK,
                    self.INTEGRATION_LOCK,
                ],
                "Microsoft.OpenApi.YamlReader": [self.CONTRACT_LOCK],
            },
            {package: move["lock_files"] for package, move in moves.items()},
        )
        self.assertEqual(
            {("2.7.5", "2.12.0", False)},
            {
                (move["from_version"], move["to_version"], move["pinned_centrally"])
                for move in moves.values()
            },
        )
        self.assertNotIn("SharpYaml", moves)
        self.assertEqual([], authorization["expected_central_version_additions"])
        self.assertFalse(authorization["central_package_transitive_pinning_required"])
        self.assertFalse(
            [
                path
                for path in authorization["allowed_non_dependency_files"]
                if path.startswith("docs/normative/") or path.endswith(".cs")
            ]
        )
        mutations = [
            lambda item: item.update(tracked_issue=260),
            lambda item: item.update(tracked_issue_title="SEC-2026-13: something else"),
            lambda item: item["issue_advisories"][self.ISSUE].append(self.KNOWN_ADVISORY),
            lambda item: item["issue_advisories"][self.ISSUE].pop(),
            lambda item: item["expected_base_advisories"].pop(),
            lambda item: item["expected_base_packages"].update(
                {self.ADVISORY: "Microsoft.OpenApi"}
            ),
            lambda item: item["expected_base_severities"].update({self.ADVISORY: "moderate"}),
            lambda item: item["expected_base_totals"].update(high=1, total=1),
            lambda item: item["expected_branch_totals"].update(high=0, total=0),
            lambda item: item["expected_cves"].update({self.ADVISORY: "CVE-2026-0000"}),
            lambda item: item.update(nuget_affected_range=">=2.0.0 <2.12.0"),
            lambda item: item.update(nuget_first_patched_version="2.12.2"),
            lambda item: item["allowed_direct_packages"].append("SharpYaml"),
            lambda item: item["allowed_dependency_files"].append(
                "src/Paqueteria.Worker/packages.lock.json"
            ),
            lambda item: item["required_dependency_files"].pop(),
            lambda item: item["allowed_non_dependency_files"].append(
                "src/Paqueteria.Api/Program.cs"
            ),
            lambda item: item["allowed_non_dependency_files"].append(
                "docs/normative/v0.6/decision-log.md"
            ),
            lambda item: item["expected_central_version_changes"][
                "Microsoft.OpenApi.YamlReader"
            ].update(to="2.12.2"),
            lambda item: item["expected_central_version_changes"].pop("Microsoft.OpenApi"),
            # The "Subir a 2.12.2" option (not chosen) would also pin SharpYaml 2.1.5.
            lambda item: item["expected_central_version_additions"].append(
                {"id": "SharpYaml", "version": "2.1.5", "before": "System.Security.Cryptography.Pkcs"}
            ),
            lambda item: item.update(central_package_transitive_pinning_required=True),
            lambda item: item["expected_nuget_package_moves"].pop(
                "Microsoft.OpenApi.YamlReader"
            ),
            lambda item: item["expected_nuget_package_moves"].update(
                {
                    "SharpYaml": {
                        "from_version": "2.1.4",
                        "from_content_hash": "A" * 86 + "==",
                        "to_version": "2.1.5",
                        "to_content_hash": "B" * 86 + "==",
                        "pinned_centrally": False,
                        "lock_files": [self.CONTRACT_LOCK],
                    }
                }
            ),
            lambda item: item["expected_nuget_package_moves"]["Microsoft.OpenApi"].update(
                to_content_hash="A" * 86 + "=="
            ),
            lambda item: item["expected_nuget_package_moves"]["Microsoft.OpenApi.YamlReader"][
                "lock_files"
            ].append(self.INTEGRATION_LOCK),
            lambda item: item["expected_nuget_package_moves"]["Microsoft.OpenApi"].update(
                pinned_centrally=True
            ),
            lambda item: item["expected_lockfile_sha256"].update({self.API_LOCK: "x"}),
            lambda item: item["expected_lockfile_sha256"].pop(self.API_LOCK),
            lambda item: item.update(related_tracked_issue=40),
            lambda item: item.update(require_sharp_runtime_smoke=True),
            lambda item: item.update(target_sharp_version="0.35.5"),
            lambda item: item.update(manual_lockfile_edits_allowed=True),
        ]
        for index, mutate in enumerate(mutations):
            with self.subTest(mutation=index):
                path = self.policy_with(mutate)
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                )

    def test_nuget_graph_fields_belong_only_to_this_exact_authorization(self):
        authorization = self.authorization()
        for field in rel000.NUGET_REMEDIATION_GRAPH_FIELDS:
            # Neither another active authorization nor a retired one may carry them, and the
            # retired SEC-2026-12 entry may not carry this graph instead of its own.
            for target in (
                rel000.WEB_TRANSITIVE_REMEDIATION_ID,
                rel000.BRACES_KNOWN_ADVISORY_ID,
                rel000.NEXT_SHARP_SOURCEMAP_REMEDIATION_ID,
                rel000.SIGNALR_CRYPTOGRAPHY_REMEDIATION_ID,
            ):
                with self.subTest(field=field, target=target):
                    value = copy.deepcopy(self.policy_value)
                    for item in [*value["historical_remediations"], *value["active_remediations"]]:
                        if item["id"] == target:
                            item[field] = copy.deepcopy(authorization[field])
                    path = self.root / "policy.json"
                    path.write_text(json.dumps(value), encoding="utf-8")
                    self.assert_reason(
                        "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                    )

        # Retired, the entry still declares exactly this graph (the permanent check reads
        # it), so a historical copy with any other move or central edit fails closed too.
        def retired_policy(mutate) -> Path:
            retired = copy.deepcopy(authorization)
            retired["status"] = "MERGED"
            mutate(retired)
            value = copy.deepcopy(self.policy_value)
            value["active_remediations"] = [
                item
                for item in value["active_remediations"]
                if item["id"] != rel000.OPENAPI_YAMLREADER_REMEDIATION_ID
            ]
            value["historical_remediations"].append(retired)
            path = self.root / "retired.json"
            path.write_text(json.dumps(value), encoding="utf-8")
            return path

        for name, mutate in (
            (
                "other move",
                lambda item: item["expected_nuget_package_moves"]["Microsoft.OpenApi"].update(
                    to_version="2.12.2"
                ),
            ),
            (
                "other central change",
                lambda item: item["expected_central_version_changes"][
                    "Microsoft.OpenApi"
                ].update(to="2.12.2"),
            ),
            (
                "central addition",
                lambda item: item["expected_central_version_additions"].append(
                    {"id": "SharpYaml", "version": "2.1.5", "before": "Testcontainers.PostgreSql"}
                ),
            ),
            (
                "pinning claimed",
                lambda item: item.update(central_package_transitive_pinning_required=True),
            ),
            (
                "SEC-2026-12 graph",
                lambda item: item.update(
                    expected_nuget_package_moves=copy.deepcopy(
                        rel000.SIGNALR_CRYPTOGRAPHY_NUGET_PACKAGE_MOVES
                    )
                ),
            ),
        ):
            with self.subTest(retired=name):
                path = retired_policy(mutate)
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                )
        path = retired_policy(lambda item: None)
        # The replayed retirement appends SEC-2026-13 after the retired SEC-2026-17.
        self.assertEqual(
            [
                rel000.SIGNALR_CRYPTOGRAPHY_REMEDIATION_ID,
                rel000.DOTNET_WEB_REMEDIATION_ID,
                rel000.OPENAPI_YAMLREADER_REMEDIATION_ID,
            ],
            [
                item["id"]
                for item in rel000.security_remediation_nuget_graphs(
                    rel000.load_remediation_policy(path)
                )
            ],
        )

    def test_exact_generated_dependency_graph_is_accepted(self):
        root, base, authorization = self.dependency_repo()
        result = self.validate_dependency(root, base, authorization)
        self.assertEqual("AUTHORIZED_SECURITY_REMEDIATION", result["dependency_diff_against_base"])
        self.assertEqual(rel000.OPENAPI_YAMLREADER_REMEDIATION_ID, result["remediation_id"])
        self.assertEqual(authorization["required_dependency_files"], result["changed_dependency_files"])
        self.assertEqual(rel000.OPENAPI_YAMLREADER_LOCK_FILES, result["nuget_lockfiles_regenerated"])
        self.assertEqual(authorization["expected_lockfile_sha256"], result["nuget_lockfile_sha256"])
        self.assertEqual(
            {"Microsoft.OpenApi": "2.12.0", "Microsoft.OpenApi.YamlReader": "2.12.0"},
            result["nuget_versions"],
        )
        # Pinning stays on from SEC-2026-12; this remediation neither adds nor removes it.
        self.assertTrue(result["central_package_transitive_pinning"])
        self.assertFalse(result["dependency_workspace_changed"])

    def test_generated_graph_is_exactly_the_owner_table(self):
        """Per lock file, only the table's nodes (and the API project's request) differ."""

        for relative in rel000.OPENAPI_YAMLREADER_LOCK_FILES:
            with self.subTest(lock=relative):
                base = json.loads(self.base_file(relative))["dependencies"]["net10.0"]
                target = json.loads(self.target_file(relative))["dependencies"]["net10.0"]
                self.assertEqual(set(base), set(target))
                changed = sorted(name for name in base if base[name] != target[name])
                expected = ["Microsoft.OpenApi"]
                if relative == self.CONTRACT_LOCK:
                    expected.append("Microsoft.OpenApi.YamlReader")
                if relative in (self.ARCHITECTURE_LOCK, self.INTEGRATION_LOCK):
                    # The paqueteria.api project node requests the API's own reference.
                    expected.append("paqueteria.api")
                    self.assertEqual(
                        ("[2.7.5, )", "[2.12.0, )"),
                        (
                            base["paqueteria.api"]["dependencies"]["Microsoft.OpenApi"],
                            target["paqueteria.api"]["dependencies"]["Microsoft.OpenApi"],
                        ),
                    )
                self.assertEqual(sorted(expected), changed)
                self.assertEqual(base["Microsoft.OpenApi"]["type"], target["Microsoft.OpenApi"]["type"])
        contract = json.loads(self.target_file(self.CONTRACT_LOCK))["dependencies"]["net10.0"]
        base_contract = json.loads(self.base_file(self.CONTRACT_LOCK))["dependencies"]["net10.0"]
        self.assertEqual(base_contract["SharpYaml"], contract["SharpYaml"])
        self.assertEqual("2.1.4", contract["SharpYaml"]["resolved"])
        self.assertEqual(
            {"Microsoft.OpenApi": "2.12.0", "SharpYaml": "2.1.4"},
            contract["Microsoft.OpenApi.YamlReader"]["dependencies"],
        )
        # ASP.NET Core OpenAPI keeps its nuspec minimum; only the central pin resolves 2.12.0.
        api = json.loads(self.target_file(self.API_LOCK))["dependencies"]["net10.0"]
        self.assertEqual(
            {"Microsoft.OpenApi": "2.0.0"}, api["Microsoft.AspNetCore.OpenApi"]["dependencies"]
        )

    def test_file_outside_allowlist_is_rejected(self):
        for relative in (
            "src/Paqueteria.Api/Program.cs",
            # A main-direct remediation never touches docs/normative/**, so the back-sync
            # merges cleanly; the decision-log row goes in with the retirement.
            "docs/normative/v0.6/decision-log.md",
        ):
            with self.subTest(file=relative):
                root, base, authorization = self.dependency_repo()
                path = root / relative
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text("drift\n", encoding="utf-8")
                self.assert_reason(
                    "SECURITY_REMEDIATION_FILE_SCOPE_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )
        # Another lockfile (the Worker never references Microsoft.OpenApi) is a dependency
        # file outside the authorization.
        root, base, authorization = self.dependency_repo()
        path = root / "src/Paqueteria.Worker/packages.lock.json"
        path.parent.mkdir(parents=True)
        path.write_text('{"version": 2, "dependencies": {"net10.0": {}}}\n', encoding="utf-8")
        self.assert_reason(
            "UNAUTHORIZED_DEPENDENCY_FILE_CHANGED",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_every_authorized_dependency_file_must_change(self):
        for relative in (self.API_LOCK, self.INTEGRATION_LOCK):
            with self.subTest(lock=relative):
                root, base, authorization = self.dependency_repo()
                (root / relative).write_bytes(self.base_file(relative))
                self.assert_reason(
                    "SECURITY_REMEDIATION_DEPENDENCY_SCOPE_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )

    def test_central_manifest_drift_is_rejected(self):
        pinning = rel000.CENTRAL_TRANSITIVE_PINNING_LINE
        core = '    <PackageVersion Include="Microsoft.OpenApi" Version="2.12.0" />\n'
        reader = '    <PackageVersion Include="Microsoft.OpenApi.YamlReader" Version="2.12.0" />\n'
        for old, new in (
            # Either package stays vulnerable, or jumps past the authorized patch.
            (core, core.replace("2.12.0", "2.7.5")),
            (core, core.replace("2.12.0", "2.12.2")),
            (reader, reader.replace("2.12.0", "2.7.5")),
            (reader, reader.replace("2.12.0", "2.12.2")),
            # The two lines are reordered or one is dropped.
            (core + reader, reader + core),
            (reader, ""),
            # SharpYaml is pinned (the 2.12.2 option the owner did not choose).
            (reader, reader + '    <PackageVersion Include="SharpYaml" Version="2.1.5" />\n'),
            # Transitive pinning is dropped or turned off.
            (f"    {pinning}\n", ""),
            (pinning, pinning.replace(">true<", ">false<")),
            # NuGet audit suppression is outside the exact edits.
            (f"    {pinning}\n", f"    {pinning}\n    <NuGetAuditMode>direct</NuGetAuditMode>\n"),
        ):
            with self.subTest(old=old, new=new):
                root, base, authorization = self.dependency_repo()
                self.rewrite(root / rel000.CENTRAL_PACKAGES_PATH, old, new)
                self.assert_reason(
                    "NUGET_CENTRAL_VERSION_CHANGE_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )

    def test_lock_change_outside_the_authorized_graph_is_rejected(self):
        def unrelated(nodes):
            nodes["Npgsql"]["contentHash"] = "A" * 86 + "=="

        def sharpyaml_moved(nodes):
            nodes["SharpYaml"].update(resolved="2.1.5", contentHash="A" * 86 + "==")

        def stale_edge(nodes):
            nodes["Microsoft.OpenApi.YamlReader"]["dependencies"]["Microsoft.OpenApi"] = "2.7.5"

        def other_hash(nodes):
            nodes["Microsoft.OpenApi.YamlReader"]["contentHash"] = "A" * 86 + "=="

        def vulnerable_reader(nodes):
            base = json.loads(self.base_file(self.CONTRACT_LOCK))
            nodes["Microsoft.OpenApi.YamlReader"] = base["dependencies"]["net10.0"][
                "Microsoft.OpenApi.YamlReader"
            ]

        def other_request(nodes):
            nodes["Microsoft.OpenApi"]["requested"] = "[2.12.0, 3.0.0)"

        def added(nodes):
            nodes["System.Text.Json"] = {
                "type": "Transitive",
                "resolved": "8.0.5",
                "contentHash": "A" * 86 + "==",
            }

        for name, mutate, package in (
            ("unrelated node", unrelated, "Npgsql"),
            ("SharpYaml moved", sharpyaml_moved, "SharpYaml"),
            ("stale edge", stale_edge, "Microsoft.OpenApi.YamlReader"),
            ("other content hash", other_hash, "Microsoft.OpenApi.YamlReader"),
            ("vulnerable YamlReader retained", vulnerable_reader, "Microsoft.OpenApi.YamlReader"),
            ("other request", other_request, "Microsoft.OpenApi"),
            ("added package", added, "System.Text.Json"),
        ):
            with self.subTest(case=name):
                root, base, authorization = self.dependency_repo()
                self.edit_lock(root / self.CONTRACT_LOCK, mutate)
                failure = self.assert_reason(
                    "NUGET_LOCK_GRAPH_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )
                self.assertEqual(package, failure.details["package"])
                self.assertEqual(self.CONTRACT_LOCK, failure.details["file"])

        def stale_project_request(nodes):
            nodes["paqueteria.api"]["dependencies"]["Microsoft.OpenApi"] = "[2.7.5, )"

        def not_central(nodes):
            nodes["Microsoft.OpenApi"]["type"] = "Transitive"
            del nodes["Microsoft.OpenApi"]["requested"]

        def aspnetcore_edge(nodes):
            nodes["Microsoft.AspNetCore.OpenApi"]["dependencies"]["Microsoft.OpenApi"] = "2.12.0"

        for name, mutate, package in (
            ("stale project request", stale_project_request, "paqueteria.api"),
            ("no longer CentralTransitive", not_central, "Microsoft.OpenApi"),
            ("ASP.NET Core OpenAPI edge moved", aspnetcore_edge, "Microsoft.AspNetCore.OpenApi"),
        ):
            with self.subTest(case=name):
                root, base, authorization = self.dependency_repo()
                self.edit_lock(root / self.ARCHITECTURE_LOCK, mutate)
                failure = self.assert_reason(
                    "NUGET_LOCK_GRAPH_INVALID",
                    lambda: self.validate_dependency(root, base, authorization),
                )
                self.assertEqual(package, failure.details["package"])
                self.assertEqual(self.ARCHITECTURE_LOCK, failure.details["file"])

    def test_yamlreader_never_moves_outside_the_contract_tests(self):
        root, base, authorization = self.dependency_repo()

        def add_reader(nodes):
            nodes["Microsoft.OpenApi.YamlReader"] = {
                "type": "Transitive",
                "resolved": "2.12.0",
                "contentHash": authorization["expected_nuget_package_moves"][
                    "Microsoft.OpenApi.YamlReader"
                ]["to_content_hash"],
            }

        self.edit_lock(root / self.INTEGRATION_LOCK, add_reader)
        failure = self.assert_reason(
            "NUGET_LOCK_GRAPH_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )
        self.assertEqual(self.INTEGRATION_LOCK, failure.details["file"])

    def test_generated_lockfile_drift_is_rejected(self):
        # Same graph, other bytes: only the generated file is accepted.
        root, base, authorization = self.dependency_repo()
        path = root / self.API_LOCK
        path.write_bytes(path.read_bytes() + b"\n")
        self.assert_reason(
            "LOCKFILE_GENERATED_GRAPH_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )
        root, base, authorization = self.dependency_repo()
        authorization["expected_lockfile_sha256"][self.CONTRACT_LOCK] = "0" * 64
        self.assert_reason(
            "LOCKFILE_GENERATED_GRAPH_INVALID",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_prerelease_target_is_rejected(self):
        root, base, authorization = self.dependency_repo()
        authorization["expected_nuget_package_moves"]["Microsoft.OpenApi.YamlReader"][
            "to_version"
        ] = "2.12.0-preview.1"
        self.assert_reason(
            "PRERELEASE_DEPENDENCY_REJECTED",
            lambda: self.validate_dependency(root, base, authorization),
        )

    def test_base_must_be_the_authorized_vulnerable_graph(self):
        authorization = self.authorization()
        moves = authorization["expected_nuget_package_moves"]
        for relative in rel000.OPENAPI_YAMLREADER_LOCK_FILES:
            with self.subTest(lock=relative):
                self.assertEqual(
                    json.loads(self.target_file(relative)),
                    rel000.nuget_remediation_expected_lock(
                        relative, json.loads(self.base_file(relative)), moves
                    ),
                )
        for relative, name, mutate in (
            (
                self.ARCHITECTURE_LOCK,
                "other start",
                lambda nodes: nodes["Microsoft.OpenApi"].update(resolved="2.7.4"),
            ),
            (
                self.ARCHITECTURE_LOCK,
                "other request",
                lambda nodes: nodes["Microsoft.OpenApi"].update(requested="[2.7.4, )"),
            ),
            (
                self.API_LOCK,
                "other hash",
                lambda nodes: nodes["Microsoft.OpenApi"].update(contentHash="x"),
            ),
            (
                self.CONTRACT_LOCK,
                "missing",
                lambda nodes: nodes.pop("Microsoft.OpenApi.YamlReader"),
            ),
        ):
            with self.subTest(lock=relative, case=name):
                tampered = json.loads(self.base_file(relative))
                mutate(tampered["dependencies"]["net10.0"])
                self.assert_reason(
                    "BASE_LOCK_GRAPH_UNEXPECTED",
                    lambda: rel000.nuget_remediation_expected_lock(relative, tampered, moves),
                )
        base_props = self.base_file(rel000.CENTRAL_PACKAGES_PATH).decode("utf-8")
        # The base already has transitive pinning (SEC-2026-12); this remediation keeps it.
        self.assertIn(rel000.CENTRAL_TRANSITIVE_PINNING_LINE, base_props)
        self.assertEqual(
            self.target_file(rel000.CENTRAL_PACKAGES_PATH).decode("utf-8").splitlines(),
            rel000.nuget_remediation_expected_props(base_props, authorization),
        )
        reader = '<PackageVersion Include="Microsoft.OpenApi.YamlReader" Version="2.7.5" />'
        for old, new in (
            ('"Microsoft.OpenApi" Version="2.7.5"', '"Microsoft.OpenApi" Version="2.7.4"'),
            (reader, f"{reader}\n    {reader}"),
        ):
            with self.subTest(old=old):
                self.assertIn(old, base_props)
                self.assert_reason(
                    "BASE_CENTRAL_PACKAGES_UNEXPECTED",
                    lambda: rel000.nuget_remediation_expected_props(
                        base_props.replace(old, new, 1), authorization
                    ),
                )

    def test_permanent_graph_admits_exactly_this_remediation(self):
        """The MVP-0 freeze accepts these exact moves, and nothing near them."""

        policy = self.policy()
        authorization = self.authorization()
        moves = authorization["expected_nuget_package_moves"]
        graphs = rel000.security_remediation_nuget_graphs(policy)
        # The replay puts SEC-2026-13 back among the active authorizations, after the retired
        # SEC-2026-17.
        self.assertEqual(
            [
                rel000.SIGNALR_CRYPTOGRAPHY_REMEDIATION_ID,
                rel000.DOTNET_WEB_REMEDIATION_ID,
                rel000.OPENAPI_YAMLREADER_REMEDIATION_ID,
            ],
            [item["id"] for item in graphs],
        )
        # Undoing the exact moves restores every authorized base lockfile and the manifest.
        for relative in rel000.OPENAPI_YAMLREADER_LOCK_FILES:
            with self.subTest(lock=relative):
                self.assertEqual(
                    json.loads(self.base_file(relative)),
                    rel000.nuget_remediation_reverted_lock(
                        relative, json.loads(self.target_file(relative)), moves
                    ),
                )
        self.assertEqual(
            self.base_file(rel000.CENTRAL_PACKAGES_PATH).decode("utf-8"),
            rel000.nuget_remediation_reverted_props(
                self.target_file(rel000.CENTRAL_PACKAGES_PATH).decode("utf-8"), authorization
            ),
        )
        # A node that is not exactly at its target is never undone, so the freeze judges it.
        current = json.loads(self.target_file(self.CONTRACT_LOCK))
        current["dependencies"]["net10.0"]["Microsoft.OpenApi.YamlReader"]["contentHash"] = "x"
        reverted = rel000.nuget_remediation_reverted_lock(self.CONTRACT_LOCK, current, moves)
        nodes = reverted["dependencies"]["net10.0"]
        self.assertEqual("x", nodes["Microsoft.OpenApi.YamlReader"]["contentHash"])
        self.assertEqual("2.7.5", nodes["Microsoft.OpenApi"]["resolved"])
        # A CentralTransitive node or a project request at any other range is not this
        # remediation's: it stays as it is, so test_k judges it and fails closed.
        current = json.loads(self.target_file(self.INTEGRATION_LOCK))
        current["dependencies"]["net10.0"]["Microsoft.OpenApi"]["requested"] = "[2.12.1, )"
        current["dependencies"]["net10.0"]["paqueteria.api"]["dependencies"][
            "Microsoft.OpenApi"
        ] = "[2.12.1, )"
        kept = copy.deepcopy(current)
        self.assertEqual(
            kept,
            rel000.nuget_remediation_reverted_lock(self.INTEGRATION_LOCK, current, moves),
        )
        # A manifest missing any one edit is left as it is.
        props = self.target_file(rel000.CENTRAL_PACKAGES_PATH).decode("utf-8")
        partial = props.replace(
            '"Microsoft.OpenApi.YamlReader" Version="2.12.0"',
            '"Microsoft.OpenApi.YamlReader" Version="2.7.5"',
        )
        self.assertNotEqual(props, partial)
        self.assertEqual(partial, rel000.nuget_remediation_reverted_props(partial, authorization))
        # Against the MVP-0 baseline, the checkout passes only with both remediation graphs.
        admissions = policy["dependency_admissions"]
        for name, subset in (("none", None), ("SEC-2026-12 only", graphs[:1])):
            with self.subTest(graphs=name):
                self.assert_reason(
                    "BASELINE_CENTRAL_PACKAGES_CHANGED",
                    lambda: rel000.validate_admitted_central_packages(
                        REPOSITORY_ROOT, self.MVP0_BASELINE, admissions, subset
                    ),
                )
        self.assertTrue(
            rel000.validate_admitted_central_packages(
                REPOSITORY_ROOT, self.MVP0_BASELINE, admissions, graphs
            )["changed"]
        )
        changed = sorted(
            {
                path
                for output in (
                    rel000.run_git(REPOSITORY_ROOT, "diff", "--name-only", self.MVP0_BASELINE),
                    rel000.run_git(REPOSITORY_ROOT, "ls-files", "--others", "--exclude-standard"),
                )
                for path in output.splitlines()
                if path.strip()
            }
        )
        lockfiles = sorted(path for path in changed if Path(path).name == "packages.lock.json")
        self.assertTrue(set(rel000.OPENAPI_YAMLREADER_LOCK_FILES) <= set(lockfiles))
        self.assertEqual(
            lockfiles,
            rel000.package_graph_lockfile_diff(
                REPOSITORY_ROOT, self.MVP0_BASELINE, changed, admissions, graphs
            )[0],
        )

    def test_real_audits_and_issue_are_pending_merge_with_braces_accepted(self):
        authorization = self.authorization()
        result = self.security()
        self.assertEqual(rel000.SECURITY_REMEDIATION, result["mode"])
        self.assertEqual("REMEDIATED_PENDING_MERGE", result["dependency_security_status"])
        self.assertEqual(
            "BLOCKED_BY_SECURITY_REMEDIATION_MERGE_AND_OWNER_DECISION",
            result["release_candidate_status"],
        )
        self.assertEqual(
            [
                ("Issue #5", "CLOSED", 1, "REMEDIATED"),
                ("Issue #280", "OPEN", 1, "REMEDIATED_PENDING_MERGE"),
                ("Issue #180", "OPEN", 1, "ACCEPTED_KNOWN_ADVISORY"),
            ],
            [
                (item["id"], item["state"], item["tracked_advisories"], item["remediation_status"])
                for item in result["known_security_issues"]
            ],
        )
        self.assertEqual([self.KNOWN_ADVISORY], result["remaining_advisory_ids"])
        self.assertEqual(
            sorted(value.upper() for value in authorization["issue_advisories"][self.ISSUE]),
            result["removed_advisory_ids"],
        )
        self.assertEqual(
            {"Issue #280"}, {item["tracking_issue"] for item in result["remediated_advisories"]}
        )
        self.assertEqual(
            {"total": 1, "critical": 0, "high": 1, "moderate": 0, "low": 0},
            result["branch_totals"],
        )
        self.assertIsNone(result["related_security_issue"])
        rel000.assert_redacted(result["accepted_known_advisories"])

    def test_sanitized_nuget_audit_matches_the_authorized_baseline(self):
        """sanitize-audit merges the contract and integration findings as CI produces them."""

        contract = {
            "version": 1,
            "parameters": "--vulnerable --include-transitive",
            "sources": ["https://api.nuget.org/v3/index.json"],
            "projects": [
                {
                    "path": "tests/Paqueteria.ContractTests/Paqueteria.ContractTests.csproj",
                    "frameworks": [
                        {
                            "framework": "net10.0",
                            "topLevelPackages": [
                                {
                                    "id": "Microsoft.OpenApi.YamlReader",
                                    "requestedVersion": "2.7.5",
                                    "resolvedVersion": "2.7.5",
                                    "vulnerabilities": [
                                        {
                                            "severity": "High",
                                            "advisoryurl": f"https://github.com/advisories/{self.ADVISORY}",
                                        }
                                    ],
                                }
                            ],
                        }
                    ],
                }
            ],
        }
        # The integration tests carry no YamlReader: their audit lists the project only.
        integration = {
            "version": 1,
            "parameters": "--vulnerable --include-transitive",
            "sources": ["https://api.nuget.org/v3/index.json"],
            "projects": [
                {"path": "tests/Paqueteria.IntegrationTests/Paqueteria.IntegrationTests.csproj"}
            ],
        }
        for name, value in (
            ("pnpm", {"advisories": {}}),
            ("contract", contract),
            ("integration", integration),
        ):
            (self.root / f"{name}.json").write_text(json.dumps(value), encoding="utf-8")
        output = self.root / "base-audit.json"
        rel000.sanitize_audit(
            self.root / "pnpm.json",
            output,
            True,
            # pnpm lists no advisory here, so it exits 0 (exit 1 without one fails closed).
            0,
            [self.root / "contract.json", self.root / "integration.json"],
        )
        sanitized = json.loads(output.read_text(encoding="utf-8"))
        self.assertEqual([self.yamlreader_advisory()], sanitized["advisories"])
        authorization = self.authorization()
        self.assertEqual(
            {value.lower() for value in authorization["issue_advisories"][self.ISSUE]},
            {item["advisory_id"].lower() for item in sanitized["advisories"]},
        )

    def test_retained_advisory_is_rejected_or_blocks(self):
        reader = self.yamlreader_advisory()
        self.assert_reason(
            "BRANCH_AUDIT_NOT_ZERO",
            lambda: self.security(branch=self.audit([self.braces_advisory(), reader])),
        )
        # A retained advisory that replaces braces in the totals still blocks the gate.
        self.assertEqual(
            "BLOCKED", self.security(branch=self.audit([reader]))["dependency_security_status"]
        )

    def test_base_audit_must_match_the_authorized_baseline(self):
        self.assert_reason(
            "BASE_AUDIT_UNEXPECTED",
            lambda: self.security(base=self.audit([self.braces_advisory()])),
        )
        advisories = self.base_advisories()
        advisories[0]["package"] = "Microsoft.OpenApi.Readers"
        self.assert_reason(
            "BASE_AFFECTED_PACKAGES_UNEXPECTED",
            lambda: self.security(base=self.audit(advisories)),
        )
        # The exact severity mapping is checked even when the totals still match.
        authorization = self.authorization()
        authorization["expected_base_severities"][self.ADVISORY] = "moderate"
        self.assert_reason(
            "BASE_ADVISORY_SEVERITIES_UNEXPECTED",
            lambda: self.security(authorization=authorization),
        )

    def test_tracking_issue_must_be_open_exact_and_not_cite_braces(self):
        self.assert_reason(
            "ADDITIONAL_SECURITY_ISSUE_STATE_INVALID",
            lambda: self.security(tracking=self.tracking(state="CLOSED")),
        )
        tracked = self.authorization()["issue_advisories"][self.ISSUE]
        for ids in (
            [],
            [*tracked, self.KNOWN_ADVISORY],
            [*tracked, "GHSA-aaaa-bbbb-cccc"],
        ):
            with self.subTest(ids=ids):
                self.assert_reason(
                    "ADDITIONAL_SECURITY_TRACKING_INVALID",
                    lambda: self.security(tracking=self.tracking(tracked=ids)),
                )
        root, base, _ = self.dependency_repo()
        self.assert_reason(
            "KNOWN_ADVISORY_ISSUE_STATE_INVALID",
            lambda: self.accepted(
                root, base, self.tracking(known_issues=[self.known_issue(state="CLOSED")])
            ),
        )

    def test_sharp_runtime_smoke_is_not_required(self):
        self.assertEqual(
            {"executed": False, "status": "NOT_REQUIRED"},
            rel000.validate_sharp_runtime_smoke(
                None, rel000.SECURITY_REMEDIATION, self.authorization()
            ),
        )

    def test_fixture_and_both_workflows_bind_issue_branch_and_remediation(self):
        # The retirement removed this binding from the checkout (see the web-transitive
        # binding test); the tree PR #282 validated (validated_target_sha) carried it in the
        # fixture and in both workflows.
        fixture = json.loads(self.target_file("tests/fixtures/rel-000/security-tracking.json"))
        self.assertEqual(
            280, fixture["remediation_issues"][rel000.OPENAPI_YAMLREADER_REMEDIATION_ID]
        )
        self.assertEqual({rel000.BRACES_KNOWN_ADVISORY_ID: 180}, fixture["known_advisory_issues"])
        for name in ("ci.yml", "pr-validation.yml"):
            workflow = self.target_file(f".github/workflows/{name}").decode("utf-8")
            with self.subTest(workflow=name):
                self.assertIn(
                    "github.head_ref == 'fix/security-2026-13-openapi-yamlreader' "
                    "&& 'SEC-2026-13-OPENAPI-YAMLREADER'",
                    workflow,
                )


class DotnetWebRemediationPolicyTests(unittest.TestCase):
    """SEC-2026-17: one remediation for the NuGet and web advisories open on 2026-12-23.

    The owner admitted Microsoft.Bcl.Cryptography 10.0.2 -> 10.0.16 through a central pin (T1,
    "Remediar con la tabla") and widened the table (T4, "Ampliar la tabla"): YamlDotNet 18.1.0 ->
    18.1.2; next and eslint-config-next 16.4.1 -> 16.4.5 with the Sharp edge re-anchored; the
    overrides vite 8.1.7, cross-spawn 7.1.1, ws 7.5.14, semver 6.3.2 and 7.8.6; and minimatch
    GHSA-c859-jr93-m5j4 accepted as a known advisory alongside SEC-2026-16's. One authorization
    covers both ecosystems, as SEC-2026-08 did. Regeneration also moves rolldown (vite 8.1.7
    requires ~1.1.7), records the vite override in two peer ranges and drops one stale
    Project-node edge of the UnitTests lockfile; each is declared exactly.
    """

    WEB_FILES = ("apps/web/package.json", "apps/web/pnpm-lock.yaml", "apps/web/pnpm-workspace.yaml")
    UNIT_LOCK = "tests/Paqueteria.UnitTests/packages.lock.json"
    CONTRACT_LOCK = "tests/Paqueteria.ContractTests/packages.lock.json"
    ESCAPE = "GHSA-c859-jr93-m5j4"
    GLOBPARTS = "GHSA-g3hv-75wg-m249"
    # The real sanitized REL-000 audits of 2026-12-23 (pnpm 11.15.1 plus `dotnet package list`
    # for ContractTests and IntegrationTests), byte for byte what sanitize-audit produced: the
    # authorized base 49af7486 and this branch.
    BASE_ADVISORIES = [
        ("GHSA-37g9-w4hg-h9qr", "ws", ["7.5.13"], "high", ">=7.0.0 <7.5.14", ">=7.5.14", "transitive", 1, True),
        ("GHSA-7qx7-33qx-rqx2", "next", ["16.4.1"], "moderate", ">=16.0.0 <=16.4.4", ">=16.4.5", "direct", 1, True),
        ("GHSA-JHXF-6QFF-P2JG", "Microsoft.Bcl.Cryptography", ["10.0.2"], "high", "10.0.2", "consult-advisory", "transitive", 1, False),
        ("GHSA-R5W3-C3GF-W53H", "YamlDotNet", ["18.1.0"], "high", "18.1.0", "consult-advisory", "direct", 1, False),
        ("GHSA-c859-jr93-m5j4", "minimatch", ["10.2.5"], "moderate", ">=7.4.0 <=11.0.7", ">=11.0.8", "transitive", 11, True),
        ("GHSA-f3mh-rxg3-f5g2", "next", ["16.4.1"], "moderate", ">=16.0.0 <=16.4.4", ">=16.4.5", "direct", 1, True),
        ("GHSA-g3hv-75wg-m249", "minimatch", ["10.2.5"], "moderate", ">=7.0.0 <11.0.1", ">=11.0.1", "transitive", 11, True),
        ("GHSA-ghv9-86vm-4v8m", "cross-spawn", ["7.0.6"], "critical", ">=7.0.0 <7.1.0", ">=7.1.0", "transitive", 27, True),
        ("GHSA-m6qr-m48x-3xhh", "cross-spawn", ["7.0.6"], "high", ">=7.0.4 <7.1.0", ">=7.1.0", "transitive", 27, True),
        ("GHSA-mfr8-8qww-v76h", "next", ["16.4.1"], "moderate", ">=16.3.0 <=16.4.4", ">=16.4.5", "direct", 1, True),
        ("GHSA-p4f5-76q4-ffq7", "vite", ["8.1.6"], "critical", ">=8.0.0 <8.1.7", ">=8.1.7", "transitive", 2, True),
        ("GHSA-pc58-hwjq-p385", "next", ["16.4.1"], "moderate", ">=16.0.0 <=16.4.4", ">=16.4.5", "direct", 1, True),
        ("GHSA-rfgr-cjwv-66j6", "semver", ["6.3.1", "7.8.5"], "moderate", ">=6.0.0 <6.3.2 || >=7.0.0 <7.8.6", ">=6.3.2 || >=7.8.6", "transitive", 27, True),
        ("GHSA-rhh4-g77r-r9qj", "next", ["16.4.1"], "moderate", ">=16.0.0 <=16.4.4", ">=16.4.5", "direct", 1, True),
        ("GHSA-vc7v-qv4w-wrv8", "next", ["16.4.1"], "moderate", ">=16.2.0 <=16.4.4", ">=16.4.5", "direct", 1, True),
        ("GHSA-vvgp-ww4w-46vf", "next", ["16.4.1"], "moderate", ">=16.4.0 <=16.4.4", ">=16.4.5", "direct", 1, True),
        ("GHSA-w3gc-668g-rf8f", "cross-spawn", ["7.0.6"], "high", ">=7.0.0 <7.1.1", ">=7.1.1", "transitive", 27, True),
    ]

    MERGE_COMMIT = "a9c81ec66e47ed92c48fd69958efceac2eed82d7"

    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-dotnet-web-tests-")
        self.root = Path(self.temp.name)
        self.repository_policy_path = REPOSITORY_ROOT / rel000.REMEDIATION_POLICY_PATH
        current_policy = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
        # SEC-2026-18 later retired both minimatch acceptances; while #372 was open they were
        # active, so the replay starts from the policy as it stood before SEC-2026-18.
        replay_before_sec_2026_18(current_policy)
        # PR #372 merged, so the authorization is historical; the regression suite replays it as
        # the active authorization it was while the remediation branch was open.
        remediation = copy.deepcopy(
            next(
                item
                for item in current_policy["historical_remediations"]
                if item["id"] == rel000.DOTNET_WEB_REMEDIATION_ID
            )
        )
        for field in ("status", "validated_target_sha", "tracked_pull_request"):
            remediation.pop(field, None)
        self.policy_value = copy.deepcopy(current_policy)
        self.policy_value["historical_remediations"] = [
            item
            for item in self.policy_value["historical_remediations"]
            if item["id"] != rel000.DOTNET_WEB_REMEDIATION_ID
        ]
        # Its original slot was the last active authorization, after its minimatch acceptance.
        self.policy_value["active_remediations"].append(remediation)
        self.policy_path = self.root / "active-policy.json"
        self.policy_path.write_text(json.dumps(self.policy_value), encoding="utf-8")

    def tearDown(self) -> None:
        self.temp.cleanup()

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def policy(self):
        return rel000.load_remediation_policy(self.policy_path)

    def entry(self, identifier: str) -> dict[str, Any]:
        return copy.deepcopy(
            next(
                item
                for item in self.policy_value["active_remediations"]
                if item["id"] == identifier
            )
        )

    def authorization(self) -> dict[str, Any]:
        return self.entry(rel000.DOTNET_WEB_REMEDIATION_ID)

    def acceptance(self) -> dict[str, Any]:
        return self.entry(rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ID)

    def policy_with(self, mutate) -> Path:
        value = copy.deepcopy(self.policy_value)
        mutate(value)
        path = self.root / "policy.json"
        path.write_text(json.dumps(value), encoding="utf-8")
        return path

    def active_item(self, value: dict[str, Any], identifier: str) -> dict[str, Any]:
        return next(item for item in value["active_remediations"] if item["id"] == identifier)

    @staticmethod
    def base_file(relative: str) -> bytes:
        return subprocess.check_output(
            ["git", "show", f"{rel000.DOTNET_WEB_BASE_SHA}:{relative}"], cwd=REPOSITORY_ROOT
        )

    def retired(self) -> dict[str, Any]:
        policy = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
        return next(
            item
            for item in policy["historical_remediations"]
            if item["id"] == rel000.DOTNET_WEB_REMEDIATION_ID
        )

    def target_file(self, relative: str) -> bytes:
        """The file exactly as it merged (validated_target_sha), not the checkout.

        Later changes may move the checkout past this graph, so the regression suite replays
        the head Foundation CI passed 13/13 on, whose tree is the merge commit's.
        """

        return subprocess.check_output(
            ["git", "show", f"{self.retired()['validated_target_sha']}:{relative}"],
            cwd=REPOSITORY_ROOT,
        )

    def dependency_repo(self):
        """A repository at the authorized base dependency files, then the remediation's files."""

        authorization = self.authorization()
        root = Path(tempfile.mkdtemp(prefix="repo-", dir=self.root))
        for relative in authorization["required_dependency_files"]:
            path = root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(self.base_file(relative))
        subprocess.run(["git", "init", "-q"], cwd=root, check=True)
        subprocess.run(
            ["git", "config", "user.email", "rel000@example.invalid"], cwd=root, check=True
        )
        subprocess.run(["git", "config", "user.name", "REL-000 Tests"], cwd=root, check=True)
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "base"], cwd=root, check=True)
        base = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        for relative in authorization["required_dependency_files"]:
            (root / relative).write_bytes(self.target_file(relative))
        return root, base

    def validate(self, root, base, authorization=None):
        return rel000.validate_dependency_diff(
            root, base, rel000.SECURITY_REMEDIATION, authorization or self.authorization()
        )

    @staticmethod
    def rewrite(path: Path, old: str, new: str) -> None:
        text = path.read_text(encoding="utf-8")
        assert text.count(old) == 1, old
        path.write_text(text.replace(old, new), encoding="utf-8")

    @classmethod
    def audit(cls, advisories):
        values = copy.deepcopy(advisories)
        totals = {
            key: sum(item["severity"] == key for item in values)
            for key in ("critical", "high", "moderate", "low")
        }
        totals["total"] = len(values)
        return {
            "format_version": "paquetenvia-rel000-audit-v1",
            "command_executed": True,
            "command_exit_code": 1 if values else 0,
            "parse_succeeded": True,
            "totals": totals,
            "affected_packages": sorted({item["package"] for item in values}),
            "advisories": values,
        }

    @classmethod
    def base_advisories(cls):
        keys = (
            "advisory_id",
            "package",
            "installed_versions",
            "severity",
            "affected_range",
            "patched_range",
            "direct_or_transitive",
            "dependency_path_count",
            "fix_available",
        )
        return [
            {**dict(zip(keys, values)), "fix_compatibility": "requires_compatibility_assessment"}
            for values in cls.BASE_ADVISORIES
        ]

    def base_audit(self):
        return self.audit(self.base_advisories())

    def branch_audit(self):
        """The branch keeps exactly the two accepted minimatch advisories."""

        return self.audit(
            [
                item
                for item in self.base_advisories()
                if item["advisory_id"] in (self.ESCAPE, self.GLOBPARTS)
            ]
        )

    @staticmethod
    def known_issue(number, title, advisory, **changes):
        issue = {
            "number": number,
            "state": "OPEN",
            "title": title,
            "url": f"https://github.com/example/issues/{number}",
            "tracked_advisory_ids": [advisory.upper()],
        }
        issue.update(changes)
        return issue

    def known_issues(self):
        return [
            self.known_issue(
                rel000.MINIMATCH_KNOWN_ADVISORY_ISSUE,
                rel000.MINIMATCH_KNOWN_ADVISORY_ISSUE_TITLE,
                self.GLOBPARTS,
            ),
            self.known_issue(
                rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ISSUE,
                rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ISSUE_TITLE,
                self.ESCAPE,
            ),
        ]

    def tracking(self, tracked=None, known_issues=None):
        authorization = self.authorization()
        issue = str(authorization["tracked_issue"])
        return {
            "number": authorization["tracked_issue"],
            "state": "OPEN",
            "title": authorization["tracked_issue_title"],
            "url": f"https://github.com/example/issues/{issue}",
            "tracked_advisory_ids": sorted(
                value.upper()
                for value in (authorization["issue_advisories"][issue] if tracked is None else tracked)
            ),
            # CI always attaches the SEC-2026-08 related Issue; SEC-2026-17 ignores it.
            "related_issue": {
                "number": 40,
                "state": "CLOSED",
                "title": "SEC-2026-08: remediate transitive SSH.NET advisory",
                "url": "https://github.com/example/issues/40",
                "tracked_advisory_ids": ["GHSA-Q939-RPR3-3284"],
            },
            "known_advisory_issues": self.known_issues() if known_issues is None else known_issues,
        }

    @staticmethod
    def issue5():
        return {
            "number": 5,
            "state": "CLOSED",
            "title": "Sharp historical remediation",
            "url": "https://github.com/example/issues/5",
            "tracked_advisory_ids": [rel000.ISSUE5_ADVISORY],
        }

    def lock_repo(self, base_lock: bytes, branch_lock: bytes):
        root = Path(tempfile.mkdtemp(prefix="lock-repo-", dir=self.root))
        path = root / "apps/web/pnpm-lock.yaml"
        path.parent.mkdir(parents=True)
        path.write_bytes(base_lock)
        subprocess.run(["git", "init", "-q"], cwd=root, check=True)
        subprocess.run(
            ["git", "config", "user.email", "rel000@example.invalid"], cwd=root, check=True
        )
        subprocess.run(["git", "config", "user.name", "REL-000 Tests"], cwd=root, check=True)
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "base"], cwd=root, check=True)
        base = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        path.write_bytes(branch_lock)
        return root, base

    def remediation_security(self, tracking=None, base_audit=None, branch_audit=None):
        root, base = self.lock_repo(
            lockfile_before_sec_2026_17(), self.target_file("apps/web/pnpm-lock.yaml")
        )
        tracking = tracking if tracking is not None else self.tracking()
        base_audit = base_audit if base_audit is not None else self.base_audit()
        branch_audit = branch_audit if branch_audit is not None else self.branch_audit()
        accepted = rel000.resolve_accepted_known_advisories(
            root, base, self.policy(), tracking, base_audit, branch_audit, self.authorization()
        )
        return rel000.validate_issue_and_audit(
            self.issue5(),
            tracking,
            base_audit,
            branch_audit,
            {
                "dependency_diff_against_base": "AUTHORIZED_SECURITY_REMEDIATION",
                "vulnerable_lock_versions": [],
            },
            rel000.SECURITY_REMEDIATION,
            self.authorization(),
            accepted,
        )

    def test_policy_carries_the_exact_authorizations(self):
        policy = self.policy()
        self.assertEqual(
            [
                rel000.WEB_TRANSITIVE_REMEDIATION_ID,
                rel000.MINIMATCH_KNOWN_ADVISORY_ID,
                rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ID,
                rel000.DOTNET_WEB_REMEDIATION_ID,
            ],
            [item["id"] for item in policy["active_remediations"]],
        )
        authorization = self.authorization()
        self.assertEqual(rel000.dotnet_web_authorization(), authorization)
        self.assertEqual(rel000.minimatch_escape_authorization(), self.acceptance())
        self.assertEqual("fix/security-2026-17-nuget-web", authorization["authorized_source_branch"])
        self.assertEqual("49af7486056e264a00ee4692b2cc0da9e5aac3d8", authorization["authorized_base_sha"])
        tracked = authorization["issue_advisories"][str(authorization["tracked_issue"])]
        self.assertEqual(15, len(tracked))
        self.assertNotIn(self.ESCAPE, tracked)
        self.assertNotIn(self.GLOBPARTS, tracked)
        self.assertEqual([*tracked, self.ESCAPE, self.GLOBPARTS], authorization["expected_base_advisories"])
        # The base totals are exactly the real base audit; the branch keeps the two accepted.
        self.assertEqual(self.base_audit()["totals"], authorization["expected_base_totals"])
        self.assertEqual(self.branch_audit()["totals"], authorization["expected_branch_totals"])
        self.assertEqual(
            {item["advisory_id"].upper(): item["package"] for item in self.base_advisories()},
            {key.upper(): value for key, value in authorization["expected_base_packages"].items()},
        )
        self.assertEqual(
            {item["advisory_id"].upper(): item["severity"] for item in self.base_advisories()},
            {key.upper(): value for key, value in authorization["expected_base_severities"].items()},
        )
        # Main-direct: no normative file, and no file outside the REL-000 plumbing.
        self.assertFalse(
            any(path.startswith("docs/normative/") for path in authorization["allowed_non_dependency_files"])
        )

    def test_table_is_exactly_the_owner_decisions(self):
        authorization = self.authorization()
        self.assertEqual(
            {"YamlDotNet": {"from": "18.1.0", "to": "18.1.2"}},
            authorization["expected_central_version_changes"],
        )
        self.assertEqual(
            [{"id": "Microsoft.Bcl.Cryptography", "version": "10.0.16", "before": "Microsoft.EntityFrameworkCore"}],
            authorization["expected_central_version_additions"],
        )
        self.assertIs(False, authorization["central_package_transitive_pinning_required"])
        self.assertEqual(
            {
                "next": {"from": "16.4.1", "to": "16.4.5"},
                "eslint-config-next": {"from": "16.4.1", "to": "16.4.5"},
            },
            authorization["expected_direct_version_changes"],
        )
        self.assertEqual(
            {"next@16.4.1>sharp": {"selector": "next@16.4.5>sharp", "from": "0.35.5", "to": "0.35.5"}},
            authorization["expected_override_changes"],
        )
        self.assertEqual(
            [
                ("vite@>=8.0.0 <8.1.7", "8.1.7"),
                ("cross-spawn@>=7.0.0 <7.1.1", "7.1.1"),
                ("ws@>=7.0.0 <7.5.14", "7.5.14"),
                ("semver@>=6.0.0 <6.3.2", "6.3.2"),
                ("semver@>=7.0.0 <7.8.6", "7.8.6"),
            ],
            [(item["selector"], item["to"]) for item in authorization["expected_override_additions"]],
        )
        moves = authorization["expected_lock_version_replacements"]
        self.assertEqual(32, len(moves))
        self.assertEqual({"from": ["6.3.1", "7.8.5"], "to": ["6.3.2", "7.8.6"]}, moves["semver"])
        self.assertEqual({"from": ["1.1.5"], "to": ["1.1.8"]}, moves["rolldown"])
        self.assertEqual(16, sum(package.startswith(("rolldown", "@rolldown/")) for package in moves))
        self.assertEqual(
            {f"{package}@{version}" for package, move in moves.items() for version in move["to"]},
            set(authorization["expected_lock_integrities"]),
        )
        # Every target is a release, never a prerelease.
        for package, move in moves.items():
            for version in move["to"]:
                with self.subTest(package=package, version=version):
                    self.assertIsNotNone(rel000._semver_tuple(version))

    def test_mode_requires_the_exact_branch_id_and_base(self):
        policy = self.policy()
        branch = self.authorization()["authorized_source_branch"]
        self.assertEqual(
            rel000.SECURITY_REMEDIATION,
            rel000.resolve_rel000_mode(policy, branch, rel000.DOTNET_WEB_REMEDIATION_ID),
        )
        self.assert_reason("REMEDIATION_ID_REQUIRED", lambda: rel000.resolve_rel000_mode(policy, branch))
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(policy, "feature/other", rel000.DOTNET_WEB_REMEDIATION_ID),
        )
        self.assert_reason(
            "SECURITY_REMEDIATION_BASE_MISMATCH",
            lambda: rel000.validate_mode_authorization(
                rel000.SECURITY_REMEDIATION,
                policy,
                branch,
                "0" * 40,
                rel000.DOTNET_WEB_REMEDIATION_ID,
            ),
        )

    def test_exact_generated_tree_is_accepted(self):
        root, base = self.dependency_repo()
        result = self.validate(root, base)
        self.assertEqual("AUTHORIZED_SECURITY_REMEDIATION", result["dependency_diff_against_base"])
        self.assertEqual(rel000.DOTNET_WEB_REMEDIATION_ID, result["remediation_id"])
        self.assertEqual(sorted(rel000.DOTNET_WEB_DEPENDENCY_FILES), result["changed_dependency_files"])
        self.assertEqual(rel000.DOTNET_WEB_NUGET_LOCK_FILES, result["nuget_lockfiles_regenerated"])
        self.assertEqual(rel000.DOTNET_WEB_NUGET_LOCKFILE_SHA256, result["nuget_lockfile_sha256"])
        self.assertEqual(
            {"Microsoft.Bcl.Cryptography": "10.0.16", "YamlDotNet": "18.1.2"}, result["nuget_versions"]
        )
        self.assertTrue(result["central_package_transitive_pinning"])
        self.assertEqual(rel000.DOTNET_WEB_LOCKFILE_SHA256, result["lockfile_sha256"])
        self.assertEqual(475, result["lock_package_count"])
        self.assertEqual("next@16.4.5>sharp", result["sharp_override_selector"])
        self.assertEqual(
            {
                "next": ["16.4.5"],
                "vite": ["8.1.7"],
                "cross-spawn": ["7.1.1"],
                "ws": ["7.5.14"],
                "semver": ["6.3.2", "7.8.6"],
            },
            result["web_versions"],
        )

    def test_file_and_dependency_scope_are_exact(self):
        root, base = self.dependency_repo()
        (root / "src/Unrelated.cs").parent.mkdir(parents=True, exist_ok=True)
        (root / "src/Unrelated.cs").write_text("class Unrelated {}\n", encoding="utf-8")
        self.assert_reason("SECURITY_REMEDIATION_FILE_SCOPE_INVALID", lambda: self.validate(root, base))
        for relative in (self.CONTRACT_LOCK, "apps/web/pnpm-workspace.yaml"):
            with self.subTest(missing=relative):
                root, base = self.dependency_repo()
                (root / relative).write_bytes(self.base_file(relative))
                self.assert_reason(
                    "SECURITY_REMEDIATION_DEPENDENCY_SCOPE_INVALID", lambda: self.validate(root, base)
                )
        # Another lockfile, even the Worker one that --force-evaluate rewrote (it drops the same
        # stale Project edge), is outside the table.
        root, _ = self.dependency_repo()
        relative = "src/Paqueteria.Worker/packages.lock.json"
        worker = root / relative
        worker.parent.mkdir(parents=True, exist_ok=True)
        worker.write_bytes(self.base_file(relative))
        subprocess.run(["git", "add", relative], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "worker base"], cwd=root, check=True)
        base = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        regenerated = json.loads(worker.read_text(encoding="utf-8"))
        del regenerated["dependencies"]["net10.0"]["notifications.infrastructure"]["dependencies"][
            "Locations.Application"
        ]
        worker.write_text(json.dumps(regenerated, indent=2) + "\n", encoding="utf-8")
        failure = self.assert_reason(
            "SECURITY_REMEDIATION_FILE_SCOPE_INVALID", lambda: self.validate(root, base)
        )
        self.assertEqual([relative], failure.details["files"])

    def test_nuget_half_fails_closed_outside_the_table(self):
        props = rel000.CENTRAL_PACKAGES_PATH
        for name, (relative, old, new, reason) in {
            "other Bcl pin": (
                props,
                'Include="Microsoft.Bcl.Cryptography" Version="10.0.16"',
                'Include="Microsoft.Bcl.Cryptography" Version="10.0.17"',
                "NUGET_CENTRAL_VERSION_CHANGE_INVALID",
            ),
            "other YamlDotNet": (
                props,
                'Include="YamlDotNet" Version="18.1.2"',
                'Include="YamlDotNet" Version="18.1.1"',
                "NUGET_CENTRAL_VERSION_CHANGE_INVALID",
            ),
            "other package": (
                props,
                'Include="xunit" Version="2.9.3"',
                'Include="xunit" Version="2.9.4"',
                "NUGET_CENTRAL_VERSION_CHANGE_INVALID",
            ),
            "other node": (
                self.UNIT_LOCK,
                '"resolved": "18.8.1"',
                '"resolved": "18.8.2"',
                "NUGET_LOCK_GRAPH_INVALID",
            ),
            "other Bcl hash": (
                self.CONTRACT_LOCK,
                '"resolved": "18.1.2"',
                '"resolved": "18.1.3"',
                "NUGET_LOCK_GRAPH_INVALID",
            ),
        }.items():
            with self.subTest(name=name):
                root, base = self.dependency_repo()
                path = root / relative
                text = path.read_text(encoding="utf-8")
                self.assertIn(old, text)
                path.write_text(text.replace(old, new, 1), encoding="utf-8")
                self.assert_reason(reason, lambda: self.validate(root, base))
        # The same graph with other bytes is not the generated file.
        root, base = self.dependency_repo()
        path = root / self.CONTRACT_LOCK
        path.write_text(path.read_text(encoding="utf-8").replace("\n", "\r\n"), encoding="utf-8")
        self.assert_reason("LOCKFILE_GENERATED_GRAPH_INVALID", lambda: self.validate(root, base))

    def test_stale_project_edge_is_declared_exactly(self):
        base_lock = json.loads(self.base_file(self.UNIT_LOCK))
        target_lock = json.loads(self.target_file(self.UNIT_LOCK))
        self.assertIn(
            "Locations.Application",
            base_lock["dependencies"]["net10.0"]["notifications.infrastructure"]["dependencies"],
        )
        expected = rel000.nuget_remediation_project_edges_dropped(
            self.UNIT_LOCK,
            rel000.nuget_remediation_expected_lock(
                self.UNIT_LOCK, base_lock, rel000.DOTNET_WEB_NUGET_PACKAGE_MOVES
            ),
            rel000.DOTNET_WEB_NUGET_PROJECT_EDGE_REMOVALS,
        )
        self.assertEqual(target_lock, expected)
        # Without the declaration the regenerated file is not the base plus the moves.
        self.assertNotEqual(
            target_lock,
            rel000.nuget_remediation_expected_lock(
                self.UNIT_LOCK, base_lock, rel000.DOTNET_WEB_NUGET_PACKAGE_MOVES
            ),
        )
        # A base without the stale edge fails closed instead of silently passing.
        self.assert_reason(
            "BASE_LOCK_GRAPH_UNEXPECTED",
            lambda: rel000.nuget_remediation_project_edges_dropped(
                self.UNIT_LOCK, copy.deepcopy(target_lock), rel000.DOTNET_WEB_NUGET_PROJECT_EDGE_REMOVALS
            ),
        )
        # Only this authorization may declare it, and only exactly.
        for name, mutate in {
            "other edge": lambda value: self.active_item(value, rel000.DOTNET_WEB_REMEDIATION_ID)[
                "expected_nuget_project_edge_removals"
            ][self.UNIT_LOCK]["notifications.infrastructure"].append("Orders.Application"),
            "other authorization": lambda value: next(
                item
                for item in value["historical_remediations"]
                if item["id"] == rel000.OPENAPI_YAMLREADER_REMEDIATION_ID
            ).update(expected_nuget_project_edge_removals=copy.deepcopy(rel000.DOTNET_WEB_NUGET_PROJECT_EDGE_REMOVALS)),
        }.items():
            with self.subTest(name=name):
                path = self.policy_with(mutate)
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                )
        # The regenerated tree that kept the stale edge is not the authorized graph either.
        root, base = self.dependency_repo()
        path = root / self.UNIT_LOCK
        kept = json.loads(path.read_text(encoding="utf-8"))
        kept["dependencies"]["net10.0"]["notifications.infrastructure"]["dependencies"][
            "Locations.Application"
        ] = "[1.0.0, )"
        path.write_text(json.dumps(kept, indent=2) + "\n", encoding="utf-8")
        self.assert_reason("NUGET_LOCK_GRAPH_INVALID", lambda: self.validate(root, base))

    def test_web_half_fails_closed_outside_the_table(self):
        manifest, lock, workspace = self.WEB_FILES
        for name, (relative, old, new, reason) in {
            "other manifest pin": (
                manifest,
                '"react": "19.2.7"',
                '"react": "19.2.8"',
                "UNAUTHORIZED_DEPENDENCY_MANIFEST_CHANGE",
            ),
            "other next": (
                manifest,
                '"next": "16.4.5"',
                '"next": "16.4.6"',
                "SECURITY_REMEDIATION_VERSION_INVALID",
            ),
            "missing override": (
                workspace,
                '  "ws@>=7.0.0 <7.5.14": 7.5.14\n',
                "",
                "SECURITY_REMEDIATION_OVERRIDE_INVALID",
            ),
            "other override target": (
                workspace,
                '"vite@>=8.0.0 <8.1.7": 8.1.7',
                '"vite@>=8.0.0 <8.1.7": 8.1.8',
                "SECURITY_REMEDIATION_OVERRIDE_INVALID",
            ),
            "Sharp edge not re-anchored": (
                workspace,
                '"next@16.4.5>sharp": 0.35.5',
                '"next@16.4.1>sharp": 0.35.5',
                "SECURITY_REMEDIATION_OVERRIDE_INVALID",
            ),
            "other lock line": (
                lock,
                "  convert-source-map@2.0.0:\n",
                "  convert-source-map@2.0.1:\n",
                "LOCKFILE_GRAPH_SCOPE_INVALID",
            ),
            "undeclared metadata": (
                lock,
                "      vite: 8.1.7\n    peerDependenciesMeta:\n      msw:",
                "      vite: ^8.0.0\n    peerDependenciesMeta:\n      msw:",
                "LOCKFILE_GRAPH_SCOPE_INVALID",
            ),
            "other moved integrity": (
                lock,
                "rolldown@1.1.8:\n    resolution: {integrity: sha512-Y",
                "rolldown@1.1.8:\n    resolution: {integrity: sha512-Z",
                "LOCKFILE_GENERATED_GRAPH_INVALID",
            ),
        }.items():
            with self.subTest(name=name):
                root, base = self.dependency_repo()
                self.rewrite(root / relative, old, new)
                self.assert_reason(reason, lambda: self.validate(root, base))
        # The same lines with other bytes are not the generated lockfile, and an extra line is
        # outside the graph.
        root, base = self.dependency_repo()
        (root / lock).write_bytes(self.target_file(lock).replace(b"\n", b"\r\n"))
        self.assert_reason("LOCKFILE_GENERATED_GRAPH_INVALID", lambda: self.validate(root, base))
        root, base = self.dependency_repo()
        (root / lock).write_bytes(self.target_file(lock) + b"\n")
        self.assert_reason("LOCKFILE_GRAPH_SCOPE_INVALID", lambda: self.validate(root, base))
        # Same lines and integrities, other bytes (no final newline): only the pinned hash sees it.
        root, base = self.dependency_repo()
        (root / lock).write_bytes(self.target_file(lock).rstrip(b"\n"))
        failure = self.assert_reason(
            "LOCKFILE_GENERATED_GRAPH_INVALID", lambda: self.validate(root, base)
        )
        self.assertEqual(rel000.DOTNET_WEB_LOCKFILE_SHA256, failure.details["expected"])

    def test_prerelease_targets_are_rejected(self):
        root, base = self.dependency_repo()
        for name, mutate in {
            "web": lambda item: item["expected_lock_version_replacements"]["ws"].update(to=["7.5.14-rc.1"]),
            "nuget": lambda item: item["expected_nuget_package_moves"]["YamlDotNet"].update(
                to_version="18.1.2-beta"
            ),
        }.items():
            with self.subTest(name=name):
                authorization = self.authorization()
                mutate(authorization)
                self.assert_reason(
                    "PRERELEASE_DEPENDENCY_REJECTED", lambda: self.validate(root, base, authorization)
                )

    def test_direct_scope_names_exactly_the_moved_pins(self):
        root, base = self.dependency_repo()
        authorization = self.authorization()
        authorization["allowed_direct_packages"] = ["next", "eslint-config-next"]
        self.assert_reason(
            "SECURITY_REMEDIATION_DIRECT_SCOPE_INVALID",
            lambda: self.validate(root, base, authorization),
        )

    def test_every_moved_package_needs_its_declared_integrity(self):
        root, base = self.dependency_repo()
        authorization = self.authorization()
        authorization["expected_lock_integrities"].pop("semver@7.8.6")
        self.assert_reason(
            "LOCKFILE_GENERATED_GRAPH_INVALID", lambda: self.validate(root, base, authorization)
        )
        authorization = self.authorization()
        authorization["expected_lock_integrities"]["ws@7.5.14"] = "sha512-other"
        self.assert_reason(
            "LOCKFILE_GENERATED_GRAPH_INVALID", lambda: self.validate(root, base, authorization)
        )

    def test_policy_fields_are_exact(self):
        for name, mutate in {
            "other base": lambda item: item.update(authorized_base_sha="0" * 40),
            "extra advisory": lambda item: item["expected_base_advisories"].append("GHSA-xxxx-xxxx-xxxx"),
            "other totals": lambda item: item["expected_base_totals"].update(total=18, low=1),
            "branch zero": lambda item: item.update(
                expected_branch_totals={"total": 0, "critical": 0, "high": 0, "moderate": 0, "low": 0}
            ),
            "other lock hash": lambda item: item.update(expected_lockfile_sha256="0" * 64),
            "other NuGet hash": lambda item: item["expected_nuget_lockfile_sha256"].update(
                {self.UNIT_LOCK: "0" * 64}
            ),
            "other binding": lambda item: item["known_advisory_base_bindings"][0].update(
                expected_lockfile_sha256="0" * 64
            ),
            "other metadata": lambda item: item["expected_lock_metadata_changes"].pop(),
            "normative file": lambda item: item["allowed_non_dependency_files"].append(
                "docs/normative/v0.6/decision-log.md"
            ),
            "no smoke": lambda item: item.update(require_sharp_runtime_smoke=False),
        }.items():
            with self.subTest(name=name):
                path = self.policy_with(
                    lambda value, mutate=mutate: mutate(
                        self.active_item(value, rel000.DOTNET_WEB_REMEDIATION_ID)
                    )
                )
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                )
        # Two base bindings belong to this authorization alone.
        path = self.policy_with(
            lambda value: next(
                item
                for item in value["historical_remediations"]
                if item["id"] == rel000.ZOD_REMEDIATION_ID
            ).update(known_advisory_base_bindings=copy.deepcopy(rel000.DOTNET_WEB_KNOWN_ADVISORY_BASE_BINDINGS))
        )
        self.assert_reason("REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path))

    def test_remediation_audits_resolve_both_acceptances_and_pass(self):
        result = self.remediation_security()
        self.assertEqual("REMEDIATED_PENDING_MERGE", result["dependency_security_status"])
        self.assertEqual(
            [rel000.MINIMATCH_KNOWN_ADVISORY_ID, rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ID],
            [item["remediation_id"] for item in result["accepted_known_advisories"]],
        )
        self.assertEqual(
            {rel000.DOTNET_WEB_LOCKFILE_SHA256},
            {item["lockfile_sha256"] for item in result["accepted_known_advisories"]},
        )
        self.assertEqual(
            sorted([self.ESCAPE.lower(), self.GLOBPARTS.lower()]),
            sorted(value.lower() for value in result["remaining_advisory_ids"]),
        )

    def test_remediation_audits_fail_closed(self):
        base_audit = self.base_audit()
        # A base that changed (one advisory fewer) no longer matches the authorization.
        fewer = self.audit(base_audit["advisories"][1:])
        self.assert_reason("BASE_AUDIT_UNEXPECTED", lambda: self.remediation_security(base_audit=fewer))
        # A branch that still carries the critical vite advisory is rejected outright.
        vite = [item for item in base_audit["advisories"] if item["package"] == "vite"]
        branch = self.audit([*self.branch_audit()["advisories"], *vite])
        self.assert_reason("AUDIT_CRITICAL_PRESENT", lambda: self.remediation_security(branch_audit=branch))
        # The tracking Issue lists exactly the fifteen remediated advisories.
        tracked = [*self.authorization()["issue_advisories"][str(rel000.DOTNET_WEB_ISSUE)], self.ESCAPE]
        self.assert_reason(
            "ADDITIONAL_SECURITY_TRACKING_INVALID",
            lambda: self.remediation_security(tracking=self.tracking(tracked=tracked)),
        )
        # Each acceptance's Issue must be consulted, open and exact.
        self.assert_reason(
            "KNOWN_ADVISORY_TRACKING_INVALID",
            lambda: self.remediation_security(tracking=self.tracking(known_issues=self.known_issues()[:1])),
        )
        closed = self.known_issues()
        closed[1]["state"] = "CLOSED"
        self.assert_reason(
            "KNOWN_ADVISORY_ISSUE_STATE_INVALID",
            lambda: self.remediation_security(tracking=self.tracking(known_issues=closed)),
        )

    def test_base_bindings_read_only_the_previous_lockfile(self):
        root, base = self.lock_repo(
            lockfile_before_sec_2026_17(), self.target_file("apps/web/pnpm-lock.yaml")
        )
        policy = self.policy()
        tracking = self.tracking()
        # Without this remediation's bindings, the base still carries the previous graph.
        self.assert_reason(
            "KNOWN_ADVISORY_LOCK_GRAPH_CHANGED",
            lambda: rel000.resolve_accepted_known_advisories(
                root, base, policy, tracking, self.base_audit(), self.branch_audit()
            ),
        )
        # A binding for an advisory the acceptance does not track fails closed.
        authorization = self.authorization()
        authorization["known_advisory_base_bindings"][1]["advisory_id"] = self.GLOBPARTS
        self.assert_reason(
            "KNOWN_ADVISORY_LOCK_GRAPH_CHANGED",
            lambda: rel000.resolve_accepted_known_advisories(
                root, base, policy, tracking, self.base_audit(), self.branch_audit(), authorization
            ),
        )
        # A binding must name the same kind of graph as its acceptance (parents, not a path).
        authorization = self.authorization()
        binding = authorization["known_advisory_base_bindings"][0]
        binding["lock_path"] = ["@typescript-eslint/typescript-estree@8.64.0", "minimatch@10.2.5"]
        del binding["lock_parents"]
        self.assert_reason(
            "KNOWN_ADVISORY_LOCK_GRAPH_CHANGED",
            lambda: rel000.resolve_accepted_known_advisories(
                root, base, policy, tracking, self.base_audit(), self.branch_audit(), authorization
            ),
        )
        # Two bindings for the same acceptance are ambiguous.
        authorization = self.authorization()
        authorization["known_advisory_base_bindings"].append(
            copy.deepcopy(authorization["known_advisory_base_bindings"][0])
        )
        self.assert_reason(
            "KNOWN_ADVISORY_LOCK_GRAPH_CHANGED",
            lambda: rel000.resolve_accepted_known_advisories(
                root, base, policy, tracking, self.base_audit(), self.branch_audit(), authorization
            ),
        )

    def test_acceptance_is_exact_and_outlives_the_remediation(self):
        acceptance = self.acceptance()
        accepted = acceptance["accepted_known_advisory"]
        self.assertEqual(rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY, accepted)
        self.assertEqual(rel000.MINIMATCH_KNOWN_ADVISORY_AUTHORIZATION_FIELDS, set(acceptance))
        # Each field the audit reports is exactly what the real audit carries.
        reported = next(item for item in self.base_advisories() if item["advisory_id"] == self.ESCAPE)
        for field in rel000.KNOWN_ADVISORY_AUDIT_FIELDS:
            with self.subTest(field=field):
                self.assertEqual(reported[field], accepted[field])
        self.assertEqual({"10.2.5": ["@typescript-eslint/typescript-estree@8.64.0"]}, accepted["lock_parents"])
        self.assertEqual(rel000.DOTNET_WEB_LOCKFILE_SHA256, accepted["expected_lockfile_sha256"])
        self.assertIn(f"Issue #{rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ISSUE}", accepted["exit_condition"])
        # It validates on the generated lockfile: development only, its parent, its 11 paths.
        self.assertEqual(
            rel000.DOTNET_WEB_LOCKFILE_SHA256,
            rel000.validate_known_advisory_lock_graph(
                self.target_file("apps/web/pnpm-lock.yaml"), accepted, "branch"
            ),
        )
        for name, mutate in {
            "other count": lambda item: item["accepted_known_advisory"].update(dependency_path_count=12),
            "other range": lambda item: item["accepted_known_advisory"].update(affected_range="<11.0.8"),
            "other issue": lambda item: item.update(tracked_issue=324),
        }.items():
            with self.subTest(name=name):
                path = self.policy_with(
                    lambda value, mutate=mutate: mutate(
                        self.active_item(value, rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ID)
                    )
                )
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                )
        # Once SEC-2026-17 is retired the acceptance is still active, and an unrelated PR passes
        # normal mode on the generated lockfile with both minimatch advisories accepted.
        def retire(value):
            entry = self.active_item(value, rel000.DOTNET_WEB_REMEDIATION_ID)
            value["active_remediations"].remove(entry)
            entry.update(status="MERGED", tracked_pull_request=1, validated_target_sha="0" * 40)
            value["historical_remediations"].append(entry)

        policy = rel000.load_remediation_policy(self.policy_with(retire))
        self.assert_reason(
            "REMEDIATION_ID_NOT_ACTIVE",
            lambda: rel000.resolve_rel000_mode(
                policy, "fix/security-2026-17-nuget-web", rel000.DOTNET_WEB_REMEDIATION_ID
            ),
        )
        lock = self.target_file("apps/web/pnpm-lock.yaml")
        root, base = self.lock_repo(lock, lock)
        web = self.entry(rel000.WEB_TRANSITIVE_REMEDIATION_ID)
        tracking = {
            "number": 38,
            "state": "CLOSED",
            "title": web["tracked_issue_title"],
            "url": "https://github.com/example/issues/38",
            "tracked_advisory_ids": web["issue_advisories"]["38"],
            "related_issue": {
                "number": 40,
                "state": "CLOSED",
                "title": web["related_tracked_issue_title"],
                "url": "https://github.com/example/issues/40",
                "tracked_advisory_ids": web["issue_advisories"]["40"],
            },
            "known_advisory_issues": self.known_issues(),
        }
        audit = self.branch_audit()
        accepted = rel000.resolve_accepted_known_advisories(root, base, policy, tracking, audit, audit)
        self.assertEqual(
            [rel000.MINIMATCH_KNOWN_ADVISORY_ID, rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ID],
            [item["remediation_id"] for item in accepted],
        )
        clean = {"dependency_diff_against_base": "CLEAN", "vulnerable_lock_versions": []}
        result = rel000.validate_issue_and_audit(
            self.issue5(), tracking, audit, audit, clean, rel000.NORMAL_RELEASE_EVIDENCE, None, accepted
        )
        self.assertEqual("PASSED", result["dependency_security_status"])
        # Without the new acceptance the escape advisory is untracked.
        failure = self.assert_reason(
            "UNTRACKED_DEPENDENCY_ADVISORY",
            lambda: rel000.validate_issue_and_audit(
                self.issue5(),
                tracking,
                audit,
                audit,
                clean,
                rel000.NORMAL_RELEASE_EVIDENCE,
                None,
                accepted[:1],
            ),
        )
        self.assertEqual([self.ESCAPE.lower()], failure.details["advisories"])

    def test_retired_acceptance_keeps_exactly_its_accepted_advisory(self):
        def retire(mutate):
            def apply(value):
                entry = self.active_item(value, rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ID)
                value["active_remediations"].remove(entry)
                entry.update(status="MERGED", tracked_pull_request=1)
                mutate(entry)
                value["historical_remediations"].append(entry)

            return self.policy_with(apply)

        rel000.load_remediation_policy(retire(lambda entry: None))
        path = retire(lambda entry: entry["accepted_known_advisory"].update(dependency_path_count=12))
        self.assert_reason("REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path))
        # And no other authorization may declare it.
        path = self.policy_with(
            lambda value: next(
                item
                for item in value["historical_remediations"]
                if item["id"] == rel000.ZOD_REMEDIATION_ID
            ).update(accepted_known_advisory=copy.deepcopy(rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY))
        )
        self.assert_reason("REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path))

    def test_acceptance_tracking_run_changes_no_dependency_file(self):
        lock = self.target_file("apps/web/pnpm-lock.yaml")
        root, base = self.lock_repo(lock, lock)
        result = rel000.validate_dependency_diff(
            root, base, rel000.SECURITY_REMEDIATION, self.acceptance()
        )
        self.assertEqual("AUTHORIZED_SECURITY_REMEDIATION", result["dependency_diff_against_base"])
        self.assertEqual([], result["changed_dependency_files"])
        root, base = self.lock_repo(lockfile_before_sec_2026_17(), lock)
        self.assert_reason(
            "SECURITY_REMEDIATION_DEPENDENCY_SCOPE_INVALID",
            lambda: rel000.validate_dependency_diff(
                root, base, rel000.SECURITY_REMEDIATION, self.acceptance()
            ),
        )

    def test_sec_2026_16_acceptance_is_rebound_and_its_base_variant_only_loads_as_base(self):
        sec16 = self.entry(rel000.MINIMATCH_KNOWN_ADVISORY_ID)["accepted_known_advisory"]
        self.assertEqual(rel000.MINIMATCH_KNOWN_ADVISORY, sec16)
        self.assertEqual(rel000.DOTNET_WEB_LOCKFILE_SHA256, sec16["expected_lockfile_sha256"])
        before = rel000.MINIMATCH_KNOWN_ADVISORY_BEFORE_SEC_2026_17
        self.assertTrue(rel000._minimatch_accepted_known_advisory_is_exact(sec16, base_policy=False))
        self.assertFalse(rel000._minimatch_accepted_known_advisory_is_exact(before, base_policy=False))
        self.assertTrue(rel000._minimatch_accepted_known_advisory_is_exact(before, base_policy=True))
        # The authorized base's own policy (before SEC-2026-17) still loads as a tested base.
        base_policy = json.loads(self.base_file(rel000.REMEDIATION_POLICY_PATH))
        rel000.validate_remediation_policy(base_policy, base_policy=True)
        self.assertEqual(
            before,
            self.active_item(base_policy, rel000.MINIMATCH_KNOWN_ADVISORY_ID)["accepted_known_advisory"],
        )
        # The previous acceptance validates on the previous lockfile, the current on the current.
        rel000.validate_known_advisory_lock_graph(lockfile_before_sec_2026_17(), before, "base")
        rel000.validate_known_advisory_lock_graph(
            self.target_file("apps/web/pnpm-lock.yaml"), sec16, "branch"
        )

    def test_permanent_graph_admits_exactly_this_remediation(self):
        policy = self.policy()
        graphs = rel000.security_remediation_nuget_graphs(policy)
        self.assertEqual(rel000.DOTNET_WEB_REMEDIATION_ID, graphs[-1]["id"])
        authorization = self.authorization()
        moves = authorization["expected_nuget_package_moves"]
        # Undoing the exact moves restores every authorized base package graph and the manifest;
        # the stale Project edge is not a package node, which the freeze ignores.
        for relative in rel000.DOTNET_WEB_NUGET_LOCK_FILES:
            with self.subTest(lock=relative):
                reverted = rel000.nuget_remediation_reverted_lock(
                    relative, json.loads(self.target_file(relative)), moves
                )
                base = json.loads(self.base_file(relative))
                self.assertEqual(rel000._nuget_package_nodes(base), rel000._nuget_package_nodes(reverted))
                if relative != self.UNIT_LOCK:
                    self.assertEqual(base, reverted)
        self.assertEqual(
            self.base_file(rel000.CENTRAL_PACKAGES_PATH).decode("utf-8"),
            rel000.nuget_remediation_reverted_props(
                self.target_file(rel000.CENTRAL_PACKAGES_PATH).decode("utf-8"), authorization
            ),
        )

    def test_sharp_smoke_is_required_on_0_35_5(self):
        smoke = {
            "result": "SHARP_RUNTIME_SMOKE_PASSED",
            "sharp_version": "0.35.5",
            "dependency_parent": "next",
            "node_version": "24.13.0",
            "platform": "linux",
            "architecture": "x64",
            "output_format": "png",
            "output_bytes": 95,
        }
        self.assertEqual(
            "PASSED",
            rel000.validate_sharp_runtime_smoke(smoke, rel000.SECURITY_REMEDIATION, self.authorization())[
                "status"
            ],
        )
        self.assert_reason(
            "SHARP_RUNTIME_SMOKE_VERSION_INVALID",
            lambda: rel000.validate_sharp_runtime_smoke(
                dict(smoke, sharp_version="0.35.4"), rel000.SECURITY_REMEDIATION, self.authorization()
            ),
        )

    def test_fixture_and_both_workflows_bind_issue_branch_and_remediation(self):
        # The retirement removed the remediation's binding from the checkout; the tree PR #372
        # validated (validated_target_sha) carried it in the fixture and in both workflows.
        fixture = json.loads(self.target_file("tests/fixtures/rel-000/security-tracking.json"))
        self.assertEqual(
            rel000.DOTNET_WEB_ISSUE, fixture["remediation_issues"][rel000.DOTNET_WEB_REMEDIATION_ID]
        )
        self.assertEqual(
            {
                rel000.MINIMATCH_KNOWN_ADVISORY_ID: rel000.MINIMATCH_KNOWN_ADVISORY_ISSUE,
                rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ID: rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ISSUE,
            },
            fixture["known_advisory_issues"],
        )
        lines = []
        for name in ("ci.yml", "pr-validation.yml"):
            workflow = self.target_file(f".github/workflows/{name}").decode("utf-8")
            line = [item for item in workflow.splitlines() if "REL000_REMEDIATION_ID:" in item]
            with self.subTest(workflow=name):
                self.assertEqual(1, len(line))
                self.assertIn(
                    "github.head_ref == 'fix/security-2026-17-nuget-web' && 'SEC-2026-17-NUGET-WEB'",
                    line[0],
                )
                # The acceptance is never run on its own branch.
                self.assertNotIn(rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_BRANCH, workflow)
            lines.append(line[0])
        self.assertEqual(lines[0], lines[1])
        # The retirement put both workflow lines back to their 49af748 form (main d933451d, the
        # base of SEC-2026-18, carries them). The checkout maps neither branch; since SEC-2026-18
        # retired the acceptance, its Issue is no longer among the known advisories either.
        for name in ("ci.yml", "pr-validation.yml"):
            with self.subTest(workflow=name, retired=True):
                self.assertEqual(
                    *(
                        [
                            line
                            for line in subprocess.check_output(
                                ["git", "show", f"{commit}:.github/workflows/{name}"],
                                cwd=REPOSITORY_ROOT,
                                text=True,
                            ).splitlines()
                            if "REL000_REMEDIATION_ID:" in line
                        ]
                        for commit in (rel000.DOTNET_WEB_BASE_SHA, rel000.MINIMATCH_FIX_BASE_SHA)
                    )
                )
        fixture = json.loads(
            (REPOSITORY_ROOT / "tests/fixtures/rel-000/security-tracking.json").read_text(
                encoding="utf-8"
            )
        )
        self.assertEqual(CHECKOUT_REMEDIATION_ISSUES, fixture["remediation_issues"])
        self.assertEqual(CHECKOUT_KNOWN_ADVISORY_ISSUES, fixture["known_advisory_issues"])
        for name in ("ci.yml", "pr-validation.yml"):
            workflow = (REPOSITORY_ROOT / ".github/workflows" / name).read_text(encoding="utf-8")
            with self.subTest(workflow=name, checkout=True):
                self.assertNotIn("fix/security-2026-17-nuget-web", workflow)
                self.assertNotIn(rel000.DOTNET_WEB_REMEDIATION_ID, workflow)
                self.assertNotIn(rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_BRANCH, workflow)

    def test_merged_authorization_is_historical_and_not_active(self):
        policy = rel000.load_remediation_policy(self.repository_policy_path)
        historical = [item["id"] for item in policy["historical_remediations"]]
        # Retired at the end of the list, right after the retired braces acceptance; only the two
        # minimatch acceptances SEC-2026-18 retired and SEC-2026-18 itself come after it.
        self.assertEqual(
            historical.index(rel000.BRACES_KNOWN_ADVISORY_ID) + 1,
            historical.index(rel000.DOTNET_WEB_REMEDIATION_ID),
        )
        self.assertEqual(
            [
                rel000.DOTNET_WEB_REMEDIATION_ID,
                rel000.MINIMATCH_KNOWN_ADVISORY_ID,
                rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ID,
                rel000.MINIMATCH_FIX_REMEDIATION_ID,
            ],
            historical[-4:],
        )
        retired = policy["historical_remediations"][-4]
        self.assertEqual("MERGED", retired["status"])
        self.assertEqual(372, retired["tracked_pull_request"])
        # The head Foundation CI passed 13/13 on; PR #372 merged it into main as a9c81ec, whose
        # tree is the same.
        self.assertEqual(
            "f98423a19d0a57e5101c19b07ac0ac0187ce72e4", retired["validated_target_sha"]
        )
        self.assertEqual(
            retired["validated_target_sha"],
            subprocess.check_output(
                ["git", "rev-parse", f"{self.MERGE_COMMIT}^2"], cwd=REPOSITORY_ROOT, text=True
            ).strip(),
        )
        self.assertEqual(
            *(
                subprocess.check_output(
                    ["git", "rev-parse", f"{commit}^{{tree}}"], cwd=REPOSITORY_ROOT, text=True
                ).strip()
                for commit in (retired["validated_target_sha"], self.MERGE_COMMIT)
            )
        )
        # Every other field is the active authorization it was, field by field.
        self.assertEqual(
            rel000.dotnet_web_authorization(),
            {
                key: value
                for key, value in retired.items()
                if key not in ("status", "validated_target_sha", "tracked_pull_request")
            },
        )
        # The retirement kept exactly the two minimatch acceptances besides SEC-2026-08;
        # SEC-2026-18 retired them in turn, and was retired itself after #379 merged.
        self.assertEqual(
            [
                rel000.WEB_TRANSITIVE_REMEDIATION_ID,
                rel000.MINIMATCH_KNOWN_ADVISORY_ID,
                rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ID,
            ],
            [
                item["id"]
                for item in json.loads(
                    subprocess.check_output(
                        [
                            "git",
                            "show",
                            f"{rel000.MINIMATCH_FIX_BASE_SHA}:{rel000.REMEDIATION_POLICY_PATH}",
                        ],
                        cwd=REPOSITORY_ROOT,
                        text=True,
                    )
                )["active_remediations"]
            ],
        )
        self.assertEqual(
            [rel000.WEB_TRANSITIVE_REMEDIATION_ID, *SEC_2026_18_ACTIVE_IDS],
            [item["id"] for item in policy["active_remediations"]],
        )
        # The id no longer opens a remediation run, and its branch resolves to normal mode.
        self.assert_reason(
            "REMEDIATION_ID_NOT_ACTIVE",
            lambda: rel000.resolve_rel000_mode(
                policy, rel000.DOTNET_WEB_BRANCH, rel000.DOTNET_WEB_REMEDIATION_ID
            ),
        )
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE, rel000.resolve_rel000_mode(policy, rel000.DOTNET_WEB_BRANCH)
        )
        # A retired copy with another graph, binding, metadata or Project edge does not load.
        for name, mutate in {
            "other NuGet move": lambda item: item["expected_nuget_package_moves"]["YamlDotNet"].update(
                to_version="18.1.3"
            ),
            "other binding": lambda item: item["known_advisory_base_bindings"][1].update(
                expected_lockfile_sha256="0" * 64
            ),
            "other metadata": lambda item: item["expected_lock_metadata_changes"].pop(),
            "other edge": lambda item: item["expected_nuget_project_edge_removals"].clear(),
        }.items():
            with self.subTest(retired=name):
                value = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
                mutate(
                    next(
                        item
                        for item in value["historical_remediations"]
                        if item["id"] == rel000.DOTNET_WEB_REMEDIATION_ID
                    )
                )
                path = self.root / "retired.json"
                path.write_text(json.dumps(value), encoding="utf-8")
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                )

    def test_normal_mode_judges_the_merged_graph(self):
        """After the retirement, the merged tree is the base: unrelated changes are CLEAN."""

        policy = rel000.load_remediation_policy(self.repository_policy_path)
        root, base = self.dependency_repo()
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "merged"], cwd=root, check=True)
        base = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        (root / "README.md").write_text("unrelated\n", encoding="utf-8")
        self.assertEqual(
            "CLEAN",
            rel000.validate_dependency_diff(root, base, rel000.NORMAL_RELEASE_EVIDENCE, None, [])[
                "dependency_diff_against_base"
            ],
        )
        # Moving a remediated package back fails closed, in either ecosystem.
        for relative, old, new, reason in (
            (
                "apps/web/package.json",
                '"next": "16.4.5"',
                '"next": "16.4.1"',
                "DEPENDENCY_FILES_CHANGED",
            ),
            (
                rel000.CENTRAL_PACKAGES_PATH,
                'Include="YamlDotNet" Version="18.1.2"',
                'Include="YamlDotNet" Version="18.1.0"',
                "UNAUTHORIZED_DEPENDENCY_FILE_CHANGED",
            ),
        ):
            with self.subTest(file=relative):
                path = root / relative
                original = path.read_bytes()
                self.rewrite(path, old, new)
                self.assert_reason(
                    reason,
                    lambda: rel000.validate_dependency_diff(
                        root, base, rel000.NORMAL_RELEASE_EVIDENCE, None, []
                    ),
                )
                path.write_bytes(original)
        # Until SEC-2026-18 fixed them, the two minimatch advisories were accepted on the merged
        # graph by the acceptances active then (the policy before SEC-2026-18).
        policy = rel000.load_remediation_policy(policy_before_sec_2026_18(self.root))
        lock = self.target_file("apps/web/pnpm-lock.yaml")
        lock_root, lock_base = self.lock_repo(lock, lock)
        web = self.entry(rel000.WEB_TRANSITIVE_REMEDIATION_ID)
        tracking = {
            "number": 38,
            "state": "CLOSED",
            "title": web["tracked_issue_title"],
            "url": "https://github.com/example/issues/38",
            "tracked_advisory_ids": web["issue_advisories"]["38"],
            "related_issue": {
                "number": 40,
                "state": "CLOSED",
                "title": web["related_tracked_issue_title"],
                "url": "https://github.com/example/issues/40",
                "tracked_advisory_ids": web["issue_advisories"]["40"],
            },
            "known_advisory_issues": self.known_issues(),
        }
        audit = self.branch_audit()
        accepted = rel000.resolve_accepted_known_advisories(
            lock_root, lock_base, policy, tracking, audit, audit
        )
        self.assertEqual(
            [rel000.MINIMATCH_KNOWN_ADVISORY_ID, rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ID],
            [item["remediation_id"] for item in accepted],
        )
        result = rel000.validate_issue_and_audit(
            self.issue5(),
            tracking,
            audit,
            audit,
            {"dependency_diff_against_base": "CLEAN", "vulnerable_lock_versions": []},
            rel000.NORMAL_RELEASE_EVIDENCE,
            None,
            accepted,
        )
        self.assertEqual("PASSED", result["dependency_security_status"])


class MinimatchFixRemediationPolicyTests(unittest.TestCase):
    """SEC-2026-18: fix both minimatch advisories instead of accepting them (T7, T8).

    The owner chose to fix them ("Corregirlos después", T7) and admitted the one new package it
    brings ("Admitir el paquete nuevo", T8). typescript-eslint and its ten @typescript-eslint/*
    packages move 8.64.0 -> 8.77.0 within eslint-config-next 16.4.5's ^8.56.0, so minimatch
    10.2.5 -> 11.0.21 and @isaacs/nonrecursive-glob-match 1.1.9 joins the lockfile (476
    packages). Only the lockfile changes, used exactly as generated on 2026-12-23; the optional
    peers typescript-estree 8.77.0 declares, the parser peer range of the eslint plugin and the
    engines line of minimatch 11 are declared line by line. Both minimatch acceptances
    (SEC-2026-16 and SEC-2026-17's escape acceptance) retire with it: the base audit carries
    exactly the two advisories and the branch audit none.
    """

    LOCKFILE = "apps/web/pnpm-lock.yaml"
    GLOBPARTS = "GHSA-g3hv-75wg-m249"
    ESCAPE = "GHSA-c859-jr93-m5j4"
    # The real sanitized REL-000 web audit (pnpm 11.15.1, 2026-12-23) of the authorized base
    # d933451d (lockfile 9bac80f4), byte for byte what sanitize-audit produced; the branch
    # audit is empty.
    BASE_ADVISORIES = [
        ("GHSA-c859-jr93-m5j4", ">=7.4.0 <=11.0.7", ">=11.0.8"),
        ("GHSA-g3hv-75wg-m249", ">=7.0.0 <11.0.1", ">=11.0.1"),
    ]

    # The head Foundation CI passed 13/13 on, and its merge commit on main; same tree.
    VALIDATED_TARGET = "7401abf38692850a127fcdd8a1c3ab2e8b6d5c4b"
    MERGE_COMMIT = "c0839ed89458feb196c0ae825a4c9de61e22532d"

    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-minimatch-fix-tests-")
        self.root = Path(self.temp.name)
        self.repository_policy_path = REPOSITORY_ROOT / rel000.REMEDIATION_POLICY_PATH
        current_policy = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
        # PR #379 merged, so the authorization is historical; the regression suite replays it as
        # the active authorization it was while the remediation branch was open: right after
        # SEC-2026-08, without the retirement fields.
        remediation = copy.deepcopy(self.retired())
        for field in RETIREMENT_FIELDS:
            remediation.pop(field, None)
        self.policy_value = copy.deepcopy(current_policy)
        self.policy_value["historical_remediations"] = [
            item
            for item in self.policy_value["historical_remediations"]
            if item["id"] != rel000.MINIMATCH_FIX_REMEDIATION_ID
        ]
        self.policy_value["active_remediations"].append(remediation)
        self.policy_path = self.root / "active-policy.json"
        self.policy_path.write_text(json.dumps(self.policy_value), encoding="utf-8")

    def tearDown(self) -> None:
        self.temp.cleanup()

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def policy(self):
        return rel000.load_remediation_policy(self.policy_path)

    def authorization(self) -> dict[str, Any]:
        return copy.deepcopy(
            next(
                item
                for item in self.policy_value["active_remediations"]
                if item["id"] == rel000.MINIMATCH_FIX_REMEDIATION_ID
            )
        )

    def policy_with(self, mutate) -> Path:
        value = copy.deepcopy(self.policy_value)
        mutate(value)
        path = self.root / "policy.json"
        path.write_text(json.dumps(value), encoding="utf-8")
        return path

    @staticmethod
    def item(value: dict[str, Any], registry: str, identifier: str) -> dict[str, Any]:
        return next(item for item in value[registry] if item["id"] == identifier)

    @staticmethod
    def base_file(relative: str) -> bytes:
        return subprocess.check_output(
            ["git", "show", f"{rel000.MINIMATCH_FIX_BASE_SHA}:{relative}"], cwd=REPOSITORY_ROOT
        )

    @staticmethod
    def retired() -> dict[str, Any]:
        policy = json.loads(
            (REPOSITORY_ROOT / rel000.REMEDIATION_POLICY_PATH).read_text(encoding="utf-8")
        )
        return next(
            item
            for item in policy["historical_remediations"]
            if item["id"] == rel000.MINIMATCH_FIX_REMEDIATION_ID
        )

    def target_file(self, relative: str) -> bytes:
        """The file exactly as it merged (validated_target_sha), not the checkout.

        Later changes may move the checkout past this graph, so the regression suite replays
        the head Foundation CI passed 13/13 on, whose tree is the merge commit's.
        """

        return subprocess.check_output(
            ["git", "show", f"{self.retired()['validated_target_sha']}:{relative}"],
            cwd=REPOSITORY_ROOT,
        )

    def dependency_repo(self):
        """A repository at the authorized base web files, then the remediation's lockfile."""

        root = Path(tempfile.mkdtemp(prefix="repo-", dir=self.root))
        for relative in (rel000.VITE_MANIFEST, rel000.VITE_WORKSPACE, self.LOCKFILE):
            path = root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(self.base_file(relative))
        subprocess.run(["git", "init", "-q"], cwd=root, check=True)
        subprocess.run(
            ["git", "config", "user.email", "rel000@example.invalid"], cwd=root, check=True
        )
        subprocess.run(["git", "config", "user.name", "REL-000 Tests"], cwd=root, check=True)
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "base"], cwd=root, check=True)
        base = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        (root / self.LOCKFILE).write_bytes(self.target_file(self.LOCKFILE))
        return root, base

    def validate(self, root, base, authorization=None):
        return rel000.validate_dependency_diff(
            root, base, rel000.SECURITY_REMEDIATION, authorization or self.authorization()
        )

    @staticmethod
    def rewrite(path: Path, old: str, new: str) -> None:
        text = path.read_text(encoding="utf-8")
        assert text.count(old) == 1, old
        path.write_text(text.replace(old, new), encoding="utf-8")

    @staticmethod
    def audit(advisories):
        values = copy.deepcopy(advisories)
        totals = {
            key: sum(item["severity"] == key for item in values)
            for key in ("critical", "high", "moderate", "low")
        }
        totals["total"] = len(values)
        return {
            "format_version": "paquetenvia-rel000-audit-v1",
            "command_executed": True,
            "command_exit_code": 1 if values else 0,
            "parse_succeeded": True,
            "totals": totals,
            "affected_packages": sorted({item["package"] for item in values}),
            "advisories": values,
        }

    @classmethod
    def base_advisories(cls):
        return [
            {
                "advisory_id": advisory,
                "package": "minimatch",
                "installed_versions": ["10.2.5"],
                "severity": "moderate",
                "affected_range": affected,
                "patched_range": patched,
                "direct_or_transitive": "transitive",
                "dependency_path_count": 11,
                "fix_available": True,
                "fix_compatibility": "requires_compatibility_assessment",
            }
            for advisory, affected, patched in cls.BASE_ADVISORIES
        ]

    def base_audit(self):
        return self.audit(self.base_advisories())

    def branch_audit(self):
        return self.audit([])

    def tracking(self, tracked=None, **changes):
        authorization = self.authorization()
        issue = str(authorization["tracked_issue"])
        tracking = {
            "number": authorization["tracked_issue"],
            "state": "OPEN",
            "title": authorization["tracked_issue_title"],
            "url": f"https://github.com/example/issues/{issue}",
            "tracked_advisory_ids": sorted(
                value.upper()
                for value in (authorization["issue_advisories"][issue] if tracked is None else tracked)
            ),
            # CI always attaches the SEC-2026-08 related Issue; SEC-2026-18 ignores it.
            "related_issue": {
                "number": 40,
                "state": "CLOSED",
                "title": "SEC-2026-08: remediate transitive SSH.NET advisory",
                "url": "https://github.com/example/issues/40",
                "tracked_advisory_ids": ["GHSA-Q939-RPR3-3284"],
            },
            # The fixture binds no known advisory Issue any more.
            "known_advisory_issues": [],
        }
        tracking.update(changes)
        return tracking

    @staticmethod
    def issue5():
        return {
            "number": 5,
            "state": "CLOSED",
            "title": "Sharp historical remediation",
            "url": "https://github.com/example/issues/5",
            "tracked_advisory_ids": [rel000.ISSUE5_ADVISORY],
        }

    def lock_repo(self, base_lock: bytes, branch_lock: bytes):
        root = Path(tempfile.mkdtemp(prefix="lock-repo-", dir=self.root))
        path = root / self.LOCKFILE
        path.parent.mkdir(parents=True)
        path.write_bytes(base_lock)
        subprocess.run(["git", "init", "-q"], cwd=root, check=True)
        subprocess.run(
            ["git", "config", "user.email", "rel000@example.invalid"], cwd=root, check=True
        )
        subprocess.run(["git", "config", "user.name", "REL-000 Tests"], cwd=root, check=True)
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "base"], cwd=root, check=True)
        base = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        path.write_bytes(branch_lock)
        return root, base

    def remediation_security(self, tracking=None, base_audit=None, branch_audit=None):
        root, base = self.lock_repo(
            lockfile_before_sec_2026_18(), self.target_file(self.LOCKFILE)
        )
        tracking = tracking if tracking is not None else self.tracking()
        base_audit = base_audit if base_audit is not None else self.base_audit()
        branch_audit = branch_audit if branch_audit is not None else self.branch_audit()
        accepted = rel000.resolve_accepted_known_advisories(
            root, base, self.policy(), tracking, base_audit, branch_audit, self.authorization()
        )
        return rel000.validate_issue_and_audit(
            self.issue5(),
            tracking,
            base_audit,
            branch_audit,
            {
                "dependency_diff_against_base": "AUTHORIZED_SECURITY_REMEDIATION",
                "vulnerable_lock_versions": [],
            },
            rel000.SECURITY_REMEDIATION,
            self.authorization(),
            accepted,
        )

    def test_policy_carries_the_exact_authorization(self):
        policy = self.policy()
        # The replay: the authorization as it was active, right after SEC-2026-08.
        self.assertEqual(
            [rel000.WEB_TRANSITIVE_REMEDIATION_ID, rel000.MINIMATCH_FIX_REMEDIATION_ID],
            [item["id"] for item in policy["active_remediations"]],
        )
        authorization = self.authorization()
        self.assertEqual(rel000.minimatch_fix_authorization(), authorization)
        self.assertEqual("SEC-2026-18-MINIMATCH", authorization["id"])
        self.assertEqual("fix/security-2026-18-minimatch", authorization["authorized_source_branch"])
        # The base is main after SEC-2026-17's retirement (#373) and the .NET SDK pin (#377).
        self.assertEqual(
            "d933451de889e78637582233ca618de5473e39a9", authorization["authorized_base_sha"]
        )
        self.assertEqual(
            (
                376,
                "SEC-2026-18: fix the minimatch advisories (GHSA-g3hv-75wg-m249, "
                "GHSA-c859-jr93-m5j4) through typescript-eslint",
            ),
            (authorization["tracked_issue"], authorization["tracked_issue_title"]),
        )
        self.assertEqual(
            {"376": [self.GLOBPARTS, self.ESCAPE]}, authorization["issue_advisories"]
        )
        self.assertEqual([self.GLOBPARTS, self.ESCAPE], authorization["expected_base_advisories"])
        # The totals are exactly the real audits: two moderate in the base, none in the branch.
        self.assertEqual(self.base_audit()["totals"], authorization["expected_base_totals"])
        self.assertEqual(self.branch_audit()["totals"], authorization["expected_branch_totals"])
        self.assertEqual(
            {self.GLOBPARTS: "CVE-2026-118764", self.ESCAPE: "CVE-2026-140006"},
            authorization["expected_cves"],
        )
        self.assertEqual(
            {self.GLOBPARTS: ">=7.0.0 <11.0.1", self.ESCAPE: ">=7.4.0 <11.0.8"},
            authorization["advisory_affected_ranges"],
        )
        self.assertEqual({"minimatch": ["11.0.8"]}, authorization["first_patched_versions"])
        # Lockfile only, main-direct: no normative file and nothing outside the REL-000 plumbing.
        self.assertEqual([self.LOCKFILE], authorization["allowed_dependency_files"])
        self.assertEqual([self.LOCKFILE], authorization["required_dependency_files"])
        self.assertEqual([], authorization["allowed_direct_packages"])
        self.assertFalse(
            any(
                path.startswith("docs/normative/")
                for path in authorization["allowed_non_dependency_files"]
            )
        )
        # Nothing is accepted any more: no active authorization declares an accepted advisory.
        self.assertFalse(
            any("accepted_known_advisory" in item for item in policy["active_remediations"])
        )

    def test_table_is_exactly_the_owner_decisions(self):
        authorization = self.authorization()
        moves = authorization["expected_lock_version_replacements"]
        self.assertEqual(12, len(moves))
        self.assertEqual(
            {
                "typescript-eslint",
                "@typescript-eslint/eslint-plugin",
                "@typescript-eslint/parser",
                "@typescript-eslint/project-service",
                "@typescript-eslint/scope-manager",
                "@typescript-eslint/tsconfig-utils",
                "@typescript-eslint/type-utils",
                "@typescript-eslint/types",
                "@typescript-eslint/typescript-estree",
                "@typescript-eslint/utils",
                "@typescript-eslint/visitor-keys",
            },
            {package for package, move in moves.items() if move == {"from": ["8.64.0"], "to": ["8.77.0"]}},
        )
        self.assertEqual({"from": ["10.2.5"], "to": ["11.0.21"]}, moves["minimatch"])
        self.assertEqual({"minimatch": ["3.1.5"]}, authorization["expected_lock_kept_versions"])
        # The one new package (T8), and nothing else new: no override, pin or manifest change.
        self.assertEqual(
            [("@isaacs/nonrecursive-glob-match", "1.1.9", "@jridgewell/gen-mapping@0.3.13")],
            [
                (item["package"], item["version"], item["before"])
                for item in authorization["expected_lock_package_additions"]
            ],
        )
        self.assertEqual({}, authorization["expected_direct_version_changes"])
        self.assertEqual({}, authorization["expected_override_changes"])
        self.assertEqual([], authorization["expected_override_additions"])
        self.assertEqual(
            rel000._workspace_overrides(self.base_file(rel000.VITE_WORKSPACE).decode("utf-8")),
            authorization["allowed_overrides"],
        )
        self.assertEqual(476, authorization["expected_lock_package_count"])
        self.assertEqual(
            {f"{package}@{version}" for package, move in moves.items() for version in move["to"]},
            set(authorization["expected_lock_integrities"]),
        )
        # Two metadata lines change in place and fifteen insertions add lines: the optional peers
        # of typescript-estree in its entry and in six snapshots, and the new package's link.
        self.assertEqual(
            ["@typescript-eslint/eslint-plugin@8.77.0", "minimatch@11.0.21"],
            [item["package"] for item in authorization["expected_lock_metadata_changes"]],
        )
        insertions = authorization["expected_lock_line_insertions"]
        self.assertEqual(15, len(insertions))
        self.assertEqual(
            {"      - '@typescript/native'": 6, "      - tsrs": 6},
            {
                line: sum(item["lines"] == [line] for item in insertions)
                for line in ("      - '@typescript/native'", "      - tsrs")
            },
        )
        self.assertEqual(
            ["      '@isaacs/nonrecursive-glob-match': 1.1.9"], insertions[-1]["lines"]
        )
        # Every target is a release, never a prerelease.
        for package, move in moves.items():
            for version in move["to"]:
                with self.subTest(package=package, version=version):
                    self.assertIsNotNone(rel000._semver_tuple(version))

    def test_mode_requires_the_exact_branch_id_and_base(self):
        policy = self.policy()
        branch = self.authorization()["authorized_source_branch"]
        self.assertEqual(
            rel000.SECURITY_REMEDIATION,
            rel000.resolve_rel000_mode(policy, branch, rel000.MINIMATCH_FIX_REMEDIATION_ID),
        )
        self.assert_reason("REMEDIATION_ID_REQUIRED", lambda: rel000.resolve_rel000_mode(policy, branch))
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(policy, "feature/other", rel000.MINIMATCH_FIX_REMEDIATION_ID),
        )
        self.assert_reason(
            "SECURITY_REMEDIATION_BASE_MISMATCH",
            lambda: rel000.validate_mode_authorization(
                rel000.SECURITY_REMEDIATION,
                policy,
                branch,
                "0" * 40,
                rel000.MINIMATCH_FIX_REMEDIATION_ID,
            ),
        )
        # Neither retired acceptance opens a run any more.
        for identifier, branch_name in (
            (rel000.MINIMATCH_KNOWN_ADVISORY_ID, rel000.MINIMATCH_KNOWN_ADVISORY_BRANCH),
            (rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ID, rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_BRANCH),
        ):
            with self.subTest(retired=identifier):
                self.assert_reason(
                    "REMEDIATION_ID_NOT_ACTIVE",
                    lambda: rel000.resolve_rel000_mode(policy, branch_name, identifier),
                )

    def test_exact_generated_tree_is_accepted(self):
        root, base = self.dependency_repo()
        result = self.validate(root, base)
        self.assertEqual("AUTHORIZED_SECURITY_REMEDIATION", result["dependency_diff_against_base"])
        self.assertEqual(rel000.MINIMATCH_FIX_REMEDIATION_ID, result["remediation_id"])
        self.assertEqual([self.LOCKFILE], result["changed_dependency_files"])
        self.assertFalse(result["dependency_manifest_changed"])
        self.assertFalse(result["dependency_workspace_changed"])
        self.assertEqual(rel000.MINIMATCH_FIX_LOCKFILE_SHA256, result["lockfile_sha256"])
        self.assertEqual(476, result["lock_package_count"])
        self.assertEqual(["@isaacs/nonrecursive-glob-match@1.1.9"], result["lock_packages_added"])
        self.assertEqual("next@16.4.5>sharp", result["sharp_override_selector"])
        self.assertEqual(
            {
                "typescript-eslint": ["8.77.0"],
                "@typescript-eslint/typescript-estree": ["8.77.0"],
                "minimatch": ["11.0.21", "3.1.5"],
            },
            result["web_versions"],
        )
        # The generated file is the base plus exactly the declared changes: rebuilding it from
        # the base lockfile, the authorization and the declared registry integrities gives every
        # line back.
        integrities = self.authorization()["expected_lock_integrities"]
        rebuilt = []
        key = None
        for line in rel000._minimatch_fix_expected_lock_lines(
            lockfile_before_sec_2026_18().decode("utf-8"), self.authorization()
        ):
            key = rel000._lock_entry_key(line) or key
            if key in integrities and line.startswith("    resolution: {integrity: "):
                line = f"    resolution: {{integrity: {integrities[key]}}}"
            rebuilt.append(line)
        self.assertEqual(self.target_file(self.LOCKFILE).decode("utf-8").splitlines(), rebuilt)
        # The authorized base lockfile is the one SEC-2026-17 generated.
        self.assertEqual(
            rel000.MINIMATCH_FIX_PREVIOUS_LOCKFILE_SHA256,
            hashlib.sha256(lockfile_before_sec_2026_18()).hexdigest(),
        )

    def test_file_and_dependency_scope_are_exact(self):
        root, base = self.dependency_repo()
        (root / "src/Unrelated.cs").parent.mkdir(parents=True, exist_ok=True)
        (root / "src/Unrelated.cs").write_text("class Unrelated {}\n", encoding="utf-8")
        self.assert_reason("SECURITY_REMEDIATION_FILE_SCOPE_INVALID", lambda: self.validate(root, base))
        # The lockfile must change; the manifest and the workspace must not.
        root, base = self.dependency_repo()
        (root / self.LOCKFILE).write_bytes(self.base_file(self.LOCKFILE))
        self.assert_reason(
            "SECURITY_REMEDIATION_DEPENDENCY_SCOPE_INVALID", lambda: self.validate(root, base)
        )
        for relative, old, new in (
            (rel000.VITE_MANIFEST, '"eslint": "9.39.5"', '"eslint": "9.39.6"'),
            (rel000.VITE_WORKSPACE, '"zod@<4.6.6": 4.6.6', '"zod@<4.6.6": 4.6.7'),
        ):
            with self.subTest(file=relative):
                root, base = self.dependency_repo()
                self.rewrite(root / relative, old, new)
                failure = self.assert_reason(
                    "UNAUTHORIZED_DEPENDENCY_FILE_CHANGED", lambda: self.validate(root, base)
                )
                self.assertEqual([relative], failure.details["files"])

    def test_lockfile_fails_closed_outside_the_table(self):
        lock = self.LOCKFILE
        for name, (old, new, reason) in {
            "other lock line": (
                "  convert-source-map@2.0.0:\n",
                "  convert-source-map@2.0.1:\n",
                "LOCKFILE_GRAPH_SCOPE_INVALID",
            ),
            "minimatch 11.0.22": (
                "      minimatch: 11.0.21\n",
                "      minimatch: 11.0.22\n",
                "LOCKFILE_GRAPH_SCOPE_INVALID",
            ),
            "brace-expansion 5.1.6": (
                "      '@isaacs/nonrecursive-glob-match': 1.1.9\n      brace-expansion: 5.0.12\n",
                "      '@isaacs/nonrecursive-glob-match': 1.1.9\n      brace-expansion: 5.1.6\n",
                "LOCKFILE_GRAPH_SCOPE_INVALID",
            ),
            "new package 1.1.10": (
                "  '@isaacs/nonrecursive-glob-match@1.1.9': {}\n",
                "  '@isaacs/nonrecursive-glob-match@1.1.10': {}\n",
                "LOCKFILE_GRAPH_SCOPE_INVALID",
            ),
            "new package integrity": (
                "nonrecursive-glob-match@1.1.9':\n    resolution: {integrity: sha512-u",
                "nonrecursive-glob-match@1.1.9':\n    resolution: {integrity: sha512-v",
                "LOCKFILE_GRAPH_SCOPE_INVALID",
            ),
            "undeclared peer line": (
                "      - supports-color\n      - tsrs\n\n  typescript@5.9.3: {}\n",
                "      - supports-color\n\n  typescript@5.9.3: {}\n",
                "LOCKFILE_GRAPH_SCOPE_INVALID",
            ),
            "undeclared engines": (
                "jwTpVg==}\n    engines: {node: 20 || >=22}\n",
                "jwTpVg==}\n    engines: {node: 18 || 20 || >=22}\n",
                "LOCKFILE_GRAPH_SCOPE_INVALID",
            ),
            "other moved integrity": (
                "  typescript-eslint@8.77.0:\n    resolution: {integrity: sha512-O",
                "  typescript-eslint@8.77.0:\n    resolution: {integrity: sha512-P",
                "LOCKFILE_GENERATED_GRAPH_INVALID",
            ),
        }.items():
            with self.subTest(name=name):
                root, base = self.dependency_repo()
                self.rewrite(root / lock, old, new)
                self.assert_reason(reason, lambda: self.validate(root, base))
        # The same lines with other bytes are not the generated lockfile, and an extra line is
        # outside the graph.
        root, base = self.dependency_repo()
        (root / lock).write_bytes(self.target_file(lock).replace(b"\n", b"\r\n"))
        self.assert_reason("LOCKFILE_GENERATED_GRAPH_INVALID", lambda: self.validate(root, base))
        root, base = self.dependency_repo()
        (root / lock).write_bytes(self.target_file(lock) + b"\n")
        self.assert_reason("LOCKFILE_GRAPH_SCOPE_INVALID", lambda: self.validate(root, base))
        # Same lines and integrities, other bytes (no final newline): only the pinned hash sees it.
        root, base = self.dependency_repo()
        (root / lock).write_bytes(self.target_file(lock).rstrip(b"\n"))
        failure = self.assert_reason(
            "LOCKFILE_GENERATED_GRAPH_INVALID", lambda: self.validate(root, base)
        )
        self.assertEqual(rel000.MINIMATCH_FIX_LOCKFILE_SHA256, failure.details["expected"])
        # A lockfile cut short is missing base content.
        root, base = self.dependency_repo()
        (root / lock).write_bytes(self.target_file(lock).rsplit(b"\n\n", 1)[0] + b"\n")
        self.assert_reason("LOCKFILE_GRAPH_SCOPE_INVALID", lambda: self.validate(root, base))

    def test_declarations_fail_closed_on_another_base(self):
        root, base = self.dependency_repo()
        for name, mutate in {
            "metadata line absent": lambda item: item["expected_lock_metadata_changes"][1].update(
                {"from": "    engines: {node: '>=18'}"}
            ),
            "insertion anchor absent": lambda item: item["expected_lock_line_insertions"][0].update(
                after="    optionalDependencies:"
            ),
            "insertion already there": lambda item: item["expected_lock_line_insertions"][2].update(
                lines=["      - supports-color"]
            ),
            "insertion in another entry": lambda item: item["expected_lock_line_insertions"][-1].update(
                package="minimatch@11.0.22"
            ),
            "addition anchor absent": lambda item: item["expected_lock_package_additions"][0].update(
                before="@jridgewell/gen-mapping@0.3.14"
            ),
            "addition already present": lambda item: item["expected_lock_package_additions"][0].update(
                package="brace-expansion", version="5.0.12"
            ),
            "kept version differs": lambda item: item["expected_lock_kept_versions"].update(
                minimatch=["3.1.4"]
            ),
            "kept package not moved": lambda item: item["expected_lock_kept_versions"].update(
                {"brace-expansion": ["1.1.21"]}
            ),
            "move from another version": lambda item: item["expected_lock_version_replacements"][
                "minimatch"
            ].update({"from": ["10.2.4"]}),
        }.items():
            with self.subTest(name=name):
                authorization = self.authorization()
                mutate(authorization)
                self.assert_reason(
                    "BASE_LOCK_GRAPH_UNEXPECTED", lambda: self.validate(root, base, authorization)
                )

    def test_prerelease_targets_are_rejected(self):
        root, base = self.dependency_repo()
        for name, mutate in {
            "move": lambda item: item["expected_lock_version_replacements"]["minimatch"].update(
                to=["11.0.22-beta.1"]
            ),
            "addition": lambda item: item["expected_lock_package_additions"][0].update(
                version="1.1.9-rc.0"
            ),
        }.items():
            with self.subTest(name=name):
                authorization = self.authorization()
                mutate(authorization)
                self.assert_reason(
                    "PRERELEASE_DEPENDENCY_REJECTED", lambda: self.validate(root, base, authorization)
                )

    def test_no_direct_or_override_change_is_authorized(self):
        root, base = self.dependency_repo()
        for name, mutate in {
            "direct package": lambda item: item.update(allowed_direct_packages=["eslint-config-next"]),
            "direct pin": lambda item: item.update(
                expected_direct_version_changes={"eslint": {"from": "9.39.5", "to": "9.39.6"}}
            ),
            "override": lambda item: item.update(
                expected_override_additions=[
                    {"selector": "minimatch@<11.0.8", "to": "11.0.21", "before": "next@16.4.5>sharp"}
                ]
            ),
        }.items():
            with self.subTest(name=name):
                authorization = self.authorization()
                mutate(authorization)
                self.assert_reason(
                    "SECURITY_REMEDIATION_DIRECT_SCOPE_INVALID",
                    lambda: self.validate(root, base, authorization),
                )

    def test_every_moved_package_needs_its_declared_integrity(self):
        root, base = self.dependency_repo()
        authorization = self.authorization()
        authorization["expected_lock_integrities"].pop("minimatch@11.0.21")
        self.assert_reason(
            "LOCKFILE_GENERATED_GRAPH_INVALID", lambda: self.validate(root, base, authorization)
        )
        authorization = self.authorization()
        authorization["expected_lock_integrities"]["@typescript-eslint/types@8.77.0"] = "sha512-other"
        self.assert_reason(
            "LOCKFILE_GENERATED_GRAPH_INVALID", lambda: self.validate(root, base, authorization)
        )

    def test_package_count_is_the_base_plus_the_new_package(self):
        root, base = self.dependency_repo()
        self.assertEqual(475, len(rel000._lock_package_keys(lockfile_before_sec_2026_18().decode("utf-8"))))
        self.assertEqual(476, len(rel000._lock_package_keys(self.target_file(self.LOCKFILE).decode("utf-8"))))
        for count in (475, 477):
            with self.subTest(count=count):
                authorization = self.authorization()
                authorization["expected_lock_package_count"] = count
                self.assert_reason(
                    "LOCKFILE_PACKAGE_COUNT_CHANGED", lambda: self.validate(root, base, authorization)
                )

    def test_table_stays_out_of_the_production_graph(self):
        graph = rel000.web_image_dependencies()
        import yaml

        production = graph.production_graph(yaml.safe_load(self.target_file(self.LOCKFILE)))
        table = {
            *self.authorization()["expected_lock_version_replacements"],
            "@isaacs/nonrecursive-glob-match",
        }
        self.assertTrue(production)
        self.assertEqual(set(), {graph.package_of(key)[0] for key in production} & table)
        # Should a package of the table reach the production graph, the run fails closed.
        real = rel000.web_image_dependencies()

        class Leaking:
            @staticmethod
            def production_graph(lockfile):
                return {*real.production_graph(lockfile), "minimatch@11.0.21"}

            package_of = staticmethod(real.package_of)

        root, base = self.dependency_repo()
        with patch.object(rel000, "web_image_dependencies", return_value=Leaking()):
            failure = self.assert_reason("LOCKFILE_GRAPH_SCOPE_INVALID", lambda: self.validate(root, base))
        self.assertEqual(["minimatch@11.0.21"], failure.details["snapshots"])

    def test_policy_fields_are_exact(self):
        for name, mutate in {
            "other base": lambda item: item.update(authorized_base_sha="0" * 40),
            "other Issue": lambda item: item.update(tracked_issue=324),
            "extra advisory": lambda item: item["expected_base_advisories"].append("GHSA-xxxx-xxxx-xxxx"),
            "branch keeps one": lambda item: item.update(
                expected_branch_totals={"total": 1, "critical": 0, "high": 0, "moderate": 1, "low": 0}
            ),
            "other lock hash": lambda item: item.update(expected_lockfile_sha256="0" * 64),
            "other count": lambda item: item.update(expected_lock_package_count=475),
            "other move": lambda item: item["expected_lock_version_replacements"]["minimatch"].update(
                to=["11.0.22"]
            ),
            "other addition": lambda item: item["expected_lock_package_additions"][0].update(
                version="1.1.10"
            ),
            "other insertion": lambda item: item["expected_lock_line_insertions"].pop(),
            "other metadata": lambda item: item["expected_lock_metadata_changes"].pop(),
            "other retirement": lambda item: item["retired_known_advisories"][
                rel000.MINIMATCH_KNOWN_ADVISORY_ID
            ].update(tracked_pull_request=357),
            "manifest allowed": lambda item: item["allowed_dependency_files"].append(rel000.VITE_MANIFEST),
            "normative file": lambda item: item["allowed_non_dependency_files"].append(
                "docs/normative/v0.6/decision-log.md"
            ),
            "no smoke": lambda item: item.update(require_sharp_runtime_smoke=False),
        }.items():
            with self.subTest(name=name):
                path = self.policy_with(
                    lambda value, mutate=mutate: mutate(
                        self.item(value, "active_remediations", rel000.MINIMATCH_FIX_REMEDIATION_ID)
                    )
                )
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                )
        # Its new fields belong to this authorization alone, active or retired.
        for field in (
            "expected_lock_kept_versions",
            "expected_lock_package_additions",
            "expected_lock_line_insertions",
            "retired_known_advisories",
            "expected_lock_metadata_changes",
        ):
            with self.subTest(field=field):
                path = self.policy_with(
                    lambda value, field=field: self.item(
                        value, "historical_remediations", rel000.ZOD_REMEDIATION_ID
                    ).update({field: copy.deepcopy(self.authorization()[field])})
                )
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                )

    def test_both_acceptances_are_retired_exactly(self):
        policy = self.policy()
        historical = [item["id"] for item in policy["historical_remediations"]]
        # Retired at the end of the list, after SEC-2026-17's retired remediation, in the order
        # they were accepted.
        self.assertEqual(
            [
                rel000.DOTNET_WEB_REMEDIATION_ID,
                rel000.MINIMATCH_KNOWN_ADVISORY_ID,
                rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ID,
            ],
            historical[-3:],
        )
        for identifier, last_active, pull_request, merge in (
            (
                rel000.MINIMATCH_KNOWN_ADVISORY_ID,
                rel000.minimatch_globparts_authorization(),
                325,
                "974a11cf9b5814cff0c83f9ca8e5de6ecbed08a9",
            ),
            (
                rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ID,
                rel000.minimatch_escape_authorization(),
                372,
                "a9c81ec66e47ed92c48fd69958efceac2eed82d7",
            ),
        ):
            with self.subTest(retired=identifier):
                retired = self.item(policy, "historical_remediations", identifier)
                # As braces was retired: MERGED records that the PR which accepted it merged, and
                # the validated target is that PR's head, whose tree is its merge commit's.
                self.assertEqual("MERGED", retired["status"])
                self.assertEqual(pull_request, retired["tracked_pull_request"])
                self.assertEqual(
                    retired["validated_target_sha"],
                    subprocess.check_output(
                        ["git", "rev-parse", f"{merge}^2"], cwd=REPOSITORY_ROOT, text=True
                    ).strip(),
                )
                self.assertEqual(
                    *(
                        subprocess.check_output(
                            ["git", "rev-parse", f"{commit}^{{tree}}"], cwd=REPOSITORY_ROOT, text=True
                        ).strip()
                        for commit in (retired["validated_target_sha"], merge)
                    )
                )
                self.assertEqual(
                    rel000.MINIMATCH_FIX_RETIRED_ACCEPTANCES[identifier],
                    {field: retired[field] for field in RETIREMENT_FIELDS},
                )
                # Every other field is the authorization it was while active, exactly as main
                # d933451d carried it.
                self.assertEqual(
                    last_active,
                    {key: value for key, value in retired.items() if key not in RETIREMENT_FIELDS},
                )
                self.assertEqual(
                    last_active,
                    self.item(
                        json.loads(self.base_file(rel000.REMEDIATION_POLICY_PATH)),
                        "active_remediations",
                        identifier,
                    ),
                )
                # The retirement fields sit where the earlier retirements put them.
                self.assertEqual(
                    [
                        "id",
                        "mode",
                        "status",
                        "authorized_base_sha",
                        "authorized_source_branch",
                        "validated_target_sha",
                        "tracked_pull_request",
                        "tracked_issue",
                    ],
                    list(retired)[:8],
                )

        def acceptance(value, identifier):
            return self.item(value, "historical_remediations", identifier)

        def reactivate(value):
            entry = acceptance(value, rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ID)
            value["historical_remediations"].remove(entry)
            for field in RETIREMENT_FIELDS:
                entry.pop(field)
            value["active_remediations"].append(entry)

        for name, mutate in {
            "still active": reactivate,
            "missing": lambda value: value["historical_remediations"].remove(
                acceptance(value, rel000.MINIMATCH_KNOWN_ADVISORY_ID)
            ),
            "other status": lambda value: acceptance(value, rel000.MINIMATCH_KNOWN_ADVISORY_ID).update(
                status="RETIRED"
            ),
            "other pull request": lambda value: acceptance(
                value, rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ID
            ).update(tracked_pull_request=373),
            "other validated target": lambda value: acceptance(
                value, rel000.MINIMATCH_KNOWN_ADVISORY_ID
            ).update(validated_target_sha="974a11cf9b5814cff0c83f9ca8e5de6ecbed08a9"),
            "other base": lambda value: acceptance(value, rel000.MINIMATCH_KNOWN_ADVISORY_ID).update(
                authorized_base_sha="0" * 40
            ),
            "other exit": lambda value: acceptance(
                value, rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ID
            )["accepted_known_advisory"].update(exit_condition="never"),
        }.items():
            with self.subTest(mutation=name):
                path = self.policy_with(mutate)
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                )
        # Once SEC-2026-18 is retired in turn, both acceptances must stay retired.
        def retire(value):
            entry = self.item(value, "active_remediations", rel000.MINIMATCH_FIX_REMEDIATION_ID)
            value["active_remediations"].remove(entry)
            entry.update(status="MERGED", tracked_pull_request=1, validated_target_sha="0" * 40)
            value["historical_remediations"].append(entry)

        rel000.load_remediation_policy(self.policy_with(retire))
        path = self.policy_with(lambda value: (retire(value), reactivate(value)))
        self.assert_reason("REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path))
        # The policy as main carried it before SEC-2026-18 still loads, also as a tested base.
        rel000.load_remediation_policy(policy_before_sec_2026_18(self.root))
        rel000.validate_remediation_policy(
            json.loads(self.base_file(rel000.REMEDIATION_POLICY_PATH)), base_policy=True
        )

    def test_remediation_audits_pass_with_nothing_accepted(self):
        result = self.remediation_security()
        self.assertEqual("REMEDIATED_PENDING_MERGE", result["dependency_security_status"])
        self.assertEqual([], result["accepted_known_advisories"])
        self.assertEqual([], result["remaining_advisory_ids"])

    def test_remediation_audits_fail_closed(self):
        base_audit = self.base_audit()
        # A base that changed (one advisory fewer) no longer matches the authorization.
        fewer = self.audit(base_audit["advisories"][1:])
        self.assert_reason("BASE_AUDIT_UNEXPECTED", lambda: self.remediation_security(base_audit=fewer))
        # A branch that still reports either advisory is not fixed.
        for advisory in base_audit["advisories"]:
            with self.subTest(branch_keeps=advisory["advisory_id"]):
                self.assert_reason(
                    "BRANCH_AUDIT_NOT_ZERO",
                    lambda: self.remediation_security(branch_audit=self.audit([advisory])),
                )
        # The tracking Issue lists exactly the two advisories and stays open until the merge.
        self.assert_reason(
            "ADDITIONAL_SECURITY_TRACKING_INVALID",
            lambda: self.remediation_security(tracking=self.tracking(tracked=[self.GLOBPARTS])),
        )
        self.assert_reason(
            "ADDITIONAL_SECURITY_ISSUE_STATE_INVALID",
            lambda: self.remediation_security(tracking=self.tracking(state="CLOSED")),
        )

    def test_minimatch_reported_again_fails_closed(self):
        """With both acceptances retired, nothing accepts a minimatch advisory any more."""

        policy = self.policy()
        lock = lockfile_before_sec_2026_18()
        root, base = self.lock_repo(lock, lock)
        audit = self.base_audit()
        tracking = self.tracking(
            number=38,
            state="CLOSED",
            title="SEC-2026-08: remediate current web transitive dependency advisories",
            tracked_advisory_ids=self.item(
                self.policy_value, "active_remediations", rel000.WEB_TRANSITIVE_REMEDIATION_ID
            )["issue_advisories"]["38"],
        )
        # Even with both former Issues consulted, no active authorization accepts them.
        tracking["known_advisory_issues"] = [
            {
                "number": number,
                "state": "OPEN",
                "title": title,
                "url": f"https://github.com/example/issues/{number}",
                "tracked_advisory_ids": [advisory.upper()],
            }
            for number, title, advisory in (
                (324, rel000.MINIMATCH_KNOWN_ADVISORY_ISSUE_TITLE, self.GLOBPARTS),
                (371, rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ISSUE_TITLE, self.ESCAPE),
            )
        ]
        self.assertEqual(
            [], rel000.resolve_accepted_known_advisories(root, base, policy, tracking, audit, audit)
        )
        failure = self.assert_reason(
            "UNTRACKED_DEPENDENCY_ADVISORY",
            lambda: rel000.validate_issue_and_audit(
                self.issue5(),
                tracking,
                audit,
                audit,
                {"dependency_diff_against_base": "CLEAN", "vulnerable_lock_versions": []},
                rel000.NORMAL_RELEASE_EVIDENCE,
                None,
                [],
            ),
        )
        self.assertEqual(
            sorted([self.ESCAPE.lower(), self.GLOBPARTS.lower()]), failure.details["advisories"]
        )

    def test_sharp_smoke_is_required_on_0_35_5(self):
        smoke = {
            "result": "SHARP_RUNTIME_SMOKE_PASSED",
            "sharp_version": "0.35.5",
            "dependency_parent": "next",
            "node_version": "24.13.0",
            "platform": "linux",
            "architecture": "x64",
            "output_format": "png",
            "output_bytes": 95,
        }
        self.assertEqual(
            "PASSED",
            rel000.validate_sharp_runtime_smoke(smoke, rel000.SECURITY_REMEDIATION, self.authorization())[
                "status"
            ],
        )
        self.assert_reason(
            "SHARP_RUNTIME_SMOKE_VERSION_INVALID",
            lambda: rel000.validate_sharp_runtime_smoke(
                dict(smoke, sharp_version="0.35.4"), rel000.SECURITY_REMEDIATION, self.authorization()
            ),
        )

    def test_fixture_and_both_workflows_bind_issue_branch_and_remediation(self):
        # The retirement removed the remediation's binding from the checkout; the tree PR #379
        # validated (validated_target_sha) carried it in the fixture and in both workflows.
        fixture = json.loads(self.target_file("tests/fixtures/rel-000/security-tracking.json"))
        self.assertEqual(38, fixture["issue_number"])
        self.assertEqual({rel000.MINIMATCH_FIX_REMEDIATION_ID: 376}, fixture["remediation_issues"])
        # No known advisory Issue was consulted any more.
        self.assertEqual({}, fixture["known_advisory_issues"])
        lines = []
        for name in ("ci.yml", "pr-validation.yml"):
            workflow = self.target_file(f".github/workflows/{name}").decode("utf-8")
            line = [item for item in workflow.splitlines() if "REL000_REMEDIATION_ID:" in item]
            with self.subTest(workflow=name):
                self.assertEqual(1, len(line))
                self.assertIn(
                    "github.head_ref == 'fix/security-2026-18-minimatch' && 'SEC-2026-18-MINIMATCH'",
                    line[0],
                )
                self.assertNotIn(rel000.MINIMATCH_KNOWN_ADVISORY_BRANCH, workflow)
                self.assertNotIn(rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_BRANCH, workflow)
            lines.append(line[0])
        self.assertEqual(lines[0], lines[1])
        # That line differed from the base only in the SEC-2026-18 binding, which replaced the
        # retired SEC-2026-16 one.
        base_line = [
            item
            for item in self.base_file(".github/workflows/ci.yml").decode("utf-8").splitlines()
            if "REL000_REMEDIATION_ID:" in item
        ][0]
        self.assertEqual(
            base_line.replace(
                "github.head_ref == 'fix/security-2026-16-minimatch-tracked' "
                "&& 'SEC-2026-16-MINIMATCH-GLOBPARTS-TRACKED'",
                "github.head_ref == 'fix/security-2026-18-minimatch' && 'SEC-2026-18-MINIMATCH'",
            ),
            lines[0],
        )
        # The checkout binds no remediation and no known advisory Issue, and both workflow lines
        # map only SEC-2026-08, as after the braces retirement (51c2dd52).
        fixture = json.loads(
            (REPOSITORY_ROOT / "tests/fixtures/rel-000/security-tracking.json").read_text(
                encoding="utf-8"
            )
        )
        self.assertEqual(CHECKOUT_REMEDIATION_ISSUES, fixture["remediation_issues"])
        self.assertEqual(CHECKOUT_KNOWN_ADVISORY_ISSUES, fixture["known_advisory_issues"])
        self.assertEqual({}, fixture["remediation_issues"])
        for name in ("ci.yml", "pr-validation.yml"):
            workflow = (REPOSITORY_ROOT / ".github/workflows" / name).read_text(encoding="utf-8")
            with self.subTest(workflow=name, checkout=True):
                self.assertNotIn(rel000.MINIMATCH_FIX_BRANCH, workflow)
                self.assertNotIn(rel000.MINIMATCH_FIX_REMEDIATION_ID, workflow)
                self.assertNotIn(rel000.MINIMATCH_KNOWN_ADVISORY_BRANCH, workflow)
                self.assertEqual(
                    [
                        line
                        for line in subprocess.check_output(
                            ["git", "show", f"51c2dd52:.github/workflows/{name}"],
                            cwd=REPOSITORY_ROOT,
                            text=True,
                        ).splitlines()
                        if "REL000_REMEDIATION_ID:" in line
                    ],
                    [line for line in workflow.splitlines() if "REL000_REMEDIATION_ID:" in line],
                )

    def test_merged_authorization_is_historical_and_not_active(self):
        policy = rel000.load_remediation_policy(self.repository_policy_path)
        historical = [item["id"] for item in policy["historical_remediations"]]
        # Retired at the end of the list, right after the two acceptances it retired.
        self.assertEqual(
            [
                rel000.MINIMATCH_KNOWN_ADVISORY_ID,
                rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ID,
                rel000.MINIMATCH_FIX_REMEDIATION_ID,
            ],
            historical[-3:],
        )
        retired = policy["historical_remediations"][-1]
        self.assertEqual("MERGED", retired["status"])
        self.assertEqual(379, retired["tracked_pull_request"])
        # The head Foundation CI passed 13/13 on; PR #379 merged it into main as c0839ed, whose
        # tree is the same.
        self.assertEqual(self.VALIDATED_TARGET, retired["validated_target_sha"])
        self.assertEqual(
            retired["validated_target_sha"],
            subprocess.check_output(
                ["git", "rev-parse", f"{self.MERGE_COMMIT}^2"], cwd=REPOSITORY_ROOT, text=True
            ).strip(),
        )
        self.assertEqual(
            *(
                subprocess.check_output(
                    ["git", "rev-parse", f"{commit}^{{tree}}"], cwd=REPOSITORY_ROOT, text=True
                ).strip()
                for commit in (retired["validated_target_sha"], self.MERGE_COMMIT)
            )
        )
        # Every other field is the active authorization it was, field by field.
        self.assertEqual(
            rel000.minimatch_fix_authorization(),
            {key: value for key, value in retired.items() if key not in RETIREMENT_FIELDS},
        )
        # The retirement fields sit where the earlier retirements put them.
        self.assertEqual(
            [
                "id",
                "mode",
                "status",
                "authorized_base_sha",
                "authorized_source_branch",
                "validated_target_sha",
                "tracked_pull_request",
                "tracked_issue",
            ],
            list(retired)[:8],
        )
        # Only SEC-2026-08 stays active; nothing is accepted.
        self.assertEqual(
            [rel000.WEB_TRANSITIVE_REMEDIATION_ID],
            [item["id"] for item in policy["active_remediations"]],
        )
        # The id no longer opens a remediation run, and its branch resolves to normal mode.
        self.assert_reason(
            "REMEDIATION_ID_NOT_ACTIVE",
            lambda: rel000.resolve_rel000_mode(
                policy, rel000.MINIMATCH_FIX_BRANCH, rel000.MINIMATCH_FIX_REMEDIATION_ID
            ),
        )
        self.assertEqual(
            rel000.NORMAL_RELEASE_EVIDENCE,
            rel000.resolve_rel000_mode(policy, rel000.MINIMATCH_FIX_BRANCH),
        )
        # A retired copy with another table, insertion, retirement or metadata does not load, and
        # the acceptances it retired cannot come back while it is declared.
        def acceptance_back(value):
            entry = next(
                item
                for item in value["historical_remediations"]
                if item["id"] == rel000.MINIMATCH_KNOWN_ADVISORY_ID
            )
            value["historical_remediations"].remove(entry)
            for field in RETIREMENT_FIELDS:
                entry.pop(field)
            value["active_remediations"].append(entry)

        for name, mutate in {
            "other addition": lambda value: value["historical_remediations"][-1][
                "expected_lock_package_additions"
            ][0].update(version="1.1.10"),
            "other insertion": lambda value: value["historical_remediations"][-1][
                "expected_lock_line_insertions"
            ].pop(),
            "other kept version": lambda value: value["historical_remediations"][-1][
                "expected_lock_kept_versions"
            ].update(minimatch=["3.1.4"]),
            "other retirement": lambda value: value["historical_remediations"][-1][
                "retired_known_advisories"
            ][rel000.MINIMATCH_ESCAPE_KNOWN_ADVISORY_ID].update(tracked_pull_request=373),
            "other metadata": lambda value: value["historical_remediations"][-1][
                "expected_lock_metadata_changes"
            ].pop(),
            "acceptance back": acceptance_back,
        }.items():
            with self.subTest(retired=name):
                value = json.loads(self.repository_policy_path.read_text(encoding="utf-8"))
                mutate(value)
                path = self.root / "retired.json"
                path.write_text(json.dumps(value), encoding="utf-8")
                self.assert_reason(
                    "REMEDIATION_POLICY_INVALID", lambda: rel000.load_remediation_policy(path)
                )

    def test_normal_mode_judges_the_merged_graph(self):
        """After the retirement, the merged tree is the base: unrelated changes are CLEAN."""

        policy = rel000.load_remediation_policy(self.repository_policy_path)
        root, base = self.dependency_repo()
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "-qm", "merged"], cwd=root, check=True)
        base = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        (root / "README.md").write_text("unrelated\n", encoding="utf-8")
        self.assertEqual(
            "CLEAN",
            rel000.validate_dependency_diff(root, base, rel000.NORMAL_RELEASE_EVIDENCE, None, [])[
                "dependency_diff_against_base"
            ],
        )
        # Moving minimatch back, or regenerating to 11.0.22, fails closed.
        for old, new in (
            ("      minimatch: 11.0.21\n", "      minimatch: 10.2.5\n"),
            ("      minimatch: 11.0.21\n", "      minimatch: 11.0.22\n"),
        ):
            with self.subTest(new=new.strip()):
                path = root / self.LOCKFILE
                original = path.read_bytes()
                self.rewrite(path, old, new)
                self.assert_reason(
                    "DEPENDENCY_FILES_CHANGED",
                    lambda: rel000.validate_dependency_diff(
                        root, base, rel000.NORMAL_RELEASE_EVIDENCE, None, []
                    ),
                )
                path.write_bytes(original)
        # The merged graph audits clean in normal mode with nothing accepted and no known
        # advisory Issue consulted.
        lock = self.target_file(self.LOCKFILE)
        lock_root, lock_base = self.lock_repo(lock, lock)
        web = next(
            item
            for item in policy["active_remediations"]
            if item["id"] == rel000.WEB_TRANSITIVE_REMEDIATION_ID
        )
        tracking = {
            "number": 38,
            "state": "CLOSED",
            "title": web["tracked_issue_title"],
            "url": "https://github.com/example/issues/38",
            "tracked_advisory_ids": web["issue_advisories"]["38"],
            "related_issue": {
                "number": 40,
                "state": "CLOSED",
                "title": web["related_tracked_issue_title"],
                "url": "https://github.com/example/issues/40",
                "tracked_advisory_ids": web["issue_advisories"]["40"],
            },
            "known_advisory_issues": [],
        }
        audit = self.branch_audit()
        accepted = rel000.resolve_accepted_known_advisories(
            lock_root, lock_base, policy, tracking, audit, audit
        )
        self.assertEqual([], accepted)
        result = rel000.validate_issue_and_audit(
            self.issue5(),
            tracking,
            audit,
            audit,
            {"dependency_diff_against_base": "CLEAN", "vulnerable_lock_versions": []},
            rel000.NORMAL_RELEASE_EVIDENCE,
            None,
            accepted,
        )
        self.assertEqual("PASSED", result["dependency_security_status"])


class TestedProvenanceResolutionTests(unittest.TestCase):
    """Regression coverage for issue #52: the authoritative pull_request base is the
    first parent of the tested merge commit, never ``pull_request.base.sha``.

    Historical context (SEC-2026-09 / PR #49): the event base SHA stayed pinned at the
    pull request creation baseline while GitHub regenerated the merge ref on top of the
    advanced main, so REL-000 received contradictory provenance and failed closed.
    """

    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-tested-provenance-")
        self.root = Path(self.temp.name)
        self.repo = self.root / "repo"
        self.repo.mkdir()
        self.git("init", "-q")
        self.git("config", "user.email", "rel000@example.invalid")
        self.git("config", "user.name", "REL-000 Tests")
        self.git("config", "commit.gpgsign", "false")
        # A: baseline when the pull request was created.
        self.commit_file("main.txt", "A")
        self.A = self.head()
        # H: pull request head branched from A.
        (self.repo / "feature.txt").write_text("H\n", encoding="utf-8")
        self.git("add", "feature.txt")
        self.git("commit", "-qm", "H")
        self.H = self.head()
        # B: main advanced after the pull request was created.
        self.git("checkout", "-q", self.A)
        self.commit_file("main.txt", "B")
        self.B = self.head()
        # M: the merge ref GitHub actually tests = merge(B, H), first parent B.
        tree = self.git("rev-parse", f"{self.B}^{{tree}}")
        self.M = self.git("commit-tree", tree, "-p", self.B, "-p", self.H, "-m", "merge")
        self.git("checkout", "-q", self.M)

    def tearDown(self) -> None:
        self.temp.cleanup()

    def git(self, *arguments: str, cwd: Path | None = None) -> str:
        return subprocess.check_output(
            ["git", *arguments], cwd=cwd or self.repo, text=True, encoding="utf-8"
        ).strip()

    def head(self) -> str:
        return self.git("rev-parse", "HEAD")

    def commit_file(self, name: str, content: str) -> None:
        (self.repo / name).write_text(content + "\n", encoding="utf-8")
        self.git("add", name)
        self.git("commit", "-qm", content)

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def resolve(self, event_name="pull_request", tested=None, source=None, event_base=None, repo=None):
        return rel000.resolve_tested_provenance(
            repo or self.repo,
            event_name,
            tested or self.M,
            source or self.H,
            event_base,
        )

    # A. stale event base must not override the tested merge parent.
    def test_stale_pull_request_base_sha_does_not_override_tested_merge_parent(self):
        resolved = self.resolve(event_base=self.A)
        self.assertEqual(self.B, resolved["base_main_sha"])
        self.assertEqual(self.H, resolved["source_head_sha"])
        self.assertEqual(self.M, resolved["tested_git_sha"])
        self.assertEqual("source_head_is_ancestor_of_tested_commit", resolved["git_relationship"])
        self.assertEqual("tested_merge_first_parent", resolved["base_resolution"])
        self.assertEqual(self.A, resolved["event_pull_request_base_sha"])
        self.assertIs(False, resolved["event_pull_request_base_sha_authoritative"])
        self.assertIs(False, resolved["event_pull_request_base_sha_matches_tested_base"])
        self.assertNotEqual(self.A, resolved["base_main_sha"])

    # B. a fresh pull request where the event base already equals the tested parent.
    def test_matching_pull_request_base_sha_resolves_to_tested_merge_parent(self):
        resolved = self.resolve(event_base=self.B)
        self.assertEqual(self.B, resolved["base_main_sha"])
        self.assertIs(True, resolved["event_pull_request_base_sha_matches_tested_base"])

    def test_pull_request_resolution_ignores_absent_event_base(self):
        resolved = self.resolve()
        self.assertEqual(self.B, resolved["base_main_sha"])
        self.assertIsNone(resolved["event_pull_request_base_sha"])
        self.assertIsNone(resolved["event_pull_request_base_sha_matches_tested_base"])

    # C. push to main keeps source = tested = base = github.sha.
    def test_push_main_resolves_source_tested_and_base_to_same_commit(self):
        self.git("checkout", "-q", self.B)
        resolved = self.resolve(event_name="push", tested=self.B, source=self.B)
        self.assertEqual(self.B, resolved["source_head_sha"])
        self.assertEqual(self.B, resolved["tested_git_sha"])
        self.assertEqual(self.B, resolved["base_main_sha"])
        self.assertEqual("same_commit", resolved["git_relationship"])
        self.assertEqual("push_same_commit", resolved["base_resolution"])

    def test_push_never_invents_a_parent_as_base(self):
        self.git("checkout", "-q", self.B)
        resolved = self.resolve(event_name="push", tested=self.B, source=self.B)
        self.assertNotEqual(self.A, resolved["base_main_sha"])

    def test_push_with_foreign_source_head_fails_closed(self):
        self.git("checkout", "-q", self.B)
        self.assert_reason(
            "PUSH_SOURCE_TESTED_MISMATCH",
            lambda: self.resolve(event_name="push", tested=self.B, source=self.H),
        )

    # D. malformed tested commit: not a merge, or parents unavailable.
    def test_non_merge_tested_commit_fails_closed(self):
        self.git("checkout", "-q", self.H)
        failure = self.assert_reason(
            "TESTED_COMMIT_NOT_MERGE",
            lambda: self.resolve(tested=self.H, source=self.A),
        )
        self.assertEqual(1, failure.details["parent_count"])

    def test_merge_with_unavailable_parents_fails_closed(self):
        self.git("branch", "-q", "tested-merge", self.M)
        shallow = self.root / "shallow-1"
        self.git(
            "clone", "-q", "--depth", "1", "--branch", "tested-merge",
            self.repo.as_uri(), str(shallow), cwd=self.root,
        )
        self.assertEqual(self.M, self.git("rev-parse", "HEAD", cwd=shallow))
        self.assert_reason(
            "TESTED_MERGE_PARENT_UNAVAILABLE",
            lambda: self.resolve(repo=shallow),
        )

    def test_fetch_depth_two_is_sufficient_to_prove_tested_merge_parents(self):
        self.git("branch", "-q", "tested-merge", self.M)
        shallow = self.root / "shallow-2"
        self.git(
            "clone", "-q", "--depth", "2", "--branch", "tested-merge",
            self.repo.as_uri(), str(shallow), cwd=self.root,
        )
        resolved = self.resolve(repo=shallow, event_base=self.A)
        self.assertEqual(self.B, resolved["base_main_sha"])
        self.assertEqual(self.H, resolved["source_head_sha"])

    def test_tested_commit_absent_from_checkout_fails_closed(self):
        self.assert_reason(
            "TESTED_SHA_CHECKOUT_MISMATCH",
            lambda: self.resolve(tested="f" * 40),
        )

    def test_tested_commit_differs_from_checkout_fails_closed(self):
        self.git("checkout", "-q", self.B)
        self.assert_reason(
            "TESTED_SHA_CHECKOUT_MISMATCH",
            lambda: self.resolve(),
        )

    # E. declared source must be the second parent of the tested merge.
    def test_source_head_not_second_parent_of_tested_merge_fails_closed(self):
        failure = self.assert_reason(
            "TESTED_MERGE_SOURCE_MISMATCH",
            lambda: self.resolve(source=self.A),
        )
        self.assertEqual(self.H, failure.details["tested_merge_second_parent"])

    def test_source_head_equal_to_tested_base_fails_closed(self):
        self.assert_reason(
            "TESTED_MERGE_SOURCE_MISMATCH",
            lambda: self.resolve(source=self.B),
        )

    def test_pull_request_with_source_equal_to_tested_fails_closed(self):
        self.assert_reason(
            "PULL_REQUEST_SOURCE_IS_TESTED",
            lambda: self.resolve(tested=self.M, source=self.M),
        )

    def test_unsupported_event_fails_closed(self):
        self.assert_reason(
            "EVENT_NAME_UNSUPPORTED",
            lambda: self.resolve(event_name="workflow_dispatch"),
        )

    def test_malformed_inputs_fail_closed(self):
        self.assert_reason("TESTED_GIT_SHA_MALFORMED", lambda: self.resolve(tested="HEAD"))
        self.assert_reason("SOURCE_HEAD_SHA_MALFORMED", lambda: self.resolve(source="refs/pull/1/head"))
        self.assert_reason(
            "EVENT_PULL_REQUEST_BASE_SHA_MALFORMED",
            lambda: self.resolve(event_base="main"),
        )

    # REL-000 itself enforces the same topology on its declared trace.
    def test_rel000_traceability_rejects_stale_event_base_as_base_main_sha(self):
        failure = self.assert_reason(
            "TESTED_MERGE_BASE_MISMATCH",
            lambda: rel000.validate_traceability(
                self.repo, self.H, self.M, self.A, "source_head_is_ancestor_of_tested_commit"
            ),
        )
        self.assertEqual(self.B, failure.details["tested_merge_first_parent"])
        self.assertEqual(self.A, failure.details["declared_base_main_sha"])

    def test_rel000_traceability_accepts_tested_merge_first_parent(self):
        trace = rel000.validate_traceability(
            self.repo, self.H, self.M, self.B, "source_head_is_ancestor_of_tested_commit"
        )
        self.assertEqual(
            {
                "source_head_sha": self.H,
                "tested_git_sha": self.M,
                "base_main_sha": self.B,
                "git_relationship": "source_head_is_ancestor_of_tested_commit",
            },
            trace,
        )

    def test_rel000_traceability_preserves_push_semantics(self):
        self.git("checkout", "-q", self.B)
        trace = rel000.validate_traceability(self.repo, self.B, self.B, self.B, "same_commit")
        self.assertEqual(self.B, trace["base_main_sha"])
        self.assertEqual("same_commit", trace["git_relationship"])

    def test_resolver_command_exports_only_resolved_values_to_github_env(self):
        github_env = self.root / "github.env"
        github_env.write_text("EXISTING=1\n", encoding="utf-8")
        output = self.root / "resolved.json"
        args = argparse.Namespace(
            repository_root=self.repo,
            event_name="pull_request",
            tested_git_sha=self.M,
            source_head_sha=self.H,
            event_pull_request_base_sha=self.A,
            output=output,
            github_env=github_env,
        )
        with contextlib.redirect_stdout(io.StringIO()) as stdout:
            resolved = rel000.resolve_tested_provenance_command(args)
        self.assertEqual(self.B, resolved["base_main_sha"])
        self.assertEqual(
            [
                "EXISTING=1",
                f"REL000_SOURCE_HEAD_SHA={self.H}",
                f"REL000_TESTED_GIT_SHA={self.M}",
                f"REL000_BASE_MAIN_SHA={self.B}",
                "REL000_GIT_RELATIONSHIP=source_head_is_ancestor_of_tested_commit",
            ],
            github_env.read_text(encoding="utf-8").splitlines(),
        )
        self.assertNotIn(self.A, github_env.read_text(encoding="utf-8"))
        self.assertEqual(resolved, json.loads(output.read_text(encoding="utf-8")))
        self.assertEqual(resolved, json.loads(stdout.getvalue()))

    # H. security remediation validates against the tested base, never the event base.
    def remediation_policy(self, authorized_base_sha: str) -> Path:
        policy = json.loads(
            (REPOSITORY_ROOT / "tools/rel-000/security-remediation-policy.json").read_text(
                encoding="utf-8"
            )
        )
        # PR #51 merged, so SEC-2026-09 is historical; replay it as the active
        # authorization it was so the tested-base contract keeps a real fixture.
        next_critical = next(
            item
            for item in policy["historical_remediations"]
            if item["id"] == rel000.NEXT_CRITICAL_REMEDIATION_ID
        )
        policy["historical_remediations"].remove(next_critical)
        next_critical.pop("status", None)
        next_critical["authorized_base_sha"] = authorized_base_sha
        policy["active_remediations"].append(next_critical)
        path = self.root / "policy.json"
        path.write_text(json.dumps(policy), encoding="utf-8")
        return path

    def test_security_remediation_authorizes_tested_base_despite_stale_event_base(self):
        resolved = self.resolve(event_base=self.A)
        policy = rel000.load_remediation_policy(self.remediation_policy(self.B))
        authorization = rel000.validate_mode_authorization(
            rel000.SECURITY_REMEDIATION,
            policy,
            "fix/security-2026-09-next-critical",
            resolved["base_main_sha"],
            rel000.NEXT_CRITICAL_REMEDIATION_ID,
        )
        self.assertEqual(self.B, authorization["authorized_base_sha"])

    def test_security_remediation_rejects_policy_pinned_to_stale_event_base(self):
        resolved = self.resolve(event_base=self.A)
        policy = rel000.load_remediation_policy(self.remediation_policy(self.A))
        failure = self.assert_reason(
            "SECURITY_REMEDIATION_BASE_MISMATCH",
            lambda: rel000.validate_mode_authorization(
                rel000.SECURITY_REMEDIATION,
                policy,
                "fix/security-2026-09-next-critical",
                resolved["base_main_sha"],
                rel000.NEXT_CRITICAL_REMEDIATION_ID,
            ),
        )
        self.assertEqual(self.A, failure.details["expected"])
        self.assertEqual(self.B, failure.details["actual"])


class ProducerBaseProvenanceTests(unittest.TestCase):
    """Producers and REL-000 must share one authoritative tested base (issue #52)."""

    STALE_BASE = "a" * 40
    TESTED_BASE = "b" * 40

    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-producer-base-")
        self.root = Path(self.temp.name)
        self.fixture = json.loads(
            (REPOSITORY_ROOT / "tests/fixtures/rel-000/partial-rerun-provenance.json").read_text(
                encoding="utf-8"
            )
        )
        self.run_id = self.fixture["workflow_run_id"]
        self.source = self.fixture["head_sha"]
        self.tested = "c" * 40
        self.trace = {
            "source_head_sha": self.source,
            "tested_git_sha": self.tested,
            "base_main_sha": self.TESTED_BASE,
        }
        self.executions = self.root / "executions"
        self.executions.mkdir()

    def tearDown(self) -> None:
        self.temp.cleanup()

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def workflow_provenance(self, *, partial: bool = False) -> Path:
        payload = copy.deepcopy(self.fixture)
        if not partial:
            payload["current_attempt"] = 1
            payload["jobs"] = [job for job in payload["jobs"] if job["run_attempt"] == 1]
            for job in payload["jobs"]:
                job["status"] = "completed"
                job["conclusion"] = "success"
            jobs = {job["job_key"]: job for job in payload["jobs"]}
            for artifact in payload["artifacts"]:
                artifact["producer_attempt"] = 1
                artifact["producer_job_id"] = jobs[artifact["job_key"]]["job_id"]
        path = self.root / "workflow-provenance.json"
        path.write_text(json.dumps(payload), encoding="utf-8")
        return path

    def producer_attempts(self, *, partial: bool) -> dict[str, int]:
        if not partial:
            return {job: 1 for job in rel000.EXECUTION_EVIDENCE_JOBS}
        return {
            artifact["job_key"]: artifact["producer_attempt"]
            for artifact in self.fixture["artifacts"]
        }

    def write_manifest(self, job: str, base_main_sha: str, attempt: int) -> None:
        directory = self.executions / rel000.EXECUTION_ARTIFACT_NAMES[job]
        directory.mkdir(parents=True)
        result_file = directory / "results.json"
        result_file.write_text(json.dumps({"job": job}), encoding="utf-8")
        digest = rel000.sha256_file(result_file)
        files = [{"path": "results.json", "bytes": result_file.stat().st_size, "sha256": digest}]
        manifest = {
            "format_version": rel000.EXECUTION_EVIDENCE_VERSION,
            "artifact_name": rel000.EXECUTION_ARTIFACT_NAMES[job],
            "job": job,
            "workflow_run_id": self.run_id,
            "workflow_run_attempt": str(attempt),
            "source_head_sha": self.source,
            "tested_git_sha": self.tested,
            "base_main_sha": base_main_sha,
            "result_files": files,
            "content_digest": rel000.canonical_content_digest(files),
            "tests": [
                {
                    "job": job,
                    "test_project": "tests/example.csproj",
                    "fully_qualified_test_name": f"{job}.required",
                    "category": "Example",
                    "outcome": "PASSED",
                    "executed": True,
                    "skipped": False,
                    "duration": "00:00:00.100",
                    "trx_or_result_digest": digest,
                }
            ],
        }
        rel000.write_json(directory / "rel000-execution-results.json", manifest)

    def load(self, bases: dict[str, str], *, partial: bool = False, attempt: int | None = None):
        attempts = self.producer_attempts(partial=partial)
        for job, base in bases.items():
            self.write_manifest(job, base, attempts[job])
        return rel000.load_execution_evidence(
            self.executions,
            self.workflow_provenance(partial=partial),
            self.trace,
            self.run_id,
            attempt if attempt is not None else (2 if partial else 1),
        )

    def test_all_producers_sharing_tested_base_pass(self):
        tests, artifacts, report = self.load(
            {job: self.TESTED_BASE for job in rel000.EXECUTION_EVIDENCE_JOBS}
        )
        self.assertEqual(set(rel000.EXECUTION_EVIDENCE_JOBS), set(artifacts))
        self.assertEqual(
            {self.TESTED_BASE}, {artifact["base_main_sha"] for artifact in artifacts.values()}
        )
        self.assertEqual({self.TESTED_BASE}, {result["base_main_sha"] for result in tests})
        self.assertFalse(report["mixed_attempt_evidence"])

    # F. one producer carrying the stale event base is rejected.
    def test_producer_artifact_with_stale_base_is_rejected(self):
        bases = {job: self.TESTED_BASE for job in rel000.EXECUTION_EVIDENCE_JOBS}
        bases["dotnet"] = self.STALE_BASE
        failure = self.assert_reason("EXECUTION_RESULT_SHA_MISMATCH", lambda: self.load(bases))
        self.assertEqual("base_main_sha", failure.details["field"])

    # G. mixed producer bases are rejected even when every SHA is individually valid.
    def test_mixed_producer_bases_are_rejected(self):
        bases = {}
        for index, job in enumerate(sorted(rel000.EXECUTION_EVIDENCE_JOBS)):
            bases[job] = self.STALE_BASE if index % 2 else self.TESTED_BASE
        self.assertEqual(2, len(set(bases.values())))
        self.assert_reason("EXECUTION_RESULT_SHA_MISMATCH", lambda: self.load(bases))

    def test_all_producers_agreeing_on_stale_base_are_rejected_by_rel000(self):
        self.assert_reason(
            "EXECUTION_RESULT_SHA_MISMATCH",
            lambda: self.load({job: self.STALE_BASE for job in rel000.EXECUTION_EVIDENCE_JOBS}),
        )

    # I. partial rerun: same run ID never legitimizes a stale-base artifact.
    def test_partial_rerun_keeps_latest_producer_semantics_with_tested_base(self):
        tests, artifacts, report = self.load(
            {job: self.TESTED_BASE for job in rel000.EXECUTION_EVIDENCE_JOBS}, partial=True
        )
        self.assertTrue(report["mixed_attempt_evidence"])
        self.assertEqual(2, artifacts["realtime-e2e"]["producer_attempt"])
        self.assertEqual(
            {self.TESTED_BASE}, {artifact["base_main_sha"] for artifact in artifacts.values()}
        )

    def test_partial_rerun_same_run_id_does_not_accept_stale_base_artifact(self):
        bases = {job: self.TESTED_BASE for job in rel000.EXECUTION_EVIDENCE_JOBS}
        bases["realtime-e2e"] = self.STALE_BASE
        self.assert_reason("EXECUTION_RESULT_SHA_MISMATCH", lambda: self.load(bases, partial=True))

    # J. full rerun: attempt-one artifacts stay rejected regardless of base.
    def test_full_rerun_rejects_attempt_one_artifact_even_with_tested_base(self):
        bases = {job: self.TESTED_BASE for job in rel000.EXECUTION_EVIDENCE_JOBS}
        self.assert_reason(
            "WORKFLOW_PROVENANCE_CURRENT_ATTEMPT_MISMATCH",
            lambda: self.load(bases, attempt=2),
        )

    def test_ops_artifact_provenance_with_stale_base_is_rejected(self):
        directory = self.root / "ops001"
        directory.mkdir()
        (directory / "report.json").write_text("{}", encoding="utf-8")
        rel000.create_provenance(
            directory,
            "delivery-simulation-results",
            self.run_id,
            "1",
            self.source,
            self.tested,
            self.STALE_BASE,
            "source_head_is_ancestor_of_tested_commit",
        )
        failure = self.assert_reason(
            "ARTIFACT_SHA_MISMATCH",
            lambda: rel000.validate_artifact(
                directory,
                "delivery-simulation-results",
                "1",
                "d" * 64,
                {**self.trace, "git_relationship": "source_head_is_ancestor_of_tested_commit"},
                self.run_id,
                "1",
                lambda path: path.endswith(".json"),
            ),
        )
        self.assertEqual("base_main_sha", failure.details["field"])


class TestedBaseWorkflowGuardTests(unittest.TestCase):
    """Physical guards: Foundation never lets the event base SHA become base_main_sha."""

    PROVENANCE_JOBS = sorted(rel000.EXECUTION_EVIDENCE_JOBS | {"rel000"})
    RESOLVE_STEP = "Resolve tested provenance"

    @classmethod
    def setUpClass(cls) -> None:
        cls.path = REPOSITORY_ROOT / ".github/workflows/ci.yml"
        cls.text = cls.path.read_text(encoding="utf-8")
        import yaml

        cls.workflow = yaml.safe_load(cls.text)

    def evidence_steps(self, job_key: str) -> list[dict[str, Any]]:
        return [
            step
            for step in self.workflow["jobs"][job_key]["steps"]
            if "rel000.py collect-results" in str(step.get("run", ""))
            or "rel000.py provenance" in str(step.get("run", ""))
        ]

    def test_event_pull_request_base_sha_is_never_an_authoritative_base(self):
        for line_number, line in enumerate(self.text.splitlines(), start=1):
            if "pull_request.base.sha" not in line:
                continue
            self.assertIn("--event-pull-request-base-sha", line, f"ci.yml:{line_number}")
            self.assertNotIn("base-main-sha", line, f"ci.yml:{line_number}")
            self.assertNotIn("BASE_MAIN_SHA", line, f"ci.yml:{line_number}")
            self.assertNotIn("||", line, f"ci.yml:{line_number}")
        self.assertNotIn('--base-main-sha "${{', self.text)
        self.assertNotIn("REL000_BASE_MAIN_SHA:", self.text)
        self.assertNotIn("REL000_GIT_RELATIONSHIP:", self.text)
        for job in self.workflow["jobs"].values():
            for name in (
                "REL000_BASE_MAIN_SHA",
                "REL000_SOURCE_HEAD_SHA",
                "REL000_TESTED_GIT_SHA",
                "REL000_GIT_RELATIONSHIP",
            ):
                self.assertNotIn(name, job.get("env", {}))

    def test_every_evidence_producer_and_rel000_resolve_tested_provenance_first(self):
        for job_key in self.PROVENANCE_JOBS:
            steps = self.workflow["jobs"][job_key]["steps"]
            checkout, resolve = steps[0], steps[1]
            self.assertEqual("actions/checkout@v5", checkout["uses"], job_key)
            self.assertIn(checkout.get("with", {}).get("fetch-depth"), {0, 2}, job_key)
            self.assertEqual(self.RESOLVE_STEP, resolve.get("name"), job_key)
            run = resolve["run"]
            self.assertIn("python ./tools/rel-000/rel000.py resolve-tested-provenance", run)
            self.assertIn('--event-name "${{ github.event_name }}"', run)
            self.assertIn('--tested-git-sha "${{ github.sha }}"', run)
            self.assertIn(
                '--source-head-sha "${{ github.event.pull_request.head.sha || github.sha }}"', run
            )
            self.assertIn(
                '--event-pull-request-base-sha "${{ github.event.pull_request.base.sha }}"', run
            )
            self.assertIn('--github-env "$GITHUB_ENV"', run)
            self.assertNotIn("base-main-sha", run)
            self.assertNotIn("if", resolve)
            self.assertEqual(
                1, sum(step.get("name") == self.RESOLVE_STEP for step in steps), job_key
            )

    def test_every_structured_evidence_uses_resolved_provenance(self):
        for job_key in sorted(rel000.EXECUTION_EVIDENCE_JOBS):
            evidence = self.evidence_steps(job_key)
            self.assertTrue(evidence, job_key)
            for step in evidence:
                run = step["run"]
                self.assertIn('--source-head-sha "$REL000_SOURCE_HEAD_SHA"', run, job_key)
                self.assertIn('--tested-git-sha "$REL000_TESTED_GIT_SHA"', run, job_key)
                self.assertIn('--base-main-sha "$REL000_BASE_MAIN_SHA"', run, job_key)
                if "rel000.py provenance" in run:
                    self.assertIn('--git-relationship "$REL000_GIT_RELATIONSHIP"', run, job_key)
                self.assertNotIn("github.sha", run, job_key)
                self.assertNotIn("pull_request", run, job_key)
        rel000_steps = self.workflow["jobs"]["rel000"]["steps"]
        provenance_capture = next(
            step
            for step in rel000_steps
            if step.get("name") == "Capture and sanitize workflow provenance"
        )
        self.assertIn('--head-sha "$REL000_SOURCE_HEAD_SHA"', provenance_capture["run"])
        audits = next(
            step
            for step in rel000_steps
            if step.get("name") == "Capture and sanitize real base and branch audits"
        )
        self.assertIn('git archive "$REL000_BASE_MAIN_SHA"', audits["run"])
        validation = next(
            step
            for step in rel000_steps
            if step.get("name") == "Validate and generate redacted REL-000 evidence"
        )
        self.assertNotIn("REL000_BASE_MAIN_SHA", validation.get("env", {}))

    def test_jobs_without_structured_evidence_do_not_resolve_provenance(self):
        for job_key in ("normative", "web"):
            names = [step.get("name") for step in self.workflow["jobs"][job_key]["steps"]]
            self.assertNotIn(self.RESOLVE_STEP, names, job_key)
        self.assertEqual(13, len(self.workflow["jobs"]))
        self.assertEqual(
            len(self.PROVENANCE_JOBS),
            self.text.count(f"- name: {self.RESOLVE_STEP}"),
        )


class AuditCommandFailureTests(unittest.TestCase):
    """A dependency audit that fails is a failed gate, never a clean audit.

    The raw shapes below are what the pinned pnpm 11.15.1 and the .NET 10 SDK
    (`dotnet package list --vulnerable --include-transitive --format json`) wrote on
    2026-10-22 for a clean report, a report with advisories and a failing registry.
    """

    # Clean `pnpm audit --json` (exit 0).
    PNPM_CLEAN = {
        "advisories": {},
        "metadata": {
            "vulnerabilities": {"info": 0, "low": 0, "moderate": 0, "high": 0, "critical": 0},
            "dependencies": 1,
            "devDependencies": 0,
            "optionalDependencies": 0,
            "totalDependencies": 1,
        },
    }
    # `pnpm audit --json` of the apps/web lockfile on development 11f35da (exit 1).
    PNPM_ADVISORY = {
        "advisories": {
            "1240992": {
                "findings": [
                    {
                        "version": "3.0.3",
                        "paths": [
                            ".>eslint-config-next>@next/eslint-plugin-next>fast-glob>micromatch>braces"
                        ],
                        "dev": True,
                        "optional": False,
                        "bundled": False,
                    }
                ],
                "id": 1240992,
                "title": "braces vulnerable to stack-exhaustion denial of service through deeply nested patterns",
                "module_name": "braces",
                "vulnerable_versions": "<=3.0.3",
                "patched_versions": ">=3.0.4",
                "severity": "high",
                "cwe": "CWE-674",
                "github_advisory_id": "GHSA-vfj7-8cjw-p6xm",
                "url": "https://github.com/advisories/GHSA-vfj7-8cjw-p6xm",
            }
        },
        "metadata": {
            "vulnerabilities": {"info": 0, "low": 0, "moderate": 0, "high": 1, "critical": 0},
            "dependencies": 75,
            "devDependencies": 363,
            "optionalDependencies": 94,
            "totalDependencies": 475,
        },
    }
    # `pnpm audit --json` when the registry fails (all exit 1, nothing on stderr).
    PNPM_FAILURES = {
        "23": {"error": {"code": 23, "message": "The operation was aborted due to timeout"}},
        "pnpm": {"error": {"code": "pnpm", "message": "fetch failed"}},
        "ERR_PNPM_AUDIT_ENDPOINT_NOT_EXISTS": {
            "error": {
                "code": "ERR_PNPM_AUDIT_ENDPOINT_NOT_EXISTS",
                "message": (
                    "The audit endpoint (at https://httpbin.org/status/500/-/npm/v1/security/"
                    "advisories/bulk) doesn't exist."
                ),
            }
        },
    }
    NUGET_PROJECT = "tests/Paqueteria.ContractTests/Paqueteria.ContractTests.csproj"
    # Clean `dotnet package list --vulnerable` (exit 0): the project carries no frameworks.
    NUGET_CLEAN = {
        "version": 1,
        "parameters": "--vulnerable --include-transitive",
        "sources": ["https://api.nuget.org/v3/index.json"],
        "projects": [{"path": NUGET_PROJECT}],
    }
    # A rejected package source (exit 1): JSON with an error-level problem and a project
    # without frameworks, which reads exactly like the clean report above.
    NUGET_SOURCE_REJECTED = {
        "version": 1,
        "parameters": "--vulnerable --include-transitive",
        "problems": [
            {
                "project": NUGET_PROJECT,
                "level": "error",
                "text": (
                    "You are running the 'list package' operation with an 'HTTP' source, "
                    "'nuget.org [http://127.0.0.1:9/v3/index.json]'. NuGet requires HTTPS "
                    "sources. To use HTTP sources, you must explicitly set "
                    "'allowInsecureConnections' to true in your NuGet.Config file. Refer to "
                    "https://aka.ms/nuget-https-everywhere for more information."
                ),
            }
        ],
        "sources": ["http://127.0.0.1:9/v3/index.json"],
        "projects": [{"path": NUGET_PROJECT}],
    }
    NUGET_ADVISORY = {
        "version": 1,
        "parameters": "--vulnerable --include-transitive",
        "sources": ["https://api.nuget.org/v3/index.json"],
        "projects": [
            {
                "path": NUGET_PROJECT,
                "frameworks": [
                    {
                        "framework": "net10.0",
                        "topLevelPackages": [
                            {
                                "id": "Newtonsoft.Json",
                                "requestedVersion": "12.0.1",
                                "resolvedVersion": "12.0.1",
                                "vulnerabilities": [
                                    {
                                        "severity": "High",
                                        "advisoryurl": "https://github.com/advisories/GHSA-5crp-9r3c-p9vr",
                                    }
                                ],
                            }
                        ],
                    }
                ],
            }
        ],
    }

    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix="rel000-audit-failure-tests-")
        self.root = Path(self.temp.name)

    def tearDown(self) -> None:
        self.temp.cleanup()

    def assert_reason(self, expected: str, action) -> rel000.ValidationFailure:
        with self.assertRaises(rel000.ValidationFailure) as raised:
            action()
        self.assertEqual(expected, raised.exception.reason_code)
        return raised.exception

    def write(self, name: str, value: Any) -> Path:
        path = self.root / name
        path.write_text(json.dumps(value), encoding="utf-8")
        return path

    def sanitize(self, raw: Any, exit_code: int, nuget: list[Any] | None = None) -> Path:
        output = self.root / "rel000-branch-audit.json"
        rel000.sanitize_audit(
            self.write("rel000-branch-audit-raw.json", raw),
            output,
            True,
            exit_code,
            [
                self.write(f"rel000-branch-nuget-{index}.json", value)
                for index, value in enumerate(nuget or [])
            ]
            or None,
        )
        return output

    def test_pnpm_error_object_fails_closed_with_the_tool_error(self):
        for code, raw in self.PNPM_FAILURES.items():
            with self.subTest(code=code):
                failure = self.assert_reason(
                    "AUDIT_COMMAND_FAILED", lambda: self.sanitize(raw, 1)
                )
                self.assertEqual("rel000-branch-audit-raw.json", failure.details["input"])
                self.assertEqual(code, failure.details["tool_error_code"])
                self.assertIn("rel000-branch-audit-raw.json", failure.message)
                self.assertIn(code, failure.message)
                self.assertIn(failure.details["tool_error_summary"], failure.message)
                self.assertFalse((self.root / "rel000-branch-audit.json").exists())
                rel000.assert_redacted(failure.as_dict())
        timeout = self.assert_reason(
            "AUDIT_COMMAND_FAILED", lambda: self.sanitize(self.PNPM_FAILURES["23"], 1)
        )
        self.assertEqual(
            "The operation was aborted due to timeout", timeout.details["tool_error_summary"]
        )
        endpoint = self.assert_reason(
            "AUDIT_COMMAND_FAILED",
            lambda: self.sanitize(self.PNPM_FAILURES["ERR_PNPM_AUDIT_ENDPOINT_NOT_EXISTS"], 1),
        )
        self.assertEqual(
            "The audit endpoint (at <url>) doesn't exist.",
            endpoint.details["tool_error_summary"],
        )

    def test_error_object_fails_whatever_the_exit_code_or_its_shape(self):
        for raw, exit_code in (
            (self.PNPM_FAILURES["pnpm"], 0),
            ({**self.PNPM_CLEAN, "error": {"code": "pnpm", "message": "fetch failed"}}, 0),
            ({**self.PNPM_ADVISORY, "error": {"code": "pnpm", "message": "fetch failed"}}, 1),
            ({"error": "fetch failed"}, 1),
            ({"error": None}, 1),
        ):
            with self.subTest(raw=raw, exit_code=exit_code):
                self.assert_reason("AUDIT_COMMAND_FAILED", lambda: self.sanitize(raw, exit_code))
        npm_style = self.assert_reason(
            "AUDIT_COMMAND_FAILED",
            lambda: self.sanitize(
                {
                    "error": {
                        "code": "ENOAUDIT",
                        "summary": "Your configured registry does not support audit requests.",
                        "detail": "Try again later.",
                    }
                },
                1,
            ),
        )
        self.assertEqual("ENOAUDIT", npm_style.details["tool_error_code"])
        self.assertEqual(
            "Your configured registry does not support audit requests.",
            npm_style.details["tool_error_summary"],
        )
        unknown = self.assert_reason(
            "AUDIT_COMMAND_FAILED", lambda: self.sanitize({"error": {}}, 1)
        )
        self.assertEqual("UNKNOWN", unknown.details["tool_error_code"])
        self.assertEqual("no summary", unknown.details["tool_error_summary"])

    def test_tool_error_never_carries_credentials_or_registry_urls(self):
        # Token-shaped synthetic values are built at runtime so the secret scan never sees
        # a credential-shaped literal in the source.
        npm_token = "npm" + "_" + "AbCdEf0123456789" * 2 + "AbCd"
        access_key = "AKIA" + "ABCDEFGHIJKLMNOP"
        secrets = (
            "s3cr3t-value",
            npm_token,
            "eyJhbGciOiJIUzI1NiJ9.e30.c2lnbmF0dXJl",
            "registry.example.test",
            "?_authToken",
            "ci-bot@example.com",
            "0f8fad5b-d9cb-469f-a165-70867728950e",
            access_key,
            "\n",
        )
        failure = self.assert_reason(
            "AUDIT_COMMAND_FAILED",
            lambda: self.sanitize(
                {
                    "error": {
                        "code": "E401",
                        "message": (
                            "Unable to authenticate at "
                            "https://ci:s3cr3t-value@registry.example.test/-/npm/v1/security/"
                            "advisories/bulk?_authToken=s3cr3t-value, "
                            "Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.e30.c2lnbmF0dXJl, "
                            "//registry.example.test/:_authToken=s3cr3t-value "
                            f"{npm_token} for ci-bot@example.com "
                            f"request 0f8fad5b-d9cb-469f-a165-70867728950e\nkey {access_key}"
                        ),
                    }
                },
                1,
            ),
        )
        reported = json.dumps(failure.as_dict(), ensure_ascii=False) + str(failure)
        for secret in secrets:
            with self.subTest(secret=secret):
                self.assertNotIn(secret, reported)
        self.assertEqual("E401", failure.details["tool_error_code"])
        self.assertTrue(failure.details["tool_error_summary"].startswith("Unable to authenticate"))
        rel000.assert_redacted(failure.as_dict())
        long_summary = self.assert_reason(
            "AUDIT_COMMAND_FAILED",
            lambda: self.sanitize({"error": {"code": "pnpm", "message": "x " * 400}}, 1),
        )
        self.assertLessEqual(len(long_summary.details["tool_error_summary"]), 240)

    def test_long_opaque_values_are_redacted_with_or_without_digits(self):
        letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ" + "ABCDEFGH"
        lowercase = letters.lower()
        mixed = "QWErtyUIOpasDFGhjkLZXcvbNMqwERtyUI"
        for opaque in (letters, lowercase, mixed, letters + "_" + letters, "AB_" * 12):
            with self.subTest(opaque=opaque):
                failure = self.assert_reason(
                    "AUDIT_COMMAND_FAILED",
                    lambda: self.sanitize(
                        {
                            "error": {
                                "code": opaque,
                                "message": f"Secret rotation required for value {opaque} ahead of audit",
                            }
                        },
                        1,
                    ),
                )
                reported = json.dumps(failure.as_dict(), ensure_ascii=False) + str(failure)
                self.assertNotIn(opaque, reported)
                self.assertEqual("<redacted>", failure.details["tool_error_code"])
                self.assertEqual(
                    "Secret rotation required for value <redacted> ahead of audit",
                    failure.details["tool_error_summary"],
                )
        # A short tool error code and an UPPER_SNAKE code of short words are kept.
        for code in ("ERR_PNPM_AUDIT_ENDPOINT_NOT_EXISTS", "ERR_PNPM_FETCH_401", "ENOAUDIT"):
            with self.subTest(code=code):
                self.assertEqual(
                    code,
                    self.assert_reason(
                        "AUDIT_COMMAND_FAILED",
                        lambda: self.sanitize({"error": {"code": code, "message": "x"}}, 1),
                    ).details["tool_error_code"],
                )

    def test_unrecognised_pnpm_report_fails_closed(self):
        for raw in (
            {},
            {"metadata": self.PNPM_CLEAN["metadata"]},
            {"advisories": []},
            {"advisories": None},
            {"vulnerabilities": None},
            {"advisories": {}, "vulnerabilities": []},
        ):
            with self.subTest(raw=raw):
                failure = self.assert_reason(
                    "AUDIT_REPORT_UNRECOGNIZED", lambda: self.sanitize(raw, 0)
                )
                self.assertEqual("rel000-branch-audit-raw.json", failure.details["input"])

    def test_exit_one_without_a_listed_advisory_fails_closed(self):
        for raw, nuget in (
            (self.PNPM_CLEAN, None),
            ({"vulnerabilities": {}}, None),
            # A modern entry without a GHSA identifier lists no advisory either.
            ({"vulnerabilities": {"left-pad": {"severity": "high", "via": ["left-pad"]}}}, None),
            # The exit code is pnpm's own; a NuGet finding does not explain it.
            (self.PNPM_CLEAN, [self.NUGET_ADVISORY]),
        ):
            with self.subTest(raw=raw, nuget=nuget):
                failure = self.assert_reason(
                    "AUDIT_EXIT_CODE_INCONSISTENT", lambda: self.sanitize(raw, 1, nuget)
                )
                self.assertEqual(1, failure.details["exit_code"])
                self.assertEqual("rel000-branch-audit-raw.json", failure.details["input"])

    def test_real_clean_report_passes(self):
        sanitized = json.loads(self.sanitize(self.PNPM_CLEAN, 0).read_text(encoding="utf-8"))
        self.assertEqual(
            {
                "format_version": "paquetenvia-rel000-audit-v1",
                "command_executed": True,
                "command_exit_code": 0,
                "parse_succeeded": True,
                "totals": {"critical": 0, "high": 0, "moderate": 0, "low": 0, "total": 0},
                "affected_packages": [],
                "advisories": [],
            },
            sanitized,
        )
        with_nuget = json.loads(
            self.sanitize(self.PNPM_CLEAN, 0, [self.NUGET_CLEAN, self.NUGET_CLEAN]).read_text(
                encoding="utf-8"
            )
        )
        self.assertEqual(sanitized, with_nuget)

    def test_real_advisory_report_passes_as_today(self):
        sanitized = json.loads(self.sanitize(self.PNPM_ADVISORY, 1).read_text(encoding="utf-8"))
        self.assertEqual(BracesKnownAdvisoryTests.REAL_DEVELOPMENT_BASE_AUDIT, sanitized)
        with_nuget = json.loads(
            self.sanitize(self.PNPM_ADVISORY, 1, [self.NUGET_ADVISORY, self.NUGET_CLEAN]).read_text(
                encoding="utf-8"
            )
        )
        self.assertEqual(
            {"critical": 0, "high": 2, "moderate": 0, "low": 0, "total": 2}, with_nuget["totals"]
        )
        self.assertEqual(
            ["GHSA-5CRP-9R3C-P9VR", "GHSA-vfj7-8cjw-p6xm"],
            [item["advisory_id"] for item in with_nuget["advisories"]],
        )

    def test_nuget_error_problem_fails_closed(self):
        failure = self.assert_reason(
            "AUDIT_COMMAND_FAILED",
            lambda: self.sanitize(
                self.PNPM_ADVISORY, 1, [self.NUGET_CLEAN, self.NUGET_SOURCE_REJECTED]
            ),
        )
        self.assertEqual("rel000-branch-nuget-1.json", failure.details["input"])
        self.assertEqual("error", failure.details["tool_error_code"])
        self.assertIn("NuGet requires HTTPS sources", failure.details["tool_error_summary"])
        self.assertIn("rel000-branch-nuget-1.json", failure.message)
        self.assertNotIn("127.0.0.1", json.dumps(failure.as_dict()))
        self.assertNotIn(self.NUGET_PROJECT, json.dumps(failure.as_dict()))
        rel000.assert_redacted(failure.as_dict())
        coded = copy.deepcopy(self.NUGET_SOURCE_REJECTED)
        coded["problems"][0]["level"] = "Error"
        coded["problems"][0]["text"] = "error NU1301: Unable to load the service index for source."
        self.assertEqual(
            "NU1301",
            self.assert_reason(
                "AUDIT_COMMAND_FAILED", lambda: self.sanitize(self.PNPM_ADVISORY, 1, [coded])
            ).details["tool_error_code"],
        )
        self.assertFalse((self.root / "rel000-branch-audit.json").exists())

    def test_invalid_nuget_report_fails_closed(self):
        for nuget in (
            [],
            "error: Unable to load the service index for source.",
            {**self.NUGET_CLEAN, "problems": {"level": "error"}},
            {**self.NUGET_CLEAN, "problems": ["error"]},
        ):
            with self.subTest(nuget=nuget):
                self.assert_reason(
                    "AUDIT_PARSE_FAILED", lambda: self.sanitize(self.PNPM_CLEAN, 0, [nuget])
                )
        # Text on stdout (an unreachable feed, exit 1) is not JSON at all.
        text = self.root / "rel000-branch-nuget-text.json"
        text.write_text(
            "error: Unable to load the service index for source.\n", encoding="utf-8"
        )
        self.assert_reason(
            "JSON_INPUT_INVALID",
            lambda: rel000.sanitize_audit(
                self.write("raw.json", self.PNPM_CLEAN), self.root / "out.json", True, 0, [text]
            ),
        )

    def test_cli_exits_non_zero_and_writes_nothing_for_a_failed_audit(self):
        output = self.root / "rel000-base-audit.json"
        argv = [
            "rel000.py",
            "sanitize-audit",
            "--input",
            str(self.write("rel000-base-audit-raw.json", self.PNPM_FAILURES["23"])),
            "--output",
            str(output),
            "--command-executed",
            "--command-exit-code",
            "1",
        ]
        with patch.object(sys, "argv", argv), patch("sys.stderr", new=io.StringIO()) as stderr:
            self.assertEqual(1, rel000.main())
        reported = json.loads(stderr.getvalue())
        self.assertEqual("AUDIT_COMMAND_FAILED", reported["reason_code"])
        self.assertEqual("REL000_TECHNICAL_VALIDATION_FAILED", reported["result"])
        self.assertEqual("rel000-base-audit-raw.json", reported["details"]["input"])
        self.assertFalse(output.exists())
        argv[3] = str(self.write("rel000-base-audit-raw.json", self.PNPM_ADVISORY))
        with patch.object(sys, "argv", argv):
            self.assertEqual(0, rel000.main())
        self.assertEqual(
            BracesKnownAdvisoryTests.REAL_DEVELOPMENT_BASE_AUDIT,
            json.loads(output.read_text(encoding="utf-8")),
        )


if __name__ == "__main__":
    unittest.main(verbosity=2)
