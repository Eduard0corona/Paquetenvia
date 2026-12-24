import { describe, expect, it } from "vitest";
import {
  publicTrackingPrivacyNoticeLabel,
  publicTrackingPrivacyNoticeUrlMaxLength,
  resolvePublicTrackingPrivacyNoticeUrl,
} from "./public-tracking-privacy-notice";

// TRK-PRIVACY-NOTICE-LINK-2026-12-24 (owner answers V2, W1, W2 and W3).
describe("public tracking privacy notice link", () => {
  it("reads exactly «Aviso de privacidad»", () => {
    expect(publicTrackingPrivacyNoticeLabel).toBe("Aviso de privacidad");
  });

  it("accepts absolute https addresses on a host name", () => {
    for (const [value, opened] of [
      ["https://avisos.example.com/privacidad", "https://avisos.example.com/privacidad"],
      ["https://example.com", "https://example.com/"],
      ["https://EXAMPLE.com/Aviso", "https://example.com/Aviso"],
      ["https://docs.example.org/d/abc_123-x/view?usp=sharing", "https://docs.example.org/d/abc_123-x/view?usp=sharing"],
      ["https://example.com/aviso#seccion-9", "https://example.com/aviso#seccion-9"],
      ["https://xn--espaol-zwa.example.mx/aviso", "https://xn--espaol-zwa.example.mx/aviso"],
      ["https://example.com/aviso%20v2", "https://example.com/aviso%20v2"],
    ] as const) {
      expect(resolvePublicTrackingPrivacyNoticeUrl(value), value).toBe(opened);
    }
  });

  it("allows an address that names the commercial name (W2, GATE-001 exception for this link only)", () => {
    expect(resolvePublicTrackingPrivacyNoticeUrl("https://paquetenvia.com/aviso-de-privacidad")).toBe(
      "https://paquetenvia.com/aviso-de-privacidad",
    );
    expect(resolvePublicTrackingPrivacyNoticeUrl("https://avisos.example.com/paquetenvia")).toBe(
      "https://avisos.example.com/paquetenvia",
    );
  });

  it("bounds the length at 512 characters", () => {
    const prefix = "https://example.com/";
    const longest = prefix + "a".repeat(publicTrackingPrivacyNoticeUrlMaxLength - prefix.length);
    expect(publicTrackingPrivacyNoticeUrlMaxLength).toBe(512);
    expect(resolvePublicTrackingPrivacyNoticeUrl(longest)).toBe(longest);
    expect(resolvePublicTrackingPrivacyNoticeUrl(`${longest}a`)).toBeNull();
  });

  it("shows no link without a usable value; there is no default", () => {
    for (const value of [
      undefined,
      null,
      "",
      "OWNER_DECISION_REQUIRED",
      "owner_decision_required",
      // Other schemes, relative and scheme-relative addresses.
      "http://example.com/aviso",
      "HTTPS://example.com/aviso",
      "javascript:alert(1)",
      "JavaScript://example.com/%0aalert(1)",
      "data:text/html,aviso",
      "mailto:privacidad@example.com",
      "ftp://example.com/aviso",
      "//example.com/aviso",
      "/aviso-de-privacidad",
      "example.com/aviso",
      "https:example.com/aviso",
      "https:/example.com/aviso",
      "https:///example.com/aviso",
      // Credentials, ports and hosts that are not DNS names with two or more labels.
      "https://user:secret@example.com/aviso",
      "https://user@example.com/aviso",
      "https://example.com@evil.example/aviso",
      "https://example.com:8443/aviso",
      "https://localhost/aviso",
      "https://[::1]/aviso",
      "https://-example.com/aviso",
      "https://example-.com/aviso",
      "https://example..com/aviso",
      "https://example.com./aviso",
      "https://exa_mple.com/aviso",
      "https://avíso.example.com/aviso",
      // Whitespace, control characters and characters that are never part of a pasted address.
      " https://example.com/aviso",
      "https://example.com/aviso ",
      "https://example.com/aviso\n",
      "https://example.com/av\tiso",
      "https://example.com/av iso",
      "https://example.com/av\u0000iso",
      "https://example.com/av\u007fiso",
      "https://example.com/av\u00a0iso",
      "https://example.com/año",
      'https://example.com/"aviso"',
      "https://example.com/'aviso'",
      "https://example.com/<aviso>",
      "https://example.com\\aviso",
      "https://example.com/a\\viso",
      "https://example.com/`aviso`",
    ]) {
      expect(resolvePublicTrackingPrivacyNoticeUrl(value), JSON.stringify(value)).toBeNull();
    }
  });
});
