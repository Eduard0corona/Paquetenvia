# ENV-001 pilot environment on Azure

ENV-001 (`docs/normative/v0.6/specs/AI-08_BACKLOG.yaml`) is the pilot **with real people**
(`PILOT-REAL-PEOPLE`). It is separate from the AZR-001 DEV-SYNTHETIC environment. AZR-001 and
AZR-001-DEC-001 (synthetic data only, public PostgreSQL) do not apply here, and none of the AZR-001
files (`deploy/azure/*.bicep`, `deploy-core.ps1`, `deploy-azure-dev.yml`) or guards were changed.

| Piece | Location |
|---|---|
| Templates | `deploy/azure/pilot/{security,platform,jobs,apps,observability}.bicep` |
| Pilot-only images | `deploy/azure/pilot/Dockerfile.db-ops` (migrator only, plus the repository files it reads before every command: `Paqueteria.sln`, the baseline manifest, AI-06, AI-18, `src/Modules` and the two migration directories under `src/BuildingBlocks/Paqueteria.Infrastructure`), `deploy/azure/pilot/Dockerfile.web` (AUTH-001 BFF build) |
| API and Worker images | `deploy/azure/Dockerfile.api`, `deploy/azure/Dockerfile.worker` (shared; run as the non-root `app` user, `USER $APP_UID`) |
| Business settings reviewed by the owner | `deploy/azure/pilot/apps.settings.json` |
| OBS-002 alert e-mail (owner) | `deploy/azure/pilot/observability.parameters.json` |
| Accepted terms and privacy versions and the privacy notice address for the web (owner, UI-001, TRK-PRIVACY-NOTICE-LINK-2026-12-24) | `deploy/azure/pilot/web.parameters.json` |
| Deployment workflow | `.github/workflows/deploy-azure-pilot.yml` (`workflow_dispatch`, GitHub Environment `azure-pilot`) |
| Static guards | `tools/azr-001/env001_pilot_guards.py` (29 guards) and `test_env001_pilot_guards.py` |
| Restore drill and real restore | `deploy/azure/pilot/restore-drill.sh` (§6.4) |
| One-time bootstrap (owner) | [`bootstrap.md`](bootstrap.md) |

Nothing in this directory has been deployed yet. There was no Azure access while writing it. Section 9
lists what could only be checked statically.

## 1. Owner decisions and where they are implemented

| Decision (decision-log, 2026-09-27) | Implementation |
|---|---|
| PILOT-REAL-PEOPLE | Separate templates, workflow, GitHub Environment, identities and guards. The workloads run as `Production` with `PAQUETERIA_DEPLOYMENT_CLASS=PILOT_REAL_PEOPLE`. |
| PILOT-DOMAIN-PRODUCTION | `paquetenvia.com` apex, AuthCenter client `paquetenvia-web-prod`, `AuthCenter__PublicOrigin=https://paquetenvia.com` |
| PILOT-DB-PRIVATE-NETWORK | VNet `10.60.0.0/22`. PostgreSQL uses private access (delegated `/28` + private DNS zone, `publicNetworkAccess=Disabled`, no firewall rules). The Container Apps environment (Consumption workload profile) is injected into a delegated `/23`. |
| PILOT-BUDGET-100USD | `budget-pv-pilot` (100 USD per month; alerts at actual 80 %, actual 100 % and forecast 100 %). Log Analytics is capped at 0.3 GB/day. The cost table is in §5. |
| AZURE-DEPLOY-VIA-WORKFLOW | Single `workflow_dispatch` workflow using OIDC, with the 13/13 Foundation provenance gate (AZR-001 §27 `deploy-gate` reused unchanged) |
| PILOT-SAME-ORIGIN-ROUTING | Container Apps rule-based routing (§3) |
| ADP-001-POD-BLOB-DEFENDER | Storage account (Entra-only, no anonymous or shared-key access), private container `proofs`, Defender for Storage on-upload malware scanning, RBAC from the ADP-001 table |
| ADP-001-PHOTO-SOFT-DELETE-30D-2026-10-20 | Blob and container soft delete 30 days on the proof storage, versioning off: a deleted or overwritten photo can be recovered for 30 days (§6.4, guard P12) |
| OPS-002-RESTORE-FOLLOWS-SERVER-2026-10-20 | The PostgreSQL server is one setting, the `azure-pilot` variable `PILOT_POSTGRES_SERVER_NAME` (empty = the first server). After a real restore the owner sets it to the restored server and re-runs the workflow; migrations, API, Worker, alerts and drills follow it, and the original server stays untouched with its backups until the owner deletes it (§6.4, guard P25) |
| ENV-001-ROLLBACK-REUSES-IMAGE-2026-10-21 | An image is built once per commit: when `paquetenvia-<image>:<tested_git_sha>` is already in the registry, the run reuses its digest and builds and pushes nothing, so a rollback deploys the same bytes. The tag is locked after its first push, so the registry refuses a push over it. The bases (.NET, Node) stay unpinned: a new commit gets a new build with their patches (§6.2, §6.3, guard P27) |
| GATE-010-VEHICLE-ELIGIBILITY-PILOT-2026-10-20 | The driver eligibility rules per vehicle type (per-order capacity and required documents) in `apps.settings.json` (§4 "Driver eligibility rules"); GATE-010 stays open |
| ADP-001-PII-KEYVAULT-ENVELOPE | Key Vault RSA-3072 `pii-kek` (wrap/unwrap only). The API alone has *Key Vault Crypto Service Encryption User* on it. |
| SCL-001 / ENV-001 Data Protection KEK | Key Vault RSA-3072 `dataprotection-kek`. API and Worker have *Crypto Service Encryption User*, and the workloads get `DataProtection__KeyEncryption__*`. |
| GATE-013 | API and Worker run with `minReplicas = maxReplicas = 1`, SignalR `InProcess`, no Redis and no Azure SignalR Service (guard P08) |

The ENV-001 acceptance criterion "no pilot deployment without GATE-007 and GATE-012 resolved or
explicitly scoped by the project owner" is enforced by the workflow. The environment variables
`PILOT_GATE_007_DECISION` and `PILOT_GATE_012_DECISION` (for example `GATE-012-PILOT-SCOPE`:
Mexico Central only, 14-day PITR, no geo-redundant backup, Log Analytics 30 days with a daily cap)
must each equal the ID of **exactly one** row in the `decision-log.md` table of the deployed tree.
That row's ID must start with `GATE-007-` / `GATE-012-` and its Type must be exactly
`Gate resolution` or `Gate scoping`. `env001_pilot_guards.py gate-decision` parses the table,
splitting only on unescaped `|`.

GATE-007 is resolved by `GATE-007-PRIVACY-NOTICE-2026-12-11` (Type `Gate resolution`, 2026-12-11: the owner approved
the privacy notice `docs/legal/aviso-de-privacidad.md`, version 2026-12-11), so the owner sets
`PILOT_GATE_007_DECISION=GATE-007-PRIVACY-NOTICE-2026-12-11`;
`env001_pilot_guards.py gate-decision --gate 007 --decision-id GATE-007-PRIVACY-NOTICE-2026-12-11` prints
`ENV001_GATE_007=PASS GATE-007-PRIVACY-NOTICE-2026-12-11`. The notice describes the pilot as it runs: driver location (DRV-003), driver documents
(DRV-DOC-001), the masked call bridge (VOICE-001), recipient notices (NTF) and provider geocoding stay off, and enabling
any of them needs a new notice version and its own decision-log row. Before real PII the owner fills the controller
data and the URL in the notice, publishes it at that URL, sets `PAQUETERIA_PRIVACY_VERSION` to `2026-12-11` and sets
`PAQUETERIA_PRIVACY_NOTICE_URL` to that URL (§4 "Accepted terms and privacy versions" and "Privacy notice link on
public tracking"). Public tracking links to the notice (TRK-PRIVACY-NOTICE-LINK-2026-12-24).

Rows that mention a gate without resolving it are rejected, for example:
- `GATE-007-PRIVACY-DRAFT` (a legal process decision, kept in the log as history);
- `GATE-007-DRIVER-PROFILES-2026-12-24` (an owner confirmation that the approved notice covers loading driver
  profiles, §6.8);
- `PILOT-REAL-PEOPLE`;
- `NTF-001-OWNER-001`.

Otherwise the deploy job stops before logging in to Azure.

## 2. Architecture

```text
                         paquetenvia.com  (A @ -> environment static IP, TXT asuid)
                                   |
                  Container Apps environment (VNet-injected, Consumption)
                  route "pvpilotroutes" (managed certificate, bindingType Auto)
          /api/*  /hubs/*  /auth/*  /signin-authcenter        every other path
                        |                                            |
               ca-pv-pilot-api (internal ingress, 1 replica)   ca-pv-pilot-web (internal ingress, 1-2)
                        |   \                                    Next.js, NEXT_PUBLIC_AUTH_MODE=bff
                        |    \-- Key Vault (deny by default; app-read secrets, pii-kek, dataprotection-kek)
                        |    \-- Blob Storage "proofs" (user-delegation SAS; Defender scan)
               ca-pv-pilot-worker (no ingress, 1 replica) ---/
                        |
        snet-postgres (delegated) -- PostgreSQL 18 Flexible Server B1ms, private access only
                        ^
   job-pv-pilot-migrate / job-pv-pilot-logins / job-pv-pilot-verify (manual Container Apps Jobs, run by the workflow)
   job-pv-pilot-mdm (manual, run only by the owner) <-- Blob Storage "master-data" (private; MDM-001, §6.8)
```

| Resource | Name (suffix = `uniqueString(subscription, resource group)`) |
|---|---|
| Identities | `id-pv-pilot-api`, `id-pv-pilot-worker`, `id-pv-pilot-web`, `id-pv-pilot-migrate` (migrate and verify jobs), `id-pv-pilot-logins` (logins job), `id-pv-pilot-mdm` (master-data job) |
| Key Vault | `kv-pvp-<suffix13>`: RBAC, soft delete 90 days, purge protection, firewall `Deny` with only the Container Apps subnet admitted (PILOT-KEYVAULT-PRIVATE-APP-READ) |
| VNet / subnets | `vnet-pv-pilot`: `snet-containerapps` `10.60.0.0/23` (service endpoints Storage and Key Vault), `snet-postgres` `10.60.2.0/28` |
| Private DNS | `pv-pilot.private.postgres.database.azure.com` |
| Log Analytics | `law-pv-pilot-<suffix>`: 30 days, 0.3 GB/day cap |
| Registry | `pvpilot<suffix>`: Basic, admin disabled, pulls by managed identity only |
| Storage | `stpvpilot<suffix13>` / containers `proofs` and `master-data` (MDM-001, §6.8): Standard LRS, versioning off, blob and container soft delete 30 days (§6.4) |
| PostgreSQL | the server named by `PILOT_POSTGRES_SERVER_NAME`, by default `pg-pv-pilot-<suffix>` (§6.4): 18, Burstable B1ms, 32 GB with auto-grow, 14-day PITR backups, `require_secure_transport=ON`, `azure.extensions=POSTGIS,PGCRYPTO`, `password_encryption=SCRAM-SHA-256` |
| Container Apps environment | `cae-pv-pilot-<suffix>` |
| Apps / jobs | `ca-pv-pilot-{api,worker,web}`, `job-pv-pilot-{migrate,logins,verify,mdm}` |
| Alerts (OBS-002, §10) | `sqr-pv-pilot-{outbox-lag,outbox-dead,job-failure,privacy-retention,idempotency-purge,readiness,api-5xx}`, action group `ag-pv-pilot-ops` (e-mail only), workbook *Paquetenvia pilot operations (OBS-002)* |
| PostgreSQL connection alerts (SCL-007, §10.2) | `mar-pv-pilot-pg-connections-{warning,critical}` (metric alerts on the server named by `PILOT_POSTGRES_SERVER_NAME`, by default `pg-pv-pilot-<suffix>`, same action group) |
| PostgreSQL resource alerts (SCL-007, §10.3) | `mar-pv-pilot-pg-{cpu,memory,storage,cpu-credits}-warning` (metric alerts on the same server, `PILOT_POSTGRES_SERVER_NAME`, same action group) |

### Database roles

- `job-pv-pilot-migrate` runs the canonical migrator: `apply --confirm-initial-baseline
  --azure-ownership-bridge`. On the Clean path that is AI-06 + AI-18 through the E-002 bridge and then
  **every module lane**; on the Applied path only the pending lanes run. No app migrates at startup
  (guard P09).
- The E-002 bridge now accepts the exact classification `Production`/`PILOT_REAL_PEOPLE` in addition to
  `DevSynthetic`/`DEV_SYNTHETIC`; any mixed pair fails closed. A test checks that it covers every
  privileged `NOLOGIN` role that AI-18 declares, including `paqueteria_lifecycle_executor`, the
  cleanup, registration and session executors, and the roles the adoption lanes re-declare
  (`PilotAzureOwnershipBridgeContractTests`).
- DSP-OPERATOR-OWNER-OUTBOX-DEFINER-2026-10-03: on a pilot database whose baseline predates the operator
  outbox executor, the Dispatch lane `20261003000100_AddOperatorOwnerOutboxExecutor` stops in its E-002 bridge
  with `E002_EFFECTIVE_ROLE_CAPABILITY_MISSING roles=paqueteria_operator_outbox_executor` until an Azure
  administrator has created `paqueteria_operator_outbox_executor NOLOGIN BYPASSRLS` with SET for the deployment
  role (like the lifecycle executor); nothing is written before that check. The role is never granted to the API,
  the Worker or an operator login.
- ORD-AUTO-CLOSE-2026-10-10: on a pilot database whose baseline predates the auto-close executor, the Orders lane
  `20261010000100_AddOrderAutoCloseDiscovery` stops in its E-002 bridge with
  `E002_EFFECTIVE_ROLE_CAPABILITY_MISSING roles=paqueteria_auto_close_executor` until an Azure administrator has
  created `paqueteria_auto_close_executor NOLOGIN BYPASSRLS` with SET for the deployment role; nothing is written
  before that check. The role is never granted to the API, the Worker or an operator login. The Worker runs the job
  with `Orders__AutoClose__Enabled=true` (`apps.bicep`); its `orders_auto_close` readiness check fails until the lane
  has installed the discovery function.
- NTF-RECIPIENT-NOTICE-RECEIPTS-2026-10-25 (AI-08 NTF-006): AI-18 declares `paqueteria_notification_receipt_executor
  NOLOGIN BYPASSRLS`, and the Notifications lane `20261029000100_AddRecipientNoticeReceipts` creates its five functions
  as that role. Like the auto-close executor, an Azure administrator creates it with SET for the deployment role before
  the migration runs. The Notifications E-002 bridge runs only while the lane is Pending: it then checks that SET first
  and, without it, stops with
  `E002_EFFECTIVE_ROLE_CAPABILITY_MISSING roles=paqueteria_notification_receipt_executor; STOP_FOR_CONTRACT_REVIEW`
  before writing anything. A database whose Notifications lane is already applied stops in that bridge with
  `E002_ROUTINE_MAP_STATE_UNRESOLVED`, as before this change (the pilot database has not been deployed). The role is
  never granted to the API, the Worker, the realtime login or an operator login. Its webhooks stay off (uniform 404)
  until the gate-closing change.
- RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006): on a pilot database whose baseline predates the retention executor,
  the Organizations lane `20261226000100_AddPrivacyRetentionDiscovery` stops in its E-002 bridge with
  `E002_EFFECTIVE_ROLE_CAPABILITY_MISSING roles=paqueteria_retention_executor; STOP_FOR_CONTRACT_REVIEW` until an Azure
  administrator has created `paqueteria_retention_executor NOLOGIN BYPASSRLS` with SET for the deployment role (like
  the auto-close executor); nothing is written before that check. On a clean baseline AI-18 creates the role. The role
  is never granted to the API, the Worker, the realtime login or an operator login. The Worker job `privacy.retention`
  runs in count-only mode (`PrivacyRetention__Enabled=true`, `PrivacyRetention__DryRun=true`, AI-08 OPS-006 part E,
  §4); on, its `privacy_retention` readiness check requires that the Worker can execute the discovery function, so the
  Worker is ready only once the lane above has run.
- NTF-006 configuration (key names only; values come from Key Vault or the environment, never from this guide):
  `Messaging:WhatsApp:Webhook` (`Enabled`, `NumberSealer`, `AppSecret`, `PreviousAppSecret`, `VerifyToken`,
  `PreviousVerifyToken`, `PhoneNumberId`), `Messaging:Email:Events` (`Enabled`, `SourceResourceId`, `Secret`,
  `PreviousSecret`), the SEC-004 budgets `RateLimits:WhatsAppWebhookVerify`, `RateLimits:WhatsAppWebhook`,
  `RateLimits:EmailEvents` and `RateLimits:RecipientUnsubscribe`. The API also uses
  `PiiProtection:RecipientNoticeKey` (wrap only, to seal the automatic-reply number) and `ContactLookup:Keys` (the
  opt-out hashes and the unsubscribe lookup).
- `job-pv-pilot-logins` runs the new migrator command `runtime-logins`. It creates or re-keys
  `pv_pilot_api` → `paqueteria_app`, `pv_pilot_worker` → `paqueteria_worker` and `pv_pilot_realtime` →
  `paqueteria_realtime` as `LOGIN NOINHERIT NOBYPASSRLS` with exactly one membership. It receives
  **SCRAM-SHA-256 verifiers only**, so no plaintext runtime password reaches PostgreSQL or its logs.
  MDM-001 route S2 (S6 "Nadie la ve ni la teclea"): while the `azure-pilot` variable `PILOT_MASTER_DATA_LOADS` is
  `enabled`, the workflow also passes `jobs.bicep` `masterDataLoads=true`, and the job also receives the verifier of the
  operator login `pv_pilot_master_data` → `paqueteria_master_data_loader` and creates or re-keys it the same way; on the
  first run without it, it drops that login (§6.8).
- `job-pv-pilot-mdm` (MDM-001 route S2, "Contenedor privado + job") runs `master-data-load` as `pv_pilot_master_data`
  with its own identity `id-pv-pilot-mdm`, which reads its one Key Vault secret and the reviewed file from the private
  `master-data` container. Every deployment updates it to the run's db-ops image, but the workflow never starts it: the
  owner starts each run with its own arguments (§6.8). Its template arguments name no file, so a run without them stops
  at its command line (exit 2) before it reads anything.
- RTM-API-REALTIME-DISPATCHER-ROLE-2026-10-12 (owner: "Rol propio y mínimo (Recommended)"): the API runs the
  realtime outbox dispatchers in process (`Realtime__OutboxDispatcher__Provider=PostgreSql`) with its **own**
  login, `pv_pilot_realtime`, never the Worker's. Its role `paqueteria_realtime` (NOLOGIN NOBYPASSRLS, created by
  AI-18 with no privilege) receives from the Notifications lane step `20261012000100_AddRealtimeDispatcherRole`
  exactly: EXECUTE on the six lease-token claim, settle and stale-requeue functions of the REALTIME business lane
  and the location lane; USAGE on seven schemas; SELECT on the 53 evidence columns, each also readable by
  `paqueteria_app`. No write, no outbox table, no other lane, no maintenance or purge
  (`docs/development/rtm-api-realtime-dispatcher-role.md`). On a fresh pilot database the E-002 bridge pre-creates
  the role like every AI-18 role; the lane needs no extra administrator step. The API's readiness check
  `realtime_outbox_dispatcher` is unhealthy if its login could assume `paqueteria_worker` or `paqueteria_app`.
- `job-pv-pilot-verify` runs the read-only `assert` after every deployment. The restore drill also
  uses it.
- TEN-003-PLATFORM-BOOTSTRAP-2026-10-19: the owner runs the migrator command `platform-bootstrap` once, in an
  execution of `job-pv-pilot-migrate` with its own arguments (§6.1 step 10), on the migration connection. It reads
  every tenant as the deployment login (BYPASSRLS, E-002) only to refuse a second run, then writes as
  `paqueteria_migrator` (NOBYPASSRLS) under FORCE RLS with the new UUIDs pre-authorized only in its transaction.
  The deployment login holds no SET on `paqueteria_app`, so the API's tenant transaction cannot run there. No role,
  grant or function is added (`docs/development/ten-003-platform-bootstrap.md`).

## 3. Same-origin routing (PILOT-SAME-ORIGIN-ROUTING)

**Choice:** Azure Container Apps *rule-based routing*
(`Microsoft.App/managedEnvironments/httpRouteConfigs`, GA API `2025-07-01`). One route on the
environment holds two ordered rules:

1. `pathSeparatedPrefix` `/api`, `/hubs`, `/auth` and exact `path` `/signin-authcenter` → API. A
   path-separated prefix does not capture look-alikes such as `/authx`, and the path is not rewritten.
2. prefix `/` → Web.

The apex domain is bound to the route (`customDomains`, `bindingType: Auto`) together with a free
managed certificate (`managedCertificates`, HTTP validation, which the apex requires). API and Web
ingresses are `external: false`: the only public entry point is the route. Their own FQDNs are not
public.

