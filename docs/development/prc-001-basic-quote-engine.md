# PRC-001: motor de cotizacion basico

PRC-001 implementa cotizaciones sinteticas, deterministas y aisladas por tenant. No habilita tarifas, cobertura ni cotizaciones comerciales reales. Los gates GEO y fiscales siguen abiertos.

## Arquitectura y dependencias

Pricing conserva cuatro capas:

- `Pricing.Domain` contiene dinero `long` en centavos, reglas, precedencia, tiers, invariantes y calculo puro. No referencia frameworks ni otros modulos.
- `Pricing.Application` publica comandos, resultados, errores estructurados e `IQuoteService`.
- `Pricing.Infrastructure` contiene `PricingDbContext`, PostgreSQL, idempotencia, snapshots, configuracion, la migracion de adopcion y la implementacion del servicio.
- `Pricing.Endpoints` hace binding HTTP, autorizacion, validacion superficial y mapeo de problemas.

La unica dependencia productiva hacia GEO-001 es `Pricing.Infrastructure -> Locations.Application`. El puerto estrecho `IQuoteLocationResolver` acepta la identidad interna, la organizacion activa, un `AddressInput`, una subclave y el rol origen/destino. Pricing no referencia `Locations.Domain`, `Locations.Infrastructure`, `Locations.Endpoints` ni `LocationsDbContext`. Endpoints reutiliza solamente los contratos publicos de tenant y autorizacion de Organizations.

`IdempotencyKeyPolicy` se movio sin cambiar sus limites (16 a 128 caracteres) a `Paqueteria.Application`, de modo que Locations y Pricing comparten una politica neutral.

## Resolucion geografica

Origen y destino requieren latitud y longitud; no existe geocodificacion de red. Locations usa los modos manual/mock de GEO-001, valida coordenadas, resuelve ciudad, service area y operating zone con PostGIS, da precedencia a zonas `EXCLUDED`, rechaza cobertura ausente o ambigua y protege la PII antes de persistir. El modo productivo permanece fail-closed cuando el protector autorizado no esta disponible.

Se crean o reutilizan dos ubicaciones tenant-scoped. Cada subclave es un SHA-256 estable de organizacion, clave de cotizacion, discriminador `ORIGIN`/`DESTINATION` y `created_at` de la reserva idempotente (correccion `PRC-001-DEF-002`), codificado sin PII y acotado a 71 caracteres. La reanudacion de una reserva pendiente reutiliza sus ubicaciones; los dos roles producen IDs distintos. Una reserva creada bajo la misma clave despues de la purga de OPS-003 recibe ubicaciones propias, con el mismo body o con otro, de modo que una clave reutilizada nunca adopta la direccion, el contacto ni las copias para avisos de una cotizacion anterior.

PRC-001 exige que ambos puntos pertenezcan a la misma ciudad. Si comparten service area, esta se persiste; si no, `service_area_id` queda `NULL` y solo puede aplicar una tarifa de ciudad. Una regla de operating zone solo aplica cuando ambos puntos comparten la misma zona, y una regla de service area solo cuando comparten la misma area. Nunca se toma arbitrariamente la geografia de uno de los extremos. Esta convencion same-city es reversible, local a PRC-001 y no normativa; no calcula distancia, ruta ni ETA.

## Evaluacion de tarifas

Una regla candidata debe pertenecer al tenant y ciudad activos, coincidir en tipo de servicio y tier, estar `ACTIVE`, vigente y ser espacialmente aplicable. Para reglas publicas la precedencia determinista es:

1. operating zone comun;
2. service area comun;
3. ciudad.

Dos reglas activas de igual especificidad fallan con 422 y emiten una senal tecnica sin PII. La ausencia de regla tambien falla con 422 y no crea quote ni registro idempotente.

Sin `client_account_id` se usa `OCCASIONAL`. Con cuenta, la proyeccion de `clients.client_accounts` es estrictamente de solo lectura y queda filtrada por tenant. Una cuenta activa con `private_tariff_id` usa exactamente esa regla y su tier; una cuenta ausente, inactiva, cross-tenant o sin tarifa privada falla con 422. No se inventan volumenes. Los tiers `BUSINESS_200_499` y `BUSINESS_500_PLUS` exigen `consolidated_route=true`.

El precio procede exclusivamente de `pricing.tariff_rules.amount_cents`. `Money` usa `long`, moneda fija `MXN` y operaciones checked:

Desde `GATE-011-VAT-INCLUDED-2026-09-29` (IVA incluido, igual para todas las organizaciones) la tarifa
es el total con IVA incluido y el desglose es aritmetica entera (`TariffTaxCalculator`, tasa 16 % = 1600
puntos base, redondeo half-up al centavo):

