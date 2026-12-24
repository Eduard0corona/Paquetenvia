import type { Metadata } from "next";
import { publicTrackingMetadata } from "@/tracking/contracts/public-tracking-branding";
import { resolvePublicTrackingPrivacyNoticeUrl } from "@/tracking/contracts/public-tracking-privacy-notice";
import { PublicTrackingShell } from "@/tracking/components/public-tracking-shell";

// The privacy notice address is an owner-set runtime setting, read per request.
export const dynamic = "force-dynamic";
export const revalidate = 0;
// GATE-001-NEUTRAL-PUBLIC-BRAND-2026-10-10: neutral title, no driver PWA manifest.
export const metadata: Metadata = publicTrackingMetadata;

export default function PublicTrackingPage() {
  // TRK-PRIVACY-NOTICE-LINK-2026-12-24: server-only; missing or invalid means no link.
  const privacyNoticeUrl = resolvePublicTrackingPrivacyNoticeUrl(
    process.env.PAQUETERIA_PRIVACY_NOTICE_URL,
  );
  return <PublicTrackingShell privacyNoticeUrl={privacyNoticeUrl} />;
}
