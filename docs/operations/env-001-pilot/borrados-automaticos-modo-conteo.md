# Borrados automáticos en modo conteo: runbook del piloto (OPS-006)

Para: el owner y el operador del piloto. Decisión: `RETENTION-DELETIONS-2026-12-26` (X9, «Primero solo contar
(Recommended)»); la alarma del §3 es `PRIVACY-RETENTION-ALARM-2026-12-27` (X30, «Agregar la alarma (Recommended)»).
Detalle técnico: `docs/development/ops-006-retention-deletions.md` y, para la alarma,
`docs/development/obs-002-pilot-observability.md`. Contrato: AI-24 `privacy_retention`.

## 1. Qué está encendido

`deploy/azure/pilot/apps.bicep` le da al Worker, y solo al Worker:

| Ajuste | Valor |
| --- | --- |
| `PrivacyRetention__Enabled` | `true` |
| `PrivacyRetention__DryRun` | `true` |

Los demás ajustes `PrivacyRetention__*` no se ponen y quedan con los valores del código: un ciclo cada hora, 100
organizaciones por página, lotes de 200 (20 órdenes en las fotos) y hasta 10 lotes por organización y paso. El guard
P19 de `tools/azr-001/env001_pilot_guards.py` exige esos dos valores y rechaza cualquier otro ajuste `PrivacyRetention__`
en cualquier carga de trabajo. `apps.settings.json` no puede tocarlos, porque el prefijo lo maneja la plataforma (P17).
Una prueba de `tools/azr-001/test_env001_pilot_guards.py` comprueba que ningún otro archivo de despliegue, workflow,
compose o `appsettings` nombre la sección.

**Qué hace en modo conteo:**

- Al arrancar el Worker y después cada hora, el job `privacy.retention` recorre todas las organizaciones. Por cada paso
  y regla cuenta dos cosas:
  - `due`: lo que ya cumplió su plazo;
  - `upcoming_14d`: lo que lo cumplirá en los próximos 14 días.
- No borra, no cambia y no audita nada.
- La pasada de validación de evidencias cuenta los objetos de `quarantine/` que llevan 7 días o más sin cambio, y no
  los borra.
- Mientras siga en modo conteo nada se borra solo. Los borrados que promete el aviso siguen siendo manuales, como dice
  GATE-007.

| Paso | Reglas | Plazo | Qué cuenta |
| --- | --- | --- | --- |
| `incidents_descriptions` | `incident_closed` | 90 días desde que se resolvió la incidencia | descripciones de incidencias resueltas o rechazadas |
| `locations_contacts` | `shipment_ended`, `no_activity`, `unused_quote`, `unreferenced_location` | 90 días desde el reloj de contacto de la orden, la creación de una cotización sin orden o la de una dirección que nada usa | direcciones con su contacto |
| `pricing_quote_fingerprints` | la del registro de la cotización | cuando sus dos direcciones ya se borraron | huellas de cotización |
| `custody_proof_objects` | `shipment_ended`, `no_activity` | 330 días desde el reloj de fotos de la orden | evidencias con archivo guardado |
| `orders_transition_reasons` | `shipment_ended`, `no_activity` | 90 días desde el reloj de contacto de la orden | motivos escritos al cambiar el estado de una orden desde la pantalla de operación |

Qué no esperar:

- **Retenciones.** Un registro retenido no aparece en los conteos aunque haya pasado su plazo: una orden en
  `CLAIM_OPEN` o con una incidencia abierta o en investigación. Aparece en el ciclo siguiente a que termine la
  retención.
- **Huellas.** En modo conteo `pricing_quote_fingerprints` cuenta 0: solo cuenta cotizaciones cuyas dos direcciones ya
  se borraron.
- **Motivos.** `orders_transition_reasons` cuenta filas: una por cada cambio de estado con motivo escrito por despacho
  o un administrador. Los códigos fijos del repartidor y el cierre automático no escriben fila, así que no cuentan.
  Tampoco cuenta un cambio de estado anterior a esta versión: no tiene fila.
- **Fotos con llave rara.** El conteo no detecta una foto cuya llave no es la que el sistema deriva (`KEY_MISMATCH`).
  Eso solo se descubre al borrar.

