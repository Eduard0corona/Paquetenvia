# TRK-001: seguimiento público mínimo

TRK-001 implementa el ciclo de vida interno del bearer token, el endpoint
`GET /api/v1/tracking/{token}` y la página mobile-first `/track/{token}`.
ORD-002, RTM-001 y RTM-002 ya estaban integrados. REST/PostgreSQL es siempre la
autoridad; SignalR sólo solicita una nueva lectura REST.

No existe API productiva para administrar tokens. El token no se agregó a
`OrderResponse`, no se genera durante ORD-001 y no se publica en notificaciones
u outbox. Un canal futuro, previsiblemente NTF-001 o un portal contratado,
deberá invocar el servicio interno y entregar el grant. Este alcance no afirma
que el destinatario ya recibe el enlace.

## Actualización TRK-002-AUTO-LINK (2026-09-29)

La decisión `TRK-002-AUTO-LINK` sustituye la emisión aleatoria, la rotación y la vida fija de 168 horas
descritas más abajo; el endpoint público, el hash y la proyección no cambian de forma.

- **Emisión automática.** `QuoteSnapshotToOrderCoordinator` escribe la generación 1 del enlace y su
  auditoría `TRACKING_TOKEN_ISSUED` dentro de la transacción de `createOrder` (flujo 1 de AI-13 §4;
  escritura interna de Orders, no un flujo cross-module nuevo) cuando `PublicTracking:Provider=PostgreSql`.
  La respuesta de `createOrder` no cambia y no lleva el token.
- **Derivación.** `TrackingLinkTokenDerivation` calcula Base64URL sin padding de HMAC-SHA256(llave,
  `paquetenvia-trk-v1|{key_version}|{order_id}|{generation}`): 32 bytes, 43 caracteres. La fila guarda solo
  `token_hash` (SHA-256 de los bytes UTF-8 del token, sin cambio), `generation` y `key_version`. La llave
  (`PublicTracking:LinkKeys:{n}`, Key Vault `public-tracking-link-key`) nunca llega a la base de datos; el
  lookup público no la necesita. Sin llave válida la API no arranca con el proveedor PostgreSql, salvo en
  Development y Testing, que derivan una llave sintética en tiempo de ejecución a partir de una etiqueta
  pública.
- **Obtener o crear.** `IPublicTrackingTokenService` expone `GetOrCreateAsync` (desde
  `TRK-002-NO-REVOCATION` ya no hay `RevokeAsync`; ver la sección siguiente).
  `issueTrackingLink` devuelve 200 `no-store` con `token`, `url`
  (`{PublicTracking:PublicBaseUrl}/track/{token}`), `generation` y `valid_until`; el mismo enlace para
  cualquier reintento o Idempotency-Key, sin escribir nada. Solo crea (y audita) cuando la orden no tiene
  un enlace re-derivable: ninguno, o uno previo a la derivación o de una versión de llave retirada (se
  retira en la misma transacción y lo sustituye la generación siguiente). Una llave distinta bajo la misma
  versión falla cerrado (503). Una generación retirada nunca vuelve.
- **Vigencia.** Mientras la orden avanza (RESCHEDULED incluido) y 24 horas después de su primer evento
  público DELIVERED, RETURNED o CANCELLED; lo verifica `security.get_public_tracking_projection` junto
  con el hash (lane PlatformEvolution `20260929000200_BoundTrackingLinksToOrderLifecycle`). Una orden en
  estado público final sin enlace vigente recibe 409 `TRACKING_LINK_ORDER_FINISHED` y nunca un enlace
  nuevo. Las filas derivadas guardan `expires_at='infinity'`; los tokens previos conservan su techo fijo.
- **Esquema.** Lane Orders `20260929000100_AddTrackingLinkGenerations`: columnas `generation`
  (`NOT NULL DEFAULT 1`) y `key_version` (`NULL` = token previo) e índices únicos parciales por generación
  derivada y por enlace derivado vivo. Ambas migraciones tienen rollback que falla cerrado; el release
  anterior funciona con ellas aplicadas.
- **Configuración.** Se eliminan `PublicTracking:TokenLifetimeHours` y `TokenCollisionRetryCount`; se
  agregan `PublicBaseUrl` (origen https; loopback http solo en Development/Testing),
  `CurrentLinkKeyVersion` y `LinkKeys`.

## Actualización TRK-002-NO-REVOCATION (2026-09-29)

