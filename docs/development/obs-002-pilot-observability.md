# OBS-002: pilot observability (logs, alerts, workbook)

Backlog item **OBS-002** (`AI-08_BACKLOG.yaml`, AI08-PILOT-ITEMS): centralized logs, metrics and alerts
for API, Worker and outbox lanes. Acceptance criteria:

1. alerts on outbox lag, DEAD growth, retention failures and readiness degradation;
2. no PII, tokens or payloads in telemetry dimensions;
3. dashboards cover request errors by status class and Worker job outcomes;
4. required test: telemetry dimension allowlist.

No NuGet or npm package was added. The design uses what the pilot already has: JSON console logs
(`AddJsonConsole`) that Container Apps sends to the Log Analytics workspace of `platform.bicep`.
The alerts are Azure Monitor log search alerts (`Microsoft.Insights/scheduledQueryRules`) over those
logs. The .NET `Meter` instruments stay as they are; nothing exports them in the pilot (that would need
an OpenTelemetry exporter package), so the alerts read structured log events instead.

## Structured events

All three events are written with a fixed `EventId`. Every property is a fixed lane, job or outcome
name, a status class or a count. The allowlist is `TelemetryDimensions.Allowed`
(`src/BuildingBlocks/Paqueteria.Infrastructure/Observability/TelemetryDimensions.cs`).

| EventId | Name | Written by | Properties | Frequency |
| --- | --- | --- | --- | --- |
| 4601 | `OutboxLaneSummary` | `OutboxLaneMonitor`, driven by each dispatcher loop | `Lane`, `Claimed`, `Processed`, `Retry`, `Dead`, `LoopFailures`, `MaxClaimAgeMs`, `WindowSeconds` | one per lane per minute, also when idle (heartbeat); `Warning` when `Dead` or `LoopFailures` > 0 |
| 4602 | `ScheduledJobCycle` | `PeriodicJobScheduler` (ADR-034) | `Job`, `Outcome` (`success`/`failure`), `DurationMs` | one per job cycle; `Error` on failure |
| 4603 | `HttpStatusSummary` | `HttpStatusReporter` in the API | `Total`, `Status2xx`, `Status3xx`, `Status4xx`, `Status5xx`, `WindowSeconds` | one per minute with at least one response; `Warning` when 5xx > 0 |
| 4004 | `OutboxRetentionLaneCompleted` (existing, OPS-004) | `OutboxRetentionService` | `Lane`, `Outcome` (`success`/`failure`/`cancelled`), counts and cutoffs | one per retention lane run (every 15 min) |

Lanes (`OutboxLanes`, anything else throws): `notifications` and `dispatch` (Worker),
`realtime_business` and `realtime_location` (API, GATE-013 in-process SignalR dispatcher).

Settlement mapping, taken from the AI-06 functions each lane calls under `lease_token`:

| Lane | `Processed` | `Retry` | `Dead` |
| --- | --- | --- | --- |
| notifications | `SUCCESS`; source expanded or without recipients | `TRANSIENT`, `AMBIGUOUS` | `DEAD` settle, `PERMANENT`, `MAX_ATTEMPTS`, template errors on a source row |
| dispatch | reaction settled `PROCESSED` (not `LeaseLost`) | reaction failed, attempts left | invalid payload, attempts exhausted |
| realtime_* | settle `PROCESSED` | settle `RETRY` | settle `DEAD` |

A settle that lost its lease is not counted.

The JSON console line looks like this (checked with the .NET 10 `JsonConsoleFormatter`):

```json
{"EventId":4601,"LogLevel":"Information","Category":"Paqueteria.Infrastructure.Observability.OutboxLaneMonitor","Message":"Outbox lane notifications summary: ...","State":{"Lane":"notifications","Claimed":3,"MaxClaimAgeMs":90000,...}}
```

The KQL reads it as `parse_json(Log_s)`, then `e.EventId` and `e.State.<Property>`.