```text
total = amount_cents                                   (VAT_INCLUDED)
subtotal = floor((100 * total + 58) / 116)             = round_half_up(total / 1.16)
discount = 0
tax = total - subtotal
minimum_total_cents_snapshot = total
```

Ejemplos: 5200 -> 4483 + 717; 12000 -> 10345 + 1655; 6032 -> 5200 + 832. Con 16 % nunca hay empate de medio
centavo (`25 * total / 29` tiene denominador impar), asi que la regla de redondeo no altera ningun resultado.
`PLUS_VAT` conserva su aritmetica probada (`tax = floor((16 * subtotal + 50) / 100)`, `total = subtotal + tax`)
pero no es seleccionable.

## Version de politica de precios (PRC-POLICY-VERSION-PER-ORG)

Decision del owner (2026-09-28, literal: "Version por organizacion"): cada organizacion versiona su propia politica de precios en sus reglas, `pricing.tariff_rules.policy_version` (`text`, formato `^[A-Za-z0-9._-]{1,64}$`), y la sube cuando cambia sus tarifas. La cotizacion congela en `pricing.quotes.pricing_policy_version` la version de la regla que selecciono; la orden la copia sin cambios. No existe version global: la configuracion `Pricing:PricingPolicyVersion` se elimino y la API se niega a arrancar si sigue configurada.

La comprobacion ocurre despues de la seleccion por especificidad: una regla seleccionada sin version (solo posible en una instalacion actualizada cuyas reglas anteriores aun no se versionan) falla cerrado con 422 `NO_TARIFF_RULE` y una senal tecnica sin PII; nunca se sustituye por una regla menos especifica.

El flujo ejecutable solo acepta `VAT_INCLUDED` (GATE-011 resuelta, `GATE-011-VAT-INCLUDED-2026-09-29`). Una regla seleccionada `PLUS_VAT` o `EXEMPT` falla cerrado con `TaxModeBlocked`; nunca se sustituye por una regla menos especifica. Las cotizaciones y ordenes anteriores conservan sus montos congelados.

## Paquetes, snapshots y redaccion

Se requiere al menos un paquete. La descripcion es obligatoria y de hasta 250 caracteres; peso minimo 1 gramo; valor declarado no negativo; dimensiones opcionales pero positivas. No se crean `orders.package_items`.

Los tres snapshots JSON son deterministas:

- `request_snapshot_redacted` contiene solo IDs internos no sensibles, servicio, ruta consolidada, cantidad de paquetes e indicadores.
- `package_snapshot` contiene paquetes normalizados despues de la redaccion central AUD-001.
- `breakdown` contiene tipo de linea, rule ID, centavos, tier y tax mode.

No contienen direccion, referencias, contacto, telefono, ciphertext, headers, secretos ni claves. La cotizacion referencia las ubicaciones protegidas; no duplica su ciphertext. El SHA-256 `input_hash` se calcula sobre una serializacion canonica del request y no almacena el request original en la tabla idempotente.

### Telefono de contacto (ORD-PROHIBITED-GOODS-PHONE-MX-2026-10-02)

`origin.phone` y `destination.phone` son numeros de Mexico de 10 digitos (`QuotePhonePolicy`, en `Pricing.Application`). Solo se quitan el espacio ASCII y el guion ASCII; lo que queda deben ser exactamente diez digitos ASCII `0-9`, con un maximo de 32 caracteres de entrada. Se rechazan con `422` (antes de cualquier efecto) el prefijo `+52` o `52`, parentesis, puntos, tabuladores, espacios no ASCII, digitos no ASCII y letras: `667 123 4567` y `667-123-4567` son `6671234567`; `+52 667 123 4567` no es valido. El endpoint valida y el servicio vuelve a validar y normaliza antes de calcular `input_hash`, de modo que dos formas del mismo numero son la misma solicitud, y solo los diez digitos se protegen (ADP-001) y se guardan. El valor nunca se registra en logs ni aparece en respuestas o errores. `createLocation` (GEO-001) conserva su telefono opcional sin esta regla. La pantalla `/ops/orders/new` aplica la misma regla en el formulario y envia el numero normalizado.

## Idempotencia y expiracion

POST usa `platform.idempotency_keys` con scope `PRC-001:CREATE_QUOTE`. Desde la correccion `PRC-001-DEF-001`, la clave queda vinculada al SHA-256 canonico antes de cualquier llamada a Locations:

