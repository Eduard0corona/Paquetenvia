# Branching and CI

How changes move from a task branch to `main`, which workflow validates each step, and how to re-run it.

## Branches

| Branch | Role | Who writes |
|---|---|---|
| `feature/*`, `fix/*` | One backlog task per branch/PR | Agents and developers (PRs in **draft**) |
| `development` | Integration branch | Only merges of PRs validated by PR Validation |
| `main` | Certified baseline; the only source for `deploy-azure-dev.yml`, `deploy-azure-pilot.yml` and `pilot-readiness.yml` | Only promotion PRs from `development`, the dependency route (including the .NET SDK pin) and authorized security remediations |

Nobody pushes directly to `main` or `development`, and nobody rebases or force-pushes shared branches. Only the owner merges.

## Normal flow: task → development → main

1. Task PR (`feature/*` → `development`). **PR Validation** (`pr-validation.yml`) runs:
   - `classify` runs the classifier (`tools/ci/classify_changes.py` + `tools/ci/change-domains.json`) from the trusted first parent `github.sha^1`. A PR cannot rewrite the rules that judge it.
   - The plan is `SELECTIVE`, `FULL` or `MAIN_BACKSYNC`. Only the jobs in `plan.required_jobs` run. Unmatched paths, CI self-changes (`CI_SELF`), dependencies (`DEPS`) and the `full-ci` label force `FULL`.
   - `PR Gate` is the single terminal check. It rejects `DEPS` changes into `development` (`PR_GATE_DEPENDENCY_CHANGE_NOT_ALLOWED`).
   - PR Validation is **not authoritative**. It produces no release evidence.
2. After merge, **Development Push Validation** (`development-push.yml`) re-validates the new `development` head. It covers normative contracts, CI/AZR tooling tests, a secret scan of the pushed range, .NET build and unit/architecture/non-PostgreSQL contract tests. It is a smoke check that catches bad merge sequences, not a gate.
3. Promotion PR (`development` → `main`). **Foundation CI** (`ci.yml`, exactly 13 jobs, `rel000` last) runs on `pull_request` → `main`. It is the authoritative gate. The PR body carries the audit: included PRs, files per PR, binaries, dependencies, normative checksums and branch divergence.
4. After the merge, Foundation CI runs again on `push` → `main`. That run (13/13 green) is the **certification** of the `main` head. `deploy-azure-dev.yml` requires it (`foundation_run_id` + `tested_git_sha`).

`main` is normally one merge commit ahead of `development` after each promotion. That commit has the same tree as the promoted `development` head, so the divergence is topological only. It is not synchronized back unless the dependency route below requires it.

## PR Validation vs Foundation CI

| | PR Validation | Foundation CI |
|---|---|---|
| Trigger | `pull_request` → `development` | `pull_request` → `main`, `push` → `main` |
| Topology | 17 jobs (normative split into `secret-scan`, `normative-contracts`, `azr-static`, plus `classify` and `pr-gate`) | 13 fixed jobs |
| Selection | Per plan (change-aware) | Always all |
| Authority | Informational for merging into `development` | Promotion gate and certification of `main` |

The 11 shared jobs must be identical in both files except for orchestration keys (`needs`, `if`). This includes `timeout-minutes`, steps, `uses` and `env`. `tools/ci/test_workflow_parity.py` enforces it. Any change to a shared job goes into **both** files in the same PR.

## Deploy image build smoke (ENV-001 F-05)

The last step of `azr-static`, *Build and smoke-test the deploy images (no push)*, is also the last step of Foundation's `normative` job, with the same body (`SEMANTIC_STEP_OWNER` in `test_workflow_parity.py`). It catches a broken Dockerfile in CI instead of during a pilot deploy. Before it, nothing built these images; for example, both db-ops images could not run the migrator until #299.

