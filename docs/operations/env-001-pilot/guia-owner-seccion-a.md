# Guía Sección A: preparar Azure y GitHub para el primer despliegue del piloto (ENV-001)

Para: el owner de Paquetenvia (desarrollador C#, sin experiencia previa en Azure).
Base: rama `origin/development` (2026-10-03). Fuentes principales:

- `docs/operations/env-001-pilot/bootstrap.md` (pasos únicos del owner)
- `docs/operations/env-001-pilot/README.md` (§4 secretos, §6.1 primer despliegue, §6.6 secretos del owner)
- `.github/workflows/deploy-azure-pilot.yml` (el workflow que despliega)
- `tools/azr-001/env001_pilot_guards.py` (validadores que detienen el deploy)
- `deploy/azure/pilot/*.bicep`, `apps.settings.json`, `observability.parameters.json`, `web.parameters.json`,
  `kv-firewall.sh`

Convenciones:
- `<ASI>` = valor que solo tú conoces. Nunca pegues un secreto real en un archivo, issue, PR ni chat.
- **Pregunta abierta** = algo que el repo no deja claro. No lo adivines; decídelo y regístralo.
- Los comandos `az` se corren en **Azure Cloud Shell (bash)** con una cuenta que sea **Owner de la
  suscripción** (bootstrap.md, introducción). Los comandos `gh` se corren en tu máquina con el GitHub CLI
  real (`gh auth login` primero).

> **Correo de Azure Communication Services (sección 8): no hace falta para arrancar el piloto.** La fecha que daba
> esta guía para crear sus recursos, el 23 de octubre de 2026, ya pasó. Por `GATE-004-PILOT-MANUAL-SHARE-2026-12-11`
> el piloto arranca sin avisos automáticos: el negocio manda la liga de seguimiento desde su propio WhatsApp. ACS solo
> sirve para los avisos automáticos por correo, que siguen apagados; el paso a WhatsApp automático lo revisas el 15 de
> febrero de 2027. No depende del despliegue.

---

## Resumen: qué detiene el deploy y cuándo

| Bloqueo | Quién lo revisa | En qué momento | Paso de esta guía |
|---|---|---|---|
| `apps.settings.json` con `OWNER_DECISION_REQUIRED` o sin las reglas de elegibilidad de repartidores (documentos y capacidad por tipo de vehículo) | `env001_pilot_guards.py settings-check` (job `provenance`) | Antes de tocar Azure | 0.2 |
| `observability.parameters.json` con `OWNER_DECISION_REQUIRED` o correo inválido | `observability-check` (job `provenance` y Stage 5) | Antes de tocar Azure | 6 |
| `web.parameters.json` con `OWNER_DECISION_REQUIRED`, versión inválida (términos / aviso de privacidad) o URL del aviso inválida | `web-check` (job `provenance` y Stage 4) | Antes de tocar Azure | 6.1 |
| SHA no certificado 13/13 por Foundation CI en `main`, o workflow no lanzado desde `main` | `azr001_static_guards.py deploy-gate` | Antes de tocar Azure | 7 |
| Variables del environment faltantes o con formato inválido | Paso "Validate inputs and environment variables" (job `deploy`) | Antes del login en Azure | 3 |
| `PILOT_GATE_007_DECISION` / `PILOT_GATE_012_DECISION` sin una fila válida en `decision-log.md` | `env001_pilot_guards.py gate-decision` | Antes del login en Azure | 0.1 y 3 |
| `PILOT_POSTGRES_SERVER_NAME` con un nombre inválido | `env001_pilot_guards.py postgres-server-name` | Antes del login en Azure | 3 y 7.7 |
| `PILOT_POSTGRES_SERVER_NAME` con un servidor que no existe o que la plantilla no puede tomar | Paso "Check the PostgreSQL server to adopt" | Tras el login, antes de tocar nada | 7.7 |
| Grupo de recursos inexistente o fuera de `mexicocentral` | Paso "Verify subscription, resource group and region" | Tras el login | 1 |
| Rol custom `Paquetenvia Pilot Blob Tag Reader` inexistente | Paso "Prepare platform parameters" | Tras Stage 1 | 2.4 |
| Faltan en Key Vault `authcenter-paquetenvia-client-secret`, `google-maps-api-key`, `public-tracking-link-key` o `paquetenvia-telemetry-pseudonym-key-1` | Paso de secretos de la ventana 2 | Tras Stage 2 (la bóveda ya existe) | 5 |

Consecuencia práctica: **el primer run siempre falla a propósito** al llegar a los secretos del owner,
porque la bóveda la crea ese mismo run (README §6.1 paso 6). Es lo esperado.

---

## 0. Requisitos previos que no son de Azure (bloquean igual)

### 0.1 Decisiones GATE-007 y GATE-012 en `decision-log.md`

El workflow exige que `PILOT_GATE_007_DECISION` y `PILOT_GATE_012_DECISION` sean, cada uno, el ID de
**exactamente una** fila de la tabla de `docs/normative/v0.6/decision-log.md` (en el SHA desplegado),
con ID que empiece por `GATE-007-` / `GATE-012-` y columna Type exactamente `Gate resolution` o
`Gate scoping` (README §1; `env001_pilot_guards.py`, `validate_gate_decision`).

- GATE-012: ya existe `GATE-012-PILOT-SCOPE` (Type `Gate scoping`, 2026-09-28). Úsala tal cual.
- GATE-007: ya existe `GATE-007-PRIVACY-NOTICE-2026-12-11` (Type `Gate resolution`, 2026-12-11): aprobaste el aviso
  de privacidad `docs/legal/aviso-de-privacidad.md`, versión 2026-12-11. Úsala tal cual:
  `env001_pilot_guards.py gate-decision --gate 007 --decision-id GATE-007-PRIVACY-NOTICE-2026-12-11` imprime
  `ENV001_GATE_007=PASS GATE-007-PRIVACY-NOTICE-2026-12-11`. `GATE-007-PRIVACY-DRAFT` (Type `Legal process decision`)
  queda en el decision log como historia y el validador la rechaza; también rechaza
  `GATE-007-DRIVER-PROFILES-2026-12-24`, que no es una resolución.
- Perfiles de repartidor: por tu respuesta U2 (`GATE-007-DRIVER-PROFILES-2026-12-24`), el aviso aprobado cuenta como
  GATE-007 cerrado para que el personal de la plataforma cargue el perfil del repartidor (negocio, ciudad, tipo de
  vehículo y estado). Al cargarlos usas `master-data-gate ... --gate-007-closed` y `--allow-real-driver-profiles`; cada
  repartidor va con su `sub` de AuthCenter y ya debe ser un usuario ACTIVE con membresía DRIVER ACTIVE de la
  organización (README §6.8, en inglés).

> **Antes de datos reales:** llena en el aviso tus datos de responsable (nombre o razón social, domicilio y correo de
> privacidad) y su URL, publícalo en esa URL, pon `2026-12-11` como versión del aviso (`PAQUETERIA_PRIVACY_VERSION`) y
> esa URL en `webPrivacyNoticeUrl` (`PAQUETERIA_PRIVACY_NOTICE_URL`), los dos en el paso 6.1. La página de seguimiento
> ya enlaza al aviso con «Aviso de privacidad» (TRK-PRIVACY-NOTICE-LINK-2026-12-24). El aviso deja apagados la
> ubicación del repartidor (DRV-003), sus documentos (DRV-DOC-001), las llamadas enmascaradas (VOICE-001), los avisos
> al destinatario (NTF) y la geocodificación con un proveedor: encender cualquiera exige una versión nueva del aviso y
> su propia fila en el decision log.

### 0.2 Valores de negocio en `deploy/azure/pilot/apps.settings.json`

Las versiones de política ya no bloquean: el PR #174 implementó tu decisión del 2 de octubre (versión por
empresa, iniciando con `piloto-2026-10-v1`), quitó `Dispatch__AssignmentPolicyVersion` y
`Drivers__Eligibility__PolicyVersion` del archivo, las versiones viven en cada organización y el guard
rechaza esos nombres si reaparecen.

**Reglas de elegibilidad de repartidores: ya están en el archivo** (tu decisión del 20 de octubre: G4 "Sí,
propónmelos (Recommended)", H2 "Aprobar la tabla (Recommended)" y H3 "Aprobar la lista (Recommended)";
`GATE-010-VEHICLE-ELIGIBILITY-PILOT-2026-10-20`). La API corre con `Drivers__Provider=PostgreSql` y
`Routing__Provider=PostgreSql` y no arranca sin ellas; con el archivo actual arranca y `settings-check` imprime
`ENV001_SETTINGS=PASS`. Los límites son por pedido:

| Tipo | Paquetes | Peso total | Paquete más pesado | Largo × ancho × alto | Medidas obligatorias | Documentos |
|---|---|---|---|---|---|---|
| `MOTORCYCLE` (moto) | 5 | 20 kg | 10 kg | 40 × 40 × 35 cm | no | INE (`IDENTITY`), licencia, tarjeta de circulación y seguro |
| `CAR` (auto) | 10 | 100 kg | 20 kg | 90 × 80 × 60 cm | no | INE, licencia, tarjeta de circulación y seguro |
| `VAN` (van) | 20 | 400 kg | 20 kg | 200 × 120 × 120 cm | no | INE, licencia, tarjeta de circulación y seguro |
| `BICYCLE` (bici) | 3 | 10 kg | 10 kg | 45 × 40 × 30 cm | no | INE |
| `WALKER` (a pie) | 2 | 5 kg | 5 kg | 45 × 40 × 30 cm | no | INE |

