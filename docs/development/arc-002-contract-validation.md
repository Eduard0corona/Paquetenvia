# ARC-002 runtime contract validation

## Purpose and completion gate

ARC-002 executes the v0.6 contracts without adding migrations, application use
cases, API endpoints, a functional Worker, or production persistence. The purge
remediation is locally validated. ARC-002 is `DONE` after all five pull-request
jobs passed in GitHub Actions run `29879390854`.

## Isolated database

The PostgreSQL tests use this immutable image:

```text
postgis/postgis:18-3.6@sha256:b410052c6f0d7d37b83cac1369df144e1c843971155dea3317961001704d0a9d
```

Each run creates and later destroys a fresh `paqueteria_contracts` database with
synthetic credentials and a dynamic host port. It never connects to the
persistent FND-002 database. The fixture verifies the SQL hashes and executes:

1. `docs/normative/v0.6/database/AI-06_SCHEMA.sql`
2. `docs/normative/v0.6/database/AI-18_DATABASE_ROLE_MODEL.sql`

Current verified hashes (they must match `docs/normative/v0.6/MANIFEST.json`
and `CHECKSUMS_SHA256.txt`):

```text
AI-06  f91b2e0d45fc73a6800abbb2077f25affc05b5bd0a86e7a5d6dd37676e902335
AI-18  d12b92998d8996e8d8fab48c9481f000e756ab3f20289e04b67ed654a8b93d0d
```

The original ARC-002 run validated the earlier revisions (AI-06 `c7681336…`,
AI-18 `7b4d2638…`); see `arc-002-validation-report.md`. Both files changed
later: RTM-002 resynchronization cursors (2026-07-24, commit `4738861`) and
LIF-001/ADR-034 for AI-18 (2026-09-26, PR #83).

The fixture requires PostgreSQL major version 18 and PostGIS 3.6. Runtime connections are non-superuser logins with only their
intended `paqueteria_app` or `paqueteria_worker` membership.

## Admin DDL that drops a privileged role (X35)

Five tests roll the database back to an installation that predates a privileged role: `DROP OWNED BY` the executor,
then `DROP TABLE` of its lane's tables (`OrderAutoClose`, `ClaimWindowFinalization`, `OperationalCleanup`,
`BffSessionStore`, and `MasterDataLoader` on its isolated database). On PR #413 (job 161090228951) the `OrderAutoClose`
one failed once with `40P01 deadlock detected` and passed on re-run.

**Cause.** Autovacuum, not a session left behind by another test. `DROP OWNED BY` revokes the role's grants by
rewriting the `pg_class` row of every table it holds a privilege on; for the auto-close executor that is `orders.orders`
(a column grant). On PostgreSQL 18, the fixture's version, VACUUM and ANALYZE, autovacuum included, wait for that
transaction before they write the table's statistics, and they keep SHARE UPDATE EXCLUSIVE on the table while they
wait. The next statement, `DROP TABLE orders.order_transition_reasons`, needs ACCESS EXCLUSIVE on `orders.orders`
because of its foreign key, so it waits for the autovacuum. After `deadlock_timeout` (1 s) PostgreSQL breaks the cycle by failing the DDL. It needs an
autovacuum of `orders.orders` in progress at that moment, which is why it is rare. The failed test took 1.13 s: its
setup plus that 1 s.

**Evidence.** A temporary harness (not committed) forced autovacuum onto `orders.orders` and ran the unchanged DDL while
it was in progress. 48 of 60 runs failed. The server log named `DROP TABLE orders.order_transition_reasons` waiting for
AccessExclusiveLock, and `autovacuum: VACUUM ANALYZE orders.orders` waiting for ShareLock on its transaction. Through the
helper below, 0 of 60 failed. A full local run checked after every contract test for other client sessions running, in
a transaction or holding locks, and found none in 805 tests.

