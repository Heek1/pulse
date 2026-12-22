import type { PromptList, PromptReport, PromptSummary, PromptVersion } from "@/lib/api/types";
import { rateText } from "@/lib/evals";
import { compareRatings, helpfulShare, MIN_RATINGS_TO_COMPARE, type Ratings } from "@/lib/feedback";
import { formatWhole } from "@/lib/format";
import { bucketStarts } from "@/lib/metrics";
import { MODEL_PALETTE } from "@/lib/modelColor";
import { PRIVACY_RANGES, privacyQuery, type PrivacyRange } from "@/lib/privacy";

/**
 * Prompt counts are kept per hour, like Privacy Shield's, so the Prompts page
 * offers the same ranges and starts its window on a whole hour
 * (docs/decisions/0048).
 */
export const PROMPT_RANGES = PRIVACY_RANGES;
export type PromptRange = PrivacyRange;
export const DEFAULT_PROMPT_RANGE: PromptRange = "7d";

/** The window and step of a range, starting on a whole hour. */
export function promptsWindow(range: PromptRange, now: number): { from: string; to: string; interval: "1h" | "6h" | "1d" } {
  const { from, to } = privacyQuery(range, now);
  return { from, to, interval: (PROMPT_RANGES.find((r) => r.value === range) ?? PROMPT_RANGES[1]).interval };
}

/** An hour a version was used in: "15 Dec, 14:00". */
export function hourText(iso: string, locale?: string, timeZone?: string): string {
  return new Intl.DateTimeFormat(locale ?? "en-GB", { day: "numeric", month: "short", hour: "2-digit", minute: "2-digit", hourCycle: "h23", timeZone }).format(
    new Date(iso),
  );
}

/** The longest prompt name the API accepts. */
const MAX_PROMPT = 128;

/** Below this many calls a version's rates say little, so the page does not compare it. */
export const MIN_CALLS_TO_COMPARE = 20;

/** Below this many checks a pass rate says little; a sampled judge often has fewer. */
export const MIN_CHECKS_TO_COMPARE = 20;

/** Relative changes smaller than this read as "about the same". */
const SAME = 0.03;

/** Pass rates closer than this, in points, read as "about as often". */
const SAME_RATE = 0.02;

/** The most versions a chart draws: the most recently used. */
export const CHARTED_VERSIONS = 4;

export interface PromptsView {
  range: PromptRange;
  /** The prompt to show; the most used one when absent. */
  prompt?: string;
}

export function promptsViewFromParams(params: Pick<URLSearchParams, "get">): PromptsView {
  const range = PROMPT_RANGES.find((r) => r.value === params.get("range"))?.value ?? DEFAULT_PROMPT_RANGE;
  const prompt = params.get("prompt")?.trim().slice(0, MAX_PROMPT);
  return prompt ? { range, prompt } : { range };
}

/** The query string of a view, without defaults, so links stay short. */
export function promptsViewToParams(view: PromptsView): URLSearchParams {
  const params = new URLSearchParams();
  if (view.prompt) {
    params.set("prompt", view.prompt);
  }

  if (view.range !== DEFAULT_PROMPT_RANGE) {
    params.set("range", view.range);
  }

  return params;
}

export function promptsHref(projectId: string, view: Partial<PromptsView> = {}): string {
  const query = promptsViewToParams({ range: DEFAULT_PROMPT_RANGE, ...view }).toString();
  return `/projects/${encodeURIComponent(projectId)}/prompts${query ? `?${query}` : ""}`;
}

/** The prompt the page shows: the one named, if it made calls in the window, otherwise the most used. */
export function selectedPrompt(list: PromptList, name?: string): PromptSummary | undefined {
  return (name === undefined ? undefined : list.prompts.find((p) => p.name === name)) ?? list.prompts[0];
}

/** A version as a heading: "Version 12", or "No version" for calls made without one. */
export function versionLabel(version: string | null): string {
  return version === null ? "No version" : `Version ${version}`;
}

/** A version inside a sentence. */
export function versionName(version: string | null): string {
  return version === null ? "the calls without a version" : `version ${version}`;
}

