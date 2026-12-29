import { act, createElement, StrictMode, useEffect } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi, type Mock } from "vitest";
import type { PublicTrackingRealtimeOptions } from "../realtime/public-tracking-realtime";
import type { PublicTrackingTelemetry } from "../telemetry/public-tracking-telemetry";
import { usePublicTracking, type PublicTrackingState } from "./use-public-tracking";

/** A realtime connection the test drives: its callbacks, when start() settles and when stop() returns. */
interface FakeRealtime {
  readonly options: PublicTrackingRealtimeOptions;
  readonly stop: Mock<() => Promise<void>>;
  readonly settleStart: (succeeded: boolean) => void;
  readonly releaseStop: () => void;
}

const realtime = vi.hoisted(() => ({
  created: [] as FakeRealtime[],
  /** start() of the next connections waits for settleStart instead of succeeding at once. */
  holdStart: false,
  /** stop() of the next connections waits for releaseStop instead of returning at once. */
  holdStop: false,
}));

vi.mock("../realtime/public-tracking-realtime", () => ({
  createPublicTrackingRealtime: (options: PublicTrackingRealtimeOptions) => {
    let settle: (succeeded: boolean) => void = () => undefined;
    const started = realtime.holdStart
      ? new Promise<void>((resolve, reject) => {
          settle = (succeeded) => (succeeded ? resolve() : reject(new Error("synthetic start failure")));
        })
      : Promise.resolve();
    const holdStop = realtime.holdStop;
    const releases: Array<() => void> = [];
    const fake: FakeRealtime = {
      options,
      stop: vi.fn(() => (holdStop ? new Promise<void>((resolve) => releases.push(resolve)) : Promise.resolve())),
      settleStart: (succeeded) => settle(succeeded),
      releaseStop: () => releases.forEach((release) => release()),
    };
    realtime.created.push(fake);
    return { start: () => started, stop: fake.stop };
  },
}));

/** A synthetic tracking token: the canonical Base64URL of the 32 bytes `first`, `first + 1`, … */
const syntheticToken = (first: number) =>
  Buffer.from(Array.from({ length: 32 }, (_, index) => first + index)).toString("base64url");

// Synthetic tokens and projections only: the AI-24 test vector (bytes 1-32), and the bytes 33-64 and 65-96 derived
// when the suite runs.
const token = "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA";
const otherToken = syntheticToken(33);
const unknownToken = syntheticToken(65);
const apiBaseUrl = "https://api.synthetic.local";
const otherApiBaseUrl = "https://api-2.synthetic.local";
const projection = {
  public_id: "ORD_0123456789abcdefghijkl",
  public_status: "CREATED",
  aggregate_version: 1,
  estimated_window: null,
  timeline: [],
};
const otherProjection = {
  public_id: "ORD_zyxwvutsrqponmlkjihgfe",
  public_status: "IN_TRANSIT",
  aggregate_version: 2,
  estimated_window: null,
  timeline: [{ code: "PICKED_UP", occurred_at: "2026-01-01T06:30:00.000Z" }],
};

interface PendingLookup {
  readonly url: URL;
  readonly signal: AbortSignal;
  readonly respond: (response: Response) => void;
}

interface Rendered {
  readonly token: string | null;
  readonly apiBaseUrl: string;
  readonly state: PublicTrackingState;
}

let pending: PendingLookup[];
/** Every state the hook returned, render by render, including renders React discards. */
let renders: Rendered[];
let latest: PublicTrackingState | null;
let lookupFailed: Mock<PublicTrackingTelemetry["lookupFailed"]>;
let telemetry: PublicTrackingTelemetry;
let root: Root | null;
/** Whether the next requests ignore their abort signal, as a response already on its way does. */
let respondEvenIfAborted: boolean;

/** A fetch that settles only when the test answers it and rejects, as browsers do, once its signal aborts. */
function controlledFetch(input: URL, init: RequestInit): Promise<Response> {
  const signal = init.signal as AbortSignal;
  const ignoreAbort = respondEvenIfAborted;
  return new Promise<Response>((resolve, reject) => {
    if (!ignoreAbort) {
      signal.addEventListener("abort", () =>
        reject(new DOMException("The operation was aborted.", "AbortError")),
      );
    }
    pending.push({ url: new URL(input), signal, respond: resolve });
  });
}

