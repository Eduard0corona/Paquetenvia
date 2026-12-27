# ADR-OPS-006: borrado automático por plazo de retención

- Estado: aceptado (RETENTION-DELETIONS-2026-12-26); enmiendas INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26 (X22) y
  ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 (X23, X25 a X29)
- Fecha: 2026-12-26
- Alcance: Worker, rol de base de datos para el descubrimiento, módulos Locations, Pricing, Incidents, Custody y, desde
  X23, Orders, almacenamiento de fotos; AI-08 OPS-006

## Contexto

La sección 7 del aviso de privacidad aprobado (`docs/legal/aviso-de-privacidad.md`,
GATE-007-PRIVACY-NOTICE-2026-12-11) promete plazos de conservación: el nombre, teléfono, correo, dirección, referencias
y punto en el mapa "del destinatario o contacto" hasta "90 días después de que termina el envío"; las fotografías de
recolección, entrega e intento fallido hasta "12 meses después del envío, o hasta resolver una reclamación si dura más";
la descripción de incidentes hasta "90 días después de cerrar el incidente". Esa decisión aprobó los plazos y dijo que
los borrados se harían a mano mientras no existieran. Ningún proceso los hace hoy: OPS-003 purga llaves de
idempotencia, sesiones de carga y sesiones de inicio de sesión, y OPS-004 purga el outbox.

El project owner decidió construirlos (X3, "Borrados automáticos (Recommended)") y contestó el diseño en tres rondas
(X4 a X15). La fila RETENTION-DELETIONS-2026-12-26 del decision log copia las preguntas y respuestas literales. Las
respuestas, en resumen:

- X4: se borra al cumplir el plazo. El único "bloqueo" es una reclamación abierta o un incidente abierto.
- X5: el envío termina cuando la orden ya no puede cambiar.
- X6: cotizaciones sin orden y órdenes atoradas pierden el contacto a los 90 días.
- X7: queda el centro de la zona en lugar del punto; la ciudad y la zona se conservan.
- X8: las fotos se borran a los 11 meses (330 días), para que la copia recuperable de Azure (30 días) desaparezca antes
  de los 12.
- X9: primero solo contar.
- X10: la cuarentena se borra a los 7 días.
- X11: una línea de auditoría por envío.
- X12: las fotos se cuentan desde la entrega.
- X13: la huella de la cotización también se borra.
- X14: las direcciones sueltas de la API se borran a los 90 días.
- X15: el texto fijo es «Dirección borrada».

Restricciones que la solución debe respetar:

- El Worker es `NOBYPASSRLS` y las tablas aplican `FORCE ROW LEVEL SECURITY`: sin contexto tenant no ve nada
  (ADR-025).
- Todo acceso elevado exige función, consumidor y ADR específicos (ADR-025, ADR-034, AI-13 §14).
- Cada módulo escribe solo su esquema. Solo existen los seis flujos atómicos de AI-13 §4.
- La auditoría va en la misma transacción que el cambio. `custody.proofs` y `platform.audit_logs` son de solo
  inserción.
- No puede haber datos personales en logs ni en telemetría.
- `locations.locations.address_ciphertext`, `pii_key_version` y `point` no aceptan `NULL` (AI-06).
- El borrado temporal de Blob es de 30 días (ADP-001-PHOTO-SOFT-DELETE-30D-2026-10-20, guarda P12).

## Decisión

1. **Un solo paso entre tenants.** Nuevo rol `paqueteria_retention_executor NOLOGIN BYPASSRLS`, dueño solo de
   `security.list_retention_organizations(uuid, integer)`.
   - La función es `STABLE SECURITY DEFINER`, con `search_path=pg_catalog, organizations, pg_temp`, sin SQL dinámico y
     sin escrituras. `EXECUTE` está revocado a `PUBLIC` y concedido solo a `paqueteria_worker`.
   - El rol tiene `USAGE` en `organizations` y `SELECT (id)` sobre `organizations.organizations`, y nada más.
   - Devuelve solo identificadores de organización, de cualquier estado, en orden ascendente, estrictamente después de
     un cursor y con un límite de 1 a 1000.
   - La instala el lane Organizations, cuyo puente E-002 ya existe.
   - No se filtran las organizaciones que tienen datos vencidos. Filtrar exigiría que el rol leyera columnas de cinco
     esquemas; recorrer todas cuesta una transacción vacía por organización y paso cada hora.
