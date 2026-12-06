/**
 * The live stream (docs/decisions/0027-live-updates-over-signalr.md): one
 * connection per tab to the API's hub, shared by every page that shows a
 * project. A page watches a project and hears which of its traces just got new
 * spans; it then reads its list again. The stream never carries trace content
 * and never needs the page's filters.
 *
 * The connection opens for the first watcher and closes a little after the
 * last one leaves. When it drops, SignalR reconnects and the projects are
 * watched again. Until a project is watched on an open connection, its page
 * polls, and the watch's state tells it which.
 */

/** The hub's path; the dashboard's server forwards it to the API like /v1 and /auth. */
export const HUB_PATH = "/hubs/live";

/** The method the hub calls with an update. */
const TRACES_METHOD = "traces";

/** When SignalR loses the connection it tries again after these delays, then gives up. */
export const RECONNECT_DELAYS_MS = [0, 2_000, 10_000, 30_000];

/** After SignalR gives up, or the hub refuses to start, how long until a fresh start. */
export const RESTART_MS = 30_000;

/** How long a connection with no watchers stays open, for the next page to reuse. */
export const IDLE_MS = 10_000;

/** A trace that got new spans, as the hub announces it. */
export interface LiveTrace {
  traceId: string;
  startedAt: string;
  endedAt: string;
  spans: number;
  errors: number;
}

/** One project's announcement: up to 100 traces, newest first, and how many more there were. */
export interface LiveUpdate {
  projectId: string;
  traces: LiveTrace[];
  more: number;
}

/** What the hub connection must do. @microsoft/signalr's HubConnection does all of it. */
export interface HubConnectionLike {
  start(): Promise<void>;
  stop(): Promise<void>;
  invoke(methodName: string, ...args: unknown[]): Promise<unknown>;
  on(methodName: string, handler: (...args: unknown[]) => void): void;
  onreconnecting(callback: (error?: Error) => void): void;
  onreconnected(callback: (connectionId?: string) => void): void;
  onclose(callback: (error?: Error) => void): void;
}

export interface Timers {
  setTimeout(callback: () => void, ms: number): unknown;
  clearTimeout(handle: unknown): void;
}

const browserTimers: Timers = {
  setTimeout: (callback, ms) => globalThis.setTimeout(callback, ms),
  clearTimeout: (handle) => globalThis.clearTimeout(handle as ReturnType<typeof setTimeout>),
};

interface Watcher {
  projectId: string;
  onUpdate: (update: LiveUpdate) => void;
  onStreaming: (streaming: boolean) => void;
}

/** The API writes project ids in lowercase; addresses might not. */
function projectKey(projectId: string): string {
  return projectId.toLowerCase();
}

/** An update as the hub sends it, or null for anything else. Only the project is needed to route it. */
export function readUpdate(value: unknown): LiveUpdate | null {
  if (typeof value !== "object" || value === null) {
    return null;
  }

  const { projectId, traces, more } = value as Record<string, unknown>;
  if (typeof projectId !== "string" || !Array.isArray(traces) || typeof more !== "number") {
    return null;
  }

  return { projectId, traces: traces as LiveTrace[], more };
}

export class LiveHub {
  private readonly watchers = new Set<Watcher>();
  /** Projects watched on the current connection. */
  private readonly watched = new Set<string>();
  /** Projects the hub refused on this connection (not found, or too many): asked again only after a reconnect. */
  private readonly refused = new Set<string>();
  private connection: HubConnectionLike | null = null;
  private open = false;
  /** Watch and Unwatch go one at a time, as the hub takes one call at a time. */
  private queue: Promise<void> = Promise.resolve();
  private syncQueued = false;
  private idleTimer: unknown = null;
  private restartTimer: unknown = null;

  constructor(
    private readonly connect: () => Promise<HubConnectionLike>,
    private readonly timers: Timers = browserTimers,
  ) {}

  /**
   * Watches a project until the returned function is called. `onStreaming`
   * hears whether the project is watched on an open connection: while it is
   * false, updates may be missed and the page should poll.
   */
  watch(projectId: string, onUpdate: (update: LiveUpdate) => void, onStreaming: (streaming: boolean) => void): () => void {
    const watcher: Watcher = { projectId: projectKey(projectId), onUpdate, onStreaming };
    this.watchers.add(watcher);
    this.cancelIdle();

    if (this.watched.has(watcher.projectId)) {
      // Told once the caller has its handle, never during this call.
      queueMicrotask(() => {
        if (this.watchers.has(watcher) && this.watched.has(watcher.projectId)) {
          onStreaming(true);
        }
      });
    }

    if (this.connection === null) {
      if (this.restartTimer === null) {
        void this.start();
      }
    } else {
      this.sync();
    }

    return () => {
      if (!this.watchers.delete(watcher)) {
        return;
      }

      this.sync();
      if (this.watchers.size === 0) {
        this.idleSoon();
      }
    };
  }

  private wanted(): Set<string> {
    return new Set([...this.watchers].map((w) => w.projectId));
  }

  private notify(projectId: string, streaming: boolean): void {
    for (const watcher of this.watchers) {
      if (watcher.projectId === projectId) {
        watcher.onStreaming(streaming);
      }
    }
  }