1. una transaccion Pricing corta adquiere el advisory lock de tenant, scope y key;
2. si no existe fila, inserta y confirma una reserva con hash, timestamps y expiracion, dejando `response_status`, `response_body` y `resource_id` en `NULL`;
3. si existe, compara el hash en tiempo constante;
4. un hash diferente produce 422 antes de geocoding, proteccion PII, PostGIS o creacion de ubicaciones;
5. una respuesta completada con el mismo hash se reproduce sin invocar Locations;
6. una reserva pendiente con el mismo hash permite reanudar y reutilizar las subclaves deterministas de Locations.

La reserva no contiene request original, direccion, referencias, contacto, telefono ni paquetes. Un fallo de cobertura, tarifa, tax mode, cancelacion u otra validacion posterior puede dejar la reserva incompleta; la aplicacion no la elimina ni cambia su hash; solo la purga de OPS-003 la borra, ya vencida y con mas de 72 horas. Esto impide que otro body adopte las ubicaciones creadas por el primer intento: mientras la reserva existe solo el mismo body llega a Locations, y una reserva creada despues de la purga usa otras subclaves (`PRC-001-DEF-002`). Si la reserva leida antes de resolver Locations ya no es la guardada al finalizar, la cotizacion falla cerrada con 503 y no se escribe.

Despues de resolver Locations, la transaccion final vuelve a adquirir el mismo advisory lock, exige la reserva, compara otra vez el hash y vuelve a comprobar si otro intento ya la completo. Si sigue pendiente, evalua la tarifa, inserta la quote y completa la misma fila mediante un `UPDATE` que debe afectar exactamente una fila. Quote y finalizacion confirman o revierten juntas. El `UPDATE` establece status 201, response seguro, `resource_id` y `expires_at = quote.expires_at`; nunca inserta una segunda fila.

La expiracion inicial es la vigencia configurada de quote mas un buffer derivado de tres command timeouts. Es posterior al instante de reserva y cubre la vigencia maxima esperada del flujo acotado. Al completar, se reemplaza por la expiracion efectiva de la quote. Mientras la fila existe, aunque haya vencido, la clave sigue vinculada a su hash. OPS-003 (`security.purge_expired_idempotency_keys`, Worker `OperationalCleanup:IdempotencyKeys`) purga las filas de todos los scopes, este incluido, completas o incompletas, cuando ya vencieron y tienen mas de 72 horas; desde entonces la misma clave crea una cotizacion nueva con ubicaciones propias (`PRC-001-DEF-002`).

Concurrencia del mismo hash genera una quote, dos ubicaciones y una fila. Con hashes distintos, el primer hash confirmado gana y los demas fallan antes de Locations. La clave puede repetirse en tenants diferentes porque la PK y el advisory lock incluyen organizacion; RLS impide replay cross-tenant.

`Pricing:QuoteLifetimeMinutes` es una vigencia operativa, positiva y acotada a 24 horas; no es normativa. `expires_at` se acota ademas por `active_to` de la regla. GET oculta con 404 uniforme cotizaciones inexistentes, cross-tenant, `EXPIRED`, `REVOKED` o vencidas. Una cotizacion `USED` sigue visible. No existe job de expiracion.

## Persistencia, RLS y migracion

`PricingDbContext` mapea de forma explicita `pricing.tariff_rules`, `pricing.quotes`, la proyeccion read-only de clientes y `platform.idempotency_keys`. Usa `bigint`, `uuid[]`, `jsonb`, `bytea`, timestamps UTC, filtros tenant y `ValueGeneratedNever`. El INSERT de quote envia todos los campos, incluido UUID y timestamps generados por la aplicacion, y no usa `RETURNING`.

La migracion no destructiva `20260722_AdoptCanonicalPricingBaseline` usa `platform.__ef_migrations_history_pricing`. Solo comprueba objetos, columnas, tipos, constraints e indices canonicos; no crea, altera ni elimina objetos.

`20260928000200_VersionPricingPolicyPerOrganization` (PRC-POLICY-VERSION-PER-ORG) adopta `policy_version` y su CHECK de formato en instalaciones nuevas (AI-06 ya los trae) y los crea en las existentes sin reescribir filas. Si ninguna regla carece de version, la columna queda `NOT NULL`; si no, queda nullable con `tariff_rules_policy_version_required CHECK (policy_version IS NOT NULL) NOT VALID`, que exige version en toda regla nueva o actualizada, y las reglas previas no se cotizan hasta que su organizacion les asigne version (segundo paso, `VALIDATE` y `SET NOT NULL`, en una migracion posterior). No se inventa una version legacy porque quedaria congelada en cotizaciones y ordenes como si fuera un hecho. El `Down` elimina la columna y sus constraints, y se niega (`PRC_POLICY_VERSION_DOWNGRADE_BLOCKED`) mientras alguna regla tenga version.