## 2. Dónde leer los conteos

**El piloto no exporta métricas.** La exportación a Application Insights está apagada
(`TelemetryExport__Enabled=false`, OBS-003), así que las métricas del job no salen del Worker:
`privacy.retention.records`, `privacy.retention.cycles` y `privacy.retention.quarantine`. Los conteos se leen en los
logs de consola del Worker, que sí llegan al workspace de Log Analytics del piloto. Para consultarlos: portal → el
workspace del piloto → *Logs*.

El job escribe estas líneas, con nombres fijos y números. Nunca escribe identificadores, direcciones, nombres ni
teléfonos.

| Línea | Cuándo |
| --- | --- |
| `Privacy retention cycle <resultado> (dry run True): due N, upcoming N, erased 0, skipped N, failed N over N visited.` | Una por ciclo, solo si algún número es mayor que cero. `<resultado>` es `drained` (bien), `capped` (llegó a su tope y dejó registros para el ciclo siguiente; solo con el borrado real, §3) o `failed`; `visited` son las organizaciones recorridas. |
| `Privacy retention step <paso> rule <regla> (dry run True): due N, upcoming N, erased 0, skipped N, failed N.` | Una por paso y regla con algún número mayor que cero, en el orden en que corren los pasos. |
| `Privacy retention cycle failed: <motivo>.` | Solo si el ciclo terminó como fallo; ver §3. |
| `Privacy retention cycle could not run: <tipo de error>.` | Solo si el ciclo no pudo ni empezar; ver §3. |
| `Scheduled job privacy.retention cycle finished with outcome success` (o `failure`) `in N ms.` | En cada ciclo (evento 4602). Es lo que leen las alertas y el libro de OBS-002. |

**Si el job no escribe nada, todo está bien.** Si solo aparece la línea 4602 con `success`, el job corrió y no encontró
nada vencido, próximo ni fallido. Es lo normal en las primeras semanas del piloto.

**Consulta 1: todas las líneas del job, más recientes primero.**

```kusto
ContainerAppConsoleLogs_CL
| where TimeGenerated > ago(2d)
| where ContainerAppName_s == "ca-pv-pilot-worker"
| where Log_s contains "Privacy retention" or Log_s contains "privacy.retention"
| extend e = parse_json(Log_s)
| project TimeGenerated, Nivel = tostring(e.LogLevel), Mensaje = tostring(e.Message)
| order by TimeGenerated desc
```

**Consulta 2: los conteos por paso y regla de cada ciclo.**

```kusto
ContainerAppConsoleLogs_CL
| where TimeGenerated > ago(2d)
| where ContainerAppName_s == "ca-pv-pilot-worker" and Log_s contains "Privacy retention step"
| extend e = parse_json(Log_s)
| project TimeGenerated, Paso = tostring(e.State.Step), Regla = tostring(e.State.Rule),
    Vencidos = toint(e.State.Due), Proximos14d = toint(e.State.Upcoming), Omitidos = toint(e.State.Skipped),
    Fallidos = toint(e.State.Failed)
| order by TimeGenerated desc, Paso asc, Regla asc
```

Las líneas de un mismo ciclo salen con segundos de diferencia. Un paso o una regla sin ninguna línea en ese ciclo contó
cero.

**Resultados por ciclo.** Están en el libro *Paquetenvia pilot operations (OBS-002)*, cuadro *Worker job outcomes
(24 h)*, renglones `privacy.retention`: cuántos ciclos y cuándo fue el último, por resultado. La línea 4602 dice
`success` o `failure`. La línea del job dice `drained`, `capped` o `failed`; un ciclo `capped` no es un fallo, así que
su línea 4602 dice `success`.

**Consulta 3: los ciclos terminados y los topados.** Es lo mismo que cuenta la alerta del §3.

```kusto
ContainerAppConsoleLogs_CL
| where TimeGenerated > ago(2d)
| where ContainerAppName_s == "ca-pv-pilot-worker"
| where Log_s has "4602" or Log_s has "capped"
| extend e = parse_json(Log_s)
| where (toint(e.EventId) == 4602 and tostring(e.State.Job) == "privacy.retention")
    or (tostring(e.Category) == "Paqueteria.Infrastructure.Privacy.Retention.PrivacyRetentionJob"
        and tostring(e.State.Outcome) == "capped")
| project TimeGenerated, Resultado = iff(toint(e.EventId) == 4602, tostring(e.State.Outcome), "capped"),
    Mensaje = tostring(e.Message)
| order by TimeGenerated desc
```

