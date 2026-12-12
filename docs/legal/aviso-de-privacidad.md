# Aviso de privacidad de Paquetenvia

**Versión 2026-12-11.** [NOMBRE COMPLETO O RAZÓN SOCIAL] trata los datos personales de quienes usan Paquetenvia y de
quienes envían o reciben pedidos con ella, solo para hacer y comprobar las entregas. Este aviso dice qué datos, para
qué, con quién se comparten y cómo ejercer sus derechos.

> **Nota interna (se borra al publicar).** Aprobado por el owner sin revisión de abogado:
> `GATE-007-PRIVACY-NOTICE-2026-12-11` en `docs/normative/v0.6/decision-log.md`. Antes de tratar datos reales hay que
> llenar `[NOMBRE COMPLETO O RAZÓN SOCIAL]`, `[DOMICILIO]`, `[CORREO DE PRIVACIDAD]` y `[URL DEL AVISO]`, publicarlo en
> esa URL y poner `2026-12-11` como versión del aviso en el despliegue. Describe el sistema como funciona en el piloto:
> negocios con su propio repartidor, sin avisos por WhatsApp o correo, sin llamadas enmascaradas, sin ubicación ni
> documentos del repartidor. Encender cualquiera de esas funciones exige una nueva versión.

## 1. Responsable y a quién aplica

**[NOMBRE COMPLETO O RAZÓN SOCIAL]**, con domicilio en **[DOMICILIO]**, es responsable del tratamiento de sus datos
personales en Paquetenvia, la plataforma de envíos que aquí llamamos "la plataforma". Para cualquier asunto sobre sus
datos escriba a **[CORREO DE PRIVACIDAD]**.

Este aviso aplica a estas personas:

| Persona | Relación con la plataforma |
| --- | --- |
| Destinatario | Recibe un pedido. Sus datos nos los da el negocio que le envía o le recoge algo, no usted directamente. |
| Contacto de recolección o devolución | Entrega un paquete al repartidor o lo recibe de vuelta. |
| Usuario de un negocio | Personal del negocio que entra al sistema para capturar pedidos, despachar, cobrar o consultar. |
| Repartidor | Hace las recolecciones y entregas del negocio. |
| Visitante de la página de seguimiento | Cualquier persona que abre un enlace de seguimiento de envío. |

## 2. Datos que tratamos

Solo tratamos los datos necesarios para hacer y comprobar cada entrega. No pedimos datos sensibles.

### Destinatarios y contactos de recolección o devolución

| Dato | Cómo lo obtenemos | Cómo lo protegemos |
| --- | --- | --- |
| Nombre | Lo captura el personal del negocio al crear el pedido | Cifrado |
| Teléfono | Igual | Cifrado |
| Correo electrónico (opcional, solo del destinatario) | Igual | Cifrado. Hoy no le enviamos nada a ese correo |
| Dirección y referencias para llegar | Igual | Cifrado |
| Ubicación del domicilio en el mapa | El personal marca el punto | Sin cifrar. Sirve para saber si el domicilio está en la zona de servicio |
| Datos del envío: número de guía, estado, fechas y horas, ventana de entrega, monto a cobrar y si se cobró | Los genera la plataforma | Solo los ve el negocio que solicitó el envío |
| Fotografías de recolección, de entrega y del lugar cuando no se pudo entregar | Las toma el repartidor | El teléfono reduce la foto y le quita la ubicación, la hora y el modelo del equipo antes de enviarla. Se guarda en almacenamiento privado y pasa un análisis de virus |
| Motivo de un intento fallido y su descripción | El repartidor y el personal del negocio | La descripción se guarda cifrada |

No recabamos su firma, su identificación oficial, el nombre de quien recibe ni datos de su dispositivo.

### Negocios y remitentes

| Dato | Cómo lo obtenemos | Cómo lo protegemos |
| --- | --- | --- |
| Descripción, peso, medidas y valor declarado del paquete | Los captura el personal | Sin cifrar. El sistema borra lo que parece un correo, un teléfono o una dirección. Pedimos no escribir nombres ni datos de salud en la descripción |
| Quién paga el envío y los montos | Los captura el personal y los calcula la plataforma | Solo los ve el negocio |
| Aceptación de los términos y de este aviso: versiones, fecha, hora y quién la registró | La registra el personal al crear el pedido | Registro que no se puede modificar, con huella digital |
| Confirmación de que el paquete no lleva artículos prohibidos | La registra el personal | Registro que no se puede modificar |
| Nombre legal y nombre comercial del negocio | Quien registra el negocio | Solo los ve el propio negocio |

### Usuarios de los negocios

