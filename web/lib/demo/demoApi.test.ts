import { describe, expect, it } from "vitest";
import { ApiError } from "../api/client";
import type { CallStats, ErrorGroup, Session, Trace, User } from "../api/types";
import { createDemoApi, DEMO_ORGANIZATION_ID, DEMO_PROJECT_ID, defaultInterval } from "./demoApi";
import { DEMO_RULES } from "./alerts";
import { DAY_MS, DOWNGRADES, HOUR_MS, incidentsOn, MINUTE_MS, PRICES, releaseOn } from "./simulator";

/** Wednesday 2 December 2026, 15:30:12.345 UTC. */
const NOW = Date.UTC(2026, 11, 2, 15, 30, 12, 345);
const api = createDemoApi({ now: () => NOW });
const P = DEMO_PROJECT_ID;
const iso = (ms: number) => new Date(ms).toISOString();

async function failure(promise: Promise<unknown>): Promise<ApiError> {
  const error = await promise.then(
    () => null,
    (e: unknown) => e,
  );
  expect(error).toBeInstanceOf(ApiError);
  return error as ApiError;
}

async function allPages(query: Parameters<typeof api.traces>[1]): Promise<Trace[]> {
  const items: Trace[] = [];
  let cursor: string | undefined;
  do {
    const page = await api.traces(P, { ...query, cursor });
    items.push(...page.items);
    cursor = page.nextCursor ?? undefined;
  } while (cursor !== undefined);
  return items;
}

describe("the demo workspace", () => {
  it("has one project the visitor owns", async () => {
    const me = await api.me();

    expect(me.organizations).toHaveLength(1);
    expect(me.organizations[0]).toMatchObject({ id: DEMO_ORGANIZATION_ID, role: "owner" });
    expect(me.organizations[0]!.projects.map((p) => p.id)).toEqual([P]);
    expect(await api.project(P)).toMatchObject({ id: P, retentionDays: 30 });
    expect(await api.projects(DEMO_ORGANIZATION_ID)).toHaveLength(1);
    expect((await api.members(DEMO_ORGANIZATION_ID)).length).toBeGreaterThan(1);
    expect((await api.keys(P)).every((key) => /^[a-z2-7]{10}$/.test(key.prefix))).toBe(true);
  });

  it("keeps an audit log whose chain verifies", async () => {
    const first = await api.audit(DEMO_ORGANIZATION_ID, { limit: 4 });
    expect(first.items.map((e) => e.seq)).toEqual([23, 22, 21, 20]);
    expect(first.nextBefore).toBe(20);
    const rest = await api.audit(DEMO_ORGANIZATION_ID, { before: 8 });
    expect(rest.items.map((e) => e.seq)).toEqual([7, 6, 5, 4, 3, 2, 1]);
    expect(rest.nextBefore).toBeNull();
    expect(rest.items.at(-1)).toMatchObject({ action: "organization.created", actor: { id: "demo-visitor", login: "visitor" } });
    // Every key the demo shows was created in the log, by its own name.
    const created = [...first.items, ...rest.items].filter((e) => e.action === "key.created").map((e) => e.details?.name);
    expect(created.sort()).toEqual((await api.keys(P)).map((k) => k.name).sort());

    const check = await api.verifyAudit(DEMO_ORGANIZATION_ID);
    expect(check).toEqual({
      intact: true,
      entries: 23,
      head: { seq: 23, hash: first.items[0]!.hash },
      broken: null,
      checkedAt: iso(NOW),
    });
    expect((await failure(api.audit(DEMO_ORGANIZATION_ID, { limit: 101 }))).field("limit")).toBeDefined();
    expect((await failure(api.audit(DEMO_ORGANIZATION_ID, { before: 0 }))).field("before")).toBeDefined();
    expect((await failure(api.verifyAudit("other"))).code).toBe("not_found");
  });

  it("has no model for Ask Pulse, so its rules read questions", async () => {
    expect(await api.askStatus()).toEqual({ model: null });
    expect((await failure(api.ask(P, "errors today"))).code).toBe("ask_model_off");
  });

  it("knows no other project or organisation", async () => {
    expect((await failure(api.project("0193abcd"))).code).toBe("not_found");
    expect((await failure(api.traces("other", {}))).status).toBe(404);
    expect((await failure(api.members("other"))).code).toBe("not_found");
  });

  it("is read-only", async () => {
    const writes = [
      api.createOrganization("Acme"),
      api.renameOrganization(DEMO_ORGANIZATION_ID, "Acme"),
      api.addMember(DEMO_ORGANIZATION_ID, "someone", "member"),
      api.changeRole(DEMO_ORGANIZATION_ID, "demo-lead", "owner"),
      api.removeMember(DEMO_ORGANIZATION_ID, "demo-lead"),
      api.createProject(DEMO_ORGANIZATION_ID, { name: "New" }),
      api.updateProject(P, { name: "Renamed" }),
      api.createKey(P, "New key"),
      api.revokeKey(P, "key-production"),
      api.deleteProject(P, "support-assistant"),
      api.saveBudget(P, { monthlyUsd: 100, dailyUsd: null, policy: "warn", downgrades: [] }),
      api.removeBudget(P),
    ];

    for (const write of writes) {
      const error = await failure(write);
      expect(error.status).toBe(403);
      expect(error.code).toBe("demo_read_only");
      expect(error.message).toMatch(/read-only/);
    }
  });

  it("stops when the request is aborted", async () => {
    const controller = new AbortController();
    controller.abort();

    await expect(api.traces(P, {}, controller.signal)).rejects.toMatchObject({ name: "AbortError" });
    await expect(api.modelMetrics(P, {}, controller.signal)).rejects.toMatchObject({ name: "AbortError" });
    await expect(api.privacyMetrics(P, {}, controller.signal)).rejects.toMatchObject({ name: "AbortError" });
  });
});

describe("listing traces", () => {
  it("returns the newest finished traces of the last 24 hours, 50 at a time", async () => {
    const page = await api.traces(P, {});

    expect(page.items).toHaveLength(50);
    expect(page.nextCursor).not.toBeNull();
    for (const [i, trace] of page.items.entries()) {
      const start = Date.parse(trace.startedAt);
      expect(start).toBeGreaterThanOrEqual(NOW - DAY_MS);
      expect(Date.parse(trace.endedAt!)).toBeLessThanOrEqual(NOW);
      expect(trace.durationMs).toBe(Date.parse(trace.endedAt!) - start);
      expect(trace.status).toBe(trace.errorCount > 0 ? "error" : "ok");
      if (i > 0) {
        const previous = page.items[i - 1]!;
        expect(Date.parse(previous.startedAt) > start || (previous.startedAt === trace.startedAt && previous.traceId > trace.traceId)).toBe(
          true,
        );
      }
    }
  });

  it("pages through a window without repeating or skipping a trace", async () => {
    const window = { from: iso(NOW - 4 * MINUTE_MS), to: iso(NOW - 2 * MINUTE_MS) };
    const paged = await allPages({ ...window, limit: 7 });
    const whole = await api.traces(P, { ...window, limit: 100 });

    expect(whole.nextCursor).toBeNull();
    expect(paged.map((t) => t.traceId)).toEqual(whole.items.map((t) => t.traceId));
    expect(new Set(paged.map((t) => t.traceId)).size).toBe(paged.length);
    expect(paged.length).toBeGreaterThan(30);
  });

  it("filters by status, provider, model, tags, user, session and name", async () => {
    const window = { from: iso(NOW - 3 * HOUR_MS), to: iso(NOW), limit: 100 };
    const sample = (await api.traces(P, window)).items;
    const withSession = sample.find((t) => t.sessionRef !== null)!;

    const cases: [Parameters<typeof api.traces>[1], (t: Trace) => boolean][] = [
      [{ status: "error" }, (t) => t.status === "error"],
      [{ status: "ok" }, (t) => t.errorCount === 0],
      [{ provider: "Google" }, (t) => t.models.some((m) => PRICES[m]?.provider === "google")],
      [{ model: "gpt-4.1" }, (t) => t.models.includes("gpt-4.1")],
      [{ tags: ["support", "beta"] }, (t) => t.tags.includes("support") && t.tags.includes("beta")],
      [{ user: sample[0]!.userRef! }, (t) => t.userRef === sample[0]!.userRef],
      [{ session: withSession.sessionRef! }, (t) => t.sessionRef === withSession.sessionRef],
      [{ name: "REFUND" }, (t) => t.name === "refund_request"],
      [{ feedback: "up" }, (t) => t.feedback?.rating === "up"],
      [{ feedback: "down" }, (t) => t.feedback?.rating === "down"],
      [{ feedback: "any" }, (t) => t.feedback !== null],
      [{ feedback: "comment" }, (t) => (t.feedback?.comment ?? "") !== ""],
    ];

    for (const [filter, holds] of cases) {
      const items = (await api.traces(P, { ...window, ...filter })).items;
      expect(items.length, JSON.stringify(filter)).toBeGreaterThan(0);
      expect(items.every(holds), JSON.stringify(filter)).toBe(true);
    }

    expect((await api.traces(P, { ...window, name: "no such flow" })).items).toEqual([]);
  });

  it("shows a trace once it has finished", async () => {
    const recent = { from: iso(NOW - 2 * MINUTE_MS), to: iso(NOW + MINUTE_MS), limit: 100 };
    const before = await api.traces(P, recent);
    const later = createDemoApi({ now: () => NOW + 90_000 });
    const after = await later.traces(P, recent);

    expect(after.items.length).toBeGreaterThan(before.items.length);
    const ids = new Set(after.items.map((t) => t.traceId));
    expect(before.items.every((t) => ids.has(t.traceId))).toBe(true);
  });

  it("keeps 30 days", async () => {
    const old = await api.traces(P, { from: iso(NOW - 40 * DAY_MS), to: iso(NOW - 31 * DAY_MS) });

    expect(old.items).toEqual([]);
  });

  it("refuses queries the API refuses", async () => {
    expect((await failure(api.traces(P, { limit: 0 }))).field("limit")).toBeDefined();
    expect((await failure(api.traces(P, { limit: 101 }))).code).toBe("validation_failed");
    expect((await failure(api.traces(P, { cursor: "nope" }))).field("cursor")).toBeDefined();
    expect((await failure(api.traces(P, { from: iso(NOW), to: iso(NOW - 1) }))).field("from")).toBeDefined();
    expect((await failure(api.traces(P, { from: iso(NOW - 93 * DAY_MS), to: iso(NOW) }))).field("from")).toBeDefined();
    expect((await failure(api.traces(P, { to: "yesterday" }))).field("to")).toBeDefined();
    expect((await failure(api.traces(P, { tags: Array.from({ length: 11 }, (_, i) => `t${i}`) }))).field("tag")).toBeDefined();
  });
});

