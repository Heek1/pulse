import { afterEach, describe, expect, it, vi } from "vitest";
import type { Span, Trace } from "@/lib/api/types";
import { asMessages, contentToText, isEmptyContent } from "@/lib/content";
import {
  filtersFromParams,
  filtersKey,
  filtersToParams,
  hasNarrowingFilters,
  mergeTraces,
  traceHref,
  traceIdHref,
  traceQuery,
  tracesHref,
  windowFor,
} from "@/lib/traceFilters";
import { parentIds, timeTicks, timeline, waterfallRows } from "@/lib/waterfall";

function trace(traceId: string, startedAt: string, extra: Partial<Trace> = {}): Trace {
  return {
    traceId,
    name: "answer_ticket",
    startedAt,
    endedAt: null,
    durationMs: null,
    status: "ok",
    userRef: null,
    sessionRef: null,
    tags: [],
    spanCount: 1,
    errorCount: 0,
    inputTokens: 0,
    outputTokens: 0,
    costUsd: 0,
    models: [],
    feedback: null,
    ...extra,
  };
}

function span(spanId: string, depth: number, startMs: number, durationMs: number): Span {
  const base = Date.parse("2026-12-04T10:00:00Z");
  return {
    spanId,
    parentSpanId: null,
    depth,
    kind: "chain",
    name: spanId,
    startedAt: new Date(base + startMs).toISOString(),
    endedAt: new Date(base + startMs + durationMs).toISOString(),
    durationMs,
    status: "ok",
    errorMessage: null,
    provider: null,
    model: null,
    inputTokens: null,
    outputTokens: null,
    costUsd: null,
    guard: null,
  };
}