## 3. Qué significa cada motivo y qué hacer

Cuando un ciclo termina como fallo, la línea 4602 dice `failure`. La alerta `sqr-pv-pilot-job-failure` revisa cada 15
minutos la última hora y manda un correo al dispararse y otro al resolverse. El job corre cada hora, así que mientras
la causa siga, la alerta queda disparada; entre dos ciclos puede resolverse y volver a dispararse.

> **Cuidado:** mientras la alerta esté disparada por este job, la falla de otro job del Worker no manda un correo
> nuevo. Revisa el cuadro *Worker job outcomes (24 h)* para ver qué jobs fallan.

Si hay varias causas a la vez, el motivo es el primero que aplica, en este orden: pasos fallidos, registros omitidos,
registros vencidos en modo conteo.

### `DRY_RUN_RECORDS_DUE: n`

**Qué significa:** hay `n` registros, sumando todos los pasos, que ya cumplieron su plazo y siguen sin borrarse porque
el job solo cuenta. El ciclo termina como fallo a propósito, para que la alerta lo muestre. Se repite cada hora
mientras esos registros sigan ahí.

- **Direcciones, contactos, descripciones de incidencias y motivos de cambio de estado** (90 días): esos registros ya
  pasaron el plazo del aviso.
- **Fotos:** el plazo de 330 días ya descuenta los 30 días en que Blob guarda una copia recuperable de una foto
  borrada. Quedan solo 5 días de holgura antes de los 12 meses del aviso.

**Qué hacer:**

1. Con la consulta 2, mira qué paso y qué regla tienen `Vencidos` mayor que cero.
2. Si son datos reales, el cambio a borrado real ya va tarde. Haz la revisión del §5 y aprueba el cambio cuanto antes.
   Hasta que se despliegue, esos datos siguen guardados más tiempo del que promete el aviso.
3. Si son datos de prueba de antes del piloto, el cambio también los borra. No hace falta tocarlos a mano.

### `PRIVACY_RETENTION_RECORDS_SKIPPED: n`

**Qué significa:** hay `n` registros vencidos que el job no podría borrar aunque no estuviera en modo conteo. En modo
conteo hoy solo lo causa una dirección vencida que no tiene ni zona operativa ni área de servicio (paso
`locations_contacts`): al borrarla no hay un punto que poner en lugar del suyo. Después del cambio a borrado real
también lo causan:

- una foto cuya llave no es la que el sistema deriva (`KEY_MISMATCH`);
- el almacén de evidencias apagado.

**Qué hacer:**

- No cambies datos en la base a mano.
- Pide a quien mantiene el sistema que revise esos registros. Pásale la línea del paso y la regla con su conteo, que
  no lleva datos de personas.
- Mientras sigan omitidos no se borran, y cada ciclo sigue terminando como fallo.
- Antes de aprobar el cambio, `Omitidos` debe ser 0.

### `PRIVACY_RETENTION_STEPS_FAILED: n (tipos)`

**Qué significa:** un paso falló en `n` combinaciones de organización y paso. Entre paréntesis van solo los nombres de
las clases de error. La transacción que falló se deshizo; en modo conteo no hay nada que deshacer. Las demás
organizaciones y pasos siguieron, y el ciclo siguiente lo vuelve a intentar.

**Qué hacer:** si se repite varios ciclos seguidos, pásale a quien mantiene el sistema la línea del motivo y las líneas
de los pasos con `Fallidos` mayor que cero. Antes de aprobar el cambio no debe haber fallos.

### `could not run: <tipo de error>`

**Qué significa:** el ciclo no pudo ni empezar. Por ejemplo, la base no respondió, o la función que lista las
organizaciones no estuvo disponible o devolvió algo fuera de contrato.

**Qué hacer:**

- Revisa que el Worker esté sano. Su chequeo de disponibilidad `privacy_retention` comprueba que el Worker puede
  ejecutar esa función.