describe("sorted lists and totals", () => {
  const hour = { from: iso(NOW - HOUR_MS), to: iso(NOW) };

  it("lists the slowest and the costliest traces of the window first", async () => {
    for (const [sort, key] of [
      ["slowest", (t: Trace) => t.durationMs!],
      ["costliest", (t: Trace) => t.costUsd],
    ] as const) {
      const top = await api.traces(P, { ...hour, sort, limit: 10 });
      const all = await allPages({ ...hour, limit: 100 });

      expect(top.nextCursor).toBeNull();
      expect(top.items.map(key)).toEqual(all.map(key).sort((a, b) => b - a).slice(0, 10));
    }
  });

  it("filters by duration and cost", async () => {
    const all = await allPages({ ...hour, limit: 100 });
    const slow = await allPages({ ...hour, minDurationMs: 3_000, limit: 100 });
    const pricey = await allPages({ ...hour, minCostUsd: 0.01, limit: 100 });

    expect(slow.map((t) => t.traceId)).toEqual(all.filter((t) => t.durationMs! >= 3_000).map((t) => t.traceId));
    expect(pricey.map((t) => t.traceId)).toEqual(all.filter((t) => t.costUsd >= 0.01).map((t) => t.traceId));
    expect(slow.length).toBeGreaterThan(0);
    expect(slow.length).toBeLessThan(all.length);
  });

  it("totals what the list holds", async () => {
    const all = await allPages({ ...hour, limit: 100 });
    const totals = await api.traceTotals(P, hour);
    const durations = all.map((t) => t.durationMs!).sort((a, b) => a - b);
    const middle = (durations.length - 1) / 2;

    expect(totals).toMatchObject({
      from: hour.from,
      to: hour.to,
      traces: all.length,
      errorTraces: all.filter((t) => t.status === "error").length,
      inputTokens: all.reduce((sum, t) => sum + t.inputTokens, 0),
      outputTokens: all.reduce((sum, t) => sum + t.outputTokens, 0),
    });
    expect(totals.costUsd).toBeCloseTo(all.reduce((sum, t) => sum + t.costUsd, 0), 6);
    expect(totals.p50Ms).toBeCloseTo((durations[Math.floor(middle)]! + durations[Math.ceil(middle)]!) / 2, 1);
    expect(totals.p95Ms).toBeGreaterThanOrEqual(totals.p50Ms!);

    const failed = await api.traceTotals(P, { ...hour, status: "error" });
    expect(failed.traces).toBe(totals.errorTraces);
    const nobody = await api.traceTotals(P, { ...hour, user: "nobody" });
    expect(nobody).toMatchObject({ traces: 0, costUsd: 0, p50Ms: null, p95Ms: null });
  });

  it("refuses what the API refuses", async () => {
    const page = await api.traces(P, { limit: 1 });
    expect((await failure(api.traces(P, { sort: "cheapest" as "newest" }))).fields).toHaveProperty("sort");
    expect((await failure(api.traces(P, { sort: "slowest", cursor: page.nextCursor! }))).fields).toHaveProperty("cursor");
    expect((await failure(api.traces(P, { minDurationMs: -1 }))).fields).toHaveProperty("minDurationMs");
    expect((await failure(api.traceTotals(P, { minCostUsd: Number.NaN }))).fields).toHaveProperty("minCostUsd");
    expect((await failure(api.traceTotals("other", {}))).status).toBe(404);
  });
});

describe("one trace", () => {
  it("has its spans depth-first, children by start time, and matches the list", async () => {
    const listed = (await api.traces(P, { name: "answer_ticket", limit: 5 })).items;
    for (const item of listed) {
      const detail = await api.trace(P, item.traceId, item.startedAt);

      expect(detail.trace).toEqual(item);
      expect(detail.truncated).toBe(false);
      expect(detail.spans).toHaveLength(item.spanCount);
      expect(detail.spans[0]).toMatchObject({ parentSpanId: null, depth: 0, name: "answer_ticket" });
      expect(detail.spans.some((span) => span.depth === 2)).toBe(true);

      const depth = new Map<string, number>();
      for (const span of detail.spans) {
        if (span.parentSpanId !== null) {
          expect(depth.has(span.parentSpanId)).toBe(true); // parents come first
          expect(span.depth).toBe(depth.get(span.parentSpanId)! + 1);
        }
        depth.set(span.spanId, span.depth);
      }

      const cost = detail.spans.reduce((sum, span) => sum + (span.costUsd ?? 0), 0);
      expect(cost).toBeCloseTo(item.costUsd, 6);
    }
  });

  it("shows what the prompt cache read, wrote and saved on the calls that use it", async () => {
    const listed = (await api.traces(P, { name: "answer_ticket", limit: 25 })).items;
    const spans = (await Promise.all(listed.map((item) => api.trace(P, item.traceId, item.startedAt)))).flatMap((d) => d.spans);
    const drafts = spans.filter((span) => span.name === "draft_answer" && span.status === "ok" && span.model === "claude-sonnet-5-5");

    expect(drafts.length).toBeGreaterThan(0);
    for (const call of drafts) {
      // The 1,400-token system prompt is read from the cache, or written to it again once it has expired.
      expect((call.cacheReadTokens ?? 0) + (call.cacheWriteTokens ?? 0)).toBe(1_400);
      // Claude Sonnet 5.5: $2 input, $0.10 a read, $2.50 a write.
      expect(call.cacheSavedUsd).toBeCloseTo(call.cacheReadTokens === 1_400 ? (1_400 * 1.9) / 1e6 : (-1_400 * 0.5) / 1e6, 8);
    }

    const retrieval = spans.find((span) => span.kind === "retrieval")!;
    expect([retrieval.cacheReadTokens, retrieval.cacheWriteTokens, retrieval.cacheSavedUsd]).toEqual([null, null, null]);
  });

  it("returns what a span received and returned, with personal data masked", async () => {
    const [item] = (await api.traces(P, { name: "answer_ticket", limit: 1 })).items;
    const detail = await api.trace(P, item!.traceId);
    const root = await api.spanContent(P, item!.traceId, detail.spans[0]!.spanId);
    const llm = detail.spans.find((span) => span.kind === "llm" && span.status === "ok")!;
    const call = await api.spanContent(P, item!.traceId, llm.spanId, item!.startedAt);

    expect(root.spanId).toBe(detail.spans[0]!.spanId);
    expect(JSON.stringify(call.input)).toContain("messages");
    expect(call.output).not.toBeNull();
    expect(JSON.stringify([root.input, root.output, call.input, call.output])).not.toMatch(/@|\d{6,}/);
  });

  it("does not exist before it has finished, after retention, or with a malformed id", async () => {
    const page = await createDemoApi({ now: () => NOW + 5 * MINUTE_MS }).traces(P, { from: iso(NOW), limit: 1 });
    const future = page.items[0]!;

    expect((await failure(api.trace(P, future.traceId))).code).toBe("not_found");
    expect((await failure(createDemoApi({ now: () => NOW + 31 * DAY_MS }).trace(P, future.traceId))).status).toBe(404);
    expect((await failure(api.trace(P, "not-a-trace"))).code).toBe("not_found");
    expect((await failure(api.trace(P, "4bf92f3577b34da6a3ce929d0e0e4736"))).code).toBe("not_found");

    const [item] = (await api.traces(P, { limit: 1 })).items;
    expect((await failure(api.spanContent(P, item!.traceId, "0000000000000001"))).code).toBe("not_found");
  });
});