Since OBS-003 PR 1 (`obs-003-w3c-correlation.md`), every line written inside a request or a Worker cycle also
carries `State.TraceId`, the random 32-hex W3C trace id. It is not a telemetry dimension: no alert or workbook reads
it, and `TelemetryDimensions.Allowed` does not include it. The lane summary (4601) and the HTTP summary (4603) run
outside any trace and never carry it. A scheduled job cycle (4602) carries the id of its own cycle.

One alert also reads one line without an event id (`PRIVACY-RETENTION-ALARM-2026-12-27`, below): the cycle line of the
`privacy.retention` job (AI-08 OPS-006). Its outcome `capped` appears on no other line, because a capped cycle is not
a failure and its 4602 line says `success`. The rule matches it by its logger category and `State.Outcome`, never by
message text. Checked with the .NET 10 `JsonConsoleFormatter` behind the OBS-003 logger factory
(`PrivacyRetentionAlertTests`):

```json
{"EventId":0,"LogLevel":"Information","Category":"Paqueteria.Infrastructure.Privacy.Retention.PrivacyRetentionJob","Message":"Privacy retention cycle capped (dry run False): ...","State":{"Outcome":"capped","DryRun":false,"Due":3,"Upcoming":0,"Erased":2,"Skipped":0,"Failed":0,"Visited":1,...}}
```

It carries counts and fixed names only, and the job never enters an organization context, so it never carries the
pseudonym or the role kind.

Since OBS-003 PR 6 (`obs-003-appinsights-export.md`), the API's lines inside a request with a selected organization
also carry `State.OrganizationPseudonym` and `State.ActorRoleKind`. Neither is a telemetry dimension: the OBS-002
events (4601–4604) are written outside requests, and no alert or workbook query reads them (guard P21 and
`ObservabilityArchitectureTests`).

### Outbox lag: what is measured and what is not

Invariant 3 forbids a direct `SELECT` on the outbox from runtime. No existing SECURITY DEFINER or
maintenance function returns the backlog size or the oldest pending age:
- the claim, settle and requeue functions return only the rows they lease;
- the OPS-004 purge function (and its DEAD-only dry-run probe) counts only `PROCESSED`/`DEAD` rows
  past their retention cutoff.

No SQL was added for this. Lag is measured cheaply from what the claim functions already return:

- **`MaxClaimAgeMs`** is `now - min(available_at)` over each claimed batch. It is the time the oldest
  ready message waited before a dispatcher took it. A retry's backoff is not counted as lag, because
  `available_at` is the retry time. The Dispatch store now also reads `available_at` from the
  `claim_dispatch_outbox` result row, which was already `RETURNING o.*`. `now` is read when the claim
  returns, so the age includes the dispatcher's wait between claims: on all four lanes (realtime
  business and location, Worker Notifications and Dispatch), the SCL-007 adaptive idle wait of up to
  1 s (`docs/development/scl-007-adaptive-outbox-wait.md`).
- **A stalled lane** writes no `OutboxLaneSummary`. The summary is driven by the dispatcher loop, so a
  blocked loop stops its heartbeat instead of reporting zeros.
- **`LoopFailures`** counts loop iterations that failed, for example because the database is
  unreachable.

**Not measured:** the size of a backlog that no dispatcher is claiming, and the age of messages that
no dispatcher can claim. A lane that stops claiming is still caught as a stall (no summary) or through
readiness (probe failures). An exact backlog gauge needs a new maintenance function in AI-06/AI-18,
for example `maintenance.outbox_lane_stats()` returning counts and the oldest `available_at` per
status. That is a normative change and needs an owner decision; it is not part of this change.

### What the API counts

`app.UseHttpStatusTelemetry()` is the first middleware, so it sees the final status code, including
the 500 written by the exception handler. An exception that escapes it counts as 5xx. A request the
client abandoned is not counted. `/health/*` is platform probe traffic and is excluded. 1xx (a
WebSocket upgrade that ended) counts as 2xx. Only the status class is recorded: never the path,
query, route values, headers, user or tenant.

## Alerts (`deploy/azure/pilot/observability.bicep`, stage 5)

