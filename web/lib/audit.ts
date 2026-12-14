import { conditionText, formatAlertValue, listText, METRIC_TEXT, windowChoice } from "./alerts";
import { EVAL_RULES, type AlertMetric, type AuditBreakReason, type AuditEntry, type AuditHead, type EvalRule } from "./api/types";
import { ruleText, sampleText, scopeText } from "./evals";
import { formatCost, formatDate, formatWhole, plural } from "./format";
import { providerLabel } from "./replay";

/**
 * The audit log's hash chain as the API computes it (docs/decisions/0024): each
 * entry's hash is SHA-256 over its fields, each written as a 4-byte big-endian
 * length and its UTF-8 bytes (a missing value is the length 0xFFFFFFFF alone),
 * ending with the previous entry's hash. The static demo builds and checks its
 * chain with this; the dashboard reads entries as sentences and remembers the
 * head it last saw intact.
 */

export const AUDIT_VERSION = "pulse.audit.v1";

/** The previous hash of an organisation's first entry. */
export const AUDIT_GENESIS = "0".repeat(64);

/** An entry with every field that is hashed, as stored. */
export interface ChainEntry {
  organizationId: string;
  seq: number;
  /** The time as hashed: yyyy-MM-ddTHH:mm:ss.ffffffZ. */
  at: string;
  actorId: string | null;
  actorLogin: string | null;
  action: string;
  projectId: string | null;
  subject: string | null;
  /** A JSON object of strings, as the exact text that was hashed. */
  details: string;
  previousHash: string;
  hash: string;
}

/** An RFC 3339 time in UTC with milliseconds, written as the chain hashes it. */
export function auditTime(iso: string): string {
  const text = new Date(iso).toISOString();
  return `${text.slice(0, -1)}000Z`;
}

const MISSING = new Uint8Array([0xff, 0xff, 0xff, 0xff]);

function hex(bytes: ArrayBuffer): string {
  return Array.from(new Uint8Array(bytes), (b) => b.toString(16).padStart(2, "0")).join("");
}

/** The hash of an entry, from its fields and the previous entry's hash. */
export async function auditHash(entry: Omit<ChainEntry, "hash">): Promise<string> {
  const encoder = new TextEncoder();
  const parts: Uint8Array[] = [];
  const fields: (string | null)[] = [
    AUDIT_VERSION,
    entry.organizationId,
    String(entry.seq),
    entry.at,
    entry.actorId,
    entry.actorLogin,
    entry.action,
    entry.projectId,
    entry.subject,
    entry.details,
    entry.previousHash,
  ];
  for (const field of fields) {
    if (field === null) {
      parts.push(MISSING);
      continue;
    }

    const bytes = encoder.encode(field);
    const length = new Uint8Array(4);
    new DataView(length.buffer).setUint32(0, bytes.length, false);
    parts.push(length, bytes);
  }

  const data = new Uint8Array(parts.reduce((sum, part) => sum + part.length, 0));
  let offset = 0;
  for (const part of parts) {
    data.set(part, offset);
    offset += part.length;
  }

  return hex(await crypto.subtle.digest("SHA-256", data));
}

/** The first broken link of a chain, as the API reports it. */
export interface ChainBreak {
  seq: number;
  reason: AuditBreakReason;
}

/** Entries found intact before the first broken link, and that link, if any. */
export interface ChainCheck {
  entries: number;
  broken: ChainBreak | null;
}

/**
 * Checks a chain in sequence order against its recorded head, with the same
 * rules as the API's verifier (src/Pulse.Core/Audit/AuditChain.cs).
 */
export async function verifyChain(entries: readonly ChainEntry[], head: AuditHead | null): Promise<ChainCheck> {
  let last = AUDIT_GENESIS;
  let checked = 0;
  for (const entry of entries) {
    const expected = checked + 1;
    if (entry.seq !== expected) {
      return { entries: checked, broken: { seq: expected, reason: "missing" } };
    }

    if (entry.previousHash !== last) {
      return { entries: checked, broken: { seq: entry.seq, reason: "unlinked" } };
    }

    if ((await auditHash(entry)) !== entry.hash) {
      return { entries: checked, broken: { seq: entry.seq, reason: "changed" } };
    }

    last = entry.hash;
    checked = entry.seq;
  }

  const seq = head?.seq ?? 0;
  if (seq > checked) {
    return { entries: checked, broken: { seq: checked + 1, reason: "missing" } };
  }

  if (seq !== checked || (head?.hash ?? AUDIT_GENESIS) !== last) {
    return { entries: checked, broken: { seq: checked, reason: "head" } };
  }

  return { entries: checked, broken: null };
}

