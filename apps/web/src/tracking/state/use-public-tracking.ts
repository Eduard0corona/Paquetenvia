"use client";

import { useCallback, useEffect, useRef, useState } from "react";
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

/**
 * Public tracking state for one tracking link.
 *
 * Contract: a mount serves one `token` and one `apiBaseUrl` for its whole
 * life. Changing either without a remount is not supported: the previous
 * projection and view are not reset, and the realtime callbacks and the 404
 * `stop()` of the previous link share this mount's refs. Give a new link a new
 * mount (for example a `key`). PublicTrackingShell meets this by reading the
 * token once per mount; the API base is fixed for the page load. An App Router
 * soft navigation between two `/track/...` URLs keeps the shell mounted with
 * its first token, so links between tracking pages must be full page loads;
 * the app has no such link today. `src/tracking/tracking-soft-navigation-policy.test.ts`
 * fails on any in-app soft navigation to `/track`.
 */
export function usePublicTracking(
  token: string | null,
  apiBaseUrl: string,
  telemetry: PublicTrackingTelemetry = noOpPublicTrackingTelemetry,
): PublicTrackingState {
  const [view, setView] = useState<PublicTrackingViewState>(
    token === null ? "not-found" : "loading",
  );
  const [connection, setConnection] =
    useState<PublicTrackingConnectionState>("connecting");
  const [projection, setProjection] =
    useState<PublicTrackingProjection | null>(null);
  const [lastUpdated, setLastUpdated] = useState<Date | null>(null);
  const projectionRef = useRef<PublicTrackingProjection | null>(null);
  const activeRequest = useRef<Promise<PublicTrackingProjection | null> | null>(
    null,
  );
  const requestAbort = useRef<AbortController | null>(null);
  const realtime = useRef<ManagedRealtimeConnection | null>(null);
  const debounce = useRef<ReturnType<typeof setTimeout> | null>(null);
  const stopped = useRef(false);

  const lookup = useCallback(
    async (trigger: string): Promise<PublicTrackingProjection | null> => {
      if (token === null || stopped.current) return null;
      if (activeRequest.current !== null) return activeRequest.current;
      telemetry.refreshTriggered(trigger);
      const controller = new AbortController();
      requestAbort.current = controller;
      const api = createPublicTrackingApi({ baseUrl: apiBaseUrl });
      const request = api
        .getProjection(token, controller.signal)
        .then((next) => {
          if (stopped.current || controller.signal.aborted) return null;
          projectionRef.current = next;
          setProjection(next);
          setLastUpdated(new Date());
          setView("tracking");
          telemetry.lookupCompleted("rest");
          return next;
        })
        .catch(async (error: unknown) => {
          if (stopped.current || controller.signal.aborted) return null;
          const category =
            error instanceof PublicTrackingApiError
              ? error.category
              : "invalid-response";
          telemetry.lookupFailed(category);
          if (category === "not-found") {
            projectionRef.current = null;
            setProjection(null);
            setView("not-found");
            await realtime.current?.stop();
            realtime.current = null;
          } else if (category === "rate-limited") {
            setView("rate-limited");
          } else {
            setView("unavailable");
          }
          return null;
        })
        .finally(() => {
          if (activeRequest.current === request) activeRequest.current = null;
          if (requestAbort.current === controller) requestAbort.current = null;
        });
      activeRequest.current = request;
      return request;
    },
    [apiBaseUrl, telemetry, token],
  );

  useEffect(() => {
    stopped.current = false;
    if (token === null) {
      return;
    }

    let polling: ReturnType<typeof setInterval> | null = null;
    const setRealtimeState = (state: PublicTrackingConnectionState) => {
      setConnection(state);
      telemetry.realtimeStateChanged(state);
    };
    const scheduleSignalRefresh = () => {
      if (debounce.current !== null) clearTimeout(debounce.current);
      debounce.current = setTimeout(() => void lookup("realtime"), 250);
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
      if (initial === null || stopped.current) return;
      const managed = createPublicTrackingRealtime({
        baseUrl: apiBaseUrl,
        token,
        projection: initial,
        refresh: () => lookup("reconnect"),
        onSignal: scheduleSignalRefresh,
        onReconnecting: () => setRealtimeState("reconnecting"),
        onReconnected: () => setRealtimeState("connected"),
        onDisconnected: () => setRealtimeState("offline"),
      });
      realtime.current = managed;
      try {
        await managed.start();
        if (!stopped.current) setRealtimeState("connected");
      } catch {
        if (!stopped.current) setRealtimeState("offline");
      }
    });

    polling = setInterval(() => {
      if (!document.hidden) void lookup("poll");
    }, 30_000);
    document.addEventListener("visibilitychange", visible);
    window.addEventListener("online", online);
    window.addEventListener("offline", offline);

    return () => {
      stopped.current = true;
      // React may run this effect again on the same component (StrictMode in
      // `next dev`): the next run must start its own request, not reuse this one.
      requestAbort.current?.abort();
      requestAbort.current = null;
      activeRequest.current = null;
      if (polling !== null) clearInterval(polling);
      if (debounce.current !== null) clearTimeout(debounce.current);
      document.removeEventListener("visibilitychange", visible);
      window.removeEventListener("online", online);
      window.removeEventListener("offline", offline);
      void realtime.current?.stop();
      realtime.current = null;
    };
  }, [apiBaseUrl, lookup, telemetry, token]);

  return {
    view,
    connection,
    projection,
    lastUpdated,
    refresh: () => void lookup("manual"),
  };
}