Every rule queries the pilot workspace. Each is stateful (`autoMitigate`), so it notifies once when it
fires and once when it resolves. All rules notify the action group `ag-pv-pilot-ops`, whose only
receiver is an e-mail: the parameter `alertEmailAddress`, which has no default. The owner sets it in
`deploy/azure/pilot/observability.parameters.json`, which holds `OWNER_DECISION_REQUIRED` until then.
Both the provenance job and stage 5 of the workflow stop with `STOP_FOR_OWNER_DECISION` while the
placeholder is still there (`env001_pilot_guards.py observability-check`).

| Rule | Condition (defaults are template parameters) | Frequency / window | Severity |
| --- | --- | --- | --- |
| `sqr-pv-pilot-outbox-lag` | per lane: no summary in the window, or `max(MaxClaimAgeMs)` > 300 s (`outboxLagThresholdSeconds`), or ≥ 10 loop failures | 15 min / 15 min | 2 |
| `sqr-pv-pilot-outbox-dead` | any lane with `sum(Dead)` > 0 | 15 min / 15 min | 2 |
| `sqr-pv-pilot-job-failure` | any 4004 or 4602 `failure`, or no successful 4004 retention lane result in the hour | 15 min / 1 h | 2 |
| `sqr-pv-pilot-privacy-retention` | no 4602 line of job `privacy.retention` in the window (success or failure: a failed cycle already fires `sqr-pv-pilot-job-failure`), or any cycle line of that job with outcome `capped` | 15 min / 3 h | 2 |
| `sqr-pv-pilot-idempotency-purge` | no 4602 line of job `operations.cleanup.idempotency-keys` with outcome `success` in the window (the result also counts every cycle, so `Cycles` 0 is absence and `Cycles` > 0 with `Successes` 0 is failing cycles) | 15 min / 1 h | 2 |
| `sqr-pv-pilot-readiness` | per app (API, Worker, Web) ≥ 3 (`readinessEventThreshold`) `ProbeFailed`, crash/back-off, `ContainerTerminated` or `ReplicaUnhealthy` system events, or probe warnings | 15 min / 15 min | 1 |
| `sqr-pv-pilot-api-5xx` | ≥ 5 (`http5xxMinimumCount`) 5xx responses that are also ≥ 5 % (`http5xxPercentThreshold`) of all responses | 15 min / 15 min | 2 |

The KQL of every rule and workbook tile was parsed and type-checked offline with
`Microsoft.Azure.Kusto.Language` against the `ContainerAppConsoleLogs_CL` / `ContainerAppSystemLogs_CL`
columns (the privacy retention and idempotency purge rules with version 12.4.1). That checks syntax and types only: it does not show that the
workspace receives the lines in that shape. `skipQueryValidation` is set because those tables appear only after the
first container log.

### Privacy retention rule (`PRIVACY-RETENTION-ALARM-2026-12-27`)

Owner answer X30, «Agregar la alarma (Recommended)»: the pilot warns, through the same e-mail, when the automatic
erasure finishes no cycle in 3 hours or a cycle ends capped, before count-only mode is switched off. Before it, nothing
warned when `privacy.retention` stopped running (the job-failure rule watches failed cycles and OPS-004 only) or when a
cycle left records past its cap, so data could outlive the 90 days unnoticed. The cap is 10 batches per organization
and step each hour. A batch is 200 locations (`locations_contacts`), 200 quotes (`pricing_quote_fingerprints`), 200
orders with all their due incidents or reasons (`incidents_descriptions`, `orders_transition_reasons`), or 20 orders
with all their photos (`custody_proof_objects`).

- **Its own rule, not part of `sqr-pv-pilot-job-failure`.** The 3-hour window would otherwise stretch that rule's
  one-hour window (a single failure would keep it fired for 3 hours, and OPS-004 would get 3 hours without success
  instead of one), or need a second time filter inside the query. And the rules are stateful: while job-failure is
  fired, for example by `DRY_RUN_RECORDS_DUE` every hour in count-only mode, a new condition of the same rule sends no
  e-mail. A separate rule warns on its own. It costs 0.55 USD per month more (cost below).