// --- Reading entries ------------------------------------------------------------

const days = (value: string | undefined) => (value === "1" ? "1 day" : `${value ?? "?"} days`);
const roleOf = (value: string | undefined) => (value === "owner" ? "an owner" : "a member");
const usd = (value: string) => (Number.isFinite(Number(value)) ? formatCost(Number(value)) : `$${value}`);
const POLICY_PHRASE: Readonly<Record<string, string>> = {
  warn: "warning once a limit is reached",
  downgrade: "switching to cheaper models once a limit is reached",
  block: "blocking model calls once a limit is reached",
};

/** A budget change: "$400 a month and $25 a day, switching to cheaper models … (openai/gpt-4.1 to gpt-4.1-mini)". */
function budgetText(d: Readonly<Record<string, string>>): string {
  const limits = [d.monthlyUsd && `${usd(d.monthlyUsd)} a month`, d.dailyUsd && `${usd(d.dailyUsd)} a day`]
    .filter(Boolean)
    .join(" and ");
  const policy = POLICY_PHRASE[d.policy ?? ""] ?? `with the policy “${d.policy ?? "?"}”`;
  const pairs = d.policy === "downgrade" && d.downgrades ? ` (${d.downgrades})` : "";
  return `${limits || "no limit"}, ${policy}${pairs}`;
}

const isMetric = (value: string | undefined): value is AlertMetric => value !== undefined && Object.hasOwn(METRIC_TEXT, value);
const isComparison = (value: string | undefined): value is "above" | "below" => value === "above" || value === "below";

/** "error rate above 8% over the last 10 minutes" from a rule's details, or null when they do not say. */
function alertCondition(d: Readonly<Record<string, string>>): string | null {
  const threshold = Number(d.threshold);
  const windowMinutes = Number(d.windowMinutes);
  return isMetric(d.metric) && isComparison(d.comparison) && d.threshold !== "" && Number.isFinite(threshold) && Number.isInteger(windowMinutes)
    ? conditionText({ metric: d.metric, comparison: d.comparison, threshold, windowMinutes })
    : null;
}

/** What a change to a rule set, from the details that changed: "the threshold to 10%", "turned it off". */
function isEvalRule(value: string | undefined): value is EvalRule {
  return (EVAL_RULES as readonly string[]).includes(value ?? "");
}

/** A sentence from the evals page, to go mid-sentence. */
function lower(text: string): string {
  return text.charAt(0).toLowerCase() + text.slice(1);
}

/** A judge's criterion, short enough for a sentence. */
function criterionText(criterion: string): string {
  const text = criterion.replace(/\s+/g, " ").trim();
  return `“${text.length <= 120 ? text : `${text.slice(0, 119).trimEnd()}…`}”`;
}

/** A whole number from the details, or null. */
function whole(value: string | undefined): number | null {
  return value !== undefined && /^\d+$/.test(value) ? Number(value) : null;
}

/**
 * What a new evaluator checks: "reply contains “refund”, on draft_answer calls",
 * or for a judge "a judge, claude-haiku-5-5 (Anthropic), grading 10% of
 * draft_answer calls, at most 200 a day, on “Answers politely.”".
 */
function evaluatorCheck(d: Readonly<Record<string, string>>): string | null {
  if (d.kind === "judge" && d.criterion) {
    const by = d.judgeModel ? `${d.judgeModel} (${providerName(d.judgeProvider)})` : providerName(d.judgeProvider);
    const sample = lower(sampleText(d.spanName || null, d.model || null, whole(d.samplePercent), whole(d.dailyLimit)));
    return `a judge, ${by}, grading ${sample}, on ${criterionText(d.criterion)}`;
  }

  if (!isEvalRule(d.rule)) {
    return null;
  }

  return `${lower(ruleText(d.rule, d.value ?? null))}, on ${lower(scopeText(d.spanName || null, d.model || null))}`;
}

