/**
 * TRK-WHATSAPP-SHARE-BUTTON-2026-12-24 (project owner, V3 "Construirlo ya (Recommended)", W4 "Texto aprobado + liga
 * (Recommended)" and W5 "No incluirlo (Recommended)"): «Enviar por WhatsApp» on the order's tracking link panel opens
 * the business user's own WhatsApp with the message already written, which the user can edit before sending it. The
 * platform sends nothing, calls no provider and logs nothing (GATE-004-PILOT-MANUAL-SHARE-2026-12-11).
 *
 * The message is the AI-24 templates.email.bodies recipient.tracking-link text, the version without a button of the
 * notice the owner approved (E4-P6, E4-P14), with {{1}} the order's número de guía, then the tracking link on the line
 * below. It is neutral and names no brand while GATE-001 is open (AI-07 public_tracking.branding), carries no privacy
 * line (W5) and no recipient phone: `wa.me` without a number lets the business pick the contact.
 */
export const trackingLinkShareBody =
  "Hola. Hay un envío para ti con número de guía {{1}}. Puedes ver cómo va en cualquier momento en el enlace de abajo. Si no esperabas este envío, ignora este mensaje.";

export const trackingLinkShareLabel = "Enviar por WhatsApp";

/** The approved text with the número de guía, then the tracking link on a line of its own. */
export function trackingLinkShareText(publicId: string, url: string): string {
  return `${trackingLinkShareBody.replace("{{1}}", () => publicId)}\n${url}`;
}

/** `https://wa.me/?text=…`: no phone number, the whole message percent-encoded. */
export function whatsAppShareHref(publicId: string, url: string): string {
  return `https://wa.me/?text=${encodeURIComponent(trackingLinkShareText(publicId, url))}`;
}
