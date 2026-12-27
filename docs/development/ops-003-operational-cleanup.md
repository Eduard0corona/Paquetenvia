# OPS-003: limpieza operativa y rechazo de operaciones offline de más de 72 h

## Alcance implementado

OPS-003 aplica tres decisiones del owner: `OPS-003-OFFLINE-72H` (una operación
offline se reintenta hasta 72 h y las llaves de idempotencia se purgan después),
`OPS-003-CLEANUP-ROLE` (rol dedicado, patrón ADR-034) y
`OPS-003-SERVER-72H-REJECTION` (el servidor también rechaza lo que tenga más de
72 h). No hay estados, eventos, SignalR ni UI nuevos.

## Ejecución privilegiada

La migración Custody `20260927000100_AddOperationalCleanupExecutor`:

- verifica la forma canónica de `platform.idempotency_keys` y
  `custody.proof_upload_sessions`, `FORCE RLS`, los índices de expiración y la
  ausencia de triggers de usuario;
- crea `paqueteria_cleanup_executor NOLOGIN BYPASSRLS` si falta y falla si ya
  existe con atributos, membresías u objetos fuera de contrato;
- concede sólo `USAGE` sobre `platform` y `custody`,
  `SELECT (owner_org_id, scope, idempotency_key, created_at, expires_at)` más
  `DELETE` (PostgreSQL no tiene `DELETE` por columna) sobre
  `platform.idempotency_keys`, y `SELECT (id, status, expires_at)` más
  `UPDATE (status, updated_at)` sobre `custody.proof_upload_sessions`;
- instala dos funciones `SECURITY DEFINER` con `search_path` fijo, `EXECUTE`
  revocado a `PUBLIC` y concedido sólo a `paqueteria_worker`, y verifica el
  catálogo resultante.

| Función | Lote | Regla |
| --- | --- | --- |
| `security.purge_expired_idempotency_keys(timestamptz, integer, boolean)` | 1–5000 | borra (o cuenta en dry-run) llaves con `expires_at < LEAST(corte, now)` y `created_at < now - 72 h`; ningún argumento mueve el piso |
| `security.expire_proof_upload_sessions(integer)` | 1–1000 | `CREATED/UPLOADED/VALIDATING/READY` con `expires_at <= now` pasan a `EXPIRED`, con `FOR UPDATE SKIP LOCKED` |

Ambas devuelven sólo un conteo `integer`: ningún identificador de tenant, llave o
sesión cruza la frontera. AI-06 no cambia (como en ADR-034, la función la instala
el lane del módulo); AI-18 recoge el rol, los grants y las aserciones 13–16.

Purga de sesiones BFF (`BFF-SESSION-TABLE-SHAPE`): la migración de Custody
`20260927000400_AddBffSessionPurge`, posterior a esta y al lane de Identity que crea
`identity.bff_sessions`, agrega al mismo rol `security.purge_bff_sessions(integer)`
(lote 1–1000; borra solo filas revocadas o con `expires_at <= now`), `USAGE` sobre
`identity`, `SELECT (session_key_hash, expires_at, revoked_at)` y `DELETE` sobre la
tabla. Esta migración no cambió; su verificación exacta sigue describiendo el estado
previo a la purga BFF. Ver `auth-001-authcenter-bff.md` §4.

## Jobs del Worker

`AddCustodyOperationalCleanup` registra dos `IScheduledJob` sobre el
`IJobScheduler` compartido (precedente LIF-001/OPS-004), un health check `ready`
(`custody_operational_cleanup`) y el medidor `Paquetenvia.Operations.Cleanup`
(`operations.cleanup.cycles`, `.rows`, `.failures`, `.cycle_duration`; dimensiones
`job`, `mode`, `outcome`, `error_class`, sin PII).