/** What an evaluator's update changed; an empty value was cleared. */
function evaluatorChanges(d: Readonly<Record<string, string>>): string[] {
  const changes: string[] = [];
  if (isEvalRule(d.rule)) {
    changes.push(`the rule to ${lower(ruleText(d.rule, d.value || null))}`);
  } else if (d.value !== undefined) {
    changes.push(d.value === "" ? "cleared the rule's value" : `the rule's value to “${d.value}”`);
  }

  if (d.criterion) {
    changes.push(`the criterion to ${criterionText(d.criterion)}`);
  }

  if (d.judgeModel) {
    changes.push(`the judge to ${d.judgeModel}${d.judgeProvider ? ` (${providerName(d.judgeProvider)})` : ""}`);
  } else if (d.judgeProvider) {
    changes.push(`the judge's provider to ${providerName(d.judgeProvider)}`);
  }

  const percent = whole(d.samplePercent);
  if (percent !== null) {
    changes.push(`grading ${percent}% of calls`);
  }

  const limit = whole(d.dailyLimit);
  if (limit !== null) {
    changes.push(`at most ${plural(limit, "call")} a day`);
  }

  if (d.spanName !== undefined) {
    changes.push(d.spanName === "" ? "checking calls of any name" : `checking only ${d.spanName} calls`);
  }

  if (d.model !== undefined) {
    changes.push(d.model === "" ? "checking calls to any model" : `checking only calls to ${d.model}`);
  }

  if (d.enabled !== undefined) {
    changes.push(`turned it ${d.enabled === "true" ? "on" : "off"}`);
  }

  return changes;
}

function alertChanges(d: Readonly<Record<string, string>>): string[] {
  const condition = alertCondition(d);
  const changes: string[] = [];
  if (condition !== null) {
    changes.push(`the condition to ${condition}`);
  } else {
    if (isMetric(d.metric)) {
      changes.push(`the metric to ${METRIC_TEXT[d.metric].noun}`);
    }

    if (isComparison(d.comparison)) {
      changes.push(`the comparison to ${d.comparison}`);
    }

    if (d.threshold !== undefined) {
      const value = Number(d.threshold);
      changes.push(`the threshold to ${isMetric(d.metric) && Number.isFinite(value) ? formatAlertValue(d.metric, value) : d.threshold}`);
    }

    if (d.windowMinutes !== undefined && Number.isInteger(Number(d.windowMinutes))) {
      changes.push(`the window to ${windowChoice(Number(d.windowMinutes))}`);
    }
  }

  if (d.webhookHost !== undefined) {
    changes.push(`the webhook to ${d.webhookHost}`);
  }

  if (d.enabled !== undefined) {
    changes.push(`turned it ${d.enabled === "true" ? "on" : "off"}`);
  }

  return changes;
}

/** A moment of an export's window to the minute, in UTC: "6 Dec 2026 09:00". */
function exportTime(iso: string | undefined): string | null {
  if (iso === undefined || !Number.isFinite(Date.parse(iso))) {
    return null;
  }

  const time = new Date(iso).toISOString().slice(11, 16);
  return `${formatDate(iso, undefined, "UTC")} ${time}`;
}

/** "Exported traces in Support bot from 6 Dec 2026 09:00 to 7 Dec 2026 09:00 UTC, matching status=error, without prompts or outputs". */
function exportText(d: Readonly<Record<string, string>>, inProject: string): string {
  const from = exportTime(d.from);
  const to = exportTime(d.to);
  const parts = [`Exported traces${inProject}${from !== null && to !== null ? ` from ${from} to ${to} UTC` : ""}`];
  if (d.filters) {
    parts.push(`matching ${d.filters}`);
  }

  if (d.content === "false") {
    parts.push("without prompts or outputs");
  }

  if (d.continued === "true") {
    parts.push("continuing an earlier export");
  }

  return parts.join(", ");
}

function providerName(provider: string | undefined): string {
  return provider === undefined ? "provider" : providerLabel(provider);
}

