import { readFileSync } from "node:fs";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { describe, expect, it } from "vitest";
import { Financials } from "./finance/components/cod-shell";
import { SettlementDetail } from "./finance/components/settlements-shell";
import { parseOrderFinancials } from "./finance/contracts/cod";
import { parseSettlement } from "./finance/contracts/settlement";
import { settlementResponse } from "./finance/contracts/settlement.fixtures";
import type { CodController, CodState } from "./finance/state/cod-controller";
import type { SettlementsController, SettlementsState } from "./finance/state/settlements-controller";
import { CreateOrderWizard } from "./operations/components/create-order-wizard";
import { ResolveForm } from "./operations/components/incidents-shell";
import { draft } from "./operations/contracts/create-order.fixtures";
import { parseIncident } from "./operations/contracts/incident";
import { initialOrderWizardDraft } from "./operations/contracts/order-wizard";
import { transitionReasonHint } from "./operations/contracts/order-transitions";
import { financialsResponse, incidentResponse } from "./operations/contracts/ui-001-screens.fixtures";
import type { CreateOrderController, CreateOrderState } from "./operations/state/create-order-controller";
import type { IncidentsController, IncidentsState } from "./operations/state/incidents-controller";

/**
 * Owner decision of 2026-12-26 ("Agregar los avisos (Recommended)"): next to each free-text field where the staff could
 * type a name - the package description, the incident resolution reason, the settlement adjustment and void reasons
 * and the COD reference - a short text reads "No escribas nombres, teléfonos ni datos de salud.", tied to its control
 * through aria-describedby so assistive technology reads it with the field. The labels stay as they were.
 */
const hint = "No escribas nombres, teléfonos ni datos de salud.";

/** Handlers never run during a static render. */
const confirm = () => undefined;

/** The opening tag of the input or textarea whose `attribute` is `value`; exactly one must exist. */
function control(markup: string, attribute: "id" | "name", value: string): string {
  const tags = markup.match(new RegExp(`<(?:input|textarea)[^>]*\\s${attribute}="${value}"[^>]*>`, "g")) ?? [];
  expect(tags, value).toHaveLength(1);
  return tags[0] ?? "";
}

function describedBy(tag: string): string[] {
  return (tag.match(/aria-describedby="([^"]*)"/)?.[1] ?? "").split(" ").filter((value) => value !== "");
}

/** The one form of `markup` that holds `heading`. */
function form(markup: string, heading: string): string {
  const forms = markup
    .split("<form")
    .slice(1)
    .map((part) => `<form${part.slice(0, part.indexOf("</form>"))}</form>`);
  const matching = forms.filter((part) => part.includes(heading));
  expect(matching, heading).toHaveLength(1);
  return matching[0] ?? "";
}

/** The control names the hint in aria-describedby, and the hint is one paragraph with exactly `text`. */
function expectHint(markup: string, tag: string, hintId: string, text: string): void {
  expect(describedBy(tag)).toContain(hintId);
  expect(markup.split(`id="${hintId}"`).length - 1).toBe(1);
  expect(markup).toContain(`<p id="${hintId}" class="fieldHint">${text}</p>`);
}

function wizardMarkup(): string {
  const state: CreateOrderState = {
    phase: "ready",
    role: "DISPATCHER",
    canQuote: true,
    canOrder: true,
    canAuthorizeLowPrice: true,
    confirmationNeedsMfa: false,
    step: "what",
    draft: { ...initialOrderWizardDraft, packages: draft().packages },
    fieldErrors: [],
    validationAttempt: 0,
    quote: null,
    busy: null,
    outcome: null,
    message: null,
    stepUpHref: null,
  };
  return renderToStaticMarkup(
    createElement(CreateOrderWizard, { state, controller: {} as CreateOrderController, versionsConfigured: true }),
  );
}

function resolveFormMarkup(): string {
  const state: IncidentsState = {
    phase: "ready",
    role: "DISPATCHER",
    canOpen: true,
    canResolve: true,
    canList: true,
    canListProofs: true,
    mfaHint: null,
    incidents: [parseIncident(incidentResponse())],
    statusFilter: null,
    orderFilter: null,
    nextCursor: null,
    listing: false,
    proofsOrderId: null,
    proofs: [],
    proofsCursor: null,
    busy: false,
    errors: [],
    message: null,
    stepUpHref: null,
    formKey: 0,
  };
  return renderToStaticMarkup(createElement(ResolveForm, { state, controller: {} as IncidentsController }));
}

