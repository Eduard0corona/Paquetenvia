# DSP-001: elegibilidad de repartidor propio

DSP-001 incorpora el contrato interno que permitirá a Dispatch validar un
repartidor propio antes de asignarle trabajo. No publica rutas HTTP, no crea
asignaciones y no implementa telemetría. `driver_positions` permanece fuera del
mapeo y del alcance de este módulo.

## Superficie

El módulo Drivers sigue las capas canónicas:

- `Drivers.Domain`: perfiles, áreas de servicio, documentos y enums de contrato.
- `Drivers.Application`: comando, resultado, códigos de rechazo, puerto
  `IDriverEligibilityService` y política pura.
- `Drivers.Infrastructure`: EF Core, lectura PostgreSQL, configuración y
  proveedor Disabled.
- `Drivers.Endpoints`: ensamblado vacío para conservar la simetría de la
  solución; no registra operaciones.

Drivers es dueño exclusivamente de:

- `drivers.driver_profiles`
- `drivers.driver_service_areas`
- `drivers.driver_documents`

La migración `20260723_AdoptCanonicalDriversBaseline` sólo adopta y verifica esas
tres tablas, el índice canónico y sus políticas RLS. Usa
`platform.__ef_migrations_history_drivers`, no emite DDL de negocio y su `Down`
es intencionalmente vacío.

## Contrato de evaluación

El consumidor construye `EvaluateOwnDriverEligibilityCommand` con actor,
organización, repartidor, ciudad, área opcional, requisitos agregados de
paquetes y `EvaluatedAt`. El consumidor debe tomar `IClock.UtcNow` una sola vez
y pasar ese valor; la política nunca llama al reloj ni sustituye un timestamp
omitido por `UtcNow`.

La evaluación usa una conexión y una transacción PostgreSQL consistentes.
Dentro de cada intento de la estrategia de reintento aplica:

1. `app.current_user_id`;
2. `app.current_org_ids`;
3. `SET LOCAL ROLE paqueteria_app`;
4. lectura del perfil, identidad, membresía, área y documentos;
5. evaluación pura y commit.

Si RLS no deja ver el perfil, el resultado contiene únicamente
`DRIVER_UNAVAILABLE`, sin confirmar si el UUID existe. El resultado no contiene
metadata documental, claves de objeto, hashes, identidad ni otra PII.

Los rechazos se producen en orden estable:

1. disponibilidad;
2. tipo y estado del perfil;
3. usuario y membresía `DRIVER`;
4. ciudad;
5. área de servicio;
6. documentos;
7. capacidad.

Se reportan todos los códigos aplicables sin duplicados. Estados desconocidos,
políticas ausentes y valores no válidos fallan cerrados.

### Perfil y área

Un repartidor es candidato si el perfil visible pertenece a la organización
activa, es `OWN`, está `ACTIVE`, su usuario está `ACTIVE`, cuenta con una
membresía interna `DRIVER` `ACTIVE` en la misma organización y su ciudad base
coincide exactamente.

`ServiceAreaId=null` es válido y conserva la evaluación por ciudad. Cuando se
proporciona un UUID no vacío, debe existir una relación activa del repartidor y
el área debe pertenecer al mismo tenant, a la ciudad solicitada y estar activa.
DSP-001 no interpreta polígonos ni geocodifica.

### Documentos

La versión autoritativa por tipo es la fila más reciente por
`created_at DESC, id DESC`. Para cada tipo requerido:

- la fila más reciente debe existir y tener estado `VALID`;
- su evidencia debe ser verificable según `evidence_kind`
  (DRV-DOC-001-IN-PERSON-2026-11-02): una fila `FILE` necesita `object_key` no
  vacío y `sha256` de exactamente 32 bytes; una fila `IN_PERSON` (despacho vio
  el original, sin archivo) no debe tener ninguno de los dos; cualquier otro
  valor o forma mezclada es `DOCUMENT_HASH_INVALID`;
- `expires_at` debe ser estrictamente posterior a `EvaluatedAt`, salvo que el
  tipo esté declarado explícitamente como no expirable.

Una expiración exactamente igual a `EvaluatedAt` bloquea. Un documento anterior
válido no reemplaza a una versión más reciente revocada, rechazada o expirada.
Los seis lectores (este servicio, `assignDriver`, el selector, las ofertas
externas, las transiciones de orden y las rutas) leen `evidence_kind`. DSP-001
no carga, descarga, escanea ni conserva documentos; los registros en persona
los escribe DRV-DOC-001 (`docs/development/drv-doc-001-in-person-driver-documents.md`).

### Piloto sin documentos (DRV-DOC-PILOT-OWN-DRIVERS-2026-12-24)