/** What an entry did, in a sentence; `projectName` names projects the reader can see. */
export function describeAuditEntry(entry: AuditEntry, projectName: (id: string) => string | undefined): string {
  const d = entry.details ?? {};
  const project = entry.projectId === null ? undefined : projectName(entry.projectId);
  const inProject = project === undefined ? "" : ` in ${project}`;
  const key = `the key “${d.name ?? "unnamed"}”${d.prefix ? ` (pk_${d.prefix}_…)` : ""}`;
  const alert = `“${d.name ?? "unnamed"}”`;

  switch (entry.action) {
    case "organization.created":
      return `Created the organisation “${d.name ?? ""}”`;
    case "organization.renamed":
      return `Renamed the organisation from “${d.previousName ?? ""}” to “${d.name ?? ""}”`;
    case "member.added":
      return `Added @${d.login ?? "?"} as ${roleOf(d.role)}`;
    case "member.role_changed":
      return `Made @${d.login ?? "?"} ${roleOf(d.role)}`;
    case "member.removed":
      return entry.actor !== null && entry.actor.id === entry.subject
        ? "Left the organisation"
        : `Removed @${d.login ?? "?"}`;
    case "project.created":
      return `Created the project “${d.name ?? ""}”, keeping traces for ${days(d.retentionDays)}`;
    case "project.updated": {
      const what = project ?? "the project";
      if (d.name !== undefined && d.retentionDays !== undefined) {
        return `Renamed ${what} to “${d.name}” and set it to keep traces for ${days(d.retentionDays)}`;
      }

      return d.name !== undefined
        ? `Renamed ${what} to “${d.name}”`
        : `Set ${what} to keep traces for ${days(d.retentionDays)}`;
    }
    case "project.deleted":
      return `Deleted the project “${d.name ?? d.slug ?? ""}” and all of its data`;
    case "key.created":
      return `Created ${key}${inProject}`;
    case "key.revoked":
      return `Revoked ${key}${inProject}`;
    case "budget.updated":
      return `Set the budget${project === undefined ? "" : ` of ${project}`} to ${budgetText(d)}`;
    case "budget.removed":
      return `Removed the budget${project === undefined ? "" : ` of ${project}`}`;
    case "alert.created": {
      const condition = alertCondition(d);
      const host = d.webhookHost ? `, sent to ${d.webhookHost}` : "";
      const off = d.enabled === "false" ? ", turned off" : "";
      return `Added the alert ${alert}${inProject}${condition === null ? "" : `: ${condition}${host}${off}`}`;
    }
    case "alert.updated": {
      const changes = alertChanges(d);
      if (changes.length === 1 && d.enabled !== undefined) {
        return `Turned ${d.enabled === "true" ? "on" : "off"} the alert ${alert}${inProject}`;
      }

      return changes.length === 0 ? `Renamed an alert${inProject} to “${d.name ?? ""}”` : `Changed the alert ${alert}${inProject}: ${listText(changes)}`;
    }
    case "alert.removed":
      return `Removed the alert ${alert}${inProject}`;
    case "alert.secret_rotated":
      return `Made a new signing secret for the alert ${alert}${inProject}`;
    case "evaluator.created": {
      const check = evaluatorCheck(d);
      const off = d.enabled === "false" ? ", turned off" : "";
      return `Added the evaluator ${alert}${inProject}${check === null ? "" : `: ${check}${off}`}`;
    }
    case "evaluator.updated": {
      const changes = evaluatorChanges(d);
      if (changes.length === 1 && d.enabled !== undefined) {
        return `Turned ${d.enabled === "true" ? "on" : "off"} the evaluator ${alert}${inProject}`;
      }

      return changes.length === 0
        ? `Renamed an evaluator${inProject} to “${d.name ?? ""}”`
        : `Changed the evaluator ${alert}${inProject}: ${listText(changes)}`;
    }
    case "evaluator.removed":
      return `Removed the evaluator ${alert}${inProject}, with its results`;
    case "evaluator.checked_recent": {
      const since = d.since && !Number.isNaN(Date.parse(d.since)) ? ` made since ${formatDate(d.since, undefined, "UTC")}` : "";
      return `Checked ${plural(Number(d.calls ?? 0), "recent call")}${since} with the evaluator ${alert}${inProject}`;
    }
    case "data.exported":
      return exportText(d, inProject);
    case "provider_key.set":
      return `${d.replaced === "true" ? "Replaced" : "Added"} the ${providerName(d.provider)} key for Replay${inProject}`;
    case "provider_key.removed":
      return `Removed the ${providerName(d.provider)} key for Replay${inProject}`;
    case "dead_letters.retried": {
      const spans = d.spans === undefined ? "" : ` (${plural(Number(d.spans), "span")})`;
      return `Retried ${plural(Number(d.count ?? 0), "failed batch", "failed batches")}${spans}${inProject}`;
    }
    case "dead_letters.deleted": {
      const count = Number(d.count ?? 0);
      const notKept = d.notKept === undefined ? "" : `the count of ${formatWhole(Number(d.notKept))} not kept`;
      if (count === 0) {
        return `Reset ${notKept || "the count of failed batches not kept"}${inProject}`;
      }

      return `Deleted ${plural(count, "failed batch", "failed batches")}${notKept === "" ? "" : ` and ${notKept}`}${inProject}`;
    }
    case "replay.run": {
      const limit = d.maxTokens ? `, up to ${Number(d.maxTokens).toLocaleString("en-US")} tokens` : "";
      const edited = d.edited === "true" ? " with an edited prompt" : "";
      return `Replayed a call${inProject} on ${d.model ?? "a model"} (${providerName(d.provider)})${edited}${limit}`;
    }
    default:
      return entry.action;
  }
}