Decisión literal del owner (`TRK-002-NO-REVOCATION` en `decision-log.md`): "La liga la puede ver el
despachador, y el cliente al que le llegará el pedido, la cual se le enviará por WhatsApp y correo
electronico."; sobre PLATFORM_ADMIN: "Sí, con MFA"; sobre quién puede anularla: "Nadie la anula".

- **Sin revocación.** Se eliminan `revokeTrackingLink` de AI-05 (`POST /orders/{orderId}/tracking-link/revoke`),
  su endpoint, `RevokeAsync`/`RevokePublicTrackingTokenCommand`, la capacidad `RevokeTrackingLink`, la auditoría
  `TRACKING_TOKEN_REVOKED` como acción nueva, el paso de revocación del verificador sintético y el botón
  "Revocar enlace" de la UI con su llamada cliente. La ruta anterior responde 404 (no está mapeada) para
  cualquier rol; `DELETE` sobre la ruta del enlace responde 405.
- **Vigencia sin cambios.** El enlace vive mientras la orden avanza y 24 horas después de su primer evento
  público final (`security.get_public_tracking_projection`); nadie puede acortarla.
- **Quién lo ve.** Sin cambios: DISPATCHER sin MFA y PLATFORM_ADMIN con MFA satisfecho (ahora confirmado por
  el owner, ya no "pendiente de confirmación"); solo la organización dueña de la orden.
- **Base de datos.** Sin migración. No existía función SQL ni grant exclusivos de la revocación: el runtime
  escribía `revoked_at` con el mismo `UPDATE` bajo RLS que usa obtener-o-crear para retirar un token previo a
  la derivación o de una versión de llave ya no configurada, y la proyección pública sigue exigiendo
  `revoked_at IS NULL`. Por eso `revoked_at` y `generation` se conservan sin DDL (AI-06 y AI-18 sin cambios):
  `generation` queda en 1 para cada enlace y solo crece cuando se sustituye un token previo o de una versión
  de llave retirada. Eliminar las columnas exigiría una migración destructiva y rompería el rollback.
  Las filas y auditorías `TRACKING_TOKEN_REVOKED` históricas se conservan (append-only).
- **Envío al cliente.** No forma parte de esta tarea: sigue bloqueado por GATE-004/GATE-007 y las plantillas
  del owner. Obtener-o-crear sigue siendo la única fuente del enlace, así que un canal futuro puede usarlo.
- **Riesgo residual.** Un enlace filtrado no se puede invalidar individualmente antes del fin de su vigencia.
  La única contención es operativa y global: deshabilitar el tracking público (`PublicTracking:Provider`), o
  retirar la versión de llave, que sustituye cada enlace de esa versión solo cuando se vuelve a leer con
  obtener-o-crear (el lookup público es por hash y no necesita la llave).

## Actualización TRK-WHATSAPP-SHARE-BUTTON-2026-12-24

En el piloto la plataforma no envía el enlace (GATE-004-PILOT-MANUAL-SHARE-2026-12-11: los seis interruptores NTF de
REL-001 siguen apagados) y el negocio lo comparte desde su propio WhatsApp. El owner aprobó el 2026-12-24 construir el
botón que esa fila dejaba pendiente (V3 "Construirlo ya (Recommended)", W4 "Texto aprobado + liga (Recommended)", W5
"No incluirlo (Recommended)"; respuestas literales en `TRK-WHATSAPP-SHARE-BUTTON-2026-12-24`).

- **Qué hace.** Con el enlace a la vista, el panel "Enlace de seguimiento" del detalle de la orden ofrece «Enviar por
  WhatsApp» junto a «Copiar enlace». Es un enlace normal (`<a>` con estilo de botón, `target="_blank"`,
  `rel="noopener noreferrer"`) a `https://wa.me/?text=<encodeURIComponent(mensaje)>`: abre el WhatsApp del usuario
  del negocio con el mensaje ya escrito; el usuario elige el contacto, puede editar el texto y lo manda. Nuestro
  sistema no hace ninguna petición, no llama a Meta ni a otro proveedor, y no escribe log ni telemetría con el enlace.