`20260928000300_StoreTariffPolicyVersionInMasterDataLoader` conecta el cargador de operador MDM-001: `security.load_master_data` guarda el `policy_version` de cada regla del archivo revisado y rechaza cambiar el de una regla guardada (`MDM001_TARIFF_POLICY_VERSION_IMMUTABLE`). El ejecutor recibe `SELECT` e `INSERT` sobre la columna (nunca `UPDATE`); la funcion se deriva del cuerpo publicado con ediciones revisadas que deben coincidir exactamente una vez. Su `Down` revoca los dos grants y restaura la funcion publicada. Pricing se ejecuta despues de Locations en el migrador. API y Worker no migran al arrancar, y Worker sigue sin conexion PostgreSQL.

Las tablas canonicas mantienen `ENABLE/FORCE RLS`; `paqueteria_app` y `paqueteria_worker` son `NOBYPASSRLS`. El contexto transaccional aplica actor, organizaciones y rol en cada intento, falla cerrado sin contexto y limpia conexiones pooled. Las pruebas Testcontainers cubren visibilidad y mutaciones cross-tenant; la capa transaccional compartida prueba rollback, cancelacion, retry y pooling sobre PostgreSQL 18/PostGIS.

## Configuracion

```json
{
  "Pricing": {
    "Provider": "Disabled",
    "QuoteLifetimeMinutes": 30,
    "CommandTimeoutSeconds": 30
  }
}
```

`Disabled` es el valor predeterminado y falla cerrado. `PostgreSql` exige vigencia mayor que cero y no mayor que 1440 minutos, y timeout positivo y acotado. La version de politica no es configuracion: viene de la regla de tarifa seleccionada. No hay seed, precio, poligono, IVA, secreto ni credencial en configuracion.

## Endpoints

- `POST /api/v1/quotes`: miembro activo, `X-Organization-Id`, `Idempotency-Key`; devuelve 201 o 422, y 401/403 para identidad/contexto/capability.
- `GET /api/v1/quotes/{quoteId}`: miembro activo y tenant; devuelve 200 o 404 uniforme, y 401/403 para identidad/contexto/capability.

No existe endpoint de lista ni CRUD de tarifas/clientes.

## Validacion

Desde la raiz:

```powershell
python .\docs\normative\v0.6\tools\validate_contracts.py
dotnet tool restore
dotnet restore --locked-mode
dotnet format Paqueteria.sln --verify-no-changes --no-restore
dotnet build Paqueteria.sln --configuration Debug --no-restore
dotnet test Paqueteria.sln --configuration Debug --no-build
dotnet test .\tests\Paqueteria.ContractTests\Paqueteria.ContractTests.csproj --filter "Category=PostgreSqlContract"
dotnet ef migrations list --project .\src\Modules\Pricing\Pricing.Infrastructure\Pricing.Infrastructure.csproj --startup-project .\src\Paqueteria.Api\Paqueteria.Api.csproj --context PricingDbContext
.\tools\database-baseline.ps1 Verify
```

La matriz completa tambien ejecuta Release con `CI=true`, cada suite por separado, web, Compose, auditoria de paquetes, hashes normativos y diff de la linea base.

## Riesgos y rollback

Riesgos residuales: cobertura y tarifas son sinteticas; no existe proveedor geografico real; la proteccion PII productiva debe configurarse; no hay politica fiscal aprobada; no existe seleccion por volumen, pricing inter-city ni expirador. Una operacion que exceda el buffer configurado puede dejar una reserva con `expires_at` pasado; su hash sigue siendo inmutable mientras la fila exista, y despues de la purga de OPS-003 la clave puede crear otra cotizacion, siempre con ubicaciones propias (`PRC-001-DEF-002`). Los gates GATE-003, GATE-007, GATE-010, GATE-011, GATE-014 y GATE-017 permanecen abiertos.

Rollback operativo:

1. cambiar `Pricing:Provider` a `Disabled` para detener nuevas cotizaciones de forma fail-closed;
2. revertir el commit correctivo y, si se requiere retirar PRC-001 completo, sus commits originales;
3. no ejecutar DDL inverso: la migracion de adopcion tiene `Down` intencionalmente vacio y no es propietaria del baseline; el `Down` de `VersionPricingPolicyPerOrganization` solo procede mientras ninguna regla tenga `policy_version`;
4. conservar quotes, ubicaciones, reservas idempotentes y auditoria existentes para investigacion y retencion conforme a politica; la aplicacion no borra reservas incompletas y solo la purga de OPS-003 elimina las vencidas con mas de 72 horas.

No se debe borrar ni alterar manualmente el baseline AI-06/AI-18.