- Si se repite, pásale la línea a quien mantiene el sistema.

### Alerta `sqr-pv-pilot-privacy-retention`: el job dejó de correr o un ciclo quedó topado

Llega al mismo correo de alertas. Azure la revisa cada 15 minutos sobre las últimas 3 horas y manda un correo al
dispararse y otro al resolverse. Tiene dos causas. En el correo, abre la alerta y entra a *View query results*: la
columna que no es cero dice cuál fue.

| Columna | Qué significa |
| --- | --- |
| `Cycles` = 0 | En 3 horas el job no terminó ningún ciclo: dejó de correr. |
| `CappedCycles` mayor que 0 | En las últimas 3 horas, al menos un ciclo terminó topado. |

> **Cuidado:** mientras la alerta esté disparada por una causa, la otra no manda un correo nuevo. Revisa las dos
> columnas, o la consulta 3, hasta que se resuelva.

**`Cycles` = 0: el job no terminó ningún ciclo en 3 horas.**

**Qué significa:** el job corre cada hora, y en 3 horas no apareció ninguna línea 4602 de `privacy.retention`, ni con
`success` ni con `failure`. Un ciclo que falla sí cuenta como terminado: ese caso lo avisa `sqr-pv-pilot-job-failure`.
Mientras el job no corra, nada se cuenta ni se borra, y los conteos `upcoming` no avisan de nada (§6).

Causas posibles:

- el Worker está caído o reiniciándose (suele llegar también `sqr-pv-pilot-readiness`);
- el job está apagado: el Worker escribió `Privacy retention is disabled.` al arrancar, por ejemplo después del comando
  de emergencia del §7;
- un ciclo se quedó trabado y no termina;
- los logs del Worker no llegan al workspace, por ejemplo porque ese día se alcanzó el tope de 0.3 GB de Log Analytics.
  Entonces se disparan también las otras alertas que esperan líneas, como `sqr-pv-pilot-outbox-lag`.

**Qué hacer:**

1. Revisa que la revisión del Worker esté sana y, en *Worker job outcomes (24 h)* o con la consulta 3, cuándo terminó el
   último ciclo de `privacy.retention`.
2. Con la consulta 1, busca `Privacy retention is disabled.` o un `could not run` que se repite.
3. Si el job se apagó a propósito, la alerta se quita como dice el §7.
4. Si el Worker está sano y el job sigue sin ciclos, pásale a quien mantiene el sistema la hora del último ciclo.

En un despliegue nuevo, la primera revisión de la alerta puede llegar antes que la línea del primer ciclo al workspace.
Entonces llega un correo de disparo y, unos 15 minutos después, el de resolución. No hay que hacer nada.

**`CappedCycles` mayor que 0: un ciclo terminó topado.**

**Qué significa:** el ciclo borró lo más que puede borrar en una hora (hasta 10 lotes por organización y paso, de 200
registros, o de 20 órdenes en las fotos) y todavía quedaron registros vencidos para el ciclo siguiente. No es un fallo:
la línea 4602 dice `success` y la línea del job dice `capped`. En modo conteo no pasa, porque nada se borra; solo
puede pasar después del cambio a borrado real.

**Qué hacer:**

- **Justo después del cambio a borrado real** es lo esperado: los primeros ciclos borran por lotes lo acumulado (§5,
  punto 8). La alerta queda disparada mientras algún ciclo de las últimas 3 horas termine topado, y se resuelve sola
  unas 3 horas después del último.
- **Si sigue disparada más de un día, o aparece cuando ya no había atraso,** el job borra menos de lo que vence, y
  algunos registros pueden quedarse más tiempo del que promete el aviso. Con la consulta 2, mira qué paso y qué regla
  tienen `Vencidos`, y pásale esas líneas a quien mantiene el sistema; no llevan datos de personas. Borrar más por hora
  es un cambio revisado de `apps.bicep` y del guard P19.

## 4. Cuarentena

**Qué cuenta la regla:** la cuarentena son las fotos subidas que nunca se aceptaron. En cada pasada de validación de
evidencias, cada objeto de `quarantine/` con 7 días o más desde su último cambio suma uno a
`privacy.retention.quarantine` con `outcome=due`. La pasada corre cada pocos segundos (5 por omisión) mientras el Worker
funciona, y espera más después de un error. En modo conteo el objeto no se borra y la validación sigue igual que antes.

