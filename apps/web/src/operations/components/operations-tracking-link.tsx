"use client";

import Link from "next/link";
import { useEffect, useRef, useState } from "react";
import { clientApiBaseUrl } from "../../lib/api-base-url";
import { createOperationsApi } from "../api/operations-api";
import {
  canManageTrackingLink,
  createTrackingLinkApi,
} from "../api/tracking-link-api";
import { DateTime } from "../../components/ui/date-time";
import {
  trackingLinkShareLabel,
  whatsAppShareHref,
} from "../contracts/tracking-link-share";
import { readOperationsSession } from "../session/operations-session";
import {
  TrackingLinkController,
  type TrackingLinkState,
} from "../state/tracking-link-controller";

/**
 * TRK-002-AUTO-LINK: show and copy the order's public tracking link. Nobody
 * revokes it (TRK-002-NO-REVOCATION): it lives until 24 hours after the order
 * reaches a final state.
 * Every order gets its link when it is created; "Ver enlace" reads it with
 * get-or-create, which always returns the same link (never a rotation).
 * Offered only to DISPATCHER and PLATFORM_ADMIN members of the organization
 * that owns the order; the backend is still the barrier, and a PLATFORM_ADMIN
 * without a second factor is offered the MFA step-up. The link is kept only in
 * component memory while shown and never persisted or logged. The platform
 * does not send it to the customer (GATE-004): while it is shown, «Enviar por
 * WhatsApp» (TRK-WHATSAPP-SHARE-BUTTON-2026-12-24) is a plain link that opens
 * the business user's own WhatsApp with the approved text and the link already
 * written; no request leaves our system and nothing is logged.
 * Z17: it reads the session once, when it mounts. The order detail owns the session and unmounts it as soon as the
 * organization changes, so it never reads this order under another organization.
 */
export function OperationsTrackingLink({
  orderId,
  publicId,
  ownerOrganizationId,
}: {
  readonly orderId: string;
  /** The order's número de guía, written in the WhatsApp message. */
  readonly publicId: string;
  readonly ownerOrganizationId: string;
}) {
  const apiBaseUrl = clientApiBaseUrl();
  const [allowed, setAllowed] = useState(false);
  const [state, setState] = useState<TrackingLinkState>({
    kind: "idle",
    message: null,
    stepUpHref: null,
  });
  const controllerRef = useRef<TrackingLinkController | null>(null);

  useEffect(() => {
    let cancelled = false;
    const abort = new AbortController();

    const start = async () => {
      controllerRef.current?.dispose();
      controllerRef.current = null;
      setAllowed(false);
      setState({ kind: "idle", message: null, stepUpHref: null });
      const session = readOperationsSession();
      if (session === null) return;
      let contexts;
      try {
        contexts = await createOperationsApi(
          apiBaseUrl,
          session,
        ).organizationContexts(abort.signal);
      } catch {
        return;
      }
      if (
        cancelled ||
        readOperationsSession() !== session ||
        !canManageTrackingLink(
          contexts,
          session.organizationId,
          ownerOrganizationId,
        )
      )
        return;
      controllerRef.current = new TrackingLinkController(
        createTrackingLinkApi(apiBaseUrl, session),
        orderId,
        (next) => {
          if (!cancelled) setState(next);
        },
      );
      setAllowed(true);
    };

    const initial = window.setTimeout(() => void start(), 0);
    return () => {
      cancelled = true;
      abort.abort();
      clearTimeout(initial);
      controllerRef.current?.dispose();
      controllerRef.current = null;
    };
  }, [apiBaseUrl, orderId, ownerOrganizationId]);

  if (!allowed) return null;

  return (
    <TrackingLinkView
      state={state}
      publicId={publicId}
      onShow={() => void controllerRef.current?.show()}
      onCopy={() =>
        void controllerRef.current?.copy(
          typeof navigator === "undefined" ? undefined : navigator.clipboard,
        )
      }
      onHide={() => controllerRef.current?.hide()}
    />
  );
}

/** The panel itself, from the controller's state; it holds no state of its own. */
export function TrackingLinkView({
  state,
  publicId,
  onShow,
  onCopy,
  onHide,
}: {
  readonly state: TrackingLinkState;
  readonly publicId: string;
  readonly onShow: () => void;
  readonly onCopy: () => void;
  readonly onHide: () => void;
}) {
  const busy = state.kind === "busy";
  return (
    <section aria-labelledby="tracking-link-title" className="panel opsTrackingLink">
      <h2 id="tracking-link-title">Enlace de seguimiento</h2>
      <p>
        La orden tiene su enlace público desde que se creó; siempre es el mismo.
        Funciona mientras la orden está en curso y 24 horas después de
        entregarse, devolverse o cancelarse. La plataforma todavía no se lo
        envía al cliente: cópialo o usa «Enviar por WhatsApp», que abre tu
        WhatsApp con el mensaje ya escrito; tú eliges el contacto y lo mandas.
      </p>
      <div className="opsFormActions">
        <button
          type="button"
          className="btn btnPrimary"
          disabled={busy}
          onClick={onShow}
        >
          {busy ? "Cargando…" : "Ver enlace"}
        </button>
      </div>
      {state.kind === "shown" && (
        <div role="status" aria-live="polite">
          <label htmlFor="tracking-link-url">Enlace público de la orden</label>
          <input
            id="tracking-link-url"
            type="text"
            readOnly
            autoComplete="off"
            spellCheck={false}
            value={state.url}
            onFocus={(event) => event.currentTarget.select()}
          />
          <p>
            {state.validUntil === null
              ? "Vigente mientras la orden esté en curso."
              : <>Vigente hasta: <DateTime value={state.validUntil} /></>}
          </p>
          <div className="opsFormActions">
            <button type="button" className="btn btnPrimary" onClick={onCopy}>
              {state.copied ? "Copiado" : "Copiar enlace"}
            </button>
            <a
              className="btn btnSecondary"
              href={whatsAppShareHref(publicId, state.url)}
              target="_blank"
              rel="noopener noreferrer"
            >
              {trackingLinkShareLabel}
            </a>
            <button type="button" className="btn btnSecondary" onClick={onHide}>
              Ocultar
            </button>
          </div>
        </div>
      )}
      {state.kind === "idle" && state.message !== null && (
        <p
          className={state.stepUpHref === null ? undefined : "notice noticeCrit"}
          role="status"
          aria-live="polite"
        >
          {state.message}{" "}
          {state.stepUpHref !== null && (
            <Link className="btn btnPrimary" href={state.stepUpHref}>
              Verificar identidad
            </Link>
          )}
        </p>
      )}
    </section>
  );
}