  /** The connection is gone or going: nothing is watched until it is back. */
  private dropAll(): void {
    const was = [...this.watched];
    this.watched.clear();
    this.refused.clear();
    for (const projectId of was) {
      this.notify(projectId, false);
    }
  }

  private idleSoon(): void {
    this.idleTimer ??= this.timers.setTimeout(() => {
      this.idleTimer = null;
      void this.stop();
    }, IDLE_MS);
  }

  private cancelIdle(): void {
    if (this.idleTimer !== null) {
      this.timers.clearTimeout(this.idleTimer);
      this.idleTimer = null;
    }
  }

  private scheduleRestart(): void {
    if (this.watchers.size === 0 || this.restartTimer !== null) {
      return;
    }

    this.restartTimer = this.timers.setTimeout(() => {
      this.restartTimer = null;
      if (this.connection === null && this.watchers.size > 0) {
        void this.start();
      }
    }, RESTART_MS);
  }

  private async start(): Promise<void> {
    // Claimed before the first await, so a second watcher does not start another.
    const pending: HubConnectionLike = placeholder();
    this.connection = pending;

    let connection: HubConnectionLike;
    try {
      connection = await this.connect();
    } catch {
      this.connection = null;
      this.scheduleRestart();
      return;
    }

    if (this.connection !== pending) {
      return;
    }

    this.connection = connection;
    connection.on(TRACES_METHOD, (value) => this.receive(value));
    connection.onreconnecting(() => {
      if (this.connection === connection) {
        this.open = false;
        this.dropAll();
      }
    });
    connection.onreconnected(() => {
      if (this.connection === connection) {
        this.open = true;
        this.sync();
      }
    });
    connection.onclose(() => {
      if (this.connection === connection) {
        this.connection = null;
        this.open = false;
        this.dropAll();
        this.scheduleRestart();
      }
    });

    try {
      await connection.start();
    } catch {
      // Signed out, refused, or unreachable: the pages poll, and the stream tries again later.
      if (this.connection === connection) {
        this.connection = null;
        this.scheduleRestart();
      }

      return;
    }

    if (this.connection !== connection) {
      return;
    }

    this.open = true;
    if (this.watchers.size === 0) {
      this.idleSoon();
    }

    this.sync();
  }

  private async stop(): Promise<void> {
    if (this.watchers.size > 0) {
      return;
    }

    const connection = this.connection;
    this.connection = null;
    this.open = false;
    this.dropAll();
    if (connection !== null) {
      try {
        await connection.stop();
      } catch {
        // Already closed.
      }
    }
  }

  /** Brings the hub's watch list in line with the watchers, after the calls before it. */
  private sync(): void {
    if (this.syncQueued) {
      return;
    }

    this.syncQueued = true;
    this.queue = this.queue
      .then(async () => {
        this.syncQueued = false;
        await this.syncNow();
      })
      // A watcher's callback that throws must not stop every later sync.
      .catch(() => {});
  }

  private async syncNow(): Promise<void> {
    const connection = this.connection;
    if (connection === null || !this.open) {
      return;
    }

    const wanted = this.wanted();
    for (const projectId of [...this.watched]) {
      if (!wanted.has(projectId)) {
        this.watched.delete(projectId);
        try {
          await connection.invoke("Unwatch", projectId);
        } catch {
          // Closing or closed; the hub forgets it with the connection.
        }
      }
    }

    for (const projectId of wanted) {
      if (this.watched.has(projectId) || this.refused.has(projectId)) {
        continue;
      }

      try {
        await connection.invoke("Watch", projectId);
      } catch {
        // Refused (no such project for this user, or too many on this
        // connection) or the connection dropped: the page polls instead.
        if (this.connection === connection && this.open) {
          this.refused.add(projectId);
        }

        continue;
      }

      if (this.connection !== connection || !this.open) {
        return;
      }

      this.watched.add(projectId);
      if (this.wanted().has(projectId)) {
        this.notify(projectId, true);
      } else {
        // Its last watcher left during the call.
        this.sync();
      }
    }
  }

  private receive(value: unknown): void {
    const update = readUpdate(value);
    if (update === null) {
      return;
    }

    const projectId = projectKey(update.projectId);
    if (!this.watched.has(projectId)) {
      return;
    }

    for (const watcher of this.watchers) {
      if (watcher.projectId === projectId) {
        watcher.onUpdate(update);
      }
    }
  }
}

/** Holds the connection slot while the real one is built. */
function placeholder(): HubConnectionLike {
  const never = () => Promise.resolve();
  return { start: never, stop: never, invoke: never, on() {}, onreconnecting() {}, onreconnected() {}, onclose() {} };
}

/** Builds the tab's connection; @microsoft/signalr is loaded only when a page first watches. */
async function connectToHub(): Promise<HubConnectionLike> {
  const signalR = await import("@microsoft/signalr");
  return new signalR.HubConnectionBuilder()
    .withUrl(HUB_PATH, { withCredentials: true })
    .withAutomaticReconnect(RECONNECT_DELAYS_MS)
    // A failure falls back to polling, which the Live button shows; the console stays quiet.
    .configureLogging(signalR.LogLevel.None)
    .build();
}

let shared: LiveHub | null = null;

/** The tab's one live connection. */
export function liveHub(): LiveHub {
  shared ??= new LiveHub(connectToHub);
  return shared;
}