describe("users", () => {
  const window = { from: iso(NOW - 3 * HOUR_MS), to: iso(NOW) };

  /** Every user of the window, page after page. */
  async function allUsers(query: Parameters<typeof api.users>[1]): Promise<User[]> {
    const items: User[] = [];
    let cursor: string | undefined;
    do {
      const page = await api.users(P, { ...query, sort: "recent", cursor });
      items.push(...page.items);
      cursor = page.nextCursor ?? undefined;
    } while (cursor !== undefined);
    return items;
  }

  it("add up the window's traces that name them, last seen first", async () => {
    const users = await allUsers({ ...window, limit: 100 });
    const traces = await allPages({ ...window, limit: 100 });

    expect(new Set(users.map((u) => u.userRef))).toEqual(new Set(traces.map((t) => t.userRef)));
    expect(users.length).toBe(new Set(users.map((u) => u.userRef)).size);
    expect(users.length).toBeGreaterThan(100);
    expect(users.map((u) => Date.parse(u.lastSeenAt))).toEqual(users.map((u) => Date.parse(u.lastSeenAt)).sort((a, b) => b - a));
    const busy = users.reduce((a, b) => (b.traces > a.traces ? b : a));
    const own = traces.filter((t) => t.userRef === busy.userRef);
    expect(busy).toEqual({
      userRef: own[0]!.userRef,
      firstSeenAt: own.at(-1)!.startedAt,
      lastSeenAt: iso(Math.max(...own.map((t) => Date.parse(t.endedAt!)))),
      sessions: new Set(own.flatMap((t) => t.sessionRef ?? [])).size,
      traces: own.length,
      errorTraces: own.filter((t) => t.status === "error").length,
      inputTokens: own.reduce((sum, t) => sum + t.inputTokens, 0),
      outputTokens: own.reduce((sum, t) => sum + t.outputTokens, 0),
      costUsd: expect.closeTo(own.reduce((sum, t) => sum + t.costUsd, 0), 7),
      ratedUp: own.filter((t) => t.feedback?.rating === "up").length,
      ratedDown: own.filter((t) => t.feedback?.rating === "down").length,
    });
    expect(busy.sessions).toBeGreaterThan(1);
    expect(users.reduce((sum, u) => sum + u.traces, 0)).toBe(traces.length);
  });

  it("sort, filter and total like the API", async () => {
    const all = await allUsers({ ...window, limit: 37 });
    const failed = all.filter((u) => u.errorTraces > 0);
    const costs = all.map((u) => u.costUsd).sort((a, b) => b - a);

    const costliest = await api.users(P, { ...window, limit: 5 });
    expect(costliest.nextCursor).toBeNull();
    expect(costliest.items.map((u) => u.costUsd)).toEqual(costs.slice(0, 5));
    const failing = await api.users(P, { ...window, sort: "failing", limit: 5 });
    expect(failing.items.map((u) => u.errorTraces)).toEqual(all.map((u) => u.errorTraces).sort((a, b) => b - a).slice(0, 5));
    expect(await allUsers({ ...window, status: "error" })).toEqual(failed);
    expect(await allUsers({ ...window, user: all[3]!.userRef })).toEqual([all[3]]);

    const top = Math.ceil(all.length / 10);
    expect(await api.userTotals(P, window)).toEqual({
      ...window,
      users: all.length,
      errorUsers: failed.length,
      traces: all.reduce((sum, u) => sum + u.traces, 0),
      inputTokens: all.reduce((sum, u) => sum + u.inputTokens, 0),
      outputTokens: all.reduce((sum, u) => sum + u.outputTokens, 0),
      costUsd: expect.closeTo(costs.reduce((sum, c) => sum + c, 0), 6),
      topUsers: top,
      topCostUsd: expect.closeTo(costs.slice(0, top).reduce((sum, c) => sum + c, 0), 6),
      unnamedTraces: 0,
    });
  });

  it("refuse what the API refuses", async () => {
    await expect(api.users(P, { sort: "newest" as "recent" })).rejects.toMatchObject({ status: 400 });
    await expect(api.users(P, { cursor: "1-user_a" })).rejects.toMatchObject({ status: 400 });
    await expect(api.users(P, { sort: "recent", cursor: "nonsense" })).rejects.toMatchObject({ status: 400 });
    await expect(api.users(P, { limit: 101 })).rejects.toMatchObject({ status: 400 });
    await expect(api.userTotals("other", window)).rejects.toMatchObject({ status: 404 });
  });
});

describe("sessions", () => {
  const window = { from: iso(NOW - 3 * HOUR_MS), to: iso(NOW) };

  /** Every session of the window, page after page. */
  async function allSessions(query: Parameters<typeof api.sessions>[1]): Promise<Session[]> {
    const items: Session[] = [];
    let cursor: string | undefined;
    do {
      const page = await api.sessions(P, { ...query, cursor });
      items.push(...page.items);
      cursor = page.nextCursor ?? undefined;
    } while (cursor !== undefined);
    return items;
  }

  it("total the window's traces that share a session, latest activity first", async () => {
    const sessions = await allSessions({ ...window, limit: 100 });
    const traces = (await allPages({ ...window, limit: 100 })).filter((t) => t.sessionRef !== null);

    expect(new Set(sessions.map((s) => s.sessionRef))).toEqual(new Set(traces.map((t) => t.sessionRef)));
    expect(sessions.length).toBe(new Set(sessions.map((s) => s.sessionRef)).size);
    expect(sessions.map((s) => Date.parse(s.endedAt))).toEqual(sessions.map((s) => Date.parse(s.endedAt)).sort((a, b) => b - a));
    const busy = sessions.reduce((a, b) => (b.traces > a.traces ? b : a));
    const own = traces.filter((t) => t.sessionRef === busy.sessionRef);
    expect(busy.traces).toBeGreaterThan(5);
    expect(busy).toEqual({
      sessionRef: own[0]!.sessionRef,
      userRef: own[0]!.userRef,
      startedAt: own.at(-1)!.startedAt,
      endedAt: iso(Math.max(...own.map((t) => Date.parse(t.endedAt!)))),
      durationMs: Math.max(...own.map((t) => Date.parse(t.endedAt!))) - Date.parse(own.at(-1)!.startedAt),
      traces: own.length,
      errorTraces: own.filter((t) => t.status === "error").length,
      inputTokens: own.reduce((sum, t) => sum + t.inputTokens, 0),
      outputTokens: own.reduce((sum, t) => sum + t.outputTokens, 0),
      costUsd: expect.closeTo(own.reduce((sum, t) => sum + t.costUsd, 0), 8),
      ratedUp: own.filter((t) => t.feedback?.rating === "up").length,
      ratedDown: own.filter((t) => t.feedback?.rating === "down").length,
    });
    const rated = (rating: "up" | "down") => traces.filter((t) => t.feedback?.rating === rating).length;
    expect(rated("up")).toBeGreaterThan(0);
    expect(sessions.reduce((sum, s) => sum + s.ratedUp, 0)).toBe(rated("up"));
    expect(sessions.reduce((sum, s) => sum + s.ratedDown, 0)).toBe(rated("down"));
  });

  it("page without repeating or skipping one", async () => {
    const whole = await allSessions({ ...window, limit: 100 });
    const paged = await allSessions({ ...window, limit: 37 });

    expect(paged).toEqual(whole);
    expect(whole.length).toBeGreaterThan(300);
  });

  it("filter by user and by failure, and the totals match the list", async () => {
    const all = await allSessions({ ...window, limit: 100 });
    const failed = all.filter((s) => s.errorTraces > 0);
    expect(failed.length).toBeGreaterThan(0);

    expect(await allSessions({ ...window, status: "error" })).toEqual(failed);
    expect((await api.sessionTotals(P, { ...window, status: "ok" })).sessions).toBe(all.length - failed.length);
    const user = all[0]!.userRef!;
    expect(await allSessions({ ...window, user })).toEqual(all.filter((s) => s.userRef === user));
    expect(await api.sessionTotals(P, window)).toEqual({
      ...window,
      sessions: all.length,
      errorSessions: failed.length,
      traces: all.reduce((sum, s) => sum + s.traces, 0),
      inputTokens: all.reduce((sum, s) => sum + s.inputTokens, 0),
      outputTokens: all.reduce((sum, s) => sum + s.outputTokens, 0),
      costUsd: expect.closeTo(all.reduce((sum, s) => sum + s.costUsd, 0), 6),
    });
  });

  it("sort the busiest and the costliest first, without further pages", async () => {
    const all = await allSessions({ ...window, limit: 100 });

    const busiest = await api.sessions(P, { ...window, sort: "busiest", limit: 5 });
    expect(busiest.nextCursor).toBeNull();
    expect(busiest.items.map((s) => s.traces)).toEqual(all.map((s) => s.traces).sort((a, b) => b - a).slice(0, 5));
    const costliest = await api.sessions(P, { ...window, sort: "costliest", limit: 5 });
    expect(costliest.items.map((s) => s.costUsd)).toEqual(all.map((s) => s.costUsd).sort((a, b) => b - a).slice(0, 5));
  });

  it("read as a conversation, oldest first, 50 turns at a time", async () => {
    const [busiest] = (await api.sessions(P, { from: iso(NOW - 7 * DAY_MS), to: iso(NOW), sort: "busiest", limit: 1 })).items;
    const first = await api.sessionTurns(P, { session: busiest!.sessionRef });
    const second = await api.sessionTurns(P, { session: busiest!.sessionRef, cursor: first.nextCursor! });

    expect(first.session).toEqual(busiest);
    expect(second.session).toEqual(busiest);
    expect(first.turns).toHaveLength(50);
    expect(second.nextCursor).toBeNull();
    const turns = [...first.turns, ...second.turns];
    expect(turns).toHaveLength(busiest!.traces);
    expect(turns.map((t) => t.trace.startedAt)).toEqual(turns.map((t) => t.trace.startedAt).sort());
    expect(turns.every((t) => t.trace.sessionRef === busiest!.sessionRef && t.asked !== null)).toBe(true);
  });

  it("answer with the last model call's text, and with nothing when it failed", async () => {
    const failed = await allSessions({ from: iso(NOW - DAY_MS), to: iso(NOW), status: "error", limit: 100 });
    const answered: boolean[] = [];
    for (const session of failed.slice(0, 60)) {
      for (const turn of (await api.sessionTurns(P, { session: session.sessionRef })).turns) {
        const { spans } = await api.trace(P, turn.trace.traceId);
        const last = spans.filter((s) => s.kind === "llm").sort((a, b) => Date.parse(b.endedAt) - Date.parse(a.endedAt))[0];
        expect(turn.answered !== null).toBe(last !== undefined && last.status === "ok");
        answered.push(turn.answered !== null);
      }
    }

    expect(new Set(answered)).toEqual(new Set([true, false]));
  });

  it("refuse what the API refuses", async () => {
    const bad = async (promise: Promise<unknown>, field: string) => {
      const error = await failure(promise);
      expect([error.code, error.field(field) !== undefined]).toEqual(["validation_failed", true]);
    };

    await bad(api.sessions(P, { sort: "newest" as never }), "sort");
    await bad(api.sessions(P, { status: "failed" as never }), "status");
    await bad(api.sessions(P, { limit: 101 }), "limit");
    await bad(api.sessions(P, { cursor: "nonsense" }), "cursor");
    await bad(api.sessions(P, { sort: "busiest", cursor: "mfx-sess_1mfa7fk" }), "cursor");
    await bad(api.sessionTurns(P, { session: "" }), "session");
    expect((await failure(api.sessionTurns(P, { session: "chat-1" }))).code).toBe("not_found");
    expect((await failure(api.sessions("other", {}))).code).toBe("not_found");
    expect((await failure(api.sessionTotals("other", {}))).code).toBe("not_found");
  });
});