| Option | Monthly cost | Verdict |
|---|---|---|
| **Container Apps rule-based routing** | 0 (part of the environment ingress) | **Chosen**: native path routing, Envoy with WebSocket upgrade, managed certificate on the apex, no extra hop |
| Azure Front Door Standard | ~35 USD base + requests/egress | Would take a third of the budget on its own |
| Application Gateway v2 | ~180+ USD | Out of budget |
| Next.js rewrites (`PAQUETENVIA_API_PROXY_ORIGIN`) | 0 | Adds a Node hop to every API call, makes Web a dependency of the API, and puts WebSocket proxying in Node. Kept as the documented fallback: set the variable on Web, route only `/` to Web, and set `Http__ForwardedHeaders__ForwardLimit=2` on the API (see *Forwarded headers* below). |

- **WebSockets (`/hubs`):** API and Web ingresses use `transport: auto`, which supports the HTTP/1.1
  upgrade. SignalR still falls back to SSE or long-polling if an upgrade fails. The WebSocket check
  after the first deploy is manual (§6.1 step 11).
- **Back-channel logout:** the environment ingress does not inspect `Origin`, and the API accepts
  `POST /auth/backchannel-logout` without it (auth-001 §14.2). The workflow smoke test sends such a
  POST through the route and requires the API's `{"error":"invalid_request"}`.
- **Forwarded headers:** the API trusts `X-Forwarded-For`/`X-Forwarded-Proto` only from the
  Container Apps subnet (`Http__ForwardedHeaders__KnownNetworks__0=10.60.0.0/23`, `ForwardLimit=1`).
  With the chosen routing (one Envoy hop) this gives the API the real client address, which the SEC-004
  sign-in limit (20 per minute per client network) depends on. The Next.js rewrites fallback adds a
  hop: Web reaches the API through the API's internal ingress, which adds Web's address. With
  `ForwardLimit=1` every sign-in would then share one bucket, so the fallback needs
  `Http__ForwardedHeaders__ForwardLimit=2`. The middleware stops at the first address outside
  `KnownNetworks`, so a client still cannot pass a forged address. §6.1 step 11 checks the result.

## 4. Configuration, identities and secrets

Every secret lives only in Key Vault. The vault firewall denies public traffic (PILOT-KEYVAULT-PRIVATE-APP-READ):
- `defaultAction: Deny` and `bypass: None`;
- only the Container Apps subnet is admitted, through its free `Microsoft.KeyVault` service endpoint.