Los otros resultados de esa métrica:

| `outcome` | Qué significa |
| --- | --- |
| `age_unknown` | El almacén no dio fecha de cambio. Un objeto así nunca se borra. |
| `deleted` | Se borró. Solo pasa después del cambio a borrado real. |
| `failed` | No se pudo borrar. Solo pasa después del cambio. Además escribe el log `A quarantine object past its retention could not be deleted.` y la siguiente pasada lo reintenta. |

**Cómo leerla:**

- `due` cuenta cada vez que una pasada ve el objeto, no objetos distintos. Mientras esos objetos sigan ahí, crece en
  cada pasada.
- En el piloto esta métrica no sale del Worker, porque la exportación está apagada. En modo conteo la regla tampoco
  escribe log.
- Ninguna alerta cubre la cuarentena: la pasada de validación no es un job programado.

**Cuántos objetos borraría hoy la regla:** lístalos desde Cloud Shell. El comando solo cuenta y no muestra nombres.
Necesitas el rol *Storage Blob Data Reader* en la cuenta o en el contenedor `proofs`. Dalo solo mientras lo usas y
quítalo después, como con los roles del README §6.4 y §6.6.

```bash
corte=$(date -u -d '7 days ago' +%Y-%m-%dT%H:%M:%S)
az storage blob list --account-name <cuenta> -c proofs --prefix 'quarantine/' --auth-mode login --num-results '*' \
  --query "[].properties.lastModified" -o tsv | awk -v c="$corte" 'substr($0, 1, 19) <= c' | wc -l
```

Ese número es, aproximadamente, lo que la primera pasada borrará después del cambio a borrado real. Este comando no
se ha corrido contra el Azure real.

## 5. Qué revisa el owner antes de aprobar el cambio a borrado real

El cambio a borrado real es un PR posterior y revisado:

- `PrivacyRetention__DryRun` pasa a `'false'` en `apps.bicep`;
- el guard P19 cambia en el mismo PR;
- después se promueve a `main` y se despliega con el workflow del piloto (README §6.2).

Antes de aprobarlo, revisa:

1. **El job corre.** En *Worker job outcomes (24 h)*, `privacy.retention` tiene ciclos de la última hora, y la revisión
   del Worker está sana.
2. **La alarma está desplegada.** En Azure Monitor → *Alerts* → *Alert rules* del grupo de recursos del piloto existe
   `sqr-pv-pilot-privacy-retention`, habilitada y sin dispararse (§3). Así lo pediste en X30: la alarma se fusiona
   antes de apagar el modo conteo.
3. **Sin fallos.** En los días que revises no hay ningún `PRIVACY_RETENTION_STEPS_FAILED` ni `could not run`.
4. **Sin omitidos.** `Omitidos` es 0 en todos los pasos.
5. **Los números tienen sentido** frente a lo que sabes del piloto:
   - `locations_contacts` solo cuenta direcciones cuyo reloj tiene 76 días o más (90 menos los 14 de `upcoming`): el
     envío dejó de cambiar, o la cotización sin orden o la dirección guardada se crearon, hace 76 días o más;
   - `incidents_descriptions` solo cuenta si hubo incidencias resueltas hace 76 días o más;
   - `orders_transition_reasons` solo cuenta motivos de órdenes cuyo reloj tiene 76 días o más, como
     `locations_contacts`;
   - `custody_proof_objects` no debe contar nada antes de 316 días después de la primera foto de evidencia (330 menos
     14);
   - `pricing_quote_fingerprints` cuenta 0.

   Si algo cuenta antes de tiempo, no apruebes: repórtalo.
