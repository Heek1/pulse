import type { AuditEntry } from "../api/types";
import { AUDIT_GENESIS, auditHash, auditTime, type ChainEntry } from "../audit";

/**
 * The demo workspace's audit log: what its visitor and team did since it was
 * set up, hashed into a chain in the browser exactly as the API does it, so the
 * demo's "Verify the chain" really recomputes every link.
 */

interface DemoEvent {
  at: string;
  /** The visitor, or null for the command line. */
  byVisitor: boolean;
  action: string;
  inProject?: boolean;
  subject?: string;
  /** Plain ASCII, so JSON.stringify writes it as the API's JSON writer does. */
  details: Record<string, string>;
}

const VISITOR = { id: "demo-visitor", login: "visitor" };

const EVENTS: readonly DemoEvent[] = [
  { at: "2026-10-01T09:00:00.000Z", byVisitor: true, action: "organization.created", details: { name: "Demo workspace" } },
  {
    at: "2026-10-01T09:00:00.000Z",
    byVisitor: true,
    action: "project.created",
    inProject: true,
    details: { name: "Support assistant", retentionDays: "14", slug: "support-assistant" },
  },
  {
    at: "2026-10-01T09:02:14.000Z",
    byVisitor: true,
    action: "key.created",
    inProject: true,
    subject: "key-production",
    details: { name: "Production", prefix: "x7k2m4q6ab" },
  },
  {
    at: "2026-10-01T09:05:40.000Z",
    byVisitor: true,
    action: "key.created",
    inProject: true,
    subject: "key-laptop",
    details: { name: "Old laptop", prefix: "h6p4y2z7kf" },
  },
  {
    at: "2026-10-02T10:30:00.000Z",
    byVisitor: false,
    action: "key.created",
    inProject: true,
    subject: "key-staging",
    details: { name: "Staging", prefix: "c3n5w5t2rd" },
  },
  {
    at: "2026-10-08T14:20:00.000Z",
    byVisitor: true,
    action: "member.added",
    subject: "demo-lead",
    details: { login: "support-lead", role: "member" },
  },
  {
    at: "2026-10-09T10:12:00.000Z",
    byVisitor: true,
    action: "alert.created",
    inProject: true,
    subject: "demo-alert-errors",
    details: {
      comparison: "above",
      enabled: "true",
      metric: "error_rate",
      name: "Model errors",
      threshold: "8",
      webhookHost: "hooks.example.com",
      windowMinutes: "10",
    },
  },
  {
    at: "2026-10-09T10:20:00.000Z",
    byVisitor: true,
    action: "alert.created",
    inProject: true,
    subject: "demo-alert-latency",
    details: {
      comparison: "above",
      enabled: "true",
      metric: "p95_latency",
      name: "Slow answers",
      threshold: "12000",
      webhookHost: "oncall.example.org",
      windowMinutes: "15",
    },
  },
  { at: "2026-10-15T11:04:00.000Z", byVisitor: true, action: "project.updated", inProject: true, details: { retentionDays: "30" } },
  {
    at: "2026-10-21T08:30:00.000Z",
    byVisitor: true,
    action: "alert.created",
    inProject: true,
    subject: "demo-alert-traffic",
    details: {
      comparison: "below",
      enabled: "true",
      metric: "calls",
      name: "No traffic",
      threshold: "1",
      webhookHost: "hooks.example.com",
      windowMinutes: "10",
    },
  },
  {
    at: "2026-10-21T14:05:00.000Z",
    byVisitor: true,
    action: "evaluator.created",
    inProject: true,
    subject: "eval-intent-json",
    details: {
      enabled: "true",
      kind: "rule",
      name: "Intent comes back as JSON",
      rule: "json",
      spanName: "classify",
    },
  },
  {
    at: "2026-10-28T11:20:00.000Z",
    byVisitor: true,
    action: "evaluator.created",
    inProject: true,
    subject: "eval-summary-points",
    details: {
      enabled: "true",
      kind: "rule",
      name: "Summaries list three points",
      rule: "matches",
      spanName: "summarize",
      value: "^- .+\\n- .+\\n- .+$",
    },
  },
  {
    at: "2026-11-03T08:10:00.000Z",
    byVisitor: true,
    action: "key.revoked",
    inProject: true,
    subject: "key-laptop",
    details: { name: "Old laptop", prefix: "h6p4y2z7kf" },
  },
  {
    at: "2026-11-03T09:40:00.000Z",
    byVisitor: true,
    action: "evaluator.created",
    inProject: true,
    subject: "eval-no-refund-promises",
    details: {
      enabled: "true",
      kind: "rule",
      name: "No refund promises",
      rule: "not_contains",
      spanName: "draft_answer",
      value: "refund",
    },
  },
  {
    at: "2026-11-03T09:44:00.000Z",
    byVisitor: true,
    action: "evaluator.checked_recent",
    inProject: true,
    subject: "eval-no-refund-promises",
    details: {
      calls: "500",
      name: "No refund promises",
      since: "2026-10-27T09:44:00.0000000Z",
    },
  },
  {
    at: "2026-11-03T09:52:00.000Z",
    byVisitor: true,
    action: "evaluator.created",
    inProject: true,
    subject: "eval-short-replies",
    details: {
      enabled: "true",
      kind: "rule",
      name: "Replies under 180 characters",
      rule: "max_length",
      spanName: "draft_answer",
      value: "180",
    },
  },
  {
    at: "2026-11-18T16:42:00.000Z",
    byVisitor: true,
    action: "member.added",
    subject: "demo-night-shift",
    details: { login: "night-shift", role: "member" },
  },
  {
    at: "2026-11-20T10:05:00.000Z",
    byVisitor: true,
    action: "budget.updated",
    inProject: true,
    details: {
      dailyUsd: "140.00",
      downgrades: "openai/gpt-4.1 to gpt-5-mini; anthropic/claude-sonnet-5-5 to claude-haiku-5-5",
      monthlyUsd: "4500.00",
      policy: "downgrade",
    },
  },
  {
    at: "2026-11-20T10:12:00.000Z",
    byVisitor: true,
    action: "alert.created",
    inProject: true,
    subject: "demo-alert-spend",
    details: {
      comparison: "above",
      enabled: "true",
      metric: "cost",
      name: "Hourly spend",
      threshold: "9",
      webhookHost: "hooks.example.com",
      windowMinutes: "60",
    },
  },
  {
    at: "2026-11-24T15:10:00.000Z",
    byVisitor: true,
    action: "evaluator.created",
    inProject: true,
    subject: "eval-owns-the-problem",
    details: {
      criterion: "Answers politely and owns the problem: it never puts the fault on the customer, their setup or their mailbox.",
      dailyLimit: "150",
      enabled: "true",
      judgeModel: "claude-haiku-5-5",
      judgeProvider: "anthropic",
      kind: "judge",
      name: "Owns the problem",
      samplePercent: "1",
      spanName: "draft_answer",
    },
  },
  {
    at: "2026-11-24T16:02:00.000Z",
    byVisitor: true,
    action: "evaluator.updated",
    inProject: true,
    subject: "eval-summary-points",
    details: {
      enabled: "false",
      name: "Summaries list three points",
    },
  },
  {
    at: "2026-11-24T16:05:00.000Z",
    byVisitor: true,
    action: "alert.updated",
    inProject: true,
    subject: "demo-alert-spend",
    details: { enabled: "false", name: "Hourly spend" },
  },
  {
    at: "2026-11-28T09:15:00.000Z",
    byVisitor: true,
    action: "member.removed",
    subject: "demo-night-shift",
    details: { login: "night-shift" },
  },
];