- **What it builds:** every Dockerfile under `deploy/azure`. These are the four that `deploy-azure-pilot.yml` builds and pushes (`Dockerfile.api`, `Dockerfile.worker`, `pilot/Dockerfile.db-ops`, `pilot/Dockerfile.web`) and the two DEV-SYNTHETIC ones (`Dockerfile.db-ops`, `Dockerfile.web`).
- **How:** with the deploy's build line, `docker build --pull --file <Dockerfile> --build-arg SOURCE_SHA=<tested sha> ... .`, and the deploy's build arguments. The pilot web gets an empty `NEXT_PUBLIC_TRACKING_SUPPORT_URL`, because there is no support link while GATE-001 is open. The DEV-SYNTHETIC web gets `NEXT_PUBLIC_API_BASE_URL=https://api.example.invalid`: its Dockerfile always defines that variable, and `next.config.ts` refuses an empty or non-HTTPS value.
- **Checks:** each image then runs with `--network none`. `id -u` must print a number other than 0. Both db-ops images must pass the migrator's `verify`, which needs no database and exits 0 only when every migration source the migrator reads is in the image. Both web images get two more checks:
  - **Production dependencies only.** The step lists the image's pnpm store (`/app/node_modules/.pnpm`, where pnpm keeps every installed package, linked or hoisted) and pipes it to `tools/ci/web_image_dependencies.py`. Every package there must belong to the production graph of `apps/web/pnpm-lock.yaml` at its locked version: the importer's `dependencies` and everything their snapshots link (dependencies, optional dependencies, resolved peers). Every direct dependency must be there too. A package that only a devDependency brings (`vite`, `vitest`, ESLint, TypeScript, the React types…) fails the step, before the image is started. The only devDependency the production graph links today is `@types/node` 26.1.1: `sharp` 0.35.5 declares it as an optional peer and the lockfile resolves it. It is type declarations only, and the step prints it with the package that links it.
  - **It starts.** One `docker run --rm --network none --entrypoint node <image> -e <probe>`, as the image's own user (`node`). The probe checks that the image's command, `node_modules/.bin/next`, is executable. It then calls `nextStart` from `next/dist/cli/next-start`, the function `next start` runs: its promise resolves only once the server listens and has loaded `next.config.ts` and its request handlers. Then it sends a single `GET /` (which needs no API) and exits 0 only on 200. There is no polling, retry or sleep; Foundation CI has none (REL-000 `test_174` reads `ci.yml` for them). A server that cannot start exits non-zero, and one that is not ready within 120 s fails: a missing SWC binary, for example, makes Next try to download it and hang. No port is published.
- **What it never does:** push, log in or contact Azure. It also removes its images when it ends.
- **No cross-run cache:** the repository pins no cache action. Inside the step, Docker's own layer cache lets the second web build reuse the first one's `pnpm install` and its whole `prod-deps` stage.
- **Why the web images carry production dependencies only:** the final stage of both web Dockerfiles copies `node_modules` from a `prod-deps` stage that sees only `package.json`, `pnpm-lock.yaml` and `pnpm-workspace.yaml` and runs `pnpm install --prod --frozen-lockfile`. Before, it copied the build stage's full install, so `vite`, `vitest`, ESLint, TypeScript and the rest of the dev tooling shipped. Measured on both web images built locally: 391 store entries and 489 MiB of `node_modules` before, 82 and 361 MiB now; the image goes from 1.07 GB to 911 MB uncompressed (248 MB to 221 MB compressed). `next start` needs none of them: it transpiles `next.config.ts` with the SWC binary that `next` ships as an optional dependency (`@next/swc-linux-x64-gnu`), and no `tsconfig.json` is in the image. A separate stage was chosen over `pnpm prune --prod`, which was tried too: it gives the same store, but leaves the scope directories of the packages it removed (`@vitest`, `@rolldown`, `@typescript-eslint` and ten more) in pnpm's hoisting directory, while the separate stage's `node_modules` never held a devDependency. `pnpm deploy` is meant for one package of a multi-package workspace and copies that package's files as well. Next.js `output: 'standalone'` would shrink the image further, but it changes `next.config.ts`, the start command and the runtime layout, so it is not done here.
- **When it runs:**
  - on every Foundation run;
  - in PR Validation, whenever `azr-static` runs. Besides the Dockerfiles (`AZURE`) and every web path (`WEB_*`), the `IMAGE_BUILD_INPUT` domain selects `azr-static` for `src/**`, `database/**`, `Paqueteria.sln`, `Directory.Build.props`, `.dockerignore`, `tools/Paqueteria.DatabaseMigrator/**` and `tools/Paqueteria.DevSeed/**`. `DEPS` and unmatched paths are `FULL`, so they run it too;
  - not for backend paths that no image reads, such as integration tests, compose files or `tools/*.ps1`.