```text
OperationalCleanup:CommandTimeoutSeconds                 30   (1–300)
OperationalCleanup:IdempotencyKeys:Enabled               false
OperationalCleanup:IdempotencyKeys:DryRun                true
OperationalCleanup:IdempotencyKeys:PollIntervalSeconds   900  (1–3600)
OperationalCleanup:IdempotencyKeys:BatchSize             1000 (1–5000)
OperationalCleanup:IdempotencyKeys:MaxBatchesPerCycle    10   (1–100)
OperationalCleanup:ProofUploadSessions:Enabled           false
OperationalCleanup:ProofUploadSessions:PollIntervalSeconds 60 (1–3600)
OperationalCleanup:ProofUploadSessions:BatchSize         500  (1–1000)
OperationalCleanup:ProofUploadSessions:MaxBatchesPerCycle 10  (1–100)
OperationalCleanup:BffSessions:Enabled                   false
OperationalCleanup:BffSessions:PollIntervalSeconds       300  (1–3600)
OperationalCleanup:BffSessions:BatchSize                 500  (1–1000)
OperationalCleanup:BffSessions:MaxBatchesPerCycle        10   (1–100)
```

Habilitar cualquiera exige `ConnectionStrings:PaqueteriaWorker`. Un dry-run es una
sola llamada; un ciclo destructivo termina con un lote corto o al llegar al tope.
El job no borra objetos y el bucket no tiene política de ciclo de vida: los
objetos en cuarentena que nunca se aceptan los borra AI-08 OPS-006
(RETENTION-DELETIONS-2026-12-26, X10, parte D) 7 días después de su última
modificación, dentro de la pasada de validación de evidencias y solo con
`PrivacyRetention:Enabled`; ver `docs/development/ops-006-retention-deletions.md`.

## Huellas de solicitudes con texto escrito (X32)

Respuesta del owner X32: "Pruebas y aviso (Recommended)". Tres scopes de `platform.idempotency_keys` guardan en
`request_hash` un SHA-256 sin llave de un JSON canónico que incluye texto que escribió una persona:

| Scope | Texto incluido | Vida de la llave |
| --- | --- | --- |
| `ORD-002:TRANSITION_ORDER` (`transitionOrder`) | el motivo (`OrderTransitionCanonicalizer`) | `Orders:IdempotencyLifetimeMinutes`: 1440 por defecto (1–10080); el piloto la fija en 1440 (X34) |
| `INC-001:RESOLVE_INCIDENT` (`resolveIncident`) | el motivo de resolución | 24 h fijas |
| `INC-001:OPEN_INCIDENT` (`openIncident`) | la descripción | 24 h fijas |

La purga borra una fila cuando ya venció y además tiene más de 72 h. Con las vidas por defecto, la fila es elegible a
las 72 h de creada. Con un job sano y capacidad suficiente se borra en el primer ciclo después de eso. **Por eso 72 h
+ 15 min es el tiempo esperado, no un máximo garantizado.** Lo alargan:

- el tope de un ciclo: 10 lotes de 1,000 filas cada 900 s, compartidos por todos los scopes, de la expiración más
  antigua a la más reciente; un rezago mayor espera a los ciclos siguientes;
- el job detenido, ciclos fallidos o un bloqueo de fila que agota el tiempo del comando (30 s por lote);
- una restauración que devuelve filas ya purgadas: el ciclo siguiente las vuelve a borrar;
- el scheduler espera los 900 s después de terminar cada ciclo, así que un ciclo largo corre el siguiente;
- con `Orders:IdempotencyLifetimeMinutes` mayor de 4320 (72 h), la fila vive hasta que vence: hasta 7 días con 10080.
  El código lo sigue aceptando, pero el piloto lo fija en 1440 (abajo), así que ahí no pasa.

`OperationalCleanupReasonFingerprintPostgreSqlContractTests` lo prueba contra PostgreSQL real. Las filas las escriben
los servicios reales de ORD-002 e INC-001, con reloj fijo en el pasado y sus vidas reales. Los rezagos grandes son
copias hechas dentro de la base. Cada borrado pasa por el job, el gateway con el login del Worker y la función reales.
Las pruebas solo leen conteos agregados: nunca imprimen ni registran huellas, motivos, llaves ni identificadores.