describe("trace filters", () => {
  it("reads known filters and ignores the rest", () => {
    const filters = filtersFromParams(
      new URLSearchParams("range=7d&status=error&model=gpt-4o&name=%20ticket%20&tag=a&tag=b&tag=a&tag=&user=u1&x=1"),
    );
    expect(filters).toEqual({
      range: "7d",
      status: "error",
      model: "gpt-4o",
      name: "ticket",
      user: "u1",
      session: undefined,
      tags: ["a", "b"],
    });
  });

  it("falls back to 24 hours and no status for unknown values", () => {
    const filters = filtersFromParams(new URLSearchParams("range=1y&status=pending"));
    expect(filters.range).toBe("24h");
    expect(filters.status).toBeUndefined();
    expect(hasNarrowingFilters(filters)).toBe(false);
  });

  it("caps tags at ten and long values at 200 characters", () => {
    const params = new URLSearchParams();
    for (let i = 0; i < 12; i++) params.append("tag", `t${i}`);
    params.set("name", "x".repeat(500));
    const filters = filtersFromParams(params);
    expect(filters.tags).toHaveLength(10);
    expect(filters.name).toHaveLength(200);
  });

  it("round-trips through the query string without defaults", () => {
    const filters = filtersFromParams(new URLSearchParams("status=ok&tag=web&tag=email"));
    expect(filtersToParams(filters).toString()).toBe("status=ok&tag=web&tag=email");
    expect(filtersKey({ range: "24h", tags: [] })).toBe("");
    expect(filtersFromParams(filtersToParams(filters))).toEqual(filters);
  });

  it("freezes a window and builds the API query", () => {
    const now = Date.parse("2026-12-04T12:00:00Z");
    const window = windowFor("1h", now);
    expect(window).toEqual({ from: "2026-12-04T11:00:00.000Z", to: "2026-12-04T12:00:00.000Z" });
    expect(traceQuery({ range: "1h", tags: [], model: "m" }, window, "c1")).toEqual({
      from: window.from,
      to: window.to,
      status: undefined,
      model: "m",
      name: undefined,
      user: undefined,
      session: undefined,
      prompt: undefined,
      promptVersion: undefined,
      feedback: undefined,
      tags: undefined,
      limit: 50,
      cursor: "c1",
    });
  });

  it("reads a prompt and its version, and drops a version without its prompt", () => {
    const filters = filtersFromParams(new URLSearchParams("prompt=support_reply&promptVersion=12"));
    expect(filters).toMatchObject({ prompt: "support_reply", promptVersion: "12" });
    expect(hasNarrowingFilters(filters)).toBe(true);
    expect(filtersToParams(filters).toString()).toBe("prompt=support_reply&promptVersion=12");
    expect(traceQuery(filters, windowFor("24h", 0))).toMatchObject({ prompt: "support_reply", promptVersion: "12" });

    const alone = filtersFromParams(new URLSearchParams("promptVersion=12"));
    expect(alone.promptVersion).toBeUndefined();
    expect(hasNarrowingFilters(alone)).toBe(false);
    expect(traceQuery({ range: "24h", tags: [], promptVersion: "12" }, windowFor("24h", 0)).promptVersion).toBeUndefined();
    expect(filtersToParams({ range: "24h", tags: [], promptVersion: "12" }).toString()).toBe("");
    expect(filtersFromParams(new URLSearchParams(`prompt=${"p".repeat(300)}`)).prompt).toHaveLength(128);
    expect(tracesHref("p1", { prompt: "support reply", promptVersion: "3" })).toBe(
      "/projects/p1/traces?prompt=support+reply&promptVersion=3",
    );
  });

  it("reads which rated traces to list, and ignores values the API does not take", () => {
    const filters = filtersFromParams(new URLSearchParams("feedback=down"));
    expect(filters.feedback).toBe("down");
    expect(hasNarrowingFilters(filters)).toBe(true);
    expect(filtersToParams(filters).toString()).toBe("feedback=down");
    expect(traceQuery(filters, windowFor("24h", 0)).feedback).toBe("down");
    expect(filtersFromParams(new URLSearchParams("feedback=maybe")).feedback).toBeUndefined();
  });

  it("encodes links to a trace and to a filtered list", () => {
    expect(traceHref("p 1", { traceId: "abc", startedAt: "2026-12-04T10:00:00+02:00" })).toBe(
      "/projects/p%201/traces/abc?at=2026-12-04T10%3A00%3A00%2B02%3A00",
    );
    expect(tracesHref("p1", { tags: ["a&b"] })).toBe("/projects/p1/traces?tag=a%26b");
    expect(tracesHref("p1")).toBe("/projects/p1/traces");
    expect(traceIdHref("p1", "abc")).toBe("/projects/p1/traces/abc");
  });
});

describe("links in the static demo", () => {
  afterEach(() => {
    vi.unstubAllEnvs();
    vi.resetModules();
  });

  it("open traces by query, since the demo cannot build a page per trace id", async () => {
    vi.stubEnv("NEXT_PUBLIC_DEMO", "1");
    vi.resetModules();
    const links = await import("@/lib/traceFilters");

    expect(links.traceHref("demo", { traceId: "abc", startedAt: "2026-12-04T10:00:00Z" })).toBe(
      "/projects/demo/traces/view?id=abc&at=2026-12-04T10%3A00%3A00Z",
    );
    expect(links.traceIdHref("demo", "abc")).toBe("/projects/demo/traces/view?id=abc");
  });

  it("add the base path to links Next.js does not route itself", async () => {
    vi.stubEnv("NEXT_PUBLIC_BASE_PATH", "/pulse");
    vi.resetModules();
    const { withBasePath } = await import("@/lib/demo/mode");

    expect(withBasePath("/projects/demo/traces")).toBe("/pulse/projects/demo/traces");
    expect(withBasePath("https://github.com/Heek1/pulse")).toBe("https://github.com/Heek1/pulse");
  });
});