6. **Cuarentena.** Sabes cuántos objetos de cuarentena se borrarán (§4).
7. **Entiendes que no se puede deshacer:**
   - en la dirección queda «Dirección borrada», y el punto pasa a la zona o al área de servicio;
   - se borran el contacto de la dirección, la descripción de la incidencia y el motivo de cambio de estado (la fila
     entera; el historial de la orden no cambia);
   - el archivo de la foto se borra; el registro de la evidencia queda, pero la descarga interna la trata como
     inexistente;
   - la foto borrada queda recuperable 30 días en el borrado temporal de Blob, pero no se restaura (README §6.4);
   - una restauración de la base a un punto anterior trae de vuelta lo borrado, y el job lo vuelve a borrar en el ciclo
     siguiente (en una hora o menos), con sus filas de auditoría otra vez.
8. **El primer ciclo después del cambio.** Borra todo lo vencido por lotes: hasta 10 lotes por organización y paso en
   cada ciclo, de 200 (de 20 órdenes en las fotos). Si queda más, la línea del ciclo dice `capped`, el ciclo siguiente
   sigue y la alerta `sqr-pv-pilot-privacy-retention` lo avisa hasta que se ponga al día (§3).
9. **La fecha límite** (§6) no ha pasado, o el cambio va con prisa.

## 6. Fecha límite

El cambio a borrado real tiene que estar **fusionado y desplegado en el piloto antes de que se cumplan 90 días del
primer envío real**. En rigor, cuenta desde la primera cotización real: una cotización que no se volvió orden, y una
dirección guardada por la API, cuentan 90 días desde que se crearon. Anota esa fecha cuando ocurra.

Los conteos `upcoming` avisan 14 días antes, pero no sustituyen a la fecha:

- solo avisan si el job está corriendo (si deja de correr, la alerta del §3 avisa en 3 horas);
- desplegar lleva su tiempo: promover a `main`, esperar el 13/13 de Foundation CI y correr el workflow (README §6.2).

## 7. Cómo detener el job

**Por la vía revisada:**

1. En `apps.bicep`, pon `PrivacyRetention__Enabled` en `'false'`.
2. En el mismo PR, cambia `PRIVACY_RETENTION_PILOT_SETTINGS` en `tools/azr-001/env001_pilot_guards.py` (guard P19).
   Sin ese cambio, el guard detiene el despliegue.
3. En el mismo PR, quita la regla `sqr-pv-pilot-privacy-retention` de `deploy/azure/pilot/observability.bicep`: con el
   job apagado se dispararía cada 3 horas. El guard P21 la rechaza mientras el job esté apagado.
4. Promueve y despliega (README §6.2).
5. Un despliegue no borra una regla que ya existe, así que bórrala desde Cloud Shell. Este comando no se ha corrido
   contra el Azure real.

   ```bash
   az monitor scheduled-query delete -g <grupo de recursos> -n sqr-pv-pilot-privacy-retention --yes
   ```

Al arrancar, el Worker escribe `Privacy retention is disabled.`:

- el job no corre;
- la regla de la cuarentena se apaga;
- el chequeo `privacy_retention` responde sano sin tocar la base.

**De emergencia, sin esperar un despliegue,** desde Cloud Shell:

```bash
az containerapp update -n ca-pv-pilot-worker -g <grupo de recursos> --set-env-vars PrivacyRetention__Enabled=false
```

- Crea una revisión nueva del Worker con el job apagado.
- La alerta `sqr-pv-pilot-privacy-retention` se dispara unas 3 horas después (§3). Para que no siga avisando mientras
  el job está apagado, deshabilítala:

  ```bash
  az monitor scheduled-query update -g <grupo de recursos> -n sqr-pv-pilot-privacy-retention --disabled true
  ```

- La siguiente corrida del workflow vuelve a poner los valores de `apps.bicep` y de `observability.bicep`: el job y la
  alerta vuelven a encenderse. Por eso, después haz el cambio por la vía revisada.
- Estos comandos no se han corrido contra el Azure real.

**Si además la base debe dejar de exponer la función que lista las organizaciones,** corre esto con la credencial de
despliegue, solo cuando el job ya esté apagado (con el job encendido, el chequeo de disponibilidad del Worker
fallaría):

```sql
REVOKE EXECUTE ON FUNCTION security.list_retention_organizations(uuid,integer) FROM paqueteria_worker;
```

**Volver al modo conteo después del cambio:** es otro PR revisado, que pone `PrivacyRetention__DryRun` en `'true'` y
cambia P19.

Lo que ya se borró no vuelve.
