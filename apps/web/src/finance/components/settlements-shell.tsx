"use client";

import { useState } from "react";
import { useConfirmDialog, type ConfirmRequest } from "../../components/confirm-dialog";
import { DateTime } from "../../components/ui/date-time";
import { EmptyState } from "../../components/ui/empty-state";
import { Feedback, ScreenGate } from "../../components/ui/feedback";
import { RateLimitNoticeView, useRateLimitWait } from "../../components/ui/rate-limit-notice";
import { Money } from "../../components/ui/money";
import { PageHeader } from "../../components/ui/page-header";
import { shortId } from "../../lib/short-id";
import {
  settlementAdjustmentConfirmation,
  settlementApprovalConfirmation,
  settlementCreationConfirmation,
  settlementPaymentConfirmation,
  settlementVoidConfirmation,
} from "../contracts/confirmations";
import {
  settlementLineTypeLabels,
  settlementStatuses,
  settlementStatusLabels,
  type Settlement,
} from "../contracts/settlement";
import { settlementPayeeOption } from "../contracts/settlement-payee";
import {
  formatPeriodRange,
  presetPeriod,
  settlementPeriodPresetLabels,
  settlementPeriodPresets,
  type SettlementPeriodPreset,
} from "../contracts/settlement-period";
import {
  payeeLabel,
  payeeListFailedMessage,
  payeeListTruncatedMessage,
  settlementExportRateLimit,
  settlementMfaHint,
  visibleSettlementActions,
  type SettlementsController,
  type SettlementsState,
} from "../state/settlements-controller";
import { useSettlements } from "../state/use-settlements";

export function SettlementsShell() {
  const { state, controller } = useSettlements();
  const { confirm, dialog } = useConfirmDialog();
  return (
    <div className="page" aria-busy={state.loading || state.busy}>
      <PageHeader
        eyebrow="Finanzas"
        title="Liquidaciones"
        description="Calcula, revisa, aprueba y paga las liquidaciones de tus repartidores."
        actions={
          <button className="btn btnSecondary" type="button" disabled={state.phase !== "ready" || state.loading}
            onClick={() => void controller.reload()}>Actualizar</button>
        }
      />

      <ScreenGate phase={state.phase} accessMessage="Tu rol en la organización activa no opera liquidaciones." />
      <Feedback errors={state.errors} message={state.message} stepUpHref={state.stepUpHref} />

      {state.phase === "ready" && (
        <section className="opsRouteLayout">
          <aside className="panel opsRoutePanel">
            {state.payeesStatus === "failed" && <p className="notice noticeWarn" role="status">{payeeListFailedMessage}</p>}
            {state.payeesTruncated && <p className="notice noticeWarn" role="status">{payeeListTruncatedMessage}</p>}
            <Filters key={`filters-${state.formKey}`} controller={controller} state={state} disabled={state.loading} />
            {state.canCreate && (
              <CreateForm key={`create-${state.formKey}`} controller={controller} state={state} disabled={state.busy}
                confirm={confirm} />
            )}
            <h2>Liquidaciones</h2>
            {state.items.length === 0 && !state.loading && <EmptyState>Sin liquidaciones para estos filtros.</EmptyState>}
            <ul className="opsRouteList">
              {state.items.map((item) => (
                <li key={item.id}>
                  <button type="button" aria-current={state.selected?.id === item.id}
                    onClick={() => void controller.select(item.id)}>
                    <strong>{formatPeriodRange(item.period_from, item.period_to)}</strong>
                    <span>{settlementStatusLabels[item.status]} · <Money cents={item.total_cents} /></span>
                    <span>Repartidor {payeeLabel(state, item.payee_id)} · {item.lines.length} línea(s)</span>
                  </button>
                </li>
              ))}
            </ul>
            {state.nextCursor !== null && (
              <button type="button" className="btn btnSecondary" disabled={state.loading}
                onClick={() => void controller.loadMore()}>
                {state.loading ? "Cargando…" : "Cargar más"}
              </button>
            )}
          </aside>
          <section className="panel opsRouteDetail">
            {state.selected === null
              ? <EmptyState>Selecciona una liquidación para ver sus líneas.</EmptyState>
              : <SettlementDetail key={`${state.selected.id}-${state.formKey}`} settlement={state.selected} state={state}
                controller={controller} confirm={confirm} />}
          </section>
        </section>
      )}
      {dialog}
    </div>
  );
}

/** The payees by DRV- reference and vehicle; the value sent is the id createSettlement and the filter take. */
function PayeeOptions({ state }: { readonly state: SettlementsState }) {
  return (
    <>
      {state.payees.map((payee) => (
        <option key={payee.driver_id} value={payee.driver_id}>{settlementPayeeOption(payee)}</option>
      ))}
    </>
  );
}