describe("exporting traces", () => {
  const linesOf = async (file: Blob) =>
    (await file.text())
      .split("\n")
      .filter((line) => line !== "")
      .map((line) => JSON.parse(line) as Record<string, unknown>);

  it("writes the window's traces oldest first, one per line, with their spans and what they captured", async () => {
    const window = { from: iso(NOW - 4 * MINUTE_MS), to: iso(NOW - 2 * MINUTE_MS) };
    const listed = (await api.traces(P, { ...window, limit: 100 })).items;
    const exported = await api.exportTraces(P, { ...window, content: true });
    const lines = await linesOf(exported.file);

    expect(exported).toMatchObject({ traces: listed.length, complete: true });
    expect(exported.fileName).toBe("pulse-support-assistant-20261202T1526-20261202T1528.jsonl");
    expect(lines.map((line) => line.traceId)).toEqual(listed.map((t) => t.traceId).reverse());

    const [first] = lines;
    const trace = listed.find((t) => t.traceId === first!.traceId)!;
    expect(Object.keys(first!)).toEqual([
      "traceId",
      "name",
      "startedAt",
      "endedAt",
      "status",
      "userRef",
      "sessionRef",
      "tags",
      "metadata",
      "spanCount",
      "errorCount",
      "inputTokens",
      "outputTokens",
      "costUsd",
      "feedback",
      "spans",
    ]);
    expect(first).toMatchObject({ startedAt: trace.startedAt, status: trace.status, costUsd: trace.costUsd });
    const spans = first!.spans as Record<string, unknown>[];
    expect(spans).toHaveLength(trace.spanCount);
    expect(spans.some((span) => span.kind === "llm" && JSON.stringify(span.input).includes("messages"))).toBe(true);
  });

  it("applies the filters and leaves out prompts and outputs when asked", async () => {
    const exported = await api.exportTraces(P, { from: iso(NOW - HOUR_MS), status: "error", content: false });
    const lines = await linesOf(exported.file);

    expect(lines.length).toBeGreaterThan(0);
    expect(lines.every((line) => line.status === "error")).toBe(true);
    const spans = lines.flatMap((line) => line.spans as Record<string, unknown>[]);
    expect(spans.some((span) => "input" in span || "output" in span)).toBe(false);
    expect(spans.some((span) => span.model !== null)).toBe(true);
  });

  it("writes what people thought of the answers, and their comments only with the content", async () => {
    const query = { from: iso(NOW - 6 * HOUR_MS), feedback: "comment" as const };
    const listed = (await api.traces(P, { ...query, limit: 100 })).items;
    const [withContent, without] = await Promise.all(
      [true, false].map(async (content) => (await linesOf((await api.exportTraces(P, { ...query, content })).file)).map((line) => line.feedback)),
    );

    expect(listed.length).toBeGreaterThan(0);
    expect(withContent).toEqual(listed.map((t) => t.feedback).reverse());
    expect(without).toEqual(listed.map((t) => ({ rating: t.feedback!.rating, ratedAt: t.feedback!.ratedAt })).reverse());
  });

  it("stops at 10,000 traces with a line to continue from", async () => {
    const exported = await api.exportTraces(P, { content: false });
    const lines = await linesOf(exported.file);

    expect(exported).toMatchObject({ traces: 10_000, complete: false });
    expect(lines).toHaveLength(10_001);
    expect(Object.keys(lines[10_000]!)).toEqual(["next"]);
    expect(Date.parse(lines[0]!.startedAt as string)).toBeGreaterThanOrEqual(NOW - DAY_MS);
  });

  it("refuses what the API refuses", async () => {
    expect((await failure(api.exportTraces("other", { content: true }))).code).toBe("not_found");
    expect((await failure(api.exportTraces(P, { from: iso(NOW), to: iso(NOW - 1), content: true }))).field("from")).toBeDefined();
  });
});

describe("model metrics", () => {
  it("picks the finest interval with at most 200 points", () => {
    expect(defaultInterval(HOUR_MS)).toBe("1m");
    expect(defaultInterval(DAY_MS)).toBe("15m");
    expect(defaultInterval(7 * DAY_MS)).toBe("1h");
    expect(defaultInterval(30 * DAY_MS)).toBe("6h");
    expect(defaultInterval(92 * DAY_MS)).toBe("1d");
  });

  it("tells how long streamed calls took to their first token", async () => {
    const metrics = await api.modelMetrics(P, { from: iso(NOW - 6 * HOUR_MS), to: iso(NOW) });
    const { calls, streamedCalls = 0, firstTokenP50Ms, firstTokenP95Ms, p50Ms } = metrics.totals;

    expect(streamedCalls).toBeGreaterThan(0);
    expect(streamedCalls).toBeLessThan(calls);
    expect(metrics.models.reduce((sum, m) => sum + (m.totals.streamedCalls ?? 0), 0)).toBe(streamedCalls);
    expect(firstTokenP50Ms!).toBeLessThan(p50Ms!);
    expect(firstTokenP95Ms!).toBeGreaterThan(firstTokenP50Ms!);
    // This model only ranks titles, and nobody waits to read that.
    const quiet = metrics.models.find((m) => m.model === "gpt-5-nano")!.totals;
    expect([quiet.streamedCalls, quiet.firstTokenP50Ms, quiet.firstTokenP95Ms]).toEqual([0, null, null]);
  });

  it("adds up what the prompt cache read, wrote and saved", async () => {
    const metrics = await api.modelMetrics(P, { from: iso(NOW - HOUR_MS), to: iso(NOW) });
    const sum = (pick: (stats: CallStats) => number | undefined) => metrics.models.reduce((total, m) => total + (pick(m.totals) ?? 0), 0);

    expect(metrics.totals.cacheReadTokens).toBeGreaterThan(0);
    expect(metrics.totals.cacheReadTokens).toBe(sum((stats) => stats.cacheReadTokens));
    expect(metrics.totals.cacheWriteTokens).toBe(sum((stats) => stats.cacheWriteTokens));
    expect(metrics.totals.cacheSavedUsd).toBeCloseTo(sum((stats) => stats.cacheSavedUsd), 5);
    expect(metrics.totals.cacheSavedUsd).toBeGreaterThan(0);
    // A model whose calls never use the cache shows zeros.
    expect(metrics.models.find((m) => m.model === "gemini-2.5-flash")?.totals.cacheReadTokens).toBe(0);
  });

  it("adds up: series, models and totals agree", async () => {
    const metrics = await api.modelMetrics(P, { from: iso(NOW - HOUR_MS), to: iso(NOW) });

    expect(metrics.interval).toBe("1m");
    expect(metrics.totals.calls).toBeGreaterThan(500);
    expect(metrics.series.reduce((sum, p) => sum + p.stats.calls, 0)).toBe(metrics.totals.calls);
    expect(metrics.models.reduce((sum, m) => sum + m.totals.calls, 0)).toBe(metrics.totals.calls);
    expect(metrics.models.reduce((sum, m) => sum + m.totals.costUsd, 0)).toBeCloseTo(metrics.totals.costUsd, 4);

    const costs = metrics.models.map((m) => m.totals.costUsd);
    expect(costs).toEqual([...costs].sort((a, b) => b - a));
    expect(new Set(metrics.models.map((m) => m.model))).toEqual(new Set(Object.keys(PRICES)));
    for (const model of metrics.models) {
      expect(model.provider).toBe(PRICES[model.model]!.provider);
      expect(model.series.every((p) => p.stats.calls > 0)).toBe(true);
      expect(model.totals.p50Ms!).toBeLessThanOrEqual(model.totals.p95Ms!);
    }

    for (const point of metrics.series) {
      expect(Date.parse(point.at) % MINUTE_MS).toBe(0);
      expect(point.stats.calls).toBeGreaterThan(0);
    }
  });

  it("gives the same totals from hourly summaries and from minutes", async () => {
    const window = { from: iso(Date.UTC(2026, 11, 2, 6)), to: iso(Date.UTC(2026, 11, 2, 12)) };
    const hourly = await api.modelMetrics(P, { ...window, interval: "1h" });
    const fine = await api.modelMetrics(P, { ...window, interval: "15m" });
    const again = await api.modelMetrics(P, { ...window, interval: "6h" });

    expect(hourly.series).toHaveLength(6);
    expect(again.series).toHaveLength(1);
    for (const other of [fine, again]) {
      expect(other.totals.calls).toBe(hourly.totals.calls);
      expect(other.totals.errors).toBe(hourly.totals.errors);
      expect(other.totals.inputTokens).toBe(hourly.totals.inputTokens);
      expect(other.totals.costUsd).toBeCloseTo(hourly.totals.costUsd, 4);
      expect(other.totals.avgMs).toBeCloseTo(hourly.totals.avgMs!, 1);
      expect(other.totals.p95Ms).toBe(hourly.totals.p95Ms);
    }
  });

  it("refuses more than 500 points or an unknown interval", async () => {
    const week = { from: iso(NOW - 7 * DAY_MS), to: iso(NOW) };

    expect((await failure(api.modelMetrics(P, { ...week, interval: "1m" }))).field("interval")).toBeDefined();
    expect((await failure(api.modelMetrics(P, { ...week, interval: "2h" as never }))).field("interval")).toBeDefined();
  });
});

