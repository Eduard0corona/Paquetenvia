/**
 * TRK-PRIVACY-NOTICE-LINK-2026-12-24 (AI-07 public_tracking.privacy_notice):
 * every public tracking view ends with a link to the full privacy notice
 * approved in GATE-007-PRIVACY-NOTICE-2026-12-11. Its address is the
 * owner-set, server-only runtime setting `PAQUETERIA_PRIVACY_NOTICE_URL`
 * (`webPrivacyNoticeUrl` in deploy/azure/pilot/web.parameters.json), read by
 * the /track page on every request. The link is static: it carries nothing
 * from the shipment, the token or the page address.
 */
export const publicTrackingPrivacyNoticeLabel = "Aviso de privacidad";

/** Same bound as the apps.bicep parameter and the ENV-001 web-check. */
export const publicTrackingPrivacyNoticeUrlMaxLength = 512;

/**
 * An absolute `https://` address on a DNS host name (two or more labels, no
 * port, user or password), followed optionally by a path, query or fragment
 * of printable ASCII without spaces, quotes, angle brackets, backslashes or
 * backticks. tools/azr-001/env001_pilot_guards.py applies the same pattern.
 */
const privacyNoticeUrlPattern =
  /^https:\/\/[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)+(?:[/?#][!#-&(-;=?-[\]-_a-~]*)?$/;

/** Deployment placeholder for a value the owner has not chosen yet (ENV-001). */
const ownerSentinel = "owner_decision_required";

/**
 * Validates the configured address. A missing, empty, malformed or
 * placeholder value yields `null`, which shows no link; there is never a
 * default address. A valid value is returned as the browser will open it.
 */
export function resolvePublicTrackingPrivacyNoticeUrl(
  value: string | null | undefined,
): string | null {
  if (
    typeof value !== "string" ||
    value.length === 0 ||
    value.length > publicTrackingPrivacyNoticeUrlMaxLength ||
    value.toLowerCase() === ownerSentinel ||
    !privacyNoticeUrlPattern.test(value)
  ) {
    return null;
  }
  let url: URL;
  try {
    url = new URL(value);
  } catch {
    return null;
  }
  if (
    url.protocol !== "https:" ||
    url.username !== "" ||
    url.password !== "" ||
    url.port !== "" ||
    url.hostname === ""
  ) {
    return null;
  }
  return url.href;
}
