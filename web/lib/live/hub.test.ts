import { describe, expect, it } from "vitest";
import { IDLE_MS, LiveHub, readUpdate, RESTART_MS, type HubConnectionLike, type LiveUpdate, type Timers } from "./hub";

const SHOP = "0b5e8c52-7f4d-4f6e-9a51-2d1c3b4a5e6f";
const OTHER = "9d1f2e3c-4b5a-4c6d-8e7f-0a1b2c3d4e5f";

/** A hub connection that records calls and lets a test drive its events. */
class FakeConnection implements HubConnectionLike {
  readonly calls: string[] = [];
  readonly refuse = new Set<string>();
  stopped = false;
  failStart = false;
  private traces?: (...args: unknown[]) => void;
  private reconnectingHandler?: () => void;
  private reconnectedHandler?: () => void;
  private closeHandler?: () => void;

  start(): Promise<void> {
    return this.failStart ? Promise.reject(new Error("401")) : Promise.resolve();
  }

  stop(): Promise<void> {
    this.stopped = true;
    return Promise.resolve();
  }

  invoke(methodName: string, ...args: unknown[]): Promise<unknown> {
    this.calls.push(`${methodName} ${String(args[0])}`);
    if (methodName === "Watch" && this.refuse.has(String(args[0]))) {
      return Promise.reject(new Error("Project not found."));
    }

    return Promise.resolve(undefined);
  }

  on(methodName: string, handler: (...args: unknown[]) => void): void {
    if (methodName === "traces") {
      this.traces = handler;
    }
  }

  onreconnecting(callback: () => void): void {
    this.reconnectingHandler = callback;
  }

  onreconnected(callback: () => void): void {
    this.reconnectedHandler = callback;
  }

  onclose(callback: () => void): void {
    this.closeHandler = callback;
  }

  send(value: unknown) {
    this.traces?.(value);
  }

  reconnecting() {
    this.reconnectingHandler?.();
  }

  reconnected() {
    this.reconnectedHandler?.();
  }

  close() {
    this.closeHandler?.();
  }
}

/** Timers that move only when the test says so. */
class FakeTimers implements Timers {
  private now = 0;
  private next = 1;
  private readonly pending = new Map<number, { at: number; callback: () => void }>();

  setTimeout(callback: () => void, ms: number): unknown {
    const id = this.next++;
    this.pending.set(id, { at: this.now + ms, callback });
    return id;
  }

  clearTimeout(handle: unknown): void {
    this.pending.delete(handle as number);
  }

  advance(ms: number) {
    this.now += ms;
    for (const [id, timer] of [...this.pending]) {
      if (timer.at <= this.now) {
        this.pending.delete(id);
        timer.callback();
      }
    }
  }
}

/** Lets every queued promise and microtask run. */
const settle = () => new Promise((resolve) => setTimeout(resolve, 0));

function setup() {
  const connections: FakeConnection[] = [];
  const timers = new FakeTimers();
  let failConnect = false;
  let failNextStart = false;
  const hub = new LiveHub(async () => {
    if (failConnect) {
      throw new Error("offline");
    }

    const connection = new FakeConnection();
    connection.failStart = failNextStart;
    failNextStart = false;
    connections.push(connection);
    return connection;
  }, timers);

  return {
    hub,
    timers,
    connections,
    /** The connection the hub built nth (from 0). */
    at: (index: number): FakeConnection => {
      const connection = connections[index];
      if (connection === undefined) {
        throw new Error(`The hub built ${connections.length} connections, not ${index + 1}.`);
      }

      return connection;
    },
    failConnect: (fail: boolean) => {
      failConnect = fail;
    },
    failNextStart: () => {
      failNextStart = true;
    },
  };
}

function update(projectId: string): LiveUpdate {
  return {
    projectId,
    traces: [
      {
        traceId: "4bf92f3577b34da6a3ce929d0e0e4736",
        startedAt: "2026-12-06T12:00:00Z",
        endedAt: "2026-12-06T12:00:01Z",
        spans: 2,
        errors: 0,
      },
    ],
    more: 0,
  };
}

/** A watcher that keeps what it heard. */
function listener() {
  const updates: LiveUpdate[] = [];
  const states: boolean[] = [];
  return {
    updates,
    states,
    onUpdate: (u: LiveUpdate) => updates.push(u),
    onStreaming: (s: boolean) => states.push(s),
    get streaming() {
      return states.at(-1) ?? false;
    },
  };
}

const ignore = () => {};

