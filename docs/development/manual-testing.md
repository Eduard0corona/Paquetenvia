# Entorno integrado para pruebas manuales

Este flujo levanta la infraestructura existente de FND-002, aplica DBA-001,
crea exclusivamente datos sintéticos y ejecuta API, Worker y web como procesos
del host. Está diseñado para una sesión guiada de 10 a 15 minutos y no habilita
proveedores, credenciales ni datos reales.

## Requisitos y límites de seguridad

- SDK .NET `10.0.405`, Node `24.13.0`, pnpm `11.15.1`, PowerShell 7 y Docker.
- Windows: Docker Desktop con contenedores Linux (backend WSL2). El
  `.gitattributes` de la raíz impide que Git convierta los fines de línea de los
  dos archivos del baseline cuyo hash verifica `Bootstrap`
  (`docs/normative/v0.6/database/AI-06_SCHEMA.sql` y
  `AI-18_DATABASE_ROLE_MODEL.sql`). Para este flujo basta un `git clone` normal,
  aunque Git para Windows convierta por defecto (`core.autocrlf=true`). La regla
  no cubre el resto del paquete normativo: con esa conversión, los demás
  archivos de `docs/normative/v0.6/` (`.md`, `.yaml`, `.json`…) se extraen con
  CRLF y `validate_contracts.py` reporta hashes que no coinciden con
  `MANIFEST.json`. Quien vaya a ejecutar ese validador o a editar contratos debe
  clonar sin conversión:
  `git clone --config core.autocrlf=false <URL del repositorio>`. Un clon
  anterior al `.gitattributes` se corrige como indica la sección siguiente.
- Los puertos de API (`5080`), Worker (`5081`) y web (`3000`) son fijos;
  `Doctor` y `Start` fallan con un mensaje claro si otro programa los ocupa. Los
  de PostgreSQL, Redis, MinIO y Mailpit se cambian en `deploy/.env.local` (si aún
  no existe, créelo con `Copy-Item ./deploy/.env.example ./deploy/.env.local`);
  si cambia `MINIO_API_HOST_PORT`, cambie también `ProofStorage__ServiceUrl` y
  `ProofStorage__PublicPresignUrl`.
- `Authentication:Provider=Mock` sólo bajo `Development`.
- `IdentityBootstrap:Provider=PostgreSql`; roles, tenant y MFA no se aceptan
  desde headers arbitrarios.
- El portal `/dev` requiere simultáneamente `NODE_ENV=development` y
  `PAQUETERIA_DEV_PORTAL_ENABLED=true`; de otro modo responde 404.
- `.local/` contiene estado, PIDs, logs y secretos runtime locales ignorados.
  `PrintAccess` nunca muestra passwords de PostgreSQL, Redis o MinIO.
- Todo nombre, contacto, teléfono, dirección y objeto del seed es sintético.

### Clon de Windows anterior al `.gitattributes`

Un clon hecho con `core.autocrlf=true` antes de que existiera `.gitattributes`
conserva los dos SQL del baseline con CRLF aun después de actualizarse, y
`Doctor` se detiene con un mensaje que indica cómo volver a clonar. Ante
cualquier duda, un clon nuevo es lo más seguro. Para corregir el clon existente,
opere sólo sobre esas dos rutas exactas y revise primero que no tengan cambios
locales:

```powershell
$baseline = @(
  "docs/normative/v0.6/database/AI-06_SCHEMA.sql",
  "docs/normative/v0.6/database/AI-18_DATABASE_ROLE_MODEL.sql"
)
git status --short -- $baseline
git diff --cached --stat -- $baseline
git diff --ignore-cr-at-eol --stat -- $baseline
```

`git status` puede marcar los dos archivos como modificados sólo por los CRLF.
Las otras dos órdenes no deben imprimir nada: la primera muestra cambios
preparados (staged) y la segunda cambios de contenido sin preparar, sin contar
los fines de línea. Si alguna imprime algo, guarde la diferencia
(`git diff HEAD -- $baseline > baseline-local.patch`) y use un clon nuevo; el
baseline no se edita a mano. Si no imprimen nada, vuelva a extraer sólo esos dos
archivos y compruebe el resultado:

```powershell
Remove-Item -LiteralPath $baseline
git checkout -- $baseline
git ls-files --eol -- $baseline   # ambos con w/lf
pwsh ./tools/dev-platform.ps1 Doctor
dotnet run --project tools/Paqueteria.DatabaseMigrator -- verify   # Baseline v0.6: VERIFIED
```

## Recorrido de 10–15 minutos

Desde la raíz del repositorio:

```powershell
pwsh ./tools/dev-platform.ps1 Doctor
pwsh ./tools/dev-platform.ps1 Bootstrap
pwsh ./tools/dev-platform.ps1 Start
pwsh ./tools/dev-platform.ps1 Status
pwsh ./tools/dev-platform.ps1 PrintAccess
```

En un clon nuevo `Doctor` revisa `deploy/.env.example`, sin crear archivos.
`Bootstrap` es idempotente: sintetiza `deploy/.env.local` cuando falta, reutiliza
`tools/local-environment.ps1 Up`, espera healthchecks, crea una base de aplicación
local aislada del database de health de FND-002, aplica allí el baseline y las
migraciones oficiales, crea logins locales `NOINHERIT/NOBYPASSRLS` y ejecuta el
seeder con guardas de Development y opt-in explícito. También restaura las
dependencias fijadas y construye API/Worker secuencialmente antes de iniciarlos.
Ejecutarlo otra vez no crea duplicados.

Entornos locales creados antes de RTM-API-REALTIME-DISPATCHER-ROLE-2026-10-12:
vuelva a ejecutar `pwsh ./tools/dev-platform.ps1 Bootstrap` una vez después de
traer ese cambio. `Start` sólo hace bootstrap cuando falta el archivo de acceso,
así que en un entorno existente no crea el login `paqueteria_local_realtime` ni
aplica el paso `20261012000100_AddRealtimeDispatcherRole`; sin ellos
`/health/ready` reporta `realtime_outbox_dispatcher` Unhealthy y `Start` falla.

Un `deploy/.env.local` antiguo no se actualiza solo. Si le faltan variables que
API y Worker necesitan, `Doctor`, `Bootstrap` y `Start` se detienen e indican
cuáles copiar de `deploy/.env.example`. Si API, Worker o web terminan durante el
arranque, o su identidad no puede comprobarse, `Start` falla enseguida e indica
el proceso, el código de salida si se conoce y la ruta del log; la causa se lee en
ese archivo, que sólo contiene el último arranque. `-TimeoutSeconds` limita cada
espera por separado, no el arranque completo.

Abra `http://127.0.0.1:3000/dev`. Active primero **Synthetic dispatcher (MFA)**
y navegue a Operations. Después vuelva a `/dev`, cambie a **Synthetic own
driver** y abra Driver PWA. El cambio elimina ambas sesiones en memoria antes de
instalar la nueva; no guarda tokens. Por eso, recargar la página o escribir una
URL a mano pierde la sesión: navegue con los enlaces de la aplicación y, si la
pierde, vuelva a `/dev` y active el perfil otra vez.

Recorrido de una orden completa desde la interfaz:

1. Como despachador, **Nueva orden**: capture origen y destino sintéticos con
   latitud/longitud (por ejemplo `24.78`/`-107.42` y `24.79`/`-107.41`), un
   paquete, servicio **Mismo día**, **Calcular precio**, quién paga y las dos
   casillas de aceptación; **Crear y confirmar orden** la deja confirmada.
2. En el detalle de la orden (Tablero → **Abrir orden**): **Liberar para
   recolección** y, en **Asignar repartidor**, elija `DRV-…` con un costo, por
   ejemplo `45.00`.
3. Como conductor, en Driver PWA abra la parada (**Ver detalle**) y pulse
   **Llegué a recolección**. Para **Confirmar recolección** elija una foto
   (JPEG o PNG) y pulse **Usar esta foto**. Siga con **Iniciar traslado**,
   **Llegué al destino** y otra foto para **Confirmar entrega**. Al entregarse,
   la parada sale de la lista y la pantalla muestra «Parada no disponible»; el
   estado se confirma en Operations.
4. Como despachador, en el detalle de la orden **Ver enlace** muestra su enlace
   público de seguimiento. Ábralo en otra ventana: muestra la guía, el estado y
   el historial, sin datos de contacto.

`next dev` reescribe `apps/web/next-env.d.ts`; no lo incluya en un commit
(`git checkout -- apps/web/next-env.d.ts`).