Container Apps Key Vault *references* are **not used**. The platform, not the app, resolves those, and
there is a public report that they fail behind such a firewall (microsoft/azure-container-apps#1287).
Instead, API, Worker and the four database jobs read their secrets **themselves** at startup, from
inside the VNet, with their managed identity (`AZURE_CLIENT_ID`). They use the ADP-001 Key Vault
secrets source ("Key Vault secrets read by the application" in
`docs/development/adp-001-production-adapters.md`):

- `KeyVaultSecrets__VaultUri` turns the source on.
- `KeyVaultSecrets__Mappings__<n>__SecretName` and `__ConfigurationKey` map one secret to one
  configuration key. Only the mapped secrets are read.
- A missing, disabled or unreadable secret stops the host before it starts.

Each identity has *Key Vault Secrets User* on **exactly** the secrets it maps, never on the whole vault.
Guard P06 checks three things:
- the mappings equal that least-privilege set;
- the per-secret RBAC arrays equal the mappings;
- no workload declares Container Apps secrets, a `secretRef`, or a sensitive setting in plain env.

| Workload (identity) | Secret → configuration key |
|---|---|
| API (`id-pv-pilot-api`) | `pg-api-runtime-connection` → `ConnectionStrings:Paqueteria`; `authcenter-paquetenvia-client-secret` → `AuthCenter:ClientSecret`; `paquetenvia-email-lookup-key-1` → `EmailLookup:Keys:1`; `google-maps-api-key` → `Locations:GoogleMaps:ApiKey`; `public-tracking-link-key` → `PublicTracking:LinkKeys:1`; `pg-realtime-runtime-connection` → `ConnectionStrings:PaqueteriaRealtime` (the in-process realtime dispatchers; never the Worker's connection); `paquetenvia-telemetry-pseudonym-key-1` → `TelemetryPseudonym:Keys:1` (OBS-003) |
| Worker (`id-pv-pilot-worker`) | `pg-worker-runtime-connection` → `ConnectionStrings:PaqueteriaWorker` and `ConnectionStrings:Paqueteria` (one secret, read once, mapped to both keys); `paquetenvia-telemetry-pseudonym-key-1` → `TelemetryPseudonym:Keys:1` (OBS-003) |
| Migrate and verify jobs (`id-pv-pilot-migrate`) | `pg-migrate-connection` → `PAQUETERIA_MIGRATION_CONNECTION` |
| Logins job (`id-pv-pilot-logins`) | `pg-migrate-connection` → `PAQUETERIA_MIGRATION_CONNECTION`; `pg-api-login-verifier` → `PAQUETERIA_API_LOGIN_VERIFIER`; `pg-worker-login-verifier` → `PAQUETERIA_WORKER_LOGIN_VERIFIER`; `pg-realtime-login-verifier` → `PAQUETERIA_REALTIME_LOGIN_VERIFIER`; only while `masterDataLoads`: `pg-master-data-login-verifier` → `PAQUETERIA_MASTER_DATA_LOGIN_VERIFIER` |
| Master-data job (`id-pv-pilot-mdm`) | `pg-master-data-connection` → `PAQUETERIA_MASTER_DATA_CONNECTION` (its *Key Vault Secrets User* assignment, like the logins job's on the verifier, exists only while `masterDataLoads`: before the owner first opts in neither secret exists) |

The GitHub runner is outside the VNet. `deploy/azure/pilot/kv-firewall.sh` opens a temporary `/32`
rule for the runner's public IP only around its secret reads and writes, and an `always()` step closes
it. There are two windows:
- generated secrets and the platform parameters;
- the database connection secrets.

Every redeploy of `security.bicep` also resets `ipRules` to empty. A secret rotation takes effect when
the app restarts or starts a new revision; the workflow restarts the API and Worker after a rotation, and after a
new PostgreSQL server (OPS-002-RESTORE-FOLLOWS-SERVER-2026-10-20), and starts either one if its revision is stopped.

| Key Vault secret | Written by | Read by |
|---|---|---|
| `pg-admin-password` | workflow (generated once, never printed) | workflow only |
| `pg-migrate-connection` | workflow (every run, derived from the admin password and the server in service, `postgresHost`) | migrate, logins and verify jobs |
| `pg-api-runtime-connection` / `pg-worker-runtime-connection` / `pg-realtime-runtime-connection` | workflow (generated once, 64 hex chars; again with `rotate_runtime_logins` or when its host is not the server in service) | API / Worker / API realtime dispatchers |
| `pg-api-login-verifier` / `pg-worker-login-verifier` / `pg-realtime-login-verifier` | workflow (SCRAM of the above) | logins job (its own identity) |
| `pg-master-data-connection` | workflow, only while `PILOT_MASTER_DATA_LOADS` is `enabled` (generated once, 64 hex chars, login `pv_pilot_master_data`; again with `rotate_runtime_logins` or when its host is not the server in service); kept, unused, after the owner opts out | master-data job (its own identity) |
| `pg-master-data-login-verifier` | workflow (SCRAM of the above, same rule) | logins job, only while `masterDataLoads` |
| `paquetenvia-email-lookup-key-1` | workflow (generated once: 32 random bytes, base64) | API (`EmailLookup__Keys__1`) |
| `authcenter-paquetenvia-client-secret` | **owner** (AuthCenter hands it over once) | API (`AuthCenter__ClientSecret`) |
| `google-maps-api-key` | **owner** (Google Cloud Console, GATE-003-PROVIDER-GOOGLE) | API (`Locations__GoogleMaps__ApiKey`) |
| `public-tracking-link-key` | **owner** (32 random bytes, base64; TRK-002-AUTO-LINK) | API (`PublicTracking__LinkKeys__1`) |
| `paquetenvia-telemetry-pseudonym-key-1` | **owner** (32 random bytes, base64; OBS-003-TENANT-PSEUDONYM-2026-10-12) | API and Worker (`TelemetryPseudonym__Keys__1`) |
| `pg-restore-drill-connection` | `restore-drill.sh` | verify job, during a drill only |

**Reserved names (not created, for later work):**

| Secret | For |
|---|---|
| `whatsapp-cloud-api-token` | GATE-004-CHANNELS (Meta Cloud API access token) → Worker `Messaging:WhatsApp:MetaCloudApi:AccessToken` |
| `whatsapp-phone-number-id` | GATE-004-CHANNELS (WhatsApp Business phone number id) → Worker `Messaging:WhatsApp:MetaCloudApi:PhoneNumberId` |
| `whatsapp-app-secret` | GATE-004-CHANNELS (webhook signature verification; no webhook exists yet, so nothing reads it) |

Azure Communication Services email uses the Worker's managed identity, so it needs no secret.
It is **not** in the Bicep yet. The resources themselves are free (about 0.00025 USD per email).
ACS retires on 2028-09-30 and Microsoft starts limiting onboarding on 2026-10-23, so
NTF-EMAIL-ACS-PILOT-2026-10-11 had the owner create the Communication Services and Email Communication
Services resources by hand before that date (`guia-owner-seccion-a.md` §8). That date has passed, and the
pilot does not need ACS to start: under GATE-004-PILOT-MANUAL-SHARE-2026-12-11 the pilot starts with no
automatic notices and no messaging provider, the six NTF switches stay off and the business sends the
tracking link from its own WhatsApp (the order detail's «Enviar por WhatsApp» button,
TRK-WHATSAPP-SHARE-BUTTON-2026-12-24). ACS only serves the automatic email notices (GATE-004-CHANNELS);
GATE-004 stays open for them and the owner reviews the move to automatic WhatsApp on 2027-02-15. A later
change references the resources from the templates and wires the Worker. Production needs another email
provider (AI-10 `release_gates`).
Binding `paquetenvia.com` as a sender needs its own DNS records (domain TXT, SPF, DKIM x2) and
Meta/ACS sender setup. The adapters exist (`docs/development/gate-004-messaging-adapters.md`) but
are **not wired into the pilot templates**: every `Messaging` channel stays `Disabled` until the owner
supplies the secrets, the approved templates and the sender domain, and a separate change adds the
Worker mappings, the per-secret RBAC and the guard allowlist together (a mapped secret that does not
exist stops the Worker at start).

App settings wired by `apps.bicep`:

- **API:**
  - `ConnectionStrings__Paqueteria`.
  - `ConnectionStrings__PaqueteriaRealtime` (Key Vault `pg-realtime-runtime-connection`) for the in-process realtime
    outbox dispatchers (`Realtime__OutboxDispatcher__Provider=PostgreSql`, `WorkerId=pilot-api`). The API refuses to
    start without it, or when its login equals the API's or the Worker's; it never receives
    `ConnectionStrings__PaqueteriaWorker`.
  - AuthCenter (`Authority`/`Issuer` `https://authcenter.info`, `ClientId` `paquetenvia-web-prod`,
    `PublicOrigin`, `SessionStore=PostgreSql`).
  - `EmailLookup__CurrentKeyVersion=1`, `EmailLookup__Keys__1`.
  - TRK-002-AUTO-LINK: `PublicTracking__PublicBaseUrl` (the public origin, so links are
    `https://<public host>/track/<token>`), `PublicTracking__CurrentLinkKeyVersion=1` and
    `PublicTracking__LinkKeys__1` (Key Vault `public-tracking-link-key`). The API refuses to start
    with public tracking enabled and no valid key.
  - Every module provider set to `PostgreSql`.
  - `Realtime__Provider=SignalR`, `Backplane=InProcess`, allowed origins.
  - ADP-001: `AZURE_CLIENT_ID`, `Locations__PiiProtector`, `Incidents__PiiProtector` and
    `Orders__PiiProtector` (ORDER-TRANSITION-REASON-ERASABLE-2026-12-26: the typed reason of an order status change;
    without it a dispatcher's or an administrator's status change answers `503`) set to
    `AzureKeyVault`, `PiiProtection__AzureKeyVault__KeyId`, `ProofStorage__Provider=AzureBlob`,
    `ProofStorage__ThreatScanner=DefenderForStorage`, `ProofStorage__AzureBlob__ServiceUri`,
    `DataProtection__Provider=PostgreSql` plus the `DataProtection__KeyEncryption__*` settings.
  - `Orders__IdempotencyLifetimeMinutes=1440` (ORDER-KEY-LIFETIME-PILOT-2026-12-27, X34): an order idempotency key lives
    24 hours, the code default, set explicitly so that neither `apps.settings.json` (P17) nor an image's
    `appsettings.json` can change it; guard P19 requires exactly this value.
  - `Locations__GeocodingProvider=Manual`. The `GoogleMaps` adapter exists and its key is mapped, but
    GATE-003 stays open until the owner records the Google spending cap, daily quotas and billing alerts
    and writes the Geocoding-only key (section 6.6); switching the value to
    `GoogleMaps` in `apps.bicep` is then the only change (see `docs/development/gate-003-google-maps-geocoding.md`).
- **Worker:** `ConnectionStrings__Paqueteria` and `ConnectionStrings__PaqueteriaWorker`, the same
  ADP-001 proof-storage and Data Protection settings, `Dispatch__AssignmentLifecycle`,
  `Notifications`, `Orders__ClaimWindowFinalization__Enabled=true`, `Orders__IdempotencyLifetimeMinutes=1440` (the
  automatic close writes order idempotency keys too; P19), and `Urls=http://+:8080` for the probes.
- **Web:** `NODE_ENV=production`, `PAQUETERIA_CSP_CONNECT_SOURCES=<blob endpoint>` (so drivers can
  PUT proofs directly), `PAQUETERIA_TERMS_VERSION` / `PAQUETERIA_PRIVACY_VERSION` and
  `PAQUETERIA_PRIVACY_NOTICE_URL` from `web.parameters.json` (see "Accepted terms and privacy versions" and
  "Privacy notice link on public tracking" below). The image is built with
  `NEXT_PUBLIC_AUTH_MODE=bff` and **without** `NEXT_PUBLIC_API_BASE_URL`.

> The shared `deploy/azure/Dockerfile.web` cannot produce a BFF build. It always defines
> `NEXT_PUBLIC_API_BASE_URL`, as `""` when the argument is omitted, and `next.config.ts` then fails
> with `TypeError: Invalid URL`. This was reproduced with `pnpm build`. The pilot therefore uses
> `deploy/azure/pilot/Dockerfile.web`.

`apps.settings.json` holds the business and policy values the owner must choose. It is appended to the
API and Worker settings. It cannot override any platform-managed prefix, and it cannot carry a
mock/synthetic value or a secret-looking name (guard P17). The workflow refuses to deploy while any
value is still `OWNER_DECISION_REQUIRED` or while the driver eligibility rules are missing (below). Today the
file carries `Finance__OperationalTimeZone=America/Mazatlan` and the driver eligibility rules the owner approved
(GATE-010-VEHICLE-ELIGIBILITY-PILOT-2026-10-20, below), so it no longer blocks the first deploy.

There is no assignment or driver eligibility policy version setting (POLICY-VERSIONS-PER-ORG-2026-10-02,
owner 2026-10-02: "Por empresa, piloto-2026-10-v1"). Each organization carries its own versions in
`organizations.organizations.assignment_policy_version` and `driver_eligibility_policy_version`; every
organization, existing or created later, starts at `piloto-2026-10-v1`. The version applied is that of the
organization of the driver being assigned or evaluated (the order owner when it assigns its own driver, the
operator when the operator does). The API refuses to start if `Dispatch__AssignmentPolicyVersion` or
`Drivers__Eligibility__PolicyVersion` is still set, and the guard rejects both names in
`apps.settings.json` (as `REMOVED_SETTINGS`), so they no longer block the deploy. Raising an organization's
version is a reviewed migrator step; there is no loader or API path for it yet.

There is no pricing policy version setting (PRC-POLICY-VERSION-PER-ORG, owner 2026-09-28): each
organization versions its own pricing policy in `pricing.tariff_rules.policy_version`, loaded with its
tariffs (MDM-001), and every quote freezes the version of the rule it selected. The API refuses to
start if `Pricing__PricingPolicyVersion` is still set.

**Driver eligibility rules (GATE-010-VEHICLE-ELIGIBILITY-PILOT-2026-10-20).** The API runs with
`Drivers__Provider=PostgreSql` and `Routing__Provider=PostgreSql`, so it refuses to start unless the same file gives
every vehicle type (`MOTORCYCLE`, `CAR`, `VAN`, `BICYCLE`, `WALKER`) its rules:

- `Drivers__Eligibility__RequiredDocumentTypesByVehicleType__<TYPE>__<n>`, numbered from `0`: the documents a driver
  with that vehicle type needs, at least one, each one of `IDENTITY`, `DRIVER_LICENSE`, `VEHICLE_CARD`, `INSURANCE`,
  `BACKGROUND_CHECK` or `OTHER`;
- `Drivers__Eligibility__VehicleCapacity__<TYPE>__MaximumPackageCount`, `__MaximumTotalWeightGrams`,
  `__MaximumSinglePackageWeightGrams` (not above the total), `__MaximumLengthMillimeters`, `__MaximumWidthMillimeters`
  and `__MaximumHeightMillimeters`: whole numbers above zero, in plain digits. The order of the three size limits does
  not matter, nor the order in which dispatch types a package's length, width and height: the API sorts the limits
  and each package's sides from largest to smallest before comparing them
  (DRV-ELIGIBILITY-SORTED-DIMENSIONS-2026-10-20);
- optionally `Drivers__Eligibility__VehicleCapacity__<TYPE>__RequireDimensions` (`true` refuses a package without
  dimensions; `false` when absent) and `Drivers__Eligibility__NonExpiringDocumentTypes__<n>` (document types that need
  no expiry date; every other required document needs one that has not passed);
- optionally `Drivers__Eligibility__WaiveDocumentsForBusinessOwnDrivers` (`true` or `false`; `false` when absent): the
  pilot document waiver of DRV-DOC-PILOT-OWN-DRIVERS-2026-12-24, below.

There is no default: they are business rules the owner chooses. The file carries the ones the owner approved on
2026-10-20 (G4 "Sí, propónmelos (Recommended)", H2 "Aprobar la tabla (Recommended)", H3 "Aprobar la lista
(Recommended)"), as they were proposed. Capacity is per order:

| Type | Packages | Total weight (g) | Heaviest package (g) | Length × width × height (mm) | `RequireDimensions` | Required documents |
|---|---|---|---|---|---|---|
| `MOTORCYCLE` | 5 | 20000 | 10000 | 400 × 400 × 350 | `false` | `IDENTITY`, `DRIVER_LICENSE`, `VEHICLE_CARD`, `INSURANCE` |
| `CAR` | 10 | 100000 | 20000 | 900 × 800 × 600 | `false` | `IDENTITY`, `DRIVER_LICENSE`, `VEHICLE_CARD`, `INSURANCE` |
| `VAN` | 20 | 400000 | 20000 | 2000 × 1200 × 1200 | `false` | `IDENTITY`, `DRIVER_LICENSE`, `VEHICLE_CARD`, `INSURANCE` |
| `BICYCLE` | 3 | 10000 | 10000 | 450 × 400 × 300 | `false` | `IDENTITY` |
| `WALKER` | 2 | 5000 | 5000 | 450 × 400 × 300 | `false` | `IDENTITY` |

- There is no `NonExpiringDocumentTypes` entry: every required document needs an expiry date that has not passed, and
  a permanent Sinaloa driver license gets a review date of the review day plus 12 months (DRV-DOC-001-IN-PERSON-2026-11-02,
  Y5). There is no `BACKGROUND_CHECK` for now: H3 left it to GATE-007 and GATE-008, and the approved privacy notice
  (GATE-007-PRIVACY-NOTICE-2026-12-11) collects no driver documents, so asking for one needs a new notice version and
  its own row.
- The package counts of `MOTORCYCLE`, `CAR`, `BICYCLE` and `WALKER`, and the weights and size of `WALKER`, are
  assumptions without a source, to be adjusted with the real operation (H2). `INSURANCE` is the owner's policy while
  GATE-009 is open; it is removed if the company contracts a fleet policy (H3).
- **Pickups count as `VAN` and cargo bikes as `BICYCLE`** (H2); there is no other vehicle type.
- **For operations: the limits apply per order.** Each order is compared on its own, with all its packages (total
  weight, heaviest package, the largest length, width and height captured); nobody adds up the orders a driver already
  carries or a route holds. Dispatch decides how many orders each driver carries. A quote does not check any vehicle,
  so an order larger than the `VAN` row can be created but no driver can take it.
- **Pilot drivers need no documents (DRV-DOC-PILOT-OWN-DRIVERS-2026-12-24).** The owner decided (answer U1,
  2026-12-24, "Sin documentos en piloto") that in the own-driver pilot the platform neither requires nor records driver
  documents and each business answers for its own driver. The file sets
  `Drivers__Eligibility__WaiveDocumentsForBusinessOwnDrivers=true`: dispatch skips the document checks (missing,
  status, evidence, expiry) only for an OWN driver of a `BUSINESS` organization, so `REQUIRED_DOCUMENT_MISSING` and the
  other document codes no longer block the pilot's drivers; status, user, DRIVER membership, home city, service area
  and capacity are still checked. A driver of the PLATFORM organization or of an ALLY, an EXTERNAL driver and any
  EXT-001 external offer still need every document in the table, which stays as approved. The API refuses to start
  with the waiver on if `Drivers:Documents:Enabled` is true or the host is not
  `PAQUETERIA_DEPLOYMENT_CLASS=PILOT_REAL_PEOPLE`, and guard P17 refuses an `apps.bicep` that turns documents on beside
  it. The DSP-002 result log line says whether the documents were waived (`documents waived True`). The privacy notice
  does not change.
- **Driver documents stay off.** AI-08 DRV-DOC-001 (DRV-DOC-001-IN-PERSON-2026-11-02) lets dispatch record in person
  the documents a driver shows (`recordDriverDocument`, no photo or copy), but `Drivers:Documents:Enabled` stays false
  in the pilot (`Drivers__Documents__` is platform-managed by `apps.bicep`): the approved privacy notice
  (GATE-007-PRIVACY-NOTICE-2026-12-11) collects no driver documents. Turning documents on later needs a new notice
  version and its own `GATE-007-…` row, then an `apps.bicep` change that sets `Drivers__Documents__Enabled=true` and
  `Drivers__Documents__Gate007DecisionId` to that row and turns the waiver above off; the API refuses to start under
  `PILOT_REAL_PEOPLE` without the row, and refuses documents on while the waiver is on.
- GATE-010 stays open (zones, hours, prohibited items, SLA): this decision covers only these vehicle rules. Changing a
  value is a new owner decision and a PR to this file; an organization's `driver_eligibility_policy_version` (above) is
  not raised automatically, so evaluations under different rules would share one version label until it is.

`env001_pilot_guards.py settings-check` (provenance job and Stage 4) prints `ENV001_SETTINGS=PASS` on the file. If
any rule goes missing it stops with
`STOP_FOR_OWNER_DECISION: driver eligibility rules for vehicle type <TYPE> are missing: ...`, naming each missing
setting, so **the pilot deploy stops before touching Azure** until all five vehicle types are complete again. It
applies the API's rules to every entry present and accepts only the exact names above. Guard P17 (`check`) refuses an
invalid entry but not a missing one. Without this stop, a deploy would fail only after stage 4, at the revision check
(the new API revision never becomes ready, §6.1 step 5), with the earlier revision, if any, still serving.
`PilotApiStartupConfigurationTests` starts the pilot API
with the file as it is, checks that Drivers, Routing, Dispatch and Orders bind exactly its entries, and pins the two
start failures without them (`MissingEligibilityStartFailures`); `test_env001_pilot_guards.py` pins the approved
values.

**Dispatch number for the driver app (DRV-DISPATCH-CONTACT-2026-10-12, owner 2026-10-12: "Sí, configurable
(Recommended)").** The driver app shows "Llamar a despacho" (a `tel:` link) next to its texts that ask the driver to
call dispatch about a recorded cash collection, only for an organization with a number configured. The setting is
empty by default and the file has no entry today, so the pilot shows no button until the owner gives the number.
Each organization takes two entries in the same file, numbered `0`, `1`, … without gaps:
`Drivers__DispatchContacts__<n>__OrganizationId` (the organization's UUID, lowercase) and
`Drivers__DispatchContacts__<n>__PhoneE164` (`+52` and ten digits, the first one 2-9). The API refuses to start with
an invalid entry or an organization written twice; `settings-check` (guard P17) applies the same rules before
deploying and never echoes a value (a malformed entry is named by its canonical name or its position in the file).
Configuration names ignore case in .NET, so P17 refuses these names in any other casing and treats names that differ
only in case as the same setting. The number is a business contact, never logged. See
`docs/development/ui-001-phase3-driver-dispatch-contact.md`.

**Accepted terms and privacy versions (UI-001, owner decision pending).** The operator-assisted order
screen (`/ops/orders/new`) reads two server-only runtime settings on the web container:
`PAQUETERIA_TERMS_VERSION` and `PAQUETERIA_PRIVACY_VERSION`. Each must match the AI-05
`terms_version`/`privacy_version` format `^[A-Za-z0-9._-]{1,64}$` (letters, digits, `.`, `_`, `-`; 1 to 64
characters, for example `2026-10-01`). If either is missing, malformed or `OWNER_DECISION_REQUIRED`, the web
disables order confirmation. There is no default.

The values are owner decisions, not supplied yet. The privacy version is `2026-12-11`, the notice the owner approved
in GATE-007-PRIVACY-NOTICE-2026-12-11; the owner sets it once the notice carries the controller data and its URL and is
published there. The terms version comes with the terms in force. They live in
`deploy/azure/pilot/web.parameters.json`, an ARM parameters file like `observability.parameters.json`:

- `webTermsVersion` → `PAQUETERIA_TERMS_VERSION` and `webPrivacyVersion` → `PAQUETERIA_PRIVACY_VERSION`, both
  set on `ca-pv-pilot-web` only. In `apps.bicep` both are string parameters with no default,
  `@minLength(1)` and `@maxLength(64)`.
- Both start as `OWNER_DECISION_REQUIRED`. `env001_pilot_guards.py web-check` fails with
  `STOP_FOR_OWNER_DECISION: webTermsVersion (PAQUETERIA_TERMS_VERSION) ...` (and the same for the privacy
  version) while a value is the placeholder, empty, longer than 64 characters or outside the format, or
  while the file has any other parameter. The provenance job and Stage 4 run it, so **the pilot deploy
  stops before touching Azure** until the owner fills both values.
- Guard P22 checks the parameters (no default, 1 to 64), that only the web receives the two variables, and
  that the workflow checks and deploys the file.

They are not in `apps.settings.json`, because that file only reaches the API and Worker, only takes
`.NET` `Section__Key` names, and treats the `PAQUETERIA_` prefix as platform-managed. Changing a version
later is a reviewed PR to `web.parameters.json` and a redeploy; new orders then record the new version.

**Privacy notice link on public tracking (TRK-PRIVACY-NOTICE-LINK-2026-12-24, owner decision pending).** Every
state of the public tracking page (`/track/:token`) ends with one link, «Aviso de privacidad», that opens the notice
approved in GATE-007-PRIVACY-NOTICE-2026-12-11 in a new tab (`rel="noopener noreferrer"`). The page shows only that
link: the short version of section 9 of the notice is not shown (owner answer W3). The address is the server-only
runtime setting `PAQUETERIA_PRIVACY_NOTICE_URL`, read on every request, so changing it needs no image rebuild:

- `webPrivacyNoticeUrl` in `deploy/azure/pilot/web.parameters.json` → `PAQUETERIA_PRIVACY_NOTICE_URL`, set on
  `ca-pv-pilot-web` only. In `apps.bicep` it is a string parameter with no default, `@minLength(1)` and
  `@maxLength(512)`.
- It must be an absolute `https://` address on a host name (two or more labels, for example
  `https://avisos.example.com/privacidad`), without user, password or port, without spaces, quotes, angle brackets,
  backslashes or backticks, at most 512 characters. A path, query or fragment is allowed. The address may contain the
  commercial name and the notice it opens may name it (owner answer W2, an exception for this link only; GATE-001
  stays open and the rest of the page stays neutral).
- It starts as `OWNER_DECISION_REQUIRED`. `env001_pilot_guards.py web-check` fails with
  `STOP_FOR_OWNER_DECISION: webPrivacyNoticeUrl (PAQUETERIA_PRIVACY_NOTICE_URL) ...` while it is the placeholder or
  not a valid address, so **the pilot deploy stops before touching Azure** until the owner sets it, exactly like the
  privacy version (owner answer W1). Guard P22 checks the parameter (no default, 1 to 512), that only the web
  receives the variable, and that the workflow checks and deploys the file.
- No page of the pilot host serves the notice (every apex path except `/api`, `/hubs`, `/auth` and
  `/signin-authcenter` goes to the web app, which has no notice page), so the owner publishes it on another site
  before the first deploy.
- Without a valid value (development, CI and synthetic hosts) the page shows no link and nothing in its place. The
  link carries nothing from the shipment, the token or the page address.

**Cleanups (PILOT-CLEANUPS-ENABLED, owner 2026-09-28).** The Worker runs:

- **OPS-004 outbox retention:** `OutboxRetention__Enabled=true`, `DryRun=false`. It purges only old
  `PROCESSED`/`DEAD` rows through the maintenance functions. The contract retention defaults are kept:
  business 7 d / 30 d, location 1 d / 7 d.
- **OPS-003 operational cleanup:**
  - Idempotency keys: `Enabled=true`, `DryRun=false`, with the fixed 72 h floor. If no purge cycle succeeds in an
    hour, `sqr-pv-pilot-idempotency-purge` fires (§10, IDEMPOTENCY-PURGE-ALARM-2026-12-27). The API and the Worker
    set `Orders__IdempotencyLifetimeMinutes=1440` (ORDER-KEY-LIFETIME-PILOT-2026-12-27, P19), so a status change's key,
    whose hash includes the typed reason, expires before the floor; with a healthy purge it is expected to be gone
    about 72 h + 15 min after the request, which is not a guaranteed maximum
    (`docs/development/ops-003-operational-cleanup.md`).
  - Expired proof upload sessions and revoked/expired BFF sessions: `Enabled=true`.

These are platform-managed. `apps.settings.json` cannot override them, and guard P19 rejects any
retention or batch override, so the contract defaults hold. To pause a job, set its `Enabled` to
`false` in `apps.bicep` and redeploy; pausing the idempotency purge also changes P19 and removes
`sqr-pv-pilot-idempotency-purge` from `observability.bicep` in the same change (P21). The ops-003/ops-004 runbooks
describe dry-run measurement; `docs/development/ops-003-operational-cleanup.md` says what to do when the purge alert
fires.

**Privacy retention in count-only mode (RETENTION-DELETIONS-2026-12-26, AI-08 OPS-006 part E, X9).** The Worker sets
`PrivacyRetention__Enabled=true` and `PrivacyRetention__DryRun=true` and nothing else under `PrivacyRetention__`, so the
code defaults hold (hourly). Every cycle counts, per step and rule, what is due and what comes due within 14 days, and
the proof validation pass counts the quarantine objects at least 7 days old; nothing is erased, audited or deleted, and
the deletions of the privacy notice stay manual (GATE-007). A cycle that counts a due record ends failed
(`DRY_RUN_RECORDS_DUE: n`), which fires `sqr-pv-pilot-job-failure` (§10). If the job finishes no cycle in 3 hours, or
a cycle ends capped, `sqr-pv-pilot-privacy-retention` fires (§10, PRIVACY-RETENTION-ALARM-2026-12-27). The prefix is
platform-managed (P17), and guard P19 pins both values and refuses them on any other workload. Switching dry run off is
a later reviewed change of `apps.bicep` and P19, after the owner reviews the counts; it must be deployed before 90 days
have passed since the first real quote or shipment. Pausing the job, likewise, changes `apps.bicep` and P19 together,
and removes `sqr-pv-pilot-privacy-retention` from `observability.bicep` in the same change (P21). The owner and operator
runbook, in Spanish, says where to read the counts (the pilot's console logs: the metrics stay in the Worker while the
OBS-003 export is off), what each failure reason means, what the owner reviews before the switch, and how to stop the
job: `borrados-automaticos-modo-conteo.md`.

## 5. Cost estimate (PILOT-BUDGET-100USD)

Retail prices for `mexicocentral` from the Azure Retail Prices API on 2026-09-27, in USD, for 730
hours a month. Sized for 50–100 real deliveries.

| Item | Basis | USD/month |
|---|---|---|
| PostgreSQL B1ms compute | 0.0187 per hour | 13.65 |
| PostgreSQL storage 32 GB | 0.1265 per GB | 4.05 |
| PostgreSQL backups (14 days) | free up to 100 % of provisioned storage | 0.00 |
| API 0.5 vCPU / 1 GiB, always on | active rate 0.000026 per vCPU-s, 0.000003 per GiB-s (the realtime outbox dispatchers still claim about twice a second while idle, SCL-007, so the replica rarely qualifies for the idle rate) | 42.04 |
| Worker 0.25 vCPU / 0.5 GiB, always on | active rate (continuous polling: the Notifications and Dispatch outbox lanes still poll about twice a second while idle, SCL-007) | 21.02 |
| Web 0.25 vCPU / 0.5 GiB, min 1 | mostly idle rate (0.000003 per vCPU-s) with request bursts | ~7.00 |
| Container Apps monthly free grant | 180,000 vCPU-s + 360,000 GiB-s | −5.76 |
| Container Apps requests and jobs | < 2 M requests free; jobs run for minutes | ~0.10 |
| Container Registry Basic | 0.1666 per day | 5.07 |
| Defender for Storage (per account) | 0.0134 per hour | 9.78 |
| Malware scanning | 0.15 per GB scanned (~0.2 GB of photos) | 0.03 |
| Log Analytics | 5 GB/month free, then 2.53 per GB; cap 0.3 GB/day ⇒ ≤ 9.1 GB | 0 – 10.40 |
| Key Vault | RSA-3072 operations 0.165 per 10 k; secrets 0.033 per 10 k (the API realtime login adds two secrets read once per start: no measurable change) | ~0.30 |
| Blob storage | a few GB Hot LRS | ~0.20 |
| Soft-deleted photos (30 days, ADP-001-PHOTO-SOFT-DELETE-30D-2026-10-20) | billed as stored data, Hot LRS 0.02288 per GB (Retail Prices API, 2026-10-20); the Worker deletes each quarantine copy after promotion, so about one month of uploads (~0.2 GB, the malware scanning row) stays soft-deleted, ≈ 0.005; with 7 days it was ≈ 0.001 | < 0.01 |
| Private DNS zone | 0.50 per zone | 0.50 |
| VNet, route, managed certificate, budget | free | 0.00 |
| **Subtotal before OBS-002** | | **≈ 98 typical, ≈ 108 if the log cap is hit every day** |
| Log search alerts (OBS-002, §10) | 7 rules at 15 min (0.55 each), Retail Prices API 2026-09-28; e-mails and workbook free; the extra ~0.3–0.45 GB/month of logs fits the 5 GB free tier | 3.85 |
| PostgreSQL metric alerts (SCL-007, §10.2 and §10.3) | 6 time series on the server (2 connection alerts and 4 resource alerts), inside the 10 free per resource, otherwise about 0.10 USD per series per month, whatever the frequency ([pricing](https://azure.microsoft.com/en-us/pricing/details/monitor/)) | 0 – 0.60 |
| Application Insights (OBS-003, §10) | workspace-based on the same workspace and inside the same 0.3 GB/day cap; component free; with the export on, about 1–2 GB/month of traces (10 %) and metrics; 0 while `TelemetryExport__Enabled='false'` | 0 – 5 (inside the Log Analytics row's worst case) |
| **Total** | | **≈ 102 typical, ≈ 112 if the log cap is hit every day** |

**This design sits at the budget line and does not fit ~100 USD with margin.** The owner accepted this
sizing (PILOT-BUDGET-ACCEPT-98-108, 2026-09-28) without applying any lever. OBS-002 adds about
2.75 USD per month on top of that accepted range, with every alert evaluated every 15 minutes; the
owner accepted it on 2026-10-02 (OBS-002-ALERTS-15MIN-COST-2026-10-02, literal "Sí, revisar cada 15
min"). The privacy retention rule (PRIVACY-RETENTION-ALARM-2026-12-27, literal "Agregar la alarma (Recommended)") adds
0.55 USD, so the log alerts were 3.30 USD; the owner approved that cost on 2026-12-27 (X31, literal "Aprobar 0.55 USD al
mes (Recommended)"), billed only once deployed. The idempotency purge rule (IDEMPOTENCY-PURGE-ALARM-2026-12-27, literal
"Regla propia, 0.55 USD al mes (Recommended)", X33 the same day) adds another 0.55 USD, billed only once deployed: the
log alerts are 3.85 USD, the rounded totals move from about 101 and 111 to about 102 and 112 USD, and P21 keeps every
alert under 5 USD per month (at most 4.45 with the metric alerts). The six SCL-007 PostgreSQL metric alerts are 6 of the 10 time series free per resource, so they usually add
nothing and at most 0.60 USD per month: the two connection alerts (SCL-007-POSTGRES-CONNECTION-ALERT-2026-10-14,
literal "Sí, 80 % y 95 % (Recommended)") and the four resource alerts (SCL-007-POSTGRES-RESOURCE-ALERTS-2026-10-20,
literal "CPU, memoria y disco (Recommended)" and "Sí, agregarla (Recommended)"; the D2 option counted "5 de las 10"
for three rules, and the fourth, for CPU credits, is still free). The totals stay the same. The largest item is the
always-on API at 0.5 vCPU. For the record, the levers in order of impact:

1. API at 0.25 vCPU / 0.5 GiB saves about 21 USD, at the risk of memory pressure in a 15-module .NET
   host. Measure it first.
2. Slower outbox/notification poll intervals in `apps.settings.json` would let replicas reach the idle
   rate (up to about 30 USD saved) at the cost of real-time latency. This is a product decision.
3. Web scaled to zero saves about 6 USD, at the cost of a cold start on the first page.
4. Log cap at 0.15 GB/day saves up to about 5 USD.

Two further caveats:

- Budgets alert; they do not stop spending.
- The VNet-injected environment may bill a standard public IP and load balancer in its managed
  resource group (about 4 USD if charged; not confirmed).

## 6. Runbook

### 6.1 First deployment

1. The owner runs [`bootstrap.md`](bootstrap.md) once. It creates the resource group in
   `mexicocentral`, the OIDC app registration and federated credential, the roles and the custom role,
   and the `azure-pilot` GitHub Environment with its variables.
2. Both gate decisions are recorded in `decision-log.md` (§1). The owner sets
   `PILOT_GATE_007_DECISION=GATE-007-PRIVACY-NOTICE-2026-12-11` (Gate resolution, 2026-12-11) and
   `PILOT_GATE_012_DECISION=GATE-012-PILOT-SCOPE` (Gate scoping, owner, 2026-09-28).
3. The owner replaces every `OWNER_DECISION_REQUIRED` and supplies the missing owner values (PR → `development` →
   `main`):
   - `deploy/azure/pilot/apps.settings.json`: nothing left to supply. No placeholder remains since
     POLICY-VERSIONS-PER-ORG-2026-10-02, and the driver eligibility rules (documents and capacity per vehicle type)
     are in the file since GATE-010-VEHICLE-ELIGIBILITY-PILOT-2026-10-20 (§4 "Driver eligibility rules");
   - the alert e-mail in `deploy/azure/pilot/observability.parameters.json`;
   - `webTermsVersion`, `webPrivacyVersion` and `webPrivacyNoticeUrl` in `deploy/azure/pilot/web.parameters.json`:
     the version of the terms in force, `2026-12-11` for the approved privacy notice once it carries the controller
     data and its URL and is published there, and that `https://` URL, which public tracking links to (§4).

   Each file blocks the workflow while a placeholder remains or, in `apps.settings.json`, a driver eligibility rule
   is missing.
4. Promote to `main` and wait for the Foundation CI push run on `main` (13/13 green). Note its run id
   and head SHA.
5. Actions → *Deploy Azure PILOT* → Run workflow on `main`: `tested_git_sha=<head SHA>`,
   `foundation_run_id=<run id>`, `custom_domain_phase=none`.

   A green run proves more than "the templates deployed" (ENV-001 F-05, F-06):
   - The images it builds come from the same Dockerfiles that CI builds and smoke-tests on every PR that touches
     them (`docs/development/branching-and-ci.md`, *Deploy image build smoke*). An image of this commit that an
     earlier run already pushed is reused instead (§6.2).
   - The web image carries the production dependencies of `apps/web` only. `deploy/azure/pilot/Dockerfile.web` builds
     with every dependency, then copies `node_modules` from a stage that runs `pnpm install --prod --frozen-lockfile`
     on the manifest, the lockfile and `pnpm-workspace.yaml` alone, so `vite`, `vitest`, ESLint and TypeScript are not
     in it. The CI smoke fails if the image's pnpm store holds a package outside the lockfile's production graph, and
     it runs `next start` in the image without a network and requires `GET /` to answer 200. The one devDependency left
     is `@types/node` (type declarations), which `sharp` links as an optional peer.
   - After stage 4, the step *Check that the new API, Worker and Web revisions serve this run's images* waits, for
     each app, until its latest revision is ready, runs this run's digest and is active and `Healthy` (at
     most about 10 minutes for the three apps). A ready revision on another image counts as not ready yet, because
     right after stage 4 Container Apps can still report the previous revision as the latest one. Container Apps keeps
     the previous revision serving while a new one never becomes ready, so without this step a run could stay green
     on old code. If it fails, the error names the app and the revision and gives the
     `az containerapp logs show ... --type system` command (§6.7).
   - The run summary lists the four digests it deploys (API, Worker, Web, DB ops), whether each was built by this run
     or reused, and the revision that serves each app.
6. The first run creates the vault, then stops with *"lacks authcenter-paquetenvia-client-secret"*. The
   workflow requires four owner secrets and reports the first one missing. Write all four straight into
   the vault (§6.6) and run again:
   - `authcenter-paquetenvia-client-secret`;
   - `google-maps-api-key`;
   - `public-tracking-link-key`;
   - `paquetenvia-telemetry-pseudonym-key-1` (OBS-003; also needed by a vault populated before OBS-003: the
     next run stops with *"lacks paquetenvia-telemetry-pseudonym-key-1"* until it exists).
7. The run summary shows the DNS records. At the DNS host of `paquetenvia.com`, create:
   - `A` `@` → the environment static IP;
   - `TXT` `asuid` → the custom-domain verification id.

   Remove any other `A`/`AAAA`/`CNAME` on the apex. Wait for propagation
   (`dig +short paquetenvia.com`, `dig +short TXT asuid.paquetenvia.com`).
8. Run again with `custom_domain_phase=bind`. The route binds the apex and the managed certificate is
   issued by HTTP validation. Check with
   `az containerapp env certificate list -g <rg> -n <env> --managed-certificates-only -o table`
   (status `Succeeded`), then `curl -I https://paquetenvia.com/`.
9. Register the production AuthCenter client URIs (auth-001 §10.1, all on `https://paquetenvia.com`).
   The login test in step 11 needs them.
10. **Once, before your first sign-in: create the PLATFORM organization and make your AuthCenter account its
    PLATFORM_ADMIN** (TEN-003-PLATFORM-BOOTSTRAP-2026-10-19, owner decision E1). Self-service onboarding creates
    only BUSINESS and ALLY organizations, and only a PLATFORM_ADMIN of a PLATFORM organization can grant DISPATCHER
    and FINANCE, approve allies and record the master-data gate (§6.8), so without this step nobody can create an
    order. Spanish walkthrough: [`guia-owner-seccion-a.md`](guia-owner-seccion-a.md) §7.5.
    - Your AuthCenter `sub`: in `https://authcenter.info/admin-v2/users` open your own user (*Administrar* or
      *Consultar*). The address ends in `/admin-v2/users/<sub>`: that lowercase UUID is your AuthCenter user id,
      which AuthCenter puts in the `sub` claim. Copy it exactly; the command refuses anything else (an e-mail, the
      whole address, upper case).
    - From Cloud Shell, run the migrator's `platform-bootstrap` once in an execution of the migrate job (same image,
      identity and migration connection; only this execution's arguments change, so the next deployment still runs
      `apply`):

      ```bash
      RG=rg-pv-pilot
      JOB=job-pv-pilot-migrate
      read -r -p 'AuthCenter sub: ' SUB
      LEGAL_NAME='<legal name of the platform organization>'
      DISPLAY_NAME='Paquetenvia'
      az containerapp job show -g "$RG" -n "$JOB" --query properties.template -o json > pv-bootstrap.json
      python3 - "$SUB" "$LEGAL_NAME" "$DISPLAY_NAME" <<'EOF'
      import json, sys
      template = json.load(open("pv-bootstrap.json"))
      container = template["containers"][0]
      container["args"] = ["platform-bootstrap", "--connection-env", "PAQUETERIA_MIGRATION_CONNECTION",
                           "--identity-subject", sys.argv[1], "--legal-name", sys.argv[2], "--display-name", sys.argv[3]]
      json.dump({"containers": [container]}, open("pv-bootstrap.json", "w"))
      EOF
      execution="$(az containerapp job start -g "$RG" -n "$JOB" --yaml pv-bootstrap.json --query name -o tsv)"
      rm -f pv-bootstrap.json
      az containerapp job execution show -g "$RG" -n "$JOB" --job-execution-name "$execution" --query properties.status -o tsv
      ```

      Repeat the last line until it no longer says `Running`, then read the result in Log Analytics:
      `ContainerAppConsoleLogs_CL | where ContainerJobName_s == "job-pv-pilot-migrate" | where Log_s has "TEN003_PLATFORM_BOOTSTRAP" | order by TimeGenerated desc`.
    - `TEN003_PLATFORM_BOOTSTRAP_OK organization_type=PLATFORM status=ACTIVE role=PLATFORM_ADMIN (audited)`: done.
      In one transaction the command created the ACTIVE PLATFORM organization, the user of your `sub` and its
      ACTIVE default PLATFORM_ADMIN membership, and one `INITIAL_ORGANIZATION_PROVISIONED` audit row in that
      organization (request id `ten-003-platform-bootstrap`). Its output names no subject, name or id.
    - Exit 11, `TEN003_PLATFORM_BOOTSTRAP_ALREADY_DONE`: a PLATFORM organization or a PLATFORM_ADMIN already exists.
      Nothing was written and nothing is left to do; the command runs only once.
    - Exit 11, `TEN003_PLATFORM_BOOTSTRAP_SUBJECT_ALREADY_SIGNED_IN`: that account already signed in to Paquetenvia.
      Nothing was written. The command never takes over an existing user, and you must not write SQL by hand.
      Restore the database to a point before that sign-in (§6.4) and run the command again, as the box *Si ya
      iniciaste sesión antes de correr el comando* in the guide §7.5 explains step by step (decision E1b).
    - Exit 2: the `sub` is not a lowercase UUID, or a name is empty, has leading or trailing spaces or control
      characters, or is longer than 200 (legal) or 80 (display) characters. The value is never echoed.
    - Exit 5 naming a migration or an assertion: the database is not fully migrated; run the deployment again
      first. Exit 12 (`TEN003_PLATFORM_BOOTSTRAP_DATABASE_ERROR SQLSTATE=...`): nothing was written; see §6.7.
    - The execution keeps its arguments (your `sub` and the two names) in the job's execution history, readable by
      whoever can read the resource group. None of them is a secret.
    - After you sign in (step 11), `https://paquetenvia.com/api/v1/me/organization-contexts` lists the PLATFORM
      organization with its `organization_id`, which `master-data-gate --platform-organization-id` (§6.8) needs.
      PLATFORM_ADMIN operations ask for the AuthCenter MFA step-up (auth-001 §14.3).
11. Check by hand, in a browser on `https://paquetenvia.com`:
    - Log in through AuthCenter with the account of step 10.
    - In DevTools → Network → WS, `/hubs/...` shows `101 Switching Protocols`.
    - Upload a proof photo, then check that the blob has the Defender scan-result index tag.
    - `/ops/orders/new` allows confirming an order (the terms and privacy versions are set).
    - `http://paquetenvia.com` redirects to HTTPS or is refused. HTTP-to-HTTPS on a route custom domain
      is not verified yet.
    - The API sees the client's address, not one inside `10.60.0.0/23` (SEC-004 sign-in limit, §3
      *Forwarded headers*). Use two networks nobody else is signing in from, for example a laptop
      tethered to a phone and another connection. From the first, run
      `for i in $(seq 21); do curl -s -o /dev/null -w '%{http_code} ' 'https://paquetenvia.com/auth/login?return_url=%2Fops%2Fdashboard'; done`:
      twenty redirects, then `429`. Within the same minute, from the second network, one such request
      must still redirect. A `429` there means every client shares one bucket: check `ForwardLimit` and
      `KnownNetworks`. Repeat after any routing change, and after switching to the Next.js fallback.
12. Run the restore drill (§6.4) and keep its `EVIDENCE` line. The ENV-001 criterion "restore drill
    evidence is current before pilot start" requires it.

**Owner actions for RTM-API-REALTIME-DISPATCHER-ROLE-2026-10-12:** none by hand. The workflow generates
`pg-realtime-runtime-connection` and `pg-realtime-login-verifier` (also on a vault populated by an earlier run:
they are created the first time they are missing), the logins job creates `pv_pilot_realtime`, the migrate job
grants the role and `apps.bicep` gives the API identity *Key Vault Secrets User* on that one secret. After step 11,
the owner can confirm in Log Analytics that `ca-pv-pilot-api` logs `realtime_outbox_dispatcher_started` with
`provider=postgresql` and no `realtime_outbox_message_failed`.

**Driver eligibility rules (step 3, found by `PilotApiStartupConfigurationTests`):** with
`Drivers__Provider=PostgreSql` and `Routing__Provider=PostgreSql` the API refuses to start unless
`apps.settings.json` carries the driver eligibility rules for every vehicle type (MOTORCYCLE, CAR, VAN, BICYCLE,
WALKER): `Drivers__Eligibility__RequiredDocumentTypesByVehicleType__<TYPE>__<n>` and
`Drivers__Eligibility__VehicleCapacity__<TYPE>__{MaximumPackageCount,MaximumTotalWeightGrams,MaximumSinglePackageWeightGrams,MaximumLengthMillimeters,MaximumWidthMillimeters,MaximumHeightMillimeters}`
(optionally `Drivers__Eligibility__NonExpiringDocumentTypes__<n>`,
`Drivers__Eligibility__VehicleCapacity__<TYPE>__RequireDimensions` and
`Drivers__Eligibility__WaiveDocumentsForBusinessOwnDrivers`; §4 "Driver eligibility rules"). The file carries
the rules the owner approved (GATE-010-VEHICLE-ELIGIBILITY-PILOT-2026-10-20), so the API starts and `settings-check`
passes; it stops the deploy before touching Azure if any goes missing. After the deploy an OWN driver of a pilot
business can be assigned without documents (DRV-DOC-PILOT-OWN-DRIVERS-2026-12-24, §4 "Pilot drivers need no
documents"); every other check still applies.

### 6.2 Redeploy

Promote, wait for 13/13 on `main`, then dispatch with the new SHA and run id. Keep
`custom_domain_phase=bind` once the domain is bound: `none` would unbind the apex. On every run the
workflow:

- redeploys the five templates idempotently (stage 5 is the OBS-002 alerts, §10) on the PostgreSQL server named by
  `PILOT_POSTGRES_SERVER_NAME` (empty: the first server);
- keeps every generated secret (a runtime credential only while its host is that server);
- reuses each image of `tested_git_sha` that is already in the registry, and builds and pushes only the missing ones
  (ENV-001-ROLLBACK-REUSES-IMAGE-2026-10-21, below); deploys them by digest and lists the four digests, and whether
  each was built or reused, in the run summary;
- runs pending migrations, re-applies the runtime logins and runs `assert`;
- checks that the new API, Worker and Web revisions are ready, active, `Healthy` and on those digests (§6.1 step 5),
  and fails otherwise, even while the previous revision still answers;
- smoke-tests the route.

The run summary is where to read what each run deployed. A digest there is `<registry>/paquetenvia-<image>@sha256:...`.

**One image per commit (ENV-001-ROLLBACK-REUSES-IMAGE-2026-10-21).** The tag `paquetenvia-<image>:<tested_git_sha>`
names the commit. For each of the four images the images step looks for that tag in the pilot registry
(`az acr repository list`, `show-tags`, `show`):

- **The tag exists** (an earlier run of this commit pushed it): the run logs `reusing <registry>/paquetenvia-<image>@<digest>`
  and deploys that digest. It builds and pushes nothing, so every run of a commit deploys the same bytes.
- **The tag does not exist:** the run logs `building <registry>/paquetenvia-<image>:<tested_git_sha>`, builds it with
  `docker build --pull` on the current bases and pushes it.

Either way the run then locks the tag (`az acr repository update --image paquetenvia-<image>:<tested_git_sha>
--write-enabled false`) and reads it back: it must name the digest the run deploys and have `writeEnabled` false.
From then on the registry refuses any push over that tag, and its deletion, until someone deliberately unlocks it
(Microsoft Learn, *Lock a container image*). A registry read or a lock that fails stops the run; it never leads to a
build over an existing tag. Every later step still uses the digest, never the tag.

Consequences:

- The bases (`mcr.microsoft.com/dotnet/sdk:10.0.405`, `mcr.microsoft.com/dotnet/aspnet:10.0` and
  `node:24-bookworm-slim`) stay unpinned by digest, so every new build gets their patches. A patch reaches the pilot only through a build, that is, with a **new commit**: a run of a commit whose
  images are already in the registry reuses them.
- The same holds for what the web image compiles in: a changed `PILOT_TRACKING_SUPPORT_URL` takes effect with the next
  commit, not on a re-run of the same commit.
- To delete an old image (the Basic registry includes 10 GiB), unlock its tag first with
  `az acr repository update --name <registry> --image paquetenvia-<image>:<sha> --write-enabled true --delete-enabled true`.
  A later run of that commit then builds it again from the bases of the day.

### 6.3 Rollback

- **Application:** dispatch again with an earlier certified SHA and its Foundation run id. When that SHA was deployed
  before, its images are still in the registry, so the run reuses them and returns to the same bytes: the summary
  says `reused`, with the same digests as that earlier run's summary (§6.2). Only an image that is not there (a commit
  never deployed, or an image someone unlocked and deleted) is built again, on the bases of the day. In single
  revision mode the new revisions replace the current ones only once they are ready; if they never are, the revision
  check fails the run and the current revisions keep serving. A base image patch needs a new commit (§6.2).
- **Database:** migrations are forward-only in the pilot. An application rollback is only safe while
  the older code still works with the newer schema; every lane is additive, see each lane's rollback
  notes. For data loss or a bad migration, use a point-in-time restore (§6.4). The template tooling
  never rolls a schema back.
- **Routing emergency:** the owner can repoint the route to Web only with
  `az containerapp env http-route-config update ... --yaml <file>`. The next workflow run restores it.
- **Incident resolution reason: fix-forward only (INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26, X22;
  ADR-OPS-006).** Once a SHA that contains the Incidents lane step `20261226000400_AddIncidentResolutionReason` has
  been deployed, the API and the Worker never go back to a SHA without it, and the migration stays. An earlier API
  writes the resolution reason in plain text into the append-only audit again, where it can never be erased, and an
  earlier Worker never erases the reason columns. The same holds while two versions run side by side during a rollout.
  - **Target check**, before dispatching any deploy or rollback:
    `git cat-file -e <sha>:src/Modules/Incidents/Incidents.Infrastructure/Persistence/Migrations/20261226000400_AddIncidentResolutionReason.cs`
    must succeed for the target SHA.
  - **First adoption, path (A): empty pilot.** This is today's case: *Deploy Azure PILOT* has never run. X22 serves
    from the first revision, and only the target check applies to the first run's `tested_git_sha`.
  - **First adoption, path (B): an environment that already serves a pre-X22 revision.** None exists today. The
    authorized operator:
    1. stops the writers with the pattern of §6.4 step 1: multiple revision mode, then deactivate the running revision
       of `ca-pv-pilot-api` and `ca-pv-pilot-worker`;
    2. checks every revision of both apps, not only `latestRevisionName`, and keeps every pre-X22 revision inactive,
       with no traffic or replicas:
       `az containerapp revision list -n <app> -g "$RG" --query "[].{name:name,active:properties.active,image:properties.template.containers[0].image}" -o table`;
    3. deploys the migration together with an API and a Worker certified by image digest, in one run of an X22 SHA.
       Stage 3 runs the migrate job before stage 4 deploys the apps by digest, and the revision check (§6.1 step 5)
       waits until each latest revision is ready, active, `Healthy` and on this run's digest. The migration file alone
       does not prove which code runs;
    4. reopens only when both apps pass that check and no active revision of either app runs a pre-X22 image;
    5. if the run fails, stays closed and never re-activates a pre-X22 revision.
    - **Gap in today's workflow.** Its step *Start or restart the API and Worker on the current database credentials*
      runs after stage 3. When the latest revision of either app is inactive, it runs `az containerapp revision
      activate` on it; this was written for the restore of §6.4 step 5. In path (B) that revision is the pre-X22 one,
      so it would serve again until stage 4's revision is ready, against steps 1 and 5.
    - Path (B) therefore needs a workflow change that leaves a pre-X22 revision stopped. Until that change exists, an
      environment in (B) stays closed.
  - **Serving check**, once X22 is adopted: every later deploy or rollback also runs the target check on the SHA the
    API and the Worker serve now (the previous run's summary names it, §6.2).
  - No revision able to write the old audit field may receive traffic during the rollout. `apps.bicep` sets
    `activeRevisionsMode: 'Single'` on `ca-pv-pilot-api` and `ca-pv-pilot-worker`, each with `maxReplicas: 1`. In
    single revision mode the current revision keeps serving until the new one is ready and is then replaced
    (Microsoft Learn, *Revisions*, quoted in §9). So when both SHAs pass the check above, only X22-compatible code
    serves at any moment. Never activate a revision older than the step in multiple revision mode; the writer stop of
    §6.4 deactivates and later re-activates the same revision, which this rule allows.
  - If no X22-compatible version can serve, keep incident resolution and rejection unavailable until one can. Do not
    deploy an older SHA. The only documented switch is the routing emergency above, and it stops the whole API.
  - Keep the retention job off (`PrivacyRetention__Enabled=false` on the Worker) rather than run it on an older Worker.
    A job that does not run only delays the erasure.
  - Never store the reason in plain text, erase a reason before its term or skip a hold to make a schema rollback
    possible. The step's Down runs only while no incident holds a reason, and it enforces that itself
    (`INC_RESOLUTION_REASON_DOWNGRADE_BLOCKED_DATA_PRESENT`).
- **Order transition reason: fix-forward only (ORDER-TRANSITION-REASON-ERASABLE-2026-12-26, X23; ADR-OPS-006).** Every
  rule of the X22 item above applies to X23 too, reading "X22" as "X22 and X23". An earlier API writes the reason that
  dispatch or an administrator types for a status change in plain text into `orders.order_events` and the
  `ORDER_STATUS_CHANGED` audit again, both append-only, and accepts free text from drivers; an earlier Worker never
  deletes the rows of `orders.order_transition_reasons`, so reasons would outlive their 90-day term. Only these points
  differ:
  - **Target check**, besides the X22 one, for the target SHA and, once X23 is adopted, for the SHA that serves now:
    `git cat-file -e <sha>:src/Modules/Orders/Orders.Infrastructure/Persistence/Migrations/20261226000500_AddOrderTransitionReasons.cs`
    and
    `git cat-file -e <sha>:src/Modules/Orders/Orders.Infrastructure/Retention/OrderTransitionReasonRetentionStep.cs`
    must both succeed. The first file comes with AI-08 OPS-006 part G and the second with part H; `main` receives
    neither before both are in `development`.
  - **First adoption.** By owner decision X28 ("Primer despliegue con X22 (Recommended)"), the first pilot deploy
    comes from a SHA that already contains X22 and X23, so path (A) applies to both. Path (B) is the X22 one, with the
    same gap in today's workflow; that workflow change stays a documented follow-up, done only if it is ever needed.
  - If no X23-compatible version can serve, do not deploy an older SHA; the routing emergency above is the only
    documented switch.
  - The step's Down runs only while `orders.order_transition_reasons` holds no row, and it enforces that itself
    (`ORD_TRANSITION_REASON_DOWNGRADE_BLOCKED_DATA_PRESENT`).

### 6.4 Restore and restore drill

The recovery target is any point in the last 14 days (PITR, locally redundant, no geo backup).

What Microsoft documents ([backup and restore](https://learn.microsoft.com/en-us/azure/postgresql/backup-restore/concepts-backup-restore)),
and why the pilot moves to the restored server instead of replacing the original
(OPS-002-RESTORE-FOLLOWS-SERVER-2026-10-20, owner: "Que el despliegue lo siga (Recommended)"):

- "A restore operation in your Azure Database for PostgreSQL flexible server instance always creates a new database
  server with the name that you provide. It doesn't overwrite the existing database server."
- It is created with the source's pricing tier, compute, storage size, backup retention period and backup redundancy.
  "The values of all parameters on the original server aren't automatically applied to the new server", and firewall
  rules, private endpoints and virtual network rules "aren't copied from the original server".
- A private-access server can be restored into the same virtual network or another one, never to public access.
  `restore-drill.sh` passes no `--vnet`, `--subnet` or `--private-dns-zone`, so the Azure CLI gives the new server the
  source's delegated subnet and private DNS zone (`az postgres flexible-server restore`, Azure CLI source).
- "If you delete a server, all backups that belong to the server are also deleted and can't be recovered."

So the PostgreSQL server is one setting, the `azure-pilot` environment variable `PILOT_POSTGRES_SERVER_NAME`.
Empty `PILOT_POSTGRES_SERVER_NAME` (the default) means the first server, `pg-pv-pilot-<suffix>` (its "base" name). Any
other value must be the base name followed by `-` parts of lowercase letters and digits (at most 63 characters); the
workflow refuses anything else before it touches Azure. Every consumer follows it: `platform.bicep` (parameter
`postgresServerName`) and its `postgresName` and `postgresHost` outputs, `pg-migrate-connection`, the three runtime
credentials and their logins, the migrate, logins and verify jobs, the SCL-007 alerts and `restore-drill.sh`.

- **Drill:** does not touch the pilot database.

  ```bash
  ./deploy/azure/pilot/restore-drill.sh --resource-group <rg> --restore-time 2026-10-05T13:10:00Z
  ```

  It restores the server in service (the `postgresName` output of the last deployment, which follows
  `PILOT_POSTGRES_SERVER_NAME`) into a new private server `<base>-drill-<UTC minute>`, where `<base>` is the first
  server's name, re-points `job-pv-pilot-verify` to it, runs `assert` (baseline plus every module lane) and puts the
  job back. It deletes the drill server unless you pass `--keep`, and prints an `EVIDENCE ...` line. Keep that line
  for the pilot readiness report.

  REL-001 restore vigente (Z9; Z18, owner: "Exacto, en el job (Recommended)"): the drill's `assert` also compares the
  row counts of organizations, orders, order events and pickup and delivery photos of the restored server with the
  server in service.
  - Only that execution gets `--compare-row-counts-env PAQUETERIA_ROW_COUNT_SOURCE_CONNECTION` and one more Key Vault
    mapping, the job's own `pg-migrate-connection`. The script starts it with `az containerapp job start --yaml` and
    the job's own template, so the job itself never gets them.
  - Both reads are read-only, and any difference fails `assert`.
  - The job log shows one `ROW_COUNTS_MATCHED` or `ROW_COUNTS_DIFFER` line with counts only. In Log Analytics:
    `ContainerAppConsoleLogs_CL | where ContainerJobName_s == "job-pv-pilot-verify" | where Log_s has "ROW_COUNTS"`.
  - Before the pilot starts there is no traffic, so the counts match. If the server in service changed after the
    restore point, run the drill again with a newer one.
  - The script first checks that `job-pv-pilot-verify` is exactly as the deployment left it, and stops otherwise; run
    *Deploy Azure PILOT* to reset it.
  - The `EVIDENCE` line ends with `row_counts=MATCHED|UNVERIFIED|NOT_COMPARED`, then `asserted_git_sha=<sha>`, then
    `execution=<name>`. The sha is the locked commit tag of the verify job's db-ops image digest, or `UNVERIFIED`.
  - A `--real` restore never compares counts (`NOT_COMPARED`), because after a loss the server in service may differ
    on purpose.
  - The OPS-002 CI drill compares the same four counts (`docs/development/ops-002-backup-restore.md`).
- **Real restore** (in Cloud Shell, bash, from a copy of the repository):
  1. **Stop the writers.** Put the API and the Worker in multiple revision mode, where Microsoft documents that
     revisions can be activated or deactivated ("Changing the revision mode doesn't create a new revision"), and
     deactivate the running revision, which "stops all running replicas of a revision" (*Manage revisions* and
     *Revisions* on Microsoft Learn). Scaling cannot stop them: the maximum replica count is at least 1.

     ```bash
     RG=rg-pv-pilot
     for app in ca-pv-pilot-api ca-pv-pilot-worker; do
       revision="$(az containerapp show -n "$app" -g "$RG" --query properties.latestRevisionName -o tsv)"
       az containerapp revision set-mode -n "$app" -g "$RG" --mode multiple
       az containerapp revision deactivate -n "$app" -g "$RG" --revision "$revision"
     done
     ```

     The web keeps answering, but sign-in and every API call fail until step 5, whose run starts both revisions
     again once the logins job has run and then puts the apps back in single revision mode (`apps.bicep`).
  2. **Restore into a new server.**

     ```bash
     ./deploy/azure/pilot/restore-drill.sh --resource-group "$RG" --restore-time <YYYY-MM-DDTHH:MM:SSZ> --real
     ```

     `--real` restores the server in service into `<base>-r<UTC minute>` (for example `<base>-r202610201310`; the
     minute is when the command starts), in the same subnet and private DNS zone, and runs the read-only `assert` on
     it. It refuses to start if a server with that name already exists. It keeps the new server only if everything
     succeeds (a failed run deletes it; the original is never touched) and then prints `restored_server_kept=<name>` and
     `next_step=set the azure-pilot variable PILOT_POSTGRES_SERVER_NAME to <name> ...`.
  3. **Check the restore.** The `EVIDENCE` line must say `verify_status=Succeeded`. Keep it.
  4. **Set the variable.** GitHub → *Settings → Environments → azure-pilot → Environment variables*:
     `PILOT_POSTGRES_SERVER_NAME` = the name of step 2 (or
     `gh variable set PILOT_POSTGRES_SERVER_NAME --env azure-pilot --repo Eduard0corona/Paquetenvia --body <name>`).
     Do not use a dispatch input for it: the variable persists, so every later run keeps the restored server.
  5. **Re-run *Deploy Azure PILOT*** with the current certified SHA and its Foundation run id, and the same
     `custom_domain_phase` as before (`bind` once the domain is bound). The run:
     - checks that the named server exists and already has the values a server cannot change later
       (`postgres-adoption-check`: Ready, standalone, same region, administrator login and PostgreSQL version, private
       access in the template's subnet and private DNS zone, geo-redundant backup off, a disk no larger than the
       template's), so a mistyped name stops the run instead of creating a second, empty server;
     - lets `platform.bicep` update the restored server in place and set its server parameters again
       (`require_secure_transport`, `azure.extensions`, `password_encryption`), which a restore does not copy;
     - rewrites `pg-migrate-connection` for the new host, and writes new runtime credentials and verifiers for the API,
       the Worker and the realtime dispatchers because the kept ones name the old host (as `rotate_runtime_logins`
       does); the migrate, logins and verify jobs then run on the restored server and the logins job applies the new
       verifiers there;
     - after the logins job, starts the stopped API and Worker revisions, which read the new credentials as they
       start; `apps.bicep` puts them back in single revision mode, and stage 5 moves the six SCL-007 alerts to the
       restored server.
  6. **Check.** The run summary shows `PostgreSQL server: <name>`. Sign in at `https://paquetenvia.com` and look at
     the restored data. `az monitor metrics alert show -g "$RG" -n mar-pv-pilot-pg-connections-warning --query scopes`
     names the restored server.
  7. **Later, delete the old server, when you are sure.** Until then it is untouched, keeps running and keeps its own
     14 days of backups, the only way back to a moment before the restore point. It also costs about 17.70 USD a month
     (§5: B1ms compute 13.65 plus 32 GB of storage 4.05), on top of a pilot that already sits at the 100 USD budget.
     Deleting it deletes all its backups for good:

     ```bash
     az postgres flexible-server delete -g "$RG" -n <old server> --yes
     ```

     Never delete the server named in `PILOT_POSTGRES_SERVER_NAME`. To go back to the old server before deleting it,
     empty the variable (or set it to the old name) and re-run the workflow: everything follows it the same way, and
     whatever was written on the restored server stays there.
- **Extra drill servers.** A drill deletes its server unless `--keep`; if the delete fails it prints
  `WARNING drill_server_not_deleted=<name>`. Each drill server is a full copy of the pilot data and costs the same as
  the pilot server. List the servers and delete every `-drill-` one you no longer need, never the one in service:

  ```bash
  az postgres flexible-server list -g "$RG" --query "[].name" -o tsv
  az postgres flexible-server delete -g "$RG" -n <base>-drill-<UTC minute> --yes
  ```

#### Proof photos (Blob Storage)

The point-in-time restore above brings back PostgreSQL only. Delivery photos live in the storage account and
have their own protection (ADP-001-PHOTO-SOFT-DELETE-30D-2026-10-20, owner: "Borrado suave más largo
(Recommended)"):

- **What can be recovered, for 30 days:**
  - a deleted photo;
  - the previous state of an overwritten photo, kept as a soft-deleted snapshot, since versioning is off
    ([soft delete for blobs](https://learn.microsoft.com/en-us/azure/storage/blobs/soft-delete-blob-overview));
  - the whole `proofs` container with every photo in it, if the container is deleted
    ([container soft delete](https://learn.microsoft.com/en-us/azure/storage/blobs/soft-delete-container-overview)).
- **What cannot:**
  - anything after its 30 days;
  - deleting the storage account or the resource group (§6.5): every photo is lost;
  - changes to a blob's metadata or properties.
- **When the 30 days start:** Azure fixes the expiry when an object is deleted or overwritten. Photos deleted
  before the deployment that raised the period from 7 to 30 days keep their 7 days.
- **Which names matter:** the app never overwrites a promoted photo. The Worker copies each validated
  upload once to `proofs/<owner organization id>/<order id>/<upload session id>` in the container `proofs`, only if
  that name is still free, and then deletes the upload copy under `quarantine/`. Soft-deleted `quarantine/` blobs are
  therefore normal; restore only names under `proofs/`. The database row keeps pointing at the same name.
- **Photos the retention job deleted (RETENTION-DELETIONS-2026-12-26, AI-08 OPS-006 part D):** once
  `PrivacyRetention:Enabled` is on and `PrivacyRetention:DryRun` is off, the Worker deletes a promoted photo 330 days
  after its order's photo clock, which leaves its 30 recoverable days inside the 12 months the privacy notice
  promises, and deletes `quarantine/` blobs 7 days after their last change. Each deleted photo is recorded in
  `custody.proof_object_erasures`, and the internal download then treats it as missing. Do not restore such a photo:
  its deletion is the notice being kept, and the record would keep hiding it anyway. Restore only a photo lost by
  mistake that has no record there.
- **Who can restore:** shared keys are disabled, so use your Microsoft Entra sign-in. You need *Storage Blob Data
  Contributor* on the account or the container `proofs`, the least-privileged built-in role for Undelete Blob and
  Restore Container. The templates never assign it to a person: grant it temporarily and remove it afterwards, as
  with the Key Vault role in §6.6.

**Steps in the Azure portal:**

1. Open the storage account `stpvpilot<suffix13>` → *Containers* → `proofs` and turn on *Show deleted blobs*.
   Deleted blobs show the status *Deleted* and how many days remain.
2. **Deleted photo:** open the blob and select *Undelete*.
3. **Overwritten photo:** open the blob and select *Undelete*. This restores its soft-deleted snapshots even
   when the blob itself is not deleted. Then open *Snapshots*, choose the snapshot from before the overwrite and
   select *Promote snapshot*.
4. **Deleted container:** in *Storage browser* → *Blob containers*, turn on *Show deleted containers*, select
   `proofs` and *Restore*. Do this before re-running the pilot workflow: the workflow recreates `proofs`, and a
   container with the same name blocks the restore until it is deleted again.

**The same from Cloud Shell** (`--auth-mode login`):

```bash
# Deleted photos of one order:
az storage blob list --account-name <account> -c proofs --prefix 'proofs/<owner>/<order>/' --include d \
  --auth-mode login --query "[?deleted].name" -o tsv
az storage blob undelete --account-name <account> -c proofs -n '<blob name>' --auth-mode login

# Deleted container:
az storage container list --account-name <account> --include-deleted --auth-mode login \
  --query "[?deleted].{name:name, version:version}" -o table
az storage container restore --account-name <account> -n proofs --deleted-version <version> --auth-mode login
```

To promote a snapshot of an overwritten photo, use the portal (step 3).

**Cost:** soft-deleted data is billed as stored data. In the pilot that is mostly the upload copies the Worker
deletes, about one month of uploads (~0.2 GB): under 0.01 USD per month (§5). Even if every photo of the pilot
(a few GB) were deleted at once, keeping them for 30 days would cost well under 0.10 USD.

### 6.5 Destroy

```bash
az group delete --name <rg> --yes
```

This removes everything in the group. The budget and role assignments are scoped to it.

- **Proof photos:** the storage account goes with the group, and soft delete does not protect against that, so
  every delivery photo is lost (§6.4).
- **Key Vault:** it has purge protection, so it stays soft-deleted for 90 days and cannot be purged.
  Redeploying into a resource group with the same name and subscription derives the same vault name,
  so recover it first: `az keyvault recover --name <kv>`.
- **Outside the group:** delete the app registration (`az ad app delete --id <appId>`), the custom
  role (`az role definition delete --name "Paquetenvia Pilot Blob Tag Reader"`) and the DNS records.

### 6.6 Secrets the owner writes

The vault denies public traffic, so open a temporary rule for your Cloud Shell's IP and close it
afterwards:

```bash
bash deploy/azure/pilot/kv-firewall.sh open <kv>
# Paste the value when prompted; it never appears in shell history or process lists.
read -rs AUTHCENTER_SECRET && printf '%s' "$AUTHCENTER_SECRET" > /tmp/ac && \
az keyvault secret set --vault-name <kv> --name authcenter-paquetenvia-client-secret --file /tmp/ac --encoding utf-8 --output none; \
shred -u /tmp/ac; unset AUTHCENTER_SECRET
read -rs GOOGLE_MAPS_KEY && printf '%s' "$GOOGLE_MAPS_KEY" > /tmp/gm && \
az keyvault secret set --vault-name <kv> --name google-maps-api-key --file /tmp/gm --encoding utf-8 --output none; \
shred -u /tmp/gm; unset GOOGLE_MAPS_KEY
# TRK-002-AUTO-LINK: 32 random bytes, base64, generated in place and never shown.
umask 077 && openssl rand -base64 32 | tr -d '\n' > /tmp/tl && \
az keyvault secret set --vault-name <kv> --name public-tracking-link-key --file /tmp/tl --encoding utf-8 --output none; \
shred -u /tmp/tl
# OBS-003-TENANT-PSEUDONYM-2026-10-12: 32 random bytes, base64, generated in place and never shown.
umask 077 && openssl rand -base64 32 | tr -d '\n' > /tmp/tp && \
az keyvault secret set --vault-name <kv> --name paquetenvia-telemetry-pseudonym-key-1 --file /tmp/tp --encoding utf-8 --output none; \
shred -u /tmp/tp
bash deploy/azure/pilot/kv-firewall.sh close <kv>
```

`public-tracking-link-key` derives every public tracking link (HMAC-SHA256; only the SHA-256 of each
link is stored). Write it once and keep it: replacing the value under the same version makes the API
refuse to show existing links (it fails closed). To rotate, store the new key under a new secret name,
map it as `PublicTracking:LinkKeys:2`, set `PublicTracking__CurrentLinkKeyVersion=2` and keep version 1
mapped while its links should still be shown to operators; links already sent keep working either way,
because the public lookup only compares hashes. Rotation is a template change reviewed like any other.

`paquetenvia-telemetry-pseudonym-key-1` keys the organization pseudonym (OBS-003, HMAC-SHA256) that the API's and the
Worker's log lines, and the API's request spans once the export is on, carry instead of the organization id. The API and the Worker
refuse to start without it. Write it once. To rotate, store `paquetenvia-telemetry-pseudonym-key-2`, then one reviewed
PR maps it to `TelemetryPseudonym:Keys:2` in `apps.bicep` (API and Worker), sets
`TelemetryPseudonym__CurrentKeyVersion='2'` and drops version 1; exactly one key is configured. The same PR sets
`TELEMETRY_PSEUDONYM_KEY_VERSION = "2"` in `tools/azr-001/env001_pilot_guards.py` (P06, P21 and P23 follow it), changes
the workflow's `has_secret` check in window 2 to the new name (P21 requires it), and updates the tests that name
version 1. Pseudonyms carry their key version (`v1-…`, `v2-…`) and do not match across versions. Keep the old secret until the logs carrying its
version are past the 30-day retention. Details: `docs/development/obs-003-appinsights-export.md`.

The workflow stops before deploying while any owner secret is missing. The API reads
`google-maps-api-key` at startup even while `Locations__GeocodingProvider=Manual`, so the key must exist
before the next deploy.

**Google Maps key (GATE-003-MAPS-PILOT-RULES-2026-10-02, owner literal "Sí, las 4").** Before writing the
key, the owner restricts it in Google Cloud Console (*APIs & Services → Credentials → API restrictions*) to
the **Geocoding API only**. The pilot has no routes or ETAs, so Directions, Routes and Distance Matrix stay
disabled; the adapter only calls `maps/api/geocode/json`, always with `components=country:MX`, and only a
single non-partial `ROOFTOP` result in Mexico replaces the customer's pin ("Solo ROOFTOP"). The software
cannot check the key restriction, so it is an owner step. Still owner-pending, and GATE-003 stays open
(the pilot keeps `Locations__GeocodingProvider=Manual`) until they are recorded:

- [ ] spending cap (budget) on the Google Cloud project;
- [ ] daily quotas for the Geocoding API;
- [ ] billing alerts;
- [ ] the restricted key written to Key Vault as `google-maps-api-key` (commands above).

See `docs/development/gate-003-google-maps-geocoding.md`.

The workflow identity has *Key Vault Secrets Officer* on the vault. The owner needs a data-plane role
too, for example a temporary *Key Vault Secrets Officer* on the vault.

**Rotation:**

- **Runtime logins:** dispatch the workflow with `rotate_runtime_logins=true`. It writes new secret
  versions, the logins job re-keys `pv_pilot_api`/`pv_pilot_worker`/`pv_pilot_realtime`, and the API and
  Worker revisions restart. Expect a few seconds of errors while the restart completes. Never delete these secrets:
  the vault has purge protection, so a deleted name stays blocked for 90 days.
- **PostgreSQL administrator:**
  1. `az postgres flexible-server update -g <rg> -n <pg> --admin-password <new>`.
  2. Write the same value as a new version of `pg-admin-password`.
  3. Run the workflow; it re-derives `pg-migrate-connection`.
- **EmailLookup:** add `paquetenvia-email-lookup-key-2` and wire version 2 (auth-001 §9).

### 6.7 Troubleshooting

- **The revision check failed** (*Check that the new API, Worker and Web revisions serve this run's images*):
  - *"latest revision ... is not ready ... after about 10 minutes"*: the new revision never passed its probes, and the
    previous revision, if any, still serves. Read why with the command in the error,
    `az containerapp logs show --name <app> --resource-group <rg> --type system`, then the app's console logs (below).
    A setting or secret the app refuses to start without shows up there.
  - *"... is ready but active=..., healthState=..."*: the revision started but is inactive or not `Healthy` after the
    wait. `az containerapp revision list -n <app> -g <rg> -o table` shows every revision with its state.
  - *"... is ready but runs '...', not this run's image (...) after about 10 minutes"*: for the whole wait the latest
    ready revision ran another image (the error names the revision, the image it runs and this run's image), so stage
    4 did not apply this run's image. Read the stage 4 output and run the workflow again.
- **The images step failed:**
  - *"tag paquetenvia-<image>:<sha> is not locked on sha256:..."*: after the push (or on reuse) the tag did not read
    back on the digest this run deploys with `writeEnabled` false. Do not unlock anything; read the tag with
    `az acr repository show --name <registry> --image paquetenvia-<image>:<sha>` and compare its digest with the run
    log (§6.2).
  - *`docker push` is refused (`denied: ...`)*: the tag already exists and is locked, so the registry refused to
    replace it (it appeared after the step looked). Run the workflow again; it then reuses that tag.
  - An `az acr repository` read that fails stops the step before any build: check the registry name and the
    deployer's role (bootstrap step 5).
- **Job console logs:** Log Analytics →
  `ContainerAppConsoleLogs_CL | where ContainerJobName_s startswith "job-pv-pilot" | order by TimeGenerated desc`.
- **App logs:** `ContainerAppConsoleLogs_CL | where ContainerAppName_s == "ca-pv-pilot-api"`. The logs
  are JSON and carry no PII by contract.
- **An OBS-002 alert fired:** open the workbook *Paquetenvia pilot operations (OBS-002)* or run the
  rule's query from Azure Monitor → Alerts → the alert → *View query results*. The query shows the
  lane, job, app or status counts that tripped it (§10). For `sqr-pv-pilot-privacy-retention`, `Cycles` 0 means no
  cycle line of the job reached the workspace in 3 hours (the job stopped, or its lines did not arrive), and
  `CappedCycles` above 0 means a cycle left records for the next one; both can hold at once. What to do is in
  `borrados-automaticos-modo-conteo.md` §3. For `sqr-pv-pilot-idempotency-purge`, `Cycles` 0 means no cycle line of the
  OPS-003 purge reached the workspace in the hour, and `Cycles` above 0 with `Successes` 0 means every cycle failed; a
  resolved alert does not prove there is no backlog. What to do is in `docs/development/ops-003-operational-cleanup.md`.
- **PostgreSQL connections:** B1ms has `max_connections` 50, of which Azure reserves 15, so 35 are user
  connections. SCL-007 gives each process one pool per database role: the API's `paqueteria_app` pool (10) and its
  realtime dispatcher pool (`paqueteria_realtime`, 4), and the Worker's `paqueteria_worker` pool (10), 24 in all
  (`docs/development/scl-007-pool-per-role.md`). The sizes come from `DatabasePools` (defaults in each image's
  `appsettings.json`) and replace the `Maximum Pool Size=5` of the runtime secrets. Each process refuses to start when
  the three values of its own configuration sum to more than 24, but it cannot see the other process's values, so the
  24 holds only when both apps carry the same three. Change the sizes only by setting all three variables,
  `DatabasePools__ApplicationMaximumPoolSize`, `DatabasePools__RealtimeMaximumPoolSize` and
  `DatabasePools__WorkerMaximumPoolSize`, with identical values on both `ca-pv-pilot-api` and `ca-pv-pilot-worker`;
  never on one app alone. Today the Bicep sets none. The other 11 are for the migrate, verify and logins jobs
  (`Maximum Pool Size=4`), the master-data job (`Maximum Pool Size=2`, one connection per run, §6.8), the restore drill
  and administration. `too many connections` means lowering all three
  `DatabasePools__*` on both apps, identically, or moving to B2s (+≈41 USD/month, over budget).
- **A PostgreSQL connection alert fired** (`mar-pv-pilot-pg-connections-warning` at 28,
  `mar-pv-pilot-pg-connections-critical` at 33): follow §10.2.
- **A PostgreSQL resource alert fired** (`mar-pv-pilot-pg-cpu-warning`, `-memory-warning`, `-storage-warning` or
  `-cpu-credits-warning`): follow §10.3.
- **Realtime dispatcher not ready:** `/health/ready` reports `realtime_outbox_dispatcher` unhealthy when
  `pg-realtime-runtime-connection` is missing or its login is not `pv_pilot_realtime` (member of
  `paqueteria_realtime` only), when the Notifications lane step `20261012000100_AddRealtimeDispatcherRole` has not
  run, or when the login is a member of any other role (directly or through a chain) or has SUPERUSER, BYPASSRLS,
  CREATEROLE, CREATEDB, REPLICATION or INHERIT. Re-run the workflow (it regenerates a missing secret and the logins job
  resets the attributes and the direct memberships).
- **TLS:** connection strings use `SSL Mode=VerifyFull`. If the image's CA bundle ever lacks the
  PostgreSQL certificate chain, the migrate job fails at connect. Fix the CA bundle; do not downgrade
  to `Require` without an owner decision.

### 6.8 Master data (MDM-001, route S2 "Contenedor privado + job")

The MDM-001 operator loader (`master-data-load`, owner decision MDM-001-OPERATOR-LOADER) loads a reviewed
`paquetenvia.master-data.v1` file (cities, service areas, operating zones, tariffs and driver profiles; format and
error codes in `docs/development/mdm-001-master-data-loader.md`) into the private pilot database. Route S2
(MDM-001-DRIVER-SUB-2026-11-06, owner answers S2 "Contenedor privado + job" and S6 "Nadie la ve ni la teclea"; built
without waiting for NTF-008 by owner answer T3, MDM-001-PILOT-INFRA-2026-12-23):

- the owner uploads the reviewed file to the private Blob container `master-data`, with a temporary role of their own;
- the owner starts `job-pv-pilot-mdm` inside the VNet, first as a dry run and then for real. The job reads the file and
  its Key Vault connection with its own identity `id-pv-pilot-mdm`, and loads as the operator login
  `pv_pilot_master_data`, a member of `paqueteria_master_data_loader` only;
- that login exists only while the owner opts in (`PILOT_MASTER_DATA_LOADS=enabled`). Its password is generated by the
  workflow, lives only in Key Vault (`pg-master-data-connection`) and nobody sees or types it; PostgreSQL receives only
  its SCRAM verifier (§2 "Database roles", §4). The workflow deploys the job on every run but never starts it.

**What may be loaded (decision log as of 2026-12-24):**

- **Cities:** only `America/Mazatlan` (MDM-001-TZ-MAZATLAN-ONLY-2026-10-02), in a load for the PLATFORM organization;
  each organization's own load can only reference existing ACTIVE cities. Cities come first.
- **Service areas and operating zones:** real zones require GATE-010 resolution or explicit owner scoping (AI-08
  MDM-001). No decision-log row resolves or scopes GATE-010 for zones yet: GATE-010-VEHICLE-ELIGIBILITY-PILOT-2026-10-20
  covers only the vehicle eligibility rules, and GATE-010 stays open for zones, hours, prohibited items and SLA.
- **Tariffs:** GATE-011 is resolved (GATE-011-VAT-INCLUDED-2026-09-29): every new tariff rule must be `VAT_INCLUDED`
  (`MDM001_TARIFF_TAX_MODE_NOT_ALLOWED` otherwise, also in a dry run).
- **Driver profiles:** GATE-007 is resolved by GATE-007-PRIVACY-NOTICE-2026-12-11 (GATE-007-PRIVACY-DRAFT stays in
  the log as history), and the owner confirmed that the approved notice closes GATE-007 for this load
  (GATE-007-DRIVER-PROFILES-2026-12-24, answer U2). The notice covers only the profile that platform staff load:
  business, city, vehicle type and status; driver location and documents stay off. Driver profiles need both
  `master-data-gate ... --gate-007-closed` (step 2) and `--allow-real-driver-profiles` on the load (step 5); without
  the first, the database refuses every `driver_profiles` entry (`MDM001_DRIVER_PROFILES_REQUIRE_GATE_007`). Each
  driver is named by their AuthCenter `sub` (`identity_subject`, S7) and must already be an ACTIVE user with an ACTIVE
  DRIVER membership of the loaded organization.
- The pilot database is `REAL`: it refuses every `SYNTHETIC` file, so the examples in `tests/fixtures/mdm-001/` cannot
  be loaded into it.
- The loader role is a platform-operator capability, not a tenant boundary: whoever runs the job can load any
  organization's master data. Only the owner starts it, and the login exists only while the owner opts in.

**Before the first load:**

- `job-pv-pilot-migrate` has applied the Pricing lane, including `20260928000100_AddMasterDataLoader` and
  `20261106000100_ResolveDriverIdentitySubjectInMasterDataLoader` (the `assert` job shows `Pricing: APPLIED`). On a
  pilot database whose baseline predates MDM-001, the lane's Azure bridge stops with
  `E002_EFFECTIVE_ROLE_CAPABILITY_MISSING` until an Azure administrator has created
  `paqueteria_master_data_executor NOLOGIN BYPASSRLS` (with SET for the deployment role) and
  `paqueteria_master_data_loader NOLOGIN NOBYPASSRLS` (granted to the deployment role only
  `WITH ADMIN TRUE, INHERIT FALSE, SET FALSE`: it administers the role but no member of the migrator may be able to use
  the loader); nothing is written before that check.
- The PLATFORM organization exists (§6.1 step 10) and you know its `organization_id`, and the `organization_id` of each
  organization whose data you load. `https://paquetenvia.com/api/v1/me/organization-contexts` lists the organizations of
  whoever is signed in: you see the PLATFORM organization there, and a member of each business sees that business.

**Runbook.** In Azure Cloud Shell (bash). Steps 1 and 7 set a variable of the `azure-pilot` environment, with the
GitHub CLI as shown or on the environment's page in GitHub (*Settings → Environments → azure-pilot*):

1. **Opt in and redeploy.** Set the `azure-pilot` variable and run the workflow as in §6.2:

   ```bash
   gh variable set PILOT_MASTER_DATA_LOADS --env azure-pilot --repo Eduard0corona/Paquetenvia --body enabled
   ```

   The run generates the master-data credential the first time (later runs keep it, like a runtime login, unless
   `rotate_runtime_logins` is set or the PostgreSQL server changed), passes `masterDataLoads=true` to `jobs.bicep`,
   and the logins job creates `pv_pilot_master_data`. Check that the run summary says
   `master-data loads (MDM-001, README §6.8): true`, and in Log Analytics:
   `ContainerAppConsoleLogs_CL | where ContainerJobName_s == "job-pv-pilot-logins" | where Log_s has "RUNTIME_LOGINS_OK" | order by TimeGenerated desc`
   shows `master_data=pv_pilot_master_data`. On the first run after opting in, the two Key Vault role assignments are
   new: if the logins job fails reading `pg-master-data-login-verifier` (Key Vault 403), Azure RBAC had not reached it
   yet; run the workflow again.
2. **Record the deployment class, once.** In an execution of `job-pv-pilot-migrate` (same image, identity and
   migration connection; only this execution's arguments change, exactly as `platform-bootstrap` in §6.1 step 10):

   ```bash
   RG=rg-pv-pilot
   JOB=job-pv-pilot-migrate
   PLATFORM_ORG='<organization_id of the PLATFORM organization>'
   az containerapp job show -g "$RG" -n "$JOB" --query properties.template -o json > pv-gate.json
   python3 - "$PLATFORM_ORG" <<'PY'
   import json, sys
   template = json.load(open("pv-gate.json"))
   container = template["containers"][0]
   container["args"] = ["master-data-gate", "--connection-env", "PAQUETERIA_MIGRATION_CONNECTION",
                        "--deployment-class", "REAL", "--platform-organization-id", sys.argv[1]]
   json.dump({"containers": [container]}, open("pv-gate.json", "w"))
   PY
   execution="$(az containerapp job start -g "$RG" -n "$JOB" --yaml pv-gate.json --query name -o tsv)"
   rm -f pv-gate.json
   az containerapp job execution show -g "$RG" -n "$JOB" --job-execution-name "$execution" --query properties.status -o tsv
   ```

   Then `ContainerAppConsoleLogs_CL | where ContainerJobName_s == "job-pv-pilot-migrate" | where Log_s has "MDM001_GATE" | order by TimeGenerated desc`
   shows `MDM001_GATE_SET deployment_class=REAL gate_007_closed=false (audited)`. Every change is audited
   (`MASTER_DATA_GATE_CHANGED`, PLATFORM organization) and a REAL database is never made SYNTHETIC again. GATE-007 is
   closed for driver profiles (GATE-007-DRIVER-PROFILES-2026-12-24): only to load driver profiles, run it again with
   `"--gate-007-closed"` appended to the arguments; the line then says `gate_007_closed=true`. The operator login can
   neither read nor change this marker.
3. **Upload the reviewed file with a temporary role.** Give yourself *Storage Blob Data Contributor* on the
   `master-data` container only (you are a subscription Owner, so you can; Owner alone has no access to blob data),
   then upload with your Entra sign-in (shared keys are disabled, so `--auth-mode login` is required):

   ```bash
   RG=rg-pv-pilot
   ACCOUNT="$(az deployment group show -g "$RG" -n env001-platform --query properties.outputs.storageAccountName.value -o tsv)"
   SCOPE="$(az storage account show -g "$RG" -n "$ACCOUNT" --query id -o tsv)/blobServices/default/containers/master-data"
   ME="$(az ad signed-in-user show --query id -o tsv)"
   az role assignment create --assignee-object-id "$ME" --assignee-principal-type User \
     --role "Storage Blob Data Contributor" --scope "$SCOPE" --output none
   # Azure RBAC can take a few minutes to apply; retry the upload if it answers 403.
   FILE=./2026-12-platform-cities.json        # the reviewed file, uploaded to Cloud Shell
   BLOB=2026-12-platform-cities.json          # its name in the container
   az storage blob upload --auth-mode login --account-name "$ACCOUNT" --container-name master-data \
     --name "$BLOB" --file "$FILE" --overwrite false --only-show-errors
   ```

   Give every file version a new name (up to 9 `/`-separated segments of letters, digits, `.`, `_` and `-`, each
   starting with a letter or digit), and never a name that says anything about a person: the job prints the account,
   container and blob name, and the execution history keeps them. With `--overwrite false` the upload refuses an
   existing name.
4. **Compute the SHA-256** of the reviewed file you uploaded:

   ```bash
   SHA="$(sha256sum "$FILE" | cut -d' ' -f1)"; echo "$SHA"
   ```

   The job reads the blob, compares its bytes with this hash before validating or connecting to anything, and refuses a
   mismatch (`MDM001_FILE_SHA256_MISMATCH`, exit 8). Keep the hash with the reviewed file.
5. **Dry run, then the real load (cities first).** Each run is an execution of `job-pv-pilot-mdm` with its whole
   argument list; the job's own template names no file, so it does nothing without them:

   ```bash
   JOB=job-pv-pilot-mdm
   ORG='<organization_id loaded by this file>'   # the PLATFORM organization for the cities file
   mdm_run() {  # mdm_run [--dry-run | --delete-after-load] [--allow-real-driver-profiles]; prints the execution name
     az containerapp job show -g "$RG" -n "$JOB" --query properties.template -o json > pv-mdm.json
     python3 - "https://${ACCOUNT}.blob.core.windows.net/" "$BLOB" "$SHA" "$ORG" "$@" <<'PY'
   import json, sys
   account_url, blob, sha, organization, *flags = sys.argv[1:]
   template = json.load(open("pv-mdm.json"))
   container = template["containers"][0]
   container["args"] = ["master-data-load", "--connection-env", "PAQUETERIA_MASTER_DATA_CONNECTION",
                        "--blob-account-url", account_url, "--blob-container", "master-data", "--blob-name", blob,
                        "--expected-sha256", sha, "--organization-id", organization, *flags]
   json.dump({"containers": [container]}, open("pv-mdm.json", "w"))
   PY
     az containerapp job start -g "$RG" -n "$JOB" --yaml pv-mdm.json --query name -o tsv
     rm -f pv-mdm.json
   }
   execution="$(mdm_run --dry-run)"; echo "$execution"
   az containerapp job execution show -g "$RG" -n "$JOB" --job-execution-name "$execution" --query properties.status -o tsv
   ```

   Repeat the last line until it no longer says `Running`, then read the run in Log Analytics:
   `ContainerAppConsoleLogs_CL | where ContainerJobName_s == "job-pv-pilot-mdm" | order by TimeGenerated desc`.
   A dry run prints `MDM001_SOURCE source=blob account=... container=master-data blob=... bytes=... sha256=...`, then
   `MDM001_DRY_RUN ... (nothing written)`, the counts per entity and one line per change
   (`CREATE|UPDATE section[n] fields=...`), never the file's content. Review them against the reviewed file. Then run
   the real load:

   ```bash
   execution="$(mdm_run --delete-after-load)"; echo "$execution"
   ```

   It prints `MDM001_LOAD_OK load_id=<uuid> ...` and, with `--delete-after-load`, `MDM001_BLOB_DELETED ...` after the
   commit. Without that flag the file stays in the container until you delete it
   (`az storage blob delete --auth-mode login --account-name "$ACCOUNT" --container-name master-data --name "$BLOB"`).
   Then repeat the upload of step 3 (you already have the role), step 4 and step 5 for each organization's file, in the
   same Cloud Shell session (they reuse `RG`, `ACCOUNT` and `ME`), with that file's `ORG`, `FILE`, `BLOB` and `SHA`. A
   re-run of the same file changes no master data.
   - Driver profiles (GATE-007 closed for them by GATE-007-DRIVER-PROFILES-2026-12-24): step 2 with
     `--gate-007-closed`, then `mdm_run --dry-run --allow-real-driver-profiles` and
     `mdm_run --delete-after-load --allow-real-driver-profiles`.
   - Exit codes (the execution shows `Failed` for any but 0): 2 the arguments (nothing was read); 5 a failure outside
     the loader's own checks, such as reading the Key Vault connection (never opted in, or RBAC not applied yet) or
     connecting with a login that no longer exists (opted out); 8 the file (unreadable blob, size, SHA-256
     or content: `MDM001_VALIDATION_ERROR section[n].field: CODE` lines); 9 the database refused it (nothing written);
     10 a gate (GATE-007, or a login that is not the operator login); 11 the load committed but the blob could not be
     deleted: delete it by hand as above, before step 6.
6. **Remove your role** when the uploads and loads are done:

   ```bash
   az role assignment delete --assignee "$ME" --role "Storage Blob Data Contributor" --scope "$SCOPE"
   ```

7. **Opt out and redeploy** when no more loads are planned:

   ```bash
   gh variable set PILOT_MASTER_DATA_LOADS --env azure-pilot --repo Eduard0corona/Paquetenvia --body disabled
   ```

   Run the workflow again. The summary says `false`, the logins job no longer receives the verifier and drops the
   login (`RUNTIME_LOGINS_OK ... master_data=absent`). The job, its identity, the empty container and the two Key Vault
   secrets stay; the connection names a login that no longer exists, so a run fails at its login. The next time you
   plan loads, start again at step 1.

**Where each run leaves its references:**

- **Log Analytics** (30 days): the job's console lines above (`MDM001_SOURCE` with account, container, blob, size and
  SHA-256; `MDM001_DRY_RUN` or `MDM001_LOAD_OK load_id=...`; counts and changes; `MDM001_BLOB_DELETED`). No content of
  the file, no names, no coordinates, no user identifiers.
- **The audit row:** each real load writes one append-only `MASTER_DATA_LOADED` row in `platform.audit_logs` for the
  loaded organization (`entity_id` = the printed `load_id`, `request_id` `mdm-001`), with the file's SHA-256, the SHA-256
  PostgreSQL computed of the document, the counts and a pseudonymous `operator_ref` (a random UUID per operator login,
  kept in the platform-only `platform.master_data_operator_refs`, never the login itself or a hash of it, since tenants
  can read their audit rows; rows written before the MDM-001 hardening keep the former SHA-256 format). A dry run
  writes nothing.
- **The execution name** printed by `az containerapp job start` (also in
  `az containerapp job execution list -g "$RG" -n job-pv-pilot-mdm -o table`). The execution history keeps that run's
  arguments (blob name, SHA-256 and organization id), readable by whoever can read the resource group; none of them is
  a secret.

Keep the reviewed file, its SHA-256, the execution name and the `load_id` with the change record.

**Retention of the uploaded file.** A file the job deletes with `--delete-after-load`, or that you delete by hand, stays
recoverable for 30 days under the storage account's blob soft delete, the same 30 days the proof photos have
(ADP-001-PHOTO-SOFT-DELETE-30D-2026-10-20, guard P12); deleting the whole container would not shorten it (container soft
delete, also 30 days), and a blob uploaded over an existing name keeps the earlier bytes as a soft-deleted snapshot for
30 days. Only then is it gone. The retention rules draft (`docs/legal/reglas-de-retencion-borrador.md` §2.3), from
which the approved privacy notice (GATE-007-PRIVACY-NOTICE-2026-12-11, section 7) took its retention periods, lists that
30-day Blob soft delete only for the proof photos; neither the draft nor the notice lists the master-data files. Zones
and tariffs are business data, but a file that carries driver profiles holds personal data, so its 30 days after
deletion are still to be added to the retention rules.

Details, format and error codes: `docs/development/mdm-001-master-data-loader.md`.

## 7. Security notes

- **PostgreSQL:** no public endpoint. Only the VNet reaches it, and every database action runs as a
  Container Apps Job inside the VNet. The runner never connects to it.
- **Blob Storage:** the endpoint stays **public** (owner-accepted: PILOT-BLOB-PUBLIC-ENDPOINT, 2026-09-28). AI-01 §4.16 requires drivers to upload proof bytes
  directly with a signed URL, so phones must reach it from the internet.
  - Anonymous access and shared-key access are disabled. Every request needs Entra ID or a
    user-delegation SAS, which carries no `t`/tags permission.
  - The Container Apps subnet is listed as a virtual-network rule with the free service endpoint.
    With `defaultAction: Allow` this rule is **inert by design**: it grants nothing extra. It is kept
    so that switching `defaultAction` to `Deny` later keeps the workloads' access and cuts off only
    browsers.
  - A private endpoint (about 7.30 USD per month) would not help: phones are not in the VNet.
  - The private `master-data` container (MDM-001 route S2) has one role: *Storage Blob Data Contributor* for
    `id-pv-pilot-mdm`, the smallest allowlisted role that can read a file and delete it (`--delete-after-load`). The API
    can sign user-delegation SAS only within its own roles, and it has none on that container, so no SAS it signs
    reaches it. The owner uploads with a temporary role of their own (§6.8).
- **Key Vault (PILOT-KEYVAULT-PRIVATE-APP-READ):** `defaultAction: Deny`, `bypass: None`, and only the
  Container Apps subnet admitted.
  - The apps and jobs read their secrets themselves with their managed identities (§4).
  - The GitHub runner, or the owner's Cloud Shell, gets a temporary `/32` rule only around its secret
    access, and the rule is always removed.
  - Guard P13 fails if the vault is not deny-by-default or if the workflow stops closing its rule.
- **ACR:** public endpoint with Entra RBAC only. The GitHub-hosted runner pushes images, and ACR Basic
  has no network rules. It pushes an image only when its tag `paquetenvia-<image>:<sha>` does not exist yet, and
  locks the tag right after (`--write-enabled false`), so no run can replace the bytes a commit's tag names
  (ENV-001-ROLLBACK-REUSES-IMAGE-2026-10-21, §6.2). The deployer's *Contributor* already covers that lock: on a
  registry in *RBAC Registry Permissions* mode it has full data plane access, the same access the push needs.
- **Deployer:** *Contributor* plus *Role Based Access Control Administrator* on the resource group
  only, constrained by an ABAC condition to the seven roles the templates assign (see bootstrap).
  The templates never assign Owner, Contributor, User Access Administrator, Storage Blob Data Owner or
  any tag-writing role (guard P14).
- **Proof verdict tag:** neither workload can write blob index tags. The Worker reads the Defender
  verdict through a custom role with only `blobs/tags/read`.

## 8. Static guards (`tools/azr-001/env001_pilot_guards.py`)

The 29 guards (P00–P28) run on the compiled ARM output, the workflow, the pilot Dockerfiles and the restore drill
script:

- **Resources:** only authorized resource types and exactly seven workloads (since MDM-001, `job-pv-pilot-mdm`). Redis,
  Azure SignalR, Front Door and PostgreSQL firewall rules are rejected.
- **Workflow:**
  - `workflow_dispatch` only, `permissions: {}`, the `azure-pilot` environment and concurrency, and
    every third-party action pinned by SHA.
  - No `${{ }}` inside `run:`.
  - The 13/13 `deploy-gate`, image digests and the GATE-007/GATE-012 checks are present.
  - Every job that runs a guard tool first sets up Python and installs `PyYAML==6.0.3` (P20).
- **Secrets and settings:**
  - Secrets come only from Key Vault, read by the application. The per-workload mappings equal the per-secret RBAC, and there are no Container Apps secrets or `secretRef`.
    The master-data verifier mapping of the logins job is an opt-in mapping: P06 compares it with its own RBAC array
    (`masterDataVerifierSecretNames`), and P28 checks that only `masterDataLoads` adds it.
    P06 includes `TelemetryPseudonym:Keys:1` for the API and the Worker and treats `TelemetryPseudonym__Keys__*` as
    sensitive, so the key can never be a plain setting.
  - Workloads run as `Production`/`PILOT_REAL_PEOPLE`, with no Mock or Synthetic values.
- **Replicas and migrations:** a single API and Worker replica on `InProcess`. Migrations run only
  through the canonical migrator jobs (`apply`, `runtime-logins`, `assert` and `master-data-load`, each manual and
  without retries), and the pilot db-ops image contains no DevSeed.
- **Routing:** the exact same-origin rules, with internal ingress for API and Web.
- **Data services:**
  - PostgreSQL is private, version 18, with ≥ 7-day backups, secure transport and the extension
    allowlist, in a VNet-injected Consumption environment.
  - Storage flags and Defender scanning are set. Blob versioning is off, and blob and container soft delete are on
    for exactly 30 days with no permanent delete (P12, ADP-001-PHOTO-SOFT-DELETE-30D-2026-10-20). The blob containers
    are exactly `proofs` and `master-data`, both private. P12 also checks the photo term of RETENTION-DELETIONS-2026-12-26
    against the compiled soft delete: 330 days plus the soft delete days plus 5 days is at most 365.
  - Key Vault denies public traffic (only the Container Apps subnet, no bypass, no standing IP rule) and has RBAC, purge protection and wrap-only RSA keys of at least 3072 bits.
- **RBAC:** role assignments stay within the allowlist.
- **Cost:** the 100 USD budget exists and the log cap is set.
- **ADP-001 and web:**
  - The ADP-001 configuration contract is wired.
  - Business settings cannot override platform settings (P17; `TelemetryExport__`, `TelemetryPseudonym__`,
    `PrivacyRetention__` and `Orders__IdempotencyLifetimeMinutes` are platform-managed). Driver eligibility entries
    follow the API's start rules (P17), and `settings-check` also requires them for every vehicle type (§4).
  - The web image is a BFF build.
  - The Worker runs the OPS-003/OPS-004 cleanups with the contract values and `privacy.retention` enabled in
    count-only mode, with no other `PrivacyRetention__` setting and none on another workload (P19).
  - The API and the Worker set `Orders__IdempotencyLifetimeMinutes` to exactly `1440`, spelled exactly so, and no
    other workload sets it (P19, ORDER-KEY-LIFETIME-PILOT-2026-12-27).
- **Observability (P21, OBS-002):**
  - exactly the seven alert rules, every 5–15 minutes, costing at most 5 USD per month; the privacy retention rule
    only while the Worker runs `privacy.retention`, over 3 hours, firing on no cycle or a capped one; the idempotency
    purge rule only while the Worker runs the OPS-003 purge, over 1 hour, firing on no successful cycle;
  - stateful rules on the pilot workspace;
  - one action group, e-mail only, bound to a parameter without a default;
  - queries read only the Container Apps log tables and the allowlisted event properties;
  - the workflow checks the parameters file.
- **PostgreSQL connection and resource alerts (P01 and P21, SCL-007):**
  - `Microsoft.Insights/metricAlerts` only in `observability.bicep` (P01), and there exactly six, each one literal
    global resource: `mar-pv-pilot-pg-connections-warning`, `mar-pv-pilot-pg-connections-critical`,
    `mar-pv-pilot-pg-cpu-warning`, `mar-pv-pilot-pg-memory-warning`, `mar-pv-pilot-pg-storage-warning` and
    `mar-pv-pilot-pg-cpu-credits-warning`; any other metric alert is refused, a second level for a resource alert and
    one on Application Insights included;
  - each watches only the server in service, `[resourceId(..., parameters('postgresServerName'))]` (P25 pins the
    parameter to `PILOT_POSTGRES_SERVER_NAME`): the Maximum of `active_connections`
    over 5 minutes (`PT5M`), every minute (`PT1M`), `GreaterThanOrEqual` 28 with severity 2 and 33 with severity 1,
    one static criterion with no dimension, enabled and stateful;
  - the resource alerts watch the same server, every minute (`PT1M`), severity 2, one static criterion with no
    dimension, enabled and stateful: `cpu_percent` Average over 30 minutes (`PT30M`) `GreaterThanOrEqual` 70,
    `memory_percent` Maximum over 5 minutes `GreaterThanOrEqual` 80, `storage_percent` Maximum over 5 minutes
    `GreaterThanOrEqual` 70 and `cpu_credits_remaining` Minimum over 5 minutes `LessThanOrEqual` 72;
  - the only action is the pilot action group, with no webhook, and the observability template contains no e-mail
    address;
  - the server SKU stays `Standard_B1ms`, whose 35 user connections and 288 CPU credits the thresholds belong to, and
    its template disk stays 32 GiB (`storageSizeGB`), the base of the storage percentage;
  - each rule counts as one time series at 0.10 USD in the 5 USD alert bound.
- **Application Insights (P21, OBS-003):**
  - exactly one `Microsoft.Insights/components`, in `platform.bicep`, in the pilot region, workspace-based on the
    pilot workspace (`IngestionMode: LogAnalytics`), IP masking kept, no ingestion sampling or own retention;
  - the API and the Worker get `TelemetryExport__Enabled` as a literal `true`/`false`, the connection string only from
    that component (by its managed name, with the same suffix as `platform.bicep`) and
    `TelemetryPseudonym__CurrentKeyVersion='1'`, and no other telemetry or `OTEL_` setting; no other
    workload gets telemetry settings;
  - alert and workbook queries read no Application Insights table and no pseudonym or role kind;
  - the workflow stops in window 2 while `paquetenvia-telemetry-pseudonym-key-1` is missing.
- **Accepted terms and privacy versions and the privacy notice address (P22, UI-001,
  TRK-PRIVACY-NOTICE-LINK-2026-12-24):** the web receives `PAQUETERIA_TERMS_VERSION` and
  `PAQUETERIA_PRIVACY_VERSION` (1 to 64 characters) and `PAQUETERIA_PRIVACY_NOTICE_URL` (1 to 512) from
  `apps.bicep` parameters without a default, no other workload receives them, `web.parameters.json` is well formed,
  and the workflow checks and deploys it.
- **API realtime dispatcher credential (P23, RTM-API-REALTIME-DISPATCHER-ROLE-2026-10-12):** with the PostgreSQL
  dispatcher on, the API maps `ConnectionStrings:PaqueteriaRealtime` from `pg-realtime-runtime-connection`; it never
  maps `ConnectionStrings:PaqueteriaWorker` or a Worker secret (the shared OBS-003 pseudonym key is not a Worker
  credential and is exempt); no other workload maps the realtime secret; and the workflow generates exactly the
  `api`, `worker` and `realtime` runtime logins.
- **Non-root images (P24, AZR-001-AC-064):** AZR-001 v0.8 says "Non-root cuando soporte runtime. Root requiere
  waiver", and no waiver exists. The workflow builds exactly the four images `deploy/azure/Dockerfile.api`,
  `deploy/azure/Dockerfile.worker`, `deploy/azure/pilot/Dockerfile.db-ops` and `deploy/azure/pilot/Dockerfile.web`,
  and the last `USER` of each final stage is non-root: `$APP_UID` (uid 1654, the `app` user) on an official
  `mcr.microsoft.com/dotnet/` base whose `APP_UID` no `ARG` or `ENV` redefines, or a literal user other than
  `root`/`0` (`node` for the web). A missing `USER`, a later `USER root` or an unresolvable variable fails.
  This workflow does not build the AZR-001 DEV-SYNTHETIC images `deploy/azure/Dockerfile.web` (`USER node`) and
  `deploy/azure/Dockerfile.db-ops` (`USER $APP_UID`), so P24 does not read them. They also run as non-root.
  `DevSyntheticNonRootImageTests` in `tools/azr-001/test_azr001_static_guards.py` applies the same check to every
  `deploy/azure/Dockerfile*`.
- **PostgreSQL server setting (P25, OPS-002-RESTORE-FOLLOWS-SERVER-2026-10-20):**
  - `platform.bicep` and `observability.bicep` take `postgresServerName` (3 to 63 characters) whose default is exactly
    the first server's name; `platform.bicep` declares the only server with that name and outputs `postgresName` and
    `postgresHost` from it; no template spells the name anywhere else;
  - the deploy job reads `PILOT_POSTGRES_SERVER_NAME` once, validates it (`postgres-server-name`) before
    `azure/login`, and before stage 2 refuses a named server that cannot be read or adopted (`az resource show` with
    the template's API version, then `postgres-adoption-check`); it passes the value to `platform.bicep` and the
    `postgresName` output to `observability.bicep`, and checks that `postgresHost` belongs to `postgresName`;
  - the connections step keeps a runtime credential only while its host (`connection-host`) is the `postgresHost`
    output and reports `runtime_logins_changed`; one step then starts a stopped API or Worker revision and restarts a
    running one when that output is `true`;
  - `restore-drill.sh` restores the `postgresName` output and checks it with the same name pattern.

  The unit tests also run the connections step and the start-or-restart step with a stand-in `az`, and scan
  `deploy/`, `.github/`, `tools/` and the operations and development docs: the name prefix appears only in the two
  defaults, the guards' prefix constant and the drill script's check, and every docs line that names the server also
  names `PILOT_POSTGRES_SERVER_NAME`.
- **Revision check and image digests (P26, ENV-001 F-05/F-06):** after stage 4 and before the smoke test, one
  unconditional step (`id: revisions`) reads this run's three images from `steps.images.outputs` and, for
  `ca-pv-pilot-api`, `ca-pv-pilot-worker` and `ca-pv-pilot-web` in that order, polls `latestRevisionName` against
  `latestReadyRevisionName` (`polls_left=40`, `sleep 15`), then requires the ready revision's
  `template.containers[].image` to equal this run's digest and the revision to be `active` and `Healthy`. A ready
  revision on another image is polled again within the same budget, never failed at once; every failure carries the
  `az containerapp logs show ... --type system` hint. The always-run summary step reads the four image
  outputs and the three serving revisions. The unit tests also run the step with a stand-in `az`: ready on the first
  poll, ready after some polls, never ready, a first deploy never ready, one poll budget for the three apps, a ready
  revision on another image that is then replaced by this run's (passes) or stays until the wait ends (fails, naming
  the revision, the image it runs and this run's image), unhealthy or inactive, a revision the start step re-activated
  after a real restore, the new revision that replaces it, and an image without a digest.
- **One image per commit, locked tags (P27, ENV-001-ROLLBACK-REUSES-IMAGE-2026-10-21):** the unconditional images
  step (`id: images`, `shopt -s inherit_errexit`, so a failure inside `build()` fails it) lists the registry's
  repositories and the tags of `paquetenvia-<image>`; when the tag `<tested_git_sha>` exists it reuses that tag's
  digest (`reusing ...`), otherwise (`building ...`) it runs the one `docker build --pull` and the one `docker push`.
  Then it locks the tag with the workflow's one `az acr repository update ... --write-enabled false` and reads it back
  (same digest, `writeEnabled` false), and reports each image right after its `build()` call, with
  `<image>_source` = `reused` or `built`, which the always-run summary shows. Nothing in the workflow unlocks,
  deletes, untags or imports an image. The unit tests run the step with a stand-in `az` and `docker` sharing one
  registry: every tag present (locked or not) is reused with no build or push and ends locked; an empty registry
  builds and pushes the four images, each locked and read back right after its push; only the missing images of the
  commit are built; a push over an existing locked tag is refused and stops the step; a tag that does not read back
  locked on the digest stops it; a failing registry read stops it before any build; a failed build stops it; a
  checkout other than `tested_git_sha` stops it before the registry.
- **Master-data job, container and opt-in login (P28, MDM-001 route S2):**
  - `jobs.bicep` takes the bool `masterDataLoads`, `false` by default. `job-pv-pilot-mdm` runs as `id-pv-pilot-mdm`
    only (image pull, Key Vault and Blob Storage); no other workload uses that identity. It is manual, with one replica
    and no retries, schedule or event trigger, and runs exactly
    `dotnet /app/migrator/Paqueteria.DatabaseMigrator.dll master-data-load --connection-env PAQUETERIA_MASTER_DATA_CONNECTION`:
    no file, blob, hash, organization or flag in the template;
  - the logins job appends the variable `loginsMasterDataVerifierEnv` (exactly mapping 4,
    `pg-master-data-login-verifier` → `PAQUETERIA_MASTER_DATA_LOGIN_VERIFIER`) only as
    `if(parameters('masterDataLoads'), ..., createArray())`, and no workload names that secret elsewhere; the two
    *Key Vault Secrets User* loops on the master-data secrets carry the condition `[parameters('masterDataLoads')]`,
    one for the logins identity on the verifier and one for `id-pv-pilot-mdm` on its connection;
  - `platform.bicep` declares the private `master-data` container (only `publicAccess: None`) in the pilot account, so
    the account's soft delete covers it; the only role on it is *Storage Blob Data Contributor* for `id-pv-pilot-mdm`,
    which holds no other role than that, AcrPull and its Key Vault secret;
  - the deploy job reads `PILOT_MASTER_DATA_LOADS` once and accepts only empty, `enabled` or `disabled` before
    `azure/login`; the connections step writes `pg-master-data-connection` and `pg-master-data-login-verifier` only
    inside its `enabled` branch, with a generated password, a SCRAM verifier and the same keep, rotate and server rules
    as a runtime login, never touching `runtime_logins_changed`, and reports `master_data_loads`; no other step names
    those secrets; stage 3 passes that output (only `true` or `false`) as `masterDataLoads`; and the workflow starts
    only the migrate, logins and verify jobs, never `job-pv-pilot-mdm`.

  The unit tests also run the connections step (opted out, opting in, kept, rotated, another server, a missing
  verifier, opting out again), stage 3 (the parameter reaches the deployment, the master-data job is never started,
  any other value stops before Azure) and the input check with a stand-in `az`, and mutate the compiled templates and
  the workflow for every rule above.

The unit tests compile the real templates whenever the pinned Bicep CLI is present (the azr-static CI
job installs it). They mutate the ARM output to prove that each guard fails closed.

The AZR-001 guards only glob `deploy/azure/*` and never read `deploy/azure/pilot/`; they still pass
31/31.

## 9. Verified here vs. pending

**Verified without Azure:**

- `bicep build` and `bicep lint` pass with the pinned v0.47.16, with no warnings.
- 29/29 pilot guards (P00–P28) and 31/31 AZR-001 guards pass, along with the guard unit tests and the CI
  tooling tests. The gitleaks scan was not re-run for OBS-002.
- The SCL-007 PostgreSQL connection and resource alerts build and lint with no diagnostic, and P21 pins them.
- The OBS-002 alert and workbook queries parse and type-check offline (Kusto language service).
- The migrator changes pass contract tests on real PostgreSQL 18/PostGIS 3.6.
- The BFF web build and `next start` with the CSP connect source work.
- The API and Worker images run as the non-root `app` user (uid 1654). With the final stage of each Dockerfile
  copied verbatim over a local `dotnet publish`, both listen on `0.0.0.0:8080` and answer `/health/live` with 200, with
  no permission error (Development configuration, so the PostgreSQL key ring and Key Vault were not exercised).
- Both db-ops images run the migrator. Before 2026-10-20 they did not copy the three lane sources under
  `src/BuildingBlocks/Paqueteria.Infrastructure` (the SCL-001 key-ring lane and the two PlatformEvolution
  migrations). Every migrator command therefore exited 3 at start ("DataProtection adoption migration is missing"),
  as uid 1654 and as root. Now both images, built locally with their final stage verbatim (only the sandbox proxy CA
  was added to the build stage), pass `verify` with all 13 lanes `VERIFIED`. The pilot image also runs `apply` and then `assert` as uid 1654 against the pinned PostGIS 18/3.6
  image. That run used a local `postgres` superuser, so it did not use `--azure-ownership-bridge`.
  `DbOpsImageArchitectureTests` fails if a file the migrator reads is not copied into every
  `deploy/**/Dockerfile.db-ops*`.
- ENV-001 F-05: CI builds every Dockerfile under `deploy/azure` (the four pilot images and the two DEV-SYNTHETIC
  ones) with the pilot workflow's build arguments, checks that none runs as uid 0 and that both db-ops images pass
  `verify`, on every PR that touches a file those images are built from and on every Foundation run
  (`docs/development/branching-and-ci.md`, *Deploy image build smoke*). Both web images must also ship only the
  production dependencies of `apps/web` and answer `GET /` with 200 from `next start`, offline, as `node`.

**Unverified until the first real deployment:**

- Public tracking token in logs (X42, `docs/development/trk-001-public-tracking.md`): the `/track/<token>` HTML and
  Next's RSC navigation responses carry the token inside Next's internal router payload, which the owner accepted.
  On the first deployment, check that neither the Container Apps ingress nor the API logs (`ContainerAppConsoleLogs_CL`,
  Application Insights requests) keep a `/track/<token>` path or a `token` query value.
- ARM-level acceptance of every property: the Defender settings API `2025-01-01`, route
  `customDomains` with `bindingType: Auto`, and HTTP validation of the apex managed certificate on a
  route.
- WebSocket upgrade and HTTP→HTTPS redirect through the route custom domain.
- That the runner-side `az` and `docker` steps behave as scripted.
- `SSL Mode=VerifyFull` from the .NET images.
- That PostgreSQL 18 is offered with private access in `mexicocentral`. AZR-001 used PG 18 there
  with public access.
- The ADP-001 adapters against real Azure. They are merged (`AzureKeyVaultPiiKeyWrapClient`,
  `AzureBlobProofObjectStorage`, `DefenderForStorageThreatScanner`) and tested offline, but they have
  never called Key Vault, Blob Storage or Defender for Storage.
- OBS-002:
  - ARM acceptance of the alert rules, action group and workbook;
  - that the JSON console line reaches `Log_s` unchanged;
  - the exact `Reason_s` values Container Apps uses for probe failures and restarts.
- SCL-007 PostgreSQL connection alerts:
  - ARM acceptance of the two metric alerts on the private server;
  - whether `active_connections` counts Azure's own `azure_superuser` connections (§10.2).
- SCL-007 PostgreSQL resource alerts (§10.3, first-deploy checks):
  - ARM acceptance of the four metric alerts, `cpu_credits_remaining` with its `LogicalServerName` dimension included;
  - the B1ms CPU credit numbers (288 at most, 12 per hour) on the real server: they come from the Bv1-series VM page,
    and the PostgreSQL pages do not restate them;
  - the disk is still 32 GiB, the base of the storage percentages; after an autogrow the same 70 % is of the larger
    disk.
- REL-001 restore drill row counts (Z18): these were checked only against a stand-in for the Azure CLI
  (`tools/azr-001/test_env001_pilot_guards.py`), not against real Azure:
  - the per-execution `az containerapp job start --yaml` override of `job-pv-pilot-verify`;
  - the `az acr repository show` reads of the image digest's tags and of the tag lock.

  The comparison itself passes contract tests on real PostgreSQL, as the administrator and as a NOSUPERUSER BYPASSRLS
  login.
- TEN-003-PLATFORM-BOOTSTRAP-2026-10-19: `az containerapp job start --yaml` with the migrate job's own template and
  new arguments (§6.1 step 10). The command itself passes contract tests on real PostgreSQL as a NOSUPERUSER
  BYPASSRLS deployment login without `paqueteria_app`; the `az` override was checked only against the Azure CLI
  source.
- Proof photo soft delete (ADP-001-PHOTO-SOFT-DELETE-30D-2026-10-20): ARM acceptance of the 30-day blob and
  container retention and the restore steps of §6.4 were not run against real Azure.
- OPS-002-RESTORE-FOLLOWS-SERVER-2026-10-20 (§6.4 real restore), checked against Microsoft Learn, the ARM reference
  and the Azure CLI source, never against Azure:
  - that ARM updates a point-in-time restored server in place when `platform.bicep` names it (every property the
    template sets was compared with what an existing restored server accepts; `postgres-adoption-check` refuses the
    cases that differ);
  - the ARM GET shape `az resource show --api-version 2024-08-01` returns (location as a display name, `state`,
    `storage.storageSizeGB`);
  - moving the six SCL-007 metric alerts to another server by redeploying their scope (the ARM reference forbids a
    scope change only for metric rules based on logs);
  - `az containerapp revision set-mode`, `deactivate` and `activate` on the API and Worker, and `apps.bicep` putting
    them back in single revision mode.
- ENV-001 F-06 revision check, checked against Microsoft Learn (*Revisions*: in single revision mode "the existing
  active revision isn't deactivated until the new revision is ready") and the ARM reference (`latestRevisionName`,
  `latestReadyRevisionName`, revision `active`, `healthState` Healthy/Unhealthy/None, `template.containers[].image`),
  never against Azure:
  - that `latestRevisionName` names the new revision once stage 4's `az deployment group create` returns (the check
    tolerates the previous revision still being reported as latest and ready: it waits within the same budget), and
    that the revision's `template.containers[].image` is the exact `<registry>/paquetenvia-<image>@sha256:...` string
    stage 4 passed;
  - what `latestReadyRevisionName` and `healthState` show right after the start step re-activates a revision stopped
    for a real restore (§6.4 step 5). The check tolerates a transient `None` or `Unhealthy` within its wait, so either
    behaviour passes once the replicas are healthy;
  - that the Web, which has no explicit probes, reports `Healthy` through the default probes Container Apps adds.
- ENV-001-ROLLBACK-REUSES-IMAGE-2026-10-21 image reuse and tag lock, checked against Microsoft Learn (*Lock a
  container image*: `az acr repository update --image <repo>:<tag> --write-enabled false` locks a tag "so that it
  can't be deleted or updated", `az acr repository show --image <repo>:<tag>` shows its attributes; *Azure Container
  Registry roles directory reference*: in *RBAC Registry Permissions* mode *Contributor* has the same full data plane
  access as *Owner*, including "repository, image, digest, and tag locking") and the Azure CLI source (`show` of a tag
  returns its `digest` and `changeableAttributes`), never against Azure:
  - the exact text a refused push prints, and that the pilot registry is in *RBAC Registry Permissions* mode (in the
    ABAC mode *Contributor* has no data plane access, and the existing push would already fail);
  - the output of `az acr repository list` and `show-tags` on a registry with no repository yet.
- OBS-003:
  - ARM acceptance of the workspace-based component;
  - that the exporter reaches the Mexico Central ingestion endpoint from inside the VNet, and the real volume
    against the 0.3 GB/day cap once the export is on.
- RETENTION-DELETIONS-2026-12-26 count-only mode (AI-08 OPS-006 part E): the job, its log lines and the guards were
  tested here (unit, PostgreSQL contract and guard tests on the compiled templates), never against Azure:
  - the Log Analytics queries of `borrados-automaticos-modo-conteo.md` against real `ContainerAppConsoleLogs_CL` rows
    (they read the same JSON console fields as the OBS-002 rules);
  - the quarantine count with `az storage blob list` and the emergency stop with `az containerapp update
    --set-env-vars` in that runbook.

## 10. Observability (OBS-002)

Details, event schema, thresholds and tests: `docs/development/obs-002-pilot-observability.md`.

- **Signals.** Nothing new is exported. The API and Worker write JSON console logs that already reach
  Log Analytics, and OBS-002 adds three low-cardinality events on top of the existing OPS-004
  retention lane result (4004):
  - `OutboxLaneSummary` (4601): one per outbox lane per minute, including idle minutes;
  - `ScheduledJobCycle` (4602): one per Worker job cycle;
  - `HttpStatusSummary` (4603): API responses by status class, one per minute.

  Their properties are fixed names and counts only; `ObservabilityArchitectureTests` enforces the
  allowlist.
- **Alerts:** stage 5 of the workflow deploys `observability.bicep`.

  | Rule | Fires when | Every |
  |---|---|---|
  | `sqr-pv-pilot-outbox-lag` | a lane's oldest claimed message waited > 5 min, its loop keeps failing, or it wrote no summary in 15 min | 15 min |
  | `sqr-pv-pilot-outbox-dead` | any message was settled DEAD | 15 min |
  | `sqr-pv-pilot-job-failure` | retention or a scheduled job failed, or retention had no success for an hour | 15 min |
  | `sqr-pv-pilot-privacy-retention` | no cycle line of the `privacy.retention` job reached the logs in 3 hours, or one of its cycles ended capped | 15 min |
  | `sqr-pv-pilot-idempotency-purge` | no cycle of the OPS-003 idempotency key purge succeeded in the last hour | 15 min |
  | `sqr-pv-pilot-readiness` | ≥ 3 probe failures, crash loops or restarts of one app in 15 min | 15 min |
  | `sqr-pv-pilot-api-5xx` | ≥ 5 API 5xx that are also ≥ 5 % of the responses in 15 min | 15 min |

  The rules are stateful: one e-mail when an alert fires and one when it resolves. They go to the
  owner's address in `observability.parameters.json`. Thresholds are template parameters; add them
  to the same file to tune them.
- **Known limit:** no approved function exposes the outbox backlog. Runtime may not `SELECT` the
  outbox (AI-01 §4.7), so lag is the wait of the messages actually claimed, plus stall detection. An
  exact backlog gauge would need a new maintenance function and a normative change.
- **Workbook:** *Paquetenvia pilot operations (OBS-002)*. It shows API responses by status class,
  Worker job outcomes, outbox lanes, and probe failures and restarts.
- **Privacy retention (count-only, AI-08 OPS-006 part E):** its `privacy.retention` cycles are ADR-034 cycles (4602),
  so a failed cycle, a dry run that counts a due record included, fires `sqr-pv-pilot-job-failure`. Its counts per step
  and rule are console lines of the Worker; the Spanish runbook `borrados-automaticos-modo-conteo.md` has the queries.
  `sqr-pv-pilot-privacy-retention` (PRIVACY-RETENTION-ALARM-2026-12-27, owner answer X30) fires when no cycle line of
  the job reached the workspace in 3 hours (a failed cycle counts as finished: job-failure reports it; on its own an
  absence does not prove the job stopped), or when a cycle ended capped: it erased its batch limit and left the rest
  for the next hour, so records may outlive their term. It is not a near-expiry alarm. Capped is not a failure (its
  4602 line says `success`); the rule reads it from the job's own cycle line, by logger category and outcome. In
  count-only mode no cycle caps. The rule exists only while the Worker runs the job (P21); the runbook says what to do
  when it fires.
- **Idempotency key purge (OPS-003):** `sqr-pv-pilot-idempotency-purge` (IDEMPOTENCY-PURGE-ALARM-2026-12-27, owner
  answers X32 and X33) fires when no 4602 line of `operations.cleanup.idempotency-keys` with outcome `success` reached
  the workspace in the last hour. Three scopes keep an unkeyed SHA-256 of a request with typed text (a transition
  reason, a resolution reason, an incident description) until the purge deletes them, once expired and older than 72
  hours: about 72 hours and 15 minutes with a healthy job and enough capacity, which is the expected timing and not a
  guaranteed maximum. Only a success counts, because a cycle that keeps failing deletes nothing after its failed batch
  and `sqr-pv-pilot-job-failure` may already be fired in count-only mode. It is a rule of its own, apart from
  `sqr-pv-pilot-privacy-retention`, which stays as it is. The rule exists only while the Worker runs the purge (P21).

### 10.1 Application Insights (OBS-003)

Details, allowlist, pseudonym and tests: `docs/development/obs-003-appinsights-export.md`.

- **Component:** `appi-pv-pilot-<suffix>` in `platform.bicep`, workspace-based on the pilot workspace, so its data
  counts against the same 0.3 GB/day cap and 30-day retention. Ingestion uses the instrumentation key in the
  connection string (Q-PR6-2, "Llave en la conexión (Recommended)"); it lives only in the API and Worker settings.
  Whoever obtains it can send fake telemetry, not read it, and fake telemetry counts against the daily cap.
- **Off until a reviewed PR:** `apps.bicep` passes `TelemetryExport__Enabled='false'`. Turning it on is a PR that
  changes that one literal to `'true'`; guard P21 refuses a parameter or any other value.
- **When:** after one week of pilot (OBS-003-EXPORT-AFTER-PILOT-WEEK-2026-10-14, owner: "Tras una semana de piloto
  (Recommended)"). Deploy without exporting, measure for one week how much of the 0.3 GB daily cap the logs use
  (`_LogOperation` and the workspace usage), and then open the PR with that number.
- **What goes out once on:** traces and metrics only (no logs; the logs stay in Log Analytics as in OBS-002).
  - 10 % of traces by trace id: API requests (not `/health/*`) and the ADR-034 scheduled job cycles (Q-PR6-1,
    "Solo tareas programadas (Recommended)"), with their outgoing HTTP calls. Never the outbox dispatch loops,
    the proof-validation poll or database spans.
  - Span attributes are allowlisted (method, route template, status, peer host and port, error type, and on
    requests with an organization the pseudonym and role kind).
  - Metrics: the application meters and the ASP.NET Core meters, with only the OBS-002 metric tag allowlist.
- **Organization pseudonym:** `v1-<32 hex>`, HMAC of the organization id under `paquetenvia-telemetry-pseudonym-key-1`.
  It is on the API's log lines (`State.OrganizationPseudonym`, `State.ActorRoleKind`) whenever a request selected an
  organization, also with the export off, and on the Worker's lines of each outbox message and of each proof photo with
  valid signed metadata, with the role kind `SYSTEM` (OBS-003-WORKER-PSEUDONYM-2026-10-14). It is never an alert,
  workbook or metric dimension.
- **Alerts:** none added.

### 10.2 PostgreSQL connections (SCL-007)

Decision SCL-007-POSTGRES-CONNECTION-ALERT-2026-10-14 (owner: "Sí, 80 % y 95 % (Recommended)" and "Máximo en 5 min,
cada minuto (Recommended)"). Pools and budget: `docs/development/scl-007-pool-per-role.md`.

- **Rules:** two metric alerts in `observability.bicep`, deployed by stage 5 with the OBS-002 alerts.

  | Rule | Fires when | Severity |
  |---|---|---|
  | `mar-pv-pilot-pg-connections-warning` | `active_connections` ≥ 28 (80 % of the 35 user connections) | 2 |
  | `mar-pv-pilot-pg-connections-critical` | `active_connections` ≥ 33 (95 %) | 1 |

  Both take the Maximum of the one-minute samples of the last 5 minutes and are evaluated every minute, so a single
  sample at the threshold sends the e-mail about 1–3 minutes later. They are stateful: one e-mail when an alert fires
  and one when it resolves, to the same action group and address as OBS-002. The thresholds are 80 % and 95 % of the
  35 user connections of the B1ms server, as AI-15 `connection_pool_utilization` asks (0.8 and 0.95). They are literal
  in the template and guard P21 pins them, so `observability.parameters.json` cannot change them.
- **Metric:** `active_connections` of `Microsoft.DBforPostgreSQL/flexibleServers`, a count sampled every minute
  ([supported metrics](https://learn.microsoft.com/en-us/azure/azure-monitor/reference/supported-metrics/microsoft-dbforpostgresql-flexibleservers-metrics)).
  Microsoft defines it as every connection in `pg_stat_activity`, whatever its state
  ([monitoring](https://learn.microsoft.com/en-us/azure/postgresql/flexible-server/concepts-monitoring)).
- **What 28 means:** the runtime pools hold 24 at most (API `paqueteria_app` 10 and `paqueteria_realtime` 4, Worker
  `paqueteria_worker` 10). The other 11 are for the migrate, verify and logins jobs (`Maximum Pool Size=4`), the
  restore drill (2) and administration. The count reaches 28 only when the pools are full and other sessions are open
  at the same time, or when something holds more than its budget.
- **Cost:** 2 time series, inside the 10 free per resource, otherwise about 0.10 USD per series per month, whatever
  the frequency ([Azure Monitor pricing](https://azure.microsoft.com/en-us/pricing/details/monitor/)).
- **When it fires:**
  1. Look at the shape in Azure Monitor: the server → *Metrics* → *Active Connections* with aggregation *Max*, and
     *Failed Connections* (`connections_failed`, which counts the connections PostgreSQL refused).
  2. Check whether a revision change, a run of the pilot workflow, a `job-pv-pilot-*` execution or the restore drill
     was running then (`az containerapp revision list`, `az containerapp job execution list`). A revision change can
     hold two sets of pools for a moment; the alert then resolves by itself and sends the resolve e-mail.
  3. Check for a manual pool override on both apps:
     `az containerapp show -n <app> -g <rg> --query "properties.template.containers[0].env[?starts_with(name, 'DatabasePools__')]"`
     for `ca-pv-pilot-api` and `ca-pv-pilot-worker`. The Bicep sets none, so any value there was set by hand. All three
     variables must be identical on both apps and sum to 24 at most (§6.7); otherwise re-run the workflow for the
     current SHA, which redeploys the apps without them.
  4. Close administration or diagnostic sessions that are no longer needed.
  5. If none of that explains it, the runtime is using its whole budget under load. Lowering the pools or moving to
     B2s (+≈41 USD/month, over the budget) needs an owner decision.

  At the critical threshold only 2 user connections are left. PostgreSQL then refuses new connections with
  `too many connections`, which shows in the API and Worker logs and in *Failed Connections*.
- **Residual risks:**
  - Microsoft does not document whether `active_connections` includes Azure's own `azure_superuser` connections. If it
    does, the alerts fire with fewer than 28 or 33 user connections, which is the safe direction. Check at the first
    deployment: while the apps are idle, compare *Active Connections* (Max) with
    `SELECT usename, count(*) FROM pg_stat_activity GROUP BY usename` run from an administration session, and record
    the difference.
  - The metric is sampled once a minute. A burst between two samples can be missed, and *Failed Connections* is
    where it would show.

### 10.3 PostgreSQL resources (SCL-007)

Decision SCL-007-POSTGRES-RESOURCE-ALERTS-2026-10-20 (owner: "CPU, memoria y disco (Recommended)", "Un nivel, de aviso
(Recommended)", "CPU 70, memoria 80, disco 70 (Recommended)", "Sí, agregarla (Recommended)" and "Menos de 72 (25 %)
(Recommended)").

- **Rules:** four metric alerts in `observability.bicep`, deployed by stage 5 with the connection alerts (§10.2). Each
  has one level, the warning (severity 2), is evaluated every minute and is stateful: one e-mail when it fires and one
  when it resolves, to the same action group and address as OBS-002.

  | Rule | Fires when | Over |
  |---|---|---|
  | `mar-pv-pilot-pg-cpu-warning` | `cpu_percent` Average ≥ 70 % | 30 minutes |
  | `mar-pv-pilot-pg-memory-warning` | `memory_percent` Maximum ≥ 80 % | 5 minutes |
  | `mar-pv-pilot-pg-storage-warning` | `storage_percent` Maximum ≥ 70 % (22.4 of the 32 GiB) | 5 minutes |
  | `mar-pv-pilot-pg-cpu-credits-warning` | `cpu_credits_remaining` Minimum ≤ 72 (25 % of the 288 a B1ms banks) | 5 minutes |

  CPU takes AI-15 `db_cpu_utilization` (warning 0.7, window 30m, `docs/normative/v0.6/specs/AI-15_SCALABILITY_CONTRACT.yaml`
  lines 113-116), so a short peak does not fire it. The answer gives no window for the disk; it takes the Maximum over
  5 minutes every minute, as the connection alerts. The credits option was labeled "Menos de 72" and its text reads
  "Avisa con 72 créditos o menos", so the rule fires at 72 or fewer. The thresholds are literal in the template and guard
  P21 pins them, so `observability.parameters.json` cannot change them.
- **Metrics** of `Microsoft.DBforPostgreSQL/flexibleServers`, each sampled every minute with Average, Maximum and Minimum
  ([supported metrics](https://learn.microsoft.com/en-us/azure/azure-monitor/reference/supported-metrics/microsoft-dbforpostgresql-flexibleservers-metrics)):
  `cpu_percent`, `memory_percent` and `storage_percent` are percentages (dimension `ServerName`); `cpu_credits_remaining`
  is a count, "Total number of credits available to burst" (dimension `LogicalServerName`). No rule filters a dimension:
  one server, one time series per rule.
- **Cost:** with the two connection alerts, 6 time series, inside the 10 free per resource, otherwise about 0.10 USD per
  series per month (§5).
- **What each one means and what to do first:**
  - **CPU** (`mar-pv-pilot-pg-cpu-warning`): the server averaged 70 % CPU or more for half an hour. On a Burstable B1ms
    that also spends CPU credits. First, find the load: the server → *Metrics* → *CPU percent* (Avg) next to *CPU
    Credits Remaining* (Min) and *Active Connections* (Max); whether a pilot workflow run, a `job-pv-pilot-*` execution
    or the restore drill was running; and the slow or long sessions, from an administration session:
    `SELECT usename, state, wait_event_type, now() - query_start AS running_for FROM pg_stat_activity WHERE state <> 'idle' ORDER BY running_for DESC NULLS LAST`.
    The workbook (§10) shows whether API traffic or the outbox lanes grew at the same time. If it is the pilot's real
    load, a larger size needs an owner decision (B2s +≈41 USD/month, over the budget).
  - **CPU credits** (`mar-pv-pilot-pg-cpu-credits-warning`): 72 credits or fewer are left. A B1ms banks at most 288 and
    up to 12 per hour: it gains credits while its CPU stays below the 20 % baseline and spends them above it. At full
    CPU it loses about 0.8 per minute, so 72 leave about an hour and a half. With none left the server is held at 20 %
    CPU, and Microsoft warns of "severe performance degradation, connection timeouts, and delays or transient failures
    in management operations until credits rebuild"
    ([compute](https://learn.microsoft.com/en-us/azure/postgresql/compute-storage/concepts-compute)). First, the same
    load check as for CPU. Microsoft advises not to restart or scale the server while credits are near zero; if they
    run low often, a larger Burstable size or another tier needs an owner decision. Expect this alert right after the
    first deploy: the Bv1-series page gives a B1ms 30 initial credits, under the 72 threshold, so it can fire at once and
    resolves by itself once the server banks more than 72 (about 3.5 hours at 12 per hour under light load). It may
    do the same after the server is stopped and started; note what happens at the first deploy (§9).
  - **Memory** (`mar-pv-pilot-pg-memory-warning`): some minute of the last 5 reached 80 % of the 2 GiB. First, *Memory
    percent* with Max and Avg, to tell a peak from a steady level, next to *Active Connections* (each connection takes
    memory) and *CPU percent*, and the long sessions as for CPU. If it stays high under normal load, a larger size
    needs an owner decision.
  - **Storage** (`mar-pv-pilot-pg-storage-warning`): 70 % of the disk is used, 22.4 of the 32 GiB. Autogrow is on: when
    less than 20 % is free (80 % used) Azure doubles the disk to 64 GiB, and "that doubling also doubles the storage
    cost" (about 4.05 to 8.10 USD per month, §5); storage only scales up, never down. The server turns read-only "when
    the storage usage reaches 95 percent, or when the available capacity is less than 5 GiB", about 84 % of 32 GiB, and
    autogrow does not trigger when the space goes to write-ahead log
    ([storage](https://learn.microsoft.com/en-us/azure/postgresql/compute-storage/concepts-storage),
    [autogrow](https://learn.microsoft.com/en-us/azure/postgresql/scale/how-to-auto-grow-storage)). First, see what
    grows: *Storage percent*, *Storage used* and *Transaction Log Storage Used* over the last days, and the database size
    from an administration session (`SELECT pg_size_pretty(pg_database_size('paqueteria'))`); then check that the
    OPS-004 retention runs (the workbook and `sqr-pv-pilot-job-failure`). Autogrow then happens on its own at 80 %;
    whether to clean up first or accept the larger disk, which doubles its cost for good, is an owner decision.
- **First-deploy checks:**
  - The credit numbers (288 at most, 12 per hour, 20 % baseline) are those of the Bv1-series VM page
    ([Bv1-series](https://learn.microsoft.com/en-us/azure/virtual-machines/sizes/general-purpose/bv1-series)); the
    PostgreSQL pages do not restate them. On the real server, read *CPU Credits Remaining* (Max) after a quiet day, when
    it should approach 288, and record the value. If it is different, 72 is no longer 25 % and the threshold needs a new
    owner decision.
  - The storage percentages assume the 32 GiB disk of `platform.bicep`; P21 refuses another `storageSizeGB` in the
    template. Check the real size (`az postgres flexible-server show -n <server> -g <rg> --query storage`, where
    `<server>` is `PILOT_POSTGRES_SERVER_NAME` or, while it is empty, `pg-pv-pilot-<suffix>`).
    After an autogrow the disk is 64 GiB, so 70 % means 44.8 GiB; the threshold then needs a new owner decision.