2. **Un job, pasos por módulo.** El job `privacy.retention` del Worker corre detrás de `IJobScheduler` (ADR-034), con
   un intervalo de una hora por omisión (de 60 a 3600 segundos), y está apagado por omisión.
   - Por cada página de organizaciones ejecuta, en orden, los pasos que registra cada módulo: descripciones de
     incidentes (Incidents), contacto de las ubicaciones (Locations), huella de la cotización (Pricing), objetos de
     las fotos (Custody) y, desde X23, motivos de cambio de estado (Orders).
   - Cada paso usa transacciones tenant explícitas de su propio módulo: `BEGIN`, `set_config(..., true)` con solo esa
     organización en `app.current_org_ids` como `uuid[]`, `SET LOCAL ROLE paqueteria_worker`.
   - Cada paso escribe solo su esquema y `platform.audit_logs`. Lee otros esquemas y bloquea `FOR SHARE`, en su propia
     sentencia, las órdenes de sus candidatos; después vuelve a evaluar el predicado. No es un flujo atómico nuevo.
3. **Relojes y bloqueos.** Hay un solo texto SQL para todos los pasos (una constante en
   `Paqueteria.Infrastructure`).
   - **Orden terminada:** está en `CLAIM_RESOLVED`, `RETURNED` o `CANCELLED`, o en `CLOSED` con `finalized_at`.
     LIF-001 lo escribe cuando vence `claim_window_ends_at`; `CLAIM_RESOLVED` lo escribe al resolver.
   - **Reloj del contacto:** `GREATEST(updated_at, finalized_at, el último created_at o resolved_at de sus
     incidentes)`. En una orden que no ha terminado es su última actividad (X6). Solo las transiciones de estado
     escriben `updated_at`.
   - **Reloj de las fotos (X12):** en una orden terminada, `claim_window_ends_at` si está en `CLAIM_RESOLVED` y
     `GREATEST(updated_at, finalized_at)` en otro caso. En una orden que no ha terminado, su última actividad.
   - **Cotización sin orden:** su `created_at`. **Ubicación que nada referencia:** su `created_at`.
   - **Bloqueo:** la orden está en `CLAIM_OPEN` o tiene un incidente `OPEN` o `INVESTIGATING`. Mientras dura, los datos
     se conservan sin usarse. Solo retrasa el borrado, que corre en el primer ciclo en que el plazo pasó y no hay
     bloqueo. Al terminar no suma tiempo: no hay estado oculto ni segundo temporizador (X4).
