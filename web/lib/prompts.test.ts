import { describe, expect, it } from "vitest";
import type { PromptList, PromptReport, PromptVersion } from "./api/types";
import { MODEL_PALETTE } from "./modelColor";
import {
  CHARTED_VERSIONS,
  compareLatest,
  comparisonText,
  deltaText,
  evalRows,
  hourText,
  promptsHref,
  promptsViewFromParams,
  promptsViewToParams,
  promptsWindow,
  ratingsOf,
  relativeChange,
  selectedPrompt,
  versionLabel,
  versionLines,
} from "./prompts";

const HOUR = 3_600_000;

function version(name: string | null, overrides: Partial<PromptVersion> = {}): PromptVersion {
  return {
    version: name,
    calls: 1_000,
    pricedCalls: 1_000,
    errors: 10,
    inputTokens: 900_000,
    outputTokens: 200_000,
    costUsd: 3,
    costPerCallUsd: 0.003,
    avgMs: 1_500,
    p50Ms: 1_400,
    p95Ms: 2_600,
    models: ["claude-sonnet-5-5"],
    firstSeen: "2026-12-15T14:00:00Z",
    lastSeen: "2026-12-19T09:00:00Z",
    ...overrides,
  };
}

function report(versions: PromptVersion[], overrides: Partial<PromptReport> = {}): PromptReport {
  return {
    from: "2026-12-19T00:00:00Z",
    to: "2026-12-19T04:00:00Z",
    interval: "1h",
    prompt: {
      name: "support_reply",
      calls: versions.reduce((sum, v) => sum + v.calls, 0),
      errors: versions.reduce((sum, v) => sum + v.errors, 0),
      costUsd: versions.reduce((sum, v) => sum + v.costUsd, 0),
      versionCount: versions.length,
      versions,
    },
    series: versions.map((v) => ({ version: v.version, points: [] })),
    evals: [],
    ratings: [],
    ...overrides,
  };
}

describe("the view", () => {
  it("reads the range and the prompt, and writes them back without defaults", () => {
    expect(promptsViewFromParams(new URLSearchParams())).toEqual({ range: "7d" });
    expect(promptsViewFromParams(new URLSearchParams("range=24h&prompt=%20support_reply%20"))).toEqual({
      range: "24h",
      prompt: "support_reply",
    });
    expect(promptsViewFromParams(new URLSearchParams("range=1y&prompt="))).toEqual({ range: "7d" });
    expect(promptsViewFromParams(new URLSearchParams(`prompt=${"p".repeat(300)}`)).prompt).toHaveLength(128);
    expect(promptsViewToParams({ range: "7d" }).toString()).toBe("");
    expect(promptsViewToParams({ range: "30d", prompt: "a b" }).toString()).toBe("prompt=a+b&range=30d");
    expect(promptsHref("p 1")).toBe("/projects/p%201/prompts");
    expect(promptsHref("p1", { prompt: "classify_ticket" })).toBe("/projects/p1/prompts?prompt=classify_ticket");
  });

  it("starts the window on a whole hour, as prompt counts are kept per hour", () => {
    const now = Date.parse("2026-12-19T15:30:12Z");
    expect(promptsWindow("7d", now)).toEqual({
      from: new Date(Date.parse("2026-12-12T15:00:00Z")).toISOString(),
      to: new Date(now).toISOString(),
      interval: "6h",
    });
  });

  it("shows the prompt named, or the most used when it made no calls", () => {
    const list: PromptList = {
      from: "",
      to: "",
      prompts: [report([version("12")]).prompt, { ...report([version("3")]).prompt, name: "classify_ticket" }],
    };
    expect(selectedPrompt(list, "classify_ticket")?.name).toBe("classify_ticket");
    expect(selectedPrompt(list, "gone")?.name).toBe("support_reply");
    expect(selectedPrompt(list)?.name).toBe("support_reply");
    expect(selectedPrompt({ ...list, prompts: [] })).toBeUndefined();
  });
});