function settlementMarkup(): string {
  const settlement = parseSettlement(settlementResponse());
  const state: SettlementsState = {
    phase: "ready",
    role: "FINANCE",
    canCreate: true,
    filters: {},
    items: [settlement],
    nextCursor: null,
    selected: settlement,
    selecting: null,
    loading: false,
    busy: false,
    errors: [],
    message: null,
    stepUpHref: null,
    formKey: 0,
    payees: [],
    payeesStatus: "ready",
    payeesTruncated: false,
  };
  return renderToStaticMarkup(
    createElement(SettlementDetail, { settlement, state, controller: {} as SettlementsController, confirm }),
  );
}

function financialsMarkup(): string {
  const financials = parseOrderFinancials(financialsResponse());
  const state: CodState = {
    phase: "ready",
    role: "DISPATCHER",
    canRecord: true,
    canReconcile: true,
    canListPending: true,
    pending: [],
    pendingCursor: null,
    pendingLoading: false,
    mfaHint: null,
    financials,
    loadingOrder: null,
    transaction: null,
    busy: false,
    errors: [],
    message: null,
    stepUpHref: null,
    formKey: 0,
  };
  return renderToStaticMarkup(createElement(Financials, { financials, state, controller: {} as CodController, confirm }));
}

describe("privacy hint next to the free-text fields (owner decision 2026-12-26)", () => {
  it("keeps the example of the package description and adds the hint to it", () => {
    const markup = wizardMarkup();
    const tag = control(markup, "id", "order-packages-0-description");
    expectHint(markup, tag, "order-packages-0-description-hint", `Qué contiene, por ejemplo documentos o ropa. ${hint}`);
    expect(markup).toContain('<label for="order-packages-0-description" class="fieldLabel">Descripción</label>');
  });

  it("adds the hint to the incident resolution reason and says when the reason is erased", () => {
    const markup = resolveFormMarkup();
    const tag = control(markup, "name", "reason");
    expect(tag.startsWith("<textarea")).toBe(true);
    expectHint(markup, tag, "incident-resolution-reason-help", hint);
    // INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26: the reason is kept protected on the incident and erased
    // with its description 90 days after the incident closes; it no longer stays in the audit.
    expect(markup).toContain("<label>Motivo (máximo 500 caracteres; se borra 90 días después del cierre)<textarea");
    expect(markup).not.toContain("queda en auditoría");
  });

  it("adds the hint to the settlement adjustment reason and to the void reason, each tied to its own field", () => {
    const markup = settlementMarkup();
    for (const [heading, hintId] of [
      ["Agregar ajuste", "settlement-adjustment-reason-help"],
      ["Anular liquidación", "settlement-void-reason-help"],
    ]) {
      const section = form(markup, heading);
      const tag = control(section, "name", "reason");
      expect(tag.startsWith("<textarea"), heading).toBe(true);
      expect(describedBy(tag), heading).toEqual([hintId]);
      expectHint(section, tag, hintId, hint);
      expect(section, heading).toContain("<label>Motivo<textarea");
    }
    expect(markup.split(`class="fieldHint">${hint}</p>`).length - 1).toBe(2);
  });

  it("adds the hint to the COD reference and keeps its label", () => {
    const markup = financialsMarkup();
    const section = form(markup, "Registrar cobro");
    const tag = control(section, "name", "reference");
    expectHint(section, tag, "cod-reference-help", hint);
    expect(section).toContain("<label>Referencia (máximo 200 caracteres, sin espacios al inicio o al final)<input");
    // The amount field is not free text and gets no hint.
    expect(control(section, "name", "amount")).not.toContain("aria-describedby");
  });

  // ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 (X27 "Se borra a los 90 días (Recommended)"): the reason of a status
  // change no longer stays in the order history; it is kept protected and erased 90 days after the order stops
  // changing. The form only appears after a next step is chosen, so the component source is read: the reason field
  // passes the X27 text as its Field hint, which links it through aria-describedby (see the other cases above).
  it("says when the order status change reason is erased and asks for no names", () => {
    expect(transitionReasonHint).toBe(
      "Se borra 90 días después de que la orden ya no cambia. No escribas nombres, teléfonos ni datos de salud.",
    );
    expect(transitionReasonHint.endsWith(hint)).toBe(true);
    const step = readFileSync("src/operations/components/operations-next-step.tsx", "utf8");
    expect(step.split("hint={transitionReasonHint}").length - 1).toBe(1);
    expect(step).toContain('name="reason"');
    expect(step).not.toContain("Queda en el historial");
    expect(step).not.toContain("No escribas datos personales");
  });
});
