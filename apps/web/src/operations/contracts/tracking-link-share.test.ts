import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, expect, it } from "vitest";
import {
  trackingLinkShareBody,
  trackingLinkShareLabel,
  trackingLinkShareText,
  whatsAppShareHref,
} from "./tracking-link-share";

/**
 * TRK-WHATSAPP-SHARE-BUTTON-2026-12-24 (V3, W4 "Texto aprobado + liga (Recommended)", W5 "No incluirlo
 * (Recommended)"): the message «Enviar por WhatsApp» writes is the AI-24 e-mail body of recipient.tracking-link with
 * the número de guía, then the tracking link; wa.me carries no phone number.
 */
const repository = (path: string) => readFileSync(resolve(process.cwd(), "../..", path), "utf8");
const runtime = repository("docs/normative/v0.6/specs/AI-24_RUNTIME_HARDENING_CONTRACT.yaml").replace(/\s+/g, " ");

const publicId = "ORD_SyntheticGuia000000001";
const url = "https://paquetenvia.test/track/AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA";

describe("«Enviar por WhatsApp» message (TRK-WHATSAPP-SHARE-BUTTON-2026-12-24)", () => {
  it("is exactly the AI-24 e-mail body of recipient.tracking-link, not the WhatsApp template body", () => {
    const email = runtime.indexOf(" email: decision: E4-P12");
    expect(email).toBeGreaterThan(0);
    const body = runtime.indexOf(`recipient.tracking-link: '${trackingLinkShareBody}'`);
    expect(body).toBeGreaterThan(email);
    expect(trackingLinkShareBody).not.toContain("botón");
    expect(trackingLinkShareLabel).toBe("Enviar por WhatsApp");
  });

  it("writes the número de guía into the text and the tracking link on the line below", () => {
    expect(trackingLinkShareText(publicId, url)).toBe(
      "Hola. Hay un envío para ti con número de guía ORD_SyntheticGuia000000001. Puedes ver cómo va en cualquier " +
        "momento en el enlace de abajo. Si no esperabas este envío, ignora este mensaje.\n" +
        url,
    );
  });

  it("inserts the número de guía literally, never as a replacement pattern", () => {
    expect(trackingLinkShareText("ORD_$&$1", url)).toContain("número de guía ORD_$&$1.");
  });

  it("names no brand and carries no privacy line (GATE-001, W5)", () => {
    const folded = trackingLinkShareBody
      .normalize("NFD")
      .replace(/\p{M}/gu, "")
      .toLowerCase()
      .replace(/[^a-z0-9]/g, "");
    expect(folded).not.toContain("paquetenvia");
    expect(trackingLinkShareBody.toLowerCase()).not.toContain("privacidad");
  });

  it("opens wa.me without a phone number, with the whole message percent-encoded", () => {
    const href = whatsAppShareHref(publicId, url);
    expect(href.startsWith("https://wa.me/?text=")).toBe(true);
    const parsed = new URL(href);
    expect(parsed.origin).toBe("https://wa.me");
    expect(parsed.pathname).toBe("/");
    expect([...parsed.searchParams.keys()]).toEqual(["text"]);
    expect(parsed.searchParams.get("text")).toBe(trackingLinkShareText(publicId, url));
    expect(parsed.hash).toBe("");
    const encoded = href.slice("https://wa.me/?text=".length);
    expect(encoded).toBe(encodeURIComponent(trackingLinkShareText(publicId, url)));
    expect(encoded).toContain("%0Ahttps%3A%2F%2Fpaquetenvia.test%2Ftrack%2F");
    expect(encoded).not.toMatch(/[\s&#?]/);
  });
});