describe("errors", () => {
  const day = { from: iso(NOW - DAY_MS), to: iso(NOW) };
  const release = releaseOn(Math.floor(NOW / DAY_MS));

  it("count every failure once, where it started", async () => {
    const [list, failed] = await Promise.all([api.errors(P, day), api.traceTotals(P, { ...day, status: "error" })]);

    expect(list.items.length).toBe(list.totals.groups);
    expect(list.items.reduce((sum, e) => sum + e.errors, 0)).toBe(list.totals.errors);
    expect(list.series.reduce((sum, p) => sum + p.errors, 0)).toBe(list.totals.errors);
    // Retried calls fail without failing their trace, so more traces have an error than failed.
    expect(list.totals.traces).toBeGreaterThanOrEqual(failed.errorTraces - 1);
    expect(list.totals.errors).toBeLessThan(list.totals.traces * 1.1);
    expect(list.items.every((e) => e.trend.length === 24 && e.trend.reduce((a, b) => a + b, 0) === e.errors)).toBe(true);
    // The steps around a failure fail with it, and are not errors of their own.
    expect(list.items.filter((e) => e.kind === "agent" || e.kind === "chain")).toEqual([]);
  });

  it("group what differs only in a record's number, and know the day's release from older errors", async () => {
    const list = await api.errors(P, { ...day, sort: "newest" });

    const broken = list.items[0]!;
    expect(broken).toMatchObject({ name: release.step, isNew: true });
    expect(broken.message).toMatch(new RegExp(`^KeyError: record \\d{5} has no field "${release.field}"$`));
    expect(broken.errors).toBeGreaterThan(5);
    expect(Date.parse(broken.firstSeenAt)).toBeGreaterThanOrEqual(release.startMinute * MINUTE_MS);
    expect(list.totals.newGroups).toBe(list.items.filter((e) => e.isNew).length);
    const refunds = list.items.find((e) => e.name === "issue_refund")!;
    expect(refunds.isNew).toBe(false);
    expect(Date.parse(refunds.firstSeenAt)).toBeLessThan(NOW - 20 * DAY_MS);
  });

  it("can be sorted and narrowed", async () => {
    const [frequent, recent, tools, model] = await Promise.all([
      api.errors(P, { ...day, limit: 3 }),
      api.errors(P, { ...day, sort: "recent" }),
      api.errors(P, { ...day, kind: "tool" }),
      api.errors(P, { ...day, model: "gpt-4.1" }),
    ]);

    const descending = (values: number[]) => expect(values).toEqual([...values].sort((a, b) => b - a));
    expect(frequent.items).toHaveLength(3);
    descending(frequent.items.map((e) => e.errors));
    descending(recent.items.map((e) => Date.parse(e.lastSeenAt)));
    expect(tools.items.every((e) => e.kind === "tool")).toBe(true);
    expect(model.items.length).toBeGreaterThan(0);
    expect(model.items.every((e) => e.models.join() === "gpt-4.1")).toBe(true);
  });

  it("open on the traces they happened in", async () => {
    const list = await api.errors(P, day);
    const first = list.items[0] as ErrorGroup;
    const detail = await api.error(P, first.id, day);

    expect(detail.error).toEqual(first);
    expect(detail.occurrences).toHaveLength(Math.min(50, first.errors));
    expect(detail.occurrences[0]).toMatchObject({ ...first.latest, message: first.message });
    const trace = await api.trace(P, first.latest.traceId);
    const named = trace.spans.filter((s) => typeof s.errorId === "string");
    expect(named.map((s) => [s.spanId, s.errorId])).toContainEqual([first.latest.spanId, first.id]);
    expect(trace.spans.filter((s) => s.status === "error").length).toBeGreaterThan(named.length);
  });

  it("are not called new when the window reaches as far back as the project", async () => {
    const list = await api.errors(P, { from: iso(NOW - 30 * DAY_MS), to: iso(NOW - 29 * DAY_MS) });
    expect(list.totals.newGroups).toBeNull();
    expect(list.items.every((e) => e.isNew === null)).toBe(true);
  });

  it("answer as the API does to what it cannot read", async () => {
    expect((await failure(api.errors("other", day))).status).toBe(404);
    expect((await failure(api.error(P, "0".repeat(32), day))).status).toBe(404);
    expect((await failure(api.errors(P, { ...day, sort: "loudest" as never }))).fields).toHaveProperty("sort");
    expect((await failure(api.errors(P, { ...day, kind: "robot" as never }))).fields).toHaveProperty("kind");
    expect((await failure(api.errors(P, { ...day, limit: 0 }))).fields).toHaveProperty("limit");
    expect((await failure(api.errors(P, { ...day, interval: "1m" }))).fields).toHaveProperty("interval");
  });
});

describe("privacy metrics", () => {
  const day = { from: iso(Date.UTC(2026, 11, 1)), to: iso(Date.UTC(2026, 11, 2)) };

  it("adds up: series, kinds and span names agree, and no value is in them", async () => {
    const metrics = await api.privacyMetrics(P, { ...day, interval: "1h" });

    expect(metrics.masked).toBeGreaterThan(1000);
    expect(metrics.series).toHaveLength(24);
    expect(metrics.series.reduce((sum, p) => sum + p.masked, 0)).toBe(metrics.masked);
    expect(metrics.kinds.reduce((sum, k) => sum + k.masked, 0)).toBe(metrics.masked);
    expect(metrics.spanNames.length).toBeLessThanOrEqual(10); // the ten most masked
    expect(metrics.spanNames.reduce((sum, n) => sum + n.masked, 0)).toBeLessThanOrEqual(metrics.masked);

    const kinds = new Set(metrics.kinds.map((k) => k.kind));
    expect(kinds).toContain("email");
    expect(kinds).toContain("redact_failed");
    for (const k of metrics.kinds) {
      expect(k.kind).toMatch(/^[a-z][a-z0-9_]{0,31}$/);
      expect(k.spans).toBeGreaterThan(0);
      expect(k.spans).toBeLessThanOrEqual(k.masked);
    }

    const counts = metrics.kinds.map((k) => k.masked);
    expect(counts).toEqual([...counts].sort((a, b) => b - a));
    for (const point of metrics.series) {
      expect(Date.parse(point.at) % HOUR_MS).toBe(0);
      expect(Object.values(point.kinds).reduce((sum, n) => sum + n, 0)).toBeLessThanOrEqual(point.masked);
    }

    expect(metrics.spanNames.map((n) => n.name)).toContain("answer_ticket");
    expect(JSON.stringify(metrics)).not.toMatch(/@|<\w+:[a-p]{10}>|ORD-/);
  });

  it("gives the same totals by the hour, by six hours and by the day", async () => {
    const hourly = await api.privacyMetrics(P, { ...day, interval: "1h" });
    const sixHours = await api.privacyMetrics(P, { ...day, interval: "6h" });
    const daily = await api.privacyMetrics(P, { ...day, interval: "1d" });

    expect(sixHours.series).toHaveLength(4);
    expect(daily.series).toHaveLength(1);
    for (const other of [sixHours, daily]) {
      expect(other.masked).toBe(hourly.masked);
      expect(other.kinds).toEqual(hourly.kinds);
      expect(other.spanNames).toEqual(hourly.spanNames);
    }
  });

  it("counts the last 7 days unless told otherwise, and nothing yet to come", async () => {
    const metrics = await api.privacyMetrics(P, {});

    expect(Date.parse(metrics.to)).toBe(NOW);
    expect(Date.parse(metrics.to) - Date.parse(metrics.from)).toBe(7 * DAY_MS);
    expect(metrics.interval).toBe("1h");
    expect(Date.parse(metrics.series.at(-1)!.at)).toBeLessThanOrEqual(NOW);
  });

  it("refuses minutes, more than 500 points and other projects", async () => {
    expect((await failure(api.privacyMetrics(P, { ...day, interval: "15m" }))).field("interval")).toBeDefined();
    const month = { from: iso(NOW - 30 * DAY_MS), to: iso(NOW), interval: "1h" as const };
    expect((await failure(api.privacyMetrics(P, month))).field("interval")).toBeDefined();
    expect((await failure(api.privacyMetrics("other", day))).status).toBe(404);
  });
});

describe("ratings", () => {
  const day = { from: iso(Date.UTC(2026, 11, 1)), to: iso(Date.UTC(2026, 11, 2)) };

  it("counts the ratings of the window's traces, and the series and the list agree", async () => {
    const hourly = await api.feedbackMetrics(P, day);
    const rated = await allPages({ ...day, feedback: "any", limit: 100 });

    expect(hourly).toMatchObject({ ...day, interval: "1h" });
    expect(hourly.up).toBe(rated.filter((t) => t.feedback!.rating === "up").length);
    expect(hourly.down).toBe(rated.filter((t) => t.feedback!.rating === "down").length);
    expect(hourly.comments).toBe(rated.filter((t) => t.feedback!.comment !== null).length);
    expect(hourly.up).toBeGreaterThan(hourly.down);
    expect(hourly.comments).toBeGreaterThan(0);
    for (const point of hourly.series) {
      const inHour = rated.filter((t) => Math.floor(Date.parse(t.startedAt) / HOUR_MS) * HOUR_MS === Date.parse(point.at));
      expect(point.up + point.down).toBe(inHour.length);
      expect(point.up + point.down).toBeGreaterThan(0);
    }

    const daily = await api.feedbackMetrics(P, { ...day, interval: "1d" });
    expect(daily.series).toEqual([{ at: day.from, up: hourly.up, down: hourly.down }]);
    // Read again, from the hours already counted.
    expect(await api.feedbackMetrics(P, day)).toEqual(hourly);
  });

  it("shows a rating once the customer has clicked, seconds to minutes after the answer", async () => {
    const [rated] = (await api.traces(P, { ...day, feedback: "any", limit: 1 })).items;
    const clicked = Date.parse(rated!.feedback!.ratedAt);
    expect(clicked).toBeGreaterThan(Date.parse(rated!.endedAt!));

    let now = clicked - 1;
    const early = createDemoApi({ now: () => now });
    const window = { from: rated!.startedAt, to: iso(Date.parse(rated!.startedAt) + 1) };
    expect((await early.trace(P, rated!.traceId)).trace.feedback).toBeNull();
    expect((await early.traces(P, { ...window, feedback: "any" })).items).toEqual([]);
    now = clicked;
    expect((await early.trace(P, rated!.traceId)).trace).toEqual(rated);
    expect((await early.traces(P, { ...window, feedback: "any" })).items).toEqual([rated]);
  });

  it("covers the last 7 days unless told otherwise, and refuses what the API refuses", async () => {
    const week = await api.feedbackMetrics(P, {});
    expect(Date.parse(week.to) - Date.parse(week.from)).toBe(7 * DAY_MS);
    expect(Date.parse(week.series.at(-1)!.at)).toBeLessThanOrEqual(NOW);

    expect((await failure(api.feedbackMetrics(P, { ...day, interval: "15m" }))).field("interval")).toBeDefined();
    const month = { from: iso(NOW - 30 * DAY_MS), to: iso(NOW), interval: "1h" as const };
    expect((await failure(api.feedbackMetrics(P, month))).field("interval")).toBeDefined();
    expect((await failure(api.feedbackMetrics("other", day))).status).toBe(404);
    expect((await failure(api.traces(P, { feedback: "maybe" as "any" }))).field("feedback")).toBeDefined();
  });
});

