"use client";

import { useEffect, useRef, useState } from "react";
import type { ManagedRealtimeConnection } from "../../realtime/base-connection";
import {
  createPublicTrackingApi,
  PublicTrackingApiError,
} from "../api/public-tracking-api";
import type { PublicTrackingProjection } from "../contracts/public-tracking";
import { createPublicTrackingRealtime } from "../realtime/public-tracking-realtime";
import {
  noOpPublicTrackingTelemetry,
  type PublicTrackingTelemetry,
} from "../telemetry/public-tracking-telemetry";

export type PublicTrackingViewState =
  | "loading"
  | "tracking"
  | "not-found"
  | "unavailable"
  | "rate-limited";
export type PublicTrackingConnectionState =
  | "connecting"
  | "connected"
  | "reconnecting"
  | "offline";

export interface PublicTrackingState {
  readonly view: PublicTrackingViewState;
  readonly connection: PublicTrackingConnectionState;
  readonly projection: PublicTrackingProjection | null;
  readonly lastUpdated: Date | null;
  readonly refresh: () => void;
}

/** The view of one tracking link: the `token` and `apiBaseUrl` it belongs to, kept in memory only. */
interface TrackingSnapshot {
  readonly token: string | null;
  readonly apiBaseUrl: string;
  readonly view: PublicTrackingViewState;
  readonly connection: PublicTrackingConnectionState;
  readonly projection: PublicTrackingProjection | null;
  readonly lastUpdated: Date | null;
}

type TrackingUpdate = Partial<
  Pick<TrackingSnapshot, "view" | "connection" | "projection" | "lastUpdated">
>;

function initialSnapshot(
  token: string | null,
  apiBaseUrl: string,
): TrackingSnapshot {
  return {
    token,
    apiBaseUrl,
    view: token === null ? "not-found" : "loading",
    connection: "connecting",
    projection: null,
    lastUpdated: null,
  };
}

/**
 * Public tracking state for the tracking link it is given.
 *
 * Identity contract (X41): each `token` + `apiBaseUrl` pair is its own link, served by its own cycle: its request,
 * polling, debounce timer, listeners and realtime connection. When either changes, with or without a remount, the
 * first render already returns the new link's initial state, with nothing of the previous link (no projection,
 * `lastUpdated`, view or connection state), and the previous cycle is stopped. Nothing it still has in flight (a late
 * response, a realtime callback or start, a timer, a poll) changes the new link's state or emits telemetry, and its 404
 * `stop()` closes only the connection it had, never one a later cycle started. A `null` token is the uniform not-found
 * state and sends no request. Re-rendering with the same pair resets and requests nothing. Keep `telemetry` stable: a
 * new object starts a new cycle for the same link.
 *
 * PublicTrackingShell passes the token of the address the browser shows, so an App Router soft navigation from
 * `/track/A` to `/track/B` shows B and requests B. Tracking links still reach the recipient from outside the app:
 * `src/tracking/tracking-soft-navigation-policy.test.ts` keeps in-app soft navigations to `/track` out, as a design rule.
 */
export function usePublicTracking(
  token: string | null,
  apiBaseUrl: string,
  telemetry: PublicTrackingTelemetry = noOpPublicTrackingTelemetry,
): PublicTrackingState {
  const [snapshot, setSnapshot] = useState<TrackingSnapshot>(() =>
    initialSnapshot(token, apiBaseUrl),
  );
  const cycle = useRef<TrackingCycle | null>(null);
  const sameLink =
    snapshot.token === token && snapshot.apiBaseUrl === apiBaseUrl;
  if (!sameLink) {
    // A new link: drop the previous link's view during this render, before anything is committed.
    setSnapshot(initialSnapshot(token, apiBaseUrl));
  }
  const current = sameLink ? snapshot : initialSnapshot(token, apiBaseUrl);

  useEffect(() => {
    if (token === null) return;
    const started = startTrackingCycle(token, apiBaseUrl, telemetry, setSnapshot);
    cycle.current = started;
    return () => {
      // React may run this effect again on the same component (StrictMode in `next dev`) or for a new link: the next
      // cycle starts its own request and connection, and nothing of this one reaches it.
      started.stop();
      if (cycle.current === started) cycle.current = null;
    };
  }, [apiBaseUrl, telemetry, token]);

  return {
    view: current.view,
    connection: current.connection,
    projection: current.projection,
    lastUpdated: current.lastUpdated,
    refresh: () => {
      const active = cycle.current;
      if (active !== null && active.token === token && active.apiBaseUrl === apiBaseUrl) {
        void active.lookup("manual");
      }
    },
  };
}

interface TrackingCycle {
  readonly token: string;
  readonly apiBaseUrl: string;
  lookup(trigger: string): Promise<PublicTrackingProjection | null>;
  stop(): void;
}

