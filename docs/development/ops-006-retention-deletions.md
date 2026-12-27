# OPS-006: borrados automáticos por plazo de retención

Decisión: `RETENTION-DELETIONS-2026-12-26` (aviso de privacidad aprobado, §7). ADR:
[`docs/adr/ADR-OPS-006-RETENTION-DELETIONS.md`](../adr/ADR-OPS-006-RETENTION-DELETIONS.md). Ítem de backlog: OPS-006
(AI-08). Contrato de runtime: AI-24 `privacy_retention`.

Esta nota crece con cada PR del ítem. Hoy cubre el descubrimiento, el job del Worker y cinco pasos: las
descripciones de incidencias (parte B), las direcciones y contactos y la huella de la cotización (parte C), las fotos
de las evidencias, con el borrado de la cuarentena a los 7 días (parte D), y los motivos de cambio de estado de las
órdenes (parte H, ORDER-TRANSITION-REASON-ERASABLE-2026-12-26), además del encendido en el piloto en modo conteo
(parte E). El cambio a borrado real llega en un PR posterior, después de que el owner revise los conteos.

## Qué hace

Un job del Worker (`privacy.retention`) recorre las organizaciones y, en cada una, ejecuta los pasos de borrado
registrados en orden fijo. Cada paso cuenta lo que ya cumplió su plazo (`due`) y lo que lo cumplirá en los próximos 14
días (`upcoming_14d`) y, si el job no está en modo conteo, borra lo que cumplió su plazo.

| Paso | Regla | Plazo | Qué borra |
| --- | --- | --- | --- |
| `incidents_descriptions` (orden 10) | `INCIDENT_CLOSED` | 90 días desde `resolved_at` | `description_ciphertext` y `pii_key_version` de las incidencias `RESOLVED`/`REJECTED` y, desde INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26 (X22), `resolution_reason_ciphertext` y `resolution_reason_pii_key_version` |
| `locations_contacts` (orden 20) | `SHIPMENT_ENDED`, `NO_ACTIVITY`, `UNUSED_QUOTE`, `UNREFERENCED_LOCATION` | 90 días desde el reloj de contacto de cada orden, el `created_at` de una cotización sin orden o el de una ubicación sin referencias | dirección, nombre, teléfono, correo, copias del aviso y versiones de llave de la ubicación |
| `pricing_quote_fingerprints` (orden 30) | la del registro de la cotización | cuando sus dos ubicaciones ya están borradas | `pricing.quotes.input_hash` (32 bytes en cero) |
| `custody_proof_objects` (orden 40) | `SHIPMENT_ENDED`, `NO_ACTIVITY` | 330 días desde el reloj de fotos de la orden | los objetos guardados de sus evidencias y cualquier otro objeto bajo los dos prefijos de la orden; la fila de la evidencia queda |
| `orders_transition_reasons` (orden 50) | `SHIPMENT_ENDED`, `NO_ACTIVITY` | 90 días desde el reloj de contacto de la orden | las filas de `orders.order_transition_reasons` de la orden: cada una guarda un motivo cifrado con su llave de datos, así que borrarla descarta los dos |

Fuera de los pasos, la pasada de validación de evidencias (POD-001) borra la cuarentena a los 7 días (X10); ver
«Fotos» más abajo.

