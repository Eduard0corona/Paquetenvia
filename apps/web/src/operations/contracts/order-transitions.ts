import { orderStatuses, type OrderStatus } from "./operations-dashboard";
import { array, exactObject, fail, oneOf } from "./strict-json";

/**
 * UI-PHASE2-SEARCH-TRANSITIONS-2026-10-05: AI-05 OrderDetail.allowed_transitions and the
 * transitionOrder request. The server decides which transitions the caller may request now;
 * this module only reads that list, picks the ones the order detail offers and labels them in
 * es-MX. It never derives a transition from the status: there is no state machine here.
 */
export const transitionMetadataKeys = ["restricted_goods_acknowledged", "incident_id"] as const;
export type TransitionMetadataKey = (typeof transitionMetadataKeys)[number];

export interface AllowedTransition {
  readonly target_status: OrderStatus;
  readonly required_metadata: readonly TransitionMetadataKey[];
}

/** AI-05 OrderAllowedTransition[]; fails closed on anything outside the contract. */
export function parseAllowedTransitions(value: unknown): readonly AllowedTransition[] {
  const items = array(value, orderStatuses.length);
  const seen = new Set<string>();
  return items.map((item) => {
    const object = exactObject(item, ["target_status", "required_metadata"]);
    const target = oneOf(object.target_status, orderStatuses);
    if (seen.has(target)) fail();
    seen.add(target);
    const metadata = array(object.required_metadata, transitionMetadataKeys.length).map((key) =>
      oneOf(key, transitionMetadataKeys),
    );
    if (new Set(metadata).size !== metadata.length) fail();
    return { target_status: target, required_metadata: metadata };
  });
}

export interface NextStepAction {
  readonly target: OrderStatus;
  readonly label: string;
  readonly danger: boolean;
  /** What the confirmation says will happen. */
  readonly effect: string;
  /** Label of the required reason field, which names what the reason records. */
  readonly reasonLabel: string;
  /** The person must confirm the shipment carries no prohibited goods (restricted_goods_acknowledged). */
  readonly needsRestrictedGoodsAcknowledgement: boolean;
}

/**
 * The transitions "Siguiente paso" offers, in this order. ASSIGNED has its own picker,
 * FAILED_ATTEMPT needs an incident recorded from Incidencias, and the driver steps
 * (AT_PICKUP, PICKED_UP, IN_TRANSIT, DELIVERING, DELIVERED) are not offered from this
 * screen; they never get a button here, except the retry of a failed attempt
 * ({@link failedAttemptDecision}). UI-NEXT-STEP-RETURNS-CLAIMS-2026-10-09 added
 * reschedules, returns and claims.
 */
const offered: readonly Omit<NextStepAction, "needsRestrictedGoodsAcknowledgement">[] = [
  {
    target: "CONFIRMED",
    label: "Confirmar orden",
    danger: false,
    effect: "La orden quedará confirmada y lista para prepararse.",
    reasonLabel: "Motivo: confirmar orden",
  },
  {
    target: "READY_FOR_PICKUP",
    label: "Liberar para recolección",
    danger: false,
    effect: "La orden quedará lista para asignar un repartidor y recolectarla.",
    reasonLabel: "Motivo: liberar para recolección",
  },
  {
    target: "RESCHEDULED",
    label: "Reprogramar entrega",
    danger: false,
    effect: "La orden quedará reprogramada; después podrás liberarla para recolección o asignarle un repartidor.",
    reasonLabel: "Motivo de la reprogramación",
  },
  {
    target: "RETURNING",
    label: "Iniciar devolución",
    danger: false,
    effect: "El paquete regresará a quien lo envió.",
    reasonLabel: "Motivo de la devolución",
  },
  {
    target: "RETURNED",
    label: "Marcar como devuelta",
    danger: false,
    effect: "Se registrará que el paquete ya regresó a quien lo envió.",
    reasonLabel: "Detalle de la devolución",
  },
  {
    target: "CLOSED",
    label: "Cerrar orden",
    danger: false,
    effect: "La orden se cerrará; todavía podrá abrirse una reclamación dentro del plazo.",
    reasonLabel: "Motivo: cerrar orden",
  },
  {
    target: "CLAIM_OPEN",
    label: "Abrir reclamación",
    danger: false,
    effect: "Se abrirá una reclamación sobre la orden; quedará en atención hasta resolverla.",
    reasonLabel: "Motivo de la reclamación",
  },
  {
    target: "CLAIM_RESOLVED",
    label: "Resolver reclamación",
    danger: false,
    effect: "La reclamación quedará resuelta y registrada en el historial de la orden.",
    reasonLabel: "Cómo se resolvió la reclamación",
  },
  {
    target: "CANCELLED",
    label: "Cancelar orden",
    danger: true,
    effect: "La orden se cancelará y ya no podrá continuar.",
    reasonLabel: "Motivo: cancelar orden",
  },
];

