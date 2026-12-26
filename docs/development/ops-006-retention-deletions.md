# OPS-006: borrados automáticos por plazo de retención

Decisión: `RETENTION-DELETIONS-2026-12-26` (aviso de privacidad aprobado, §7). ADR:
[`docs/adr/ADR-OPS-006-RETENTION-DELETIONS.md`](../adr/ADR-OPS-006-RETENTION-DELETIONS.md). Ítem de backlog: OPS-006
(AI-08). Contrato de runtime: AI-24 `privacy_retention`.

Esta nota crece con cada PR del ítem. Hoy cubre el descubrimiento, el job del Worker y el primer paso (descripciones de
incidencias). Las direcciones y contactos, la huella de la cotización y las fotos llegan en PRs posteriores.

## Qué hace

Un job del Worker (`privacy.retention`) recorre las organizaciones y, en cada una, ejecuta los pasos de borrado
registrados en orden fijo. Cada paso cuenta lo que ya cumplió su plazo (`due`) y lo que lo cumplirá en los próximos 14
días (`upcoming_14d`) y, si el job no está en modo conteo, borra lo que cumplió su plazo.

| Paso | Regla | Plazo | Qué borra |
| --- | --- | --- | --- |
| `incidents_descriptions` | `INCIDENT_CLOSED` | 90 días desde `resolved_at` | `description_ciphertext` y `pii_key_version` de las incidencias `RESOLVED`/`REJECTED` |

Retenciones (X6): una orden en `CLAIM_OPEN`, o con alguna incidencia `OPEN` o `INVESTIGATING`, detiene el borrado de las
descripciones de sus incidencias. La retención solo retrasa: cuando termina, el siguiente ciclo borra lo que ya cumplió
su plazo, sin sumar días.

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
   - pone en `NULL` la descripción y su versión de llave, revisando de nuevo el plazo y las retenciones;
   - escribe una fila de auditoría por orden en la misma transacción: acción
     `privacy.retention.incident_descriptions_erased`, entidad `order`, sin actor, con `decision`, `decision_date`,
     `rule`, `term_days`, `clock_at` (la `resolved_at` más reciente del lote), `erased: ["INCIDENT_DESCRIPTION"]` e
     `incident_count`. Sin datos personales.
5. Un paso que falla en una organización se cuenta (solo el tipo de excepción) y el ciclo sigue con las demás.

Volver a ejecutarlo no cambia nada: el `WHERE` ya no encuentra filas y no se escribe auditoría.

Carrera aceptada: una incidencia abierta mientras un lote está en curso no lo detiene, porque ambas transacciones toman
`FOR SHARE` sobre la orden. El lote solo borra descripciones que ya cumplieron 90 días; la incidencia nueva detiene los
lotes siguientes.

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
(`DRY_RUN_RECORDS_DUE: n`) para que la alerta de jobs del Worker lo muestre. El piloto lo enciende en un PR posterior
(`apps.bicep`), primero en modo conteo.

## Observabilidad

- Meter `Paquetenvia.Privacy.Retention`: `privacy.retention.cycles` (`outcome`: `drained`, `capped`, `failed`) y
  `privacy.retention.records` (`step`, `rule` en minúsculas, `outcome`: `due`, `upcoming_14d`, `erased`, `skipped`,
  `failed`). Solo se emiten conteos mayores que cero.
- Un log por ciclo con conteos (`Outcome`, `DryRun`, `Due`, `Upcoming`, `Erased`, `Skipped`, `Failed`, `Visited`).
  Nunca identificadores ni datos personales.
- Health check `privacy_retention` (tag `ready`): `Healthy` si está apagado, sin tocar la base; encendido, comprueba que
  el Worker puede ejecutar la función de descubrimiento.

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

Azure: el puente E-002 del lane Organizations comprueba `SET` y concede `CREATE` temporal en `security` a los dos
ejecutores del lane (registro y retención) solo mientras el lane está pendiente. En una base del piloto anterior a este
cambio, un administrador crea antes `paqueteria_retention_executor NOLOGIN BYPASSRLS` con `SET` para el rol de
despliegue; sin eso el lane se detiene con `E002_EFFECTIVE_ROLE_CAPABILITY_MISSING roles=paqueteria_retention_executor`
sin escribir nada.

## Rollback

1. `PrivacyRetention:Enabled=false` (o `DryRun=true`) y reiniciar el Worker.
2. Si la base debe dejar de exponer el descubrimiento, con la credencial de despliegue:
   `REVOKE EXECUTE ON FUNCTION security.list_retention_organizations(uuid,integer) FROM paqueteria_worker;`
3. Lo borrado no se recupera; las filas de auditoría son append-only.

## Pruebas

- `Paqueteria.UnitTests`: `PrivacyRetentionTests` (plazos, paginación y orden de PostgreSQL, pasos en orden, fallos
  por paso, validación de resultados y del modo conteo, opciones, composición del Worker, resultados del job y
  métricas, carga de auditoría que pasa intacta por el redactor y SQL del paso de incidencias).
- `Paqueteria.ContractTests`: `PrivacyRetentionPostgreSqlContractTests` (catálogo y ACL de la función, solo el Worker
  la ejecuta, orden y cursor, límites; down/up del lane en una base aislada; health check; paso de incidencias con
  89/90/91 días, conteo sin escrituras, una auditoría por orden, idempotencia, retenciones y su fin, aislamiento de
  tenant y de operador, lotes con tope, rollback si falla la auditoría y el ciclo en modo conteo) y las pruebas de
  despliegue E-002 del lane Organizations (`DatabaseBaselineDeploymentContractTests`).