describe("LiveHub", () => {
  it("opens one connection, watches the project and passes on its updates only", async () => {
    const { hub, at, connections } = setup();
    const page = listener();

    hub.watch(SHOP, page.onUpdate, page.onStreaming);
    await settle();

    expect(connections).toHaveLength(1);
    expect(at(0).calls).toEqual([`Watch ${SHOP}`]);
    expect(page.streaming).toBe(true);

    at(0).send(update(OTHER));
    at(0).send(update(SHOP.toUpperCase()));
    at(0).send({ projectId: SHOP }); // not an update
    at(0).send("hello");
    expect(page.updates.map((u) => u.projectId)).toEqual([SHOP.toUpperCase()]);
  });

  it("shares the connection and the watch between pages of one project", async () => {
    const { hub, at, connections } = setup();
    const first = listener();
    const second = listener();

    const stopFirst = hub.watch(SHOP, first.onUpdate, first.onStreaming);
    hub.watch(SHOP, second.onUpdate, second.onStreaming);
    await settle();

    expect(connections).toHaveLength(1);
    expect(at(0).calls).toEqual([`Watch ${SHOP}`]);
    expect(second.streaming).toBe(true);

    stopFirst();
    await settle();
    expect(at(0).calls).toEqual([`Watch ${SHOP}`]);

    at(0).send(update(SHOP));
    expect(first.updates).toHaveLength(0);
    expect(second.updates).toHaveLength(1);
  });

  it("tells a page that joins a watched project at once, but after the call returns", async () => {
    const { hub } = setup();
    hub.watch(SHOP, ignore, ignore);
    await settle();

    const late = listener();
    hub.watch(SHOP, late.onUpdate, late.onStreaming);
    expect(late.states).toEqual([]);
    await settle();
    expect(late.states).toEqual([true]);
  });

  it("unwatches a project nobody shows, and closes the connection once it has stood idle", async () => {
    const { hub, at, timers } = setup();

    const stop = hub.watch(SHOP, ignore, ignore);
    await settle();
    stop();
    await settle();

    expect(at(0).calls).toEqual([`Watch ${SHOP}`, `Unwatch ${SHOP}`]);
    expect(at(0).stopped).toBe(false);

    timers.advance(IDLE_MS);
    await settle();
    expect(at(0).stopped).toBe(true);
  });

  it("keeps an idle connection for the next page that comes within the wait", async () => {
    const { hub, at, timers, connections } = setup();
    const stop = hub.watch(SHOP, ignore, ignore);
    await settle();
    stop();
    await settle();

    timers.advance(IDLE_MS - 1);
    const next = listener();
    hub.watch(OTHER, next.onUpdate, next.onStreaming);
    timers.advance(IDLE_MS);
    await settle();

    expect(connections).toHaveLength(1);
    expect(at(0).stopped).toBe(false);
    expect(at(0).calls.at(-1)).toBe(`Watch ${OTHER}`);
    expect(next.streaming).toBe(true);
  });

  it("stops streaming while SignalR reconnects, and watches again once it is back", async () => {
    const { hub, at } = setup();
    const page = listener();
    hub.watch(SHOP, page.onUpdate, page.onStreaming);
    await settle();

    at(0).reconnecting();
    expect(page.streaming).toBe(false);
    at(0).send(update(SHOP)); // not watched on the new connection yet
    expect(page.updates).toHaveLength(0);

    at(0).reconnected();
    await settle();
    expect(at(0).calls).toEqual([`Watch ${SHOP}`, `Watch ${SHOP}`]);
    expect(page.streaming).toBe(true);
  });

  it("starts afresh a while after the connection closes for good", async () => {
    const { hub, at, timers, connections } = setup();
    const page = listener();
    hub.watch(SHOP, page.onUpdate, page.onStreaming);
    await settle();

    at(0).close();
    expect(page.streaming).toBe(false);

    timers.advance(RESTART_MS - 1);
    await settle();
    expect(connections).toHaveLength(1);

    timers.advance(1);
    await settle();
    expect(connections).toHaveLength(2);
    expect(at(1).calls).toEqual([`Watch ${SHOP}`]);
    expect(page.streaming).toBe(true);
  });

  it("leaves the page polling when the stream cannot be built, and tries again later", async () => {
    const { hub, timers, connections, failConnect } = setup();
    const page = listener();
    failConnect(true);

    hub.watch(SHOP, page.onUpdate, page.onStreaming);
    await settle();
    expect(page.streaming).toBe(false);

    failConnect(false);
    timers.advance(RESTART_MS);
    await settle();
    expect(connections).toHaveLength(1);
    expect(page.streaming).toBe(true);
  });

  it("tries again later when the hub refuses to start, as it does when signed out", async () => {
    const { hub, at, timers, connections, failNextStart } = setup();
    const page = listener();
    failNextStart();

    hub.watch(SHOP, page.onUpdate, page.onStreaming);
    await settle();
    expect(connections).toHaveLength(1);
    expect(at(0).calls).toEqual([]);
    expect(page.streaming).toBe(false);

    timers.advance(RESTART_MS);
    await settle();
    expect(connections).toHaveLength(2);
    expect(page.streaming).toBe(true);
  });

  it("does not ask again for a project the hub refused, until the connection is new", async () => {
    const { hub, at } = setup();
    const shop = listener();
    const other = listener();

    hub.watch(SHOP, shop.onUpdate, shop.onStreaming);
    await settle();
    at(0).refuse.add(OTHER);
    hub.watch(OTHER, other.onUpdate, other.onStreaming);
    await settle();
    hub.watch(SHOP, ignore, ignore);
    await settle();

    expect(at(0).calls).toEqual([`Watch ${SHOP}`, `Watch ${OTHER}`]);
    expect(other.streaming).toBe(false);
    expect(shop.streaming).toBe(true);

    at(0).refuse.clear();
    at(0).reconnecting();
    at(0).reconnected();
    await settle();
    expect(other.streaming).toBe(true);
  });

  it("opens only one connection when pages watch before the first is ready", async () => {
    const { hub, at, connections } = setup();
    hub.watch(SHOP, ignore, ignore);
    hub.watch(OTHER, ignore, ignore);
    await settle();

    expect(connections).toHaveLength(1);
    expect([...at(0).calls].sort()).toEqual([`Watch ${OTHER}`, `Watch ${SHOP}`].sort());
  });
});

describe("readUpdate", () => {
  it("reads the hub's update", () => {
    expect(readUpdate(update(SHOP))).toEqual(update(SHOP));
  });

  it.each([
    null,
    undefined,
    3,
    "x",
    [],
    { projectId: SHOP },
    { projectId: 1, traces: [], more: 0 },
    { projectId: SHOP, traces: {}, more: 0 },
    { projectId: SHOP, traces: [], more: "0" },
  ])("refuses %j", (value) => expect(readUpdate(value)).toBeNull());
});