function Probe({ token: link, apiBaseUrl: base }: Readonly<{ token: string | null; apiBaseUrl: string }>): null {
  const state = usePublicTracking(link, base, telemetry);
  renders.push({ token: link, apiBaseUrl: base, state });
  useEffect(() => {
    latest = state;
  });
  return null;
}

/**
 * Renders the hook for a link, mounting it the first time and re-rendering the same component afterwards (no
 * unmount). With `strict` it mounts under StrictMode as `next dev` does: React runs the effect, its cleanup, and the
 * effect again on the same component, so refs survive the cleanup. The web suite runs in Node without a DOM library;
 * the probe renders nothing, so React DOM only needs a container that takes listeners and a document without focus.
 */
async function render(link: string | null, base = apiBaseUrl, strict = false): Promise<void> {
  if (root === null) {
    const listeners = { addEventListener() {}, removeEventListener() {} };
    const container = { ...listeners, nodeType: 1, nodeName: "DIV", tagName: "DIV", ownerDocument: document };
    root = createRoot(container as unknown as Element);
  }
  const probe = createElement(Probe, { token: link, apiBaseUrl: base });
  await act(async () => root?.render(strict ? createElement(StrictMode, null, probe) : probe));
}

const mountInStrictMode = () => render(token, apiBaseUrl, true);

async function unmount(): Promise<void> {
  await act(async () => root?.unmount());
  root = null;
}

/** Answers the newest request, the one the current cycle must own. */
async function answerLatest(response: Response): Promise<void> {
  await act(async () => pending.at(-1)?.respond(response));
}

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { "Content-Type": "application/json" },
  });
}

const notFound = () => new Response(null, { status: 404 });

/** The links of the requests sent so far, as "base token", in order. */
const requested = () => pending.map(({ url }) => `${url.origin} ${url.pathname.slice("/api/v1/tracking/".length)}`);

/** The renders since `from`, with what each one showed. */
const shownSince = (from: number) =>
  renders.slice(from).map(({ token: link, apiBaseUrl: base, state }) => ({
    link,
    base,
    view: state.view,
    connection: state.connection,
    projection: state.projection,
    lastUpdated: state.lastUpdated,
  }));

beforeEach(() => {
  pending = [];
  renders = [];
  latest = null;
  root = null;
  respondEvenIfAborted = false;
  realtime.created = [];
  realtime.holdStart = false;
  realtime.holdStop = false;
  lookupFailed = vi.fn();
  telemetry = {
    lookupCompleted: vi.fn(),
    lookupFailed,
    realtimeStateChanged: vi.fn(),
    refreshTriggered: vi.fn(),
  };
  const listeners = { addEventListener() {}, removeEventListener() {} };
  const document = { ...listeners, hidden: false, activeElement: null, body: null };
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  vi.stubGlobal("document", document);
  vi.stubGlobal("window", { ...listeners, document, HTMLIFrameElement: class {} });
  vi.stubGlobal("fetch", vi.fn(controlledFetch));
});

afterEach(async () => {
  await act(async () => root?.unmount());
  vi.useRealTimers();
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

    await unmount();
    expect(pending[1].signal.aborted).toBe(true);
  });

  it("opens one realtime connection, for the remount, and closes it on unmount", async () => {
    await mountInStrictMode();
    await answerLatest(json(projection));

    expect(realtime.created).toHaveLength(1);
    expect(latest?.connection).toBe("connected");
    await unmount();
    expect(realtime.created[0].stop).toHaveBeenCalledTimes(1);
  });
});