- **Mensaje.** El cuerpo de correo de `recipient.tracking-link` de AI-24 (`templates.email.bodies`, aprobado en E4-P6
  y E4-P14) con `{{1}}` = número de guía, y el enlace en la línea de abajo: "Hola. Hay un envío para ti con número de
  guía {{1}}. Puedes ver cómo va en cualquier momento en el enlace de abajo. Si no esperabas este envío, ignora este
  mensaje." Es neutro y sin marca mientras GATE-001 siga abierto (AI-07 `public_tracking.branding`). No lleva la
  versión corta del aviso de privacidad (W5); el enlace al aviso va en la página de seguimiento (V2,
  `TRK-PRIVACY-NOTICE-LINK-2026-12-24`). El texto vive en
  `apps/web/src/operations/contracts/tracking-link-share.ts` y una prueba lo compara con AI-24.
- **Sin teléfono.** `OrderDetail` no trae el teléfono del destinatario, así que el enlace de `wa.me` no lleva número.
- **Quién lo ve.** El mismo panel de siempre: DISPATCHER y PLATFORM_ADMIN (con MFA) de la organización dueña; el
  backend sigue siendo la barrera. No depende de la casilla de permiso de WhatsApp (`NTF-RECIPIENT-WHATSAPP-CONSENT-V1`),
  que es para los avisos automáticos de la plataforma.
- **Contratos.** Sin cambios en AI-05, AI-07, AI-24 ni AI-08: no hay operación nueva y la plataforma sigue sin enviar
  nada al cliente.
- **Riesgo residual.** En una computadora, el navegador manda la URL de `wa.me` (con el token dentro del texto) a
  wa.me y api.whatsapp.com, y la guarda en su historial; copiar y pegar en WhatsApp no lo hace. Es inherente a la
  forma `wa.me` decidida. El token solo abre la proyección pública (número de guía, estado y horas, sin datos
  personales), y `noreferrer` junto con `Referrer-Policy: no-referrer` evitan mandar la dirección de la orden.
- **Pruebas.** Vitest (`tracking-link-share.test.ts`, `operations-tracking-link.test.ts`) y el recorrido Playwright de
  `OrderDetailActionsPwaPlaywrightTests` revisan el texto, el `href`, `target` y `rel`, que el enlace solo aparece con
  el enlace a la vista, y que la página no hace peticiones a otro origen.

## Token, persistencia y ciclo de vida

Se reutiliza exclusivamente `orders.public_tracking_tokens`; no hay DDL,
migración, tabla ni columna nueva. Sólo se persisten los 32 bytes de
`token_hash`, nunca plaintext, URL, public ID, IP, user agent, referrer, canal o
PII.

`TrackingTokenHasher` genera 32 bytes con CSPRNG y los representa como 43
caracteres Base64URL sin padding. El hash es SHA-256 de los bytes UTF-8 exactos,
sin trim, normalización, cambio de mayúsculas ni doble hash:

```text
token:  AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA
sha256: eb9f16800c9029ffca85695763d23c3ace71011cf40e9354acd810205e250f87
```

`IPublicTrackingTokenService` expone `IssueAsync`, `RotateAsync` y
`RevokeAsync`. Sólo `PublicTrackingTokenGrant` contiene plaintext y se devuelve
después del commit. Un token perdido no puede recuperarse.

Cada operación usa `TenantTransactionContext<OrdersDbContext>`, RLS, bloqueo de
la orden y `pg_advisory_xact_lock` con namespace propio `TRK1` y clave estable
derivada del order UUID. El lock PostgreSQL serializa operaciones por orden:

- emisión rechaza si ya existe un token activo;
- rotación revoca todos los tokens no revocados e inserta el nuevo hash dentro
  de la misma transacción;
- revocación marca tokens activos, es repetible y sólo audita un cambio real.

Nunca se borran filas históricas. La restricción única de `token_hash` gobierna
colisiones. Cada insert usa savepoint y hasta tres candidatos nuevos; agotar
los tres intentos falla cerrado y revierte token, revocaciones y auditoría.

La vida default es 168 horas, con límites de cinco minutos y 30 días. Una
expiración solicitada debe ser UTC. El reloj se captura una vez y no existe
sliding expiration por lectura, refresh o SignalR.

La auditoría append-only participa en la misma transacción:

```text
TRACKING_TOKEN_ISSUED
TRACKING_TOKEN_ROTATED
TRACKING_TOKEN_REVOKED
```

El payload se limita a `order_id`, `token_id`, `expires_at`,
`previous_tokens_revoked_count` y `request_id`. Nunca incluye token, hash, URL,
public ID, bearer, contacto, dirección o datos de red.

## Endpoint público