- **En el piloto los repartidores no necesitan documentos (DRV-DOC-PILOT-OWN-DRIVERS-2026-12-24).** Decidiste
  (respuesta U1, 2026-12-24, "Sin documentos en piloto") que en el piloto con repartidores propios de cada negocio la
  plataforma no exige ni registra documentos y el negocio responde por su repartidor. El archivo trae
  `Drivers__Eligibility__WaiveDocumentsForBusinessOwnDrivers=true`: despacho deja de revisar los documentos (faltante,
  estado, evidencia, vigencia) solo para un repartidor OWN de una organización `BUSINESS`, así que
  `REQUIRED_DOCUMENT_MISSING` ya no frena a los repartidores del piloto; estado, usuario, membresía DRIVER, ciudad, zona
  y capacidad se siguen revisando. Un repartidor de la organización de la plataforma (PLATFORM) o de un aliado (ALLY),
  un repartidor EXTERNAL y las ofertas externas (EXT-001) siguen necesitando todos los documentos de la tabla, que se
  queda como la aprobaste. La API no arranca con esa opción si `Drivers:Documents:Enabled` está encendido o fuera de
  `PAQUETERIA_DEPLOYMENT_CLASS=PILOT_REAL_PEOPLE`. El aviso de privacidad no cambia.
- **El registro de documentos sigue apagado.** La tarea DRV-DOC-001 (tu decisión DRV-DOC-001-IN-PERSON-2026-11-02:
  despacho registra en persona, sin fotos ni copias) queda apagada en el piloto: el aviso aprobado
  (`GATE-007-PRIVACY-NOTICE-2026-12-11`) no recaba documentos del repartidor, y encenderla exige una versión nueva del
  aviso, su propia fila y apagar la opción de arriba.
- **Pickup cuenta como `VAN` y bici de carga como `BICYCLE`** (H2); no hay otros tipos de vehículo.
- **Para operación: los límites se aplican a cada pedido.** Cada pedido se compara solo, con todos sus paquetes;
  nadie suma los pedidos que ya lleva un repartidor ni los de una ruta. Despacho decide cuántos pedidos lleva cada
  quien. La cotización no revisa ningún vehículo: un pedido más grande que la fila `VAN` se crea, pero nadie lo puede
  tomar.
- Todos los documentos llevan fecha de vencimiento (no hay `NonExpiringDocumentTypes`); a una licencia permanente de
  Sinaloa se le pone como fecha de revisión el día de revisión + 12 meses (tu respuesta Y5, "Cada año"). Sin
  antecedentes penales (`BACKGROUND_CHECK`) por ahora: H3 lo dejó para GATE-007 y GATE-008, y el aviso aprobado no
  recaba documentos del repartidor, así que pedirlos exige una versión nueva del aviso y su propia fila.
- Los números de paquetes de moto, auto, bici y a pie, y el peso y tamaño a pie, son supuestos sin fuente; se ajustan
  después con la operación real. El seguro es política tuya (GATE-009 sigue abierto); si contratas una póliza de
  flotilla se quita.
- GATE-010 sigue abierto (zonas, horarios, artículos prohibidos, SLA); esto solo cubre las reglas por vehículo.

Si después cambias un valor, es otra decisión y un PR al mismo archivo. El guard sigue deteniendo el deploy si
falta alguna regla, con `STOP_FOR_OWNER_DECISION: driver eligibility rules for vehicle type <TIPO> are missing: ...`
y el nombre de cada valor que falta. El formato, para cada tipo de vehículo (`MOTORCYCLE`, `CAR`, `VAN`, `BICYCLE`,
`WALKER`):

- **Documentos:** `Drivers__Eligibility__RequiredDocumentTypesByVehicleType__<TIPO>__0`, `__1`, …: al menos
  uno, cada uno de `IDENTITY`, `DRIVER_LICENSE`, `VEHICLE_CARD`, `INSURANCE`, `BACKGROUND_CHECK` u `OTHER`.
- **Capacidad:** `Drivers__Eligibility__VehicleCapacity__<TIPO>__MaximumPackageCount`,
  `__MaximumTotalWeightGrams`, `__MaximumSinglePackageWeightGrams` (no mayor que el total),
  `__MaximumLengthMillimeters`, `__MaximumWidthMillimeters` y `__MaximumHeightMillimeters`: enteros mayores
  que cero, solo dígitos. El orden de largo, ancho y alto no importa: antes de comparar, el sistema ordena de
  mayor a menor los tres límites y las tres medidas de cada paquete, así que despacho puede capturarlas en
  cualquier orden.
- **Opcionales:** `Drivers__Eligibility__VehicleCapacity__<TIPO>__RequireDimensions` (`true` rechaza paquetes
  sin medidas; `false` si no lo pones), `Drivers__Eligibility__NonExpiringDocumentTypes__<n>` (documentos que
  no vencen; los demás necesitan una fecha de vencimiento vigente) y
  `Drivers__Eligibility__WaiveDocumentsForBusinessOwnDrivers` (`true` o `false`, una sola vez, no por tipo de
  vehículo; `false` si no lo pones): la opción del piloto sin documentos de arriba.

No hay valores por defecto: son reglas de negocio tuyas y el repo no las inventa. Van por PR → `development`
→ `main` como cualquier cambio del archivo (README §4, "Driver eligibility rules"). Sin este alto, un deploy
fallaría solo después de Stage 4, en la comprobación de revisiones (la revisión nueva de la API nunca queda lista,
README §6.1 paso 5), con la revisión anterior, si la hay, todavía sirviendo.

