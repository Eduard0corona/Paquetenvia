"use client";

import Link from "next/link";
import { buildStepUpPromptHref } from "../../auth/step-up";
import { Feedback } from "../../components/ui/feedback";
import { orderDetailReturnUrl } from "../contracts/inbox";
import type { OperationsDashboardOrder } from "../contracts/operations-dashboard";
import {
  assignmentTypeLabel,
  operatorLabel,
  ownerLabel,
  serviceTypeLabel,
  timelineLabel,
} from "../contracts/operations-formatters";
import { formatServiceWindow } from "../contracts/service-window";
import { DateTime } from "../../components/ui/date-time";
import { DescriptionList } from "../../components/ui/description-list";
import { PageHeader } from "../../components/ui/page-header";
import { StatusBadge } from "../../components/ui/status-badge";
import { RateLimitNoticeView, useRateLimitWait } from "../../components/ui/rate-limit-notice";
import { orderDetailRateLimit, useOperationsOrderDetail } from "../state/use-operations-order-detail";
import { mfaRequiredMessage } from "../state/tenant-error-messages";
import { OperationsDriverAssignment } from "./operations-driver-assignment";
import { OperationsFailedAttempt } from "./operations-failed-attempt";
import { OperationsNextStep } from "./operations-next-step";
import { OperationsRecipientNotices } from "./operations-recipient-notices";
import { OperationsTrackingLink } from "./operations-tracking-link";