| Caso | Resultado |
| --- | --- |
| fila vencida con más de 72 h de cada scope | se borra; la de ORD-002 es la huella canónica con el motivo |
| vencida pero con menos de 72 h, con más de 72 h pero vigente (vida de 10080 min), reciente | se conservan |
| 10,003 filas elegibles con la configuración del piloto | el primer ciclo borra 10,000 y termina `capped`; el siguiente borra 3 |
| falla inyectada después de dos lotes confirmados | esos lotes quedan borrados; nada más cambia |
| lote que falla dentro de PostgreSQL (fila bloqueada, tiempo agotado) | el lote se revierte completo; el anterior queda |
| reinicio (job, gateway y pool nuevos) | el ciclo siguiente borra exactamente lo que faltaba |
| filas purgadas que vuelven, como tras una restauración (se reinsertan; no es un PITR de Azure) | la función no guarda marca de avance; el ciclo siguiente las borra otra vez |
| scheduler real | cada ciclo escribe 4602 con `Job=operations.cleanup.idempotency-keys`; tras un ciclo fallido, el siguiente termina |

Límite conocido: un ciclo que falla después de confirmar lotes registra 0 filas en `operations.cleanup.rows` y no
escribe su línea de conteos, aunque esos lotes quedaron borrados. Puede contar de menos, nunca dos veces.