El endpoint es anónimo y usa `IPublicTrackingProjectionReader`. Pasa el token
sin normalizar o pre-hashear; el reader conserva
`security.get_public_tracking_projection(@token)` como único plan de acceso.
El DTO 200 contiene exactamente `public_id`, `public_status`,
`aggregate_version`, `estimated_window` y `timeline[] { code, occurred_at }`.

El mapa de 17 estados reutiliza `PublicOrderStatusPolicy` y
`security.map_public_order_status`. Un estado no mapeado falla cerrado. La
timeline sólo contiene los once `public_event_code` contratados, sin payload,
actor, metadata, proof, assignment o incidente. `estimated_window` permanece
objeto/null; la UI sólo representa `from`/`to` si ambos son timestamps válidos.
No inventa ETA.

Tokens desconocidos, mutados, expirados, revocados, malformados o sin proyección
visible producen el mismo 404:

```json
{"type":"about:blank","title":"Not Found","status":404}
```

Una caída técnica produce 503 genérico, nunca 404 ni información de SQL,
Npgsql, conexión, stack o token. Las respuestas 200/404/429/503 llevan
`Cache-Control: no-store, private`, `Pragma: no-cache`,
`Referrer-Policy: no-referrer`, `X-Content-Type-Options: nosniff` y
`X-Robots-Tag: noindex, nofollow, noarchive`, sin ETag o Last-Modified.

`PublicTrackingLookup` permite 60 requests por 60 segundos, queue cero, y
particiona por SHA-256 de la dirección de red normalizada. No usa o registra el
token/IP. Es por instancia; GATE-013 continúa abierto para coordinación
distribuida.

`PublicTracking:AllowedOrigins` es una allowlist HTTP/HTTPS exacta, GET y
`Accept`, sin wildcard o credentials. Vacía falla cerrada cross-origin;
same-origin funciona. Es distinta de `Realtime:AllowedOrigins`; una PWA
cross-origin exige mantenerlas coherentes. SignalR admite el header técnico
`X-SignalR-User-Agent`.

## Página, tiempo real y privacidad

Next mantiene `/track/{token}` y hace rewrite interno al shell `/track`. El
token se deriva sólo en el navegador, de la dirección que muestra el router
(`usePathname`, desde X41; antes `window.location.pathname`); no es prop de
Server Component ni metadata, y el marcado que el servidor renderiza para el
shell no lo lleva. La carga RSC que Next incrusta en ese HTML sí repite la
dirección pedida (ver la actualización X41). El parser sólo acepta un segmento
Base64URL canónico de 43 caracteres y slash final opcional. `/track` o
cualquier otra forma muestra el mismo not-found local.

El cliente usa GET, `Accept: application/json`, `cache: no-store`,
`credentials: omit`, `referrerPolicy: no-referrer`, timeout y AbortSignal. El
parser runtime exige propiedades exactas, enteros seguros, máximo ocho
propiedades de ventana, 200 eventos, códigos/timestamps válidos y orden
temporal. Una respuesta ampliada o inválida falla cerrado y no reemplaza el
último snapshot válido.

La página muestra el encabezado neutro “Seguimiento de envío”, public ID,
estado, timeline, ventana/fallback, actualización, conexión, soporte, botón
Actualizar y el enlace al aviso de privacidad. Sólo agrega
`NEXT_PUBLIC_TRACKING_BRAND_NAME`, `NEXT_PUBLIC_TRACKING_SUPPORT_URL` y el ajuste
de servidor `PAQUETERIA_PRIVACY_NOTICE_URL` (ver abajo); soporte admite HTTPS o
`mailto:`. Sin URL
muestra “Comunícate por el mismo canal donde recibiste este enlace.” No existe
branding o soporte tenant-specific. Mientras GATE-001 siga abierto no hay enlace
de soporte (`GATE-001-TRACKING-SUPPORT-LINK-2026-10-11`): el workflow del piloto
lo deja vacío por omisión y `next build` rechaza un enlace que nombre la marca.

Marca neutra mientras GATE-001 siga abierto
(`GATE-001-NEUTRAL-PUBLIC-BRAND-2026-10-10`, AI-07
`public_tracking.branding`): el nombre comercial no está validado ante el IMPI,
así que todos los estados de la página (cargando, not-found, indisponible, rate
limited y seguimiento) abren con “Seguimiento de envío” y ninguno nombra la
marca. El `<title>` es “Seguimiento de envío”, la descripción “Consulta el
estado de tu envío.” y `/track` no enlaza el manifest de la PWA del repartidor;
el 404 de un enlace mal formado (`/track/a/b`) se titula “Página no encontrada”.
`NEXT_PUBLIC_TRACKING_BRAND_NAME` queda sin definir (sin marca) y `next build`
falla si nombra “Paquetenvia” en cualquier variante; sólo una marca validada,
tras cerrar GATE-001, puede ir encima del encabezado. Las pantallas internas, el
login y la PWA del repartidor conservan “Paquetenvia”.