function Filters({
  controller,
  state,
  disabled,
}: {
  readonly controller: SettlementsController;
  readonly state: SettlementsState;
  readonly disabled: boolean;
}) {
  return (
    <form className="opsForm" autoComplete="off" onSubmit={(event) => {
      event.preventDefault();
      const data = new FormData(event.currentTarget);
      const value = (name: string) => String(data.get(name) ?? "").trim() || undefined;
      void controller.applyFilters({
        payeeId: value("payee_id"),
        status: value("status"),
        periodFrom: value("period_from"),
        periodTo: value("period_to"),
      });
    }}>
      <h2>Filtros</h2>
      <label>Estado
        <select name="status" defaultValue="">
          <option value="">Todos</option>
          {settlementStatuses.map((status) => <option key={status} value={status}>{settlementStatusLabels[status]}</option>)}
        </select>
      </label>
      <label>Repartidor
        <select name="payee_id" defaultValue="">
          <option value="">Todos</option>
          <PayeeOptions state={state} />
        </select>
      </label>
      <label>Periodo desde<input name="period_from" type="date" /></label>
      <label>Periodo hasta<input name="period_to" type="date" /></label>
      <button className="btn btnSecondary" type="submit" disabled={disabled}>Aplicar filtros</button>
    </form>
  );
}

/**
 * UI-PHASE3-DRIVERS-2026-10-11: "Calcular liquidación" picks the payee from the list (DRV- reference and vehicle)
 * and a period - last week, last half month or typed dates - whose dates the form spells out before anything is
 * sent. The confirmation names the payee and the exact period sent.
 */
function CreateForm({
  controller,
  state,
  disabled,
  confirm,
}: {
  readonly controller: SettlementsController;
  readonly state: SettlementsState;
  readonly disabled: boolean;
  readonly confirm: (request: ConfirmRequest) => void;
}) {
  const [preset, setPreset] = useState<SettlementPeriodPreset>("last_week");
  // Today in Mazatlán decides both presets; it is read again when the form is sent.
  const now = new Date();
  const unavailable = state.payeesStatus !== "ready" || state.payees.length === 0;
  return (
    <form className="opsForm" autoComplete="off" onSubmit={(event) => {
      event.preventDefault();
      const data = new FormData(event.currentTarget);
      const period = presetPeriod(preset, new Date());
      // Validated first; the dialog names the driver and the period before anything is sent.
      const body = controller.prepareCreate({
        driver_id: String(data.get("driver_id") ?? ""),
        period_from: period?.period_from ?? String(data.get("period_from") ?? ""),
        period_to: period?.period_to ?? String(data.get("period_to") ?? ""),
      });
      if (body === null) return;
      const payee = controller.payee(body.driver_id);
      if (payee === null) return;
      confirm({
        ...settlementCreationConfirmation(body, payee),
        onConfirm: () => void controller.create(body),
      });
    }}>
      <h2>Calcular liquidación</h2>
      <p>Solo periodos ya cerrados (días operativos completos, hora de Mazatlán).</p>
      <label>Repartidor
        <select name="driver_id" required defaultValue="" aria-describedby="settlement-create-driver-help">
          <option value="" disabled>Elige un repartidor</option>
          <PayeeOptions state={state} />
        </select>
      </label>
      <p id="settlement-create-driver-help" className="fieldHint">
        {state.payeesStatus === "loading"
          ? "Cargando repartidores…"
          : state.payeesStatus === "ready" && state.payees.length === 0
            ? "Tu organización no tiene repartidores registrados."
            : "Los repartidores se muestran por su referencia y su vehículo."}
      </p>
      <fieldset>
        <legend>Periodo</legend>
        {settlementPeriodPresets.map((id) => {
          const period = presetPeriod(id, now);
          return (
            <label key={id} className="opsCheckbox">
              <input type="radio" name="period" value={id} checked={preset === id} onChange={() => setPreset(id)} />
              <span>
                {settlementPeriodPresetLabels[id]}
                {period !== null && <>: <strong>{formatPeriodRange(period.period_from, period.period_to)}</strong></>}
                {id === "last_week" && " (lunes a domingo)"}
              </span>
            </label>
          );
        })}
        {preset === "manual" && (
          <>
            <label>Periodo desde<input name="period_from" type="date" required /></label>
            <label>Periodo hasta<input name="period_to" type="date" required /></label>
          </>
        )}
      </fieldset>
      <button className="btn btnPrimary" type="submit" disabled={disabled || unavailable}>Calcular</button>
    </form>
  );
}

/**
 * The selected settlement: its lines, its actions and the adjustment and void forms. Each reason's hint asks for no
 * names, phones or health data.
 */