Fuera de alcance (comentarios del revisor en #410 y #411): no cambia el algoritmo de la huella; una versión con HMAC
sería un contrato versionado aparte, compatible con las llaves ya guardadas. Tampoco cambian el piso de 72 h ni la vida
de las llaves.

### Vida de las llaves de cambios de estado fija en el piloto (X34)

Respuesta del owner X34: "Fijarla en 24 horas (Recommended)" (`ORDER-KEY-LIFETIME-PILOT-2026-12-27`). El piloto fija
`Orders__IdempotencyLifetimeMinutes=1440` en `deploy/azure/pilot/apps.bicep`, en la API y en el Worker (el cierre
automático también escribe llaves de ORD-002). Es el valor por defecto del código, así que el comportamiento no cambia;
se escribe explícito para que tampoco lo cambie un `appsettings.json` distinto dentro de la imagen.

- La guarda P19 exige exactamente `1440`, escrito exactamente así, en las dos apps, y rechaza cualquier otro valor, que
  falte, otra forma del nombre (otras mayúsculas o `:`) y el ajuste en otra carga de trabajo.
- P17 lo trata como ajuste de la plataforma: `apps.settings.json` no lo puede poner, ni con el mismo valor.
- El despliegue del piloto corre `check` y `settings-check`, así que se rechaza si alguien cambia ese valor.

Con 24 horas la llave vence antes del piso de 72 h, y la huella del motivo se borra, con una purga sana, unas 72 h +
15 min después de la solicitud. Sigue siendo el tiempo esperado, no un máximo garantizado (ver la lista de arriba). El
código conserva su valor por defecto y su rango (1–10080); fuera del piloto el ajuste sigue libre. Esto no cambia el
piso de 72 h, el algoritmo de la huella, la vida de 24 h de las llaves de INC-001 ni el costo del piloto.

### Alerta `sqr-pv-pilot-idempotency-purge`: la purga no terminó bien ningún ciclo en 1 hora (X33)

Respuesta del owner X33: "Regla propia, 0.55 USD al mes (Recommended)" (`IDEMPOTENCY-PURGE-ALARM-2026-12-27`). Es la
séptima alerta de OBS-002 del piloto y llega al mismo correo. Azure la revisa cada 15 minutos sobre la última hora, y
manda un correo al dispararse y otro al resolverse. Se dispara si en esa hora no llegó ninguna línea 4602 del job
`operations.cleanup.idempotency-keys` con `success`.

Es una regla propia por dos razones. La alerta de fallas (`sqr-pv-pilot-job-failure`) puede estar ya disparada en modo
conteo por `DRY_RUN_RECORDS_DUE`. Y la de X30 (`sqr-pv-pilot-privacy-retention`) se queda disparada mientras los ciclos
terminan topados después de pasar a borrado real, y se quita o se deshabilita cuando se apaga `privacy.retention`. Una
regla stateful ya disparada no manda correo por otra causa. Ni la regla de X30 ni la forma de apagar
`privacy.retention` cambian. La guarda P21 exige esta regla, su ventana de 1 hora y su condición mientras el Worker
corre la purga, y la rechaza si la purga está apagada.

En el correo, abre la alerta y entra a *View query results*. El resultado es una fila con dos columnas: `Cycles`
cuenta las líneas 4602 de la purga que llegaron en la hora, y `Successes`, las que dicen `success`.

| `Cycles` | `Successes` | Qué pasó | Qué hacer |
| --- | --- | --- | --- |
| 0 | 0 | No llegó ninguna línea de ciclo en 1 hora. Por sí solo no prueba que la purga se detuvo: puede que sus líneas no lleguen al workspace. | Revisa que el Worker esté sano (suele llegar también `sqr-pv-pilot-readiness`) y que lleguen sus otras líneas (si no, se disparan también otras alertas, como `sqr-pv-pilot-outbox-lag`). Si el Worker está sano y la purga sigue sin ciclos, pásale la hora del último ciclo a quien mantiene el sistema. |
| mayor que 0 | 0 | Todos los ciclos fallaron. | Con la consulta de abajo, mira el `ErrorClass` de la línea del job. Un bloqueo de fila agota los 30 s del lote; un fallo de permisos o de la función se repite. Si se repite, pásale el `ErrorClass` a quien mantiene el sistema. |

La consulta, más recientes primero. Muestra las líneas 4602 de la purga y la línea del propio job, que solo se
escribe cuando borró filas, terminó topada o falló. Las dos líneas de un mismo ciclo comparten `TraceId`.

```kusto
ContainerAppConsoleLogs_CL
| where TimeGenerated > ago(24h)
| where ContainerAppName_s == "ca-pv-pilot-worker"
| where Log_s has "operations.cleanup.idempotency-keys" or Log_s has "idempotency_keys"
| extend e = parse_json(Log_s)
| extend EventId = toint(e.EventId), Job = tostring(e.State.Job), Outcome = tostring(e.State.Outcome),
    Rows = tolong(e.State.Rows), ErrorClass = tostring(e.State.ErrorClass), TraceId = tostring(e.State.TraceId)
| project TimeGenerated, EventId, Job, Outcome, Rows, ErrorClass, TraceId
| order by TimeGenerated desc
```

Lo que la alerta no dice:

- **Que se resuelva no prueba que no quede rezago.** Un ciclo `success` puede terminar topado (`capped` en la línea del
  job) y dejar el resto para el siguiente. Hay rezago mientras los ciclos sigan topados. No queda nada elegible cuando
  un ciclo termina `drained` o cuando su línea 4602 dice `success` y no hay línea del job con el mismo `TraceId` (no
  encontró nada que borrar).
- **Un ciclo fallido pudo borrar.** Los lotes que confirmó antes de fallar quedan borrados, aunque el ciclo reporta 0
  filas. Los conteos se quedan cortos, nunca se cuentan dos veces.
- **No es un aviso de plazo.** Avisa que la purga no termina bien, no cuánto tiempo lleva una fila elegible.
- La consulta de la alerta solo se revisó fuera de Azure (sintaxis y tipos). Falta un ensayo en el piloto de la
  consulta, el correo y esta guía.

## Rechazo en el servidor

AI-05 `x-offline-operation-age`: `transitionOrder` y `createProofUploadSession`
aceptan `client_occurred_at` opcional y `finalizeProof` usa `captured_at`. El
endpoint compara con el reloj del servidor antes de llamar al servicio:

| Marca del cliente | Resultado |
| --- | --- |
| hasta 72 h exactas en el pasado | continúa |
| más de 72 h en el pasado | 409 `OFFLINE_OPERATION_EXPIRED` |
| más adelante que ahora + tolerancia | 409 inválido (`INVALID_REQUEST` en POD, sin código en transiciones) |
| `client_occurred_at` ausente | operación online, continúa |
| `captured_at` ausente | 409 `INVALID_REQUEST`, como antes |

La tolerancia es `OfflineOperations:ClockToleranceSeconds` (0–300, por defecto
300); las 72 h son fijas. La marca no forma parte del hash idempotente, así que un
replay con más de 72 h se rechaza aunque su llave siga existiendo.

## PWA del conductor

Desde el PR de seguimiento (OPS-003-PWA-CLIENT-OCCURRED-AT) la PWA envía el
instante de captura como `client_occurred_at` en `transitionOrder` y
`createProofUploadSession`, y como `captured_at` en `finalizeProof`, en todos
los intentos. La regla vive en un único módulo,
`apps/web/src/driver/offline/offline-operation-age.ts` (constante de 72 h y
código `OFFLINE_OPERATION_EXPIRED`, verificados contra AI-05):

| Situación | PWA |
| --- | --- |
| REST confirma que la acción ya se aplicó | se elimina como sincronizada, aunque tenga más de 72 h |
| captura con más de 72 h según el reloj del dispositivo | se elimina sin enviarse y se avisa |
| acción en atención o bloqueada que supera las 72 h | se elimina y se avisa, porque ya no puede reintentarse |
| 409 `OFFLINE_OPERATION_EXPIRED` en cualquiera de los tres pasos | se elimina con su foto, nunca se reintenta y se avisa |
| operaciones posteriores de la misma orden | las vencidas se eliminan igual; la primera restante queda en atención y el resto bloqueadas |
| 409 de transición sin código o 409 `INVALID_REQUEST` de POD (p. ej. reloj adelantado) | sin cambios: atención como cualquier otro conflicto |

El aviso dice, en español, que la acción venció tras 72 horas sin conexión y
que debe registrarse de nuevo o reportarse a despacho.

La PWA no abre incidentes. La unificación de `openIncident` con
`OFFLINE_OPERATION_EXPIRED` está implementada en el backend (ver la sección
siguiente).

## `openIncident`: misma regla, límites configurables

OPS-003-INCIDENT-72H-UNIFICATION queda implementada por
OPS-003-INCIDENT-72H-UNIFICATION-CONFIGURABLE-2026-09-27 (respuesta literal del
owner: "Unificar pero configurable"). `openIncident` juzga `occurred_at` con la
misma comparación que las otras tres operaciones
(`OfflineOperationAgePolicy.WithConfiguredLimits`, a través de
`IncidentOccurrenceAgePolicy`), en el endpoint, antes del servicio de
incidentes y de su replay idempotente, pero con sus propios límites:

| Ajuste | Por defecto | Rango |
| --- | --- | --- |
| `Incidents:MaximumOccurrenceAgeHours` | 72 | 1–72 (sólo hacia abajo) |
| `Incidents:MaximumOccurrenceSkewMinutes` | 5 | 0–60 |

| `occurred_at` | Resultado |
| --- | --- |
| hasta la edad máxima configurada exacta | continúa al servicio |
| un tick más antiguo | 409 `OFFLINE_OPERATION_EXPIRED`, sin reserva, incidente, evidencia ni auditoría |
| más adelante que ahora + tolerancia configurada | 409 `INVALID_REQUEST`, como antes |
| ausente (es obligatorio) o el instante por defecto | 409 `INVALID_REQUEST`, como antes |

Como en las demás operaciones, un replay vencido se rechaza aunque su
`Idempotency-Key` siga guardada. `transitionOrder`, `createProofUploadSession` y
`finalizeProof` conservan su política fija (72 h, tolerancia 0–300 s).

La edad máxima tiene tope en 72 h (OPS-003-INCIDENT-AGE-CAP-72H-2026-09-27,
respuesta literal del owner: "Tope en 72 h (Recomendado)"): sólo puede
reducirse, y un valor mayor impide el arranque (`ValidateOnStart`). Como el job
de limpieza nunca purga una llave de idempotencia con menos de 72 h, un replay
de incidente cuya llave pudo purgarse siempre se rechaza con
`OFFLINE_OPERATION_EXPIRED` y nunca abre un segundo incidente.

## Rollback

`Down` falla cerrado con `OPS003_SCHEMA_DOWNGRADE_NOT_SUPPORTED`: las llaves
purgadas y las sesiones expiradas son hechos del ciclo de vida. Rollback
operativo: `OperationalCleanup:*:Enabled=false` y, si la base debe dejar de
limpiar, `AddOperationalCleanupExecutor.OperationalRollbackSql` (revoca `EXECUTE`
al Worker) con la credencial de despliegue.
