import { act, createElement, StrictMode, useEffect } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi, type Mock } from "vitest";
import type { PublicTrackingTelemetry } from "../telemetry/public-tracking-telemetry";
import { usePublicTracking, type PublicTrackingState } from "./use-public-tracking";

vi.mock("../realtime/public-tracking-realtime", () => ({
  createPublicTrackingRealtime: () => ({
    start: () => Promise.resolve(),
    stop: () => Promise.resolve(),
  }),
}));

const token = "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA";
const apiBaseUrl = "https://api.synthetic.local";
const projection = {
  public_id: "ORD_0123456789abcdefghijkl",
  public_status: "CREATED",
  aggregate_version: 1,
  estimated_window: null,
  timeline: [],
};

interface PendingLookup {
  readonly signal: AbortSignal;
  readonly respond: (response: Response) => void;
}

let pending: PendingLookup[];
let latest: PublicTrackingState | null;
let lookupFailed: Mock<PublicTrackingTelemetry["lookupFailed"]>;
let telemetry: PublicTrackingTelemetry;
let root: Root | null;

/** A fetch that settles only when the test answers it and rejects, as browsers do, once its signal aborts. */
function controlledFetch(_input: URL, init: RequestInit): Promise<Response> {
  const signal = init.signal as AbortSignal;
  return new Promise<Response>((resolve, reject) => {
    signal.addEventListener("abort", () =>
      reject(new DOMException("The operation was aborted.", "AbortError")),
    );
    pending.push({ signal, respond: resolve });
  });
}

function Probe(): null {
  const state = usePublicTracking(token, apiBaseUrl, telemetry);
  useEffect(() => {
    latest = state;
  });
  return null;
}

/**
 * Mounts the hook under StrictMode as `next dev` does: React runs the effect, its cleanup, and the effect again on
 * the same component, so refs survive the cleanup. The web suite runs in Node without a DOM library; the probe
 * renders nothing, so React DOM only needs a container that takes listeners and a document without focus.
 */
async function mountInStrictMode(): Promise<void> {
  const listeners = { addEventListener() {}, removeEventListener() {} };
  const document = { ...listeners, hidden: false, activeElement: null, body: null };
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  vi.stubGlobal("document", document);
  vi.stubGlobal("window", { ...listeners, document, HTMLIFrameElement: class {} });
  const container = { ...listeners, nodeType: 1, nodeName: "DIV", tagName: "DIV", ownerDocument: document };
  root = createRoot(container as unknown as Element);
  await act(async () => root?.render(createElement(StrictMode, null, createElement(Probe))));
}

/** Answers the newest request, the one the remount must own. */
async function answerLatest(response: Response): Promise<void> {
  await act(async () => pending.at(-1)?.respond(response));
}

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { "Content-Type": "application/json" },
  });
}

beforeEach(() => {
  pending = [];
  latest = null;
  root = null;
  lookupFailed = vi.fn();
  telemetry = {
    lookupCompleted: vi.fn(),
    lookupFailed,
    realtimeStateChanged: vi.fn(),
    refreshTriggered: vi.fn(),
  };
  vi.stubGlobal("fetch", vi.fn(controlledFetch));
});

afterEach(async () => {
  await act(async () => root?.unmount());
  vi.unstubAllGlobals();
});

describe("public tracking state under the development double mount", () => {
  it("shows the tracking on first load instead of the aborted request's failure", async () => {
    await mountInStrictMode();

    await answerLatest(json(projection));

    expect(latest?.view).toBe("tracking");
    expect(latest?.projection).toEqual(projection);
    expect(lookupFailed).not.toHaveBeenCalled();
    expect(pending.map(({ signal }) => signal.aborted)).toEqual([true, false]);
  });

  it("still fails closed to the uniform not-found view", async () => {
    await mountInStrictMode();

    await answerLatest(new Response(null, { status: 404 }));

    expect(latest?.view).toBe("not-found");
    expect(latest?.projection).toBeNull();
    expect(lookupFailed).toHaveBeenCalledExactlyOnceWith("not-found");
  });

  it("keeps the remount's request as the one in flight once the aborted one settles", async () => {
    await mountInStrictMode();
    expect(latest?.view).toBe("loading");

    await act(async () => latest?.refresh());
    expect(pending).toHaveLength(2);

    await act(async () => root?.unmount());
    root = null;
    expect(pending[1].signal.aborted).toBe(true);
  });
});