/**
 * The colour of a charted version, by its place among the most recently used:
 * the newest is always the first hue, the one before it the second. The
 * version's name is printed beside every colour, so none stands alone.
 */
export function versionColor(index: number): string {
  return MODEL_PALETTE[index % MODEL_PALETTE.length]!;
}

/** The share of a version's calls that failed. */
export function errorShare(version: Pick<PromptVersion, "calls" | "errors">): number {
  return version.calls === 0 ? 0 : version.errors / version.calls;
}

/** How much `to` differs from `from`, as a share of `from`; null when either is missing or `from` is zero. */
export function relativeChange(from: number | null, to: number | null): number | null {
  return from === null || to === null || from === 0 ? null : to / from - 1;
}

/** A change beside a value: "+4%", "−35%"; empty when it rounds to nothing. */
export function deltaText(change: number | null): string {
  if (change === null) {
    return "";
  }

  const percent = Math.round(change * 100);
  return percent === 0 ? "" : `${percent > 0 ? "+" : "\u2212"}${Math.abs(percent)}%`;
}

interface EvalPair {
  evaluatorId: string;
  name: string;
  newer: { passed: number; checked: number };
  older: { passed: number; checked: number };
}

/** The newest version against the one used before it. */
export interface VersionComparison {
  newer: PromptVersion;
  older: PromptVersion;
  /** Relative changes from the older version to the newer. */
  costPerCall: number | null;
  p50: number | null;
  /** The evaluators that checked enough calls of both. */
  evals: EvalPair[];
  /** What people thought of both, once each has enough ratings; null until then. */
  ratings: { newer: Ratings; older: Ratings } | null;
}

/** The ratings of the traces that called a version, or null when nobody rated one. */
export function ratingsOf(report: PromptReport, version: string | null): Ratings | null {
  return report.ratings.find((r) => r.version === version) ?? null;
}

/**
 * Compares the two most recently used versions, once each has made enough
 * calls for its rates to mean something; null otherwise.
 */
export function compareLatest(report: PromptReport): VersionComparison | null {
  const [newer, older] = report.prompt.versions;
  if (!newer || !older || newer.calls < MIN_CALLS_TO_COMPARE || older.calls < MIN_CALLS_TO_COMPARE) {
    return null;
  }

  const evals: EvalPair[] = [];
  for (const evaluation of report.evals) {
    const of = (version: string | null) => evaluation.versions.find((v) => v.version === version);
    const n = of(newer.version);
    const o = of(older.version);
    if (n && o && n.checked >= MIN_CHECKS_TO_COMPARE && o.checked >= MIN_CHECKS_TO_COMPARE) {
      evals.push({ evaluatorId: evaluation.evaluatorId, name: evaluation.name, newer: n, older: o });
    }
  }

  const n = ratingsOf(report, newer.version);
  const o = ratingsOf(report, older.version);
  const enough = (r: Ratings | null) => r !== null && r.up + r.down >= MIN_RATINGS_TO_COMPARE;

  return {
    newer,
    older,
    costPerCall: relativeChange(older.costPerCallUsd, newer.costPerCallUsd),
    p50: relativeChange(older.p50Ms, newer.p50Ms),
    evals,
    ratings: n !== null && o !== null && enough(n) && enough(o) ? { newer: n, older: o } : null,
  };
}

const percent = (change: number) => `${Math.round(Math.abs(change) * 100)}%`;

function costPart(change: number | null): string {
  if (change === null) {
    return "has no price to compare";
  }

  return Math.abs(change) < SAME
    ? "costs about the same per call"
    : `costs ${percent(change)} ${change < 0 ? "less" : "more"} per call`;
}

function speedPart(change: number | null): string {
  if (change === null) {
    return "has no latency to compare";
  }

  if (Math.abs(change) < SAME) {
    return "answers about as fast";
  }

  return change < 0 ? `answers ${percent(change)} sooner at the median` : `takes ${percent(change)} longer at the median`;
}