4. **Qué se borra.** Los plazos son constantes del código, nunca ajustes; ninguno rebasa el aviso.
   - **Contacto (90 días).** Se borran las ubicaciones de origen y de destino de una orden, las de una cotización sin
     orden y las que nada referencia. Si una ubicación es compartida, se borra solo cuando todos sus registros vencieron
     y ninguno está bloqueado.
     - Quedan en `NULL` la dirección con sus referencias, el nombre, el teléfono, el correo, las copias para avisos y
       las dos versiones de llave.
     - `address_summary` pasa a «Dirección borrada» y `point` a `ST_PointOnSurface` de la zona de operación, o del área
       de servicio si no hay zona. La ciudad, el área y la zona se conservan, y `pii_erased_at` marca el borrado.
     - Una fila borrada no vuelve a cambiar.
     - Es borrado criptográfico por valor: la llave de datos viaja dentro del valor cifrado (ADP-001).
     - AI-06 cambia con el lane Locations: dirección y llave aceptan `NULL`, más `pii_erased_at` y una restricción que
       solo admite "con datos" o "borrada".
   - **Huella de la cotización (90 días).** `pricing.quotes.input_hash` se reemplaza por un valor fijo cuando las dos
     ubicaciones de su cotización ya se borraron. Nada la lee después de crear la cotización.
   - **Descripción y motivo de resolución de incidentes (90 días después de `resolved_at`).** `description_ciphertext`
     y su llave quedan en `NULL`. Las columnas ya aceptan `NULL`.
     - Desde INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26 (X22), el mismo paso y la misma sentencia también dejan en
       `NULL` `resolution_reason_ciphertext` y `resolution_reason_pii_key_version`: el motivo que se escribe al resolver
       o rechazar la incidencia, cifrado con ADP-001 (carril Incidents `20261226000400_AddIncidentResolutionReason`).
     - La fila de auditoría nombra `INCIDENT_DESCRIPTION` si alguna incidencia borrada de la orden aún tenía
       descripción e `INCIDENT_RESOLUTION_REASON` si alguna tenía motivo (un reporte del repartidor puede no tener
       descripción).
     - **Rollback desde X22: solo hacia adelante.** La migración `20261226000400_AddIncidentResolutionReason` se queda.
       Una vez desplegado X22, ninguna versión anterior a X22 puede atender `resolveIncident` ni correr el job de
       retención:
       - la API anterior vuelve a escribir el motivo en claro en la auditoría, que es de solo inserción, así que ese
         motivo ya no se podría borrar;
       - el Worker anterior no borra `resolution_reason_ciphertext` ni su llave, así que los motivos pasarían su plazo.
       - Lo mismo vale durante un despliegue con versiones mezcladas: ninguna revisión anterior a X22 recibe tráfico ni
         corre el job (el runbook del piloto, §6.3, dice cómo se comprueba).
       - Si hay que retroceder por disponibilidad, se usa una versión compatible con X22. Si no hay ninguna, se bloquean
         la resolución y el rechazo de incidencias hasta tenerla, y el job de retención se deja apagado en vez de
         correrlo con un Worker anterior (no correr solo retrasa el borrado). Nunca se guarda el motivo en claro, ni se
         borra antes de plazo, ni se salta una retención (hold) para hacer posible un rollback.
       - El Down del esquema solo procede si ninguna incidencia guarda un motivo; el propio Down lo exige
         (`INC_RESOLUTION_REASON_DOWNGRADE_BLOCKED_DATA_PRESENT`).
       - Primera adopción (runbook del piloto, §6.3):
         - (A) Piloto vacío, el caso de hoy porque nunca se ha desplegado: X22 desde la primera revisión, y solo se
           comprueba el SHA destino.
         - (B) Entorno que ya sirve una revisión anterior a X22: se detienen los escritores, se revisan todas las
           revisiones de la API y el Worker, y se despliega la migración con una API y un Worker certificados por
           digest. Se reabre solo con ambos sanos y sin escritor anterior. Si falla, se queda cerrado sin reactivar la
           versión anterior.
         - El flujo de despliegue actual reactiva una última revisión detenida antes de la etapa 4, así que (B) necesita
           antes un cambio en ese flujo.
         - Una vez adoptado X22, la comprobación del SHA que sirve rige cada despliegue o rollback.
   - **Fotos (330 días).** Se borra cada objeto de las pruebas de la orden: `object_key`, solo bajo
     `proofs/{dueña}/{orden}/`, y cualquier resto bajo `quarantine/{dueña}/{orden}/`.
     - La fila de `custody.proofs` no cambia. Cada borrado queda una vez en la tabla nueva de solo inserción
       `custody.proof_object_erasures`.
     - Por orden, una transacción toma un candado consultivo y la orden `FOR SHARE`, vuelve a evaluar, borra los
       objetos, inserta las constancias con `ON CONFLICT DO NOTHING` y escribe la auditoría.
     - Nunca se escribe una constancia sin un borrado real.
     - Guarda: 330 días + 30 de borrado temporal + 5 de margen ≤ 365. Un plazo de "11 meses" de calendario la rompe en
       algunas fechas: si empieza el 15 de marzo, 11 meses más 30 días terminan el 17 de marzo siguiente, dos días
       después de los 12 meses.
   - **Cuarentena (7 días).** En la pasada de validación del Worker, antes de leer los metadatos firmados, un objeto con
     7 días o más desde su última escritura se cuenta y, fuera del modo conteo, se borra.
     - Sin fecha no se borra. Ningún objeto de esa edad puede aceptarse ya: finalizar después de 72 horas es
       `OFFLINE_OPERATION_EXPIRED`.
     - Solo telemetría, sin auditoría.
   - **Motivos de cambio de estado (90 días después del reloj del contacto).** Desde
     ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 (X23 "Guardarlo aparte, borrable (Recommended)", con X25 a X29), el
     motivo que escribe despacho o un administrador al cambiar el estado de una orden ya no va al historial
     (`orders.order_events`) ni a la auditoría, que son de solo inserción.
     - Se guarda tal como se envió, sin el filtro de la auditoría, cifrado con ADP-001 (propósito
       `orders.transition_reason`, ligado a la organización dueña y al evento, X25). Va en una fila de la tabla nueva
       `orders.order_transition_reasons`, escrita en la misma transacción que el evento.
     - La tabla tiene seguridad por filas solo de la dueña: solo la dueña cambia el estado de una orden. La API solo
       inserta; el Worker solo lee los identificadores y borra. Ningún rol lee el texto cifrado.
     - Ninguna llamada a Key Vault ocurre con una transacción o un candado abiertos:
       - Una primera pasada, en una transacción que no reserva la llave de idempotencia, no escribe nada y termina antes
         de cifrar, evalúa con el mismo código (no una copia) todas las revisiones y reglas de la transacción que
         escribe, en el mismo orden de rechazo: repetición, visibilidad, versión, arista, permisos, código del
         repartidor y reglas de ORD-002. Una repetición o un rechazo que detecta se contesta sin cifrar, y un
         repartidor nunca cifra.
       - Si todo pasa, se cifra el motivo, ligado a la organización dueña y al evento que escribirá la segunda pasada.
       - La transacción que escribe repite todo bajo el candado de idempotencia y el de la orden, incluidos los permisos
         y esa liga, con su propia hora ordenada después de las incidencias y pruebas confirmadas, como hoy. Si en
         medio otro escritor ganó (la misma llave, otra versión, otro rol u otra evidencia), contesta lo que encuentra,
         descarta el texto cifrado y no escribe motivo, evento ni auditoría. Un cambio de estado nunca se confirma sin
         su motivo cifrado.
       - Si Key Vault no responde, el cambio contesta 503 y no escribe nada. Reintentar con la misma llave es seguro y
         repite cualquier resultado ya confirmado. No se relee antes del 503, igual que en X22: ese caso solo ocurre si
         otra solicitud con la misma llave cifró justo antes de que Key Vault fallara, y el reintento ya lo cubre.
     - El repartidor solo manda el código fijo de cada arista (X26 y X29; AI-04 `driver_reason_codes`): 12 códigos para
       sus 14 aristas. Cualquier otro texto, `DRIVER_COD_COLLECTED` incluido, es 409 `INVALID_REQUEST`. El código se
       queda en el historial sin cifrar, así que recolecciones y entregas no dependen de Key Vault. El repartidor
       conserva sus aristas y sus reglas, y la app no cambia.
     - El cierre automático y los flujos de Dispatch conservan su texto fijo en el historial y no escriben fila.
     - El paso `orders_transition_reasons` (Orders) borra las filas de una orden con el reloj, el plazo de 90 días y
       los bloqueos del contacto: `SHIPMENT_ENDED` si la orden terminó y `NO_ACTIVITY` si no. Borrar la fila descarta
       el texto cifrado junto con su llave de datos.
     - Por lote toma las órdenes `FOR SHARE` en su propia sentencia y borra revisando de nuevo el predicado. No usa
       candado consultivo porque no hay almacén externo: un cambio de estado bloquea la orden `FOR UPDATE` y mueve
       `updated_at`, así que la segunda revisión la descarta, y un segundo Worker espera las mismas filas y ya no
       encuentra nada.
     - La pantalla de operación dice junto al motivo «Se borra 90 días después de que la orden ya no cambia. No
       escribas nombres, teléfonos ni datos de salud.» (X27).
     - **Rollback desde X23: solo hacia adelante**, con la regla de X22 del paso de incidentes (arriba) y del runbook
       del piloto, §6.3, leyendo "X22" como "X22 y X23". Una API anterior volvería a escribir el motivo en claro en el
       historial y en la auditoría, y aceptaría texto libre del repartidor; un Worker anterior no borraría las filas.
       El Down de `20261226000500_AddOrderTransitionReasons` (carril Orders) solo procede si no queda ninguna fila; el
       propio Down lo exige (`ORD_TRANSITION_REASON_DOWNGRADE_BLOCKED_DATA_PRESENT`).
     - Primera adopción: por la decisión X28 ("Primer despliegue con X22 (Recommended)"), el primer despliegue del
       piloto sale de un SHA que ya contiene X22 y X23, así que aplica el camino (A). El cambio del flujo de despliegue
       que necesita el camino (B) queda documentado como pendiente y solo se hace si algún día hace falta.