| Dato | Cómo lo obtenemos | Cómo lo protegemos |
| --- | --- | --- |
| Identificador de su cuenta de inicio de sesión | Al iniciar sesión | Se guarda para reconocer su cuenta |
| Nombre y correo electrónico | Al iniciar sesión | No se guardan en la base de datos. Viven solo en la sesión cifrada, que dura 8 horas y nunca más de 24 |
| Si su correo está verificado y si usó un segundo factor | Al iniciar sesión | Dentro de la sesión cifrada |
| Negocios a los que pertenece, rol y estado | Los asigna un administrador | Acceso restringido |
| Invitaciones por correo | Las crea un administrador | Solo se guarda una huella del correo, nunca el correo. Vencen a los 7 días |
| Historial de acciones: qué hizo, cuándo y sobre qué pedido | Lo genera la plataforma | Bitácora que no se puede modificar, sin datos de contacto |

Para evitar abusos, la plataforma usa en memoria una huella de su cuenta o, antes de iniciar sesión, de su dirección
IP. No se guarda.

### Repartidores

| Dato | Cómo lo obtenemos | Cómo lo protegemos |
| --- | --- | --- |
| Cuenta de usuario | Como en la tabla anterior | Como en la tabla anterior |
| Perfil: negocio, ciudad, tipo de vehículo y estado | Lo carga el personal de la plataforma | En pantalla aparece como una referencia "DRV-", no con su nombre |
| Trabajo realizado: asignaciones, rutas, entregas, intentos fallidos, fotos tomadas y cobros registrados | Su uso de la app | Solo lo ve el negocio para el que reparte |
| Pagos que le calcula el negocio, si usa esa función | El personal de finanzas del negocio | Acceso restringido |

No recabamos su ubicación, sus documentos ni fotografías de usted. Para trabajar sin conexión, la app guarda en su
teléfono los datos de sus paradas asignadas y los borra cuando la parada deja de estar asignada o cuando cierra sesión.
Las fotos y acciones pendientes se guardan hasta enviarse, con un máximo de 72 horas.

### Visitantes de la página de seguimiento

La página muestra solo el número de guía, el estado del envío y la fecha y hora de cada cambio. Nunca muestra nombres,
direcciones, teléfonos ni datos del repartidor. El enlace funciona mientras el envío está en curso y hasta 24 horas
después de que termina. Su dirección IP se usa solo en memoria, convertida en una huella, para evitar abusos; nuestra
aplicación no la guarda. La página no usa cookies, analítica ni servicios de terceros.

### Datos sensibles y financieros

No pedimos datos sensibles. Podrían aparecer sin que los pidamos en una fotografía, como el empaque de un medicamento, o
en la descripción de un paquete. No los usamos para nada.

Tratamos montos de envíos, cobros contra entrega y pagos a repartidores. No recabamos tarjetas ni cuentas bancarias. Los
pagos a repartidores se tratan porque son necesarios para cumplir la relación con ellos, por lo que no requieren
consentimiento expreso.

## 3. Para qué usamos sus datos

Usamos sus datos solo para estas finalidades, todas necesarias para el servicio. No los usamos para publicidad,
mercadotecnia ni encuestas, y no los vendemos. Por eso no hay finalidades secundarias a las que tenga que negarse.

| Persona | Finalidades |
| --- | --- |
| Destinatarios y contactos de recolección o devolución | Crear y confirmar el envío; comprobar que el domicilio esté en la zona de servicio; asignarlo a un repartidor y darle los datos para recoger, entregar o devolver el paquete; dejar evidencia con fotografías; atender intentos fallidos, incidentes y reclamaciones; registrar el cobro contra entrega; mostrar el estado en la página de seguimiento |
| Negocios y remitentes | Las mismas, además de cobrar el servicio y conservar la evidencia de que se aceptaron los términos y este aviso |
| Usuarios de los negocios | Crear y administrar su cuenta; verificar su identidad y su segundo factor; aplicar los permisos de su rol; registrar quién hizo cada acción |
| Repartidores | Administrar su perfil y su acceso; asignarle trabajo y mostrarle sus paradas; registrar sus entregas, intentos fallidos y cobros; calcular sus pagos si el negocio usa esa función |
| Visitantes de la página de seguimiento | Mostrar el estado del envío y proteger la página contra abusos |
| Todos | Mantener la seguridad de la plataforma, investigar fallas y cumplir obligaciones legales y requerimientos de autoridades |

Ninguna decisión sobre usted se toma solo de forma automática. El sistema calcula precios con las tarifas vigentes y
filtra qué repartidores pueden recibir una entrega, pero la asignación la decide una persona.