- **What counts as a cycle.** Any 4602 line of the job that reached the workspace, `success` or `failure`: a failed
  cycle already fires the job-failure rule, so this rule is about cycles that stop arriving. A cycle that hangs writes
  no 4602 line and counts as none. On its own, an absence does not prove that the job stopped: its lines may not have
  been ingested (for example, the daily cap was reached).
- **Capped.** The job's own cycle line (above). In count-only mode no step caps (it only counts), so this part can only
  fire after dry run is switched off; the first cycles after the switch may cap while they erase the backlog. The rule
  resolves once its window holds a 4602 line and no capped line, which does not prove the backlog drained: the runbook
  (§3) checks a healthy cycle and its current counts instead.
- **What it is not.** It warns of absence and of capped cycles only. It is not a near-expiry alarm (the `upcoming`
  counts and the runbook's deadline are) and not proof that the job runs in Azure. Still pending, not done: a controlled
  rehearsal in the pilot of the query, the e-mail and the runbook's commands, and a recovery from a real backlog after
  the switch.
- **While the job is off.** The rule expects a cycle every hour, so it exists exactly while the Worker runs the job:
  guard P21 requires it when `PrivacyRetention__Enabled` is `true` on the Worker (pinned by P19) and refuses it
  otherwise. The change that pauses the job removes the rule from the template, and the rule already deployed is deleted
  by hand, because an incremental deployment does not delete it (`borrados-automaticos-modo-conteo.md`, §7).
- **Fresh deployment.** Stage 4 starts the Worker before stage 5 creates the rule, and the job runs its first cycle as
  the Worker starts. If that 4602 line has not reached the workspace at the first evaluation, the rule fires once and
  resolves at the next one. A redeployment keeps the workspace, so earlier cycles stay in the window.
- **Cost.** 0.55 USD per month more. The owner approved it on 2026-12-27 (X31, «Aprobar 0.55 USD al mes
  (Recommended)»), as a rule of its own; it is billed only once deployed.

### Idempotency purge rule (`IDEMPOTENCY-PURGE-ALARM-2026-12-27`)

Owner answers X32, «Pruebas y aviso (Recommended)», and X33, «Regla propia, 0.55 USD al mes (Recommended)»: the pilot
warns, through the same e-mail, when the OPS-003 idempotency key purge finishes no successful cycle in one hour. Three
scopes keep an unkeyed SHA-256 of a request that includes typed text in `platform.idempotency_keys` (the ORD-002
transition reason, the INC-001 resolution reason and the incident description). The purge deletes them once they have
expired and are older than 72 hours. With a healthy job and enough capacity that is about 72 hours and 15 minutes after
the request; it is the expected timing, not a guaranteed maximum (`ops-003-operational-cleanup.md`).

- **Its own rule.** Not part of `sqr-pv-pilot-job-failure`, which in count-only mode may already be fired by
  `DRY_RUN_RECORDS_DUE`. Not part of `sqr-pv-pilot-privacy-retention` either: that rule stays fired while privacy
  cycles end capped right after the switch to real erasure, so a stateful rule already fired by one cause would send no
  e-mail for the purge (and the reverse), and it is removed or disabled when `privacy.retention` stops. Neither the X30
  rule nor how `privacy.retention` is stopped changes.
- **What counts.** Only a `success` 4602 line of the purge. A cycle that keeps failing deletes nothing after its failed
  batch, so it fires too. A cycle that finds nothing to delete writes only its 4602 line, which is why the rule reads
  that line and no job line. `Cycles` counts every finished cycle: 0 means none reached the workspace, which on its own
  does not prove the purge stopped (its lines may not have been ingested); more than 0 with `Successes` 0 means every
  cycle failed.
- **Window.** One hour is four 15-minute cycles, with margin for a cycle's duration (at most 10 batches of up to 30
  seconds) and for ingestion delay, against the 72-hour floor. Still to verify in the pilot.