/** Why a chain is broken, in a sentence about entry `seq`. */
export function describeBreak(seq: number, reason: AuditBreakReason): string {
  switch (reason) {
    case "changed":
      return `Entry #${seq} was changed after it was written: its content no longer matches its hash.`;
    case "unlinked":
      return `Entry #${seq} no longer points to the entry before it: that entry was rewritten, or entries were reordered.`;
    case "missing":
      return `Entry #${seq} is missing: it was removed from the log.`;
    case "head":
      return seq === 0
        ? "The log is empty, but a newest entry is on record: entries were removed."
        : `The record of the newest entry does not match #${seq}: entries were removed or replaced.`;
  }
}

// --- The head this browser last saw ---------------------------------------------

/** The newest entry of an intact chain, as this browser saw it. */
export interface AuditWitness {
  seq: number;
  hash: string;
  checkedAt: string;
}

export type WitnessCheck =
  /** This browser had not checked the chain before. */
  | { kind: "first" }
  /** The entry this browser saw last time is still there, unchanged. */
  | { kind: "kept"; witness: AuditWitness }
  /** The chain no longer has that entry as it was: history was rewritten. */
  | { kind: "rewritten"; witness: AuditWitness; hash: string | null };

const witnessKey = (organizationId: string) => `pulse.audit.witness.${organizationId}`;

type WitnessStorage = Pick<Storage, "getItem" | "setItem">;

/** The witness stored for an organisation, if there is a readable one. */
export function readWitness(storage: WitnessStorage | undefined, organizationId: string): AuditWitness | null {
  try {
    const value: unknown = JSON.parse(storage?.getItem(witnessKey(organizationId)) ?? "null");
    if (typeof value !== "object" || value === null) {
      return null;
    }

    const { seq, hash, checkedAt } = value as Partial<Record<keyof AuditWitness, unknown>>;
    if (
      typeof seq === "number" &&
      Number.isSafeInteger(seq) &&
      seq >= 1 &&
      typeof hash === "string" &&
      /^[0-9a-f]{64}$/.test(hash) &&
      typeof checkedAt === "string"
    ) {
      return { seq, hash, checkedAt };
    }
  } catch {
    // Unreadable storage or text is the same as no witness.
  }

  return null;
}

/** Stores the witness; a browser that keeps nothing simply checks without one. */
export function writeWitness(storage: WitnessStorage | undefined, organizationId: string, witness: AuditWitness): void {
  try {
    storage?.setItem(witnessKey(organizationId), JSON.stringify(witness));
  } catch {
    // Storage is full or turned off.
  }
}

/**
 * Compares an intact chain with the entry this browser saw last time. A chain
 * rewritten from that entry back, with every hash recomputed, is still intact
 * on its own; only a copy of an earlier hash shows the rewrite.
 */
export async function checkWitness(
  witness: AuditWitness | null,
  head: AuditHead | null,
  hashAt: (seq: number) => Promise<string | null>,
): Promise<WitnessCheck> {
  if (witness === null) {
    return { kind: "first" };
  }

  const hash =
    head === null || witness.seq > head.seq ? null : witness.seq === head.seq ? head.hash : await hashAt(witness.seq);
  return hash === witness.hash ? { kind: "kept", witness } : { kind: "rewritten", witness, hash };
}
