import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { PublicTrackingProjection } from "../contracts/public-tracking";
import type { PublicTrackingState } from "../state/use-public-tracking";
import { PublicTrackingShell } from "./public-tracking-shell";

const tracking = vi.hoisted(() => ({
  state: null as PublicTrackingState | null,
  /** The address the App Router reports (usePathname). */
  pathname: "/track",
  /** The token and API base each render handed to usePublicTracking. */
  links: [] as Array<readonly [string | null, string]>,
}));

vi.mock("next/navigation", () => ({
  usePathname: () => tracking.pathname,
}));

vi.mock("../state/use-public-tracking", () => ({
  usePublicTracking: (token: string | null, apiBaseUrl: string) => {
    tracking.links.push([token, apiBaseUrl]);
    return tracking.state;
  },
}));

const brandVariable = "NEXT_PUBLIC_TRACKING_BRAND_NAME";
const heading = '<p class="trackingHeading">Seguimiento de envío</p>';

const projection: PublicTrackingProjection = {
  public_id: "ORD_AAAAAAAAAAAAAAAAAAAAAA",
  public_status: "OUT_FOR_DELIVERY",
  aggregate_version: 3,
  estimated_window: null,
  timeline: [{ code: "OUT_FOR_DELIVERY", occurred_at: "2026-10-10T18:00:00.000Z" }],
};

function state(
  view: PublicTrackingState["view"],
  withProjection = false,
): PublicTrackingState {
  return {
    view,
    connection: "connected",
    projection: withProjection ? projection : null,
    lastUpdated: null,
    refresh: () => undefined,
  };
}

const token = "A".repeat(43);

/**
 * Renders the shell as the browser does at an address: the router reports it and window exists. `window.location`
 * holds another path on purpose, as it still does while the router commits a soft navigation.
 */
function renderInBrowser(
  current: PublicTrackingState,
  privacyNoticeUrl: string | null,
  pathname = `/track/${token}`,
): string {
  tracking.state = current;
  tracking.pathname = pathname;
  vi.stubGlobal("window", { location: { pathname: "/track/previous-address" } });
  try {
    return renderToStaticMarkup(createElement(PublicTrackingShell, { privacyNoticeUrl }));
  } finally {
    vi.unstubAllGlobals();
  }
}

/** Renders the shell as the server does for /track/<token>: the router knows the address, there is no window. */
function renderOnServer(current: PublicTrackingState, privacyNoticeUrl: string | null): string {
  tracking.state = current;
  tracking.pathname = `/track/${token}`;
  return renderToStaticMarkup(createElement(PublicTrackingShell, { privacyNoticeUrl }));
}

/** Every view a recipient can reach, the server-rendered loading view included. */
function everyView(privacyNoticeUrl: string | null = null): Record<string, string> {
  return {
    "server loading": renderOnServer(state("loading"), privacyNoticeUrl),
    loading: renderInBrowser(state("loading"), privacyNoticeUrl),
    "not found": renderInBrowser(state("not-found"), privacyNoticeUrl),
    unavailable: renderInBrowser(state("unavailable"), privacyNoticeUrl),
    "rate limited": renderInBrowser(state("rate-limited"), privacyNoticeUrl),
    tracking: renderInBrowser(state("tracking", true), privacyNoticeUrl),
    "unavailable with snapshot": renderInBrowser(state("unavailable", true), privacyNoticeUrl),
  };
}

const occurrences = (markup: string, text: string) => markup.split(text).length - 1;

let savedBrand: string | undefined;
beforeEach(() => {
  savedBrand = process.env[brandVariable];
  delete process.env[brandVariable];
  tracking.links = [];
});
afterEach(() => {
  if (savedBrand === undefined) delete process.env[brandVariable];
  else process.env[brandVariable] = savedBrand;
});

// GATE-001-NEUTRAL-PUBLIC-BRAND-2026-10-10: public tracking stays neutral
// until GATE-001 closes.
describe("public tracking shell branding", () => {
  it("opens every view with the neutral heading and never names the commercial name", () => {
    const views = everyView();
    expect(views.tracking).toContain(projection.public_id);
    expect(views["not found"]).toContain("No pudimos encontrar este seguimiento.");
    for (const [view, markup] of Object.entries(views)) {
      expect(markup, view).toContain(heading);
      expect(occurrences(markup, "Seguimiento de envío"), view).toBe(1);
      expect(markup, view).not.toMatch(/paquetenv/i);
      expect(markup, view).not.toContain("trackingEyebrow");
    }
  });

  it("does not repeat the heading when it is configured as the brand", () => {
    process.env[brandVariable] = "Seguimiento de envío";
    for (const [view, markup] of Object.entries(everyView())) {
      expect(markup, view).toContain(heading);
      expect(occurrences(markup, "Seguimiento de envío"), view).toBe(1);
    }
  });

  it("puts a configured brand above the neutral heading", () => {
    process.env[brandVariable] = "Marca validada";
    for (const [view, markup] of Object.entries(everyView())) {
      expect(markup, view).toContain(
        '<p class="trackingHeading">Marca validada</p><p class="trackingEyebrow">Seguimiento de envío</p>',
      );
    }
  });
});