export function OperationsOrderDetailShell({
  orderId,
  inboxHref = null,
}: {
  readonly orderId: string;
  /** UI-PHASE3-INBOX-2026-10-10: the inbox view this detail was opened from, if any. */
  readonly inboxHref?: string | null;
}) {
  const state = useOperationsOrderDetail(orderId);
  // SEC-004 (owner answers Q11, Q14): during the server's wait for the dashboard the order is not read, "Actualizar"
  // is disabled, and it is read once by itself when the wait ends.
  const rateLimit = useRateLimitWait(orderDetailRateLimit);
  const waiting = rateLimit.secondsLeft > 0;
  const backToInbox =
    inboxHref === null ? null : (
      <Link className="btnLink opsBackLink" href={inboxHref}>
        <span aria-hidden="true">←</span> Volver a la bandeja
      </Link>
    );
  if (state.notFound) {
    return (
      <div className="page">
        {backToInbox}
        <PageHeader title="Orden no disponible" description="No es posible mostrar esta orden." />
        <div className="opsFormActions">
          <Link className="btn btnSecondary" href="/ops/dashboard">
            Volver al tablero
          </Link>
        </div>
      </div>
    );
  }
  if (state.accessUnavailable && state.mfaRequired) {
    // Z19 (AUTH-001-MFA-STEP-UP): only the second factor is missing; "Verificar identidad" returns to this detail.
    return (
      <div className="page">
        {backToInbox}
        <PageHeader title="Detalle de orden" />
        <Feedback
          errors={[]}
          message={mfaRequiredMessage}
          stepUpHref={buildStepUpPromptHref(orderDetailReturnUrl(orderId, inboxHref))}
        />
      </div>
    );
  }
  if (state.accessUnavailable) {
    return (
      <div className="page">
        {backToInbox}
        <PageHeader
          title="Acceso no disponible"
          description="No es posible mostrar información de operaciones."
        />
      </div>
    );
  }
  if (state.order === null || state.projection === null) {
    return (
      <div className="page" aria-busy={state.loading}>
        {backToInbox}
        <PageHeader
          title="Detalle de orden"
          description={state.error ?? "Cargando información operativa…"}
        />
        <RateLimitNoticeView {...rateLimit} />
      </div>
    );
  }

  const { order, projection } = state;
  return (
    <div className="page" aria-busy={state.loading}>
      {backToInbox}
      <PageHeader
        eyebrow="Orden"
        title={order.public_id}
        description={<StatusBadge status={order.status} />}
        live
        actions={
          <>
            <span className="opsConnection">{state.connection}</span>
            <span>
              Última actualización:{" "}
              {state.lastUpdated === null ? "Pendiente" : <DateTime value={state.lastUpdated} />}
            </span>
            <button type="button" className="btn btnSecondary" onClick={state.refresh} disabled={waiting}>
              Actualizar
            </button>
          </>
        }
      />
      <p className="pageNote">Horarios mostrados en hora de Mazatlán.</p>
      <RateLimitNoticeView {...rateLimit} />

      <DescriptionList
        variant="grid"
        label="Resumen de la orden"
        items={[
          { label: "Dueño", value: ownerLabel(projection.owner) },
          { label: "Opera", value: operatorLabel(projection.operator) },
          { label: "Cliente", value: projection.client?.display_name ?? "No disponible" },
          { label: "Servicio", value: serviceTypeLabel(order.service_type) },
          { label: "Zona", value: projection.delivery_zone?.name ?? "Sin zona asignada" },
          { label: "Recolección", value: "Por confirmar" },
          { label: "Entrega", value: formatServiceWindow(order.service_window) },
          { label: "Asignación", value: assignmentText(projection) },
          {
            label: "Última posición",
            value:
              projection.latest_driver_location === null ? (
                "No disponible"
              ) : (
                <>
                  <DateTime value={projection.latest_driver_location.captured_at} />; precisión
                  aproximada {Math.round(projection.latest_driver_location.accuracy_m)} m
                </>
              ),
          },
          {
            label: "Precio",
            value: projection.cost_warning === null ? "Sin advertencias" : "Revisar precio",
          },
        ]}
      />

      {projection.unassigned_alert && (
        <p className="notice noticeCrit" role="status">
          Requiere asignación
        </p>
      )}

      <OperationsFailedAttempt orderId={order.id} status={order.status} revision={state.orderRevision} />

      <OperationsNextStep
        orderId={order.id}
        publicId={order.public_id}
        status={order.status}
        version={order.version}
        allowedTransitions={order.allowed_transitions}
        onOrderChanged={state.refresh}
      />

      <OperationsDriverAssignment
        orderId={order.id}
        publicId={order.public_id}
        assignable={admitsAssignment(order.status, projection)}
        onOrderChanged={state.refresh}
      />

      <section aria-labelledby="timeline-title">
        <h2 id="timeline-title">Historial</h2>
        <ol className="opsTimeline">
          {order.timeline.map((item, index) => (
            <li key={`${item.occurred_at}-${index}`}>
              <strong>{timelineLabel(item.event_type)}</strong>
              <DateTime value={item.occurred_at} />
            </li>
          ))}
        </ol>
      </section>

      <OperationsTrackingLink
        orderId={order.id}
        publicId={order.public_id}
        ownerOrganizationId={order.owner_org_id}
      />

      <OperationsRecipientNotices
        orderId={order.id}
        publicId={order.public_id}
        ownerOrganizationId={order.owner_org_id}
        revision={state.noticesRevision}
        paused={waiting}
        onStopped={state.reloadNotices}
      />

      <section aria-labelledby="actions-title">
        <h2 id="actions-title">Otras acciones</h2>
        <p>
          Para publicar una oferta externa o agregar la orden a una ruta, búscala en el
          tablero de Operaciones. Los intentos fallidos se registran en Incidencias.
        </p>
        <div className="opsFormActions">
          <Link className="btn btnSecondary" href="/ops/dashboard">
            Publicar oferta externa desde el tablero
          </Link>
          <Link className="btn btnSecondary" href="/ops/incidents">
            Abrir incidencia
          </Link>
        </div>
      </section>
    </div>
  );
}

function assignmentText(order: OperationsDashboardOrder): string {
  if (order.assignment === null) return assignmentTypeLabel(null);
  return `${assignmentTypeLabel(order.assignment.assignment_type)} · ${order.assignment.driver_reference}`;
}

/** assignDriver accepts only READY_FOR_PICKUP or RESCHEDULED orders without an active assignment. */
function admitsAssignment(status: string, order: OperationsDashboardOrder): boolean {
  return (status === "READY_FOR_PICKUP" || status === "RESCHEDULED") && order.assignment === null;
}