Respuesta U1 del owner ("Sin documentos en piloto"): en el piloto con
repartidores propios de cada negocio la plataforma no exige ni registra
documentos y el negocio responde por su repartidor. La opción
`Drivers:Eligibility:WaiveDocumentsForBusinessOwnDrivers` (apagada por omisión;
encendida sólo en `deploy/azure/pilot/apps.settings.json`) la aplica así:

- Se omiten las revisiones de documentos (faltante, estado, evidencia y hash,
  vigencia) sólo si el `driver_type` guardado es `OWN` y el `organization_type`
  guardado de la organización del repartidor es `BUSINESS`, y sólo en
  `Evaluate` (camino OWN: este servicio, `assignDriver`, el selector, las rutas
  y las guardas de ORD-002). Los seis lectores leen `o.organization_type` de la
  misma fila que la versión de política (`DriverEligibilitySnapshot.OrganizationType`).
- `EvaluateExternal` (EXT-001) nunca omite documentos; tampoco un repartidor de
  la organización `PLATFORM` o de un `ALLY`, ni un tipo de organización
  desconocido (falla cerrado).
- Las demás revisiones siguen: tipo, estado, usuario, membresía, ciudad, área,
  capacidad y versión de política. Un tipo de vehículo sin lista configurada, o
  un `EvaluatedAt` vacío, sigue dando `DOCUMENT_POLICY_UNAVAILABLE`: las listas
  H3 siguen siendo obligatorias en la configuración.
- `DriverEligibilityResult.DocumentsWaived` dice si se omitieron; la línea de
  resultado de DSP-002 lo registra (`documents waived {DocumentsWaived}`). No
  hay campo nuevo en la API, ni cambio de auditoría o de datos.
- `DriverDocumentWaiverOptionsValidation` (Drivers.Infrastructure) impide el
  arranque con la opción encendida si `Drivers:Documents:Enabled` es `true` o si
  el host no es `PAQUETERIA_DEPLOYMENT_CLASS=PILOT_REAL_PEOPLE` ni sintético
  (`DEV_SYNTHETIC`, Development, Testing o DevSynthetic). La clase se lee de la
  configuración del host, que incluye las variables de entorno.

### Capacidad

`DriverCapacityRequirement` exige al menos un paquete, pesos positivos,
peso individual máximo no mayor que el total y, por cada paquete, sus tres
medidas tal como se capturaron (positivas cuando existan; una lista por paquete
que no coincide con la cantidad de paquetes es inválida). Las comparaciones usan
enteros (`int`/`long`) y no suman valores, por lo que no existe una operación
aritmética susceptible de overflow.

Cada vehículo debe configurar límites de cantidad, peso total, peso individual
y largo/ancho/alto. No hay cifras de producto hardcodeadas.

**Medidas ordenadas (DRV-ELIGIBILITY-SORTED-DIMENSIONS-2026-10-20, owner H4:
"Que el sistema las ordene").** El orden de las medidas no importa, ni en el
paquete ni en el límite. Antes de comparar, la política ordena de mayor a menor
las tres medidas de cada paquete y los tres límites del vehículo; un paquete
cabe si cada medida ordenada es menor o igual que el límite en el mismo lugar, y
la orden cabe si cabe cada uno de sus paquetes. Un paquete de 300 × 450 × 200 mm
capturado así cabe en un límite de 450 × 400 × 300 mm. El ordenamiento vive solo
en `DriverEligibilityPolicy`, que usan Dispatch (selector, `assignDriver`,
ofertas externas), Orders (`capacity_available`) y Routing (`addRouteStop`).

- Por eso cada lector pasa las medidas de cada paquete y ya no el máximo de
  cada campo entre paquetes: ese máximo junta lados de paquetes distintos
  (300 × 450 y 450 × 300 dan 450 × 450, que no cabe en 450 × 400 aunque cada
  paquete sí quepa girado), y tampoco dice qué paquete no trae medidas.
- Una medida que falta no se revisa: las medidas presentes, ordenadas, se
  comparan con los límites mayores (una con el mayor, dos con los dos mayores).
  Es exactamente "cabe girado en alguna posición" para las medidas capturadas.
- Códigos: una medida que no cabe da el código de su lugar en el orden: la
  mayor `PACKAGE_LENGTH_EXCEEDED`, la de en medio `PACKAGE_WIDTH_EXCEEDED` y la
  menor `PACKAGE_HEIGHT_EXCEEDED`, en ese orden fijo y sin duplicados aunque
  fallen varios paquetes. Para un paquete capturado de mayor a menor contra
  límites escritos de mayor a menor, los códigos son los mismos que antes.
