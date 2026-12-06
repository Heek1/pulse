import { describe, expect, it } from "vitest";
import type { PrivacyMetrics } from "./api/types";
import {
  dotLevel,
  dotScale,
  kindLabel,
  privacyMatrix,
  privacyQuery,
  privacyRangeFromParams,
  privacyRangeToParams,
  redactFailures,
  spanNameRows,
} from "./privacy";

const HOUR = 3_600_000;

function metrics(overrides: Partial<PrivacyMetrics> = {}): PrivacyMetrics {
  return {
    from: "2026-12-04T00:00:00Z",
    to: "2026-12-04T04:00:00Z",
    interval: "1h",
    masked: 0,
    kinds: [],
    series: [],
    spanNames: [],
    ...overrides,
  };
}

describe("the range", () => {
  it("reads and writes the URL, leaving out the default", () => {
    expect(privacyRangeFromParams(new URLSearchParams("range=30d"))).toBe("30d");
    expect(privacyRangeFromParams(new URLSearchParams("range=1y"))).toBe("7d");
    expect(privacyRangeFromParams(new URLSearchParams())).toBe("7d");
    expect(privacyRangeToParams("7d").toString()).toBe("");
    expect(privacyRangeToParams("24h").toString()).toBe("range=24h");
  });

  it("starts the window on a whole hour, so the first column is complete", () => {
    const now = Date.UTC(2026, 11, 4, 15, 42, 7);
    expect(privacyQuery("24h", now)).toEqual({
      from: "2026-12-03T15:00:00.000Z",
      to: "2026-12-04T15:42:07.000Z",
      interval: "1h",
    });
    expect(privacyQuery("7d", now).interval).toBe("6h");
    expect(privacyQuery("30d", now)).toMatchObject({ from: "2026-11-04T15:00:00.000Z", interval: "1d" });
  });
});

describe("kind labels", () => {
  it("names the built-in detectors and keeps a custom pattern's own name", () => {
    expect(kindLabel("email")).toEqual({ label: "Email addresses", custom: false });
    expect(kindLabel("redact_failed")).toEqual({ label: "Dropped by the redact hook", custom: false });
    expect(kindLabel("employee_id")).toEqual({ label: "employee_id", custom: true });
  });
});

describe("the matrix", () => {
  it("lays every kind out over every column, with the gaps as zeros", () => {
    const matrix = privacyMatrix(
      metrics({
        masked: 9,
        kinds: [
          { kind: "email", masked: 6, spans: 4 },
          { kind: "card", masked: 3, spans: 3 },
        ],
        series: [
          { at: "2026-12-04T01:00:00Z", masked: 5, kinds: { email: 4, card: 1 } },
          { at: "2026-12-04T03:00:00Z", masked: 4, kinds: { email: 2, card: 2 } },
        ],
      }),
    );

    expect(matrix.times).toEqual([0, 1, 2, 3].map((h) => Date.UTC(2026, 11, 4, h)));
    expect(matrix.step).toBe(HOUR);
    expect(matrix.rows.map((row) => [row.key, row.label, row.total, row.values])).toEqual([
      ["email", "Email addresses", 6, [0, 4, 0, 2]],
      ["card", "Card numbers", 3, [0, 1, 0, 2]],
    ]);
    expect(matrix.max).toBe(4);
  });

  it("puts kinds the API does not break out in one row, and a failed redact hook last", () => {
    const matrix = privacyMatrix(
      metrics({
        masked: 12,
        kinds: [
          { kind: "email", masked: 6, spans: 4 },
          { kind: "redact_failed", masked: 2, spans: 2 },
          { kind: "phone", masked: 3, spans: 3 },
          { kind: "iban", masked: 1, spans: 1 },
        ],
        series: [
          { at: "2026-12-04T00:00:00Z", masked: 7, kinds: { email: 4, redact_failed: 1, phone: 1 } },
          { at: "2026-12-04T02:00:00Z", masked: 5, kinds: { email: 2, redact_failed: 1, phone: 2 } },
        ],
      }),
    );

    expect(matrix.rows.map((row) => row.key)).toEqual(["email", "phone", "", "redact_failed"]);
    const other = matrix.rows[2]!;
    expect(other).toMatchObject({ label: "Other kinds", total: 1, values: [1, 0, 0, 0], warn: false });
    expect(matrix.rows[3]).toMatchObject({ warn: true, total: 2 });

    for (let column = 0; column < matrix.times.length; column++) {
      const sum = matrix.rows.reduce((total, row) => total + row.values[column]!, 0);
      expect(sum).toBe([7, 0, 5, 0][column]);
    }
  });

  it("is empty for a quiet window and draws nothing", () => {
    const matrix = privacyMatrix(metrics());
    expect(matrix.rows).toEqual([]);
    expect(matrix.max).toBe(0);
    expect(matrix.times).toHaveLength(4);
  });

  it("ignores a point outside the window", () => {
    const matrix = privacyMatrix(
      metrics({
        masked: 1,
        kinds: [{ kind: "jwt", masked: 1, spans: 1 }],
        series: [{ at: "2026-12-05T00:00:00Z", masked: 1, kinds: { jwt: 1 } }],
      }),
    );
    expect(matrix.rows[0]!.values).toEqual([0, 0, 0, 0]);
  });
});