describe("merging a fresh page", () => {
  it("adds new traces, replaces known ones and keeps newest first", () => {
    const shown = [trace("b", "2026-12-04T10:00:02Z"), trace("a", "2026-12-04T10:00:01Z")];
    const fresh = [trace("c", "2026-12-04T10:00:03Z"), trace("b", "2026-12-04T10:00:02Z", { spanCount: 4 })];
    const { items, added } = mergeTraces(shown, fresh);
    expect(items.map((t) => t.traceId)).toEqual(["c", "b", "a"]);
    expect(items[1]?.spanCount).toBe(4);
    expect(added).toEqual(["c"]);
  });

  it("orders traces that started together by id, descending, like the API", () => {
    const at = "2026-12-04T10:00:00Z";
    const { items } = mergeTraces([trace("a", at)], [trace("c", at), trace("b", at)]);
    expect(items.map((t) => t.traceId)).toEqual(["c", "b", "a"]);
  });
});

describe("waterfall", () => {
  //  root 0–1000
  //    a 0–400
  //      a1 100–200
  //    b 500–1000
  const spans = [span("root", 0, 0, 1000), span("a", 1, 0, 400), span("a1", 2, 100, 100), span("b", 1, 500, 500)];
  const line = timeline({ startedAt: spans[0]!.startedAt, endedAt: spans[0]!.endedAt }, spans);

  it("spans the earliest start to the latest end", () => {
    expect(line.totalMs).toBe(1000);
    const late = [...spans, span("late", 1, 900, 600)];
    expect(timeline({ startedAt: spans[0]!.startedAt, endedAt: null }, late).totalMs).toBe(1500);
  });

  it("positions bars as percentages and marks parents", () => {
    const rows = waterfallRows(spans, new Set(), line);
    expect(rows.map((r) => [r.span.spanId, r.offset, r.width, r.hasChildren])).toEqual([
      ["root", 0, 100, true],
      ["a", 0, 40, true],
      ["a1", 10, 10, false],
      ["b", 50, 50, false],
    ]);
  });

  it("hides the descendants of a collapsed span only", () => {
    expect(waterfallRows(spans, new Set(["a"]), line).map((r) => r.span.spanId)).toEqual(["root", "a", "b"]);
    expect(waterfallRows(spans, new Set(["root"]), line).map((r) => r.span.spanId)).toEqual(["root"]);
    expect(waterfallRows(spans, new Set(["a1"]), line)).toHaveLength(4);
  });

  it("keeps tiny spans visible and inside the track", () => {
    const tiny = [span("root", 0, 0, 1000), span("blip", 1, 1000, 0)];
    const [, blip] = waterfallRows(tiny, new Set(), timeline({ startedAt: tiny[0]!.startedAt, endedAt: null }, tiny));
    expect(blip!.width).toBeGreaterThan(0);
    expect(blip!.offset + blip!.width).toBeLessThanOrEqual(100);
  });

  it("lists parents and labels the axis", () => {
    expect(parentIds(spans)).toEqual(["root", "a"]);
    expect(timeTicks(1000).map((t) => t.label)).toEqual(["0 ms", "250 ms", "500 ms", "750 ms", "1.00 s"]);
  });
});

describe("span content", () => {
  it("reads chat messages in the shapes the SDK records", () => {
    expect(asMessages([{ role: "user", content: "Hi" }])).toEqual([{ role: "user", text: "Hi" }]);
    expect(asMessages({ messages: [{ role: "system", content: [{ type: "text", text: "Be brief" }] }] })).toEqual([
      { role: "system", text: "Be brief" },
    ]);
    expect(asMessages({ role: "assistant", content: [{ type: "image_url" }, "and text"] })).toEqual([
      { role: "assistant", text: "[image_url]\nand text" },
    ]);
  });

  it("returns null for anything that is not a list of messages", () => {
    expect(asMessages("plain text")).toBeNull();
    expect(asMessages([{ role: "user", content: 42 }])).toBeNull();
    expect(asMessages({ query: "q" })).toBeNull();
    expect(asMessages([])).toBeNull();
  });

  it("shows other content as text", () => {
    expect(contentToText("<b>not html</b>")).toBe("<b>not html</b>");
    expect(contentToText({ a: 1 })).toBe('{\n  "a": 1\n}');
    expect(isEmptyContent(null)).toBe(true);
    expect(isEmptyContent({})).toBe(true);
    expect(isEmptyContent(0)).toBe(false);
  });
});