**Fundamento.** Con usuarios, repartidores y negocios tratamos los datos para cumplir la relación que tenemos con
ustedes, por lo que estas finalidades no requieren su consentimiento. Los datos de destinatarios y contactos nos los da
el negocio, que nos asegura que puede compartirlos para entregar o recoger el pedido. Ponemos este aviso a su
disposición en la página de seguimiento de su envío; si no se opone, entendemos que consiente el tratamiento.

## 4. Con quién compartimos sus datos

Todos los datos se guardan en México, en la región México Central de Microsoft Azure. No hacemos transferencias
internacionales.

| Con quién | Qué y para qué | ¿Requiere su consentimiento? |
| --- | --- | --- |
| El negocio que solicitó el envío y su repartidor | Los datos necesarios para recoger, entregar o devolver el paquete y atender incidentes. El repartidor ve el nombre, la dirección, las referencias y el punto en el mapa solo mientras tiene la parada asignada | No, porque es necesario para cumplir el servicio que usted pidió |
| Microsoft Azure, nuestro proveedor de nube | Hospeda la aplicación, la base de datos, las fotografías, las llaves de cifrado y los registros técnicos. Solo trata los datos para darnos ese servicio | No, porque actúa por nuestra cuenta |
| Autoridades competentes | Lo que nos requieran conforme a la ley | No |

El inicio de sesión lo da AuthCenter, un servicio propio de [NOMBRE COMPLETO O RAZÓN SOCIAL], alojado también en Azure
México Central. No es un tercero.

La plataforma tiene funciones apagadas que usarían a otros proveedores: avisos por WhatsApp o correo, llamadas
enmascaradas entre repartidor y destinatario, y ubicación de direcciones con un servicio de mapas. Antes de encender
cualquiera publicaremos una nueva versión de este aviso.

## 5. Sus derechos ARCO

Usted puede **acceder** a sus datos, **rectificarlos** si están mal, pedir que los **cancelemos** u **oponerse** a que
los usemos.

**Cómo pedirlo.** Escriba a **[CORREO DE PRIVACIDAD]** con:

1. Su nombre y un medio para responderle.
2. Un documento que acredite su identidad o, si actúa por otra persona, la identidad y la representación de quien la
   representa.
3. Qué datos y qué derecho quiere ejercer.
4. Lo que nos ayude a encontrarlos: número de guía, fecha del envío o nombre del negocio.
5. Para rectificar, el cambio que pide y el documento que lo respalda.

**Plazos.** Le respondemos en un máximo de 20 días desde que recibimos la solicitud. Si procede, la cumplimos dentro
de los 15 días siguientes. Cada plazo se puede ampliar una sola vez por un periodo igual si el caso lo justifica.

**Costo y entrega.** Es gratis; solo cobramos la reproducción o el envío si pide copias físicas. Le entregamos sus
datos por correo electrónico, en un documento electrónico.

**Cuándo podemos negarnos.** Por ejemplo, si no se acredita su identidad, si no tenemos sus datos o si una ley lo
impide. Siempre explicamos la negativa.

**Qué pasa al cancelar.** Primero bloqueamos los datos: dejan de usarse y solo se conservan el tiempo que la ley exige
para responder por el tratamiento. Después los borramos y se lo avisamos. El historial del envío, la evidencia de
entrega, la aceptación de términos y la bitácora no se pueden modificar por seguridad; en ellos, cancelar consiste en
borrar las fotografías y los datos de contacto y dejar solo identificadores sin datos personales. No cancelamos datos
que debemos conservar por ley o que son necesarios para cumplir un contrato.

**Revocar su consentimiento.** Puede hacerlo en cualquier momento por el mismo correo. La revocación no tiene efectos
hacia atrás, y si el dato es necesario para el servicio ya no podremos prestárselo.

**Limitar el uso.** Como no usamos sus datos para publicidad, no tenemos lista de exclusión. Si quiere limitar algún
uso, escriba al mismo correo.

**Si no está conforme** con la respuesta, o no la recibe, puede iniciar un procedimiento de protección de derechos ante
la Secretaría Anticorrupción y Buen Gobierno dentro de los 15 días siguientes a la respuesta, o desde que venza el plazo
si no hubo respuesta.

## 6. Cookies y seguridad

No usamos cookies de publicidad ni de analítica, ni herramientas de terceros que recaben datos automáticamente. Solo
usamos lo indispensable para que funcione la sesión:

| Qué | Dónde | Para qué | Cuánto dura |
| --- | --- | --- | --- |
| Cookie de sesión | Sistema del negocio y app del repartidor | Mantener su sesión abierta. Solo contiene una clave aleatoria | Hasta cerrar el navegador; la sesión vence a las 8 horas o al cerrar sesión |
| Cookies de inicio de sesión | Al iniciar sesión | Proteger el inicio de sesión | Solo mientras inicia sesión |
| Almacenamiento local del navegador | App del repartidor | Trabajar sin conexión | Hasta que la parada deja de estar asignada, se cierra sesión o pasan 72 horas |
| Nada | Página de seguimiento | — | — |

Así protegemos sus datos:

- Nombre, teléfono, correo, dirección y descripciones de incidentes se cifran por separado, con llaves guardadas en
  Azure Key Vault.
- Cada negocio solo ve sus propios pedidos; la base de datos lo impone en cada consulta.
- La base de datos no tiene acceso público. Las fotografías se guardan en almacenamiento privado y pasan un análisis de
  virus.
- Los registros técnicos no guardan nombres, teléfonos, correos, direcciones ni coordenadas.
- Las acciones de mayor riesgo piden un segundo factor de autenticación.

Si ocurre una vulneración de seguridad que afecte de forma significativa sus derechos patrimoniales o morales, se lo
informaremos de inmediato.

## 7. Cuánto tiempo conservamos sus datos

Conservamos cada dato solo mientras sirve para las finalidades de este aviso o lo exige la ley. Al terminar su plazo lo
bloqueamos durante el tiempo de prescripción que corresponda y después lo borramos.

| Dato | Plazo |
| --- | --- |
| Nombre, teléfono, correo, dirección, referencias y punto en el mapa del destinatario o contacto | 90 días después de que termina el envío |
| Fotografías de recolección, entrega e intento fallido | 12 meses después del envío, o hasta resolver una reclamación si dura más |
| Descripción de incidentes | 90 días después de cerrar el incidente |
| Registro del envío, montos y cobros contra entrega, ya sin datos de contacto | 10 años, por obligaciones fiscales y mercantiles |
| Pagos a repartidores | 10 años, por obligaciones fiscales |
| Perfil del repartidor | Mientras reparta para el negocio y 1 año después |
| Cuenta de usuario | Mientras esté activa |
| Nombre y correo dentro de la sesión | Lo que dura la sesión: 8 horas, nunca más de 24 |
| Bitácora de acciones, sin datos de contacto | 10 años |
| Registros técnicos | 30 días |
| Respaldos de la base de datos | 14 días |

## 8. Cambios a este aviso y autoridad

Publicamos cada versión de este aviso en **[URL DEL AVISO]**, con su número de versión y su fecha. Si cambian las
finalidades, el responsable o con quién compartimos sus datos, lo informaremos antes de aplicar el cambio: a usuarios y
repartidores al iniciar sesión, y a destinatarios en la página de seguimiento.

La autoridad en protección de datos personales en posesión de particulares es la **Secretaría Anticorrupción y Buen
Gobierno**.

## 9. Versión corta

Estos dos textos remiten al aviso completo. Van donde la persona da o ve sus datos por primera vez. Si el negocio toma
pedidos por teléfono, puede leer el segundo en voz alta.

**Para el pie de la página de seguimiento:**

> Responsable: [NOMBRE COMPLETO O RAZÓN SOCIAL]. Usamos los datos de su envío solo para entregarlo y comprobar la
> entrega; no los usamos para publicidad. Para ejercer sus derechos ARCO escriba a [CORREO DE PRIVACIDAD]. Aviso de
> privacidad completo: [URL DEL AVISO].

**Para que el negocio lo envíe por WhatsApp al tomar un pedido:**

> Tu nombre, teléfono y dirección se usan solo para entregarte tu pedido con Paquetenvia. Aviso de privacidad:
> [URL DEL AVISO]

## Fuentes (no se publican)

- [Ley Federal de Protección de Datos Personales en Posesión de los Particulares](https://www.diputados.gob.mx/LeyesBiblio/pdf/LFPDPPP.pdf),
  publicada en el DOF el 20 de marzo de 2025, última reforma del 14 de noviembre de 2025. Consultada el 11 de diciembre
  de 2026: artículo 2, fracción XV (autoridad); 7 y 9 (consentimiento y sus excepciones); 15 (contenido del aviso); 31
  (plazos ARCO); 36 (transferencias sin consentimiento); 40 (procedimiento de protección de derechos).
- [Aviso integral (borrador)](aviso-de-privacidad-integral-borrador.md), [avisos simplificados
  (borrador)](aviso-de-privacidad-simplificado-borrador.md) y [reglas de retención
  (borrador)](reglas-de-retencion-borrador.md): describen lo que el sistema guarda y los plazos de los que sale la
  sección 7.
