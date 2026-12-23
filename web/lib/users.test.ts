import { describe, expect, it } from "vitest";
import type { UserTotals } from "./api/types";
import { shareText } from "./groupView";
import {
  DEFAULT_USERS_VIEW,
  unnamedText,
  userQuery,
  usersCounted,
  usersHref,
  usersSummary,
  usersViewFromParams,
  usersViewToParams,
} from "./users";

const view = (query: string) => usersViewFromParams(new URLSearchParams(query));

const TOTALS: UserTotals = {
  from: "2026-12-22T12:00:00Z",
  to: "2026-12-23T12:00:00Z",
  users: 412,
  errorUsers: 103,
  traces: 25_300,
  inputTokens: 78_000_000,
  outputTokens: 4_800_000,
  costUsd: 123.6,
  topUsers: 42,
  topCostUsd: 59.33,
  unnamedTraces: 0,
};

describe("the users view", () => {
  it("survives the address, without its defaults", () => {
    expect(view("")).toEqual(DEFAULT_USERS_VIEW);
    expect(usersViewToParams(DEFAULT_USERS_VIEW).toString()).toBe("");
    const query = "range=7d&sort=failing&status=error&user=user+42";
    expect(view(query)).toEqual({ range: "7d", sort: "failing", status: "error", user: "user 42" });
    expect(usersViewToParams(view(query)).toString()).toBe(query);
  });

  it("ignores what it does not know", () => {
    expect(view("range=2y&sort=newest&status=failed&user=+")).toEqual(DEFAULT_USERS_VIEW);
  });

  it("asks the API for its page, and for the next one in the same window", () => {
    const window = { from: "2026-12-22T12:00:00Z", to: "2026-12-23T12:00:00Z" };
    expect(userQuery(view("sort=recent&status=ok"), window, "abc")).toEqual({
      ...window,
      status: "ok",
      user: undefined,
      sort: "recent",
      limit: 50,
      cursor: "abc",
    });
  });

  it("links to the list", () => {
    expect(usersHref("p/1")).toBe("/projects/p%2F1/users");
    expect(usersHref("p1", { sort: "failing", range: "7d" })).toBe("/projects/p1/users?range=7d&sort=failing");
  });
});

describe("the summary", () => {
  it("says how many failed, what they cost, and how uneven that is", () => {
    expect(usersCounted(412, view(""), "24 hours")).toBe("users in the last 24 hours");
    expect(usersCounted(1, view("status=error"), "7 days")).toBe("user with a failed trace in the last 7 days");
    expect(usersSummary(TOTALS, view(""))).toBe(
      "103 had a failed trace (25%). $0.30 a user, $124 in all. The costliest 42, a tenth of them, make up 48% of that.",
    );
  });

  it("says when it was everybody", () => {
    expect(usersSummary({ ...TOTALS, errorUsers: 412 }, view(""))).toMatch(/^All of them had a failed trace\. \$0\.30 a user/);
  });

  it("leaves out what the filter already says, and a tenth of a handful", () => {
    expect(usersSummary({ ...TOTALS, users: 8, errorUsers: 0, topUsers: 1, costUsd: 0.8 }, view(""))).toBe(
      "None had a failed trace. $0.10 a user, $0.80 in all.",
    );
    expect(usersSummary({ ...TOTALS, costUsd: 0, topCostUsd: 0 }, view("status=error"))).toBe("$0 a user, $0 in all.");
    expect(usersSummary({ ...TOTALS, users: 0 }, view(""))).toBe("");
  });

  it("counts the traces that name nobody", () => {
    expect(unnamedText(TOTALS)).toBeNull();
    expect(unnamedText({ ...TOTALS, unnamedTraces: 1 })).toBe("1 trace of this window names no user and is not counted here.");
    expect(unnamedText({ ...TOTALS, unnamedTraces: 1_204 })).toBe("1,204 traces of this window name no user and are not counted here.");
  });
});

describe("a share", () => {
  it("keeps a digit while it is small", () => {
    expect([0, 0.0004, 0.029, 0.48, 1].map(shareText)).toEqual(["0.0%", "<0.1%", "2.9%", "48%", "100%"]);
  });
});