// X41 ("Corregirlo"): each token + API base is its own link, with or without a remount.
describe("public tracking state across a change of link without unmounting", () => {
  it.each([
    { change: "token", next: [otherToken, apiBaseUrl] as const },
    { change: "API base", next: [token, otherApiBaseUrl] as const },
  ])("shows nothing of the previous link from the first render after its $change changes", async ({ next }) => {
    const [nextToken, nextBase] = next;
    await render(token);
    await answerLatest(json(projection));
    expect(latest?.projection).toEqual(projection);
    expect(latest?.lastUpdated).not.toBeNull();
    const from = renders.length;

    await render(nextToken, nextBase);

    const shown = shownSince(from);
    expect(shown.length).toBeGreaterThan(0);
    for (const state of shown) {
      expect(state).toEqual({
        link: nextToken,
        base: nextBase,
        view: "loading",
        connection: "connecting",
        projection: null,
        lastUpdated: null,
      });
    }
    expect(requested()).toEqual([`${apiBaseUrl} ${token}`, `${nextBase} ${nextToken}`]);
    expect(realtime.created[0].stop).toHaveBeenCalledTimes(1);

    await answerLatest(json(otherProjection));
    expect(latest?.view).toBe("tracking");
    expect(latest?.projection).toEqual(otherProjection);
    expect(realtime.created.map(({ options }) => [options.baseUrl, options.token])).toEqual([
      [apiBaseUrl, token],
      [nextBase, nextToken],
    ]);
  });

  it("starts the first link afresh when it comes back, with nothing of the second", async () => {
    await render(token);
    await answerLatest(json(projection));
    await render(otherToken);
    await answerLatest(json(otherProjection));
    const from = renders.length;

    await render(token);

    for (const state of shownSince(from)) {
      expect(state).toMatchObject({ link: token, view: "loading", projection: null, lastUpdated: null });
    }
    expect(requested()).toEqual([`${apiBaseUrl} ${token}`, `${apiBaseUrl} ${otherToken}`, `${apiBaseUrl} ${token}`]);
    await answerLatest(json(projection));
    expect(latest?.projection).toEqual(projection);
  });

  it("changes link the same way after the development double mount", async () => {
    await mountInStrictMode();
    await answerLatest(json(projection));
    const from = renders.length;

    await render(otherToken, apiBaseUrl, true);

    for (const state of shownSince(from)) {
      expect(state).toMatchObject({ link: otherToken, view: "loading", projection: null, lastUpdated: null });
    }
    expect(requested().filter((link) => link.endsWith(otherToken))).toHaveLength(1);
    await answerLatest(json(otherProjection));
    expect(latest?.projection).toEqual(otherProjection);
  });

  it("shows the uniform not-found state for a null token and sends nothing", async () => {
    await render(token);
    await answerLatest(json(projection));
    const from = renders.length;

    await render(null);

    const shown = shownSince(from);
    expect(shown.length).toBeGreaterThan(0);
    for (const state of shown) {
      expect(state).toMatchObject({ link: null, view: "not-found", projection: null, lastUpdated: null });
    }
    expect(realtime.created[0].stop).toHaveBeenCalledTimes(1);
    await act(async () => latest?.refresh());
    expect(requested()).toEqual([`${apiBaseUrl} ${token}`]);
  });

  it("sends nothing for a null token from the start", async () => {
    await render(null);
    await act(async () => latest?.refresh());

    expect(latest?.view).toBe("not-found");
    expect(pending).toEqual([]);
    expect(realtime.created).toEqual([]);
  });

  it("ignores the previous link's delayed response", async () => {
    respondEvenIfAborted = true;
    await render(token);
    await render(otherToken);
    expect(pending[0].signal.aborted).toBe(true);

    await act(async () => pending[0].respond(json(projection)));

    expect(latest).toMatchObject({ view: "loading", projection: null, lastUpdated: null });
    expect(telemetry.lookupCompleted).not.toHaveBeenCalled();
    expect(realtime.created).toEqual([]);
    await answerLatest(json(otherProjection));
    expect(latest?.projection).toEqual(otherProjection);
  });

  it("ignores the previous link's realtime start that settles after the change", async () => {
    realtime.holdStart = true;
    await render(token);
    await answerLatest(json(projection));
    await render(otherToken);
    vi.mocked(telemetry.realtimeStateChanged).mockClear();

    await act(async () => realtime.created[0].settleStart(true));

    expect(latest?.connection).toBe("connecting");
    expect(telemetry.realtimeStateChanged).not.toHaveBeenCalled();
  });

  it("ignores every callback of the previous link's realtime connection", async () => {
    await render(token);
    await answerLatest(json(projection));
    await render(otherToken);
    await answerLatest(json(otherProjection));
    expect(latest?.connection).toBe("connected");
    vi.mocked(telemetry.realtimeStateChanged).mockClear();
    vi.mocked(telemetry.refreshTriggered).mockClear();
    const previous = realtime.created[0].options;

    let resynchronized: Promise<unknown> = Promise.resolve(undefined);
    await act(async () => {
      previous.onReconnecting();
      previous.onDisconnected();
      previous.onReconnected();
      resynchronized = previous.refresh();
    });

    expect(latest).toMatchObject({ view: "tracking", connection: "connected", projection: otherProjection });
    expect(telemetry.realtimeStateChanged).not.toHaveBeenCalled();
    expect(telemetry.refreshTriggered).not.toHaveBeenCalled();
    expect(requested()).toEqual([`${apiBaseUrl} ${token}`, `${apiBaseUrl} ${otherToken}`]);
    await expect(resynchronized).resolves.toBeNull();
  });

  it("ignores a signal of the previous link that arrives after the new link started", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout", "setInterval", "clearInterval"] });
    await render(token);
    await answerLatest(json(projection));
    await render(otherToken);
    await answerLatest(json(otherProjection));
    const [previous, current] = realtime.created.map(({ options }) => options);

    await act(async () => {
      current.onSignal();
      previous.onSignal();
      await vi.advanceTimersByTimeAsync(250);
    });

    // Only the new link's debounced refresh runs: the old signal neither requests the old link nor cancels it.
    expect(requested()).toEqual([`${apiBaseUrl} ${token}`, `${apiBaseUrl} ${otherToken}`, `${apiBaseUrl} ${otherToken}`]);
    await answerLatest(json({ ...otherProjection, aggregate_version: 3 }));
    expect(latest?.projection).toMatchObject({ public_id: otherProjection.public_id, aggregate_version: 3 });
  });

  it("never lets the previous link's 404 stop() close a connection started after it", async () => {
    realtime.holdStop = true;
    await render(token);
    await answerLatest(json(projection));
    await act(async () => latest?.refresh());
    await answerLatest(notFound());
    expect(latest?.view).toBe("not-found");
    expect(realtime.created[0].stop).toHaveBeenCalledTimes(1);
    realtime.holdStop = false;

    await render(otherToken);
    await answerLatest(json(otherProjection));
    expect(latest?.connection).toBe("connected");
    await act(async () => realtime.created[0].releaseStop());
    await unmount();

    expect(realtime.created[1].stop).toHaveBeenCalledTimes(1);
    expect(realtime.created[0].stop).toHaveBeenCalledTimes(1);
  });

  it("closes the current link's own connection when that link answers 404", async () => {
    await render(token);
    await answerLatest(json(projection));
    await render(otherToken);
    await answerLatest(json(otherProjection));

    await act(async () => latest?.refresh());
    await answerLatest(notFound());

    expect(latest).toMatchObject({ view: "not-found", projection: null });
    expect(realtime.created.map(({ stop }) => stop.mock.calls.length)).toEqual([1, 1]);
  });

  it("shows the uniform not-found state for an unknown token", async () => {
    await render(token);
    await answerLatest(json(projection));
    await render(unknownToken);

    await answerLatest(notFound());

    expect(latest).toMatchObject({ view: "not-found", projection: null, lastUpdated: null });
    expect(lookupFailed).toHaveBeenCalledExactlyOnceWith("not-found");
    expect(realtime.created).toHaveLength(1);
  });
});

