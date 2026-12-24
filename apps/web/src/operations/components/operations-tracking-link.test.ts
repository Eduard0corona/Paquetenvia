import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { describe, expect, it } from "vitest";
import { whatsAppShareHref } from "../contracts/tracking-link-share";
import type { TrackingLinkState } from "../state/tracking-link-controller";
import { TrackingLinkView } from "./operations-tracking-link";

/**
 * TRK-WHATSAPP-SHARE-BUTTON-2026-12-24: «Enviar por WhatsApp» sits next to «Copiar enlace» only while the link is
 * shown, inside the panel that only DISPATCHER and PLATFORM_ADMIN members of the owner organization get. It is a plain
 * link to wa.me in a new tab: no request leaves our system.
 */
const source = (path: string) => readFileSync(resolve(process.cwd(), path), "utf8");

const publicId = "ORD_SyntheticGuia000000001";
const url = "https://paquetenvia.test/track/AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA";

function render(state: TrackingLinkState): string {
  return renderToStaticMarkup(
    createElement(TrackingLinkView, {
      state,
      publicId,
      onShow: () => undefined,
      onCopy: () => undefined,
      onHide: () => undefined,
    }),
  );
}

const shown: TrackingLinkState = { kind: "shown", url, generation: 1, validUntil: null, copied: false };

describe("panel «Enlace de seguimiento», «Enviar por WhatsApp» (TRK-WHATSAPP-SHARE-BUTTON-2026-12-24)", () => {
  it("offers the link to wa.me between «Copiar enlace» and «Ocultar» once the link is shown", () => {
    const html = render(shown);
    const share =
      `<a class="btn btnSecondary" href="${whatsAppShareHref(publicId, url)}" target="_blank" ` +
      `rel="noopener noreferrer">Enviar por WhatsApp</a>`;
    expect(html).toContain(share);
    const copy = html.indexOf(">Copiar enlace</button>");
    const hide = html.indexOf(">Ocultar</button>");
    expect(copy).toBeGreaterThan(0);
    expect(html.indexOf(share)).toBeGreaterThan(copy);
    expect(hide).toBeGreaterThan(html.indexOf(share));
    expect(render({ ...shown, copied: true })).toContain(share);
  });

  it.each<[string, TrackingLinkState]>([
    ["idle", { kind: "idle", message: null, stepUpHref: null }],
    ["busy", { kind: "busy", action: "show" }],
    ["failed", { kind: "idle", message: "No fue posible obtener el enlace. Intenta de nuevo.", stepUpHref: null }],
    [
      "MFA step-up",
      {
        kind: "idle",
        message: "Esta acción requiere verificar tu identidad (MFA).",
        stepUpHref: "/login?mfa=required&return_url=%2Fops%2Forders%2Fx",
      },
    ],
  ])("offers no WhatsApp link while %s", (_, state) => {
    const html = render(state);
    expect(html).not.toContain("Enviar por WhatsApp</a>");
    expect(html).not.toContain("wa.me");
  });

  it("says the platform does not send the link and how the business shares it", () => {
    const text = render({ kind: "idle", message: null, stepUpHref: null }).replace(/\s+/g, " ");
    expect(text).toContain(
      "La plataforma todavía no se lo envía al cliente: cópialo o usa «Enviar por WhatsApp», que abre tu WhatsApp " +
        "con el mensaje ya escrito; tú eliges el contacto y lo mandas.",
    );
    expect(text).not.toContain("todavía no está disponible");
  });

  it("opens WhatsApp without a request, a log line or telemetry from our side", () => {
    const sources = [
      source("src/operations/contracts/tracking-link-share.ts"),
      source("src/operations/components/operations-tracking-link.tsx"),
    ].join("\n");
    expect(sources).not.toMatch(
      /fetch\(|sendBeacon|XMLHttpRequest|window\.open|console\.|trackEvent|appInsights|telemetry\.|localStorage|sessionStorage/,
    );
    const component = source("src/operations/components/operations-tracking-link.tsx");
    expect(component).toContain("href={whatsAppShareHref(publicId, state.url)}");
    expect(component).toContain('rel="noopener noreferrer"');
    // The panel's authorization is unchanged: the view is rendered only after canManageTrackingLink.
    expect(component.indexOf("canManageTrackingLink(")).toBeLessThan(component.indexOf("if (!allowed) return null;"));
    expect(component.indexOf("if (!allowed) return null;")).toBeLessThan(component.indexOf("<TrackingLinkView"));
    const shell = source("src/operations/components/operations-order-detail-shell.tsx");
    expect(shell).toMatch(/<OperationsTrackingLink\s+orderId=\{order\.id\}\s+publicId=\{order\.public_id\}/);
  });
});
