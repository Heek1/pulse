import { describe, expect, it } from "vitest";
import type { SessionTotals } from "./api/types";
import {
  DEFAULT_SESSIONS_VIEW,
  pauseText,
  sessionHref,
  sessionQuery,
  sessionsCounted,
  sessionsHref,
  sessionsSummary,
  sessionsViewFromParams,
  sessionsViewToParams,
} from "./sessions";
import { isSessionHref } from "./traceFilters";

const view = (query: string) => sessionsViewFromParams(new URLSearchParams(query));

const TOTALS: SessionTotals = {
  from: "2026-12-20T12:00:00Z",
  to: "2026-12-21T12:00:00Z",
  sessions: 7_153,
  errorSessions: 209,
  traces: 13_498,
  inputTokens: 78_000_000,
  outputTokens: 4_800_000,
  costUsd: 124.71,
};

describe("the sessions view", () => {
  it("survives the address, without its defaults", () => {
    expect(view("")).toEqual(DEFAULT_SESSIONS_VIEW);
    expect(sessionsViewToParams(DEFAULT_SESSIONS_VIEW).toString()).toBe("");
    const query = "range=7d&sort=busiest&status=error&user=user+42";
    expect(view(query)).toEqual({ range: "7d", sort: "busiest", status: "error", user: "user 42" });
    expect(sessionsViewToParams(view(query)).toString()).toBe(query);
  });

  it("ignores what it does not know", () => {
    expect(view("range=2y&sort=newest&status=failed&user=+")).toEqual(DEFAULT_SESSIONS_VIEW);
    expect(view(`user=${"a".repeat(300)}`).user).toHaveLength(256);
  });

  it("asks the API for its page, and for the next one in the same window", () => {
    const window = { from: "2026-12-20T12:00:00Z", to: "2026-12-21T12:00:00Z" };
    expect(sessionQuery(view("status=ok&user=u1"), window, "abc")).toEqual({
      ...window,
      status: "ok",
      user: "u1",
      sort: "recent",
      limit: 50,
      cursor: "abc",
    });
  });
});

describe("links", () => {
  it("open the list or one session, which keeps the list's view for the way back", () => {
    expect(sessionsHref("p/1")).toBe("/projects/p%2F1/sessions");
    expect(sessionsHref("p1", { user: "u 1" })).toBe("/projects/p1/sessions?user=u+1");
    const href = sessionHref("p1", "chat 1/ї", { range: "7d", status: "error" });
    expect(href).toBe("/projects/p1/sessions?range=7d&status=error&session=chat+1%2F%D1%97");
    expect(new URL(href, "http://x").searchParams.get("session")).toBe("chat 1/ї");
  });

  it("tell a session apart from a traces list", () => {
    expect(isSessionHref(sessionHref("p1", "chat-1"))).toBe(true);
    expect(isSessionHref("/projects/p1/traces?session=chat-1")).toBe(false);
    expect(isSessionHref("/projects/sessions?/traces")).toBe(false);
  });
});

describe("the sentences", () => {
  it("count what the filters picked", () => {
    expect(sessionsCounted(7_153, view(""), "24 hours")).toBe("sessions in the last 24 hours");
    expect(sessionsCounted(1, view("status=error"), "7 days")).toBe("session with a failed trace in the last 7 days");
    expect(sessionsCounted(2, view("status=ok"), "hour")).toBe("sessions without a failed trace in the last hour");
  });

  it("say how long sessions are, how many had a failure and what they cost", () => {
    expect(sessionsSummary(TOTALS, view(""))).toBe(
      "1.9 traces each on average. 209 had a failed trace (2.9%). $0.017 a session, $125 in all.",
    );
    expect(sessionsSummary({ ...TOTALS, sessions: 209 }, view("status=error"))).not.toContain("failed");
    expect(sessionsSummary({ ...TOTALS, errorSessions: 0 }, view(""))).toContain("None had a failed trace.");
    expect(sessionsSummary({ ...TOTALS, errorSessions: 1 }, view(""))).toContain("(<0.1%)");
    expect(sessionsSummary({ ...TOTALS, traces: 7_153 }, view(""))).toContain("1 trace each");
    expect(sessionsSummary({ ...TOTALS, sessions: 0 }, view(""))).toBe("");
  });

  it("mark a pause only when it is a real one", () => {
    const at = (ms: number) => new Date(Date.UTC(2026, 11, 21) + ms).toISOString();
    expect(pauseText(null, at(0))).toBeNull();
    expect(pauseText(at(0), at(119_000))).toBeNull();
    expect(pauseText(at(5_000), at(0))).toBeNull(); // the turns overlap
    expect(pauseText(at(0), at(12.6 * 60_000))).toBe("12 min later");
    expect(pauseText(at(0), at(3 * 3_600_000))).toBe("3 h later");
    expect(pauseText(at(0), at(50 * 3_600_000))).toBe("2 days later");
  });
});