describe("prompt versions", () => {
  /** The week before NOW: version 9 of support_reply, then 10 from its rollout on Tuesday at 14:00. */
  const week = { from: iso(NOW - 7 * DAY_MS), to: iso(NOW) };
  const v10 = Date.UTC(2026, 11, 1, 14);

  it("lists the prompts the calls used, the most used first, each with its latest versions first", async () => {
    const list = await api.prompts(P, {});

    expect(list).toMatchObject(week);
    expect(list.prompts.map((p) => p.name).sort()).toEqual(["classify_ticket", "summarize_thread", "support_reply"]);
    const calls = list.prompts.map((p) => p.calls);
    expect(calls).toEqual([...calls].sort((a, b) => b - a));

    const byName = new Map(list.prompts.map((p) => [p.name, p]));
    const reply = byName.get("support_reply")!;
    expect(reply.versions.map((v) => v.version)).toEqual(["10", "9"]);
    expect(reply.versionCount).toBe(2);
    expect(byName.get("classify_ticket")!.versions.map((v) => v.version)).toEqual(["3"]);
    expect(byName.get("summarize_thread")!.versions.map((v) => v.version)).toEqual([null]);

    for (const prompt of list.prompts) {
      expect(prompt.versions.reduce((sum, v) => sum + v.calls, 0)).toBe(prompt.calls);
      expect(prompt.versions.reduce((sum, v) => sum + v.errors, 0)).toBe(prompt.errors);
      expect(prompt.versions.reduce((sum, v) => sum + v.costUsd, 0)).toBeCloseTo(prompt.costUsd, 4);
      for (const v of prompt.versions) {
        expect(v.pricedCalls).toBe(v.calls);
        expect(v.costPerCallUsd).toBeCloseTo(v.costUsd / v.calls, 6);
        expect(v.p50Ms!).toBeLessThanOrEqual(v.p95Ms!);
        expect(Date.parse(v.firstSeen)).toBeLessThanOrEqual(Date.parse(v.lastSeen));
        expect(Date.parse(v.firstSeen) % HOUR_MS).toBe(0);
      }
    }

    const [newer, older] = reply.versions as [(typeof reply.versions)[0], (typeof reply.versions)[0]];
    expect(newer.firstSeen).toBe(iso(v10));
    expect(newer.models).toContain("claude-sonnet-5-5");
    // The brief version: about the same cost per call, sooner, with fewer tokens out.
    expect(newer.costPerCallUsd! / older.costPerCallUsd!).toBeGreaterThan(0.85);
    expect(newer.costPerCallUsd! / older.costPerCallUsd!).toBeLessThan(1.15);
    expect(newer.p50Ms!).toBeLessThan(older.p50Ms!);
    expect(newer.outputTokens / newer.calls).toBeLessThan((0.75 * older.outputTokens) / older.calls);
  });

  it("compares one prompt's versions: a series each, and each evaluator's verdicts", async () => {
    const list = await api.prompts(P, {});
    const report = await api.promptVersions(P, { name: "support_reply" });

    expect(report).toMatchObject({ ...week, interval: "1h" });
    expect(report.prompt).toEqual(list.prompts.find((p) => p.name === "support_reply"));
    expect(report.series.map((s) => s.version)).toEqual(["10", "9"]);
    for (const [index, series] of report.series.entries()) {
      const version = report.prompt.versions[index]!;
      expect(series.points.reduce((sum, p) => sum + p.calls, 0)).toBe(version.calls);
      expect(series.points.map((p) => p.at)).toEqual([...series.points.map((p) => p.at)].sort());
      expect(series.points.every((p) => p.calls > 0 && Date.parse(p.at) % HOUR_MS === 0)).toBe(true);
    }

    expect(report.series[0]!.points[0]!.at).toBe(iso(v10));

    const names = report.evals.map((e) => e.name);
    expect(names).toEqual([...names].sort());
    expect(names).toEqual(expect.arrayContaining(["No refund promises", "Replies under 180 characters"]));
    const short = report.evals.find((e) => e.name === "Replies under 180 characters")!;
    expect(short.kind).toBe("rule");
    expect(short.versions.map((v) => v.version)).toEqual(["10", "9"]);
    const [brief, full] = short.versions as [(typeof short.versions)[0], (typeof short.versions)[0]];
    // Every brief reply is short; the long API answer of the full version fails.
    expect(brief.passed).toBe(brief.checked);
    expect(full.passed).toBeLessThan(full.checked);
    for (const evaluation of report.evals) {
      for (const v of evaluation.versions) {
        expect(v.passed).toBeLessThanOrEqual(v.checked);
        expect(v.checked).toBeGreaterThan(0);
      }
    }

    // The brief version comes sooner and people like it less.
    expect(report.ratings.map((r) => r.version)).toEqual(["10", "9"]);
    const share = ({ up, down }: { up: number; down: number }) => up / (up + down);
    expect(share(report.ratings[0]!)).toBeLessThan(share(report.ratings[1]!));
    const used = await allPages({ from: iso(v10), to: week.to, prompt: "support_reply", promptVersion: "10", feedback: "any", limit: 100 });
    expect(report.ratings[0]!.up + report.ratings[0]!.down).toBe(used.length);

    const daily = await api.promptVersions(P, { name: "support_reply", interval: "1d" });
    expect(daily.ratings).toEqual(report.ratings);
    expect(daily.prompt).toEqual(report.prompt);
    expect(daily.series[1]!.points.reduce((sum, p) => sum + p.costUsd, 0)).toBeCloseTo(report.prompt.versions[1]!.costUsd, 4);
  });

  it("finds the traces that made calls with a prompt version, as the traces filter does", async () => {
    const window = { from: iso(v10 + 3 * HOUR_MS), to: iso(v10 + 3 * HOUR_MS + 5 * MINUTE_MS) };
    const all = await allPages(window);
    const listed = await allPages({ ...window, prompt: "support_reply", promptVersion: "10" });
    const ids = new Set(listed.map((t) => t.traceId));

    expect(listed.length).toBeGreaterThan(0);
    expect(listed.length).toBeLessThan(all.length);
    for (const trace of all) {
      const { spans } = await api.trace(P, trace.traceId, trace.startedAt);
      const made = spans.some((span) => span.prompt?.name === "support_reply" && span.prompt.version === "10");
      expect(made).toBe(ids.has(trace.traceId));
      expect(spans.filter((span) => span.kind !== "llm").every((span) => span.prompt === null)).toBe(true);
    }

    expect(await allPages({ ...window, prompt: "support_reply", promptVersion: "10", model: "gpt-5-mini" })).toEqual([]);
  });

  it("answers an unknown prompt with nothing, and refuses what the API refuses", async () => {
    const report = await api.promptVersions(P, { name: "no_such_prompt" });
    expect(report.prompt).toMatchObject({ name: "no_such_prompt", calls: 0, versionCount: 0, versions: [] });
    expect(report.series).toEqual([]);
    expect(report.evals).toEqual([]);
    expect(report.ratings).toEqual([]);

    expect((await failure(api.promptVersions(P, { name: "" }))).field("name")).toBeDefined();
    expect((await failure(api.promptVersions(P, { name: "support_reply", interval: "5m" as "1h" }))).field("interval")).toBeDefined();
    expect((await failure(api.traces(P, { promptVersion: "10" }))).field("promptVersion")).toBeDefined();
    expect((await failure(api.prompts("other", {}))).status).toBe(404);
  });
});