**Fix and guard.** These tests run the DDL through `PrivilegedRoleRollback.ExecuteAsync`
(`tests/Paqueteria.ContractTests/PostgreSql/Fixtures/PrivilegedRoleRollback.cs`). In the same transaction it first takes
ACCESS EXCLUSIVE on every table the role holds a privilege on. An autovacuum that holds one of them has not waited for
this transaction yet, so it finishes or PostgreSQL cancels it; none can start before the commit. Before that, the helper
fails with `X35_LEFTOVER_SESSIONS` if another client session of the database is running, in a transaction or holding
locks. The message carries counts, states, the statement's first keyword and the locked relations, never statement
text or parameters. `PrivilegedRoleRollbackGuardTests` fails when a contract test writes `DROP OWNED BY` outside the
helper. The same rule applies to any admin DDL that changes a table's grants and later takes a stronger lock on that
table in the same transaction: lock the table first.

## Purge contract

The real branches of `security.purge_outbox` and
`security.purge_location_outbox` select a bounded, deterministic terminal set
without row locks, then delete only rows whose target-table ID, terminal state,
and corresponding cutoff still match. Dry-run remains read-only.

This preserves ADR-030's least-privilege decision:

- maintenance remains `NOLOGIN BYPASSRLS` with `SELECT, DELETE` only on both
  outbox tables;
- maintenance has no `UPDATE` and no access outside the two lanes;
- Worker has no direct table access and invokes purge only through `EXECUTE`;
- maintenance cannot claim, settle, requeue, or modify lifecycle states.

Runtime coverage requires both lanes to delete old `PROCESSED` and `DEAD` rows,
honor `p_batch_size`, return exact counts, preserve recent terminal and active
`PENDING`, `RETRY`, and `PROCESSING` rows, reject unsafe cutoffs, and return zero
after the eligible set has been exhausted.

The concurrent test opens two real connections and starts both purge calls over
the same eligible set. Calls have command and cancellation timeouts plus row and
container diagnostics. The combined return count must equal the rows actually
removed, active rows must remain, and no idle transaction or lock may survive.
A brief wait is acceptable; deadlock, double counting, and indefinite waiting
are failures.

## Other executable coverage

The suite also checks the exact 72-file canonical inventory, OpenAPI references,
bootstrap catalogs, extensions, ownership and grants, forced RLS and tenant
isolation, provisioning rollback, outbox claim/settle/requeue behavior, tracking
vectors and fail-closed projections, acceptance evidence, money constraints,
snapshots, and the public status mapping.

## Commands

```powershell
dotnet restore --locked-mode
dotnet test .\tests\Paqueteria.ContractTests\Paqueteria.ContractTests.csproj
```

CI partitions the project into:

```powershell
dotnet test .\tests\Paqueteria.ContractTests\Paqueteria.ContractTests.csproj --filter "Category!=PostgreSqlContract"
dotnet test .\tests\Paqueteria.ContractTests\Paqueteria.ContractTests.csproj --filter "Category=PostgreSqlContract"
```

An explicit local diagnostic escape hatch exists for a workstation without
Docker:

```powershell
$env:PAQUETERIA_SKIP_POSTGRES_CONTRACT_TESTS = "true"
```

A skipped database test is not successful ARC-002 validation, and CI never sets
that variable.

## FND-002 boundary and upgrade note

Compose uses the same immutable PostgreSQL 18/PostGIS 3.6 image and mounts its
named volume at `/var/lib/postgresql`, the PostgreSQL 18 layout. `Down` preserves
the volume and `Reset -Force` removes it. A volume initialized by PostgreSQL 17
must be reset or upgraded deliberately before the PostgreSQL 18 container can
start. No data migration is performed by this task.

AI-06 and AI-18 are never applied to that persistent FND-002 database. The
Compose init script only creates PostGIS in `public` and pgcrypto in
`extensions`.

## Scope and dependency risk

SEC-001, SEC-002, TEN-001, DBA-001, business behavior, providers, migrations,
and persistent API/Worker integration remain out of scope. The inherited sharp
advisory `GHSA-f88m-g3jw-g9cj` is tracked separately; this remediation does not
force an incompatible override or disable `pnpm audit`.
