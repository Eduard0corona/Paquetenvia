# REL-000: puerta de liberación interna MVP-0

## Objetivo

REL-000 separa evidencia técnica trazable y decisión humana versionada para
`MVP-0_INTERNAL`. No agrega funcionalidad de producto. La evidencia técnica
permanece inmutable y la aprobación sólo se aplica cuando el registro
`paquetenvia-mvp0-owner-decision-v1` supera todas las guardas fail-closed.

La normativa canónica es `docs/normative/v0.6/`. El gate la lee y verifica sus
checksums, pero nunca la modifica. El inventario MVP-0/P0 se deriva de
`AI-08_BACKLOG.yaml`; las decisiones abiertas, GATE-002 y REL-000-DEF-001
resueltas, y el alcance permitido se derivan de
`AI-10_DECISIONS_AND_GATES.yaml`.

## Límites de autorización

MVP-0_INTERNAL usa únicamente datos sintéticos.
No autoriza PII real.
No autoriza cotizaciones reales.
No autoriza pricing público.
No autoriza mensajes a clientes.
No autoriza repartidores externos.
No autoriza piloto.
No autoriza producción.
No resuelve hosting ni residencia.
No establece SLA.
No establece RPO productivo.
No implementa PITR.
No inicia EXT-001.

Tampoco crea endpoints, hubs, módulos de negocio, tablas, migrations, DDL,
seeds productivos, proveedores reales, secretos ni credenciales.

## Precondiciones

La rama REL-000 sólo puede partir de `main` después de comprobar:

- PR #29 fusionado desde
  `dfac04d00a7de640dac13d6db5a2066baf3faba7`, sin auto-merge;
- OPS-002 y OPS-001 aceptados como ancestros de `origin/main`;
- Foundation CI 30384725882 con sus 12 jobs en `success`;
- worktree limpio;
- `git pull --ff-only` en `main`.

La base registrada para la sincronización normativa de REL-000-DEF-001 es
`b091b6126cda1536c55b55be88dfb76bc618bdec`.

## Inventario P0 y correlación exacta

`tools/rel-000/rel000.py` selecciona directamente todos los elementos de
AI-08 con `release=MVP-0` y `priority=P0`. La línea base v0.6 sync 7 exige
exactamente 29, incluido REL-000, y 28 anteriores al gate. El input no puede sustituir IDs:
faltantes, duplicados, desconocidos o dependencias inexistentes fallan con una
razón estructurada.

FIN-001 permanece en el backlog global como `release=MVP-1`, `priority=P0` y
con el conjunto exacto de dependencias DSP-002, EXT-001 y RTE-001. El gate
rechaza cualquier drift con `FIN001_RELEASE_CLASSIFICATION_INVALID`,
`FIN001_PRIORITY_INVALID` o `FIN001_DEPENDENCY_SET_INVALID`; FIN-001 dentro del
manifest MVP-0 se rechaza como `P0_ITEM_UNKNOWN`.

`tests/fixtures/rel-000/item-evidence.json` sólo aporta atribución de evidencia.
El validador vuelve a cargar título, release, prioridad y dependencias desde
AI-08. Un elemento `VERIFIED` exige:

- implementación fusionada cuyo SHA sea ancestro de la base `main`;
- paths de implementación y tests existentes;
- jobs autoritativos dentro de un vocabulario cerrado y con resultado `success`;
- una identidad ejecutable exacta por cada fuente requerida, correlacionada con
  job, proyecto, categoría, source HEAD, tested SHA, run y attempt actuales;
- referencia de rollback;
- criterios verificables y limitaciones visibles.

El vocabulario por item es cerrado: `VERIFIED`, `PARTIAL`, `NOT_STARTED`,
`BLOCKED` y `NOT_APPLICABLE`. La existencia de un archivo por sí sola nunca
marca un item como `VERIFIED`.

## REL-000-DEF-001

El project owner resolvió la clasificación el 2026-07-31 mediante la opción A:
FIN-001 se mueve completo a MVP-1, sin dividir alcance ni crear una variante
financiera mínima en MVP-0. Conserva prioridad P0 y las dependencias DSP-002,
EXT-001 y RTE-001. EXT-001 continúa dependiendo de REL-000 y no queda
autorizado.

La resolución se registra como:

```text
REL-000-DEF-001
resolution = FIN001_MOVED_TO_MVP1
resolved_by = project_owner
resolved_on = 2026-07-31
```

La resolución normativa no constituye aprobación final:

```text
rel000_def_001_status = RESOLVED
normative_scope_status = RESOLVED
normative_scope_decision = FIN001_MOVED_TO_MVP1
owner_approval_status = PENDING
dependency_security_status = BLOCKED
```

La herramienta no incluye FIN-001 en el artifact MVP-0/P0, no lo marca como
implementado o verificado, no toma guards parciales de COD como unit economics
y no inicia EXT-001 ni RTE-001.

## Fuentes cross-tenant

`tests/fixtures/rel-000/cross-tenant-evidence.json` es un manifest cerrado de
25 categorías. Cada entrada declara ID, job, proyecto, nombre de test completo,
categoría, fuente y marcador de presencia. El gate comprueba explícitamente:

- identidad y organización activa;
- RLS transaccional, pooling/retry y provisioning;
- memberships, quotes, orders, acceptances y transiciones;
- perfiles/documentos, assignments, stops y ubicación de driver;
- outbox de negocio y ubicación;
- OperationsHub y DriverHub;
- tracking público y dashboard;
- sesiones POD, proofs y auditoría;
- backup/restore y tenant señuelo de OPS-001.

El job autoritativo debe estar en `success` y el resultado estructurado de la
misma corrida debe demostrar `executed=true`, `outcome=PASSED` y
`skipped=false` para esa identidad exacta. La presencia de fuente/marker se
conserva sólo como guardia estructural adicional y nunca produce `PASSED`.
TRX vacío, malformado, stale, de otro proyecto/categoría, ausente, skipped,
fallido o contradictorio falla cerrado. La salida distingue expected,
executed, passed, missing, failed, skipped e incidents. No publica IDs de
usuarios, organizaciones, órdenes, drivers, tokens ni objetos.

## Evidencia OPS-001

El job agregador descarga `delivery-simulation-results` de su propia corrida.
El producer agrega provenance con run, attempt, SHAs, relación Git y SHA-256 por
archivo. `actions/download-artifact` valida el digest del artifact y REL-000
vuelve a validar el digest canónico de contenido.

El validador exige los conteos exactos de 20 órdenes, assignments y ambos POD;
180 eventos sin versiones faltantes; correlación realtime 160/160 sin faltantes,
inesperados ni inconsistentes; 340/340 auditorías sin faltantes, duplicados ni
inconsistencias; tenant secundario en cero; poison/recovery/lease correctos.

También analiza el TRX y exige las dos pruebas: dos corridas consecutivas, y
cancelación real seguida de una corrida completa. Un conteo adicional nunca
compensa un ID faltante.

## Evidencia OPS-002

El job agregador descarga `ops002-backup-restore-results` de la misma corrida y
valida su provenance. El input sólo admite JSON redactado y `.tar.gz.age`.

Se exigen `RESTORE_DRILL_PASSED`, 70/70 guardas, pérdida observada cero, RPO
`NOT_ESTABLISHED`, destrucción de source, target limpio, baseline/migrations,
RLS, append-only, objetos, exclusión de Redis/Mailpit y ausencia de plaintext.
El contrato append-only completo se valida antes y después del restart: cuatro
tablas, permisos, triggers, UPDATE, DELETE, ocho fallos `42501`, cero fallos de
permisos, ocho filas intactas y mensaje calificado.

El artifact REL-000 no duplica el backup cifrado.

## Trazabilidad Git y CI

En pull request:

```text
source_head_sha = github.event.pull_request.head.sha
tested_git_sha = github.sha
git_relationship = source_head_is_ancestor_of_tested_commit
```

En local, source y tested son el HEAD actual y la relación es `same_commit`.
`base_main_sha` se registra por separado. Se rechazan SHAs cortos o ausentes,
checkout distinto, source no ancestro, base no ancestro, artifact de otro run,
attempt o SHA y archivo no declarado en provenance.

El job `Validate MVP-0 internal release evidence` usa `if: always()` y depende
de los doce jobs autoritativos. Primero comprueba que todos terminaron en
`success`; luego descarga los artifacts actuales y los artifacts internos de
ejecución. Estos últimos contienen TRX/JUnit/JSON estructurado, y se validan
contra artifact ID, upload digest, content digest, run, producer attempt,
source HEAD, tested SHA y base SHA. Después consulta Issue #5 e Issue #30, captura audits
reproducibles de la base fija y de la rama sin publicar su JSON crudo, ejecuta
las pruebas focales y genera cuatro JSON redactados.

### Provenance en reruns parciales

`GITHUB_RUN_ATTEMPT` identifica el intento del agregador. Cada artifact conserva
por separado el `workflow_run_attempt` del job que lo produjo. En un rerun
parcial ambos valores pueden ser distintos: un job no reejecutado conserva su
artifact del intento anterior, mientras que un job reejecutado debe aportar el
artifact de su ejecución más reciente.

Los diez artifacts autoritativos usan nombres estables y `overwrite: true` al
publicarse. GitHub Actions trata cada upload como inmutable: si un productor se
reejecuta, el upload elimina el artifact anterior con ese nombre y crea uno
nuevo, con un artifact ID y un upload digest nuevos. De este modo la consulta
del run y los outputs del productor sólo pueden asociar REL-000 con la evidencia
del intento vigente. El ID anterior queda obsoleto después del rerun y se
rechaza como `WORKFLOW_PROVENANCE_ARTIFACT_STALE_AFTER_RERUN`; un productor no
reejecutado conserva legítimamente su ID, digest y producer attempt previos.
El reemplazo no vuelve válida la evidencia de una ejecución fallida: el último
producer elegible debe seguir en `completed/success`, por lo que cualquier
producer fallido bloquea REL-000. Al conservar un único nombre estable y aceptar
sólo los outputs ID/digest del último producer elegible, nunca quedan dos
artifacts autoritativos elegibles para el mismo producer.

El artifact diagnóstico
`realtime-e2e-failure-results-attempt-<N>` mantiene un nombre por intento y no
usa reemplazo. Nunca forma parte del mapeo autoritativo ni puede satisfacer la
provenance de `rel000-execution-realtime-e2e`.

El workflow consulta de forma autenticada la metadata del run, cada endpoint de
attempt/jobs y los artifacts del run con `per_page=100`. La tabla fija de trece
jobs relaciona cada key interno con un único nombre de Foundation CI. Para cada
intento, `run_started_at` distingue ejecuciones nuevas de resultados retenidos:
un resultado anterior al inicio del intento debe coincidir de forma inequívoca
con una ejecución real ya observada. La lógica pura de `rel000.py` no accede a
la red.

Las respuestas GitHub crudas viven únicamente bajo `RUNNER_TEMP`. Se reducen al
manifiesto versionado `paquetenvia-rel000-workflow-provenance-v1`, que conserva
run, source SHA, aggregator attempt, jobs ejecutados y la asociación exacta de
job key, job name, job ID, producer attempt, artifact name, artifact ID y
digest. El cleanup elimina tanto las respuestas crudas como el manifiesto
sanitizado. El job sólo dispone de `actions: read`, `contents: read` e
`issues: read`.

Para cada productor se acepta exclusivamente el mayor intento realmente
ejecutado. Su estado debe ser `completed/success`, y la evidencia interna debe
declarar ese mismo producer attempt. Faltantes, duplicados, intentos futuros,
evidencia anterior a una reejecución, IDs/digests contradictorios, jobs
desconocidos o metadata incompleta son errores fail-closed, nunca warnings.

El reporte público añade `execution_provenance` con el aggregator attempt, el
indicador `mixed_attempt_evidence` y la lista sanitizada de producer attempts e
IDs/digests. No incluye respuestas GitHub crudas ni URLs de descarga. El
artifact público conserva exactamente los mismos cuatro JSON.

## Artifact publicado

Nombre:

```text
rel000-mvp0-internal-release-evidence
```

Retención: 14 días. Allowlist:

```text
rel000-internal-release-report.json
rel000-p0-evidence.json
rel000-cross-tenant-evidence.json
rel000-rollback-evidence.json
```

No se publican env files, identities, dumps, SQL, backups duplicados, logs de
contenedores, TRX/JUnit, resultados raw, tokens, URLs firmadas, object keys,
connection strings, payloads ni IDs sintéticos de entidades.

Si Vitest falla en `Validate real SignalR reconnect`, una ruta condicionada por
`failure()` conserva `TestResults/realtime-e2e` durante siete días como
`realtime-e2e-failure-results-attempt-<N>`. Es evidencia diagnóstica: nunca
satisface REL-000, nunca sustituye `rel000-execution-realtime-e2e` y no cambia
el resultado fallido del job.