describe("the demo's model swap simulator", () => {
  const day = Date.UTC(2026, 11, 1);
  const window = { from: iso(day - 6 * HOUR_MS), to: iso(day + DAY_MS + 3 * HOUR_MS) };
  const nano = { targetProvider: "openai", targetModel: "gpt-5-nano" };

  it("prices the recorded tokens of every model call at the target's price", async () => {
    const swap = await api.modelSwap(P, { ...window, ...nano });
    const metrics = await api.modelMetrics(P, { ...window, interval: "1h" });

    expect(swap.target).toEqual({
      provider: "openai",
      model: "gpt-5-nano",
      inputPerMTok: 0.05,
      outputPerMTok: 0.4,
      cacheReadPerMTok: 0.005,
      cacheWritePerMTok: null,
      cacheWriteLongPerMTok: null,
    });
    expect(swap.source).toBeNull();
    expect(swap.totals.calls).toBe(metrics.totals.calls);
    expect(swap.totals.inputTokens).toBe(metrics.totals.inputTokens);
    expect(swap.totals.recordedCostUsd).toBeCloseTo(metrics.totals.costUsd, 4);
    // Cached input at the target's cache price, as if it hit the cache as often; nano has no write price.
    const { cacheReadTokens: read = 0, cacheWriteTokens: written = 0 } = swap.totals;
    expect(read).toBe(metrics.totals.cacheReadTokens);
    expect(written).toBe(metrics.totals.cacheWriteTokens);
    expect(read).toBeGreaterThan(0);
    expect(swap.totals.simulatedCostUsd).toBeCloseTo(
      ((swap.totals.inputTokens - read) * 0.05 + read * 0.005 + swap.totals.outputTokens * 0.4) / 1_000_000,
      6,
    );
    expect(swap.totals.simulatedCostUsd).toBeLessThan(swap.totals.recordedCostUsd / 5);
    expect(swap.unpricedCalls).toBe(0);

    // Every model, costliest first, as on the Models page.
    expect(swap.models.map((m) => m.model)).toEqual(metrics.models.map((m) => m.model));
    for (const model of swap.models) {
      expect(model.calls).toBe(metrics.models.find((m) => m.model === model.model)!.totals.calls);
    }
  });

  it("adds up per day, per feature and per user", async () => {
    const swap = await api.modelSwap(P, { ...window, ...nano });
    const sum = (rows: readonly { calls: number }[]) => rows.reduce((total, row) => total + row.calls, 0);

    expect(swap.days.map((d) => d.day)).toEqual(["2026-11-30", "2026-12-01", "2026-12-02"]);
    expect(sum(swap.days)).toBe(swap.totals.calls);
    // Six flows, all listed.
    expect(swap.features).toHaveLength(6);
    expect(sum(swap.features)).toBe(swap.totals.calls);
    expect(swap.features.reduce((total, f) => total + f.recordedCostUsd, 0)).toBeCloseTo(swap.totals.recordedCostUsd, 4);
    // The ten costliest of 420 users.
    expect(swap.users).toHaveLength(10);
    const costs = swap.users.map((u) => u.recordedCostUsd);
    expect(costs).toEqual([...costs].sort((a, b) => b - a));
    expect(swap.users.every((u) => u.simulatedCostUsd < u.recordedCostUsd)).toBe(true);
  });

  it("counts whole days from their summaries like it counts the edges", async () => {
    const whole = await createDemoApi({ now: () => NOW }).modelSwap(P, { ...window, ...nano });
    const fresh = createDemoApi({ now: () => NOW });
    const cuts = [day - 6 * HOUR_MS, day + 12 * HOUR_MS, day + DAY_MS + 3 * HOUR_MS];
    const parts = [
      await fresh.modelSwap(P, { from: iso(cuts[0]!), to: iso(cuts[1]!), ...nano }),
      await fresh.modelSwap(P, { from: iso(cuts[1]!), to: iso(cuts[2]!), ...nano }),
    ];

    expect(parts[0]!.totals.calls + parts[1]!.totals.calls).toBe(whole.totals.calls);
    expect(parts[0]!.totals.outputTokens + parts[1]!.totals.outputTokens).toBe(whole.totals.outputTokens);
  });

  it("swaps one model's calls, and estimates latency from the target's own calls", async () => {
    const all = await api.modelSwap(P, { ...window, targetProvider: "OpenAI", targetModel: "GPT-4.1-2025-04-14" });
    const one = await api.modelSwap(P, {
      ...window,
      targetProvider: "openai",
      targetModel: "gpt-4.1",
      sourceProvider: "Anthropic",
      sourceModel: "claude-sonnet-5-5",
    });
    const unused = await api.modelSwap(P, { ...window, targetProvider: "openai", targetModel: "gpt-4o" });
    const gpt41 = all.models.find((m) => m.model === "gpt-4.1")!;
    const sonnet = all.models.find((m) => m.model === "claude-sonnet-5-5")!;

    expect(all.target.model).toBe("gpt-4.1");
    expect(all.latency.recorded.calls).toBe(all.totals.calls);
    expect(all.latency.target.calls).toBe(gpt41.calls);
    expect(all.latency.target.p50Ms!).toBeLessThanOrEqual(all.latency.target.p95Ms!);

    expect(one.source).toEqual({ provider: "anthropic", model: "claude-sonnet-5-5" });
    expect(one.models.map((m) => m.model)).toEqual(["claude-sonnet-5-5"]);
    expect(one.totals.calls).toBe(sonnet.calls);
    expect(one.latency.recorded.calls).toBe(sonnet.calls);
    expect(one.latency.target.calls).toBe(gpt41.calls);

    expect(unused.latency.target).toEqual({ calls: 0, p50Ms: null, p95Ms: null });
  });

  it("covers the last 30 days unless told otherwise", { timeout: 30_000 }, async () => {
    const swap = await api.modelSwap(P, nano);

    expect(Date.parse(swap.to)).toBe(NOW);
    expect(Date.parse(swap.to) - Date.parse(swap.from)).toBe(30 * DAY_MS);
    expect(swap.days).toHaveLength(31);
  });

  it("refuses what the API refuses", async () => {
    expect((await failure(api.modelSwap("other", nano))).status).toBe(404);
    expect((await failure(api.modelSwap(P, { targetProvider: "openai", targetModel: "" }))).field("targetModel")).toBeDefined();
    expect((await failure(api.modelSwap(P, { targetProvider: "", targetModel: "gpt-5" }))).field("targetProvider")).toBeDefined();
    expect((await failure(api.modelSwap(P, { targetProvider: "openai", targetModel: "gpt-9" }))).field("targetModel")).toMatch(
      /no price/,
    );
    expect((await failure(api.modelSwap(P, { ...nano, sourceProvider: "openai" }))).field("sourceModel")).toBeDefined();
    expect(
      (await failure(api.modelSwap(P, { ...nano, from: iso(NOW - 32 * DAY_MS), to: iso(NOW) }))).field("from"),
    ).toMatch(/31 days/);
  });
});

describe("the demo's budget", () => {
  it("reads a busy weekday afternoon as heading over the daily limit", async () => {
    const { budget, status } = await api.budget(P);

    expect(budget).toMatchObject({ monthlyUsd: 4500, dailyUsd: 140, policy: "downgrade" });
    expect(budget!.downgrades.map((pair) => [pair.from, pair.to])).toEqual(Object.entries(DOWNGRADES));
    for (const pair of budget!.downgrades) {
      expect(PRICES[pair.from]?.provider).toBe(pair.provider);
      expect(PRICES[pair.to]?.provider).toBe(pair.provider);
    }

    expect(status.evaluatedAt).toBe(iso(NOW));
    expect(status.month).toMatchObject({ start: "2026-12-01T00:00:00.000Z", end: "2027-01-01T00:00:00.000Z", limitUsd: 4500 });
    expect(status.day).toMatchObject({ start: "2026-12-02T00:00:00.000Z", limitUsd: 140 });
    // Wednesday at 15:30: under the daily limit so far, but heading over it; the month ends under its own.
    expect(status.day.spentUsd).toBeLessThan(140);
    expect(status.day.midUsd).toBeGreaterThan(140);
    expect(status.month.midUsd).toBeLessThan(4500);
    expect(status).toMatchObject({ state: "nearing", period: "day" });
    expect(status.month.lowUsd).toBeLessThanOrEqual(status.month.midUsd);
    expect(status.month.highUsd).toBeGreaterThan(status.month.midUsd);

    for (const period of [status.day, status.month]) {
      expect(period.actual.at(-1)).toEqual({ at: iso(NOW), spentUsd: period.spentUsd });
      expect(period.cone[0]).toEqual({ at: iso(NOW), lowUsd: period.spentUsd, midUsd: period.spentUsd, highUsd: period.spentUsd });
      expect(period.cone.at(-1)!.at).toBe(period.end);
    }
  });

  it("reads the evening as a used-up daily budget, with the guard's actions on the trace", async () => {
    const at = Date.UTC(2026, 11, 2, 23, 0);
    const evening = createDemoApi({ now: () => at });
    const { status } = await evening.budget(P);

    expect(status).toMatchObject({ state: "exceeded", period: "day" });
    expect(status.day.spentUsd).toBeGreaterThanOrEqual(140);

    const page = await evening.traces(P, { from: iso(at - 10 * MINUTE_MS), limit: 30 });
    const details = await Promise.all(page.items.map((item) => evening.trace(P, item.traceId)));
    const calls = details.flatMap((detail) => detail.spans.filter((span) => span.kind === "llm"));
    expect(calls.length).toBeGreaterThan(0);
    expect(calls.every((span) => span.guard !== null && span.guard.period === "day" && span.guard.reason === "exceeded")).toBe(true);
    const downgraded = calls.find((span) => span.guard!.action === "downgrade")!;
    expect(downgraded.model).toBe(DOWNGRADES[downgraded.guard!.requestedModel!]);

    const trace = details.find((detail) => detail.spans.includes(downgraded))!;
    const content = await evening.spanContent(P, trace.trace.traceId, downgraded.spanId, trace.trace.startedAt);
    expect(content.attributes).toMatchObject({ "pulse.guard.action": "downgrade", "pulse.guard.requested_model": downgraded.guard!.requestedModel });
  });

  it("counts the same spend as the model metrics", async () => {
    const today = Date.UTC(2026, 11, 2);
    const { status } = await api.budget(P);
    const metrics = await api.modelMetrics(P, { from: iso(today), to: iso(NOW), interval: "1h" });

    expect(status.day.spentUsd).toBeGreaterThan(0);
    expect(status.day.spentUsd).toBeCloseTo(metrics.totals.costUsd, 4);
    expect(status.month.spentUsd).toBeGreaterThan(status.day.spentUsd);
  });
});