function errorPart(newer: PromptVersion, older: PromptVersion): string {
  const n = errorShare(newer);
  const o = errorShare(older);
  // Under half a point apart, or within the same few per cent of each other, is noise.
  if (Math.abs(n - o) < 0.005 || Math.abs(relativeChange(o, n) ?? 0) < SAME) {
    return "fails about as often";
  }

  const share = (value: number) => `${(value * 100).toFixed(1).replace(/\.0$/, "")}%`;
  return `fails ${n > o ? "more" : "less"} often: ${share(n)} of calls against ${share(o)}`;
}

function ratingsText({ newer, older }: { newer: Ratings; older: Ratings }): string {
  const change = compareRatings(newer, older);
  const often = change === "same" ? "about as often" : `${change} often`;
  return `People found its answers helpful ${often}: ${helpfulShare(newer)} of ${formatWhole(newer.up + newer.down)} ratings against ${helpfulShare(
    older,
  )} of ${formatWhole(older.up + older.down)}.`;
}

/**
 * The comparison in sentences: one for cost, speed and errors, one for what
 * people thought, one per evaluator whose pass rate moved.
 */
export function comparisonText(comparison: VersionComparison): { lede: string; people: string | null; evals: string[] } {
  const { newer, older } = comparison;
  const lede = `Against ${versionName(older.version)}, ${versionName(newer.version)} ${costPart(comparison.costPerCall)}, ${speedPart(
    comparison.p50,
  )} and ${errorPart(newer, older)}.`;

  const moved = comparison.evals.filter(
    (e) => Math.abs(e.newer.passed / e.newer.checked - e.older.passed / e.older.checked) >= SAME_RATE,
  );
  const evals = moved.map((e) => {
    const more = e.newer.passed / e.newer.checked > e.older.passed / e.older.checked;
    return `It passes \u201c${e.name}\u201d ${more ? "more" : "less"} often: ${rateText(e.newer.passed, e.newer.checked)} against ${rateText(
      e.older.passed,
      e.older.checked,
    )}.`;
  });
  if (moved.length === 0 && comparison.evals.length > 0) {
    evals.push(comparison.evals.length === 1 ? "The evaluator passes both about equally." : "The evaluators pass both about equally.");
  }

  return { lede, people: comparison.ratings === null ? null : ratingsText(comparison.ratings), evals };
}

/** One evaluator's results, a cell per listed version in the report's order; null where it checked none. */
export interface EvalRow {
  evaluatorId: string;
  name: string;
  kind: PromptReport["evals"][number]["kind"];
  cells: ({ passed: number; checked: number } | null)[];
}

export function evalRows(report: PromptReport): EvalRow[] {
  return report.evals.map((evaluation) => ({
    evaluatorId: evaluation.evaluatorId,
    name: evaluation.name,
    kind: evaluation.kind,
    cells: report.prompt.versions.map((version) => {
      const cell = evaluation.versions.find((v) => v.version === version.version);
      return cell ? { passed: cell.passed, checked: cell.checked } : null;
    }),
  }));
}

/** A charted version's values, one per bucket; null where it made no calls. */
export interface VersionLine {
  key: string;
  version: string | null;
  label: string;
  color: string;
  calls: (number | null)[];
  costPerCall: (number | null)[];
  p50: (number | null)[];
}

/** The buckets of the window and a line for each of the most recently used versions. */
export function versionLines(report: PromptReport): { times: number[]; lines: VersionLine[] } {
  const times = bucketStarts(report.from, report.to, report.interval);
  const lines = report.series.slice(0, CHARTED_VERSIONS).map((series, index) => {
    const byStart = new Map(series.points.map((point) => [Date.parse(point.at), point]));
    const at = times.map((start) => byStart.get(start));
    return {
      key: series.version ?? "",
      version: series.version,
      label: versionLabel(series.version),
      color: versionColor(index),
      calls: at.map((point) => point?.calls ?? null),
      costPerCall: at.map((point) => point?.costPerCallUsd ?? null),
      p50: at.map((point) => point?.p50Ms ?? null),
    };
  });

  return { times, lines };
}