- Si `RequireDimensions=true`, una medida nula produce el código de su campo
  (`length_mm` → `PACKAGE_LENGTH_EXCEEDED`, etc.), como antes, y ahora en
  cada paquete: antes una medida presente en otro paquete de la orden ocultaba
  la que faltaba.

## Configuración

La configuración base es segura y no habilita producto:

```json
{
  "Drivers": {
    "Provider": "Disabled",
    "CommandTimeoutSeconds": 30,
    "Eligibility": {
      "RequiredDocumentTypesByVehicleType": {},
      "NonExpiringDocumentTypes": [],
      "VehicleCapacity": {},
      "WaiveDocumentsForBusinessOwnDrivers": false
    }
  }
}
```

`Disabled` devuelve `DRIVER_UNAVAILABLE`. Para usar `PostgreSql` se requiere
`ConnectionStrings:Paqueteria` y políticas completas para `MOTORCYCLE`, `CAR`,
`VAN`, `BICYCLE` y `WALKER`. `ValidateOnStart` rechaza tipos desconocidos,
políticas incompletas, límites no positivos o un máximo individual superior al
total. Los valores de pruebas son sintéticos y no constituyen parámetros
operativos aprobados.

La versión de la política no es configuración (POLICY-VERSIONS-PER-ORG-2026-10-02): es la
`driver_eligibility_policy_version` de la organización del repartidor, que cada lectura del snapshot trae
junto al perfil (`organizations.organizations`, empezando en `piloto-2026-10-v1`). `Drivers:Eligibility:PolicyVersion`
ya no existe y la API no arranca si sigue configurada. Una versión ausente o mal formada falla de forma
ruidosa y no se asigna nada.

Ejemplo exclusivamente sintético de una entrada:

```json
{
  "MaximumPackageCount": 2,
  "MaximumTotalWeightGrams": 2000,
  "MaximumSinglePackageWeightGrams": 1000,
  "MaximumLengthMillimeters": 300,
  "MaximumWidthMillimeters": 200,
  "MaximumHeightMillimeters": 150,
  "RequireDimensions": true
}
```

## Operación y observabilidad

La API registra el servicio, pero no lo expone directamente. API y Worker nunca
aplican migraciones. La adopción se ejecuta únicamente mediante
`Paqueteria.DatabaseMigrator`, después de Identity, Organizations y Locations:

```powershell
pwsh .\tools\database-baseline.ps1 Verify
pwsh .\tools\database-baseline.ps1 Plan -ConnectionEnvironment PAQUETERIA_DEPLOYMENT_DB
pwsh .\tools\database-baseline.ps1 Apply -ConnectionEnvironment PAQUETERIA_DEPLOYMENT_DB -ConfirmInitialBaseline
pwsh .\tools\database-baseline.ps1 Assert -ConnectionEnvironment PAQUETERIA_DEPLOYMENT_DB
```

Una operación debe registrar solamente identificadores técnicos ya permitidos,
versión de política, latencia, elegibilidad y códigos de rechazo. Nunca debe
registrar `object_key`, hashes, datos de identidad ni contenido documental.

## Validación

```powershell
dotnet restore --locked-mode
dotnet build --no-restore
dotnet test .\tests\Paqueteria.UnitTests\Paqueteria.UnitTests.csproj --no-build
dotnet test .\tests\Paqueteria.ArchitectureTests\Paqueteria.ArchitectureTests.csproj --no-build
dotnet test .\tests\Paqueteria.ContractTests\Paqueteria.ContractTests.csproj --no-build
python .\docs\normative\v0.6\tools\validate_contracts.py
git diff --exit-code -- docs/normative/v0.6
```

Los contratos PostgreSQL usan Testcontainers y prueban adopción sin pendientes,
RLS forzado, rol `NOBYPASSRLS`, contexto vacío, acceso extranjero, mutaciones
cross-tenant, reutilización de pool, cancelación, documentos más recientes y
evaluación elegible.

## Riesgos, gates y rollback

GATE-007 sigue bloqueando documentos reales, retención/ARCO y decisiones de
privacidad. GATE-010 sigue bloqueando reglas geográficas y SLA reales. El issue
#5 y los gates no se cierran con DSP-001.

Rollback operativo:

1. establecer `Drivers:Provider=Disabled`;
2. desplegar la configuración y verificar que toda evaluación devuelva
   `DRIVER_UNAVAILABLE`;
3. revertir los tres commits de DSP-001 si se necesita retirar el código;
4. conservar las tres tablas canónicas y sus datos.

No se eliminan tablas, índices, políticas, historiales ni datos. La migración de
adopción no tiene rollback destructivo.