describe("the demo's alerts", () => {
  it("fires around the simulator's incidents and nowhere else", { timeout: 30_000 }, async () => {
    const answer = await api.alerts(P);

    expect(answer.maxRules).toBe(20);
    expect(answer.rules.map((rule) => rule.name)).toEqual(DEMO_RULES.map((rule) => rule.name));
    expect(answer.events.length).toBeGreaterThan(20);
    expect(answer.events.every((event) => Date.parse(event.firedAt) >= NOW - 30 * DAY_MS)).toBe(true);
    // Newest first, each resolved after it fired, by a rule that is on.
    expect(answer.events.map((event) => event.firedAt)).toEqual(answer.events.map((event) => event.firedAt).sort().reverse());
    for (const event of answer.events) {
      expect(event.resolvedAt === null || event.resolvedAt > event.firedAt).toBe(true);
      expect(DEMO_RULES.find((rule) => rule.id === event.ruleId)?.enabled).toBe(true);
      const fired = Date.parse(event.firedAt) / MINUTE_MS;
      const day = Math.floor(fired / 1440);
      const near = [day - 1, day].flatMap(incidentsOn).some((incident) => fired >= incident.startMinute && fired <= incident.endMinute + 20);
      expect(near, `${event.ruleId} fired at ${event.firedAt}`).toBe(true);
    }

    // Both rules that watch the incidents fire on them; no traffic never stops, and the spend rule is off.
    const fired = new Set(answer.events.map((event) => event.ruleId));
    expect([...fired].sort()).toEqual(["demo-alert-errors", "demo-alert-latency"]);
    expect(answer.rules.find((rule) => rule.id === "demo-alert-spend")).toMatchObject({ enabled: false, lastValue: null, evaluatedAt: null });
  });

  it("reads the current windows like the model metrics", async () => {
    const answer = await api.alerts(P);
    const nowMinute = Math.floor(NOW / MINUTE_MS);
    const metrics = await api.modelMetrics(P, { from: iso((nowMinute - 9) * MINUTE_MS), to: iso(NOW), interval: "1m" });

    const traffic = answer.rules.find((rule) => rule.id === "demo-alert-traffic")!;
    expect(traffic).toMatchObject({ state: "ok", lastValue: metrics.totals.calls, evaluatedAt: iso(Math.floor(NOW / 30_000) * 30_000) });
    const errors = answer.rules.find((rule) => rule.id === "demo-alert-errors")!;
    expect(errors.lastValue).toBe(Math.round((10_000 * metrics.totals.errors) / metrics.totals.calls) / 100);
  });

  it("keeps a rule firing, with its firing sent, while an incident runs", { timeout: 30_000 }, async () => {
    // The error incident of 5 December 2026: a third of one provider's calls fail.
    const day = Math.floor(Date.UTC(2026, 11, 5) / DAY_MS);
    const incident = incidentsOn(day).find((i) => i.effect === "errors")!;
    const during = (incident.startMinute + 15) * MINUTE_MS + 12_345;
    const answer = await createDemoApi({ now: () => during }).alerts(P);

    const rule = answer.rules.find((r) => r.id === "demo-alert-errors")!;
    expect(rule.state).toBe("firing");
    expect(rule.lastValue).toBeGreaterThan(8);
    const open = answer.events.find((event) => event.resolvedAt === null)!;
    expect(open).toMatchObject({ ruleId: rule.id, firedAt: rule.stateSince, resolvedValue: null });
    expect(answer.events.filter((event) => event.resolvedAt === null)).toHaveLength(1);
    const sent = answer.deliveries.filter((delivery) => delivery.eventId === open.id);
    expect(sent.map((delivery) => delivery.kind)).toEqual(["firing"]);
  });

  it("sends each firing and resolution once, newest first, and is the same on every read", { timeout: 30_000 }, async () => {
    const answer = await api.alerts(P);
    const again = await createDemoApi({ now: () => NOW }).alerts(P);

    expect(again).toEqual(answer);
    expect(answer.deliveries.length).toBeLessThanOrEqual(100);
    expect(new Set(answer.deliveries.map((d) => d.id)).size).toBe(answer.deliveries.length);
    expect(answer.deliveries.map((d) => d.createdAt)).toEqual(answer.deliveries.map((d) => d.createdAt).sort().reverse());
    for (const delivery of answer.deliveries) {
      const event = answer.events.find((e) => e.id === delivery.eventId);
      if (event !== undefined) {
        expect(delivery.createdAt).toBe(delivery.kind === "firing" ? event.firedAt : event.resolvedAt);
      }

      expect(delivery.status === "failed" ? delivery.lastError : delivery.status).toBe(delivery.status === "failed" ? "http_status" : "delivered");
    }

    expect(answer.deliveries.some((d) => d.attempts > 1)).toBe(true);
  });

  it("is read-only", async () => {
    const input = {
      name: "x",
      metric: "calls" as const,
      comparison: "below" as const,
      threshold: 1,
      windowMinutes: 10,
      webhookUrl: "https://hooks.example.com/x",
      enabled: true,
    };
    for (const attempt of [
      api.createAlert(P, input),
      api.updateAlert(P, "demo-alert-errors", input),
      api.removeAlert(P, "demo-alert-errors"),
      api.rotateAlertSecret(P, "demo-alert-errors"),
      api.testAlert(P, "demo-alert-errors"),
    ]) {
      expect((await failure(attempt)).code).toBe("demo_read_only");
    }

    expect((await failure(api.alerts("another"))).status).toBe(404);
  });
});

describe("Replay in the demo", () => {
  const quick = createDemoApi({ now: () => NOW, wait: async () => {} });

  async function llmSpan(name: string) {
    for (const item of (await quick.traces(P, { limit: 100 })).items) {
      const detail = await quick.trace(P, item.traceId);
      const span = detail.spans.find((candidate) => candidate.name === name && candidate.status === "ok");
      if (span !== undefined) {
        return { traceId: item.traceId, at: item.startedAt, span };
      }
    }

    throw new Error(`No ${name} call in the last 100 traces.`);
  }

  it("has a key for each provider it can call, and changes none", async () => {
    const keys = await quick.providerKeys(P);

    expect(keys.providers).toEqual(["openai", "anthropic"]);
    expect(keys.keys.map((key) => key.provider)).toEqual(["openai", "anthropic"]);
    expect(keys.keys.every((key) => key.hint.length === 4)).toBe(true);
    expect((await failure(quick.setProviderKey(P, "openai", "test-" + "k".repeat(24)))).code).toBe("demo_read_only");
    expect((await failure(quick.removeProviderKey(P, "openai"))).code).toBe("demo_read_only");
  });

  it("previews the recorded prompt of a model call", async () => {
    const { traceId, at, span } = await llmSpan("reply");
    const preview = await quick.replayPreview(P, traceId, span.spanId, at);

    expect(preview).toMatchObject({ provider: "openai", model: "gpt-4.1", maxTokens: 1024, problem: null });
    expect(preview.prompt!.system).not.toBeNull();
    expect(preview.prompt!.messages.map((turn) => turn.role)).toEqual(["user"]);
  });

  it("explains why a call without a text answer, or a step that is not a call, cannot be replayed", async () => {
    const plan = await llmSpan("plan");
    expect((await quick.replayPreview(P, plan.traceId, plan.span.spanId, plan.at)).problem).toMatch(/recorded a text answer/);
    const tool = await llmSpan("check_order");
    const preview = await quick.replayPreview(P, tool.traceId, tool.span.spanId, tool.at);
    expect(preview.prompt).toBeNull();
    expect(preview.problem).toMatch(/not in a shape Replay knows/);
    expect((await failure(quick.replay(P, plan.traceId, plan.span.spanId, { provider: "openai", model: "gpt-4.1-mini" }, plan.at))).code).toBe(
      "replay_unsupported",
    );
  });

  it("simulates a cheaper model's answer, priced and timed for that model", async () => {
    const { traceId, at, span } = await llmSpan("reply");
    const result = await quick.replay(P, traceId, span.spanId, { provider: "openai", model: "gpt-5-nano", maxTokens: 4096 }, at);

    expect(result.original).toMatchObject({ provider: "openai", model: "gpt-4.1", inputTokens: span.inputTokens, costUsd: span.costUsd });
    expect(result.replay).toMatchObject({ provider: "openai", model: "gpt-5-nano", inputTokens: span.inputTokens, finishReason: "stop" });
    expect(result.replay.output!.length).toBeLessThanOrEqual(result.original.output!.length);
    expect(result.replay.costUsd!).toBeLessThan(result.original.costUsd!);
    expect(result).toMatchObject({ edited: false, maxTokens: 4096 });
    // The same replay gives the same answer.
    expect(await quick.replay(P, traceId, span.spanId, { provider: "openai", model: "gpt-5-nano", maxTokens: 4096 }, at)).toEqual(result);
  });

  it("stops at the token limit and sends an edited prompt", async () => {
    const { traceId, at, span } = await llmSpan("reply");
    const result = await quick.replay(
      P,
      traceId,
      span.spanId,
      { provider: "anthropic", model: "claude-haiku-5-5", maxTokens: 8, system: null, messages: [{ role: "user", text: "Where is my parcel?" }] },
      at,
    );

    expect(result.replay).toMatchObject({ provider: "anthropic", outputTokens: 8, finishReason: "max_tokens" });
    expect(result.replay.inputTokens).toBe(5);
    expect(result.edited).toBe(true);
    expect(result.prompt).toEqual({ system: null, messages: [{ role: "user", text: "Where is my parcel?" }] });
  });

  it("checks what it is sent the way the API does", async () => {
    const { traceId, at, span } = await llmSpan("reply");
    const run = (input: Parameters<typeof quick.replay>[3]) => failure(quick.replay(P, traceId, span.spanId, input, at));

    expect((await run({ provider: "google", model: "gemini-2.5-flash" })).field("provider")).toMatch(/openai or anthropic/);
    expect((await run({ provider: "openai", model: "" })).field("model")).toMatch(/model id/);
    expect((await run({ provider: "openai", model: "gpt-5-nano", maxTokens: 9000 })).field("maxTokens")).toMatch(/8,192/);
    expect((await run({ provider: "openai", model: "gpt-5-nano", messages: [{ role: "assistant", text: "Hi" }] })).field("messages")).toMatch(
      /end with a user turn/,
    );
    expect((await failure(quick.replay(P, traceId, "0000000000000001", { provider: "openai", model: "gpt-5-nano" }, at))).code).toBe("not_found");
  });
});

describe("Failed batches in the demo", () => {
  it("lists two recent ones without content, kept for a week, and changes none", async () => {
    const page = await api.deadLetters(P);

    expect(page.items.map((letter) => letter.spanNames[0])).toEqual(["answer_ticket", "translate_reply"]);
    expect([page.total, page.notKept, page.next, page.limit]).toEqual([2, 0, null, 1000]);
    for (const letter of page.items) {
      expect(Date.parse(letter.failedAt)).toBeLessThan(NOW);
      expect(Date.parse(letter.failedAt)).toBeGreaterThan(NOW - 2 * DAY_MS);
      expect(Date.parse(letter.expiresAt) - Date.parse(letter.receivedAt!)).toBe(7 * DAY_MS);
      expect(letter).not.toHaveProperty("body");
    }

    expect((await api.deadLetters(P, page.items[1]!.id)).items).toEqual([]);
    expect((await failure(api.retryDeadLetters(P))).code).toBe("demo_read_only");
    expect((await failure(api.retryDeadLetters(P, page.items[0]!.id))).code).toBe("demo_read_only");
    expect((await failure(api.deleteDeadLetters(P))).code).toBe("demo_read_only");
    expect((await failure(api.deadLetters("another"))).status).toBe(404);
  });
});