/**
 * INC-FAILED-ATTEMPT-DISPATCH-DECIDES-2026-10-11: from FAILED_ATTEMPT the dispatcher decides
 * how the order continues ("Despacho decide"), with the owner's words and in this order. The
 * server lists only the exits the failed attempt's decision and custody allow; DELIVERING is
 * offered nowhere else, it stays a driver step.
 */
const failedAttemptDecision: readonly Omit<NextStepAction, "needsRestrictedGoodsAcknowledgement">[] = [
  {
    target: "RESCHEDULED",
    label: "Reprogramar",
    danger: false,
    effect: "La orden quedará reprogramada; después podrás liberarla para recolección o asignarle un repartidor.",
    reasonLabel: "Motivo de la reprogramación",
  },
  {
    target: "DELIVERING",
    label: "Reintentar hoy",
    danger: false,
    effect: "El mismo repartidor volverá a intentar la entrega hoy; necesitará una nueva foto de entrega.",
    reasonLabel: "Motivo del reintento",
  },
  {
    target: "RETURNING",
    label: "Regresar",
    danger: false,
    effect: "El paquete regresará a quien lo envió.",
    reasonLabel: "Motivo de la devolución",
  },
];

/** Metadata this screen can collect; a transition needing any other is not offered. */
const collectableMetadata: ReadonlySet<TransitionMetadataKey> = new Set(["restricted_goods_acknowledged"]);

/**
 * The buttons to show: only server-allowed transitions this screen supports. `currentStatus`
 * is the order's status as getOrder returned it; it only chooses the wording of a failed
 * attempt's decision and never adds a transition the server did not list.
 */
export function nextStepActions(
  allowed: readonly AllowedTransition[],
  currentStatus: OrderStatus | null = null,
): readonly NextStepAction[] {
  const byTarget = new Map(allowed.map((item) => [item.target_status, item]));
  const actions = currentStatus === "FAILED_ATTEMPT" ? failedAttemptDecision : offered;
  return actions.flatMap((action) => {
    const transition = byTarget.get(action.target);
    if (transition === undefined) return [];
    if (transition.required_metadata.some((key) => !collectableMetadata.has(key))) return [];
    return [
      {
        ...action,
        needsRestrictedGoodsAcknowledgement: transition.required_metadata.includes("restricted_goods_acknowledged"),
      },
    ];
  });
}

export const maximumReasonLength = 500;

/**
 * ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 (X27 "Se borra a los 90 días (Recommended)"): what the screen says next to
 * the reason. The server keeps it protected in its own table and erases it 90 days after the order stops changing; it
 * no longer stays in the order history.
 */
export const transitionReasonHint =
  "Se borra 90 días después de que la orden ya no cambia. No escribas nombres, teléfonos ni datos de salud.";

export interface TransitionRequestBody {
  readonly target_status: OrderStatus;
  readonly reason: string;
  readonly expected_version: number;
  readonly metadata?: { readonly restricted_goods_acknowledged: true };
}

/** AI-05 TransitionRequest; throws when the reason, version or acknowledgement is not acceptable. */
export function transitionRequestBody(
  action: NextStepAction,
  reason: string,
  expectedVersion: number,
  restrictedGoodsAcknowledged: boolean,
): TransitionRequestBody {
  const trimmed = reason.trim();
  if (trimmed.length === 0 || trimmed.length > maximumReasonLength) fail();
  if (!Number.isSafeInteger(expectedVersion) || expectedVersion < 1) fail();
  if (action.needsRestrictedGoodsAcknowledgement && !restrictedGoodsAcknowledged) fail();
  return action.needsRestrictedGoodsAcknowledgement
    ? {
        target_status: action.target,
        reason: trimmed,
        expected_version: expectedVersion,
        metadata: { restricted_goods_acknowledged: true },
      }
    : { target_status: action.target, reason: trimmed, expected_version: expectedVersion };
}

export function transitionConfirmation(
  publicId: string,
  action: NextStepAction,
): { readonly title: string; readonly description: string; readonly confirmLabel: string } {
  return {
    title: `¿${action.label}?`,
    description: `Orden ${publicId}. ${action.effect}`,
    confirmLabel: action.label,
  };
}