Fuera de este job, la huella de idempotencia: `transitionOrder`, `resolveIncident` y `openIncident` guardan en
`platform.idempotency_keys.request_hash` un SHA-256 sin llave que incluye el motivo o la descripción. Esta huella no la
borra `privacy.retention`: la borra la purga de OPS-003 cuando la llave ya venció y tiene más de 72 h. El código acepta
para las llaves de cambios de estado una vida de hasta 7 días (`Orders:IdempotencyLifetimeMinutes`, 1–10080), pero el
piloto la fija en 24 h en la API y el Worker (X34, `ORDER-KEY-LIFETIME-PILOT-2026-12-27`; guardas P17 y P19), y las de
incidencias viven 24 h fijas. Así, en el piloto y con un job sano y con capacidad, la huella se borra unas 72 h + 15 min
después de la solicitud. Es el tiempo esperado, no un máximo garantizado. Si ningún ciclo de la purga termina bien en
1 hora, avisa su propia alerta, `sqr-pv-pilot-idempotency-purge` (X33); la de `privacy.retention` no cambia. Las
pruebas de X32, lo que alarga ese tiempo y qué hacer con la alerta están en
[`ops-003-operational-cleanup.md`](ops-003-operational-cleanup.md#huellas-de-solicitudes-con-texto-escrito-x32).

Reloj de contacto de una orden (X5, "Cuando ya no cambia"): el mayor de `updated_at`, `finalized_at` y las fechas de
creación y resolución de sus incidencias. Una orden terminó (`SHIPMENT_ENDED`) si está en `CLAIM_RESOLVED`, `RETURNED`,
`CANCELLED`, o `CLOSED` con `finalized_at`; si no, cuenta como `NO_ACTIVITY` (X6: las órdenes atoradas también se borran
a los 90 días). El SQL compartido está en `PrivacyRetentionClockSql`.

Retenciones (X4): una orden en `CLAIM_OPEN`, o con alguna incidencia `OPEN` o `INVESTIGATING`, detiene el borrado de las
descripciones de sus incidencias, de sus ubicaciones, de sus fotos y de sus motivos de cambio de estado. La retención
solo retrasa: cuando termina, el siguiente ciclo borra lo que ya cumplió su plazo, sin sumar días. Resolver la
reclamación o la incidencia cambia la orden, así que el reloj de contacto avanza con ella.

## Flujo

1. `security.list_retention_organizations(uuid, integer)` (como `paqueteria_worker`, sin contexto tenant) devuelve los
   ids de todas las organizaciones, en orden y después del cursor, en páginas de 1 a 1000. Es el único paso
   cross-tenant y no devuelve otra cosa. El ciclo rechaza una página fuera de contrato (más ids que el límite, un id
   vacío o un orden que no sea estrictamente ascendente).
2. Un solo reloj por ciclo (`AsOf`, UTC). Los cortes se calculan en C#; el SQL nunca usa `now()`.
3. Por organización y paso, cada lote es una transacción tenant del Worker (`WorkerTenantTransactionContext`: `BEGIN`,
   `set_config(..., true)`, la organización como `uuid[]`, `SET LOCAL ROLE paqueteria_worker`) bajo FORCE RLS.
4. Paso `incidents_descriptions`, por lote de órdenes (`BatchSize`, hasta `MaxBatchesPerOrganization`):
   - elige las órdenes de la organización con alguna incidencia vencida;
   - toma `FOR SHARE` sobre esas órdenes en su propia sentencia (abrir una incidencia también la toma);
   - pone en `NULL` la descripción, el motivo de resolución y sus dos versiones de llave en una sola sentencia,
     revisando de nuevo el plazo y las retenciones; el `RETURNING old` de PostgreSQL 18 dice, por incidencia, si aún
     tenía descripción y si tenía motivo, sin leer ningún valor;
   - escribe una fila de auditoría por orden en la misma transacción: acción
     `privacy.retention.incident_descriptions_erased`, entidad `order`, sin actor, con `decision`, `decision_date`,
     `rule`, `term_days`, `clock_at` (la `resolved_at` más reciente del lote), `erased` e `incident_count`. `erased`
     lleva `INCIDENT_DESCRIPTION` si alguna incidencia borrada de la orden aún tenía descripción (un reporte del
     repartidor puede no tenerla) e `INCIDENT_RESOLUTION_REASON` si alguna tenía motivo (una incidencia cerrada antes de
     X22 no lo tiene). Sin datos personales.
5. Paso `locations_contacts`, por lote de ubicaciones de la organización (`BatchSize`):
   - una ubicación sin borrar vence cuando todos los registros que la usan (sus órdenes, contando las ubicaciones de la
     cotización de cada orden, y las cotizaciones que nunca fueron orden) vencieron y ninguno está retenido, o cuando
     nada la usa y tiene 90 días o más (las que guarda `createLocation`, con id aleatorio desde X17). Su regla es
     `SHIPMENT_ENDED` si todas sus órdenes terminaron, `NO_ACTIVITY` si alguna no, `UNUSED_QUOTE` si solo la usan
     cotizaciones sin orden y `UNREFERENCED_LOCATION` si nada la usa; su reloj es el mayor de esos registros;
   - toma `FOR SHARE` sobre las cotizaciones y luego sobre las órdenes que usan las ubicaciones del lote, cada una en su
     propia sentencia (`createOrder` toma su cotización `FOR UPDATE` y una transición ORD-002 su orden), y después
     `FOR UPDATE` sobre las ubicaciones en orden de id;
   - pone en `NULL` los ocho valores de contacto y llaves, deja `address_summary` en «Dirección borrada» (X15), mueve
     `point` a `ST_PointOnSurface` de la zona o, si no hay, del área de servicio (X7) y escribe `pii_erased_at`; ciudad,
     área y zona no cambian. Revisa de nuevo el plazo, las retenciones y que la fila siga sin borrar;
   - escribe una fila de auditoría por orden, cotización o ubicación sin referencias que perdió una ubicación, en la
     misma transacción: acción `privacy.retention.contact_erased`, entidad `order`, `quote` o `location`, con la regla y
     el reloj de ese registro, `erased` (`ORIGIN_CONTACT`, `DESTINATION_CONTACT` o `LOCATION_CONTACT`) y
     `location_count`;
   - una ubicación vencida sin zona ni área no se borra: cuenta como `skipped` y el ciclo termina como fallo
     (`PRIVACY_RETENTION_RECORDS_SKIPPED: n`), también en modo conteo.
6. Paso `pricing_quote_fingerprints`, por lote de cotizaciones: una cotización con su origen y su destino ya borrados
   pierde `input_hash` (X13). Bloquea las cotizaciones `FOR UPDATE` y sus órdenes `FOR SHARE`, cuenta bajo la regla de su
   orden (o `UNUSED_QUOTE`) y no escribe auditoría propia: la fila `contact_erased` de esa orden o cotización ya la cubre.
   Corre después de `locations_contacts`, así que en el mismo ciclo.
7. Paso `orders_transition_reasons` (parte H), por lote de órdenes (`BatchSize`, hasta `MaxBatchesPerOrganization`), en
   una transacción tenant del Worker sobre el contexto de Orders:
   - elige las órdenes de la organización con alguna fila en `orders.order_transition_reasons` cuyo reloj de contacto
     tiene 90 días o más y que no están retenidas, con el SQL compartido del reloj y de las retenciones; su regla es
     `SHIPMENT_ENDED` si la orden terminó y `NO_ACTIVITY` si no;
   - toma `FOR SHARE` sobre esas órdenes en su propia sentencia;
   - borra sus filas en una sola sentencia `DELETE` que vuelve a leer el reloj y las retenciones y devuelve la orden de
     cada fila borrada; no hay candado consultivo porque no hay almacén externo;
   - escribe una fila de auditoría por orden en la misma transacción: acción
     `privacy.retention.transition_reasons_erased`, entidad `order`, sin actor, con la regla y el reloj de la orden,
     `erased: ["TRANSITION_REASON"]` y `reason_count` (las filas borradas). Sin datos personales;
   - el Worker solo lee `order_event_id`, `order_id` y `owner_org_id` (su permiso de columna) y borra; nunca nombra la
     columna cifrada. Los conteos son filas: `due`, `upcoming_14d` y `erased`.

   Concurrencia, con READ COMMITTED (cada sentencia toma su propia foto, así que el `DELETE` ve todo lo confirmado antes
   de empezar):
   - Un cambio de estado de ORD-002 toma la orden `FOR UPDATE`. Si llega primero, la sentencia del candado lo espera y
     el `DELETE` ve el `updated_at` nuevo: el reloj avanzó y la orden ya no vence. Si llega después, espera a que el
     lote confirme, y la fila que escribe es nueva y no vence.
   - **Una incidencia confirmada antes de que empiece el `DELETE` detiene el borrado de su orden**: la sentencia la ve
     como retención si está `OPEN` o `INVESTIGATING` (y, en cualquier estado, su `created_at` mueve el reloj).
   - **Una incidencia que todavía se está abriendo cuando empieza el `DELETE` no lo detiene**: abrir una incidencia toma
     la orden `FOR SHARE`, que no choca con el candado del paso, y el `DELETE` no ve una incidencia sin confirmar. Es la
     carrera aceptada de los otros pasos («como si el borrado hubiera confirmado un momento antes»): las filas borradas
     ya habían cumplido su plazo y la incidencia nueva retiene la orden desde el lote siguiente.
   - Un segundo Worker espera las mismas filas y, cuando el primero confirma, ya no las encuentra: cada fila se borra y
     se audita una vez. Si dos `DELETE` llegaran a bloquearse en orden distinto, PostgreSQL aborta uno por
     interbloqueo y la estrategia de reintento del contexto repite toda la transacción, que ya no encuentra nada.

   Composición: `AddOrdersPrivacyRetention` reutiliza la composición de Orders del Worker (`AddOrdersAutoClose`: el
   contexto de Orders sobre el pool `paqueteria_worker` y sus transacciones tenant), así que el Worker conserva un solo
   registro del contexto de Orders; sin ella, la composición se rechaza. No registra ningún protector: el paso nunca
   lee un motivo.
8. Un paso que falla en una organización se cuenta (solo el tipo de excepción) y el ciclo sigue con las demás.

Volver a ejecutarlo no cambia nada: el `WHERE` ya no encuentra filas y no se escribe auditoría.

### Fotos (parte D)

Reloj de fotos (X12, "Desde la entrega"; AI-24 `photo_clock`): para una orden terminada, `claim_window_ends_at` si está
en `CLAIM_RESOLVED` y `GREATEST(updated_at, finalized_at)` si no, así que una reclamación o una incidencia solo
retienen y no alargan el plazo; para una orden que no terminó, su última actividad (el reloj de contacto). Una orden
`CLAIM_RESOLVED` sin `claim_window_ends_at` usa `GREATEST(updated_at, finalized_at)`. Plazo: 330 días (X8), porque Blob
guarda una copia recuperable 30 días más; `photo_term_guard` exige `330 + 30 + 5 <= 365`, y una prueba de arquitectura
lee los 30 días de `deploy/azure/pilot/platform.bicep`, así que cambiar ese archivo la rompe.

Paso `custody_proof_objects`, por lote de órdenes (`PhotoBatchSize`, hasta `MaxBatchesPerOrganization`, cursor por id):

1. Cuenta las evidencias no registradas de las órdenes no retenidas del dueño visitado. En modo conteo, o sin nada
   vencido, termina ahí, sin llamar al almacén.
2. Con el almacén de evidencias apagado, las evidencias vencidas cuentan como `skipped` y no se escribe nada.
3. Por orden, en su propio scope y su transacción tenant del Worker: candado consultivo por orden, la orden `FOR SHARE`,
   el predicado completo otra vez, las evidencias aún no registradas. Si una llave no es la que POD-001 deriva
   (`proofs/{dueño}/{orden}/{sesión}`), la orden entera cuenta como `skipped` (KEY_MISMATCH), no se borra nada y el
   ciclo termina como fallo.
4. **Primero borra, después registra.** Borra cada llave de las evidencias y cada objeto que lista bajo
   `proofs/{dueño}/{orden}/` y `quarantine/{dueño}/{orden}/` (un objeto ya ausente cuenta como borrado). Después
   inserta una fila por evidencia en `custody.proof_object_erasures` (`ON CONFLICT DO NOTHING`) y una fila de
   auditoría por orden: acción `privacy.retention.photos_erased`, entidad `order`, sin actor, con `rule`,
   `term_days: "330"`, `clock_at`, `erased` (los tipos de evidencia, ordenados) y `proof_count`. Nunca una llave.
5. Commit. La fila de la evidencia no cambia (append-only); la descarga interna trata una evidencia registrada como
   inexistente (404) y la lista sigue mostrando sus metadatos.

Por qué en ese orden: Blob está fuera de la transacción. Si registrara primero y el borrado fallara, quedaría una marca
sobre una foto que sigue guardada y que nadie vuelve a intentar. Borrando primero, un registro nunca nombra un objeto
que pueda seguir existiendo:

- si falla un borrado a la mitad, el escritor de auditoría o el commit, la transacción deshace los registros; el
  siguiente ciclo encuentra las mismas evidencias sin registrar, sus objetos ya ausentes (`AlreadyAbsent`) y las
  registra entonces;
- si la estrategia de reintento repite la transacción, repite los mismos borrados e inserciones, que son idempotentes;
- un segundo Worker sobre la misma orden espera el candado y encuentra los registros ya escritos;
- si el almacén no se puede listar, no se borra ni registra nada y el ciclo cuenta el fallo.

Blob: el adaptador borra con `DeleteSnapshotsOption.IncludeSnapshots` y solo lee como «ya ausente» un 404
`BlobNotFound`; un contenedor inexistente o cualquier otro error falla, para no registrar como borrada una foto que
sigue en el contenedor real.

Cuarentena (X10, "A los 7 días"): con `PrivacyRetention:Enabled`, la pasada de validación revisa cada objeto listado en
`quarantine/` antes de leer sus metadatos. Si su última modificación tiene 7 días o más (ninguna sesión de carga dura más
de un día), cuenta `due` y, fuera del modo conteo, lo borra (`deleted`). Un objeto sin fecha de modificación nunca se
borra (`age_unknown`). Un borrado que falla cuenta `failed`, escribe un log sin la llave y hace fallar la pasada después
de procesar los demás; la siguiente lo reintenta. En modo conteo la pasada sigue igual que antes. Con el escáner apagado
la pasada solo barre la cuarentena. Solo telemetría: sin auditoría, sin llave, orden ni organización.

Carrera aceptada: una incidencia abierta mientras un lote está en curso no lo detiene, porque ambas transacciones toman
`FOR SHARE` sobre la orden. El lote solo borra descripciones, ubicaciones o motivos que ya cumplieron 90 días; la
incidencia nueva detiene los lotes siguientes. La frontera exacta, para los tres pasos: lo que se confirmó antes de que
empiece la sentencia que borra la detiene; lo que aún no se confirmó, no.

Lecturas de una ubicación borrada: las paradas del repartidor la listan con el texto fijo y sin detalles (nunca se
manda al lector de PII); el panel de avisos y la llamada enmascarada la tratan como sin contacto; la lista y la
reproducción de `createLocation` devuelven el texto fijo y el punto de la zona; reanudar una reserva de cotización que
apunte a una ubicación borrada falla cerrada (503), aunque con X16 no ocurre: las reservas vencen mucho antes de 90
días.

## Configuración

| Setting | Default | Rango |
| --- | --- | --- |
| `PrivacyRetention:Enabled` | `false` | — |
| `PrivacyRetention:DryRun` | `true` | — |
| `PrivacyRetention:PollIntervalSeconds` | `3600` | 60–3600 |
| `PrivacyRetention:OrganizationPageSize` | `100` | 1–1000 |
| `PrivacyRetention:BatchSize` | `200` | 1–1000 |
| `PrivacyRetention:PhotoBatchSize` | `20` | 1–100 |
| `PrivacyRetention:MaxBatchesPerOrganization` | `10` | 1–100 |

Con `Enabled=true` el Worker exige `ConnectionStrings:PaqueteriaWorker`. No hay interruptores por paso. Primero en modo
conteo (X9): con `DryRun=true` ningún paso escribe, y un ciclo que cuenta registros vencidos termina como fallo
(`DRY_RUN_RECORDS_DUE: n`) para que la alerta de jobs del Worker lo muestre.

Piloto (parte E): `deploy/azure/pilot/apps.bicep` le da al Worker `PrivacyRetention__Enabled=true` y
`PrivacyRetention__DryRun=true`, y ningún otro ajuste de la sección. En `tools/azr-001/env001_pilot_guards.py`:

- el prefijo `PrivacyRetention__` es de plataforma, así que `apps.settings.json` no puede ponerlo (P17);
- P19 exige los dos valores en el Worker y rechaza cualquier otro ajuste `PrivacyRetention__`, o esos dos en otra carga;
- P12 comprueba `330 + días de borrado temporal + 5 <= 365` con los días compilados de `platform.bicep`.

Una prueba comprueba que ningún otro archivo de `deploy/`, `.github/` o `appsettings` nombra la sección, y otra que los
plazos del guard son los del código y los de AI-24. Runbook del owner y del operador, en español:
`docs/operations/env-001-pilot/borrados-automaticos-modo-conteo.md`. Cambiar a borrado real, o apagar el job, cambia
`apps.bicep` y P19 en el mismo PR.

## Observabilidad

- Meter `Paquetenvia.Privacy.Retention`: `privacy.retention.cycles` (`outcome`: `drained`, `capped`, `failed`) y
  `privacy.retention.records` (`step`, `rule` en minúsculas, `outcome`: `due`, `upcoming_14d`, `erased`, `skipped`,
  `failed`). Solo se emiten conteos mayores que cero.
- Logs de consola del Worker (parte E), lo único que se lee en el piloto mientras la exportación de OBS-003 está
  apagada. Nunca llevan identificadores ni datos personales:
  - una línea por ciclo con los totales (`Outcome`, `DryRun`, `Due`, `Upcoming`, `Erased`, `Skipped`, `Failed`,
    `Visited`), solo si alguno es mayor que cero;
  - una línea por paso y regla con algún conteo (`Step`, `Rule` en minúsculas y los mismos conteos);
  - en un ciclo fallido, una línea con el motivo que lanza el job (`Reason`: `PRIVACY_RETENTION_STEPS_FAILED: n (tipos)`,
    `PRIVACY_RETENTION_RECORDS_SKIPPED: n` o `DRY_RUN_RECORDS_DUE: n`);
  - si el ciclo no pudo correr, una línea con la clase del error (`ErrorClass`).
- Health check `privacy_retention` (tag `ready`): `Healthy` si está apagado, sin tocar la base; encendido, comprueba que
  el Worker puede ejecutar la función de descubrimiento.
- Cuarentena: `privacy.retention.quarantine` en el mismo meter, solo con `outcome` (`due`, `deleted`, `age_unknown`,
  `failed`).

## Base de datos

Migración del lane Organizations `20261226000100_AddPrivacyRetentionDiscovery`:

- crea `paqueteria_retention_executor NOLOGIN BYPASSRLS` si falta y falla si existe con atributos, membresías u objetos
  fuera de contrato;
- concede solo `USAGE` en `organizations` y `SELECT (id)` sobre `organizations.organizations`;
- instala la función `STABLE SECURITY DEFINER` con `search_path=pg_catalog, organizations, pg_temp`, `EXECUTE` solo
  para `paqueteria_worker`, y verifica el catálogo resultante.

`Down` elimina solo la función; el rol y su grant quedan inertes. AI-18 declara el rol, sus grants y las aserciones
42-44; `DatabaseBaselineAssertions`, `validate_contracts.py` y el mapa E-002 (`_PLUS_PRIVRETENTION`) exigen la misma
frontera. El paso de incidencias no cambia el esquema: ambas columnas ya admiten `NULL`.

Migración del lane Locations `20261226000200_AddLocationPiiErasure` (el bloque de AI-06, byte por byte):

- `address_ciphertext` y `pii_key_version` dejan de ser `NOT NULL`; se añaden `pii_erased_at timestamptz`, el check
  `locations_pii_erased_check` (sin borrar: dirección y versión de llave presentes; borrada: ningún valor de contacto
  ni versión de llave) y el índice parcial `locations_owner_unerased_idx (owner_org_id, created_at) WHERE pii_erased_at
  IS NULL`;
- en una base nueva adopta la forma de AI-06; en una anterior la crea sin reescribir filas; si encuentra la forma a
  medias o distinta, falla sin escribir nada;
- `Down` se niega mientras haya una ubicación borrada (`OPS006_LOCATION_ERASURE_DOWNGRADE_BLOCKED_DATA_PRESENT`): una
  dirección borrada no puede volver a ser obligatoria.

`DatabaseBaselineAssertions` exige la forma exacta cuando el lane registró el paso (o en una base sin historial) y acepta
la anterior mientras no lo haya registrado. Ningún rol ni permiso cambia: el Worker ya tiene `UPDATE` en
`locations.locations` y `pricing.quotes`, siempre bajo FORCE RLS. El pool del Worker gana el plugin NetTopologySuite para
el `LocationsDbContext`.

Azure: el puente E-002 del lane Organizations comprueba `SET` y concede `CREATE` temporal en `security` a los dos
ejecutores del lane (registro y retención) solo mientras el lane está pendiente. En una base del piloto anterior a este
cambio, un administrador crea antes `paqueteria_retention_executor NOLOGIN BYPASSRLS` con `SET` para el rol de
despliegue; sin eso el lane se detiene con `E002_EFFECTIVE_ROLE_CAPABILITY_MISSING roles=paqueteria_retention_executor`
sin escribir nada.

Migración del lane Custody `20261226000300_AddProofObjectErasures` (bloques comentados de AI-06 y AI-18, byte por
byte; aserción 45):

- crea `custody.proof_object_erasures` (`proof_id` PK y FK a la evidencia, orden, dueño, operador, `rule` con check
  `SHIPMENT_ENDED`/`NO_ACTIVITY`, `erased_at`) con ENABLE y FORCE RLS y una política: el dueño o el operador leen, solo
  el contexto del dueño escribe;
- el trigger `proof_object_erasures_match_proof` (función `custody.check_proof_object_erasure()`, SECURITY INVOKER, sin
  `EXECUTE` para nadie más) rechaza un registro que no coincide con una evidencia visible, y
  `proof_object_erasures_append_only` rechaza `UPDATE` y `DELETE`;
- reemplaza los privilegios por defecto: `SELECT, INSERT` para `paqueteria_worker` y `SELECT` para `paqueteria_app`;
- se niega si la tabla o la función ya existen (nunca las altera) y verifica el catálogo resultante;
- `Down` se niega mientras haya un registro (`OPS006_PROOF_ERASURE_DOWNGRADE_BLOCKED_DATA_PRESENT`); si no hay, borra
  solo la tabla y la función.

La tabla solo existe en el lane (como el consentimiento de NTF-004), así que las pruebas de integración con PostgreSQL
aplican el lane Custody antes de arrancar la API.

El paso de motivos (parte H) no cambia el esquema: usa la tabla `orders.order_transition_reasons` del paso del lane
Orders `20261226000500_AddOrderTransitionReasons` (parte G, aserción 46), con los permisos que AI-18 ya le da al
Worker (`SELECT` de las tres columnas de identificadores y `DELETE`, sin `UPDATE`). Un cambio de estado escrito antes de
ese paso no tiene fila. `PostgreSqlSecurityWebApplicationFactory` sigue aplicando solo ese paso del lane Orders, no el
lane entero: los pasos anteriores de Orders reescriben `security.get_public_tracking_projection`, que termina el lane
PlatformEvolution, y aplicarlos ahí rompía la prueba de tracking público. La parte H no la cambia: el paso del Worker
se prueba con `Paqueteria.ContractTests`, cuya base ya trae el esquema completo.

## Rollback

1. `PrivacyRetention:Enabled=false` (o `DryRun=true`) y reiniciar el Worker.
2. Si la base debe dejar de exponer el descubrimiento, con la credencial de despliegue:
   `REVOKE EXECUTE ON FUNCTION security.list_retention_organizations(uuid,integer) FROM paqueteria_worker;`
3. Lo borrado no se recupera; las filas de auditoría son append-only. Por eso el `Down` del paso del lane Locations se
   niega cuando ya hay ubicaciones borradas, y el del lane Custody cuando ya hay evidencias registradas: se apaga el
   job, no se revierte la migración. Una foto borrada sigue recuperable 30 días en el borrado suave de Blob; la fila
   de `custody.proof_object_erasures` la seguiría ocultando de la descarga.
4. Desde X23 el rollback de la API y del Worker es solo hacia adelante (ADR-OPS-006 y runbook del piloto §6.3): un
   Worker anterior no borraría las filas de `orders.order_transition_reasons`. Para detener el paso de motivos se apaga
   el job (punto 1); el `Down` del paso del lane Orders solo procede si no queda ninguna fila.

## Pruebas

- `Paqueteria.UnitTests`: `PrivacyRetentionTests` (plazos, paginación y orden de PostgreSQL, pasos en orden, fallos
  por paso, validación de resultados y del modo conteo, opciones, composición del Worker, resultados del job y
  métricas, carga de auditoría que pasa intacta por el redactor, SQL compartido del reloj y SQL de los tres pasos).
- `Paqueteria.ContractTests`: `PrivacyRetentionPostgreSqlContractTests` (catálogo y ACL de la función, solo el Worker
  la ejecuta, orden y cursor, límites; down/up del lane en una base aislada; health check; paso de incidencias con
  89/90/91 días, conteo sin escrituras, una auditoría por orden, idempotencia, retenciones y su fin, aislamiento de
  tenant y de operador, lotes con tope, rollback si falla la auditoría y el ciclo en modo conteo) y las pruebas de
  despliegue E-002 del lane Organizations (`DatabaseBaselineDeploymentContractTests`).
- `Paqueteria.ContractTests`, parte C: `PrivacyRetentionLocationsPostgreSqlContractTests` (89/90/91 días para órdenes,
  cotizaciones sin orden y ubicaciones sin referencias; punto en la zona o en el área; auditoría por orden, cotización y
  ubicación; retenciones, ubicación compartida y fin de la retención; aislamiento de tenant y de operador; omitidas sin
  zona ni área; lotes con tope y dos corridas concurrentes; rollback si falla la auditoría; huella de la cotización);
  `LocationPiiErasureMigrationPostgreSqlContractTests` (up/down/up, deriva, check, rollback bloqueado con una ubicación
  borrada) y las lecturas de una ubicación borrada (paradas, panel de avisos, llamada enmascarada, reanudar una
  cotización).
- `Paqueteria.ArchitectureTests`: `LocationPiiErasureArchitectureTests` (AI-06 byte por byte, aserciones de base, AI-04,
  coordinador de migraciones y que solo el paso escribe `UPDATE locations.locations`).
- Parte D: `ProofObjectRetentionTests` (llaves de una orden, listado y borrado del adaptador Blob, 404 `BlobNotFound`
  frente a contenedor inexistente, cuarentena a 6/7/8 días, sin fecha, modo conteo, escáner apagado, borrado que falla,
  SQL del paso y composición); `PrivacyRetentionPhotosPostgreSqlContractTests` (329/330/331 días, conteo sin llamadas,
  auditoría exacta, restos de la orden borrados y otra orden intacta, idempotencia, reloj de `CLAIM_RESOLVED` y de
  `NO_ACTIVITY`, retenciones, fallo a la mitad, fallo de auditoría y del listado con el siguiente ciclo registrando lo
  ya ausente, almacén apagado, KEY_MISMATCH, operador, concurrencia y tope de lotes);
  `ProofObjectErasuresMigrationPostgreSqlContractTests` (up/down/up, deriva, rechazo de una tabla existente, `Down`
  bloqueado, RLS, trigger de consistencia y append-only); la descarga de una evidencia registrada
  (`ProofDriverTypeAndOrderLockTests`); y `ProofObjectErasureArchitectureTests` (AI-06/AI-18 byte por byte, aserción
  45, coordinador, solo el paso escribe registros, borrar antes de registrar, `platform.bicep` fijado y composición del
  Worker).
- Parte H: `PrivacyRetentionTransitionReasonsPostgreSqlContractTests` (89/90/91 días y `NO_ACTIVITY` de una orden que no
  terminó, conteo sin escrituras, una auditoría por orden con su carga exacta, idempotencia y el día siguiente; cada
  retención (`CLAIM_OPEN`, `OPEN`, `INVESTIGATING`) y su fin; aislamiento de tenant y de operador; lotes con tope y dos
  corridas concurrentes; la frontera de incidencias con dos transacciones vivas: una confirmada mientras el lote espera
  el candado lo detiene y una todavía abierta sigue la carrera aceptada; rollback si falla la auditoría; el ciclo en
  modo conteo con `DRY_RUN_RECORDS_DUE`); `PrivacyRetentionTests` (SQL del paso: reloj y retenciones compartidos, solo
  las columnas de identificadores, un solo `DELETE` con el predicado otra vez; composición que exige
  `AddOrdersAutoClose`); `OrderTransitionReasonArchitectureTests` (solo el paso borra y lee la tabla, sin nombrar la
  columna cifrada; el Worker lo compone una vez, después de la composición de Orders, y la API nunca).
- Parte E: `PrivacyRetentionTests` (las líneas de log del job: totales, una por paso y regla con algún conteo, el motivo
  de un ciclo fallido, un paso fallido bajo cada regla, la clase del error de un ciclo que no pudo correr y ninguna
  línea sin conteos); `ObservabilityArchitectureTests` (las propiedades `Step`, `Rule` y `Reason` en la lista permitida);
  y en `tools/azr-001/test_env001_pilot_guards.py`:
  - `test_privacy_retention_runs_on_the_worker_in_count_only_mode`: P19 con el modo conteo apagado, el job apagado o
    quitado, otro ajuste de la sección, otra capitalización, dos puntos, la API, y P17 para `apps.settings.json`;
  - `test_photo_term_fits_the_proof_soft_delete`: P12 con 31 días, días como texto o la política quitada, incluso si la
    constante de P12 subiera;
  - `PrivacyRetentionPilotSourceTests`: los plazos del guard son los del código y los de AI-24, y solo `apps.bicep`
    nombra la sección.