- **What it is not.** Not proof that the purge drained: a `success` cycle may end capped and leave the rest for the next
  one, and a resolved alert does not prove there is no backlog. A failed cycle may have deleted batches it committed
  first, while it reports 0 rows. The runbook checks eligible counts for a backlog.
- **While the purge is off.** The rule exists exactly while the Worker runs the purge: guard P21 requires it when
  `OperationalCleanup__IdempotencyKeys__Enabled` is `true` on the Worker (pinned by P19) and refuses it otherwise.
- **Fresh deployment.** As for the privacy retention rule, the first evaluation may come before the first 4602 line
  reaches the workspace; the rule then fires once and resolves at the next evaluation.
- **Cost.** 0.55 USD per month more, approved by the owner on 2026-12-27 (X33), billed only once deployed.

## Workbook

`Paqueteria pilot operations (OBS-002)` (`Microsoft.Insights/workbooks`, free), on the pilot workspace:

- API responses by status class (2xx/3xx/4xx/5xx per 15 min, 24 h);
- Worker job outcomes (cycles per job and outcome, retention per lane, 24 h);
- outbox lanes (claimed, processed, retry, dead, loop failures, max claim age, last summary);
- probe failures and restarts (7 days).

## Cost (PILOT-BUDGET-100USD, PILOT-BUDGET-ACCEPT-98-108)

Prices come from the Azure Retail Prices API for `mexicocentral` on 2026-09-28. A log search alert
costs, per rule and month, 0.55 USD at a 15-minute frequency, 1.10 USD at 10 minutes and 1.65 USD at
5 minutes.

| Item | USD/month |
| --- | --- |
| 7 rules at 15 min (readiness included, OBS-002-ALERTS-15MIN-COST-2026-10-02; privacy retention, PRIVACY-RETENTION-ALARM-2026-12-27; idempotency purge, IDEMPOTENCY-PURGE-ALARM-2026-12-27) | 3.85 |
| Action group e-mails (first 1,000 per month free) | 0.00 |
| Workbook | 0.00 |
| New log lines: about 10,000 short lines per day (4 lanes × 1,440 heartbeats, about 3,400 job cycles, at most 1,440 HTTP summaries), roughly 10–15 MB/day or 0.3–0.45 GB/month | 0.00 inside the 5 GB free tier; at most about 1.10 if the workspace is already past it |
| **Added total** | **≈ 3.85 (typical)** |

The pilot estimate moves from about 98 to about **102 USD typical**. At the log cap it moves from
about 108 to about **112 USD**, because the 0.3 GB/day cap bounds the extra logs (about 101 and 111 with six rules). Guard P21 fails if
the rules, with the six SCL-007 metric alert series at 0.10 USD each, would cost more than 5 USD per month: the seven
log rules and the six series are at most 4.45 USD (3.35 before the privacy retention rule, 3.90 before the idempotency
purge rule). The owner approved the 0.55 USD of the privacy retention rule on 2026-12-27
(`PRIVACY-RETENTION-ALARM-2026-12-27`, X31, «Aprobar 0.55 USD al mes (Recommended)») and the 0.55 USD of the
idempotency purge rule the same day (`IDEMPOTENCY-PURGE-ALARM-2026-12-27`, X33, «Regla propia, 0.55 USD al mes
(Recommended)»).

The owner accepted this extra cost on 2026-10-02 (`OBS-002-ALERTS-15MIN-COST-2026-10-02`, literal
"Sí, revisar cada 15 min"). The readiness rule, first proposed every 5 minutes over 10 minutes, now
runs every 15 minutes over a 15-minute window like the other four rules: Azure requires a window at
least as long as the frequency, and guard P21 enforces the same. The detection delay of a readiness
degradation grows from at most about 5 to at most about 15 minutes; the threshold stays at 3 events
per app in the window. The alert e-mail is still pending from the owner.

## Tests

