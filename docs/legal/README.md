# Documentos legales

**Estado:** el [aviso de privacidad versión 2026-12-11](aviso-de-privacidad.md) está **aprobado por el owner** sin
revisión de abogado (`GATE-007-PRIVACY-NOTICE-2026-12-11` en el decision log). Antes de tratar datos reales falta que el
owner llene sus datos de responsable, lo publique en su URL y ponga esa versión y esa URL en el despliegue. Los demás archivos de
esta carpeta siguen siendo **borradores** y no resuelven nada; ningún texto de términos y condiciones está vigente
todavía.

### Aprobación del aviso (2026-12-11)

Conversación de voz del owner con Claude, 2026-12-11. Respuestas literales del owner:

> "No hace falta que alguien lo revise, sinceramente confío, confío completamente en el criterio que tienen ustedes
> ahorita en el punto en el que se encuentran. que hasta estoy casi seguro que pueden hacer el trabajo mejor que un
> abogado, así que eliminemos el abogado, por favor."
>
> "Más bien es adaptar lo que ellos ya hicieron a lo que yo necesito."
>
> "Sí, por favor, puedes subirlo a donde van."

El aviso aprobado adapta el [borrador integral](aviso-de-privacidad-integral-borrador.md) al piloto acordado ese día:
negocios que usan a su propio repartidor (`PILOT-OWN-DRIVER-BUSINESSES-2026-12-11`). La plataforma queda como
responsable de todos los datos, también los de destinatarios que captura el negocio, para que los negocios del piloto no
necesiten un aviso propio. Lo que el piloto deja apagado (avisos por WhatsApp o correo, llamadas enmascaradas,
geocodificación con un proveedor, ubicación y documentos del repartidor) no aparece en el aviso: encender cualquiera
exige una versión nueva.

## Antecedentes

Los avisos de privacidad y las reglas de retención existen por esta decisión del owner
(`docs/normative/v0.6/decision-log.md`):

> | 2026-09-27 | GATE-007-PRIVACY-DRAFT | Legal process decision | Literal: "Redacta aviso de privacidad". Claude drafts
> the privacy notice and retention rules for review by the owner's lawyer; the draft resolves nothing and no real PII
> enters the pilot until the owner records its approval | GATE-007, docs/legal | Project owner (2026-09-27, sesión de
> trabajo con el owner vía Claude Code) |

El borrador de términos y condiciones existe por la decisión D1 del owner (2026-10-20, sesión de trabajo con el owner
vía Claude Code; todavía no tiene fila en el decision log). Pregunta y respuesta literales:

> Pregunta: "El asistente de nueva orden dice que el cliente \"aceptó los términos\", pero no existe texto de términos y
> condiciones (la guía del despliegue lo pide). ¿Los redacto?"
>
> Respuesta: "Borrador para el abogado (Recommended)". Texto de la opción: "Igual que el aviso de privacidad: borrador
> en docs/legal con marcas de pendiente, que no resuelve nada hasta que tu abogado lo apruebe."
>
> Opción no elegida: "Los da mi abogado" ("No redacto nada; tu abogado entrega el texto y yo solo lo publico con su
> versión.")

Los redactó Claude para que los revise el abogado del owner. No son normativos: si contradicen un contrato de
`docs/normative/v0.6/`, manda el contrato. Ningún documento de esta carpeta cambia el comportamiento del sistema.

## Archivos

| Archivo | Contenido |
| --- | --- |
| [`aviso-de-privacidad.md`](aviso-de-privacidad.md) | **Aprobado (versión 2026-12-11).** Aviso integral del piloto, con su versión corta para la página de seguimiento y para WhatsApp (la página de seguimiento todavía no muestra la versión corta, solo el enlace al aviso). Faltan los datos del responsable y la URL |
| [`aviso-de-privacidad-integral-borrador.md`](aviso-de-privacidad-integral-borrador.md) | Aviso integral: responsable, datos por tipo de titular, finalidades, fundamento, encargados y transferencias, ARCO, revocación, cookies, cambios y fuentes legales |
| [`aviso-de-privacidad-simplificado-borrador.md`](aviso-de-privacidad-simplificado-borrador.md) | Tres avisos simplificados: asistente de órdenes, página de seguimiento y alta del repartidor |
| [`reglas-de-retencion-borrador.md`](reglas-de-retencion-borrador.md) | Plazos propuestos por dato, con tabla y columna, justificación, método de borrado y qué existe hoy en el código; tablas de solo inserción; trabajo técnico pendiente |
| [`terminos-y-condiciones-borrador.md`](terminos-y-condiciones-borrador.md) | Términos del servicio con los clientes que envían (decisión D1): aceptación, servicio, precio con IVA incluido, cobro contra entrega, artículos prohibidos, intentos y devolución, fotos de entrega, avisos al destinatario, llamadas enmascaradas, responsabilidad y reclamaciones, datos personales, suspensión, versiones y jurisdicción; notas legales para el abogado y fuentes |

Convenciones de los cuatro borradores (el aviso aprobado usa las mismas marcas para los datos del owner):

- `[RAZÓN SOCIAL]`, `[DOMICILIO]`, `[CORREO ARCO]`, `[CORREO DE ATENCIÓN]`, `[NOMBRE DEL SERVICIO]`, `[URL DEL AVISO]`,
  `[URL DE LOS TÉRMINOS]`, `[VERSIÓN]` y `[FECHA]` son espacios para datos del owner. No se inventaron.
- **[PENDIENTE: …]** marca una decisión del abogado o del owner.
- Los recuadros "Nota para revisión" apuntan al código o a la decisión que respalda cada afirmación. Se borran del texto
  final.

## Qué pide GATE-007

AI-10 (`docs/normative/v0.6/specs/AI-10_DECISIONS_AND_GATES.yaml`), severidad `BLOCKER_FOR_REAL_PII`:

> approved notice/lawful basis/retention/ARCO for customer PII, legal acceptance evidence, POD, driver documents and
> driver location telemetry; cryptographic erasure/access restriction rules

| Elemento | Dónde se trata | Estado del borrador |
| --- | --- | --- |
| Aviso | Aviso integral y simplificado | Redactado; faltan los datos del responsable |
| Fundamento | Aviso integral, sección 5 | Propuesto; el abogado decide la base para destinatarios |
| Retención | Reglas de retención, sección 3 | Plazos propuestos, ninguno aprobado; casi nada está implementado |
| ARCO | Aviso integral, sección 7; reglas de retención, sección 5 | Procedimiento redactado; no existen herramientas técnicas |
| Evidencia legal de aceptación | Aviso integral, sección 3.2; reglas de retención, secciones 3.2 y 4 | Descrita como existe (registro asistido, sin IP) |
| Evidencia de entrega (fotos) | Aviso integral, secciones 3.1 y 3.6; reglas de retención, secciones 3.2 y 4 | Plazo propuesto; sin política de borrado |
| Documentos del repartidor | Aviso integral, sección 3.4; aviso simplificado; reglas de retención, sección 3.3 | Método decidido (DRV-DOC-001-IN-PERSON-2026-11-02): despacho los revisa en persona y solo anota tipo, vencimiento, estado y quién lo revisó, sin fotos, copias ni números. Construido y apagado en el piloto: el aviso aprobado no lo incluye, así que encenderlo exige una versión nueva del aviso y su propia fila; plazo propuesto vigencia + 1 año, pendiente del abogado |
| Ubicación del repartidor | Aviso integral, sección 3.4; reglas de retención, sección 3.3 | La API existe y la app no la envía; pendiente decidir |
| Borrado criptográfico y restricción de acceso | Reglas de retención, secciones 2 y 4 | Explica qué permite el sobre de cifrado actual y qué no |

## Qué deben decidir el owner y el abogado

Identidad y papeles:

1. Razón social, domicilio, correo y persona o departamento de datos personales.
2. Cómo se identifica al responsable en la página pública sin contradecir GATE-001-NEUTRAL-PUBLIC-BRAND-2026-10-10.
3. Papel de cada organización: si la plataforma es responsable o encargada de los datos que capturan las empresas
   clientes, y cómo se trata el aliado que opera una orden ajena.
4. Si AuthCenter es parte del mismo responsable o una entidad aparte.

Fundamento y consentimiento:

5. Base legal para tratar los datos del destinatario, que no tiene relación directa con la plataforma, y si el
   remitente debe garantizar que puede darlos.
6. Si basta la aceptación asistida que registra el personal ("El cliente vio el desglose y aceptó…") y cómo se entrega
   el aviso al cliente en ese momento.
7. Si los pagos a repartidores necesitan consentimiento expreso (datos patrimoniales, LFPDPPP artículo 7).
8. Confirmar que el piloto no tiene finalidades secundarias.

Repartidores (ligado a GATE-008):

9. Si se habilita la ubicación del repartidor: base legal, consentimiento, horario, quién la ve, plazo y si se trata
   como dato sensible.
10. Documentos del repartidor: el owner ya decidió el método (DRV-DOC-001-IN-PERSON-2026-11-02): revisión en persona por despacho, sin fotos ni copias, solo los documentos que exige el vehículo (identificación, licencia, tarjeta de circulación y seguro; nunca antecedentes). Falta que el abogado confirme el texto del aviso y el plazo propuesto (vigencia del documento y 1 año después de terminar la relación).
11. Si aplican las reglas de trabajo en plataformas digitales de la Ley Federal del Trabajo (portabilidad de datos,
    política de gestión algorítmica).

Proveedores y transferencias:

12. Contratos o cláusulas de encargo con Microsoft, Google, Meta y Twilio, y dónde trata los datos cada uno.
13. Si alguna transferencia requiere la cláusula de aceptación del artículo 35.
14. Si se menciona el botón "Cómo llegar" (Google Maps en el teléfono del repartidor).

Retención y ARCO:

15. Cada plazo propuesto en las reglas de retención y la definición de "fin del envío".
16. Formato de solicitud ARCO y forma de verificar la identidad.
17. Cómo se avisará de cambios al aviso: hoy no existe un mecanismo en el sistema.

Otros:

18. Si siguen aplicando el Reglamento de 2011 y los Lineamientos del Aviso de Privacidad de 2013 con la ley de 2025.
19. Si las cookies técnicas requieren advertencia.
20. Metadatos EXIF de las fotos: resuelto por el owner (DRV-PROOF-PHOTO-REDUCE-2026-10-20). El teléfono reduce cada foto
    y le quita los metadatos (GPS, modelo del teléfono, hora) antes de guardarla; la evidencia guardada es esa foto
    reducida.
21. Trato de "usted" o "tú".

## Lo que sigue después de la aprobación

GATE-007 quedó resuelta el 2026-12-11 por `GATE-007-PRIVACY-NOTICE-2026-12-11` (tipo `Gate resolution`), que aprueba
el [aviso de privacidad versión 2026-12-11](aviso-de-privacidad.md). La fila `GATE-007-PRIVACY-DRAFT` sigue en el
decision log como historia y no resuelve la compuerta.

1. El despliegue del piloto exige esa fila: `PILOT_GATE_007_DECISION` ya puede valer
   `GATE-007-PRIVACY-NOTICE-2026-12-11`, y la verificación `gate-decision` de `tools/azr-001/env001_pilot_guards.py`
   imprime `ENV001_GATE_007=PASS GATE-007-PRIVACY-NOTICE-2026-12-11` (`docs/operations/env-001-pilot/README.md` §1).
2. Antes de tratar datos reales el owner llena en el aviso sus datos de responsable y su URL, lo publica en esa URL y
   pone `2026-12-11` en `webPrivacyVersion` y esa URL en `webPrivacyNoticeUrl` (`deploy/azure/pilot/web.parameters.json`,
   que el despliegue entrega como `PAQUETERIA_PRIVACY_VERSION` y `PAQUETERIA_PRIVACY_NOTICE_URL`); los dos valen hoy
   `OWNER_DECISION_REQUIRED` y el despliegue se detiene mientras sigan así. Ninguna página de `paquetenvia.com` sirve el
   aviso, así que se publica en otro sitio.
3. Enlace de la página de seguimiento al aviso: construido por `TRK-PRIVACY-NOTICE-LINK-2026-12-24` (respuestas del
   owner V2, W1, W2 y W3 del 2026-12-24). Todos los estados de la página terminan con un enlace «Aviso de privacidad»
   que abre el aviso completo en la URL configurada. La dirección y el aviso pueden nombrar la marca (W2, excepción solo
   para este enlace; GATE-001 sigue abierta). Por la respuesta W3 ("Solo el enlace"), la página **no** muestra la
   versión corta de la sección 9 ("Para el pie de la página de seguimiento"), que necesitaría el nombre o razón social
   del responsable y el correo de privacidad: queda pendiente y requiere otra decisión del owner.
4. Trabajo técnico de retención y ARCO (reglas de retención, sección 6). Mientras no exista, las solicitudes ARCO y los
   borrados se atienden a mano (`GATE-007-PRIVACY-NOTICE-2026-12-11`).
5. Perfiles de repartidor (MDM-001): por la respuesta U2 del owner (`GATE-007-DRIVER-PROFILES-2026-12-24`), el aviso
   aprobado cuenta como GATE-007 cerrado para que el personal de la plataforma cargue perfiles reales (negocio, ciudad,
   tipo de vehículo y estado) con `--gate-007-closed` del comando `master-data-gate` del migrador y
   `--allow-real-driver-profiles` de la carga (`docs/operations/env-001-pilot/README.md` §6.8).
6. Lo que el aviso deja fuera sigue apagado: ubicación del repartidor (DRV-003), documentos del repartidor
   (DRV-DOC-001), llamadas enmascaradas (VOICE-001, `Voice:Twilio:Gate007DecisionId`), avisos al destinatario (NTF) y
   geocodificación con un proveedor. Encender cualquiera exige una versión nueva del aviso y su propia fila en el
   decision log.

Cada paso tiene su propio PR y sus propias decisiones.

## Términos y condiciones (decisión D1)

El borrador **no resuelve nada**: no fija precios, límites, seguros ni datos de la empresa, y no está vigente. Hoy el
asistente de nueva orden registra que el cliente "aceptó los términos", pero el sistema no tiene ningún texto de
términos. Cada orden guarda solo un identificador de versión: en el asistente, el configurado en `webTermsVersion`
(`deploy/azure/pilot/web.parameters.json`), que vale `OWNER_DECISION_REQUIRED`; en la carga por CSV, el que trae el
archivo.

Lo principal que deben decidir el owner y el abogado (la lista completa está en las marcas **[PENDIENTE: …]** del
borrador):

1. Con quién se celebran: solo empresas o también personas. Con la tarifa ocasional puede contratar cualquier persona,
   y entonces aplica la Ley Federal de Protección al Consumidor.
2. Si basta la aceptación asistida, que registra el personal y no el cliente, y cómo se le pone el texto a disposición.
3. Tarifas, forma de pago del envío, facturación y cargos por reintento, devolución o cancelación (GATE-005, GATE-006 y
   GATE-010).
4. Plazo y forma de entregar al cliente el efectivo del cobro contra entrega.
5. Lista de artículos prohibidos (GATE-010) y si la confirmación del personal basta.
6. Responsabilidad: monto máximo, valor declarado, exclusiones, seguro (GATE-009) y el plazo de reclamación de
   72 horas frente a los plazos del Código de Comercio.
7. Obligación del cliente sobre el permiso del destinatario para recibir avisos por WhatsApp (decisión E4-P1).
8. Causas y procedimiento de suspensión.
9. Dónde se archiva el texto de cada versión, cómo se avisa de los cambios, ley aplicable y jurisdicción.
10. Los términos de los repartidores, propios, externos y de aliados, son un documento aparte (GATE-008). No se
    redactaron.

Después de la aprobación (no lo hace este cambio):

1. El owner registra la decisión en el decision log.
2. Se publica el texto aprobado en [URL DE LOS TÉRMINOS] y se archiva cada versión.
3. Se pone su versión en `webTermsVersion` mediante el proceso del owner. Las órdenes nuevas registran esa versión
   (`docs/operations/env-001-pilot/README.md`).
4. Cambios de interfaz para mostrar o enlazar los términos en el asistente de nueva orden; hoy no se muestran.
5. Si el owner lo decide, cambios técnicos que el borrador señala: que la carga por CSV use la versión vigente (hoy la
   toma del archivo), ver y descargar fotos de entrega para atender reclamaciones, y foto al cerrar una devolución.

## Mantenimiento

Los avisos y las reglas de retención describen el código al 2026-10-20 (con el correo opcional del destinatario de
AI-08 NTF-002); los términos, al 2026-10-20. Si un cambio
posterior altera qué datos personales se recaban, dónde se guardan, a quién se envían o cuánto duran, o lo que el
sistema registra al aceptar, cobra, entrega, devuelve o reclama, actualice estos documentos en el mismo PR.