> **Versiones de términos y aviso de privacidad y URL del aviso (bloquea el deploy):** `PAQUETERIA_TERMS_VERSION`,
> `PAQUETERIA_PRIVACY_VERSION` y `PAQUETERIA_PRIVACY_NOTICE_URL` del contenedor web ya están cableados en `apps.bicep`.
> Sus valores van en `deploy/azure/pilot/web.parameters.json`, que hoy tiene `OWNER_DECISION_REQUIRED` en los tres. El
> deploy se detiene hasta que los llenes (paso 6.1; README §4, "Accepted terms and privacy versions" y "Privacy notice
> link on public tracking").

---

## 1. Grupo de recursos

Fuente: `bootstrap.md` §0–§2. El workflow fija la región `mexicocentral` (`env.PILOT_REGION`) y rechaza
cualquier otra.

```bash
# Cloud Shell (bash), como Owner de la suscripción
az account set --subscription "<NOMBRE_O_ID_DE_SUSCRIPCION>"
SUBSCRIPTION_ID="$(az account show --query id -o tsv)"
TENANT_ID="$(az account show --query tenantId -o tsv)"
RG="rg-pv-pilot"
LOCATION="mexicocentral"
GITHUB_REPO="Eduard0corona/Paquetenvia"
GITHUB_ENVIRONMENT="azure-pilot"
RG_ID="/subscriptions/${SUBSCRIPTION_ID}/resourceGroups/${RG}"

# 1.a Registrar proveedores (una vez por suscripción; tarda unos minutos)
for ns in Microsoft.App Microsoft.ContainerRegistry Microsoft.DBforPostgreSQL Microsoft.KeyVault \
          Microsoft.Network Microsoft.OperationalInsights Microsoft.Storage Microsoft.Security \
          Microsoft.ManagedIdentity Microsoft.Consumption Microsoft.EventGrid Microsoft.Insights; do
  az provider register --namespace "$ns" --wait
done

# 1.b Crear el grupo de recursos
az group create --name "$RG" --location "$LOCATION" \
  --tags project=Paquetenvia environment=PILOT contract=ENV-001 dataClassification=REAL_PEOPLE
```

Guarda las variables de la sesión: los pasos siguientes las reutilizan. Si Cloud Shell se reinicia,
vuelve a ejecutar el bloque de variables.

---

## 2. App registration, service principal, credencial federada OIDC y roles

Fuente: `bootstrap.md` §3–§5. No se crea ningún client secret y nada de credenciales se guarda en
GitHub.

### 2.1 App registration y service principal

```bash
APP_ID="$(az ad app create --display-name "paquetenvia-pilot-deployer" --query appId -o tsv)"
az ad sp create --id "$APP_ID" --output none
SP_OBJECT_ID="$(az ad sp show --id "$APP_ID" --query id -o tsv)"
echo "APP_ID=$APP_ID"   # lo necesitarás en el paso 3 (no es secreto)
```

### 2.2 Credencial federada (OIDC)

El job `deploy` declara `environment: azure-pilot`, así que el token de GitHub lleva el subject de
**environment**, no de rama. El subject exacto es:

```
repo:Eduard0corona/Paquetenvia:environment:azure-pilot
```

No hace falta una credencial con subject de rama (`ref:refs/heads/main`): la restricción a `main` la
pone la regla de ramas del environment (paso 3) y el `deploy-gate` (`CONTROL_PLANE_REF = refs/heads/main`).
El job `provenance` no inicia sesión en Azure.

```bash
cat > /tmp/env001-federated.json <<EOF
{
  "name": "github-${GITHUB_ENVIRONMENT}",
  "issuer": "https://token.actions.githubusercontent.com",
  "subject": "repo:${GITHUB_REPO}:environment:${GITHUB_ENVIRONMENT}",
  "audiences": ["api://AzureADTokenExchange"],
  "description": "Paquetenvia ENV-001 pilot deployment workflow (GitHub Environment azure-pilot only)"
}
EOF
az ad app federated-credential create --id "$APP_ID" --parameters /tmp/env001-federated.json
rm /tmp/env001-federated.json
```

El subject distingue mayúsculas: debe coincidir con el dueño y el nombre del repo tal como los muestra
GitHub.

### 2.3 Rol custom de lectura de tags de blob (mínimo privilegio)

El Worker lee el veredicto de Defender for Storage (un index tag del blob). Ningún rol integrado da
`tags/read` sin `tags/write`, así que se crea uno, asignable solo dentro del grupo.

```bash
cat > /tmp/env001-tag-reader.json <<EOF
{
  "Name": "Paquetenvia Pilot Blob Tag Reader",
  "Description": "Read blob index tags (Defender for Storage malware verdict). ENV-001 / ADP-001.",
  "Actions": [],
  "NotActions": [],
  "DataActions": ["Microsoft.Storage/storageAccounts/blobServices/containers/blobs/tags/read"],
  "NotDataActions": [],
  "AssignableScopes": ["${RG_ID}"]
}
EOF
az role definition create --role-definition /tmp/env001-tag-reader.json --output none
rm /tmp/env001-tag-reader.json
TAG_READER_ID="$(az role definition list --custom-role-only true \
  --name "Paquetenvia Pilot Blob Tag Reader" --scope "$RG_ID" --query "[0].name" -o tsv)"
echo "$TAG_READER_ID"   # debe imprimir un GUID; si sale vacío, espera 1-2 minutos y repite
```

El nombre debe ser exactamente `Paquetenvia Pilot Blob Tag Reader`: el workflow lo busca así
(`env.BLOB_TAG_READER_ROLE`).

### 2.4 Roles del deployer (solo a nivel del grupo de recursos)

- **Contributor** sobre `rg-pv-pilot`.
- **Role Based Access Control Administrator** sobre `rg-pv-pilot`, con una condición ABAC que solo le
  deja asignar/quitar 7 roles: AcrPull, Storage Blob Data Contributor, Storage Blob Delegator,
  Key Vault Secrets User, Key Vault Secrets Officer, Key Vault Crypto Service Encryption User y el
  rol custom. Así nunca puede conceder Owner, Contributor, User Access Administrator ni
  Storage Blob Data Owner.

```bash
az role assignment create --assignee-object-id "$SP_OBJECT_ID" --assignee-principal-type ServicePrincipal \
  --role "Contributor" --scope "$RG_ID" --output none

ALLOWED="7f951dda-4ed3-4680-a7ca-43fe172d538d, ba92f5b4-2d11-453d-a403-e96b0029c9fe, db58b8e5-c6ad-4a2a-8342-4190687cbf4a, 4633458b-17de-408a-b874-0445c86b69e6, b86a8fe4-44ce-4948-aee5-eccb2c155cd7, e147488a-f6f5-4113-8e2d-b22465e65bf6, ${TAG_READER_ID}"
CONDITION="((!(ActionMatches{'Microsoft.Authorization/roleAssignments/write'})) OR (@Request[Microsoft.Authorization/roleAssignments:RoleDefinitionId] ForAnyOfAnyValues:GuidEquals {${ALLOWED}})) AND ((!(ActionMatches{'Microsoft.Authorization/roleAssignments/delete'})) OR (@Resource[Microsoft.Authorization/roleAssignments:RoleDefinitionId] ForAnyOfAnyValues:GuidEquals {${ALLOWED}}))"
az role assignment create --assignee-object-id "$SP_OBJECT_ID" --assignee-principal-type ServicePrincipal \
  --role "Role Based Access Control Administrator" --scope "$RG_ID" \
  --condition "$CONDITION" --condition-version "2.0" --output none
```

No asignes nada a nivel de suscripción. *Key Vault Secrets Officer* sobre la bóveda se lo dan las
propias plantillas (`security.bicep`, vía `deployer()`); el deployer nunca recibe un rol cripto.

### 2.5 Verificación del bootstrap (bootstrap.md §7)

```bash
az group show -n "$RG" --query location -o tsv                      # mexicocentral
az ad app federated-credential list --id "$APP_ID" --query "[].subject" -o tsv
# repo:Eduard0corona/Paquetenvia:environment:azure-pilot
az role assignment list --assignee "$SP_OBJECT_ID" --all \
  --query "[].{role:roleDefinitionName,scope:scope,condition:condition!=null}" -o table
# Dos filas, ambas con scope .../resourceGroups/rg-pv-pilot; la de RBAC Administrator con condition=True
```

---

## 3. GitHub Environment `azure-pilot`

Fuente: `bootstrap.md` §6 y el bloque `env:` del job `deploy` en `deploy-azure-pilot.yml`.

**No hay ningún GitHub secret.** El workflow solo lee **variables del environment** (`vars.*`), y
ninguna es sensible.

### 3.1 Crear el environment y sus reglas (interfaz web, recomendado)

GitHub → repo `Eduard0corona/Paquetenvia` → *Settings → Environments → New environment* →
nombre exacto `azure-pilot`. Luego:

- **Required reviewers:** tú (el owner). Cada run se pausa hasta que lo apruebes.
- **Deployment branches and tags:** *Selected branches and tags* → agregar regla de rama `main`.

> **Pregunta abierta:** el repo no dice si marcar *Prevent self-review*. Si eres el único revisor y lo
> marcas, no podrás aprobar tus propios runs. Lo seguro con un solo owner es dejarlo desmarcado.

### 3.2 Variables del environment (no "repository variables")

En la misma pantalla del environment → *Environment variables → Add variable*:

| Variable | Obligatoria | Valor | Validación en el workflow |
|---|---|---|---|
| `AZURE_CLIENT_ID` | Sí | `$APP_ID` del paso 2.1 | usada por `azure/login` |
| `AZURE_TENANT_ID` | Sí | `$TENANT_ID` del paso 1 | usada por `azure/login` |
| `AZURE_SUBSCRIPTION_ID` | Sí | `$SUBSCRIPTION_ID` del paso 1 | `^[0-9a-f-]{36}$` |
| `PILOT_RESOURCE_GROUP` | Sí | `rg-pv-pilot` | `^[A-Za-z0-9._-]{1,90}$` y región `mexicocentral` |
| `PILOT_BUDGET_START_DATE` | Sí | Primer día del mes actual o siguiente, p. ej. `2026-10-01`. **No lo cambies después.** | `^20YY-MM-01$` |
| `PILOT_BUDGET_EMAILS` | No | Correos extra separados por coma, sin espacios (`<CORREO1>,<CORREO2>`). Los Owners del grupo siempre reciben el aviso. | `^[A-Za-z0-9._%+@,-]+$` |
| `PILOT_TRACKING_SUPPORT_URL` | No | URL `https://` de soporte en el tracking público. **Déjala vacía mientras siga abierto GATE-001** (por defecto no hay enlace y la compilación rechaza un enlace con la marca) | `^https://[A-Za-z0-9./_-]+$` |
| `PILOT_GATE_012_DECISION` | Sí | `GATE-012-PILOT-SCOPE` | fila válida en `decision-log.md` |
| `PILOT_GATE_007_DECISION` | Sí | `GATE-007-PRIVACY-NOTICE-2026-12-11` (ver 0.1) | fila válida en `decision-log.md`; `GATE-007-PRIVACY-DRAFT` se rechaza |
| `PILOT_POSTGRES_SERVER_NAME` | No | **No la crees ahora.** Vacía (o sin crear) significa el primer servidor de la base. Solo se llena después de una restauración real, con el nombre que imprime el comando (paso 7.7) | vacía, o el nombre del primer servidor seguido de partes `-` en minúsculas y números (máximo 63 caracteres), y el servidor debe existir |
| `PILOT_MASTER_DATA_LOADS` | No | **No la crees ahora.** Vacía (o sin crear) equivale a `disabled`. Ponla en `enabled` solo mientras vayas a cargar datos maestros (zonas, tarifas y perfiles de repartidor, paso 0.1) y regrésala a `disabled` al terminar (README §6.8, en inglés) | vacía, `enabled` o `disabled`; cualquier otro valor detiene el deploy |

Nota: `PILOT_TRACKING_SUPPORT_URL` se compila dentro de la imagen web como
`NEXT_PUBLIC_TRACKING_SUPPORT_URL` (build-arg del workflow). Cambiarla requiere un commit nuevo: un run de un commit
cuya imagen web ya está en el registro la reutiliza, con el enlace con el que se compiló
(ENV-001-ROLLBACK-REUSES-IMAGE-2026-10-21, README §6.2).

### 3.3 Alternativa con GitHub CLI (bootstrap.md §6)

```bash
GITHUB_REPO="Eduard0corona/Paquetenvia"; GITHUB_ENVIRONMENT="azure-pilot"
MY_ID="$(gh api users/<TU_USUARIO_GITHUB> --jq .id)"
# Crear el environment con revisor y política de ramas en UNA sola llamada
gh api --method PUT "repos/${GITHUB_REPO}/environments/${GITHUB_ENVIRONMENT}" --input - <<EOF
{"reviewers":[{"type":"User","id":${MY_ID}}],
 "deployment_branch_policy":{"protected_branches":false,"custom_branch_policies":true}}
EOF
gh api --method POST "repos/${GITHUB_REPO}/environments/${GITHUB_ENVIRONMENT}/deployment-branch-policies" \
  -f name=main -f type=branch
for pair in "AZURE_CLIENT_ID=<APP_ID>" "AZURE_TENANT_ID=<TENANT_ID>" "AZURE_SUBSCRIPTION_ID=<SUBSCRIPTION_ID>" \
            "PILOT_RESOURCE_GROUP=rg-pv-pilot" "PILOT_BUDGET_START_DATE=2026-10-01" \
            "PILOT_GATE_012_DECISION=GATE-012-PILOT-SCOPE" \
            "PILOT_GATE_007_DECISION=GATE-007-PRIVACY-NOTICE-2026-12-11"; do
  gh variable set "${pair%%=*}" --env "$GITHUB_ENVIRONMENT" --repo "$GITHUB_REPO" --body "${pair#*=}"
done
```

Nota: `bootstrap.md` §6 hace dos `PUT` separados (política de ramas y, aparte, revisores). Un `PUT`
sobre el environment puede reemplazar la configuración que no envías, así que aquí van juntos en uno.
Después revisa en la interfaz web que queden **ambas** reglas.

---

## 4. DNS de `paquetenvia.com`

Fuente: README §2 y §6.1 pasos 7–8; paso "Summary and DNS records for the owner" del workflow.

**Cuándo:** después del primer run que complete Stage 2 (`platform.bicep`). El resumen del run
(pestaña *Summary*) muestra la tabla con los valores reales. Ese resumen se escribe con `if: always()`,
así que aparece incluso en el run que falla por los secretos del paso 5. **No crees nada antes:** los
valores no existen hasta entonces.

Registros, en tu proveedor DNS de `paquetenvia.com`:

| Tipo | Host | Valor | Origen |
|---|---|---|---|
| `A` | `@` (apex) | `<IP_ESTATICA_DEL_ENTORNO>` | output `containerEnvironmentStaticIp` de `platform.bicep` |
| `TXT` | `asuid` (es decir, `asuid.paquetenvia.com`) | `<CUSTOM_DOMAIN_VERIFICATION_ID>` | output `customDomainVerificationId` de `platform.bicep` |

- Elimina cualquier otro `A`, `AAAA` o `CNAME` en el apex (README §6.1 paso 7).
- Comprueba la propagación:
  ```bash
  dig +short paquetenvia.com
  dig +short TXT asuid.paquetenvia.com
  ```
- Solo entonces lanza el workflow con `custom_domain_phase=bind` (paso 7.4). El certificado administrado
  se emite por validación HTTP (README §3).

> **Pregunta abierta:** el repo no menciona registros `CAA`. Si `paquetenvia.com` ya tiene `CAA`, el
> certificado administrado de Azure podría fallar si la CA emisora no está permitida. Revísalo en tu DNS
> antes del `bind`.

> No van en esta sección: los registros de correo de Azure Communication Services (TXT de dominio, SPF,
> DKIM x2). README §4 los deja fuera de las plantillas del piloto.

---

## 5. Secretos de Key Vault que escribe el owner

Fuente: README §4 (tabla de secretos), §6.6 y `bootstrap.md` §5 ("Owner access to the vault").

El workflow genera solo `pg-admin-password`, `pg-*-connection`, `pg-*-login-verifier` y
`paquetenvia-email-lookup-key-1`. **Los cuatro siguientes los escribes tú**, y el workflow se detiene
(`::error::Key Vault <kv> lacks ...`) mientras falte **cualquiera** de ellos, en este orden:

| Secreto | Valor | Lo lee |
|---|---|---|
| `authcenter-paquetenvia-client-secret` | El client secret que AuthCenter te entrega una sola vez para el cliente `paquetenvia-web-prod` | API (`AuthCenter:ClientSecret`) |
| `google-maps-api-key` | API key de Google Maps Platform, restringida (5.2) | API (`Locations:GoogleMaps:ApiKey`) |
| `public-tracking-link-key` | 32 bytes aleatorios en base64, generados en el momento | API (`PublicTracking:LinkKeys:1`) |
| `paquetenvia-telemetry-pseudonym-key-1` | 32 bytes aleatorios en base64, generados en el momento | API y Worker (`TelemetryPseudonym:Keys:1`) |

Los cuatro deben existir **antes del segundo run**. La API lee `google-maps-api-key` al arrancar aunque
`Locations__GeocodingProvider=Manual`, y un secreto mapeado que falte detiene el host (README §4 y §6.6).

> Nota: el workflow exige los cuatro (README §6.1 paso 6) y solo reporta el primero que falta. Escríbelos
> todos de una vez para no gastar un run por cada uno.

### 5.1 Obtener los valores (fuera de Azure)

- **AuthCenter:** pide el client secret del cliente `paquetenvia-web-prod` (auth-001 §10.1,
  `docs/development/auth-001-authcenter-bff.md`). Las URIs del cliente se registran **exactas, sin `/`
  final**:
  - Redirect URI: `https://paquetenvia.com/signin-authcenter`
  - Post-logout redirect URI: `https://paquetenvia.com/login`
  - Back-channel logout URI: `https://paquetenvia.com/auth/backchannel-logout`

  > **Pregunta abierta:** README §6.1 pone el registro de URIs (paso 10) *después* de la prueba manual
  > de login (paso 9), y el login no puede funcionar sin ellas. Lo razonable es registrarlas antes del
  > paso 9, o al pedir el secreto. Confírmalo con AuthCenter.

- **Google Maps (5.2).**
- **Tracking:** se genera dentro del propio comando de 5.4; no hace falta obtenerlo antes.
- **Seudónimo de telemetría:** igual, se genera dentro del comando de 5.4.

### 5.2 Google Cloud: key restringida, cuotas y presupuesto

Fuente: README §6.6 y `docs/development/gate-003-google-maps-geocoding.md` ("Preguntas abiertas para el
owner"). GATE-003 sigue **abierto** hasta que registres el tope de gasto en `decision-log.md`. El piloto
despliega con `Locations__GeocodingProvider=Manual`, así que la key se lee al arrancar pero no se usa
todavía.

Consola (https://console.cloud.google.com), con el proyecto `<PROYECTO_GCP>` vinculado a tu cuenta de
facturación:

1. *APIs & Services → Library* → habilita **Geocoding API** (solo esa).
2. *APIs & Services → Credentials → Create credentials → API key*.
3. Edita la key:
   - **API restrictions → Restrict key → solo "Geocoding API"**.
   - **Application restrictions:** ver la pregunta abierta de abajo.
4. *Google Maps Platform → Quotas* (o *IAM & Admin → Quotas*) → Geocoding API → limita
   "Requests per day" a `<CUOTA_DIARIA>`.
5. *Billing → Budgets & alerts → Create budget* → alcance: el proyecto; monto `<TOPE_MENSUAL_USD>`;
   umbrales, p. ej. 50 %, 90 % y 100 %; avisos por correo. Un presupuesto **avisa, no corta** el
   gasto: el límite real es la cuota diaria del punto 4.

Equivalente con `gcloud` (opcional):

```bash
gcloud config set project <PROYECTO_GCP>
gcloud services enable geocoding-backend.googleapis.com
gcloud services api-keys create --display-name="paquetenvia-pilot-geocoding" \
  --api-target=service=geocoding-backend.googleapis.com
# El presupuesto y la cuota se configuran mejor en la consola (pasos 4 y 5).
```

> **Pregunta abierta (GATE-003):** los valores de cuota diaria, tope mensual y umbrales de alerta. El repo
> los deja como decisión tuya. Cuando los fijes, regístralos en `decision-log.md` para cerrar GATE-003.

> **Pregunta abierta:** restricción de aplicación de la key. El repo solo pide restringirla a la
> Geocoding API. Las llamadas salen de Container Apps (Consumption), y el repo no documenta una IP de
> salida fija (la IP estática del paso 4 es de **entrada**). Una restricción por IP podría romper el
> geocoding. Decide si dejas solo la restricción por API más la cuota.

> **Ya no es pregunta abierta (GATE-007):** enviar direcciones de clientes a Google sería una transferencia de PII a un
> encargado, y el aviso aprobado (`GATE-007-PRIVACY-NOTICE-2026-12-11`) deja apagada la geocodificación con un
> proveedor. El piloto sigue en `Manual`; encenderla exige una versión nueva del aviso que nombre a Google y su propia
> fila (gate-003 doc). GATE-003, el tope de gasto de arriba, sigue abierto.

### 5.3 Acceso temporal del owner a la bóveda

La bóveda (`kv-pvp-<sufijo>`) usa RBAC y su firewall niega el tráfico público (`defaultAction: Deny`,
`bypass: None`). Para escribir necesitas dos cosas temporales: un rol de datos y una regla de firewall
para tu IP (bootstrap.md §5 "Owner access to the vault"). Hazlo después del primer run, porque la bóveda
la crea Stage 1.

```bash
# Cloud Shell, mismas variables del paso 1
KV="$(az deployment group show -g "$RG" -n env001-security --query properties.outputs.vaultName.value -o tsv)"
echo "$KV"
az role assignment create --assignee "$(az ad signed-in-user show --query id -o tsv)" \
  --role "Key Vault Secrets Officer" --scope "$(az keyvault show -n "$KV" --query id -o tsv)"
# La propagación de RBAC puede tardar unos minutos.
```

El script `deploy/azure/pilot/kv-firewall.sh` tiene que estar en Cloud Shell. Si puedes clonar el repo:

```bash
git clone https://github.com/Eduard0corona/Paquetenvia.git && cd Paquetenvia
```

Si no (repo privado sin credenciales en Cloud Shell), el equivalente manual de `open`/`close` es:

```bash
MYIP="$(curl -fsS https://api.ipify.org)"
az keyvault network-rule add    --name "$KV" --ip-address "${MYIP}/32" --output none   # open
# ... escribir secretos (5.4) ...
az keyvault network-rule remove --name "$KV" --ip-address "${MYIP}/32" --output none   # close
```

### 5.4 Escribir los cuatro secretos (README §6.6, literal)

Cada valor se pega cuando el comando lo pide: no queda en el historial, se escribe a un archivo
temporal y se borra con `shred`.

```bash
bash deploy/azure/pilot/kv-firewall.sh open "$KV"

# 1) AuthCenter client secret (pega el valor y pulsa Enter; no se muestra)
read -rs AUTHCENTER_SECRET && printf '%s' "$AUTHCENTER_SECRET" > /tmp/ac && \
az keyvault secret set --vault-name "$KV" --name authcenter-paquetenvia-client-secret --file /tmp/ac --encoding utf-8 --output none; \
shred -u /tmp/ac; unset AUTHCENTER_SECRET

# 2) Google Maps API key
read -rs GOOGLE_MAPS_KEY && printf '%s' "$GOOGLE_MAPS_KEY" > /tmp/gm && \
az keyvault secret set --vault-name "$KV" --name google-maps-api-key --file /tmp/gm --encoding utf-8 --output none; \
shred -u /tmp/gm; unset GOOGLE_MAPS_KEY

# 3) public-tracking-link-key: 32 bytes aleatorios, base64, generados aquí y nunca mostrados
umask 077 && openssl rand -base64 32 | tr -d '\n' > /tmp/tl && \
az keyvault secret set --vault-name "$KV" --name public-tracking-link-key --file /tmp/tl --encoding utf-8 --output none; \
shred -u /tmp/tl

# 4) paquetenvia-telemetry-pseudonym-key-1: 32 bytes aleatorios, base64, generados aquí y nunca mostrados
umask 077 && openssl rand -base64 32 | tr -d '\n' > /tmp/tp && \
az keyvault secret set --vault-name "$KV" --name paquetenvia-telemetry-pseudonym-key-1 --file /tmp/tp --encoding utf-8 --output none; \
shred -u /tmp/tp

# Comprobar que existen (solo nombres, nunca valores)
az keyvault secret list --vault-name "$KV" --query "[].name" -o tsv | sort

bash deploy/azure/pilot/kv-firewall.sh close "$KV"
```

Avisos importantes:
- `public-tracking-link-key` **se escribe una vez y no se reemplaza**. Cambiar su valor bajo la misma
  versión hace que la API se niegue a mostrar las ligas existentes (falla cerrado). Para rotarla se usa
  un secreto nuevo (`LinkKeys:2`) mediante un cambio de plantilla revisado (README §6.6).
- `paquetenvia-telemetry-pseudonym-key-1` también **se escribe una vez**: la API y el Worker no arrancan sin
  ella, y rotarla es un cambio de plantilla revisado (README §6.6).
- **Nunca borres** secretos de la bóveda: tiene purge protection y el nombre queda bloqueado 90 días.
- Si no quieres acceso permanente, quita tu rol al terminar:
  ```bash
  az role assignment delete --assignee "$(az ad signed-in-user show --query id -o tsv)" \
    --role "Key Vault Secrets Officer" --scope "$(az keyvault show -n "$KV" --query id -o tsv)"
  ```
- Cada redeploy de `security.bicep` vacía `ipRules`. Una regla olvidada no sobrevive al siguiente run,
  pero ciérrala igual.

---

## 6. Correo de alertas en `deploy/azure/pilot/observability.parameters.json`

Fuente: README §6.1 paso 3 y §10; `env001_pilot_guards.py` (`validate_observability_parameters`).

Hoy el archivo tiene `"alertEmailAddress": { "value": "OWNER_DECISION_REQUIRED" }`. Cámbialo por **una
sola** dirección:

```json
{
  "$schema": "https://schema.management.azure.com/schemas/2019-04-01/deploymentParameters.json#",
  "contentVersion": "1.0.0.0",
  "parameters": {
    "alertEmailAddress": {
      "value": "<CORREO_DE_ALERTAS>"
    }
  }
}
```

Reglas del validador:
- Un solo correo (regex `^[A-Za-z0-9._%+-]{1,64}@dominio.tld$`); no se admiten listas.
- Solo se permiten estos parámetros: `alertEmailAddress` y, opcionalmente, los umbrales
  `outboxLagThresholdSeconds`, `http5xxMinimumCount`, `http5xxPercentThreshold` y
  `readinessEventThreshold` (enteros, con la forma `{"value": <int>}`). Cualquier otra clave falla.

Cómo: rama de tarea → PR **en borrador** a `development` → PR de promoción `development` → `main`
(`CLAUDE.md`, `docs/development/branching-and-ci.md`). Compruébalo
localmente:

```bash
python3 tools/azr-001/env001_pilot_guards.py observability-check --file deploy/azure/pilot/observability.parameters.json
```

> Nota: el correo queda en un archivo versionado del repo. Usa un buzón operativo, no uno personal,
> si eso te preocupa.

### 6.1 Versiones de términos y aviso de privacidad, y URL del aviso, en `deploy/azure/pilot/web.parameters.json`

Fuente: README §4 ("Accepted terms and privacy versions" y "Privacy notice link on public tracking") y §6.1 paso 3;
`env001_pilot_guards.py` (`validate_web_parameters`, guard P22); decisión `TRK-PRIVACY-NOTICE-LINK-2026-12-24`.

La pantalla "Nuevo pedido" (`/ops/orders/new`) registra, en cada orden, qué versión de los términos y del
aviso de privacidad aceptó el cliente. Lee dos variables del contenedor web: `PAQUETERIA_TERMS_VERSION` y
`PAQUETERIA_PRIVACY_VERSION`. Si alguna falta o es inválida, el botón de confirmar queda deshabilitado.

> **Importante:** la versión del aviso es `2026-12-11`, la del aviso que aprobaste
> (`GATE-007-PRIVACY-NOTICE-2026-12-11`, paso 0.1); ponla cuando el aviso ya tenga tus datos de responsable y su URL y
> esté publicado ahí. La de los términos sale de los términos vigentes. No las inventes ni pongas una fecha
> provisional: cada orden guarda la versión como evidencia de lo que el cliente aceptó.

La página pública de seguimiento termina, en todos sus estados, con un enlace «Aviso de privacidad» que abre el
aviso completo en una pestaña nueva (tus respuestas V2, W1, W2 y W3). Lee la URL de la variable
`PAQUETERIA_PRIVACY_NOTICE_URL` del contenedor web en cada visita, así que cambiarla no exige reconstruir la imagen.
La página muestra solo el enlace: la versión corta de la sección 9 del aviso queda pendiente (W3).

> **Dónde publicar el aviso:** hoy ninguna página de `paquetenvia.com` sirve el aviso (todo lo que no es `/api`,
> `/hubs`, `/auth` o `/signin-authcenter` va a la app, que no tiene esa página). Publícalo en otro sitio antes del
> primer despliegue y pon esa URL. La URL y el aviso pueden decir Paquetenvia (W2: excepción solo para este enlace;
> GATE-001 sigue abierto y el resto de la página sigue sin marca).

Hoy el archivo tiene `OWNER_DECISION_REQUIRED` en los tres parámetros. Cámbialos por los valores reales:

```json
{
  "$schema": "https://schema.management.azure.com/schemas/2019-04-01/deploymentParameters.json#",
  "contentVersion": "1.0.0.0",
  "parameters": {
    "webTermsVersion": {
      "value": "<VERSION_TERMINOS>"
    },
    "webPrivacyVersion": {
      "value": "2026-12-11"
    },
    "webPrivacyNoticeUrl": {
      "value": "<URL_DEL_AVISO_PUBLICADO>"
    }
  }
}
```

Reglas del validador:
- Versiones: formato AI-05 `^[A-Za-z0-9._-]{1,64}$`: solo letras sin acento, dígitos, `.`, `_` y `-`; de 1 a 64
  caracteres. Ejemplo: `2026-10-01`. Sin espacios, `/`, `:` ni acentos.
- URL del aviso: dirección `https://` completa en un nombre de dominio con al menos un punto (por ejemplo
  `https://avisos.example.com/privacidad`), sin usuario, contraseña ni puerto, sin espacios, comillas, `<`, `>`, `\`,
  `` ` `` ni letras con acento o `ñ` (si la dirección las tiene, pégala como la copia el navegador, que las escribe como
  `%XX`), de hasta 512 caracteres. Puede llevar ruta, `?` y `#`.
- Nunca vacío. No hay valor por defecto.
- Solo se permiten esos tres parámetros; cualquier otra clave falla.
- Mientras alguno siga en `OWNER_DECISION_REQUIRED` o sea inválido, el job `provenance` se detiene antes de tocar Azure
  con `STOP_FOR_OWNER_DECISION: webTermsVersion (PAQUETERIA_TERMS_VERSION) ...` (o `webPrivacyVersion`, o
  `webPrivacyNoticeUrl (PAQUETERIA_PRIVACY_NOTICE_URL)`).

Cómo: igual que el paso 6 (rama de tarea → PR en borrador a `development` → promoción a `main`).
Compruébalo localmente:

```bash
python3 tools/azr-001/env001_pilot_guards.py web-check --file deploy/azure/pilot/web.parameters.json
```

Para cambiar una versión o la URL más adelante (nuevo aviso, nuevos términos o el aviso en otra dirección): otro PR a
este archivo y un redeploy. Las órdenes nuevas guardan la versión nueva; las anteriores conservan la que aceptaron.

### 6.2 Alertas de la base de datos que llegan a ese correo (SCL-007)

Fuente: README §10.2 y §10.3; decisiones `SCL-007-POSTGRES-CONNECTION-ALERT-2026-10-14` y
`SCL-007-POSTGRES-RESOURCE-ALERTS-2026-10-20`.

Además de las 7 alertas de OBS-002, al mismo correo llegan 6 alertas de la base de datos del piloto. De las de
OBS-002:

- la sexta, `sqr-pv-pilot-privacy-retention`, avisa si el borrado automático no termina ningún ciclo en 3 horas o si un
  ciclo termina topado; qué hacer está en `borrados-automaticos-modo-conteo.md` §3;
- la séptima, `sqr-pv-pilot-idempotency-purge` (X33, «Regla propia, 0.55 USD al mes (Recommended)»), avisa si la purga
  de registros de reintento no termina bien ningún ciclo en 1 hora; qué hacer está en
  `docs/development/ops-003-operational-cleanup.md`.

Las alertas de OBS-002 cuestan 3.85 USD al mes en total. Las 6 de la base de datos vigilan el servidor que nombra
`PILOT_POSTGRES_SERVER_NAME` (mientras esté vacía, `pg-pv-pilot-<suffix>`; después de una restauración real las
alertas se pasan solas al servidor restaurado, paso 7.7). Cada una manda un correo cuando se dispara y otro cuando se
resuelve. Las 2 de
conexiones (aviso en 28 y crítico en 33) se atienden con README §10.2. Las otras 4 tienen un solo nivel, de
aviso, y Azure las revisa cada minuto. No las cambias en `observability.parameters.json`: están fijas en la
plantilla y la guarda P21 las revisa.

- **CPU** (`mar-pv-pilot-pg-cpu-warning`): la base usó en promedio 70 % de CPU o más durante media hora. Un pico
  corto no la dispara. **Primero:** busca qué la está cargando. En el portal: el servidor → *Metrics* → *CPU
  percent*, junto con *CPU Credits Remaining* y *Active Connections*. Revisa si en ese momento corría el workflow
  del piloto, un job `job-pv-pilot-*` o el simulacro de restauración, y busca consultas lentas o sesiones largas con
  la consulta de README §10.3. Si es el uso real del piloto, toca pensar en un servidor más grande (B2s, unos 41 USD
  más al mes, fuera del presupuesto); eso lo decides tú.
- **Créditos de CPU** (`mar-pv-pilot-pg-cpu-credits-warning`): le quedan 72 créditos o menos. El servidor del piloto
  es de tipo económico (Burstable B1ms): guarda hasta 288 créditos y gana hasta 12 por hora mientras trabaja poco;
  cuando trabaja mucho, los gasta. Con la CPU llena, 72 créditos duran cerca de hora y media. Sin créditos se frena al
  20 % de su CPU, y entonces llegan la lentitud y los tiempos de espera. **Primero:** lo mismo que con la CPU (qué la
  está cargando). No reinicies ni cambies el tamaño del servidor mientras tenga casi 0 créditos (Microsoft lo
  desaconseja). Si pasa seguido, toca un tamaño mayor; también es decisión tuya. Es normal que llegue justo después
  del primer despliegue: según la página de Microsoft, un B1ms arranca con 30 créditos, menos de 72, y la alerta se
  resuelve sola cuando junta más de 72 (unas 3 horas y media con poca carga). Puede pasar igual después de apagar y
  encender el servidor; anota lo que veas en el primer despliegue.
- **Memoria** (`mar-pv-pilot-pg-memory-warning`): en algún minuto de los últimos 5 la base usó 80 % o más de sus
  2 GB de memoria. **Primero:** en *Metrics*, mira *Memory percent* con máximo y con promedio, para saber si fue un
  pico o si se queda alta, junto con *Active Connections* (cada conexión ocupa memoria). Si se queda alta con la carga
  normal, toca un tamaño mayor (decisión tuya).
- **Disco** (`mar-pv-pilot-pg-storage-warning`): el disco está al 70 % o más, unos 22 de sus 32 GB. Avisa antes de
  dos cosas. Al 80 %, Azure duplica el disco solo (a 64 GB); eso duplica su costo (de unos 4 a unos 8 USD al mes) y
  después no se puede reducir. Y con menos de 5 GB libres (84 %) o al 95 %, la base se pone en solo lectura y la
  aplicación ya no puede guardar nada. El crecimiento automático suele llegar antes, salvo cuando lo que llena el
  disco es el registro de transacciones de PostgreSQL. **Primero:** mira qué está creciendo (*Storage percent*,
  *Storage used* y *Transaction Log Storage Used* de los últimos días) y que la limpieza automática (la retención
  de OPS-004) esté corriendo; si falla, también llega la alerta `sqr-pv-pilot-job-failure`. Después decides si
  limpiar antes o dejar que el disco crezca.

Costo: con las 2 de conexiones son 6 series, dentro de las 10 gratis por recurso; si no, unos 0.10 USD por serie
al mes (README §5).

---

## 7. Primer despliegue y verificación

Fuente: README §6.1 pasos 4–11; `deploy-azure-pilot.yml`.

### 7.1 Certificar el SHA en `main`

1. Fusiona la promoción `development` → `main` (tú decides y fusionas).
2. Espera el run **Foundation CI** con `push` en `main`: los 13 jobs en verde.
3. Anota `<FOUNDATION_RUN_ID>` (número en la URL del run) y `<HEAD_SHA>` (40 caracteres hex en
   minúscula).
   ```bash
   gh run list --workflow "Foundation CI" --branch main --event push --limit 1 \
     --json databaseId,headSha,conclusion
   ```

### 7.2 Run 1: crea la infraestructura y se detiene en los secretos

Actions → **Deploy Azure PILOT** → *Run workflow* → **Use workflow from: `main`** (desde otra rama lo
rechaza el `deploy-gate`):
- `tested_git_sha` = `<HEAD_SHA>`
- `foundation_run_id` = `<FOUNDATION_RUN_ID>`
- `custom_domain_phase` = `none`
- `rotate_runtime_logins` = desmarcado

```bash
gh workflow run deploy-azure-pilot.yml --ref main \
  -f tested_git_sha=<HEAD_SHA> -f foundation_run_id=<FOUNDATION_RUN_ID> -f custom_domain_phase=none
```

Aprueba el run cuando el environment `azure-pilot` lo pida (*Review deployments*). Resultado esperado:
Stage 1 (identidades, VNet, Key Vault, llaves) y Stage 2 (logs, ACR, storage, PostgreSQL, entorno,
presupuesto) se completan, y el run falla con
`Key Vault kv-pvp-... lacks authcenter-paquetenvia-client-secret`. PostgreSQL puede tardar varios
minutos.

Del *Summary* del run copia la IP estática y el `asuid` (paso 4).

### 7.3 Entre runs

1. Escribe los cuatro secretos (paso 5.3–5.4).
2. Crea los registros DNS (paso 4) y espera a que propaguen.

### 7.4 Run 2 (`none`) y Run 3 (`bind`)

- **Run 2:** mismos inputs, `custom_domain_phase=none`. Debe terminar en verde: imágenes por digest,
  jobs `job-pv-pilot-migrate`, `-logins` y `-verify`, apps, Stage 5 (alertas OBS-002), la comprobación de que la
  revisión nueva de la API, el Worker y la Web está lista, activa, `Healthy` y corre el digest de este run, y el smoke
  test sobre el FQDN de la ruta (`/` → 200, `/auth/session` → JSON, `/auth/backchannel-logout` →
  `invalid_request`). El *Summary* del run lista los cuatro digests que despliega, si cada uno se construyó en ese
  run o se reutilizó, y la revisión que sirve cada app.
- **Run 3:** cuando el DNS ya resuelva, mismos inputs con `custom_domain_phase=bind`. Desde aquí, **usa
  siempre `bind`**: con `none` se desvincula el apex (README §6.2). Como es el mismo commit, el *Summary* dice
  `reused` en las cuatro imágenes: el despliegue reutiliza las del Run 2 en vez de reconstruirlas, y un rollback a un
  commit ya desplegado vuelve a sus mismos bytes (README §6.2 y §6.3).

  Si el DNS ya propagó antes del Run 2, puedes hacer el Run 2 directamente con `bind`. El repo describe
  la secuencia none → bind.

### 7.5 Tu organización de plataforma y tu cuenta de administrador (una sola vez, antes de entrar)

Fuente: README §6.1 paso 10; decisión `TEN-003-PLATFORM-BOOTSTRAP-2026-10-19` en `decision-log.md`.

Sin este paso nadie puede crear una orden: el registro abierto solo crea negocios y aliados, y solo un
PLATFORM_ADMIN de la organización de plataforma da los roles de despacho y finanzas, aprueba aliados y registra la
marca de datos maestros (README §6.8). Hazlo **después del Run 3 y antes de tu primer inicio de sesión** en
`https://paquetenvia.com`. El comando corre una sola vez y deja registro en auditoría.

1. **Tu `sub` de AuthCenter.** Entra a `https://authcenter.info/admin-v2/users`, busca tu usuario y ábrelo
   (*Administrar* o *Consultar*). La dirección termina en `/admin-v2/users/<sub>`: ese UUID en minúsculas es tu id
   de usuario de AuthCenter, el mismo que AuthCenter pone en el claim `sub`. Copia solo ese UUID, tal cual: el
   comando rechaza un correo, la dirección completa o mayúsculas. No es secreto, pero no lo pegues en issues ni
   chats.
2. **Corre el comando** en Cloud Shell (bash). Usa el job de migración con su misma imagen, identidad y conexión;
   solo cambian los argumentos de esta ejecución, así que el siguiente despliegue sigue corriendo `apply`. Cambia
   la razón social y, si quieres, el nombre visible (máximo 200 y 80 caracteres, sin espacios al inicio ni al
   final):

   ```bash
   RG=rg-pv-pilot
   JOB=job-pv-pilot-migrate
   read -r -p 'AuthCenter sub: ' SUB
   LEGAL_NAME='<razón social de la organización de plataforma>'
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

3. **Lee el resultado.** Repite la última línea hasta que ya no diga `Running` y busca en Log Analytics:
   `ContainerAppConsoleLogs_CL | where ContainerJobName_s == "job-pv-pilot-migrate" | where Log_s has "TEN003_PLATFORM_BOOTSTRAP" | order by TimeGenerated desc`.
   - `TEN003_PLATFORM_BOOTSTRAP_OK organization_type=PLATFORM status=ACTIVE role=PLATFORM_ADMIN (audited)`: listo.
     Se crearon la organización de plataforma, tu usuario y tu rol de administrador, con una fila de auditoría.
   - `TEN003_PLATFORM_BOOTSTRAP_ALREADY_DONE` (código 11): ya existe una organización de plataforma o un
     administrador. No se escribió nada y no hay nada más que hacer.
   - `TEN003_PLATFORM_BOOTSTRAP_SUBJECT_ALREADY_SIGNED_IN` (código 11): esa cuenta ya entró a Paquetenvia. No se
     escribió nada. No corras SQL a mano: sigue el recuadro *Si ya iniciaste sesión antes de correr el comando*, abajo.
   - Código 2: el `sub` no es un UUID en minúsculas o un nombre no cumple las reglas. El valor no se muestra.
   - Código 5 que nombra una migración o una verificación: la base no está migrada; repite el despliegue.
4. **Después de entrar** (paso 7.6): `https://paquetenvia.com/api/v1/me/organization-contexts` muestra el
   `organization_id` de la organización de plataforma, que pide `master-data-gate` (README §6.8). Las operaciones
   de administrador de plataforma te piden la verificación MFA de AuthCenter.

> **Si ya iniciaste sesión antes de correr el comando** (decisión E1b, "Restaurar y repetir")
>
> El comando nunca toma un usuario que ya existe, y eso no cambia. La salida es regresar la base a un momento antes de
> ese inicio de sesión y correr el comando otra vez. Solo sirve mientras nadie haya usado el piloto: se pierde todo lo
> escrito después de ese momento, que a estas alturas, si solo entraste tú, es solo tu usuario y tu sesión.
>
> 1. **Cómo lo sabes.** En el paso 3 aparece `TEN003_PLATFORM_BOOTSTRAP_SUBJECT_ALREADY_SIGNED_IN` y la ejecución
>    termina con código 11. No se escribió nada.
> 2. **No vuelvas a entrar** a `https://paquetenvia.com` hasta el final de esta lista.
> 3. **Busca la hora de tu primer inicio de sesión.** En el historial de tu navegador, busca tu primera visita a
>    `https://paquetenvia.com`: abrir el sitio no inicia sesión, así que entraste en ese momento o después. Elige un
>    momento antes de esa visita y después de que terminó tu último run de *Deploy Azure PILOT* anterior a ella (la
>    hora de fin sale en GitHub Actions), para que la base restaurada ya tenga todas sus migraciones. Si dudas, usa
>    uno o dos minutos después de que terminó ese run. Tiene que estar dentro de los últimos 14 días (README §6.4).
>    Escríbelo en UTC con `Z` al final, por ejemplo `2026-10-05T13:10:00Z` (GitHub y tu navegador te muestran tu hora
>    local).
> 4. **Restaura la base a ese momento** con los pasos 1 a 5 de la sección 7.7 (*Restaurar la base del piloto*). Del
>    paso 6 de 7.7 haz solo la parte del resumen del run: **todavía no inicies sesión**. Al terminar, el piloto ya usa
>    el servidor restaurado y el anterior sigue intacto.
> 5. **Corre otra vez el comando** (pasos 2 y 3 de esta sección). Ahora debe decir `TEN003_PLATFORM_BOOTSTRAP_OK`.
> 6. **Solo entonces inicia sesión** (paso 7.6).
> 7. **Más tarde, borra el servidor anterior** (sección 7.7, paso 7). Solo guarda tu primer inicio de sesión, pero
>    mientras exista cuesta lo mismo que el del piloto.

> Los argumentos de esta ejecución (tu `sub` y los dos nombres) quedan en el historial del job, visibles para quien
> pueda leer el grupo de recursos. Ninguno es secreto. La salida del comando no muestra tu `sub`, los nombres ni
> ningún id.

### 7.6 Verificación

```bash
# Certificado administrado emitido
ENV_NAME="$(az deployment group show -g rg-pv-pilot -n env001-platform \
  --query properties.outputs.containerEnvironmentName.value -o tsv)"
az containerapp env certificate list -g rg-pv-pilot -n "$ENV_NAME" --managed-certificates-only -o table   # Succeeded
curl -I https://paquetenvia.com/
# Recursos y presupuesto
az resource list -g rg-pv-pilot -o table
az consumption budget list --resource-group rg-pv-pilot -o table      # budget-pv-pilot, 100 USD
```

Pruebas manuales en el navegador sobre `https://paquetenvia.com` (README §6.1 pasos 9 y 11):
- Login por AuthCenter con la cuenta del paso 7.5 (requiere las URIs del paso 5.1 registradas).
- `/ops/orders/new` permite confirmar una orden (versiones de términos y aviso del paso 6.1 cargadas).
- En el detalle de esa orden, «Ver enlace» y abrir la liga de seguimiento: la página termina con «Aviso de privacidad»
  y ese enlace abre, en otra pestaña, el aviso publicado en la URL del paso 6.1.
- DevTools → Network → WS: `/hubs/...` responde `101 Switching Protocols`.
- Subir una foto de prueba y comprobar que el blob tiene el index tag del escaneo de Defender.
- `http://paquetenvia.com` redirige a HTTPS o se rechaza (no verificado aún, README §9).

Alertas de la base de datos (README §10.3), en el primer despliegue:
- Las cifras de créditos de CPU del B1ms (máximo 288, 12 por hora) vienen de la página de las máquinas virtuales B
  de Microsoft; la de PostgreSQL no las repite. Confírmalas en el servidor real: después de un día tranquilo,
  *Metrics* → *CPU Credits Remaining* (máximo) debería acercarse a 288. Anota el valor. Si es otro, 72 ya no es el
  25 % y hay que decidir de nuevo el umbral. Anota también si la alerta de créditos llegó al desplegar y cuánto tardó
  en resolverse.
- Los porcentajes del disco suponen 32 GB. Comprueba el tamaño real
  (`az postgres flexible-server show -n <SERVIDOR> -g rg-pv-pilot --query storage`). Si el disco ya creció solo
  (a 64 GB), el 70 % ya no son 22 GB sino 45 GB, y el umbral se revisa.

Después (fuera de la Sección A): restore drill (README §6.4) y guardar su línea `EVIDENCE`.

Si algo falla: README §6.7 (logs en Log Analytics:
`ContainerAppConsoleLogs_CL | where ContainerJobName_s startswith "job-pv-pilot"`).

> **Riesgo conocido (README §9):** varias piezas nunca se han probado contra Azure real: propiedades ARM
> de Defender `2025-01-01`, `customDomains` con `bindingType: Auto` en la ruta, PostgreSQL 18 con acceso
> privado en `mexicocentral`, `SSL Mode=VerifyFull` y la aceptación ARM de las alertas OBS-002 y de las 6 alertas
> de métrica de la base. Un fallo
> en el primer run puede deberse a eso y no a tu configuración. Los adaptadores ADP-001
> (`AzureKeyVaultPiiKeyWrapClient`, `AzureBlobProofObjectStorage`, `DefenderForStorageThreatScanner`) ya
> están fusionados, pero nunca se han ejecutado contra Azure real (README §9).


### 7.7 Restaurar la base del piloto (restauración real)

Fuente: README §6.4 *Real restore*; decisión `OPS-002-RESTORE-FOLLOWS-SERVER-2026-10-20` ("Que el despliegue lo siga").

Úsala si se perdieron o se dañaron datos y quieres regresar la base a un momento de los últimos 14 días, o en el caso
del recuadro *Si ya iniciaste sesión antes de correr el comando* (7.5). Lo que hay que saber antes:

- Azure **nunca** sobrescribe el servidor al restaurar: siempre crea un servidor nuevo, con otro nombre.
- El piloto pasa al servidor nuevo con una sola variable, `PILOT_POSTGRES_SERVER_NAME`. Cambias ese valor y corres
  otra vez el despliegue; las migraciones, la API, el Worker, las alertas y los ensayos pasan al servidor restaurado.
- El servidor anterior queda intacto, con sus 14 días de respaldos, hasta que tú lo borres.
- Todo lo que se escribió después del momento que elijas no está en el servidor restaurado.

Hazlo en Cloud Shell (bash), desde una copia del repo:

1. **Detén la API y el Worker** para que nadie escriba en el servidor anterior mientras tanto:

   ```bash
   RG=rg-pv-pilot
   for app in ca-pv-pilot-api ca-pv-pilot-worker; do
     revision="$(az containerapp show -n "$app" -g "$RG" --query properties.latestRevisionName -o tsv)"
     az containerapp revision set-mode -n "$app" -g "$RG" --mode multiple
     az containerapp revision deactivate -n "$app" -g "$RG" --revision "$revision"
   done
   ```

   Cada app pasa al modo de varias revisiones (así Azure deja apagar la revisión que corre) y se apaga. La página
   sigue abriendo, pero nadie puede entrar ni hacer nada hasta el paso 5, que las vuelve a encender y las regresa al
   modo de una revisión.
2. **Restaura a un servidor nuevo.** Escribe el momento en UTC con `Z` al final, por ejemplo `2026-10-05T13:10:00Z`:

   ```bash
   ./deploy/azure/pilot/restore-drill.sh --resource-group "$RG" --restore-time <momento en UTC> --real
   ```

   El comando restaura el servidor que usa el piloto en uno nuevo que se llama como el primero más `-r` y la fecha y
   hora en que lo corres (UTC), en la misma red privada. Después lo revisa (solo lee) y al final imprime
   `restored_server_kept=<nombre>`. Si algo falla, borra el servidor nuevo y no toca el anterior; puedes repetirlo
   (si lo repites dentro del mismo minuto, te pide esperar un minuto).
3. **Revisa el resultado.** La línea `EVIDENCE ...` debe decir `verify_status=Succeeded`. Guárdala.
4. **Cambia la variable.** En GitHub → *Settings → Environments → azure-pilot → Environment variables*, crea o edita
   `PILOT_POSTGRES_SERVER_NAME` con el nombre exacto del paso 2. O con el GitHub CLI:

   ```bash
   gh variable set PILOT_POSTGRES_SERVER_NAME --env azure-pilot --repo Eduard0corona/Paquetenvia --body <nombre>
   ```

   Va en la variable y no en el formulario del run para que todos los despliegues siguientes sigan usando el
   servidor restaurado.
5. **Corre otra vez *Deploy Azure PILOT*** con tu `<HEAD_SHA>` y `<FOUNDATION_RUN_ID>` certificados y
   `custom_domain_phase=bind` (paso 7.4). Antes de cambiar nada, el run revisa que el servidor exista y que la
   plantilla pueda tomarlo tal como está; si escribiste mal el nombre, se detiene y no crea otro servidor. Después
   vuelve a poner los ajustes del servidor (la restauración no los copia), crea credenciales nuevas para la API y el
   Worker en el servidor restaurado, corre las migraciones y la verificación, vuelve a encender la API y el Worker y
   pasa las 6 alertas de la base al servidor nuevo.
6. **Comprueba.** El resumen del run dice `PostgreSQL server: <nombre del paso 2>`. Entra a `https://paquetenvia.com`
   y revisa que estén los datos que esperabas.
7. **Más tarde, borra el servidor anterior, cuando estés seguro.** Mientras exista, sus respaldos son la única forma
   de regresar a un momento antes del que restauraste. Pero cuesta unos 17.70 USD al mes (lo mismo que el del
   piloto, README §5), encima de un piloto que ya está en el límite de los 100 USD. Al borrarlo se borran también
   todos sus respaldos y ya no se pueden recuperar:

   ```bash
   az postgres flexible-server delete -g "$RG" -n <nombre del servidor anterior> --yes
   ```

   Nunca borres el servidor que dice `PILOT_POSTGRES_SERVER_NAME`. Si antes de borrarlo quieres regresar al anterior,
   vacía la variable (o pon el nombre anterior) y corre otra vez el despliegue; lo escrito en el restaurado se queda
   ahí.

**Servidores de ensayo que sobran.** Un ensayo (`restore-drill.sh` sin `--real`) borra su servidor al terminar,
salvo con `--keep`. Si el borrado falla, imprime `WARNING drill_server_not_deleted=<nombre>`. Cada uno es una copia
completa de los datos del piloto y cuesta lo mismo que el servidor del piloto. Revisa la lista y borra los que tengan
`-drill-` en el nombre y ya no necesites:

```bash
az postgres flexible-server list -g "$RG" --query "[].name" -o tsv
az postgres flexible-server delete -g "$RG" -n <nombre con -drill-> --yes
```

---

## 8. Correo: recursos de Azure Communication Services (no hacen falta para arrancar el piloto)

Fuente: decisiones `NTF-EMAIL-ACS-PILOT-2026-10-11` y `GATE-004-PILOT-MANUAL-SHARE-2026-12-11` en `decision-log.md`
y la guía de retiro de ACS de Microsoft
(<https://learn.microsoft.com/en-us/azure/communication-services/acs-retirement-and-breaking-changes-guide>,
actualizada el 2026-10-08).

Según esa guía, Microsoft retira Azure Communication Services (ACS) el 30 de septiembre de 2028. Desde el **23 de
octubre de 2026** empieza a limitar las altas de clientes que no tengan un recurso de ACS creado antes de esa fecha, y
avisa que las altas nuevas de correo pueden cambiar "en cualquier momento". Los recursos que ya existan siguen
funcionando hasta el retiro. Por eso esta guía pedía crear los recursos antes de esa fecha, que ya pasó.

Hoy este paso **no hace falta para arrancar el piloto**: por `GATE-004-PILOT-MANUAL-SHARE-2026-12-11` el piloto arranca
sin avisos automáticos y sin ningún proveedor de mensajes. Los seis interruptores de avisos al destinatario (NTF) siguen
apagados y el negocio manda la liga de seguimiento desde su propio WhatsApp, con el botón «Enviar por WhatsApp» del
detalle de la orden (`TRK-WHATSAPP-SHARE-BUTTON-2026-12-24`). ACS solo sirve para los avisos automáticos
por correo (`GATE-004-CHANNELS`); GATE-004 sigue abierta para ellos y el paso a WhatsApp automático lo revisas el 15 de
febrero de 2027. Tampoco bloquea el despliegue: el workflow y las plantillas Bicep no usan ACS.

Qué se crea y qué no:

- Dos recursos vacíos en `rg-pv-pilot`: **Communication Services** y **Email Communication Services**. No cuestan nada
  mientras no se envíen correos (README §4: unos 0.00025 USD por correo).
- No se agrega dominio ni remitente, no se generan claves y no se tocan el workflow ni las plantillas Bicep. El
  `Worker` usará su identidad administrada; conectarlo (endpoint, remitente y rol de Azure) es un cambio posterior. El
  despliegue corre en modo incremental, así que no borra estos recursos.

**Ubicación de datos (Data location):** ACS no ofrece México, y la guía de correo de Microsoft indica
`United States`. Es donde ACS procesa el contenido de los correos y guarda el remitente: una transferencia
internacional. El aviso aprobado (`GATE-007-PRIVACY-NOTICE-2026-12-11`) dice que no hay transferencias internacionales
y deja apagados los avisos al destinatario, así que antes de enviar un correo hace falta una versión nueva del aviso y
su propia fila. Si prefieres otra ubicación, dímelo antes de crear los recursos. Usa la misma en los dos.

```bash
# Cloud Shell (bash), como Owner de la suscripción, con las variables de la sección 1 (RG).
# Si rg-pv-pilot aún no existe, haz antes 1.b.
az provider register --namespace Microsoft.Communication --wait
az extension add --name communication --upgrade

SUFFIX="$(openssl rand -hex 3)"        # 6 caracteres; anótalo
ACS_NAME="acs-pv-pilot-${SUFFIX}"
ECS_NAME="ecs-pv-pilot-${SUFFIX}"
DATA_LOCATION="United States"

az communication create --name "$ACS_NAME" --location "Global" \
  --data-location "$DATA_LOCATION" --resource-group "$RG"
az communication email create --name "$ECS_NAME" --location "Global" \
  --data-location "$DATA_LOCATION" --resource-group "$RG"

# Verificación: debe aparecer un recurso de cada tipo
az resource list --resource-group "$RG" --resource-type Microsoft.Communication/communicationServices -o table
az resource list --resource-group "$RG" --resource-type Microsoft.Communication/emailServices -o table
```

Después mándame los dos nombres (no son secretos) para el cambio que conecte el `Worker`.

> Antes de producción el correo pasa a otro proveedor (AI-10 `release_gates.PRODUCTION`). Cuál, lo decides después.

---

## Preguntas abiertas (consolidado)

1. ~~GATE-007~~: resuelto por `GATE-007-PRIVACY-NOTICE-2026-12-11` (Type `Gate resolution`, 2026-12-11);
   `PILOT_GATE_007_DECISION` ya puede apuntar a esa fila. Por tu respuesta U2 (`GATE-007-DRIVER-PROFILES-2026-12-24`)
   también basta para cargar perfiles de repartidor (paso 0.1). Antes de datos reales: llenar y publicar el aviso y
   poner su URL (paso 0.1 y 6.1).
2. ~~apps.settings.json~~: resuelto. Las versiones de política quedaron resueltas por el PR #174 (versión por
   empresa, `piloto-2026-10-v1`) y las reglas de elegibilidad de repartidores que aprobaste (G4, H2 y H3,
   `GATE-010-VEHICLE-ELIGIBILITY-PILOT-2026-10-20`) ya están en el archivo (paso 0.2). Los repartidores propios de
   cada negocio se asignan sin documentos (tu respuesta U1, DRV-DOC-PILOT-OWN-DRIVERS-2026-12-24, paso 0.2).
3. **Términos y privacidad web** (`PAQUETERIA_TERMS_VERSION`/`PAQUETERIA_PRIVACY_VERSION`/
   `PAQUETERIA_PRIVACY_NOTICE_URL`): ya están cableados (`web.parameters.json`, paso 6.1). **Bloquean el deploy**
   hasta que definas los tres valores: la versión del aviso es `2026-12-11` (el aviso aprobado, una vez publicado con
   tus datos), la URL es donde lo publiques y la versión de los términos sale de los términos vigentes.
4. **GATE-003 Google:** cuota diaria, tope mensual y umbrales del presupuesto; registrar la decisión.
5. **Restricción de aplicación de la Google key:** sin IP de salida fija documentada, ¿solo restricción
   por API más cuota?
6. ~~Transferencia de direcciones a Google~~: ya no es pregunta abierta. El aviso aprobado deja apagada la
   geocodificación con un proveedor; encenderla exige una versión nueva del aviso que nombre a Google y su propia fila
   (paso 5.2). GATE-003 (punto 4) sigue abierto.
7. ~~Orden de AuthCenter~~: corregido; README §6.1 ahora registra las URIs de `paquetenvia-web-prod`
   (paso 9) antes de la prueba de login (paso 11).
8. ~~README §6.1 paso 6~~: corregido; ahora nombra los cuatro secretos del owner
   (`authcenter-paquetenvia-client-secret`, `google-maps-api-key`, `public-tracking-link-key`,
   `paquetenvia-telemetry-pseudonym-key-1`).
9. **Prevent self-review** en el environment, con un único revisor.
10. **CAA en el DNS** de `paquetenvia.com`: el repo no lo menciona; revisar antes del `bind`.
11. **Clonar el repo en Cloud Shell** para usar `kv-firewall.sh` (repo privado). Hay alternativa manual
    en 5.3.
12. ~~README §9 desactualizado~~: corregido; los adaptadores ADP-001 constan como fusionados y pendientes
    solo de verificación contra Azure real.
13. **Ubicación de datos de ACS** (sección 8): ACS no ofrece México. ¿`United States` u otra? Enviar correos exige
    antes una versión nueva del aviso (sección 8). Los recursos no hacen falta para arrancar el piloto
    (`GATE-004-PILOT-MANUAL-SHARE-2026-12-11`, sección 8).