5. **Constancia (X11).** Cada borrado escribe una fila de `platform.audit_logs` por orden, cotización o ubicación y por
   tipo de borrado, en la misma transacción, con `actor_id` nulo.
   - Acciones: `privacy.retention.contact_erased`, `privacy.retention.incident_descriptions_erased`,
     `privacy.retention.photos_erased` y, desde X23, `privacy.retention.transition_reasons_erased` (código
     `TRANSITION_REASON` y `reason_count`).
   - La carga lleva la decisión, la regla (`SHIPMENT_ENDED`, `NO_ACTIVITY`, `UNUSED_QUOTE`, `UNREFERENCED_LOCATION` o
     `INCIDENT_CLOSED`), el plazo, el reloj y los códigos de lo borrado. Nunca lleva valores, textos ni llaves de
     objeto.
6. **Modo conteo (X9).** `PrivacyRetention:DryRun` vale `true` por omisión.
   - Cuenta lo vencido y lo que vence en 14 días, sin cambiar, auditar ni borrar nada.
   - Mientras está encendido, un registro de contacto, cotización, incidente, foto o motivo de cambio de estado ya
     vencido deja el ciclo como fallido (`DRY_RUN_RECORDS_DUE`, alerta OBS-002). La cuarentena no lo hace.
   - El piloto arranca así. Un cambio posterior apaga el modo conteo cuando el owner revisa los números.