export function SettlementDetail({
  settlement,
  state,
  controller,
  confirm,
}: {
  readonly settlement: Settlement;
  readonly state: SettlementsState;
  readonly controller: SettlementsController;
  readonly confirm: (request: ConfirmRequest) => void;
}) {
  const actions = visibleSettlementActions(state.role, settlement.status);
  const mfaHint = settlementMfaHint(state.role, actions);
  const payee = payeeLabel(state, settlement.payee_id);
  // While another settlement is loading, no action may target the one still shown.
  const locked = state.busy || state.selecting !== null;
  // SEC-004 (owner answer Q6): during the server's wait for exportSettlementCsv "Exportar CSV" is disabled and the
  // export is never sent by itself; the other actions are not limited.
  const rateLimit = useRateLimitWait(settlementExportRateLimit);
  const exportWaiting = rateLimit.secondsLeft > 0;
  return (
    <>
      <header>
        <h2>Liquidación {shortId(settlement.id)}</h2>
        <p>
          {settlementStatusLabels[settlement.status]} · Repartidor {payee} ·
          {" "}{formatPeriodRange(settlement.period_from, settlement.period_to)} · creada{" "}
          <DateTime value={settlement.created_at} />
        </p>
        <strong>Total <Money cents={settlement.total_cents} /></strong>
      </header>
      <table className="opsTable">
        <caption>Líneas inmutables, en orden de creación</caption>
        <thead>
          <tr><th scope="col">Tipo</th><th scope="col">Orden</th><th scope="col">Monto</th><th scope="col">Registrada</th></tr>
        </thead>
        <tbody>
          {settlement.lines.map((line) => (
            <tr key={line.id}>
              <td>{settlementLineTypeLabels[line.line_type]}</td>
              <td>{line.order_id === null ? "—" : shortId(line.order_id)}</td>
              <td className="opsAmount"><Money cents={line.amount_cents} /></td>
              <td><DateTime value={line.created_at} /></td>
            </tr>
          ))}
          {settlement.lines.length === 0 && <tr><td colSpan={4}>Sin líneas; total 0.</td></tr>}
        </tbody>
      </table>

      {mfaHint !== null && <p className="notice noticeInfo">{mfaHint}</p>}

      <div className="opsFormActions">
        {actions.includes("approve") && (
          <button type="button" className="btn btnPrimary" disabled={locked}
            onClick={() => confirm({
              ...settlementApprovalConfirmation(settlement, payee),
              onConfirm: () => void controller.approve(),
            })}>Aprobar</button>
        )}
        {actions.includes("pay") && (
          <button type="button" className="btn btnPrimary" disabled={locked}
            onClick={() => confirm({
              ...settlementPaymentConfirmation(settlement, payee),
              onConfirm: () => void controller.markPaid(),
            })}>Marcar pagada</button>
        )}
        {actions.includes("export") && (
          <button type="button" className="btn btnSecondary" disabled={locked || exportWaiting} aria-describedby="settlement-export-note"
            onClick={() => void controller.exportCsv()}>Exportar CSV</button>
        )}
        <button type="button" className="btn btnSecondary" onClick={() => controller.clearSelection()}>Cerrar</button>
      </div>
      {/* D7-SETTLEMENT-RULES: "la exportación se audita". */}
      {actions.includes("export") && (
        <p id="settlement-export-note" className="fieldHint">
          Cada exportación a CSV queda registrada en la bitácora de auditoría.
        </p>
      )}
      {actions.includes("export") && <RateLimitNoticeView {...rateLimit} />}

      {actions.includes("adjust") && (
        <form className="opsForm" autoComplete="off" onSubmit={(event) => {
          event.preventDefault();
          const data = new FormData(event.currentTarget);
          const amount = String(data.get("amount") ?? "");
          const reason = String(data.get("reason") ?? "");
          const text = settlementAdjustmentConfirmation(settlement, amount, payee);
          if (text === null) {
            void controller.addAdjustment(amount, reason);
            return;
          }
          confirm({ ...text, onConfirm: () => void controller.addAdjustment(amount, reason) });
        }}>
          <h3>Agregar ajuste</h3>
          <label>Monto en MXN (negativo para descontar)
            <input name="amount" inputMode="decimal" pattern="-?[0-9]+(\.[0-9]{1,2})?" required />
          </label>
          <label>Motivo
            <textarea name="reason" maxLength={500} required aria-describedby="settlement-adjustment-reason-help" />
          </label>
          <p id="settlement-adjustment-reason-help" className="fieldHint">
            No escribas nombres, teléfonos ni datos de salud.
          </p>
          <button className="btn btnPrimary" type="submit" disabled={locked}>Agregar ajuste</button>
        </form>
      )}

      {actions.includes("void") && (
        <form className="opsForm" autoComplete="off" onSubmit={(event) => {
          event.preventDefault();
          const reason = String(new FormData(event.currentTarget).get("reason") ?? "");
          confirm({
            ...settlementVoidConfirmation(settlement, payee),
            onConfirm: () => void controller.voidSettlement(reason),
          });
        }}>
          <h3>Anular liquidación</h3>
          <p>Las líneas y el total se conservan; anular solo libera sus fuentes para otra liquidación.</p>
          <label>Motivo
            <textarea name="reason" maxLength={500} required aria-describedby="settlement-void-reason-help" />
          </label>
          <p id="settlement-void-reason-help" className="fieldHint">
            No escribas nombres, teléfonos ni datos de salud.
          </p>
          <button className="btn btnDanger" type="submit" disabled={locked}>Anular</button>
        </form>
      )}
    </>
  );
}