// TRK-PRIVACY-NOTICE-LINK-2026-12-24 (owner answers V2, W1, W2 and W3): only the
// «Aviso de privacidad» link, in every view, to the configured address.
describe("public tracking privacy notice link", () => {
  const noticeUrl = "https://avisos.example.com/privacidad";
  const link =
    '<footer class="trackingFooter"><a href="https://avisos.example.com/privacidad" target="_blank" rel="noopener noreferrer">Aviso de privacidad</a></footer>';

  it("closes every view with the same link to the configured notice", () => {
    for (const [view, markup] of Object.entries(everyView(noticeUrl))) {
      expect(markup, view).toContain(link);
      expect(occurrences(markup, "Aviso de privacidad"), view).toBe(1);
      expect(occurrences(markup, "trackingFooter"), view).toBe(1);
      expect(markup.endsWith(`${link}</section></main>`) || markup.endsWith(`${link}</article></main>`), view).toBe(true);
    }
  });

  it("carries nothing from the shipment, the token or the page address", () => {
    for (const [view, markup] of Object.entries(everyView(noticeUrl))) {
      const footer = markup.slice(markup.indexOf('<footer class="trackingFooter">'));
      expect(footer.startsWith(link), view).toBe(true);
      expect(footer.slice(link.length), view).toMatch(/^(?:<\/(?:section|article|main)>)+$/);
      expect(footer, view).not.toContain(token);
      expect(footer, view).not.toContain(projection.public_id);
      expect(footer, view).not.toContain("/track");
    }
  });

  it("shows no link and no other text when no address is configured", () => {
    for (const [view, markup] of Object.entries(everyView(null))) {
      expect(markup, view).not.toContain("trackingFooter");
      expect(markup, view).not.toContain("Aviso de privacidad");
      expect(markup, view).not.toContain('target="_blank"');
    }
  });

  it("never puts an unsafe address in the href", () => {
    for (const value of [
      "OWNER_DECISION_REQUIRED",
      "javascript:alert(1)",
      "http://avisos.example.com/privacidad",
      "https://user:secret@avisos.example.com/privacidad",
      "/aviso-de-privacidad",
    ]) {
      for (const [view, markup] of Object.entries(everyView(value))) {
        expect(markup, `${view} ${value}`).not.toContain("trackingFooter");
        expect(markup, `${view} ${value}`).not.toContain(value);
      }
    }
  });

  it("keeps the page itself neutral when the notice address names the commercial name (W2)", () => {
    const branded = "https://paquetenvia.com/aviso-de-privacidad";
    for (const [view, markup] of Object.entries(everyView(branded))) {
      expect(markup, view).toContain(`<a href="${branded}" target="_blank" rel="noopener noreferrer">Aviso de privacidad</a>`);
      expect(markup.replace(branded, ""), view).not.toMatch(/paquetenv/i);
    }
  });
});

// X41 ("Corregirlo"): the shell follows the address the router shows, and reads it on the client only.
describe("public tracking shell address", () => {
  const otherToken = "B".repeat(43);

  it("hands usePublicTracking the token of the address the router shows", () => {
    renderInBrowser(state("loading"), null, `/track/${token}`);
    renderInBrowser(state("loading"), null, `/track/${otherToken}/`);
    renderInBrowser(state("loading"), null, `/track/${token}`);

    expect(tracking.links.map(([link]) => link)).toEqual([token, otherToken, token]);
  });

  it.each(["/track", "/track/not-valid", `/track/${token}/extra`, `/track/${token}x`, "/"])(
    "hands it null, the uniform not-found view without a request, at %s",
    (pathname) => {
      const markup = renderInBrowser(state("not-found"), null, pathname);

      expect(tracking.links.map(([link]) => link)).toEqual([null]);
      expect(markup).toContain("No pudimos encontrar este seguimiento.");
    },
  );

  it("never holds the token while the server renders /track/<token>", () => {
    const markup = renderOnServer(state("tracking", true), null);

    expect(tracking.links).toHaveLength(1);
    expect(tracking.links[0][0]).toBeNull();
    expect(markup).toContain("Consultando tu envío…");
    expect(markup).not.toContain(token);
    expect(markup).not.toContain(projection.public_id);
  });
});