/** A 409 of transitionOrder without a rule code, or with one this screen does not know. */
export const transitionConflictMessage =
  "No se pudo cambiar el estado; la orden cambió o falta un requisito. Actualiza e intenta de nuevo.";

/**
 * ORD-002-GUARD-CODES-2026-10-05: the AI-05 TransitionConflictProblem.code values and what each
 * one tells the person, in es-MX. The server sends a rule code only to whoever may change the
 * order; the message names what is missing and never repeats server text or identifiers.
 */
export const transitionRejectionMessages = Object.freeze({
  OFFLINE_OPERATION_EXPIRED: "El cambio es más antiguo que la ventana permitida; no puede registrarse.",
  VERSION_CONFLICT: "La orden cambió mientras la revisabas. Revisa la información actualizada e intenta de nuevo.",
  TRANSITION_NOT_ALLOWED: "Ese cambio ya no es posible desde el estado actual de la orden.",
  ORDER_TERMINAL: "La orden ya terminó; no admite más cambios.",
  ORDER_FINALIZED: "La orden ya se cerró de forma definitiva; no admite más cambios.",
  CLAIM_WINDOW_CLOSED: "El plazo para abrir una reclamación ya terminó.",
  QUOTE_NOT_VALID: "La cotización de la orden ya no es válida.",
  PAYER_ACCEPTANCE_REQUIRED: "Falta la aceptación de quien paga.",
  RESTRICTED_GOODS_ACK_REQUIRED: "Falta confirmar que el envío no contiene artículos prohibidos.",
  VALID_ASSIGNMENT_REQUIRED: "Falta un repartidor asignado y habilitado para esta orden.",
  DRIVER_CAPACITY_EXCEEDED: "El vehículo del repartidor no tiene capacidad para los paquetes.",
  ASSIGNMENT_COST_REQUIRED: "Falta el costo de la asignación.",
  PICKUP_PROOF_REQUIRED: "Falta la foto de recolección.",
  DELIVERY_PROOF_REQUIRED: "Falta la foto o el código de entrega.",
  COD_NOT_RECORDED: "Falta registrar el cobro contra entrega.",
  UNRESOLVED_INCIDENT: "Hay una incidencia sin resolver.",
  COD_NOT_RECONCILED: "El cobro contra entrega aún no está conciliado.",
  FINANCIAL_RECONCILIATION_INCOMPLETE: "La conciliación financiera de la orden no está completa.",
  CLAIM_WINDOW_NOT_SET: "La orden aún no tiene plazo de reclamación; no puede cerrarse.",
  REASON_REQUIRED: "Escribe el motivo del cambio.",
  CUSTODY_ALREADY_ACQUIRED: "El paquete ya fue recolectado; la orden no puede cancelarse.",
  INCIDENT_REQUIRED: "Falta registrar la incidencia de este intento.",
  CUSTODY_NOT_ACQUIRED: "El paquete aún no ha sido recolectado.",
  NEXT_ACTION_MISMATCH: "La incidencia registrada indica otro siguiente paso.",
  DISPATCH_DECISION_REQUIRED: "El siguiente paso de este intento fallido lo decide el despacho.",
  // ORDER-TRANSITION-REASON-ERASABLE-2026-12-26: only a driver whose phone sent a reason other than the fixed code of
  // the step gets it; the app sends the right code, so it means an outdated or altered client.
  INVALID_REQUEST: "El servidor no aceptó el motivo de este cambio desde el teléfono. Actualiza la app y avisa a despacho.",
} as const);

export type TransitionRejectionCode = keyof typeof transitionRejectionMessages;

export const transitionRejectionCodes = Object.freeze(
  Object.keys(transitionRejectionMessages),
) as readonly TransitionRejectionCode[];

/** The message for a transitionOrder 409; the generic one for an absent, malformed or unknown code. */
export function transitionRejectionMessage(code: string | null | undefined): string {
  return typeof code === "string" && Object.hasOwn(transitionRejectionMessages, code)
    ? transitionRejectionMessages[code as TransitionRejectionCode]
    : transitionConflictMessage;
}

/** AI-04 public identifier: ORD_ and 22 Base64URL characters, case sensitive. */
const publicIdPattern = /^ORD_[A-Za-z0-9_-]{22}$/;

/** The typed tracking number without surrounding spaces, or null when it cannot be one. */
export function normalizePublicIdInput(value: string): string | null {
  const trimmed = value.trim();
  return publicIdPattern.test(trimmed) ? trimmed : null;
}

/** Shown for a malformed, missing or other-organization tracking number alike. */
export const orderNotFoundMessage = "No encontramos esa guía";