## Seguridad física, fallo y cleanup

El wrapper reutiliza las guardas físicas de OPS-002. Staging y output deben
resolver fuera del repositorio, sin reparse points, symlinks, junctions ni
ancestros enlazados. La identidad física se comprueba de nuevo antes de copiar
o eliminar.

La generación ocurre primero en staging externo. Sólo después de validar todo
se copian los cuatro archivos permitidos a un output externo nuevo. Un fallo o
cancelación no publica un reporte exitoso; limpia parciales. Un output anterior
se rechaza para impedir que se confunda con la corrida actual. El cleanup
rechaza enlaces descendientes y no los sigue.

## Ejecución local

Windows PowerShell 5.1 ejecuta únicamente las pruebas Python focales descubiertas dinámicamente:

```powershell
powershell -File ./tools/test-rel-000-internal-release.ps1 -PythonOnly
```

La generación completa requiere los artifacts actuales de OPS-001 y OPS-002,
Issue #5, Issue #30 y ambos audits sanitizados, metadata de artifact, resultados
de los jobs y SHAs completos. CI configura esas entradas. El host local
registra exactamente `physical_path_tests_local=NOT_EXECUTED` y
`physical_path_tests_local_reason=POWERSHELL_7_UNAVAILABLE`. Las dos pruebas
físicas y los 14 escenarios end-to-end de rollback son obligatorios en CI con
PowerShell 7. Los conteos `focused_tests_*` se derivan de los resultados Python
y físicos realmente descubiertos/ejecutados; un caso no descubierto produce
`REL000_FOCUSED_TEST_COUNT_MISMATCH`. Las suites Testcontainers no deben
ejecutarse en paralelo.

Validación complementaria:

```powershell
python ./docs/normative/v0.6/tools/validate_contracts.py
python ./tools/rel-000/test_rel000.py
dotnet restore --locked-mode
dotnet build --configuration Release --no-restore
dotnet test --configuration Release --no-build
pnpm --dir apps/web install --frozen-lockfile
pnpm --dir apps/web lint
pnpm --dir apps/web typecheck
pnpm --dir apps/web test
pnpm --dir apps/web build
```

Docker habilita además infraestructura, PostgreSQL/Testcontainers, SignalR,
PWA, dashboard, OPS-001 y OPS-002. Si el host no puede ejecutarlos, el reporte
debe decirlo y usar la CI limpia como autoridad.

## Gates, Issues #5/#30 y audit

GATE-002 se carga como resuelto. GATE-001, GATE-003 a GATE-017 y
RTM-001-CUSTOMER-SUPPORT-ROLE permanecen abiertos según AI-10. Los advisories
de dependencias se relacionan de forma exhaustiva con Issue #5 o Issue #30;
`audit_tracking_gap_detected=false` y `audit_tracking_gap_count=0`.

La política v3 `tools/rel-000/security-remediation-policy.json` separa el
registro histórico ya fusionado de PR #33, las autorizaciones activas y las
admisiones de dependencias (`dependency_admissions`, ver más abajo).
`NORMAL_RELEASE_EVIDENCE` rechaza cualquier dependency drift que no sea
exactamente una admisión registrada. La autorización
`ISSUE-5-SHARP-035-REMEDIATION` exige simultáneamente la rama
`fix/security-sharp-035-override`, la base exacta
`78117e6551b3f758dd82190d3fae325a95dc14c6`, Issue #5, el único advisory base y
la allowlist exacta. Una rama parecida, otro ID o una base distinta no activa
el modo de remediación.

El descubrimiento upstream del 2026-08-02 confirmó que Next.js 16.2.12 es
estable, pero todavía declara la optional dependency `sharp ^0.34.5`; por ello
no existe una ruta estable normal hacia Sharp 0.35.x. Sharp 0.35.3 es estable y
parchea `GHSA-f88m-g3jw-g9cj`. La ruta seleccionada es el resultado B: el
selector pnpm exacto `next@16.2.11>sharp` fija Sharp 0.35.3 únicamente para ese
edge. Conserva sin cambios Next.js/eslint-config-next 16.2.11, React/React DOM
19.2.7 y los overrides previos de PostCSS y brace-expansion.

Fuentes primarias consultadas:

- [release de Next.js 16.2.12](https://github.com/vercel/next.js/releases/tag/v16.2.12);
- [`packages/next/package.json` de 16.2.12](https://github.com/vercel/next.js/blob/v16.2.12/packages/next/package.json);
- [advisory GHSA-f88m-g3jw-g9cj](https://github.com/advisories/GHSA-f88m-g3jw-g9cj);
- [issue vercel/next.js#96064](https://github.com/vercel/next.js/issues/96064) y la
  [recomendación del mantenedor](https://github.com/vercel/next.js/issues/96064#issuecomment-5052143831);
- [issue lovell/sharp#4567](https://github.com/lovell/sharp/issues/4567).

La base histórica anterior a la remediación contenía un advisory high en
`sharp 0.34.5`. La base aprobada `3b23a26d97e31424ba023aa4ecf204142ece0445`
ya contiene sólo `sharp 0.35.3`, audit cero e Issues #5/#30 cerrados:

```text
issue_5_remediation_status = REMEDIATED
issue_30_remediation_status = REMEDIATED
sharp_remediation_status = REMEDIATED
dependency_security_status = PASSED
release_candidate_status = APPROVED_FOR_MVP0_INTERNAL
owner_approval_status = APPROVED
```

El smoke test resuelve Sharp desde el paquete Next.js, carga el módulo nativo y
genera una imagen PNG sintética sólo en memoria. Se ejecuta localmente y en
Linux dentro de los jobs `web` y REL-000. No valida el runtime específico de
Vercel. Paquetenvia no importa Sharp, no usa `next/image` ni procesa imágenes en
una Server Action; cualquier uso futuro debe reevaluar `lovell/sharp#4567`.

El modo de remediación falla ante base distinta, audit omitido o no parseable,
critical, advisory o paquete nuevo, aumento de severidad, issue cerrado con su
advisory presente, archivo no autorizado, lockfile inconsistente, prerelease,
override incompatible, versión vulnerable duplicada o smoke test ausente o
fallido. La suite focal deriva su conteo de los tests descubiertos y exige que
todos los casos descubiertos sean ejecutados y aprobados, sin fallos ni skips.

### Audit que falla (fail closed)

`pnpm audit --json` sale con código 1 tanto si encuentra advisories como si el propio audit
falla. En el segundo caso (timeout, registry inalcanzable o endpoint inexistente) sólo escribe
`{"error": {"code": ..., "message": ...}}`; con pnpm 11.15.1 se observaron `23` ("The operation
was aborted due to timeout"), `pnpm` ("fetch failed") y `ERR_PNPM_AUDIT_ENDPOINT_NOT_EXISTS`.
Antes, `sanitize-audit` leía eso como un audit limpio: con base y rama fallidas, el modo normal
pasaba sin reportar siquiera el aviso conocido de braces. Ahora `sanitize-audit` falla, el paso
`Capture and sanitize real base and branch audits` termina en rojo y no escribe el audit
sanitizado, así que la evaluación ni siquiera corre:

| `reason_code` | Cuándo |
| --- | --- |
| `AUDIT_COMMAND_FAILED` | El JSON de pnpm trae `error`, o un JSON de `dotnet package list --vulnerable` trae un `problems` de nivel `error` (por ejemplo, una fuente HTTP rechazada). El mismo código ya marcaba un código de salida distinto de 0 y 1. |
| `AUDIT_REPORT_UNRECOGNIZED` | El JSON de pnpm no trae `advisories` ni `vulnerabilities` como objeto. El reporte limpio de pnpm 11.15.1 es `{"advisories": {}, "metadata": {...}}` con código 0. |
| `AUDIT_EXIT_CODE_INCONSISTENT` | pnpm salió con 1 pero su reporte no lista ningún advisory. Los hallazgos NuGet no cuentan: el código de salida es sólo de pnpm. |

El error se imprime en el log como una línea JSON
`REL000_TECHNICAL_VALIDATION_FAILED` que nombra el archivo (`rel000-base-audit-raw.json`,
`rel000-branch-audit-raw.json` o el JSON NuGet) y lleva `tool_error_code` y
`tool_error_summary` de la herramienta. El resumen se limpia antes de publicarse: se reemplazan
URLs (con ruta, query o credenciales, también `//host/:_authToken=`), valores con forma de token
o secreto, emails e identificadores, y se corta a 240 caracteres.

Para distinguir un audit fallido de un advisory: un audit fallido rompe el paso de captura con
uno de los tres códigos de arriba; un advisory pasa la captura y, si no está registrado, rompe
después el paso `Validate and generate redacted REL-000 evidence` con un código de evaluación
como `UNTRACKED_DEPENDENCY_ADVISORY`, `NEW_DEPENDENCY_ADVISORY` o `BRANCH_ADVISORY_SET_CHANGED`
junto con los GHSA involucrados.

No hay reintentos: un audit fallido deja el job en rojo y se relanza el job. En los 30 jobs
REL-000 más recientes de PR Validation y Foundation CI (2026-10-20 a 2026-10-22) no se observó
ningún audit pnpm fallido: 26 publicaron el aviso conocido de braces y 4 fallaron por avisos
reales de vite que el audit de la base sí reportó.

Para NuGet, `dotnet package list` sale con 1 cuando no alcanza el feed (escribe texto
`error: Unable to load the service index ...` en lugar de JSON) y el paso, que corre con
`set -euo pipefail`, ya fallaba ahí; `sanitize-audit` además rechaza ese texto
(`JSON_INPUT_INVALID`). Queda un caso que no se puede distinguir: si el feed responde 404 a la
metadata de un paquete, la herramienta sale con 0 y escribe el proyecto sin `frameworks`,
exactamente igual que un reporte limpio.

### Aviso conocido aceptado de minimatch (SEC-2026-16)

`SEC-2026-16-MINIMATCH-GLOBPARTS-TRACKED` (Issue #324, rama `fix/security-2026-16-minimatch-tracked`,
base `ece1c3e`) acepta `GHSA-g3hv-75wg-m249` (CVE-2026-118764, moderado, publicado el
2026-10-30T23:09:55Z): `minimatch` `<11.0.1` puede gastar mucha CPU y memoria con un patrón glob hecho
a propósito (`firstPhasePreProcess()` con `optimizationLevel >= 2`). Desde que se publicó, REL-000
fallaba con `UNTRACKED_DEPENDENCY_ADVISORY` en todo PR a `development` (#323) y también en `main`.

- **Alcance en X1 (2026-10-31; acotado después, ver «Acotamiento»).** `apps/web/pnpm-lock.yaml`
  (`f944eecd…`) resuelve `minimatch` 3.1.5 por `eslint` 9.39.5, `@eslint/config-array` 0.21.2,
  `@eslint/eslintrc` 3.3.6, `eslint-plugin-import` 2.32.0, `eslint-plugin-jsx-a11y` 6.10.2 y
  `eslint-plugin-react` 7.37.5 (85 rutas), y 10.2.5 por
  `@typescript-eslint/typescript-estree` 8.64.0 (11 rutas). Las 96 rutas empiezan en `eslint` o
  `eslint-config-next`, ambas `devDependencies`; `minimatch` no está en el grafo de producción y
  `pnpm audit --prod` no reporta nada. El código vulnerable no existe en 3.1.5, y en 10.2.5 ninguna
  herramienta pasa `optimizationLevel`.
- **Por qué no se remedia.** No hay 3.x ni 10.x corregido y ningún dependiente acepta `minimatch` 11, que
  quita la exportación CommonJS llamable y `makeRe` que usan `eslint-plugin-import`, `jsx-a11y` y
  `react`.
- **Decisión.** El owner eligió "Aceptarlo como conocido" (X1, 2026-10-31, fila
  `SEC-2026-16-MINIMATCH-KNOWN-ADVISORY-2026-10-31` del decision-log), como braces: un solo PR a
  `development` con su fila y su entrada del CHANGELOG; `main` lo recibe en la próxima promoción. Si
  fuera primero a `main`, el back-sync chocaría, porque la aceptación queda activa.
- **Política.** La autorización activa sigue la forma de la de braces: modo `SECURITY_REMEDIATION`,
  Issue #324, un aviso moderado en la base y en la rama, `apps/web/pnpm-lock.yaml` como único archivo de
  dependencias permitido y ninguno requerido, el smoke de Sharp (0.35.5) y la lista exacta de archivos
  que no son de dependencias. Esa lista suma esta nota, la fila del decision-log, el CHANGELOG, la
  integridad normativa y los pins de las pruebas de arquitectura. Como el paquete tiene dos versiones con
  varios padres, el aviso aceptado no declara una `lock_path` lineal sino `lock_parents`, los padres
  exactos de cada versión. `rel000.py` exige la autorización campo por campo, sin campos de más y con el
  aviso aceptado igual a `MINIMATCH_KNOWN_ADVISORY`. Sólo braces (retirada, con exactamente su aviso
  aceptado) o SEC-2026-16 pueden declarar un aviso aceptado.
- **Grafo.** `validate_known_advisory_dev_graph` corre sobre el lockfile de la base y el de la rama
  (`validate_known_advisory_lock_graph` lo elige cuando el aviso declara `lock_parents`; braces sigue con
  su validador de ruta lineal) y exige:
  - un solo importer, sin `minimatch` entre sus dependencias directas;
  - exactamente las versiones aceptadas más las que el aviso no afecta (`unaffected_lock_versions`), en
    los paquetes y en las instantáneas: hoy 10.2.5 y 3.1.5;
  - exactamente los padres declarados de cada versión aceptada;
  - ninguna versión de `minimatch` en el grafo de producción, calculado con `production_graph` de
    `tools/ci/web_image_dependencies.py`, el mismo módulo que usa el smoke de las imágenes web;
  - que toda instantánea que llega a una versión aceptada cuelgue de una raíz del importer, que esas
    raíces sean sólo `devDependencies` y que las rutas a las versiones aceptadas sean exactamente las del
    audit (hoy 11; el recorrido reproduce las rutas del audit);
  - como braces, el SHA-256 fijado del lockfile (`KNOWN_ADVISORY_LOCK_GRAPH_CHANGED`).

  Cualquier otra forma falla con `KNOWN_ADVISORY_LOCK_PATH_INVALID`.
- **Audit e Issue.** Cada audit que reporta el aviso debe reproducir exactamente
  `KNOWN_ADVISORY_AUDIT_FIELDS`: paquete, severidad, `installed_versions` `["10.2.5"]`, rango afectado
  `>=7.0.0 <11.0.1`, rango corregido `>=11.0.1`, transitivo y 11 rutas (si no,
  `KNOWN_ADVISORY_SCOPE_INVALID`). El Issue #324 se consulta una sola vez,
  abierto, con su título exacto y sólo este GHSA (`KNOWN_ADVISORY_TRACKING_INVALID` o
  `KNOWN_ADVISORY_ISSUE_STATE_INVALID`). Cualquier otro aviso o paquete sigue fallando cerrado.
- **Diff.** `validate_minimatch_known_advisory_diff`, como el de braces: no cambia ningún archivo de
  dependencias ni ningún archivo fuera de la lista exacta.
- **Modos.** En su propio PR, REL-000 corre en `SECURITY_REMEDIATION` dentro de PR Validation hacia
  `development`. La base autorizada debe ser el primer padre del merge probado: si `development` avanza
  antes de la fusión, se mezcla y se fija la nueva base. El resultado esperado es
  `REL000_SECURITY_REMEDIATION_READY_FOR_MERGE` con `REMEDIATED_PENDING_MERGE`. Después de la fusión,
  todo PR que no toca las dependencias web corre en modo normal y queda `PASSED`, con el aviso visible en
  `accepted_known_advisories` y en `known_security_issues` como `Issue #324`.
- **Flujos y fixture.** La línea `REL000_REMEDIATION_ID` de ambos flujos (siguen idénticas) nombra la rama
  y `tests/fixtures/rel-000/security-tracking.json` vincula el ID con el Issue #324 en
  `remediation_issues` y en `known_advisory_issues`.
- **Revinculación.** `rel000.py` fija el hash, los padres y el conteo de rutas, no sólo la política. Todo
  cambio posterior de `apps/web/pnpm-lock.yaml` mueve el hash, y a menudo las rutas o los padres, así que
  debe revincular la aceptación en `rel000.py` y en la política, o retirarla, como pasó tres veces con
  braces. Como la política de la base probada también se valida, esa revinculación debe dejar que sólo
  una base anterior conserve el grafo previo, como hicieron SEC-2026-11 y SEC-2026-14 con braces. Una
  revisión del aviso que cambie sus campos de audit falla cerrado hasta revincularla o retirarla.
- **Acotamiento (X3, 2026-11-04).** GitHub modificó el aviso el 2026-11-04 a las 17:01:25Z: ahora afecta
  `minimatch` desde 7.0.0 hasta antes de 11.0.1. El audit de `apps/web` dejó de reportar 3.1.5 y quedó en
  10.2.5, rango `>=7.0.0 <11.0.1` y 11 rutas, así que REL-000 falló cerrado con
  `KNOWN_ADVISORY_SCOPE_INVALID` en todo PR que lo ejecuta (#354, corrida 41924303312). No es un retiro: el
  aviso sigue afectando a 10.2.5 y el audit no queda en cero. El owner eligió "Ajustar la aceptación" (X3,
  fila `SEC-2026-16-MINIMATCH-NARROWED-2026-11-04` del decision-log), por la misma ruta que #325: un PR a
  `development` y luego la promoción a `main`. La aceptación queda exactamente con el nuevo alcance:
  - sólo 10.2.5, rango `>=7.0.0 <11.0.1`, 11 rutas y su único padre
    `@typescript-eslint/typescript-estree@8.64.0`;
  - 3.1.5 sigue en el lockfile, ahora fuera del aviso, declarada en `unaffected_lock_versions`. Si un audit
    vuelve a reportarla, la identidad exacta del audit falla. Sus padres y rutas ya no forman parte de la
    aceptación, pero el hash fijado del lockfile sigue rechazando cualquier cambio;
  - el lockfile y su hash (`f944eecd…`) no cambian, la autorización conserva su ID, su rama y su base, y el
    Issue #324 sigue abierto con el mismo título;
  - el PR corre en modo normal, porque su rama no tiene mapeo de remediación y no cambia dependencias.

  Una base cuya política es anterior al acotamiento conserva la aceptación X1 (`MINIMATCH_KNOWN_ADVISORY_X1`).
  Esa base sólo se lee para las admisiones de dependencias, por eso sólo ahí se acepta X1, exactamente;
  el árbol probado debe llevar la aceptación acotada. Sin esa excepción, el primer PR fallaría al leer la
  política de su base.
- **Salida.** Si una versión de typescript-eslint acepta `minimatch>=11.0.1`, o sale un 10.x corregido, se
  remedia como SEC-2026-15; si GitHub retira el aviso, se retira como braces. Entonces se verifica el
  audit en cero, se retira la aceptación y se cierra el Issue #324. Si el aviso vuelve a cambiar sus
  campos, REL-000 falla cerrado hasta una nueva decisión.
- **Exposición residual.** El código vulnerable de 10.2.5 queda en las herramientas de lint (máquinas
  locales y CI), alcanzable sólo con un patrón hostil y `optimizationLevel >= 2`. Desde el acotamiento,
  3.1.5 ya no está afectado. Las imágenes web de
  `development` sólo llevan dependencias de producción (#311); una imagen construida desde `main` aún
  lleva el `node_modules` de desarrollo hasta la próxima promoción, y `next start` nunca lo carga.
- **Retiro (SEC-2026-18).** Se cumplió la salida: `SEC-2026-18-MINIMATCH` corrige el aviso con
  typescript-eslint 8.77.0 y `minimatch` 11.0.21, y retira esta aceptación (ver «Remediación pnpm de
  typescript-eslint y minimatch (SEC-2026-18)»).

### Remediación pnpm de vite, vitest y Next.js (SEC-2026-14)

`SEC-2026-14-VITE` (Issue #304, rama `fix/security-2026-14-vite`, base `c84ef92`) remedia nueve
avisos publicados del 20 al 22 de octubre de 2026:

- cinco en `vite` 8.1.5 (`>=8.0.0 <8.1.6`), que sólo llega por `vitest`: `GHSA-698v-4r3x-3vcv`,
  `GHSA-587h-7wmj-h5pm` (alto, sólo Windows) y `GHSA-r825-w8mm-5pxw` en el `launch-editor` que
  incluye, y `GHSA-rq7h-c2jc-7f22` y `GHSA-9jrq-w75r-8gcw` (bajo) en su servidor de desarrollo;
- dos en `@vitest/mocker` 4.1.11, moderados: `GHSA-xp26-3454-mjgp` y `GHSA-qxg6-89mg-rqv8`.
  Sólo los corrige `@vitest/mocker` 4.1.12, que `vitest` fija exactamente;
- dos en `next` 16.3.8 (`>=16.0.0 <16.4.1`), que corre en producción: `GHSA-2464-fhr4-w9xw`
  (crítico, RCE en el optimizador de imágenes con SVG; su mitigación es Sharp `>=0.35.5`, que el
  override ya fija) y `GHSA-p3m5-59mp-jv5r` (alto, DoS con Server Actions, que el web no usa).

El owner decidió "Remediar con la tabla", "Incluir los 3", "Retirar en main primero", "Agregar
vitest 4.1.12" y "Sumar next 16.4.1" (2026-10-21/22). Si salen más avisos que esta misma tabla
corrige, se agregan sin volver a preguntar. La tabla:

| Paquete | De | A | Dónde |
|---|---|---|---|
| `vite` | 8.1.5 | 8.1.6 | transitivo de `vitest`, sólo lockfile |
| `vitest` | 4.1.11 | 4.1.12 | `devDependency` exacta en `apps/web/package.json` y lockfile |
| `@vitest/expect`, `mocker`, `pretty-format`, `runner`, `snapshot`, `spy`, `utils` | 4.1.11 | 4.1.12 | transitivos fijados por `vitest`, lockfile |
| `next` | 16.3.8 | 16.4.1 | dependencia exacta en `apps/web/package.json` y lockfile |
| `eslint-config-next` | 16.3.8 | 16.4.1 | `devDependency` exacta en `apps/web/package.json` y lockfile |
| `@next/env`, `@next/eslint-plugin-next` y los ocho `@next/swc-*` | 16.3.8 | 16.4.1 | transitivos de `next`, lockfile |
| override de Sharp | `next@16.3.8>sharp` | `next@16.4.1>sharp` | `apps/web/pnpm-workspace.yaml`; Sharp sigue en 0.35.5 |

- **Archivos.** `package.json` cambia tres líneas y `pnpm-workspace.yaml` una; no hay override
  nuevo. Lo regeneró pnpm 11.15.1: para mover sólo `vite` se usó un override temporal
  `vite: 8.1.6`, `pnpm install --lockfile-only`, se quitó y se corrió otra vez; después, los pines y
  el override renombrado, y otra corrida. Cambian 102 líneas del lockfile:
  - 74 claves y referencias de los veintiún paquetes movidos;
  - sus 21 integridades;
  - 6 líneas de metadatos de la entrada `vitest@4.1.12` (sus pares opcionales `@vitest/*`
    declarados en 4.1.12, y `@vitest/browser-webdriverio` en `^4.1.11`);
  - la arista de Sharp del lockfile.

  Siguen 475 paquetes, ninguno nuevo.
- **Prueba adaptada.** `next dev` 16.4 sirve todo documento con `Cache-Control: no-store` exacto
  (16.3 usaba su propio `private, no-cache, no-store, max-age=0, must-revalidate`). La prueba de
  navegador del dashboard (`OperationsDashboardPwaPlaywrightTests`, que usa `next dev`) exigía
  `no-cache` en `Cache-Control`; ahora exige `no-store` ahí y `Pragma: no-cache`, que es lo que
  documenta `obs-001-dispatch-dashboard.md`. Con `next start`, `/ops/*` sigue recibiendo
  `Cache-Control: no-store, private` y `Pragma: no-cache`. Es el único archivo de pruebas fuera de
  REL-000 que la autorización admite.
- **Validador.** `validate_vite_remediation_diff` exige:
  - el manifiesto igual a la base salvo las líneas exactas de los tres pines, cada uno en su
    sección, y Sharp nunca directo;
  - el workspace igual a la base salvo el override renombrado, con los overrides exactos
    (`allowed_overrides`);
  - el lockfile igual a la base tras los movimientos y el override renombrado, con el grafo exacto
    de SEC-2026-11 (`validate_next_sharp_sourcemap_exact_lock_graph`);
  - las seis líneas de metadatos declaradas (`expected_lock_metadata_changes`), cada una una sola
    vez dentro de la entrada `vitest@4.1.12`;
  - la integridad de cada paquete movido igual a la del registro npm (`expected_lock_integrities`);
  - el SHA-256 del lockfile, el conteo de paquetes y Sharp 0.35.5 en su arista; el smoke de Sharp
    es obligatorio.

  Cualquier otro archivo, línea, versión o prerelease falla cerrado.
  `expected_lock_metadata_changes` sólo puede aparecer en esta autorización, con exactamente sus
  líneas.
- **braces (SEC-2026-10, Issue #180).** `eslint-config-next` 16.4.1 mueve la ruta en la que está
  aceptado, así que la remediación revincula, como SEC-2026-11, sólo las dos cabezas de la ruta
  (16.3.8 → 16.4.1) y el `expected_lockfile_sha256` (`336b1c82…` → `3f5834c3…`). Paquete,
  versión y forma de la ruta no cambian.
  - Su `known_advisory_base_binding` hace que sólo su propia corrida lea la base con el grafo
    16.3.8; el modo normal y cualquier otra remediación la leen contra el nuevo.
  - Una política base probada anterior a SEC-2026-14 sólo carga con exactamente ese grafo 16.3.8.
  - `known_advisory_base_binding` sólo puede aparecer en SEC-2026-11 o SEC-2026-14, activa o
    retirada, cada una con exactamente su vinculación (`KNOWN_ADVISORY_BASE_BINDINGS`).
    `issue_cited_known_advisories` sigue siendo sólo de SEC-2026-11.
  - Las réplicas resuelven braces sobre el grafo de su momento: SEC-2026-11 con braces tal como lo
    declaraba su `validated_target_sha`, y SEC-2026-12 y SEC-2026-13 con el lockfile del checkout.
- **Orden (K4).** `main` aún mapea SEC-2026-13 en la línea `REL000_REMEDIATION_ID`, que
  `development` ya retiró (#292), y el back-sync chocaría en esa línea. Por eso el retiro va
  primero a `main` y la fila del decision-log y su entrada del CHANGELOG van después, en un PR
  normal a `development`.

Historia de la remediación:

- **Fusión.** Entró a `main` con #305 (merge `059e2e9`), después de Foundation CI 13/13 en su
  cabeza `325f2bb`; el árbol de ambos commits es el mismo.
- **Retiro en `main`.** Un PR pequeño a `main` (#306, merge `9e55771`) la movió a
  `historical_remediations` con `status`
  `MERGED`, `tracked_pull_request` 305 y `validated_target_sha` `059e2e9`. También devolvió la
  línea `REL000_REMEDIATION_ID` de ambos flujos y el fixture a su forma de `c84ef92`. No tocó
  archivos normativos. Las pruebas de SEC-2026-14 reproducen ese commit como la autorización
  activa que fue. La entrada retirada sigue declarando la tabla exacta, las líneas de metadatos
  y la vinculación base de braces, y la política sólo carga con exactamente esos valores.
- **Después del retiro.** El modo normal juzga el grafo fusionado como contenido de la base: un
  cambio que no toca las dependencias web es `CLEAN`, braces queda aceptado sobre el grafo
  revinculado y volver a mover `vite`, `vitest` o `next` falla cerrado
  (`DEPENDENCY_FILES_CHANGED`). El back-sync `main` → `development` entra sin conflictos.
- **Back-sync.** Llegó a `development` con #307 (merge `11f35da`). Su PR Validation tuvo el plan
  `MAIN_BACKSYNC:CERTIFIED_MAIN_HEAD`; REL-000 no era requerido. El primer intento falló en dos pruebas
  Playwright ajenas al diff, con el mismo código en `main` y en `development`: la carrera de puertos de
  `DriverStopsNextServer.ReservePort()` y la prueba BFF de ida y vuelta sin conexión. La única
  re-ejecución pasó.
- **Registro.** La fila `SEC-2026-14-PNPM-REMEDIATION-2026-10-21` del decision-log entró después, en un
  PR normal a `development`.

Las imágenes web ya no incluyen `vite`, `vitest` ni otra herramienta de desarrollo. La etapa de
build sigue instalando todo (`next build` necesita TypeScript y los tipos), pero la etapa final
copia `node_modules` de una etapa `prod-deps` que sólo ve `package.json`, `pnpm-lock.yaml` y
`pnpm-workspace.yaml` y corre `pnpm install --prod --frozen-lockfile`. El smoke de imágenes de CI
(`docs/development/branching-and-ci.md`) lee el almacén de pnpm de cada imagen web contra el lockfile
y falla si tiene un paquete fuera del grafo de producción. La única `devDependency` que queda es
`@types/node` 26.1.1 (sólo declaraciones de tipos, con su `undici-types`): `sharp` 0.35.5 la declara
como peer opcional y el lockfile la resuelve a la versión de desarrollo. `next start` no la carga.

### Remediación pnpm de zod (SEC-2026-15)

`SEC-2026-15-ZOD` (Issue #315, rama `fix/security-2026-15-zod`, base `9e55771`) remedia
`GHSA-mrhx-c7xc-m3w5` (CVE-2023-54404, alto, publicado el 2026-10-01 y con su rango corregido el
2026-10-23): `zod` `<4.6.6` puede agotar la memoria al validar arreglos grandes. `zod` 4.4.3 sólo
llega por las herramientas de lint: `eslint-config-next` 16.4.1 → `eslint-plugin-react-hooks`
7.1.1, que depende de `zod` y de `zod-validation-error` 4.0.2, que lo pide como peer. Ningún código
de la aplicación lo importa.

El owner decidió "Remediar con la tabla" (2026-10-24), por la ruta de SEC-2026-14. Si salen más
avisos que esta misma tabla corrige, se agregan sin volver a preguntar. La tabla:

| Paquete | De | A | Dónde |
|---|---|---|---|
| `zod` | 4.4.3 | 4.6.6 | transitivo de desarrollo, sólo lockfile |
| override nuevo | — | `"zod@<4.6.6": 4.6.6` | `apps/web/pnpm-workspace.yaml` |

- **Archivos.** `package.json` no cambia. `pnpm-workspace.yaml` gana la línea del override, justo
  antes de la arista de Sharp, como SEC-2026-11 colocó `source-map-js`. pnpm 11.15.1 regeneró el
  lockfile con `pnpm install --lockfile-only`; otra corrida no cambia nada. El lockfile suma 9 líneas
  y quita 8:
  - la línea del override en sus `overrides`;
  - la clave de `zod` y su integridad del registro npm;
  - la clave de la instantánea de `zod` y las referencias que la nombran:
    `zod-validation-error@4.0.2(zod@4.6.6)` y las dos entradas `zod` de la instantánea de
    `eslint-plugin-react-hooks@7.1.1`;
  - el rango peer que el lockfile anota para `zod-validation-error@4.0.2`, que pasa a `zod: 4.6.6`:
    pnpm aplica el override también a los rangos peer. El paquete declara el mismo rango que antes y
    ningún paquete ni versión se mueve por ello.

  Siguen 475 paquetes, ninguno nuevo.
- **Validador.** `validate_zod_remediation_diff` exige:
  - el manifiesto igual a la base;
  - el workspace igual a la base salvo la línea nueva antes de su ancla, con los overrides exactos
    (`allowed_overrides`) y sin que la base ya tuviera ese selector;
  - el lockfile igual a la base tras el movimiento de `zod`, el override insertado y la línea de
    metadatos declarada (`expected_lock_metadata_changes`), con el grafo exacto de SEC-2026-11
    (`validate_next_sharp_sourcemap_exact_lock_graph`);
  - la integridad de `zod@4.6.6` igual a la del registro npm;
  - el SHA-256 del lockfile, el conteo de paquetes, `zod` sólo en 4.6.6 y Sharp 0.35.5 en su arista;
    el smoke de Sharp es obligatorio.

  Cualquier otro archivo, línea, versión o prerelease falla cerrado. Para que el movimiento alcance
  la referencia que cierra el sufijo peer (`(zod@4.6.6)`), el reemplazo compartido de claves y
  referencias acepta también `)` después de la versión. `expected_lock_metadata_changes` sólo puede
  aparecer en SEC-2026-14 o SEC-2026-15, cada una con exactamente sus líneas
  (`LOCK_METADATA_CHANGES`).
- **braces (SEC-2026-10, Issue #180).** GitHub retiró ese aviso el 2026-10-23T12:53:02Z ("not a
  practically exploitable vulnerability"); desde entonces ni el audit de npm ni osv.dev lo reportan.
  Por eso la base autorizada tiene sólo el aviso de `zod` (1 alto) y la rama queda en cero. Su
  autorización sigue en la política: si vuelve a aparecer, se acepta sobre el grafo vigente. Como el
  lockfile cambia de bytes, la remediación revincula sólo su `expected_lockfile_sha256`
  (`3f5834c3…` → `f944eecd…`), como SEC-2026-11 y SEC-2026-14; ruta, paquete y versión no cambian.
  - Su `known_advisory_base_binding` hace que sólo su propia corrida lea la base con los bytes
    anteriores; el modo normal y cualquier otra remediación la leen contra los nuevos.
  - Si braces volviera a aparecer antes de la fusión, la base ya no sería la autorizada
    (`BASE_AUDIT_UNEXPECTED`) y habría que volver a fijar el conjunto esperado.
  - Retirar esa autorización o cerrar el Issue #180 no es parte de esta remediación.
  - La réplica de SEC-2026-14 lee braces tal como lo declaraba su `validated_target_sha`, como la de
    SEC-2026-11.
- **Orden (K4).** El mismo que SEC-2026-14: la remediación a `main`, el retiro en `main` (devuelve
  la línea `REL000_REMEDIATION_ID` de ambos flujos y el fixture a su forma de `9e55771`), el
  back-sync a `development` y la fila `SEC-2026-15-PNPM-REMEDIATION-2026-10-24` del decision-log en
  un PR normal a `development`.

Historia de la remediación:

- **Fusión.** Entró a `main` con #316 (merge `2f39bcc`), después de Foundation CI 13/13 en su
  cabeza `da7bfa1`; el árbol de ambos commits es el mismo.
- **Retiro en `main`.** Un PR pequeño a `main` (#317, merge `11bb7f2`) la movió a
  `historical_remediations`, justo después de SEC-2026-14, con `status` `MERGED`,
  `tracked_pull_request` 316 y `validated_target_sha`
  `da7bfa1`, la cabeza que validó Foundation CI. También devolvió la línea `REL000_REMEDIATION_ID`
  de ambos flujos y el fixture a su forma de `9e55771`. No tocó archivos normativos. Las pruebas de
  SEC-2026-15 reproducen ese commit como la autorización activa que fue. La entrada retirada sigue
  declarando la tabla exacta, la línea de metadatos y la vinculación base de braces, y la política
  sólo carga con exactamente esos valores.
- **Después del retiro.** El modo normal juzga el grafo fusionado como contenido de la base: un
  cambio que no toca las dependencias web es `CLEAN`, braces se aceptaría sobre el grafo
  revinculado si volviera a reportarse, y devolver `zod` a 4.4.3 o quitar su override falla
  cerrado (`DEPENDENCY_FILES_CHANGED`). El back-sync `main` → `development` entra sin conflictos.
- **Back-sync.** Llegó a `development` con #318 (merge `9387e1c`). Su PR Validation tuvo el plan
  `MAIN_BACKSYNC:CERTIFIED_MAIN_HEAD`, certificado por el push de Foundation 13/13 sobre `11bb7f2`;
  REL-000 no era requerido y quedó omitido. Los demás trabajos pasaron al primer intento.
- **Registro.** La fila `SEC-2026-15-PNPM-REMEDIATION-2026-10-24` del decision-log entró después, en un
  PR normal a `development`.

En `development` las imágenes web ya sólo llevan dependencias de producción (#311), así que no
incluyen `zod`. En `main` (`9e55771`) ese cambio aún no llegó: una imagen construida desde `main`
incluye `zod` en `node_modules` y `next start` nunca lo carga.

### Remediación NuGet y web (SEC-2026-17)

`SEC-2026-17-NUGET-WEB` (Issue #370, rama `fix/security-2026-17-nuget-web`, base `49af748`) es una
sola autorización para los dos ecosistemas, como SEC-2026-08. Desde el 2026-12-10 todo PR fallaba en
`dotnet restore` con NU1903 por `GHSA-jhxf-6qff-p2jg` (CVE-2026-128145, alto) en
`Microsoft.Bcl.Cryptography` 10.0.2, transitivo de `Microsoft.IdentityModel` 8.19.2 en cinco
proyectos. Al aplicar esa tabla aparecieron más avisos sin seguimiento que también dejaban la CI en
rojo: `GHSA-r5w3-c3gf-w53h` (CVE-2026-142212, alto) en `YamlDotNet` 18.1.0, directo sólo en
ContractTests, y trece avisos web en el audit real de pnpm 11.15.1 (2 críticos, 3 altos y 8
moderados). REL-000 toma un solo id de remediación por corrida y falla con cualquier aviso sin
seguimiento o con un crítico en la rama, así que todo entra en el mismo PR.

El owner decidió T1 "Remediar con la tabla", T4 "Ampliar la tabla" y T6 "Admitir rolldown 1.1.8"
(2026-12-23). Si salen más avisos que esta tabla corrige, se agregan sin volver a preguntar. La
tabla:

| Paquete | De | A | Dónde |
|---|---|---|---|
| `Microsoft.Bcl.Cryptography` | 10.0.2 | 10.0.16 | pin central nuevo; transitivo en 5 lockfiles |
| `YamlDotNet` | 18.1.0 | 18.1.2 | `Directory.Packages.props`; ContractTests |
| `next`, `eslint-config-next` | 16.4.1 | 16.4.5 | `apps/web/package.json`; la arista de Sharp pasa a `next@16.4.5>sharp` |
| `vite` | 8.1.6 | 8.1.7 | override nuevo `"vite@>=8.0.0 <8.1.7": 8.1.7` |
| `rolldown` y sus 15 `@rolldown/binding-*` | 1.1.5 | 1.1.8 | sólo lockfile; lo exige `vite` 8.1.7 (T6) |
| `cross-spawn` | 7.0.6 | 7.1.1 | override nuevo `"cross-spawn@>=7.0.0 <7.1.1": 7.1.1` |
| `ws` | 7.5.13 | 7.5.14 | override nuevo `"ws@>=7.0.0 <7.5.14": 7.5.14` |
| `semver` | 6.3.1 y 7.8.5 | 6.3.2 y 7.8.6 | overrides nuevos `"semver@>=6.0.0 <6.3.2"` y `"semver@>=7.0.0 <7.8.6"` |
| minimatch `GHSA-c859-jr93-m5j4` | — | aceptado como conocido | `SEC-2026-17-MINIMATCH-ESCAPE-TRACKED`, Issue #371 |

- **Mitad NuGet.** `Directory.Packages.props` gana el pin de `Microsoft.Bcl.Cryptography` 10.0.16,
  en orden alfabético antes de `Microsoft.EntityFrameworkCore`, y la línea de `YamlDotNet` cambia en
  su lugar. El pin transitivo ya estaba activo (SEC-2026-12). Los seis lockfiles se regeneraron sólo
  con `dotnet restore --force-evaluate` sobre los proyectos afectados, con el SDK 10.0.101 y con el
  10.0.116 que usa la CI, byte por byte iguales:
  - en Identity.Endpoints, Api, ArchitectureTests, IntegrationTests y UnitTests, el nodo de
    `Microsoft.Bcl.Cryptography` pasa de `Transitive` 10.0.2 a `CentralTransitive` 10.0.16; la arista
    de `Microsoft.IdentityModel.Tokens` sigue declarando 10.0.2;
  - en ContractTests, `YamlDotNet` sigue `Direct` y pasa a 18.1.2;
  - en UnitTests la regeneración además quita una arista vieja de un nodo `Project`:
    `notifications.infrastructure` ya no referencia `Locations.Application` desde NTF-005
    (`cf89e77`). No nombra paquete ni versión. La prueba permanente del grafo ignora los nodos
    `Project`, así que sólo la declara el grafo exacto de esta remediación
    (`expected_nuget_project_edge_removals`).

  El restore también reescribió los lockfiles de Worker y DatabaseMigrator, que no resuelven ningún
  paquete de la tabla y sólo perdían esa misma arista; se dejaron como estaban.
- **Mitad web.** El manifiesto cambia sólo `next` y `eslint-config-next`, en su lugar. El workspace
  renombra la arista de Sharp y gana los cinco overrides justo antes de ella, como SEC-2026-11 y
  SEC-2026-15. pnpm 11.15.1 regeneró el lockfile con `pnpm install --lockfile-only`; otra corrida no
  cambia nada. Siguen 475 paquetes, ninguno nuevo. Se mueven:
  - `next`, `eslint-config-next` y los diez `@next/*` a 16.4.5;
  - `vite` a 8.1.7; `vite` 8.1.7 pide `rolldown` `~1.1.7`, así que `rolldown` y sus quince bindings
    pasan de 1.1.5 a 1.1.8 (sólo llegan por `vitest`, desarrollo; T6);
  - `cross-spawn` a 7.1.1, `ws` a 7.5.14 y `semver` a 6.3.2 y 7.8.6.

  pnpm aplica el override de `vite` también a los rangos peer: el rango `vite` que el lockfile anota
  para `vitest@4.1.12` y `@vitest/mocker@4.1.12` pasa a `8.1.7`. Son las dos únicas líneas de
  metadatos (`expected_lock_metadata_changes`).
- **Validador.** `validate_dotnet_web_remediation_diff` revisa una vez el alcance de archivos y de
  dependencias de ambas mitades, y luego:
  - `validate_nuget_remediation_graph`, extraído sin cambios de comportamiento de la verificación de
    SEC-2026-12/13: el manifiesto central igual a la base tras las ediciones declaradas y cada
    lockfile igual a la base tras los movimientos declarados y la arista vieja declarada, con hash
    exacto por archivo;
  - `validate_web_remediation_graph`: el manifiesto con los pines en su lugar, el workspace con el
    renombre y las inserciones, el lockfile con el grafo exacto de SEC-2026-11, la integridad de
    cada paquete movido igual a la del registro npm, el SHA-256, el conteo, las versiones destino,
    los pines del importer y Sharp 0.35.5 en su arista. El smoke de Sharp es obligatorio.

  Cualquier otro archivo, línea, nodo, versión, integridad o prerelease falla cerrado. El único
  archivo de prueba fuera de REL-000 es `tools/ci/test_web_image_dependencies.py`, que nombra la
  versión de `vite` entre los paquetes de desarrollo.
- **Avisos de minimatch.** Los dos siguen en ambos audits, aceptados, sólo en desarrollo:
  - `GHSA-c859-jr93-m5j4` (`minimatch.escape()`, moderado) no tiene versión 10.x corregida y
    `@typescript-eslint/typescript-estree` 8.64.0 exige `^10.2.2`. Se acepta en su propia
    autorización activa, `SEC-2026-17-MINIMATCH-ESCAPE-TRACKED`, con la misma forma que SEC-2026-16 y
    su propio Issue abierto (#371), para que sobreviva al retiro de la remediación. Nunca corre en su
    propia rama.
  - SEC-2026-16 revincula sólo el hash de su lockfile (`f944eecd…` → `9bac80f4…`); paquete,
    versiones, padre y rutas no cambian. Una política de base anterior a SEC-2026-17 puede seguir
    trayendo, exactamente, la aceptación sobre el lockfile anterior.
  - `known_advisory_base_bindings` (sólo SEC-2026-17) hace que sólo su propia corrida lea la base con
    el lockfile anterior, para cada una de las dos aceptaciones.
  - `@typescript-eslint/typescript-estree` 8.73.0 (2026-11-16) y posteriores ya aceptan minimatch
    `^11.0.1`, que corrige ambos avisos. El owner decidió (T7, "Corregirlos después") moverlos en un
    PR de seguridad aparte, después del back-sync de SEC-2026-17, que retirará ambas aceptaciones.
- **Audits.** Base: 17 avisos (2 críticos, 5 altos, 10 moderados), exactamente los 15 de la tabla y
  los dos de minimatch. Rama: sólo los dos de minimatch (2 moderados). NuGet: 0 en los 71 proyectos.
- **Orden.** El de SEC-2026-15: la remediación a `main` con Foundation 13/13, el retiro en `main`
  (devuelve la línea `REL000_REMEDIATION_ID` de ambos flujos y la entrada de `remediation_issues` del
  fixture; la aceptación de minimatch sigue activa), el back-sync a `development` y la fila
  `SEC-2026-17-NUGET-REMEDIATION-2026-12-23` del decision-log en un PR normal a `development`.

Historia de la remediación:

- **Fusión.** Entró a `main` con #372 (merge `a9c81ec`), después de Foundation CI 13/13 en su
  cabeza `f98423a`; el árbol de ambos commits es el mismo.
- **Retiro en `main`.** Un PR pequeño a `main` la movió al final de `historical_remediations`,
  después de la aceptación retirada de braces, con `status` `MERGED`, `tracked_pull_request` 372 y
  `validated_target_sha` `f98423a`. También devolvió la línea `REL000_REMEDIATION_ID` de ambos
  flujos a su forma de `49af748` y quitó la entrada de la remediación de `remediation_issues` del
  fixture. `SEC-2026-17-MINIMATCH-ESCAPE-TRACKED` sigue activa junto a SEC-2026-16, con su Issue
  #371 en `known_advisory_issues`. No tocó `rel000.py` ni archivos normativos. Las pruebas de
  SEC-2026-17 reproducen ese commit como la autorización activa que fue; la entrada retirada sigue
  declarando su grafo NuGet, sus líneas de metadatos, sus dos vinculaciones base y la arista vieja,
  y la política sólo carga con exactamente esos valores.
- **Después del retiro.** El modo normal juzga el grafo fusionado como contenido de la base: un
  cambio que no toca dependencias es `CLEAN`, devolver `next` o `YamlDotNet` a su versión anterior
  falla cerrado, y los dos avisos de minimatch se aceptan sobre el lockfile generado mientras sus
  Issues (#324 y #371) sigan abiertos. SEC-2026-18 los corrigió después y retiró ambas aceptaciones.

### Remediación pnpm de typescript-eslint y minimatch (SEC-2026-18)

`SEC-2026-18-MINIMATCH` (Issue #376, rama `fix/security-2026-18-minimatch`, base `d933451`) corrige
los dos avisos de minimatch que estaban aceptados como conocidos, en lugar de seguir aceptándolos:

- `GHSA-g3hv-75wg-m249` (CVE-2026-118764, moderado, `>=7.0.0 <11.0.1`): SEC-2026-16, Issue #324;
- `GHSA-c859-jr93-m5j4` (CVE-2026-140006, moderado, `>=7.4.0 <11.0.8`): SEC-2026-17, Issue #371.

Ambos afectan sólo a `minimatch` 10.2.5, cuyo único padre es `@typescript-eslint/typescript-estree`
8.64.0, con 11 rutas de desarrollo por `eslint-config-next`. typescript-estree 8.73.0 (2026-11-16) y
posteriores piden `minimatch ^11.0.1`, y `eslint-config-next` 16.4.5 acepta `typescript-eslint ^8.56.0`,
así que basta con actualizar el lockfile: no hace falta override ni cambiar el manifiesto.

El owner decidió T7 "Corregirlos después" y T8 "Admitir el paquete nuevo" (2026-12-23). La tabla:

| Paquete | De | A | Dónde |
|---|---|---|---|
| `typescript-eslint` y los diez `@typescript-eslint/*` | 8.64.0 | 8.77.0 | sólo lockfile |
| `minimatch` | 10.2.5 | 11.0.21 | sólo lockfile; `minimatch` 3.1.5 sigue igual, fuera de ambos avisos |
| `@isaacs/nonrecursive-glob-match` | — | 1.1.9 (nuevo) | sólo lockfile; lo pide todo `minimatch` 11 corregido y no tiene dependencias (T8) |
| SEC-2026-16 y `SEC-2026-17-MINIMATCH-ESCAPE-TRACKED` | activas | retiradas | `historical_remediations` |

- **Archivos.** `package.json` y `pnpm-workspace.yaml` no cambian.
  - **Cómo se generó.** pnpm 11.15.1 con Node 24.13.0 generó el lockfile el 2026-12-23 con
    `pnpm update typescript-eslint --depth Infinity --lockfile-only`. Se usa tal cual, sin
    editarlo a mano (`a7b4b62d…`); otra corrida de `pnpm install --lockfile-only` no lo cambia.
  - **Por qué no se regenera.** pnpm 11 sólo resuelve una versión cuando cumple un día. Desde el
    2026-12-23T20:45Z tomaría `minimatch` 11.0.22, que además sube `brace-expansion` de 5.0.12 a
    5.1.6, y T8 no lo admitió.
  - **Paquetes.** Pasan de 475 a 476. Se mueven las once versiones de typescript-eslint y la de
    `minimatch`; entra el paquete nuevo.
  - **Metadatos.** Cambian sólo líneas declaradas:
    - typescript-estree 8.77.0 declara dos pares opcionales, `@typescript/native` y `tsrs`, que pnpm
      no instala. Los anota en `peerDependencies` y `peerDependenciesMeta` de ese paquete y en
      `transitivePeerDependencies` de las seis instantáneas que llegan a él;
    - el rango par de `@typescript-eslint/parser` en `@typescript-eslint/eslint-plugin` sigue a
      `^8.77.0`;
    - `minimatch` 11.0.21 declara `engines: {node: 20 || >=22}`;
    - la instantánea de `minimatch` enlaza el paquete nuevo.
- **Validador.** `validate_minimatch_fix_remediation_diff` exige:
  - el manifiesto y el workspace iguales a la base, con los overrides exactos (`allowed_overrides`);
  - en la base, exactamente las versiones de origen más las que se conservan
    (`expected_lock_kept_versions`: `minimatch` 3.1.5), y el paquete nuevo ausente;
  - el lockfile igual, línea por línea y en orden, a la base después de los cambios declarados.
    `_minimatch_fix_expected_lock_lines` los aplica en este orden:
    1. los movimientos, con el mismo mapeo de SEC-2026-10;
    2. `expected_lock_metadata_changes`: cada línea de metadatos cambia en su entrada de `packages`,
       exactamente una vez;
    3. `expected_lock_line_insertions`: cada inserción va justo después de su ancla, que debe
       aparecer una sola vez en su entrada, sin que la línea ya exista;
    4. `expected_lock_package_additions`: el paquete nuevo, con su clave e integridad en `packages`
       y su instantánea vacía, justo antes de su ancla en ambas secciones.

    La única otra diferencia admitida es la integridad de cada paquete movido, que debe ser
    exactamente la del registro npm (`expected_lock_integrities`);
  - el SHA-256 del lockfile, el conteo (la base más el paquete nuevo), las versiones destino y
    conservadas, y Sharp 0.35.5 en su arista. El smoke de Sharp es obligatorio;
  - que ningún paquete de la tabla esté en el grafo de producción que exige el smoke de imágenes,
    calculado con `production_graph` de `tools/ci/web_image_dependencies.py`.

  Cualquier otro archivo, línea, versión, integridad, override o prerelease falla cerrado. Los campos
  nuevos (`expected_lock_kept_versions`, `expected_lock_package_additions`,
  `expected_lock_line_insertions`, `retired_known_advisories`) sólo existen en esta autorización,
  activa o retirada, con exactamente sus valores.
- **Aceptaciones retiradas.** Ambas pasan al final de `historical_remediations`, como se retiró
  braces:
  - `status` `MERGED`, el PR que la aceptó (`tracked_pull_request`) y su cabeza validada
    (`validated_target_sha`): SEC-2026-16 con #325 y `0c0cb87`; la de SEC-2026-17 con #372 y `f98423a`;
  - cada una conserva todos sus demás campos, igual que estaba activa en `d933451`.

  Mientras SEC-2026-18 exista, activa o retirada, la política exige ambas retiradas con exactamente
  esos valores (`retired_known_advisories`) y rechaza que alguna vuelva a estar activa. Sin
  aceptaciones activas, un aviso de minimatch que vuelva a aparecer falla cerrado
  (`UNTRACKED_DEPENDENCY_ADVISORY`).
- **Audits.** Base: exactamente los dos avisos de minimatch (2 moderados). Rama: 0. Nada queda
  aceptado. El lint da el mismo resultado: 0 errores, 0 advertencias y las mismas reglas efectivas.
- **Flujos y fixture.** La línea `REL000_REMEDIATION_ID` de ambos flujos mapea la rama de SEC-2026-18
  en lugar de la de SEC-2026-16, ya retirada. El fixture vincula SEC-2026-18 con el Issue #376 en
  `remediation_issues` y deja `known_advisory_issues` vacío: ya no se consulta ningún Issue de aviso
  conocido.
- **Pruebas.** Las de SEC-2026-16 y SEC-2026-17 reproducen la política de `d933451` con ambas
  aceptaciones activas y sin SEC-2026-18 (`replay_before_sec_2026_18`), sobre el lockfile de esa base.
- **Orden.** El de SEC-2026-15:
  1. la remediación a `main` con Foundation 13/13;
  2. el retiro en `main`, que devuelve la línea `REL000_REMEDIATION_ID` de ambos flujos sin SEC-2026-16
     y quita la entrada de la remediación del fixture;
  3. el back-sync a `development`;
  4. la fila `SEC-2026-18-MINIMATCH-FIXED-2026-12-23` del decision-log en un PR normal a `development`.

  Cuando la remediación llegue a `main` se cierran los Issues #324 y #371.

Historia de la remediación:

- **Fusión.** Entró a `main` con #379 (merge `c0839ed`), después de Foundation CI 13/13 en su
  cabeza `7401abf`; el árbol de ambos commits es el mismo. REL-000 corrió en `SECURITY_REMEDIATION`
  con `REL000_SECURITY_REMEDIATION_READY_FOR_MERGE`.
- **Retiro en `main`.** Un PR pequeño a `main`:
  - movió la autorización al final de `historical_remediations`, después de las dos aceptaciones
    que retiró, con `status` `MERGED`, `tracked_pull_request` 379 y `validated_target_sha`
    `7401abf`;
  - dejó la línea `REL000_REMEDIATION_ID` de ambos flujos sólo con SEC-2026-08, como quedó tras
    retirar braces (`51c2dd5`): SEC-2026-16 ya está retirada y no se vuelve a mapear;
  - dejó vacío `remediation_issues` del fixture.

  No tocó `rel000.py`, el lockfile ni archivos normativos. Las pruebas de SEC-2026-18 reproducen
  ese commit como la autorización activa que fue y leen cada archivo de `validated_target_sha`. La
  entrada retirada sigue declarando la tabla exacta, las inserciones, la versión conservada y las
  dos aceptaciones retiradas. La política sólo carga con exactamente esos valores, y mientras la
  entrada exista ninguna de las dos aceptaciones puede volver a estar activa.
- **Después del retiro.** Sólo SEC-2026-08 queda activa y no se acepta ningún aviso. El modo normal
  juzga el grafo fusionado como contenido de la base: un cambio que no toca dependencias es `CLEAN`,
  y devolver `minimatch` a 10.2.5 o regenerar a 11.0.22 falla cerrado (`DEPENDENCY_FILES_CHANGED`).
  REL-000 ya no consulta los Issues #324 y #371, así que pueden cerrarse; el #376 se cierra cuando
  `development` reciba el retiro y la fila del decision-log.

### Retiro del aviso conocido de braces (SEC-2026-10)

`SEC-2026-10-BRACES-DOS-TRACKED` (Issue #180, rama `fix/security-2026-10-braces-dos-tracked`, base
`8100c87`) aceptaba `GHSA-vfj7-8cjw-p6xm` (`braces` 3.0.3, alto, sólo de desarrollo por
`eslint-config-next` → `@next/eslint-plugin-next` → `fast-glob` → `micromatch` → `braces`), porque
ninguna versión de `braces` lo corregía. Entró a `main` con #181 (merge `1799568`, el 2026-10-03; su
cabeza `b66d83c` pasó sus 15 checks, REL-000 incluido, y tiene el mismo árbol). SEC-2026-11, SEC-2026-14
y SEC-2026-15 revincularon después su ruta y su hash al lockfile que cada una generó.

GitHub retiró el aviso el 2026-10-23T12:53:02Z; desde entonces ni el audit de npm ni osv.dev lo
reportan. Su condición de salida (publicar `braces>=3.0.4`) nunca ocurrió y no hace falta mover
ninguna dependencia: `apps/web/pnpm-lock.yaml` sigue con `braces` 3.0.3. El owner decidió retirar la
autorización con un PR pequeño a `development`, como #292, sin back-sync, y registrarla como las
retiradas recientes (fila `SEC-2026-10-BRACES-RETIREMENT-2026-10-29` del decision-log).

- **Política.** La entrada pasó de `active_remediations` al final de `historical_remediations` con
  `status` `MERGED`, `tracked_pull_request` 181 y `validated_target_sha` `b66d83c`, como SEC-2026-12 a
  SEC-2026-15. Aquí `MERGED` registra que se fusionó el PR que aceptó el aviso (#181); el motivo del
  retiro fue el retiro del aviso en GitHub, no una remediación. Ningún otro valor registrado cambia: el
  aviso aceptado sigue declarando la ruta 16.4.1, el `expected_lockfile_sha256` `f944eecd…` y la
  condición de salida original. Es la primera autorización de aviso conocido que se retira; la política
  no tenía forma para ello y el owner eligió esta (P2).
- **Flujos y fixture.** La línea `REL000_REMEDIATION_ID` de ambos flujos ya no nombra la rama de braces
  (siguen idénticas) y `tests/fixtures/rel-000/security-tracking.json` deja `remediation_issues` y
  `known_advisory_issues` vacíos, así que REL-000 no consulta ningún Issue de aviso conocido. El paso
  que los consulta sigue en los flujos y funciona con la lista vacía.
- **Si braces vuelve a aparecer.** `rel000.py` no cambia: sólo una autorización activa acepta un aviso
  conocido, así que un audit que vuelva a reportar braces falla cerrado en modo normal:
  `UNTRACKED_DEPENDENCY_ADVISORY` si está en ambos audits y `NEW_DEPENDENCY_ADVISORY` si sólo está en la
  rama, aunque el Issue #180 siga abierto y se consulte. La rama de braces ya no activa el modo de
  remediación (`REMEDIATION_ID_NOT_ACTIVE`). Volver a aceptarlo exigiría otra decisión del owner.
- **Modo normal.** Un cambio que no toca las dependencias web sigue siendo `CLEAN` sobre el lockfile
  actual, con audit cero y sin avisos aceptados.
- **Réplicas.** Las pruebas reproducen braces como la autorización activa que fue, justo después de
  SEC-2026-08, y cada réplica lo lee tal como lo declaraba su propio `validated_target_sha`:
  - #181, sobre el grafo 16.3.6 (lockfile `a85a581a…`), con los archivos de `b66d83c`;
  - SEC-2026-11, SEC-2026-12 y SEC-2026-13, sobre el grafo 16.3.8 (`336b1c82…`). Las de SEC-2026-12 y
    SEC-2026-13 leían el lockfile del checkout; ahora leen el de su `validated_target_sha`, porque
    nadie volverá a revincular braces;
  - SEC-2026-14, sobre el grafo 16.4.1 (`3f5834c3…`), y SEC-2026-15, sobre `f944eecd…`.

  La entrada retirada, sin los tres campos del retiro, es exactamente la autorización que acepta la
  validación exacta de braces, y, salvo la ruta y el hash revinculados, la que validó #181.
- **Ruta.** El PR va sólo a `development`. `main` conserva la autorización hasta la próxima promoción,
  sin efecto porque el aviso ya no se reporta. El owner cierra el Issue #180 con la nota del retiro
  después de la fusión.

## Admisión explícita de dependencias (GOV-DEPENDENCY-ADMISSION-001)

Desde MVP-1 el owner admite dependencias nuevas una por una ("Admisión
explícita", 2026-09-27). Cada entrada de `dependency_admissions` (política v3,
`mode: DEPENDENCY_ADMISSION`) registra:

- `id`, `status` (`ACTIVE` o `MERGED`), `owner_decision_id`, `ecosystem`
  (`nuget`; `pnpm` está reservado y el cargador lo rechaza con
  `DEPENDENCY_ADMISSION_ECOSYSTEM_UNSUPPORTED` mientras no exista su chequeo) y un
  `expires` opcional (`YYYY-MM-DD`);
- `authorized_source_branch`, única entre todos los registros de la política;
- `admitted_direct_packages` y `admitted_transitive_packages`: `id`, versión
  exacta estable y `content_hash` (SHA-512 del `.nupkg` tal como lo fija
  `packages.lock.json`);
- `allowed_dependency_files`, `required_dependency_files` y
  `allowed_project_files` (los `.csproj` que pueden ganar el `PackageReference`).

La admisión se ata a la rama y al conjunto de paquetes, no a un SHA base:
`main` avanza (PR #84) y la base del PR de dependencias cambia sin que cambie lo
admitido. La protección contra autoautorización viene de otro lado: REL-000 lee
las admisiones con `git show <base>:tools/rel-000/security-remediation-policy.json`
sobre la base probada (primer padre del merge ref), nunca del árbol del PR; una
base con política v2 no admite nada.

REL-000 corre en `NORMAL_RELEASE_EVIDENCE` y aplica dos capas:

1. **Grafo permanente** (`package_graph_lockfile_diff`,
   `validate_admitted_central_packages`). Admisiones `ACTIVE` y `MERGED` cuentan
   para siempre. `Directory.Packages.props` debe ser la base más exactamente las
   líneas `<PackageVersion Include=".." Version=".." />` de paquetes directos
   admitidos; al quitarlas debe reproducir los bytes de la base. En cada lock
   file, los nodos de la base no se quitan ni cambian (incluido `contentHash`) y
   cada nodo nuevo es un paquete admitido con id, versión y hash exactos; sólo un
   paquete directo admitido puede aparecer como `Direct` o `CentralTransitive`.
   Esto mantiene verde `test_k_changed_lockfiles_preserve_the_baseline_package_graph`
   contra la base MVP-0 `988926c7…` después de que el paquete llega a `main` y se
   sincroniza con `development`.
2. **Introducción contra la base probada** (`validate_dependency_admission_source`).
   Si el PR agrega paquetes admitidos respecto de su base, debe venir de la rama
   autorizada de una sola admisión `ACTIVE` y no vencida, cambiar sólo
   `allowed_dependency_files` ∪ `allowed_project_files` y entregar el conjunto
   completo (`required_dependency_files`, todos los directos en el props y todos
   los paquetes en algún lock file). El reporte registra
   `dependency_diff_against_base = ADMITTED_DEPENDENCIES` y
   `dependency_admission_ids`.

Todo lo demás sigue fallando cerrado con los códigos existentes
(`BASELINE_CENTRAL_PACKAGES_CHANGED`, `UNAUTHORIZED_DEPENDENCY_FILE_CHANGED`,
`DEPENDENCY_FILES_CHANGED`) o con los nuevos:
`DEPENDENCY_ADMISSION_UNREGISTERED_PACKAGE`,
`DEPENDENCY_ADMISSION_VERSION_MISMATCH`,
`DEPENDENCY_ADMISSION_CONTENT_HASH_MISMATCH`,
`DEPENDENCY_ADMISSION_DIRECT_PACKAGE_NOT_ADMITTED`,
`DEPENDENCY_ADMISSION_BASELINE_PACKAGE_CHANGED`,
`DEPENDENCY_ADMISSION_BASELINE_PACKAGE_REMOVED`,
`DEPENDENCY_ADMISSION_NODE_INVALID`,
`DEPENDENCY_ADMISSION_BRANCH_NOT_AUTHORIZED`,
`DEPENDENCY_ADMISSION_NOT_ACTIVE`, `DEPENDENCY_ADMISSION_EXPIRED`,
`DEPENDENCY_ADMISSION_FILE_NOT_ALLOWED`, `DEPENDENCY_ADMISSION_INCOMPLETE`,
`DEPENDENCY_ADMISSION_AMENDMENT_CONFLICT` y `DEPENDENCY_ADMISSION_POLICY_INVALID`. Los modos `SECURITY_REMEDIATION` (Sharp,
SEC-2026-08, SEC-2026-09) no consultan admisiones y no cambian.

La primera admisión es `AUTH-001-OIDC` (PR #92, rama `deps/auth-001-oidc`):
`Microsoft.AspNetCore.Authentication.OpenIdConnect` 10.0.10 directo y sus
transitivos `Microsoft.IdentityModel.{Abstractions,JsonWebTokens,Logging,Protocols,Protocols.OpenIdConnect,Tokens}`
8.19.2, `System.IdentityModel.Tokens.Jwt` 8.19.2 y `Microsoft.Bcl.Cryptography`
10.0.2. El PR #92 se fusionó en `main` el 2026-09-27 y llegó a `development` por
MAIN_BACKSYNC (#106); desde entonces su `status` es `MERGED`: los paquetes siguen
admitidos y la rama deja de abrir PRs a `main`.

La segunda admisión es `ADP-001-AZURE` (PR #124, rama `deps/adp-001-azure`):
`Azure.Extensions.AspNetCore.DataProtection.Keys` 1.6.4, `Azure.Identity` 1.21.0,
`Azure.Security.KeyVault.Keys` 4.10.1, `Azure.Security.KeyVault.Secrets` 4.11.1 y
`Azure.Storage.Blobs` 12.29.2 directos, sus transitivos exactos y las enmiendas del baseline
descritas abajo. El PR #124 se fusionó en `main` el 2026-09-27 y llegó a `development` por
MAIN_BACKSYNC (#134); desde entonces su `status` es `MERGED`: los paquetes y las enmiendas
siguen admitidos y la rama deja de abrir PRs a `main`.

La tercera admisión es `OBS-003-OPENTELEMETRY` (PR #247, rama `deps/obs-003-opentelemetry`):
`Azure.Monitor.OpenTelemetry.Exporter` 1.10.0 y `OpenTelemetry.Extensions.Hosting` 1.19.1
directos en la API y el Worker, sus 10 transitivos exactos (5 `Microsoft.Extensions.*` solo en el
lock de ArchitectureTests) y 6 subidas encadenadas sobre paquetes de ADP-001-AZURE (Azure.Core
1.61.0 → 1.63.0 y las cinco que arrastra), con la admisión explícita del owner
(`OBS-003-DEPENDENCY-ADMISSION-2026-10-13`). El PR #247 se fusionó en `main` el 2026-10-13 y
llegó a `development` por MAIN_BACKSYNC (#249); desde entonces su `status` es `MERGED`: los
paquetes y las subidas siguen admitidos y la rama deja de abrir PRs a `main`.

### Enmiendas exactas del baseline (GOV-DEPENDENCY-ADMISSION-001, ADP-001)

Algunas restauraciones cambian nodos del baseline de forma inevitable. Una admisión puede
declararlo con tres campos opcionales, todos exactos (archivo de lock, framework, paquete,
versión y `content_hash`; sin comodines ni rangos) y limitados a sus
`allowed_dependency_files`:

- `additional_package_versions` (`id`, `version`, `content_hash`, `lock_files`): una versión
  adicional de un paquete que **otra** admisión ya admite, distinta de la admitida, sólo como
  nodo `Transitive` y sólo en los locks nombrados. La clave de uso es `id@version`.
- `baseline_package_upgrades` (`lock_file`, `framework`, `id`, `from_version`,
  `from_content_hash`, `to_version`, `to_content_hash`): un nodo del baseline pasa de la versión
  y hash exactos a una versión que la propia admisión admite; el tipo de nodo no cambia.
- `baseline_package_removals` (`lock_file`, `framework`, `id`, `version`, `content_hash`): un
  nodo exacto del baseline desaparece de un lock (nodos que el SDK poda). Otros nodos de ese lock
  y framework pueden perder **sólo** aristas `dependencies` hacia nodos retirados; cualquier otro
  cambio sigue fallando con `DEPENDENCY_ADMISSION_BASELINE_PACKAGE_CHANGED`.

El registro rechaza con `DEPENDENCY_ADMISSION_POLICY_INVALID` las entradas incompletas o con
campos desconocidos, los comodines, los locks fuera del allowlist, una versión adicional de un
paquete no admitido por otra admisión (o igual a la admitida), un upgrade que no aterriza en una
versión admitida por la misma admisión y un nodo enmendado dos veces. En la introducción
(`validate_dependency_admission_source`) cada enmienda declarada debe entregarse en su lock
(`DEPENDENCY_ADMISSION_INCOMPLETE` si no), y la capa permanente contra el baseline MVP-0 acepta
las enmiendas de admisiones `ACTIVE` y `MERGED`. Pruebas: `DependencyAdmissionAmendmentTests`.

### Subidas encadenadas entre admisiones (GOV-REL000-CHAINED-UPGRADES-2026-10-12)

Una restauración nueva puede tener que mover otra vez un nodo que una admisión anterior ya
subió (OBS-003: `Microsoft.Bcl.AsyncInterfaces` de `tests/Paqueteria.IntegrationTests` pasó de
6.0.0 a 10.0.9 con ADP-001 y Azure.Core 1.63 lo lleva a 10.0.10), o un nodo que otra admisión
admitió y que no está en el baseline (Azure.Core 1.61.0 de ADP-001 → 1.63.0). Dos reglas exactas,
que sólo endurecen el control:

- **Cadena exacta.** Para un mismo nodo (archivo de lock, framework e `id`), las
  `baseline_package_upgrades` de admisiones distintas forman una cadena en el orden de la
  política: cada paso empieza exactamente donde termina el anterior (`from_version` y
  `from_content_hash` iguales a `to_version` y `to_content_hash` del paso previo, misma
  escritura del `id`) y no vuelve a una versión ni a un `content_hash` ya visitados. Cualquier
  otro encime de bajas o subidas entre admisiones (un paso que no continúa la cadena, una
  segunda baja del mismo nodo, una baja y una subida del mismo nodo) se rechaza al cargar la
  política con `DEPENDENCY_ADMISSION_AMENDMENT_CONFLICT`; ninguna declaración reemplaza a otra.
  La misma versión adicional declarada dos veces (con cualquier mayúscula) sigue rechazándose
  antes, en el registro, con `DEPENDENCY_ADMISSION_POLICY_INVALID`; el índice de enmiendas sólo
  la marca como `DEPENDENCY_ADMISSION_AMENDMENT_CONFLICT` si se le llama directamente con
  admisiones sin validar.
- **Comparación por pasos.** El nodo base debe estar exactamente donde empieza un paso declarado
  y el nodo actual exactamente donde termina ese paso o uno posterior. Contra el baseline MVP-0
  (`test_k`) es la cadena declarada desde su inicio hasta donde esté hoy el nodo: un prefijo
  (6.0.0 → 10.0.9) mientras la admisión posterior no se entrega y 6.0.0 → 10.0.9 → 10.0.10
  cuando sí, sólo por esos pasos declarados. Contra la base probada un PR entrega un solo paso,
  pero no por la comparación (que acepta cualquier tramo de pasos consecutivos) sino por la
  regla de una sola admisión de `validate_dependency_admission_source`: cada paso se acredita a
  la admisión que lo declara (clave `upgrade:<lock>:<framework>:<id>@<to_version>`), una admisión
  declara a lo sumo un paso por nodo y un PR sólo puede introducir los paquetes de una admisión
  `ACTIVE`, desde su rama. Un salto sobre pasos de dos admisiones, o la rama de una admisión que
  entrega el paso de otra, falla con `DEPENDENCY_ADMISSION_BRANCH_NOT_AUTHORIZED`.
- **Subida sobre versión adicional.** Una subida que aterriza en una versión de
  `additional_package_versions` de la misma admisión, con su hash y en un lock nombrado por esa
  versión, entrega `id@version` en ese lock. Así la introducción contra la base probada deja de
  marcar como incompleta la subida de un nodo ya admitido; una versión adicional nombrada para un
  lock donde el nodo no subió sigue fallando con `DEPENDENCY_ADMISSION_INCOMPLETE`.

Límite conocido (anterior a esta regla, sin cambio de comportamiento): un paso que baja de versión
(`to_version` menor que `from_version`) se acepta si el owner lo declara exactamente; REL-000 no
compara versiones con el orden de NuGet. Queda como seguimiento: decidir si una bajada exige una
marca explícita o se rechaza.

### Grafo NuGet de una remediación de seguridad (SEC-2026-12)

`SEC-2026-12-SIGNALR-CRYPTOGRAPHY` (Issue #260, rama `fix/security-2026-12-signalr-common`, base
`fbc77db`) es la primera remediación de seguridad sólo NuGet desde el congelamiento MVP-0. El owner
decidió "Remediar con la tabla", "Los 4 en un PR", "Fijado transitivo" e "Incluir los 6"
(2026-10-13). La fila `SEC-2026-12-NUGET-REMEDIATION-2026-10-13` del decision-log y su entrada del
CHANGELOG entraron con el PR de retiro hacia `development`, como en #208. Así el PR de remediación a
`main` no tocó `docs/normative/**` y el back-sync no tuvo conflictos. El cambio es:

- `Microsoft.AspNetCore.SignalR.Client` pasa de 10.0.10 a 10.0.13;
- `CentralPackageTransitivePinningEnabled` queda activo en todo el repositorio;
- `System.Security.Cryptography.Pkcs` y `.Xml` se fijan en 10.0.13;
- los 14 paquetes SignalR de la tabla del owner se mueven sólo en el lock de IntegrationTests;
- Xml y Pkcs se mueven en los locks de ArchitectureTests, ContractTests, IntegrationTests y
  DatabaseMigrator, y quedan `CentralTransitive`.

En modo `SECURITY_REMEDIATION`, `validate_signalr_cryptography_remediation_diff` exige:

- `Directory.Packages.props` igual a la base más exactamente esas tres ediciones, en su lugar;
- cada uno de los cuatro locks igual al grafo base más exactamente los 16 movimientos declarados en
  `expected_nuget_package_moves`, con `from`/`to` y `contentHash` exactos;
- cada lock con el SHA-256 de su archivo generado (`expected_lockfile_sha256`).

Cualquier otro archivo o nodo falla cerrado.

El grafo permanente (capa 1, `test_k` contra el baseline MVP-0 `988926c7…`) sólo admitía
baseline + admisiones, y ADP-001 admitió Xml y Pkcs 10.0.10 únicamente como transitivos. Ahora
también acepta exactamente los movimientos de esta remediación: `security_remediation_nuget_graphs`
lee la autorización (activa o, ya retirada, histórica). El parámetro opcional `nuget_remediations`
de `package_graph_lockfile_diff`, `validate_baseline_package_graph_lockfile_diff`,
`validate_admitted_central_packages` y `_baseline_central_package_versions` deshace en memoria esos
movimientos antes de juzgar el grafo:

- un nodo vuelve a su origen sólo si está exactamente en su destino (versión, hash, tipo y
  `requested`);
- el manifiesto central se revierte sólo si están presentes todas sus ediciones.

Todo lo demás se juzga como antes y cualquier otra deriva falla cerrada. Los campos del grafo
(`NUGET_REMEDIATION_GRAPH_FIELDS`) sólo pueden aparecer en la autorización exacta de SEC-2026-12,
activa o retirada, y sólo con exactamente sus movimientos. La evidencia de liberación nunca pasa
`nuget_remediations`, así que el código del modo normal y de las admisiones no cambia.

Historia de la remediación:

- **Fusión.** Entró a `main` con #261 (merge `a29ab4a`).
- **Back-sync.** Llegó a `development` con #262 (merge `b5a1fc9`). El primer intento de PR Validation del
  back-sync falló REL-000 con `DEPENDENCY_ADMISSION_VERSION_MISMATCH`: Pkcs 10.0.13 frente al 10.0.10 que
  admite ADP-001-AZURE.
  - La causa: la corrida de Foundation por `push` en `main` (`a29ab4a`) aún no terminaba, así que el
    clasificador cayó a `FULL:MAIN_BACKSYNC_UNCERTIFIED` y REL-000 corrió en modo normal contra una base sin la
    remediación.
  - Con esa corrida en 13/13, una re-ejecución completa lo clasificó `MAIN_BACKSYNC:CERTIFIED_MAIN_HEAD` y
    pasó.
- **Retiro.** La autorización quedó en `historical_remediations` con:
  - `status` `MERGED`;
  - `tracked_pull_request` 261;
  - `validated_target_sha` `bfe9c1b`, la cabeza que Foundation CI validó 13/13 (como #208 fijó la cabeza
    de #206); su árbol es idéntico al de `a29ab4a`.

  Las pruebas de SEC-2026-12 reproducen ese commit. El grafo permanente sigue leyendo la entrada retirada.
- **Después del retiro.** Un PR hacia `development` en modo normal se juzga contra una base que ya tiene
  esos nodos:
  - los locks que no cambia no se juzgan;
  - un cambio legítimo de uno de los cuatro locks (sólo nodos `Project`, o un paquete admitido) pasa;
  - volver a mover Xml, Pkcs o un paquete SignalR de esa tabla falla cerrado, igual que un consumidor nuevo
    de Xml o Pkcs.

Lo que sí cambia es lo que una admisión futura puede admitir, porque el fijado transitivo queda
activo en todo el repositorio. Dos casos fallan cerrados:

- una admisión que agregue un `PackageVersion` para un paquete que ya es transitivo en algún lock
  convierte ese nodo de `Transitive` en `CentralTransitive`, y `_existing_lock_admitted_diff` lo
  rechaza con `DEPENDENCY_ADMISSION_BASELINE_PACKAGE_CHANGED`;
- un consumidor nuevo de Xml o Pkcs en un lock que hoy no los tiene también falla: ADP-001 los admitió
  sólo en 10.0.10 y como transitivos, y el nodo nuevo es 10.0.13 `CentralTransitive`.

Esos casos necesitan una regla nueva del owner.

### Segunda remediación NuGet: Microsoft.OpenApi.YamlReader (SEC-2026-13)

`SEC-2026-13-OPENAPI-YAMLREADER` (Issue #280, rama `fix/security-2026-13-openapi-yamlreader`,
base `13765fb`) remedia `GHSA-7pxr-59rr-hqj2` (CVE-2026-72923, alta): denegación de servicio por
expansión de alias YAML en `Microsoft.OpenApi.YamlReader` `>=2.0.0-preview.11 <2.12.0`. Sólo
ContractTests usa ese paquete, para leer el AI-05 del propio repositorio. `Microsoft.OpenApi`
(núcleo) no tiene aviso, pero YamlReader 2.12.0 exige `Microsoft.OpenApi` 2.12.0. El owner
decidió "Remediar con la tabla" (2026-10-19), por la misma ruta que SEC-2026-12. La fila
`SEC-2026-13-NUGET-REMEDIATION-2026-10-19` del decision-log y su entrada del CHANGELOG entraron con el
PR de retiro hacia `development`, como en SEC-2026-12. Así el PR de remediación a `main` no tocó
`docs/normative/**` y el back-sync no tuvo conflictos. El cambio es exactamente la tabla del owner:

- `Microsoft.OpenApi` pasa de 2.7.5 a 2.12.0 en los locks de la API y de ContractTests (`Direct`) y en
  los de ArchitectureTests e IntegrationTests (`CentralTransitive`), sin cambiar de tipo;
- en esos dos últimos locks, el nodo `Project` `paqueteria.api` pide `Microsoft.OpenApi`
  `[2.12.0, )` en vez de `[2.7.5, )`: es la referencia directa de la API;
- `Microsoft.OpenApi.YamlReader` pasa de 2.7.5 a 2.12.0 sólo en el lock de ContractTests, con su
  arista a `Microsoft.OpenApi`;
- `SharpYaml` sigue en 2.1.4, byte a byte. No se agrega ningún `PackageVersion` y el fijado
  transitivo sigue como lo dejó SEC-2026-12.

`validate_openapi_yamlreader_remediation_diff` usa el mismo validador de grafo exacto que
SEC-2026-12 (`validate_nuget_security_remediation_diff`): el manifiesto igual a la base más las dos
ediciones en su lugar, cada uno de los cuatro locks igual al grafo base más los dos movimientos
declarados, y el SHA-256 de cada lock generado. Para este grafo, las funciones compartidas aceptan
dos casos que SEC-2026-12 no tenía, ambos exactos y simétricos al deshacer:

- un nodo que ya era `CentralTransitive` con `requested` igual a `[from, )` se mueve a `[to, )` y
  conserva su tipo;
- la petición de un nodo `Project` por un paquete movido sigue al movimiento sólo si es exactamente
  `[from, )`.

`nuget_remediation_expected_props` sólo exige una base sin fijado transitivo cuando la remediación lo
activa (`central_package_transitive_pinning_required`, `true` en SEC-2026-12 y `false` aquí). Los
campos del grafo sólo pueden aparecer en la autorización exacta de SEC-2026-12 o de SEC-2026-13
(`NUGET_REMEDIATION_GRAPHS`), activa o retirada, cada una con exactamente su grafo. El grafo
permanente (`test_k`) deshace ambos; sin el de SEC-2026-13 el checkout falla con
`BASELINE_CENTRAL_PACKAGES_CHANGED`. La evidencia de liberación sigue sin pasar `nuget_remediations`.

El documento OpenAPI que genera la API (`/openapi/v1.json`, sólo en `Development`) es idéntico byte
a byte con 2.7.5 y con 2.12.0.

Historia de la remediación:

- **Fusión.** Entró a `main` con #282 (merge `b949dd8`). La corrida de Foundation por `push` en `main`
  sobre `b949dd8` pasó 13/13.
- **Back-sync.** Llegó a `development` con #286 (merge `be6e84c`). Su PR Validation pasó en el primer
  intento, con el plan certificado por esa corrida de Foundation; REL-000 no era requerido.
- **Retiro.** La autorización quedó en `historical_remediations` con:
  - `status` `MERGED`;
  - `tracked_pull_request` 282;
  - `validated_target_sha` `39252f4`, la cabeza que Foundation CI validó 13/13 (como en SEC-2026-12); su
    árbol es idéntico al de `b949dd8`.

  Las pruebas de SEC-2026-13 reproducen ese commit. El grafo permanente sigue leyendo la entrada retirada,
  después de la de SEC-2026-12.
- **Después del retiro.** Un PR hacia `development` en modo normal se juzga contra una base que ya tiene
  esos nodos:
  - los locks que no cambia no se juzgan;
  - un cambio legítimo de uno de los cuatro locks (sólo nodos `Project`, o un paquete admitido) pasa;
  - volver a mover `Microsoft.OpenApi` o `Microsoft.OpenApi.YamlReader` (por ejemplo, de regreso a 2.7.5 o
    a 2.12.2), o mover `SharpYaml`, falla cerrado.

## Rollback REL-000

El rollback de este bloque es no destructivo:

1. retirar el job agregador y el provenance agregado a los producers;
2. retirar `tools/test-rel-000-internal-release.ps1`, `tools/rel-000/`,
   `tests/fixtures/rel-000/` y la documentación REL-000;
3. conservar toda funcionalidad MVP-0, migrations, datos y artifacts externos;
4. no ejecutar DDL, no borrar backups, no eliminar keys y no modificar la
   normativa v0.6.

La matriz completa se conserva en el reporte de liberación y en
`rel000-rollback-evidence.json`. Cada fila distingue
`rollback_reference_verified` de `rollback_execution_verified`: la presencia de
un comando no afirma que ese rollback individual haya sido ejecutado. Para el
gate REL-000, 14 escenarios lanzan el wrapper/generador real en subprocess,
verifican cancelación/fallo en distintas fases, rechazos por SHA/run/manifest,
guardas contra links, limpieza de staging/output y preservación de inputs y
destinos ajenos.

## Fase de decisión humana

La fase técnica y la fase humana son independientes:

1. La evidencia técnica aprobada sigue siendo el artifact `8834236041` de
   Foundation CI `30750187893`, attempt 1, sobre
   `3b23a26d97e31424ba023aa4ecf204142ece0445`, con digest
   `sha256:66f8465a79fd4f082cc715724087f507bb9b528fc57a31aa1241accfab676172`.
2. La decisión humana proviene exclusivamente de
   `docs/releases/mvp-0-owner-decision.json`, formato
   `paquetenvia-mvp0-owner-decision-v1`.
3. `approved_evidence_sha` conserva el SHA de la evidencia técnica;
   `decision_record_sha` registra el HEAD que versiona la decisión. Nunca se
   sustituyen entre sí.

### Snapshot durable de la evidencia aprobada

El artifact `8834236041` fue la fuente externa original y expira el
`2026-08-16T13:38:41Z`. Durante una captura administrativa única, mientras
seguía disponible, se validaron su metadata, digest ZIP
`66f8465a79fd4f082cc715724087f507bb9b528fc57a31aa1241accfab676172`,
contenido técnico y escaneo de secretos/PII. Los cuatro JSON se copiaron
byte-for-byte a `docs/releases/evidence/rel-000-owner-001/`; no se versionaron
el ZIP, URLs de descarga, headers ni metadata cruda.

`capture-approved-evidence` es el único comando que consulta la expiración y
exige el ZIP vivo. Rechaza anclas, tamaños, hashes, JSON o contenido distintos,
outputs preexistentes, links/reparse points y limpia cualquier output parcial.
No forma parte del flujo normal de Foundation CI.

La validación normal usa exclusivamente:

```text
REL000_APPROVED_EVIDENCE_MANIFEST_PATH = docs/releases/evidence/rel-000-owner-001/approved-evidence-manifest.json
REL000_APPROVED_EVIDENCE_DIRECTORY = docs/releases/evidence/rel-000-owner-001
REL000_DECISION_RECORD_PATH = docs/releases/mvp-0-owner-decision.json
```

El validador comprueba paths canónicos, cinco Git blobs versionados, allowlist,
ausencia de links o traversal, manifest exacto, cuatro tamaños y hashes, JSON,
provenance, estados técnicos históricos y escaneo de secretos/PII. No usa la
fecha actual: la expiración original es provenance histórica, no una futura
dependencia operacional de CI.

El artifact histórico no contiene `ext001_started` y esa ausencia no se toma
como `false`. La fuente separada es
`tests/fixtures/rel-000/item-evidence.json` en el SHA aprobado, blob
`5bdf2c7845aceb84806f3cc0f0fdf3bcc6bbe9ae`, donde el booleano top-level es
explícitamente `false`. La evidencia nueva publica esta provenance como:

```text
technical_artifact_contains_ext001_started = false
ext001_state_source = VERSIONED_ITEM_EVIDENCE
ext001_state_source_sha = 3b23a26d97e31424ba023aa4ecf204142ece0445
ext001_started = false
```

El runner acepta `-DecisionRecordPath`, `-ApprovedEvidenceManifestPath` y
`-ApprovedEvidenceDirectory`, pero rechaza cualquier ruta distinta de las
ubicaciones canónicas. Una variable de entorno aislada nunca concede
aprobación. El orden es: validar el snapshot técnico histórico y la evidencia
actual, validar el decision record versionado, comprobar la fuente EXT-001,
ejecutar la suite, aplicar la transición y publicar exclusivamente los cuatro
JSON permitidos.

La validación falla ante registro ausente, JSON/schema/ID/statement/razón/fecha
o actor incorrectos, anclas diferentes, snapshot ausente o no versionado,
manifest/tamaños/hashes/contenido/provenance distintos, links o archivos extra,
issues de seguridad abiertos,
seguridad/evidencia técnica no `PASSED`, decisión duplicada, fuente EXT-001
ausente o modificada, o cualquier flag de alcance habilitado.

El estado resultante es:

```text
owner_approval_status = APPROVED
release_candidate_status = APPROVED_FOR_MVP0_INTERNAL
technical_gate_outcome = OWNER_APPROVED_INTERNAL_RELEASE
result = REL000_OWNER_APPROVED
release_scope = MVP-0_INTERNAL
synthetic_data_only = true
MVP-0/P0 = 29/29 VERIFIED
blocked_ids = []
pilot_authorized = false
production_authorized = false
ext001_started = false
```

La aprobación no inicia EXT-001. Sólo lo vuelve elegible para una autorización
posterior, separada y explícita. Tampoco autoriza piloto, producción,
deployment, clientes reales, PII, pricing, pagos, facturación, repartidores
externos, SLA, RPO productivo o PITR.