describe("dot levels", () => {
  it("draws nothing for zero and keeps the smallest count visible", () => {
    expect(dotLevel(0, 100)).toBe(0);
    expect(dotLevel(5, 0)).toBe(0);
    expect(dotLevel(1, 10_000)).toBe(1);
    expect(dotLevel(25, 100)).toBe(2);
    expect(dotLevel(50, 100)).toBe(3);
    expect(dotLevel(100, 100)).toBe(4);
    expect(dotLevel(150, 100)).toBe(4);
  });
});

describe("the dot scale", () => {
  it("says which counts each dot size stands for, with no gaps", () => {
    expect(dotScale(1600)).toEqual([
      { level: 1, from: 1, to: 100 },
      { level: 2, from: 101, to: 400 },
      { level: 3, from: 401, to: 900 },
      { level: 4, from: 901, to: 1600 },
    ]);

    for (const max of [1, 2, 3, 7, 16, 999]) {
      const scale = dotScale(max);
      expect(scale[0]!.from).toBe(1);
      expect(scale.at(-1)!.to).toBe(max);
      scale.forEach((step, i) => {
        expect(dotLevel(step.from, max)).toBe(step.level);
        expect(dotLevel(step.to, max)).toBe(step.level);
        if (i > 0) {
          expect(step.from).toBe(scale[i - 1]!.to + 1);
        }
      });
    }

    expect(dotScale(1)).toEqual([{ level: 4, from: 1, to: 1 }]);
    expect(dotScale(0)).toEqual([]);
  });
});

describe("span names", () => {
  it("come most masked first, with a bar against the top one and kinds most first", () => {
    const rows = spanNameRows(
      metrics({
        spanNames: [
          { name: "support.ticket", masked: 40, kinds: { phone: 10, email: 30 } },
          { name: "summarize", masked: 10, kinds: { card: 5, email: 5 } },
        ],
      }),
    );

    expect(rows.map((row) => [row.name, row.share])).toEqual([
      ["support.ticket", 1],
      ["summarize", 0.25],
    ]);
    expect(rows[0]!.kinds.map((k) => [k.kind, k.count])).toEqual([
      ["email", 30],
      ["phone", 10],
    ]);
    expect(rows[1]!.kinds.map((k) => k.kind)).toEqual(["card", "email"]);
  });
});

describe("redact failures", () => {
  it("counts the strings dropped because the redact hook raised", () => {
    expect(redactFailures(metrics())).toBe(0);
    expect(redactFailures(metrics({ kinds: [{ kind: "redact_failed", masked: 3, spans: 2 }] }))).toBe(3);
  });
});