- `tests/Paqueteria.ArchitectureTests/ObservabilityArchitectureTests.cs`: the telemetry dimension
  allowlist.
  - Every log template on the Worker and outbox paths uses only allowlisted properties, with no
    interpolated messages.
  - Metric tags are allowlisted.
  - The OBS-002 events carry exactly `TelemetryDimensions.Allowed`, and no allowlisted name looks
    like an identifier or personal field.
  - The observability code never touches the database.
  - The alert queries read only allowlisted `State` properties and the four event ids, plus the logger category
    of the one privacy retention line, and that line is written outside any organization context.
  - The API wraps the exception handler.
- `tests/Paqueteria.UnitTests/Operations/Obs002TelemetryTests.cs` checks:
  - the lane summary window, counts, claim age and reset;
  - rejection of unknown lanes;
  - HTTP status classes, and that an empty window writes nothing;
  - one scheduler event per cycle, without the exception text;
  - the notification outcome to settlement mapping.
- `tests/Paqueteria.UnitTests/Privacy/PrivacyRetentionAlertTests.cs` runs a capped `privacy.retention` cycle under the
  scheduler, formats it with the JSON console formatter behind the OBS-003 logger factory, and checks the category,
  event ids, outcomes and job name the privacy retention rule matches.
- `tests/Paqueteria.UnitTests/Custody/IdempotencyPurgeAlertTests.cs` runs the real purge job under the scheduler, a
  cycle that finds nothing and one that fails, formats them the same way, and checks the event id, job name and
  outcomes the idempotency purge rule matches, that the quiet cycle writes only its 4602 line, and what the query counts.
- `tests/Paqueteria.ContractTests/PostgreSql/OperationalCleanupReasonFingerprintPostgreSqlContractTests.cs` (X32)
  proves in PostgreSQL that the purge deletes the expired rows that hold those fingerprints and that the scheduler
  writes the 4602 line the rule reads.
- `tools/azr-001/test_env001_pilot_guards.py`:
  - `observability-check` (the placeholder blocks deployment; the file allows one e-mail address and
    the documented thresholds only);
  - P00 now expects five templates, and P01 accepts only the three `Microsoft.Insights` types used;
  - P21 fails closed on a default e-mail, a non-e-mail receiver, a 1-minute frequency, rules over
    5 USD, a window shorter than its frequency, a dropped rule, a non-allowlisted property or table,
    a stateless rule, or a workflow that skips the parameter check;
  - P21 fails closed when the privacy retention rule changes its 3-hour window, another job, the logger category, the
    capped outcome or either condition, when it is missing while the Worker runs the job, or when it stays after the
    job is paused;
  - P21 fails closed when the idempotency purge rule changes its 1-hour window, reads another app or job, counts
    failures or any cycle as successes, fires only when cycles ran, is missing while the Worker runs the purge, or
    stays after the purge is paused.

## Verified here vs. pending

- **Verified without Azure:**
  - pinned Bicep v0.47.16 build and lint with no diagnostics;
  - guards P00–P21 pass;
  - offline KQL parse and type check;
  - the JSON console shape;
  - unit and architecture tests.
- **Unverified until the first deployment with stage 5:**
  - ARM acceptance of the three `Microsoft.Insights` resources;
  - that Container Apps writes the JSON line unchanged into `Log_s`;
  - the exact `Reason_s` values of `ContainerAppSystemLogs_CL` for probe failures and restarts;
  - that a deployment's own revision restart stays under the readiness threshold.

  After the first run, check each rule's query in Log Analytics and adjust the thresholds in
  `observability.parameters.json` if needed.

## Rollback

- **Alerts:** delete the stage 5 resources with
  `az monitor scheduled-query delete`, `az monitor action-group delete` and
  `az resource delete --resource-type Microsoft.Insights/workbooks`, or leave them disabled. Removing
  stage 5 from the workflow also requires reverting the P00/P21 guard changes.
- **Code:** revert the commit. The new log events are additive, no schema or contract changed, and
  the only behavioral change is the `PeriodicJobScheduler` failure line: event 4602 with
  `Outcome=failure` replaces the previous `CYCLE_FAILURE` message.