/**
 * One link's request, polling, timers, listeners and realtime connection. Everything it owns lives in this closure, so
 * a stopped cycle cannot reach the state, the telemetry or the connection of a later one.
 */
function startTrackingCycle(
  token: string,
  apiBaseUrl: string,
  telemetry: PublicTrackingTelemetry,
  setSnapshot: (update: (previous: TrackingSnapshot) => TrackingSnapshot) => void,
): TrackingCycle {
  let active = true;
  let request: Promise<PublicTrackingProjection | null> | null = null;
  let requestAbort: AbortController | null = null;
  let realtime: ManagedRealtimeConnection | null = null;
  let debounce: ReturnType<typeof setTimeout> | null = null;

  const update = (patch: TrackingUpdate) => {
    if (!active) return;
    setSnapshot((previous) =>
      previous.token === token && previous.apiBaseUrl === apiBaseUrl
        ? { ...previous, ...patch }
        : previous,
    );
  };

  const lookup = (trigger: string): Promise<PublicTrackingProjection | null> => {
    if (!active) return Promise.resolve(null);
    if (request !== null) return request;
    telemetry.refreshTriggered(trigger);
    const controller = new AbortController();
    requestAbort = controller;
    const api = createPublicTrackingApi({ baseUrl: apiBaseUrl });
    const pending = api
      .getProjection(token, controller.signal)
      .then((next) => {
        if (!active || controller.signal.aborted) return null;
        update({ projection: next, lastUpdated: new Date(), view: "tracking" });
        telemetry.lookupCompleted("rest");
        return next;
      })
      .catch(async (error: unknown) => {
        if (!active || controller.signal.aborted) return null;
        const category =
          error instanceof PublicTrackingApiError
            ? error.category
            : "invalid-response";
        telemetry.lookupFailed(category);
        if (category === "not-found") {
          update({ projection: null, view: "not-found" });
          // Take this cycle's connection before awaiting, so the await can never clear a connection started later.
          const closing = realtime;
          realtime = null;
          await closing?.stop();
        } else if (category === "rate-limited") {
          update({ view: "rate-limited" });
        } else {
          update({ view: "unavailable" });
        }
        return null;
      })
      .finally(() => {
        if (request === pending) request = null;
        if (requestAbort === controller) requestAbort = null;
      });
    request = pending;
    return pending;
  };

  const setRealtimeState = (state: PublicTrackingConnectionState) => {
    if (!active) return;
    update({ connection: state });
    telemetry.realtimeStateChanged(state);
  };
  const scheduleSignalRefresh = () => {
    if (!active) return;
    if (debounce !== null) clearTimeout(debounce);
    debounce = setTimeout(() => {
      debounce = null;
      void lookup("realtime");
    }, 250);
  };
  const visible = () => {
    if (!document.hidden) void lookup("visible");
  };
  const online = () => {
    setRealtimeState("reconnecting");
    void lookup("online");
  };
  const offline = () => setRealtimeState("offline");

  void lookup("initial").then(async (initial) => {
    if (initial === null || !active) return;
    // Callbacks of a connection that is no longer this cycle's (stopped by a 404 or by the cycle) do nothing.
    const own = (action: () => void) => () => {
      if (realtime === managed) action();
    };
    const managed: ManagedRealtimeConnection = createPublicTrackingRealtime({
      baseUrl: apiBaseUrl,
      token,
      projection: initial,
      refresh: () =>
        realtime === managed ? lookup("reconnect") : Promise.resolve(null),
      onSignal: own(scheduleSignalRefresh),
      onReconnecting: own(() => setRealtimeState("reconnecting")),
      onReconnected: own(() => setRealtimeState("connected")),
      onDisconnected: own(() => setRealtimeState("offline")),
    });
    realtime = managed;
    try {
      await managed.start();
      if (realtime === managed) setRealtimeState("connected");
    } catch {
      if (realtime === managed) setRealtimeState("offline");
    }
  });

  const polling = setInterval(() => {
    if (!document.hidden) void lookup("poll");
  }, 30_000);
  document.addEventListener("visibilitychange", visible);
  window.addEventListener("online", online);
  window.addEventListener("offline", offline);

  return {
    token,
    apiBaseUrl,
    lookup,
    stop() {
      active = false;
      requestAbort?.abort();
      requestAbort = null;
      request = null;
      clearInterval(polling);
      if (debounce !== null) clearTimeout(debounce);
      debounce = null;
      document.removeEventListener("visibilitychange", visible);
      window.removeEventListener("online", online);
      window.removeEventListener("offline", offline);
      const closing = realtime;
      realtime = null;
      void closing?.stop();
    },
  };
}