describe("comparing versions", () => {
  it("names versions, and calls without one, and the hours they were used in", () => {
    expect(versionLabel("12")).toBe("Version 12");
    expect(versionLabel(null)).toBe("No version");
    expect(hourText("2026-12-15T14:00:00Z", "en-GB", "UTC")).toBe("15 Dec, 14:00");
  });

  it("writes changes as signed percentages, and nothing for none", () => {
    expect(relativeChange(2, 1)).toBe(-0.5);
    expect(relativeChange(0, 1)).toBeNull();
    expect(relativeChange(null, 1)).toBeNull();
    expect(deltaText(-0.354)).toBe("\u221235%");
    expect(deltaText(0.04)).toBe("+4%");
    expect(deltaText(0.004)).toBe("");
    expect(deltaText(null)).toBe("");
  });

  it("puts the newest version against the one before it in a sentence", () => {
    const newer = version("12", { costPerCallUsd: 0.00294, p50Ms: 900, errors: 11 });
    const older = version("11", { firstSeen: "2026-12-08T14:00:00Z" });
    const comparison = compareLatest(report([newer, older]))!;

    expect(comparison.costPerCall).toBeCloseTo(-0.02, 6);
    expect(comparison.p50).toBeCloseTo(-0.357, 3);
    expect(comparisonText(comparison)).toEqual({
      lede: "Against version 11, version 12 costs about the same per call, answers 36% sooner at the median and fails about as often.",
      people: null,
      evals: [],
    });

    const pricier = compareLatest(report([version("2", { costPerCallUsd: 0.0045, p50Ms: 1_600, errors: 40 }), version("1")]))!;
    expect(comparisonText(pricier).lede).toBe(
      "Against version 1, version 2 costs 50% more per call, takes 14% longer at the median and fails more often: 4% of calls against 1%.",
    );

    const unpriced = compareLatest(report([version(null, { costPerCallUsd: null }), version("1")]))!;
    expect(comparisonText(unpriced).lede).toMatch(/^Against version 1, the calls without a version has no price to compare,/);
  });

  it("compares only versions with enough calls, and evaluators with enough checks on both", () => {
    expect(compareLatest(report([version("12")]))).toBeNull();
    expect(compareLatest(report([version("12", { calls: 19 }), version("11")]))).toBeNull();

    const evals: PromptReport["evals"] = [
      {
        evaluatorId: "judge",
        name: "Owns the problem",
        kind: "judge",
        versions: [
          { version: "11", passed: 43, checked: 50 },
          { version: "12", passed: 36, checked: 50 },
        ],
      },
      {
        evaluatorId: "length",
        name: "Replies under 180 characters",
        kind: "rule",
        versions: [
          { version: "11", passed: 880, checked: 1_000 },
          { version: "12", passed: 1_000, checked: 1_000 },
        ],
      },
      {
        evaluatorId: "refunds",
        name: "No refund promises",
        kind: "rule",
        versions: [
          { version: "11", passed: 990, checked: 1_000 },
          { version: "12", passed: 995, checked: 1_000 },
        ],
      },
      { evaluatorId: "sampled", name: "Rarely sampled", kind: "judge", versions: [{ version: "12", passed: 3, checked: 4 }] },
    ];
    const comparison = compareLatest(report([version("12"), version("11")], { evals }))!;

    expect(comparison.evals.map((e) => e.evaluatorId)).toEqual(["judge", "length", "refunds"]);
    expect(comparisonText(comparison).evals).toEqual([
      "It passes \u201cOwns the problem\u201d less often: 72% against 86%.",
      "It passes \u201cReplies under 180 characters\u201d more often: 100% against 88%.",
    ]);

    const steady = compareLatest(report([version("12"), version("11")], { evals: evals.slice(2, 3) }))!;
    expect(comparisonText(steady).evals).toEqual(["The evaluator passes both about equally."]);
  });

  it("says what people thought once both versions have enough ratings, and whether the gap means anything", () => {
    const rated = (newer: [number, number], older: [number, number]) =>
      compareLatest(
        report([version("12"), version("11")], {
          ratings: [
            { version: "12", up: newer[0], down: newer[1] },
            { version: "11", up: older[0], down: older[1] },
          ],
        }),
      )!;

    expect(comparisonText(rated([900, 300], [1_050, 150])).people).toBe(
      "People found its answers helpful less often: 75% of 1,200 ratings against 87.5% of 1,200.",
    );
    expect(comparisonText(rated([19, 1], [16, 4])).people).toBe(
      "People found its answers helpful about as often: 95% of 20 ratings against 80% of 20.",
    );
    expect(rated([18, 1], [900, 100]).ratings).toBeNull();
    expect(compareLatest(report([version("12"), version("11")], { ratings: [{ version: "12", up: 90, down: 10 }] }))!.ratings).toBeNull();
    expect(ratingsOf(report([version("12")]), "12")).toBeNull();
  });

  it("lines up each evaluator's results with the versions, leaving gaps where it checked none", () => {
    const rows = evalRows(
      report([version("12"), version("11"), version(null)], {
        evals: [{ evaluatorId: "e", name: "E", kind: "rule", versions: [{ version: "11", passed: 1, checked: 2 }] }],
      }),
    );
    expect(rows).toEqual([{ evaluatorId: "e", name: "E", kind: "rule", cells: [null, { passed: 1, checked: 2 }, null] }]);
  });

  it("charts the most recently used versions, a value per bucket and gaps where a version made no calls", () => {
    const versions = ["6", "5", "4", "3", "2"].map((name) => version(name));
    const point = (at: string, calls: number) => ({
      at,
      calls,
      errors: 0,
      inputTokens: 0,
      outputTokens: 0,
      costUsd: calls * 0.003,
      costPerCallUsd: 0.003,
      avgMs: 1_000,
      p50Ms: 900,
      p95Ms: 2_000,
    });
    const data = report(versions, {
      series: versions.map((v, i) => ({ version: v.version, points: i === 0 ? [point("2026-12-19T02:00:00Z", 7)] : [] })),
    });

    const { times, lines } = versionLines(data);
    expect(times).toEqual([0, 1, 2, 3].map((h) => Date.parse("2026-12-19T00:00:00Z") + h * HOUR));
    expect(lines).toHaveLength(CHARTED_VERSIONS);
    expect(lines.map((l) => l.label)).toEqual(["Version 6", "Version 5", "Version 4", "Version 3"]);
    expect(lines.map((l) => l.color)).toEqual(MODEL_PALETTE.slice(0, 4));
    expect(lines[0]).toMatchObject({ calls: [null, null, 7, null], costPerCall: [null, null, 0.003, null], p50: [null, null, 900, null] });
  });
});
