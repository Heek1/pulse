import { describe, expect, it } from "vitest";
import type { ErrorTotals } from "./api/types";
import {
  DEFAULT_ERRORS_VIEW,
  errorGrid,
  errorQuery,
  errorsCounted,
  errorsHref,
  errorsSummary,
  errorsViewFromParams,
  errorsViewToParams,
  errorTitle,
  failureHref,
  rangeSince,
} from "./errors";
import { listNameOf } from "./traceFilters";

const view = (query: string) => errorsViewFromParams(new URLSearchParams(query));
const ID = "10aa3e501b1853315f1dc94dc14929a0";
const TOTALS: ErrorTotals = { errors: 1_214, groups: 6, newGroups: 1, traces: 1_198, users: 143 };

describe("the errors view", () => {
  it("survives the address, without its defaults", () => {
    expect(view("")).toEqual(DEFAULT_ERRORS_VIEW);
    expect(errorsViewToParams(DEFAULT_ERRORS_VIEW).toString()).toBe("");
    const query = `range=7d&sort=newest&kind=tool&model=gpt-4.1&error=${ID}`;
    expect(view(query)).toEqual({ range: "7d", sort: "newest", kind: "tool", model: "gpt-4.1", error: ID });
    expect(errorsViewToParams(view(query)).toString()).toBe(query);
  });

  it("ignores what it does not know", () => {
    expect(view("range=2y&sort=loudest&kind=robot&model=+&error=../../x")).toEqual(DEFAULT_ERRORS_VIEW);
  });

  it("asks the API for the top of its window", () => {
    const window = { from: "2026-12-27T12:00:00Z", to: "2026-12-28T12:00:00Z" };
    expect(errorQuery(view(`kind=llm&sort=recent&error=${ID}`), window)).toEqual({
      ...window,
      kind: "llm",
      model: undefined,
      sort: "recent",
      limit: 50,
    });
  });

  it("links to the list, to one error, and to the step that failed", () => {
    expect(errorsHref("p/1")).toBe("/projects/p%2F1/errors");
    expect(errorsHref("p1", { model: "gpt-4.1", range: "7d" })).toBe("/projects/p1/errors?range=7d&model=gpt-4.1");
    expect(listNameOf(errorsHref("p1", { error: ID }))).toBe("Error");
    expect(failureHref("p1", { traceId: "ab", spanId: "0000000000000003", startedAt: "2026-12-28T11:58:03Z" })).toBe(
      "/projects/p1/traces/ab?at=2026-12-28T11%3A58%3A03Z&span=0000000000000003",
    );
  });

  it("reaches back to the trace it is linked from", () => {
    const now = Date.parse("2026-12-28T12:00:00Z");
    expect(rangeSince("2026-12-28T11:59:00Z", now)).toBe("24h");
    expect(rangeSince("2026-12-26T12:00:00Z", now)).toBe("7d");
    expect(rangeSince("2026-12-10T12:00:00Z", now)).toBe("30d");
    expect(rangeSince("2026-10-10T12:00:00Z", now)).toBe("30d");
  });
});

describe("the summary of errors", () => {
  it("counts them in the words of the filters", () => {
    expect(errorsCounted(6, view(""), "24 hours")).toBe("different errors in the last 24 hours");
    expect(errorsCounted(1, view("model=gpt-4.1"), "7 days")).toBe("error of gpt-4.1 in the last 7 days");
    expect(errorsCounted(2, view("kind=tool"), "7 days")).toBe("different errors in tools in the last 7 days");
  });

  it("says how many are new, and what they did", () => {
    expect(errorsSummary(TOTALS)).toBe("1 is new. Together they happened 1,214 times, in 1,198 traces of 143 users.");
    expect(errorsSummary({ ...TOTALS, newGroups: 0 })).toMatch(/^None is new\. /);
    expect(errorsSummary({ ...TOTALS, newGroups: 6 })).toMatch(/^All of them are new\. /);
    expect(errorsSummary({ ...TOTALS, newGroups: 2, users: 0 })).toBe("2 are new. Together they happened 1,214 times, in 1,198 traces.");
  });

  it("does not guess what is new when nothing older is kept", () => {
    expect(errorsSummary({ ...TOTALS, newGroups: null })).toBe("Together they happened 1,214 times, in 1,198 traces of 143 users.");
  });

  it("speaks of a single one as one", () => {
    const one = { errors: 1, groups: 1, newGroups: 1, traces: 1, users: 1 };
    expect(errorsSummary(one)).toBe("It is new. It happened once, in 1 trace of 1 user.");
    expect(errorsSummary({ ...one, newGroups: 0, errors: 3 })).toBe("It is not new. It happened 3 times, in 1 trace of 1 user.");
    expect(errorsSummary({ errors: 0, groups: 0, newGroups: 0, traces: 0, users: 0 })).toBe("");
  });
});

describe("one error", () => {
  it("is called by the first line of its message, or by its step", () => {
    expect(errorTitle({ name: "plan", message: "\n  KeyError: 'sku'\n  at line 3" })).toBe("KeyError: 'sku'");
    expect(errorTitle({ name: "plan", message: null })).toBe("plan failed without a message");
    expect(errorTitle({ name: "plan", message: " \n" })).toBe("plan failed without a message");
  });

  it("is drawn over every step of the window", () => {
    const { times, values } = errorGrid("2026-12-28T10:00:00Z", "2026-12-28T13:00:00Z", "1h", [
      { at: "2026-12-28T11:00:00Z", errors: 4 },
    ]);
    expect(times.map((t) => new Date(t).getUTCHours())).toEqual([10, 11, 12]);
    expect(values).toEqual([0, 4, 0]);
  });
});