describe("public tracking state when the link does not change", () => {
  it.each([false, true])("re-renders without resetting or requesting again (StrictMode %s)", async (strict) => {
    await render(token, apiBaseUrl, strict);
    await answerLatest(json(projection));
    const shown = latest;
    const sent = pending.length;

    await render(token, apiBaseUrl, strict);
    await render(token, apiBaseUrl, strict);

    expect(latest?.projection).toBe(shown?.projection);
    expect(latest?.lastUpdated).toBe(shown?.lastUpdated);
    expect(latest?.view).toBe("tracking");
    expect(pending).toHaveLength(sent);
    expect(realtime.created).toHaveLength(1);
    expect(realtime.created[0].stop).not.toHaveBeenCalled();
    expect(telemetry.refreshTriggered).toHaveBeenCalledTimes(strict ? 2 : 1);
  });

  it("never hands a token or an API base to telemetry", async () => {
    await mountInStrictMode();
    await answerLatest(json(projection));
    await render(otherToken, otherApiBaseUrl, true);
    await answerLatest(notFound());

    const calls = Object.values(telemetry).flatMap((spy) => (spy as Mock).mock.calls);
    expect(calls.length).toBeGreaterThan(0);
    for (const value of [token, otherToken, apiBaseUrl, otherApiBaseUrl, "synthetic.local"]) {
      expect(JSON.stringify(calls)).not.toContain(value);
    }
  });
});