/** Details as a JSON object with its keys in ordinal order, like the API's. */
function detailsText(details: Record<string, string>): string {
  const keys = Object.keys(details).sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
  return JSON.stringify(Object.fromEntries(keys.map((key) => [key, details[key]])));
}

/** The demo's chain, oldest first. */
export async function buildDemoChain(organizationId: string, projectId: string): Promise<ChainEntry[]> {
  const chain: ChainEntry[] = [];
  let previousHash = AUDIT_GENESIS;
  for (const [i, event] of EVENTS.entries()) {
    const entry: Omit<ChainEntry, "hash"> = {
      organizationId,
      seq: i + 1,
      at: auditTime(event.at),
      actorId: event.byVisitor ? VISITOR.id : null,
      actorLogin: event.byVisitor ? VISITOR.login : null,
      action: event.action,
      projectId: event.inProject ? projectId : null,
      subject: event.subject ?? null,
      details: detailsText(event.details),
      previousHash,
    };
    const hash = await auditHash(entry);
    chain.push({ ...entry, hash });
    previousHash = hash;
  }

  return chain;
}

/** An entry as the API returns it. */
export function auditEntryView(entry: ChainEntry): AuditEntry {
  return {
    seq: entry.seq,
    at: `${entry.at.slice(0, 23)}Z`,
    actor: entry.actorId === null ? null : { id: entry.actorId, login: entry.actorLogin },
    action: entry.action,
    projectId: entry.projectId,
    subject: entry.subject,
    details: JSON.parse(entry.details) as Record<string, string>,
    hash: entry.hash,
  };
}