## Consecuencias

- Los plazos del aviso se cumplen sin trabajo manual una vez apagado el modo conteo. Mientras siga encendido, un dato
  vencido dispara la alerta: el modo conteo no puede conservar datos en silencio más tiempo del que dice el aviso.
- **Lecturas que deben tolerar una ubicación borrada:**
  - paradas del repartidor: la parada se lista sin detalles;
  - panel de avisos al destinatario;
  - llamada enmascarada al destinatario;
  - lector de PII de ubicaciones;
  - reproducción de una cotización con la misma llave: falla cerrada;
  - lista de ubicaciones: devuelve el texto fijo y el punto de la zona;
  - descarga interna de una foto borrada: se trata como inexistente.

  Una orden atorada que se reactive después del borrado sigue su curso sin dirección (X6).
- Idempotencia: cada borrado depende de que el dato siga presente, así que otra pasada u otro Worker no cambian ni
  auditan nada dos veces. Una restauración a un punto en el tiempo devuelve los valores borrados de los últimos 14 días
  (el aviso cubre esos respaldos) y el siguiente ciclo los vuelve a borrar. Una foto con constancia de borrado no debe
  recuperarse del borrado temporal de Blob.
- Un error en una organización o un paso se revierte, no detiene a los demás y deja el ciclo como fallido (alerta
  OBS-002).
- La telemetría (`Paquetenvia.Privacy.Retention`) solo cuenta; no lleva identificadores ni datos personales.
- `orders.orders.archived_at` sigue sin usarse: la marca del borrado es `pii_erased_at` de cada ubicación.
- Desde X23 el historial de la orden y la auditoría de `ORDER_STATUS_CHANGED` guardan solo textos fijos: el código del
  repartidor, el del cierre automático y los de Dispatch. Nada leía el motivo (ni pantallas, ni reportes, ni el
  seguimiento público), así que nada muestra algo distinto. Los eventos y filas de auditoría escritos antes conservan
  su motivo filtrado (solo inserción); el piloto no se había desplegado, así que solo pueden ser datos sintéticos o de
  desarrollo. La frase del aviso sobre cancelar («dejar solo identificadores sin datos personales» en el historial y la
  bitácora) ahora también se cumple para los motivos escritos.
- Cada cambio de estado de despacho o de un administrador depende de Key Vault, como ya pasa al cotizar o al abrir una
  incidencia (X25).

## Alternativas descartadas

- **Ocultar y borrar después (X4, "Ocultar y borrar después").** El owner eligió borrar al cumplir el plazo.
- **Una función de descubrimiento filtrada por módulo.** Exige permisos de lectura entre esquemas para tres roles y
  puentes E-002 nuevos en los lanes Locations e Incidents.
- **Política de ciclo de vida de Azure para fotos y cuarentena.** No conoce el fin del envío ni los bloqueos, no tiene
  modo conteo, corre una vez al día y no existe en S3 ni en local. Las etiquetas de índice que haría falta escribir
  están prohibidas (ADP-001).
- **El outbox como temporizador.** ADR-034 lo descarta.
- **Plazos configurables.** Un ajuste podría alargar un plazo más allá del aviso.
- **Contar las fotos desde que la orden ya no cambia (X12, "Desde que ya no cambia").** Una reclamación larga dejaría
  las fotos más de 12 meses desde la entrega.
- **Un valor neutro sin cambiar el esquema** (cifrar texto vacío y conservar la llave). Deja una llave y un cifrado sin
  contenido real y no distingue una fila borrada de una vacía.