Enlace al aviso de privacidad (`TRK-PRIVACY-NOTICE-LINK-2026-12-24`, respuestas
del owner V2, W1, W2 y W3; AI-07 `public_tracking.privacy_notice`): todos los
estados terminan con un `<footer class="trackingFooter">` y un solo enlace
«Aviso de privacidad», que abre el aviso aprobado en
GATE-007-PRIVACY-NOTICE-2026-12-11 en otra pestaña con
`rel="noopener noreferrer"`. La dirección es el ajuste de servidor
`PAQUETERIA_PRIVACY_NOTICE_URL`: `app/track/page.tsx` (ya `force-dynamic`) lo
lee en cada solicitud, lo valida con `resolvePublicTrackingPrivacyNoticeUrl` y
lo pasa al shell como prop; el componente lo vuelve a validar antes de ponerlo
en el `href`. No es `NEXT_PUBLIC_`, así que no queda en la imagen. Válida es una
dirección `https://` absoluta en un host DNS de dos o más etiquetas, sin
usuario, contraseña ni puerto, con ruta, query o fragmento de ASCII imprimible
sin espacios, comillas, `<`, `>`, `\` ni backtick, de hasta 512 caracteres; la
misma regla está en `env001_pilot_guards.py web-check`. Sin valor válido
(desarrollo, CI, sintéticos) no hay enlace ni texto en su lugar. En el piloto el
valor sale de `webPrivacyNoticeUrl` (`deploy/azure/pilot/web.parameters.json`) y
el despliegue se detiene mientras valga `OWNER_DECISION_REQUIRED` (W1). La
dirección y el aviso pueden nombrar la marca; el texto del enlace no (W2). La
página no muestra la versión corta de la sección 9 del aviso (W3). El enlace es
estático: no lleva nada del envío, del token ni de la dirección de la página, y
la página mantiene `Referrer-Policy: no-referrer`.

Los timestamps llegan en UTC y todas las superficies públicas se muestran
mediante `Intl.DateTimeFormat` con `timeZone: "America/Mazatlan"`,
independientemente de la zona configurada en el dispositivo del destinatario.
Timeline, `estimated_window.from`, `estimated_window.to` y `lastUpdated`
comparten el formatter puro centralizado. La página indica una vez, de forma
visible, que los horarios se muestran en hora de Mazatlán.

Loading, not-found, rate limited, indisponible, reconectando y offline son
estados explícitos. Un 404 detiene TrackingHub y limpia la proyección. Un 503 o
error de red conserva el snapshot sólo en memoria. El polling cancelable corre
cada 30 segundos, pausa con `document.hidden`, refresca al volver visible y
mantiene un request activo.

`PublicOrderStatusChanged` y `PublicEtaChanged` se deduplican, validan versión y
public ID esperado, y aplican debounce de 250 ms. Sólo disparan REST.
`PublicEtaChanged` no adquiere productor. Reconectar vuelve a autorizar y
resincroniza.

`Realtime:TrackingMaximumConnectionLifetimeSeconds` vale 60 (rango 5–300).
Middleware aborta sólo TrackingHub; no afecta OperationsHub/DriverHub. Una
conexión establecida observa revocación/expiración de forma acotada al
reconectar, no instantánea.

No se usan analytics, recursos externos, cookies, local/session storage,
IndexedDB, Cache API, clipboard, console logs o telemetría externa. El bearer
permanece necesariamente en URL e historial. Next omite incoming-request logs
para `^/track/`; proxies, ingress y CDN también deben redactar esos paths.

Los headers de página incluyen no-store/private, no-referrer, noindex, nosniff,
Permissions-Policy sin geolocalización/cámara/micrófono/pago/USB y CSP cerrada
a self más orígenes HTTP/WS de API. El Service Worker usa
`paquetenvia-driver-shell-v4`: `/track`, `/api/v1/tracking`,
`/hubs/tracking`, `access_token` y Authorization son network-only. No almacena
tracking ni usa el shell Driver como fallback; DRV-001/DRV-002 no cambian.

La UI usa main, un h1, headings jerárquicos, lista/time semánticos, aria-live,
aria-busy, controles de 44 px, foco visible, contraste y reduced motion. Se
prueba a 320×568 y 430×932; el layout cubre también 360×800 y 390×844. No hay
mapa, GPS, QR o live tracking.

## Telemetría, configuración, pruebas y CI

`Paquetenvia.PublicTracking` emite contadores de baja cardinalidad para outcome,
contrato/provider y rate limit. Realtime conserva accepted/rejected/closed por
hub. El puerto web es no-op. Nunca incluyen bearer, hash, URL, public ID, IP,
order, tenant, timeline o estado por orden.

```json
{
  "PublicTracking": {
    "Provider": "PostgreSql",
    "PublicBaseUrl": "https://tracking.example",
    "CurrentLinkKeyVersion": 1,
    "LinkKeys": { "1": "<Key Vault public-tracking-link-key; never in appsettings>" },
    "AllowedOrigins": ["https://tracking.example"],
    "LookupPermitLimit": 60,
    "LookupWindowSeconds": 60
  },
  "Realtime": {
    "AllowedOrigins": ["https://tracking.example"],
    "TrackingMaximumConnectionLifetimeSeconds": 60
  }
}
```

`NEXT_PUBLIC_API_BASE_URL` debe ser absoluto y HTTPS en producción. No se
agregaron valores reales, secretos, paquetes npm/NuGet o lockfiles.

Vitest cubre ruta, parser, clasificación HTTP, etiquetas, CSP/headers y SW.
También ejecuta directamente el formatter para cruces de día, fecha de verano,
ventana, valores `Date`, independencia de zona e inputs inválidos.
`PublicTrackingPostgreSql` usa PostgreSQL/PostGIS real para lifecycle, RLS,
auditoría, colisiones, 25 rotaciones, 100 tokens aleatorios, HTTP/CORS y
expiración. `PublicTrackingPwa` usa Kestrel, Next, Chromium y TrackingHub reales,
viewports, storage/cache y log redaction. Incluye un contexto configurado en
`America/New_York` que demuestra que timeline, ventana y última actualización
se siguen renderizando en `America/Mazatlan`. Otra prueba revoca durante una
conexión, espera el corte y demuestra que la reconexión 404 no recupera grupo.
Los contratos y OutboxSignalRDelivery permanecen verdes.

CI conserva ocho jobs y agrega `Validate public tracking`: restore locked,
frozen install, Chromium, PostgreSQL/PostGIS, Kestrel, Next, Worker/outbox,
TrackingHub, `.trx` al fallar, diagnósticos redacted y limpieza.

## Actualización X38, X40 y X41: cambio de enlace sin recargar (2026-12-29)

Decisiones del owner, literales (preguntas hechas en español el 2026-12-29):

- X38. Pregunta: «Al probar el entorno local, la página de seguimiento mostró «no disponible» en la primera carga hasta pulsar Reintentar. Es una falla de la app: al montarse dos veces (eso pasa en desarrollo) reutiliza una petición ya cancelada. La corrección son unas líneas en el archivo del seguimiento, ya probadas: la página carga a la primera y sus 67 pruebas pasan. ¿La corrijo?». Respuesta: «Corregirla en un PR (Recommended)». Implementada en #419.
- X40. Pregunta: «¿Agrego esa prueba?», después de explicar que, si dentro de la app se pasa de un enlace de seguimiento a otro sin recargar, la página sigue mostrando el primero; que hoy nada en la app hace esa navegación; que soportarlo bien es un cambio mayor, y que lo barato es una prueba que falle si alguien agrega un enlace así. Respuesta: «Agregar la prueba». Implementada en #421.
- X41. Pregunta: «¿Lo corrijo antes del piloto?», después de explicar que hoy nada en la app hace esa navegación, que la prueba de X40 impide agregarla y que la corrección es un cambio mayor, con pruebas de navegador, que no toca nada en Azure. Opciones: «Corregirlo» / «Dejarlo así». Respuesta: «Corregirlo». Implementada en #424. Antecedentes: las revisiones de #419, #421 y #422 pidieron resolver el cambio de identidad en tiempo de ejecución antes del piloto; #419 lo reprodujo con datos sintéticos.

Comportamiento vigente (X41):

- `PublicTrackingShell` toma el token de la dirección que muestra el router (`usePathname`) y sólo en el navegador: en el servidor el shell no lo tiene y renderiza «Consultando tu envío…». Una navegación suave del App Router de `/track/A` a `/track/B` entrega B al hook. No se lee `window.location` al renderizar, porque el router escribe el historial al confirmar la nueva dirección.
- `use-public-tracking.ts` trata cada par `token` + `apiBaseUrl` como un enlace propio, con su propio ciclo: petición, polling, debounce, listeners y conexión de TrackingHub. Al cambiar el par, con o sin desmontaje, el primer render ya muestra el estado inicial del nuevo enlace (sin proyección, `lastUpdated`, vista ni estado de conexión del anterior) y el ciclo anterior se detiene. Una respuesta tardía, una callback o un `start()` de tiempo real, un temporizador o un poll del ciclo anterior no cambian el estado ni emiten telemetría. El `stop()` del 404 cierra sólo la conexión de su ciclo y nunca una abierta después. Un token `null` o mal formado muestra el not-found uniforme sin petición. Volver a renderizar con el mismo par no reinicia ni vuelve a pedir nada.
- Sin cambios: fail closed y 404 uniforme, la primera carga en StrictMode (X38), polling cada 30 s con pausa en `document.hidden`, un solo request activo, debounce de 250 ms, la telemetría (sin token ni base de la API) y el contrato público.

Lo que prueban las pruebas (sólo datos sintéticos):

- `use-public-tracking.test.ts`: cambio de token y de base sin desmontaje (también tras el doble montaje de StrictMode), regreso al primer enlace, token `null` sin desmontaje y desde el inicio, token desconocido, respuesta tardía del enlace anterior, `start()` tardío y callbacks de la conexión anterior, señal anterior después de que empezó el nuevo enlace, 404 anterior cuyo `stop()` termina después de que el nuevo enlace conectó, y controles con el mismo enlace (sin reinicio ni nueva petición, con y sin StrictMode). Diez de esas pruebas fallan con el hook anterior; las demás son controles que ya pasaban.
- `public-tracking-shell.test.ts`: el shell entrega al hook el token de la dirección del router, `null` ante rutas mal formadas, y en el render de servidor no tiene el token ni lo pone en el marcado.
- `PublicTrackingPwa` (`Soft_navigation_between_tracking_links_follows_the_address_without_leftovers`, Kestrel, Next de producción, Chromium y TrackingHub reales): con un segundo enlace sintético sembrado sólo en la base de esa clase, `window.next.router.push` pasa de A a B en el mismo documento. B se muestra sin nada de A desde el primer cambio de la página con la dirección de B, se pide B, B abre su conexión de TrackingHub y la de A se cierra. «Atrás» muestra A otra vez. Un enlace mal formado muestra el not-found uniforme sin petición, y uno desconocido recibe 404 de la API y el mismo not-found. Con el código anterior la prueba falla porque B nunca aparece. Con el shell nuevo y el hook anterior también falla, porque la página muestra la proyección de A con la dirección de B.
- «Atrás» y «Adelante» (`popstate`) cambian la dirección antes de que el router procese el evento. La misma prueba los recorre con un router lento: `router.refresh()` descarta la caché de atrás/adelante de Next, de modo que el router debe pedir de nuevo la página restaurada, y la prueba retiene esa petición RSC 1,5 s. Toma muestras de la dirección y de la vista en un listener de `popstate` registrado antes que el del router, en otro registrado después y en cada cuadro de animación. Resultado: antes del listener del router el documento todavía tiene el enlace anterior, pero dentro de la misma tarea, sin pintar. Ninguna muestra posterior, ni ningún cuadro pintado con la nueva dirección, muestra la proyección anterior: React 19 confirma en esa misma tarea la transición que el router inicia en `popstate`, el router actualiza su dirección sin esperar la página, y el shell toma el token de esa dirección. Por construcción, el lookup del nuevo enlace sale sólo después de esa confirmación, porque el hook recibe el token de la dirección del router. Control con el mismo enlace (un `push` que sólo agrega una query, más «Atrás» y «Adelante» con el router lento): B sigue en pantalla en cada cuadro, sin vista de carga ni nueva petición. Comprobación del detector: con un hook que conserva la vista anterior hasta que responde el nuevo enlace, la prueba falla en «Atrás». Esto prueba el comportamiento con Next 16.4.5 y React 19.2.7; si una versión futura confirmara esa navegación más tarde, la prueba lo detectaría.
- La misma prueba pide `/track/<token>` al servidor y comprueba que el marcado (sin los elementos `<script>`) es la vista de carga y no contiene el token. La carga RSC que Next incrusta en ese HTML para el router sí lo repite dos veces: la URL canónica de la petición (`c`) y la query que agrega el rewrite (`q`, `?token=`). Es comportamiento de Next para toda página del App Router, igual antes y después de X41, y no llega a los logs (`logging.incomingRequests` ignora `/track`).
- Riesgo aceptado (X42, 2026-12-29). Pregunta: «Desde antes de este cambio, la página de seguimiento manda el token del enlace dentro de sus datos internos (los que Next usa para navegar), tanto al abrirla como al navegar. Solo lo recibe quien ya tiene el enlace: esas respuestas no se guardan en caché, no quedan en los registros de la web, el modo sin conexión no las guarda y no se envían a otros sitios. Falta revisar el proxy de entrada de Azure y los registros de la API. ¿Qué hacemos antes del piloto?». Respuesta: «Aceptarlo y revisar Azure (Recommended)». Lo que ya se comprobó: `Cache-Control: no-store, private` en `/track/:path*` (`apps/web/next.config.ts`), `/track/*` solo por red en `apps/web/public/sw.js`, `logging.incomingRequests` ignora `/track`, la telemetría web no recibe el token y `Referrer-Policy: no-referrer`. Queda pendiente para el primer despliegue: comprobar que ni el proxy de entrada de Azure ni los registros de la API guardan la dirección con el token (`docs/operations/env-001-pilot/README.md` §9).

Regla de diseño que se mantiene (X40):

- `tracking-soft-navigation-policy.test.ts` (#421) sigue fallando si el código de `apps/web/src` navega sin recarga hacia `/track` con `next/link`, `next/form`, `useRouter` (`push`, `replace`, `prefetch`), `redirect`, `permanentRedirect`, `NextResponse.redirect` o `history.pushState`/`replaceState`. Mostrar, copiar o compartir la URL, y un `<a href>` que recarga la página, siguen permitidos. Su cobertura no cambia; sólo su explicación, que ya no dice que el hook sirva un enlace por montaje.
- La prueba no detecta URLs calculadas en tiempo de ejecución, métodos sobre objetos, componentes envoltorio que pasan su propia prop a `<Link>` ni un `redirects()` futuro en `next.config.ts`.
- Regla: los enlaces de seguimiento llegan desde fuera de la app (WhatsApp, un enlace copiado) y la página se abre con una carga completa. Toda navegación nueva hacia el seguimiento debe ser una carga completa de página y llevar una prueba de navegador. X41 corrige el comportamiento en tiempo de ejecución, pero no convierte esa navegación en un flujo admitido de la app.

## Riesgos, límites y rollback

- El bearer vive en URL/historial; ingress/CDN deben redactar paths.
- No existe distribución productiva. Rotar exige entregar el nuevo token por
  un canal futuro; el anterior no puede recuperarse.
- Invalidación REST es inmediata; en conexión activa está acotada a 60 s.
- Rate limiting es por instancia y Redis aún no participa.
- SignalR no sustituye REST. No hay GPS, ETA calculada, branding o soporte
  tenant-specific. Estados no mapeados fallan cerrado.
- GATE-001 sigue abierto: la página pública no muestra marca. El host del
  enlace (`paquetenvia.com`, PILOT-DOMAIN-PRODUCTION) y el destino por defecto
  del soporte en el piloto (`https://paquetenvia.com`, la página de inicio
  interna) no cambian con esta decisión.
- Issue #5 sigue abierto. GATE-007, GATE-010, GATE-013, GATE-014 y GATE-011
  siguen abiertos. ADR-032/033 no se implementaron.
- `pnpm audit` puede conservar advisories; se reporta el resultado real.

Fuera de alcance: OBS-001, OPS-001/002, TEN-003, PRC-002, FIN-001, INC-001,
NTF-001, email/SMS, portal, GPS, ETA, mapa, QR, analytics, push, tracking
offline, WAF, CDN, IaC y deployment.

Rollback:

1. Retirar entrada pública `/track`, deshabilitar `PublicTracking:Provider` y
   retirar CORS público.
2. Desplegar shell anterior e incrementar el cache name del rollback.
3. Revertir commits TRK-001.
4. Conservar filas históricas; para seguridad, revocar activos sin borrarlos.
5. Conservar orders, order_events, outbox, TrackingHub y auditoría.
6. No ejecutar DDL, eliminar `orders.public_tracking_tokens`, borrar caches
   ajenas o modificar datos DRV-002.