- **Tests:**
  - `ImageBuildInputTests` in `tools/ci/test_classify_changes.py` proves that every tracked file the images are built from selects `azr-static`, and that the .NET project closure and every `COPY` source stay inside those inputs;
  - `tools/ci/test_image_build_smoke.py` keeps the list equal to the Dockerfiles in the repository and to the pilot workflow's builds, and runs the real step with a stand-in `docker`. It also pins the web Dockerfiles to the `prod-deps` stage, and covers a dev package in the store, a missing production dependency and a server that cannot start;
  - `tools/ci/test_web_image_dependencies.py` tests the store check on a small lockfile and on `apps/web` as it is: the whole production graph passes, every package that only devDependencies bring fails, and `@types/node` is the only devDependency the production graph links.
- **Cost (measured on PR #303):**
  - the step took 221 s and 162 s on the two runs, so about 3 to 4 minutes. On the first run the images took: API 48 s, Worker 28 s, pilot db-ops 36 s, DEV db-ops 36 s, pilot web 43 s, DEV web 30 s. The two DEV-SYNTHETIC images add about a minute;
  - `azr-static` goes from about 1.6 minutes to 3.9–5.8 minutes. That is still shorter than the slowest PR Validation job (about 7 minutes), so the wall time of a run does not grow;
  - Foundation's `normative` job (about 1 minute on the last `push`/`main` run) grows by the same 3 to 4 minutes, well inside its 15-minute timeout;
  - the runner had 80 GB of disk free after the six builds.
- **Rollback reuses the image (ENV-001-ROLLBACK-REUSES-IMAGE-2026-10-21):** the pilot deploy builds an image once per commit. When `paquetenvia-<image>:<tested sha>` is already in the pilot registry, it reuses that tag's digest and builds and pushes nothing, so a rollback returns to the same bytes; it locks each tag after its first push (`az acr repository update --write-enabled false`), so the registry refuses a push over it (guard P27, `docs/operations/env-001-pilot/README.md` §6.2). The bases stay unpinned, so a base patch reaches the pilot with the next commit's build.
- **Pending owner decisions (not done here):** pinning the base images by digest, with a refresh process; image scanning. Until then CI and the deploy each `--pull` the floating base tags, so a new deploy build can use a newer base than CI tested.

## Dependency route through main (MAIN_BACKSYNC)

Dependency changes (`DEPS`: `Directory.Packages.props`, `packages.lock.json` with package changes, `package.json`, `pnpm-lock.yaml`, `global.json`, `.nvmrc`, …) **never go through `development`**:

1. Dependency PR → `main`, from an authorized security remediation branch or from the `authorized_source_branch` of an `ACTIVE` dependency admission (see `tools/rel-000/security-remediation-policy.json` and `tools/ci/main_source_guard.py`). Foundation CI must pass 13/13 on the PR, and then on `push` → `main`.
2. Back-sync PR with head `main` → base `development`. The `classify` job looks up the exact Foundation `push`/`main` run whose `head_sha` equals the `main` head, with all 13 jobs `success`. If it exists, it passes `--certified-main-sha` and the plan becomes `MAIN_BACKSYNC`: every job runs except `rel000`, and `PR Gate` accepts the `DEPS` domain. Without that certification, the plan is `FULL` and `PR Gate` rejects the dependencies.

A lock file that only changes the internal graph (`type: Project`) is proven by content (`NUGET_PROJECT_GRAPH`) and does not count as `DEPS`.

### .NET SDK pin (DOTNET-SDK-10.0.405-2026-12-23)

The SDK version lives in two places that must change together, in one PR:

- `global.json` (`sdk.version`, `rollForward: latestPatch`);
- the build stage of the four .NET Dockerfiles, `FROM mcr.microsoft.com/dotnet/sdk:<version> AS build` (`deploy/azure/Dockerfile.api`, `Dockerfile.worker`, `Dockerfile.db-ops` and `deploy/azure/pilot/Dockerfile.db-ops`).

They must match because the build stage copies the whole repository, `global.json` included, and the SDK in the image has to satisfy it. Microsoft publishes SDK images only for the newest feature band; for example, the 10.0.1xx images stop at 10.0.103. So the pin is a version that has an image on mcr, and the base stays a tag, not a digest.

`global.json` is in the `DEPS` domain, so PR Gate rejects an SDK change into `development`. It takes the route above: a PR from its own branch to `main` (Foundation 13/13 on the PR and on `push` → `main`), then the back-sync. It needs no REL-000 remediation id or dependency admission. REL-000 does not count `global.json` or a Dockerfile as a dependency file, so it validates the PR in `NORMAL_RELEASE_EVIDENCE`. `tools/ci/main_source_guard.py`, which is not wired into Foundation yet, does not know this route; wiring it must add it. In CI, `actions/setup-dotnet` reads `global.json` and, with `latestPatch`, installs the newest patch of the pinned feature band (`10.0.4xx` for 10.0.405). Local tools ask for the same SDK: `tools/dev-platform.ps1` (`$requiredSdk`), `README.md` and `docs/development/manual-testing.md`.

### Explicit dependency admission (GOV-DEPENDENCY-ADMISSION-001)

A **new** package (MVP-1 onward) needs an owner-approved entry in `dependency_admissions` (policy format v3, `mode: DEPENDENCY_ADMISSION`) **before** its dependency PR can pass. The entry registers:

- each package id with its exact version and NuGet content hash (`admitted_direct_packages`, `admitted_transitive_packages`);
- the authorized source branch;
- the allowed and required dependency files, plus the `.csproj` files that may gain the `PackageReference`;
- the owner decision ID;
- an optional expiry;
- optional **exact baseline amendments**, when restoring the admitted packages unavoidably
  changes baseline lock nodes (each entry names one lock file, framework, package, version and
  content hash; no wildcards):
  - `additional_package_versions`: one more exact version of a package another admission
    already admits, as a transitive node, only in the named lock files (for example MSAL's
    `Microsoft.IdentityModel.Abstractions` 8.14.0 where AUTH-001-OIDC admits 8.19.2);
  - `baseline_package_upgrades`: one baseline node moved from an exact version and hash to an
    exact version and hash that this admission admits, keeping its node type. A node that an
    earlier admission already upgraded may only be moved again as the next exact step of that
    chain: same lock file, framework and id, starting at the earlier step's exact version and
    hash, never revisiting a version or content hash (GOV-REL000-CHAINED-UPGRADES-2026-10-12). An upgrade that
    lands on this admission's declared additional version delivers that version in that lock
    file;
  - `baseline_package_removals`: one exact baseline node removed from one lock file (a node the
    SDK prunes). Other baseline nodes of that lock file may then lose dependency edges to the
    removed nodes, and nothing else.

The admission is bound to the branch and the package set, not to a base SHA, because `main` keeps moving.

Order of operations:

1. Register the admission in a PR into `development` (`status: ACTIVE`). Promote `development` → `main`. Both `main_source_guard.py` and REL-000 read the policy **from the tested base**, so a dependency PR can never admit itself.
2. The dependency PR from the authorized branch → `main`. REL-000 runs in `NORMAL_RELEASE_EVIDENCE`, with no remediation ID and no workflow change. It accepts the diff only if it is exactly the admitted set:
   - `Directory.Packages.props` = baseline + the admitted `PackageVersion` lines;
   - every lock file = baseline nodes, unchanged, + the admitted nodes, except the declared
     amendments above;
   - every declared amendment is actually delivered (an unused declaration fails as incomplete);
   - only allowed files are changed, and every required file is present.
3. Back-sync (`MAIN_BACKSYNC`) as above.
4. A follow-up PR into `development` flips the admission to `status: MERGED`. From then on the branch no longer opens PRs into `main`, but the packages stay admitted permanently: every later REL-000 run still compares against the MVP-0 baseline plus the admitted set.

Anything unregistered still fails closed: an extra transitive package, another version or content hash, an undeclared change or removal of an existing package, a declared amendment in another lock file or framework, two admissions amending the same node other than as an exact upgrade chain (`DEPENDENCY_ADMISSION_AMENDMENT_CONFLICT` when the policy loads), or `Directory.Packages.props` changed without an admission. `PR Gate` still rejects `DEPS` into `development`. `MAIN_BACKSYNC` remains the only way dependencies reach `development`. Details and reason codes: `docs/development/rel-000-internal-release.md`.

## Re-running

- **PR Validation / Foundation on a PR:** Actions → run → *Re-run failed jobs* (or *Re-run all jobs*). `rel000` accepts a partial re-run: it correlates artifacts from the current attempt. To force `FULL` on a task PR, add the `full-ci` label. The `labeled` event re-runs the workflow.
- **Development Push Validation:** *Run workflow* (`workflow_dispatch`) on `development`, or *Re-run* on the run.
- **Foundation push/main:** re-run from Actions. For a deploy, use the `id` of the green run whose `head_sha` is the commit to deploy.
- **Deploy (`deploy-azure-dev.yml`):** `workflow_dispatch` from `main` only. `tested_git_sha` must match `^[0-9a-f]{40}$` and `foundation_run_id` must match `^[0-9]+$`. The inputs are validated before use and reach the shells only through `env:`.
- **Pilot deploy (`deploy-azure-pilot.yml`, ENV-001):**
  - Runs by `workflow_dispatch` from `main` only, with the same `tested_git_sha` / `foundation_run_id`
    inputs and the same 13/13 gate.
  - Needs the `azure-pilot` GitHub Environment, owner-recorded GATE-007/GATE-012 decision ids, and
    `deploy/azure/pilot/apps.settings.json`, `observability.parameters.json` and `web.parameters.json`
    without `OWNER_DECISION_REQUIRED`.
  - Runbook: `docs/operations/env-001-pilot/README.md`.
  - Its templates and workflow belong to the `AZURE` / `DEPLOY_WORKFLOW` domains, so `azr-static` checks
    them. The Bicep build/lint step covers both `deploy/azure/*.bicep` and `deploy/azure/pilot/*.bicep`.
    Pilot templates are built into their own directory, and any pilot lint diagnostic, warning
    included, fails the step. `azr-static` also runs the pilot guard tests
    (`tools/azr-001/test_env001_pilot_guards.py`). The same step is in Foundation's `normative` job.
  - `azr-static` also builds and smoke-tests the four images the pilot deploys (see *Deploy image build smoke*). The
    deploy reuses an image its commit already pushed and locks every tag (guard P27). After stage 4 it checks that the
    new API, Worker and Web revisions are ready, active, `Healthy` and on this run's digests (guard P26). The run
    summary lists those digests and whether each was built or reused.
- **Pilot readiness (`pilot-readiness.yml`, REL-001 entry phase):**
  - Runs by `workflow_dispatch` from `main` only, with `tested_git_sha`, `foundation_run_id` and the optional
    `restore_drill_evidence` line. The AZR-001 `deploy-gate` runs first (the same 13/13 gate as the deploys).
  - Three jobs, none with Azure, a GitHub Environment or a secret. `gate` (`contents: read`, `actions: read`) checks
    the inputs and the Foundation run. `rehearsal` (`contents: read`) checks out `tested_git_sha` and runs only the
    `PilotRehearsal` category: the local synthetic rehearsal (journey, completeness, latency), which uploads only its
    evidence file (`rel001-rehearsal-evidence`, 14 days). `report` (`contents: read`, `actions: read`) runs after both,
    even when the rehearsal failed, downloads the Foundation run's REL-000 and execution artifacts and the rehearsal
    evidence, runs `tools/rel-001/rel001.py report` and publishes only the redacted report
    (`rel001-pilot-readiness-report`, 14 days). The run is red until the report is ready or approved.
  - The `PilotRehearsal` category runs only here: every `dotnet test` of PR Validation, Foundation CI and the
    development push excludes it (`&Category!=PilotRehearsal`), and `tools/rel-001/test_rel001.py` checks it.
  - It is never part of PR Validation or Foundation CI. Its tool and manifests belong to the `REL001_READINESS` domain,
    so `azr-static` runs their tests (`tools/rel-001/test_rel001.py`); Foundation's `normative` job runs the same step.
  - Note: `docs/development/rel-001-pilot-readiness.md`.
- **Locally:** `python3 -m unittest discover -s tools/ci -p "test_*.py"`, `python3 -m unittest discover -s tools/azr-001 -p "test_*.py"`, `python3 -m unittest discover -s tools/rel-001 -p "test_*.py"`, `python3 docs/normative/v0.6/tools/validate_contracts.py`.

## Workflow conventions

- Every job declares `timeout-minutes`.
- Every job pins `runs-on: ubuntu-24.04`, never `ubuntu-latest`. The pin is on purpose: GitHub moves `ubuntu-latest` to Ubuntu 26 from 2026-10-19, and the runner image must not change underneath a gate. `tools/ci/test_foundation_invariants.py` (`GITHUB_HOSTED_LINUX_RUNNER`) checks every job of every workflow. Moving to 26.04 is a later, deliberate PR that changes all jobs and that constant together, with a full run as evidence.
- Third-party actions outside `actions/*` are pinned by commit SHA with the tag in a comment (`uses: owner/action@<sha> # vX`). To update one, resolve the tag with `git ls-remote https://github.com/<owner>/<action> 'refs/tags/<tag>*'` and use the `^{}` value if the tag is annotated.
- Dispatch inputs and event text are never interpolated with `${{ }}` inside `run:`. They go through `env:` and are validated first.