Para crear una orden mediante contratos reales de API:

```powershell
pwsh ./tools/dev-platform.ps1 Scenario -Name FreshOrder
```

El escenario ejecuta `quote -> order`, publica `orders.created`, espera al Worker
y devuelve sólo `publicId`, estado, URL de Operations y resumen de notificaciones.
No imprime payloads. `PrintAccess` muestra además una muestra de tracking emitida
por el servicio interno existente para la orden entregada del seed.

Compruebe que la orden aparece en Operations sin recargar para observar la señal
realtime y que NTF-001 termina su notificación IN_APP. El seed deja un conductor
propio activo y elegible, áreas y tarifa deterministas. `FreshOrder` deja la
orden en borrador (`DRAFT`): en su detalle use **Confirmar orden** y **Liberar
para recolección** antes de asignarla. No salta la máquina de estados ni escribe
una orden funcional directamente en PostgreSQL. `ExternalOffer` y `ManualRoute`
ejercitan por API una oferta externa aceptada por el conductor externo sintético
(que no aparece en `/dev`) y una ruta manual visible en **Rutas**.

Como conductor, abra sus stops, active el modo offline del navegador, vuelva a
online y confirme la resincronización REST. Abra después la URL de tracking que
muestra `PrintAccess` y revise el historial entregado. La organización decoy no
debe aparecer en Operations ni Driver. Mailpit (`http://127.0.0.1:8025`) y MinIO
(`http://127.0.0.1:9001`) son sólo superficies auxiliares: revíselas cuando el
flujo ejercitado produzca correo u objetos de prueba.

Para revisar diagnósticos sin mostrar variables de entorno:

```powershell
pwsh ./tools/dev-platform.ps1 Logs
pwsh ./tools/dev-platform.ps1 Logs -Component Api
pwsh ./tools/dev-platform.ps1 Logs -Component Worker
pwsh ./tools/dev-platform.ps1 Logs -Component Web
```

Detenga sólo los procesos host, conservando contenedores, volúmenes y seed:

```powershell
pwsh ./tools/dev-platform.ps1 Stop
pwsh ./tools/dev-platform.ps1 Start
```

El segundo `Start` demuestra persistencia. Para borrar únicamente los recursos
Compose de este proyecto y `.local/`:

```powershell
pwsh ./tools/dev-platform.ps1 Reset
# automatización controlada:
pwsh ./tools/dev-platform.ps1 Reset -Force
```

`Reset` confirma antes de destruir, verifica propiedad mediante el reset de
FND-002 y no mata procesos por puerto.

## Datos deterministas

- Organización principal: `11111111-1111-1111-1111-111111111111`.
- Organización decoy: `33333333-3333-3333-3333-333333333333`.
- Dispatcher sintético con MFA: credential `local-dispatcher-mfa`.
- Conductor propio sintético: credential `active-driver`.
- Ciudad, área de servicio, zona, tarifa, documento y perfil de conductor con
  IDs estables.

El acceso a la organización decoy no se concede a los perfiles locales. Los
prerrequisitos privilegiados siguen el patrón OPS-001; quotes y orders se crean
por API para preservar RLS, idempotencia, auditoría y outbox.

## Pruebas automatizadas

La aceptación estática verifica las guardas, rechazo fuera de Development,
opt-in, allowlist de identidad, ausencia de PII aparente y que DevSeed no agregue
PackageReferences:

```powershell
pwsh ./tools/test-dev-platform.ps1
```

La aceptación integral limpia ejecuta dos bootstraps, arranque, healthchecks,
`FreshOrder`, stop/start con persistencia y reset acotado:

```powershell
pwsh ./tools/test-dev-platform.ps1 -Full
```

Foundation CI ejecuta la variante `-CI` dentro del job existente de
infraestructura; el workflow conserva sus 13 jobs.

## Limitaciones actuales

- No hay provider externo, entrega real, PII real, piloto, deployment ni go-live.
- El portal no sustituye `/login` ni es un mecanismo de autenticación productivo.
- Realtime usa backplane `InProcess`, adecuado sólo para este host local único.
- `FreshOrder` no inventa un endpoint para emitir tracking; la muestra estable
  del seed utiliza el servicio de aplicación interno existente.
- `Stop` conserva infraestructura; use `Reset` sólo cuando quiera eliminar los
  volúmenes locales del proyecto.