## Riesgos residuales (fuera de este alcance)

- **Ubicaciones reutilizadas (corregido en #397).** Una llave reutilizada después de la purga de 72 horas hacía que la
  cotización nueva apuntara a las ubicaciones de la anterior. #397 (X16, PRC-001-DEF-002) lo corrigió: las subllaves de
  las ubicaciones se ligan al `created_at` de la reserva, así que una reserva nueva crea ubicaciones nuevas. Desde #398
  (X17), `createLocation` también usa identificadores aleatorios ligados a su llave. El diseño sigue borrando por
  ubicación, y una ubicación borrada que se intentara volver a usar falla cerrada (503).
- **`custody.proofs.captured_point` (corregido).** Desde PROOF-LOCATION-REJECTED-2026-12-26 (X18), la API rechaza `lat`
  y `lng` al finalizar una foto con 409 `INVALID_REQUEST` y la columna queda siempre vacía, así que ninguna coordenada
  llega a esa fila de solo inserción. La app del repartidor nunca las envió.
- **Texto libre.** `orders.package_items.description` puede contener nombres; el filtro actúa por nombre de campo, y
  el owner decidió dejar solo el aviso en pantalla (X24). El motivo de resolución de incidentes ya no va a la auditoría
  (corregido): desde INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26 (X22) se guarda cifrado en la incidencia y se borra
  con la descripción. El motivo de los cambios de estado ya no va al historial ni a la auditoría (corregido): desde
  ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 (X23) se guarda cifrado en su propia tabla y se borra a los 90 días. Las
  filas escritas antes conservan su motivo; el piloto no se había desplegado, así que solo pueden ser datos sintéticos
  o de desarrollo.
- **Huella de idempotencia.** La huella SHA-256 sin llave de cada solicitud de `resolveIncident` y de `transitionOrder`
  incluye el motivo y vive en `platform.idempotency_keys` hasta la purga de OPS-003 (al menos 72 horas). No cambia para
  que una llave reservada antes siga repitiendo su respuesta. La de `openIncident` incluye la descripción. Desde X32,
  pruebas en PostgreSQL muestran que la purga borra estas filas y conserva las vigentes, también con el tope, tras un
  ciclo fallido, un reinicio y filas reinsertadas como tras una restauración (simulada; no es un PITR de Azure). Unas 72 h + 15 min es el tiempo esperado con un job sano, no un máximo
  garantizado (`docs/development/ops-003-operational-cleanup.md`).
- **Proveedores.** La retención de Twilio, Meta y Google no cambia aquí.

## Despliegue y rollback

- Por partes (AI-08 OPS-006):
  - A: contratos;
  - B: rol, función, job y paso de incidentes;
  - C: Locations y Pricing;
  - D: Custody;
  - E: ajustes del piloto en modo conteo;
  - después, el cambio que apaga el modo conteo;
  - desde X23: F, contratos del motivo de cambio de estado; G, tabla, cifrado, escritura y códigos del repartidor; H,
    paso de borrado. La promoción a `main` espera a H, para que ninguna versión desplegada guarde motivos que no borra.
- AI-06 y AI-18 cambian con cada migración y sus aserciones de línea base. Excepción: la tabla de X23 se declara en la
  parte F, como comentario, y la parte G instala exactamente esa DDL con sus permisos y aserciones.
- Azure: si la base del piloto ya existe cuando llegue la parte B, un administrador crea
  `paqueteria_retention_executor NOLOGIN BYPASSRLS` con `SET` para el rol de despliegue antes de que corra el lane
  Organizations. Es lo mismo que con el ejecutor del cierre automático. Sin eso, el puente E-002 se detiene con
  `E002_EFFECTIVE_ROLE_CAPABILITY_MISSING` antes de escribir nada.
- Rollback de código una vez desplegado X22: solo hacia adelante, con una versión compatible con X22 (ver el paso de
  incidentes en «Decisión»). Una vez desplegado X23, la versión también debe ser compatible con X23 (ver el paso de
  motivos de cambio de estado en «Decisión»).
- Rollback operativo: `PrivacyRetention:Enabled=false` y reiniciar el Worker. Para que la base deje de exponer el
  descubrimiento: `REVOKE EXECUTE ON FUNCTION security.list_retention_organizations(uuid,integer) FROM
  paqueteria_worker;`. Lo borrado queda borrado.
