import { describe, expect, it } from "vitest";
import type { AuditEntry } from "./api/types";
import {
  AUDIT_GENESIS,
  auditHash,
  auditTime,
  checkWitness,
  describeAuditEntry,
  describeBreak,
  readWitness,
  verifyChain,
  writeWitness,
  type AuditWitness,
  type ChainEntry,
} from "./audit";

const ORG = "0195f5a4-6b1c-7a00-8000-000000000001";

describe("auditHash", () => {
  // The same vectors as tests/Pulse.UnitTests/Core/AuditChainTests.cs: the
  // browser and the API hash an entry to the same bytes.
  it("matches the API's encoding", async () => {
    const first = {
      organizationId: ORG,
      seq: 1,
      at: "2026-12-06T10:15:30.123456Z",
      actorId: "0195f5a4-6b1c-7a00-8000-00000000000a",
      actorLogin: "octocat",
      action: "key.created",
      projectId: "0195f5a4-6b1c-7a00-8000-0000000000b0",
      subject: "0195f5a4-6b1c-7a00-8000-0000000000c0",
      details: '{"name":"production","prefix":"abc123"}',
      previousHash: AUDIT_GENESIS,
    };
    const firstHash = await auditHash(first);
    expect(firstHash).toBe("654a3a67fd575b06b6fb08f3047367faa4269362e6ce24fe19b03805431f1fdf");

    const second = {
      organizationId: ORG,
      seq: 2,
      at: "2026-12-06T10:16:00.000000Z",
      actorId: null,
      actorLogin: null,
      action: "project.created",
      projectId: null,
      subject: null,
      details: '{"name":"Café"}',
      previousHash: firstHash,
    };
    expect(await auditHash(second)).toBe("ae1e2c06dc2cc918975f712120b45aa4c28c52571563656b23a1f658c1450437");
  });

  it("writes times with whole microseconds", () => {
    expect(auditTime("2026-12-06T10:16:00Z")).toBe("2026-12-06T10:16:00.000000Z");
    expect(auditTime("2026-12-06T12:16:00.25+02:00")).toBe("2026-12-06T10:16:00.250000Z");
  });
});

async function chainOf(length: number): Promise<ChainEntry[]> {
  const chain: ChainEntry[] = [];
  let previousHash = AUDIT_GENESIS;
  for (let seq = 1; seq <= length; seq++) {
    const entry = {
      organizationId: ORG,
      seq,
      at: auditTime(new Date(Date.UTC(2026, 11, 6, 10, seq)).toISOString()),
      actorId: "u1",
      actorLogin: "octocat",
      action: "key.created",
      projectId: "p1",
      subject: `k${seq}`,
      details: `{"name":"key ${seq}"}`,
      previousHash,
    };
    const hash = await auditHash(entry);
    chain.push({ ...entry, hash });
    previousHash = hash;
  }

  return chain;
}

const headOf = (entry: ChainEntry | undefined) => (entry === undefined ? null : { seq: entry.seq, hash: entry.hash });

describe("verifyChain", () => {
  it("finds an untouched chain intact, empty or not", async () => {
    const chain = await chainOf(3);

    expect(await verifyChain(chain, headOf(chain[2]))).toEqual({ entries: 3, broken: null });
    expect(await verifyChain([], null)).toEqual({ entries: 0, broken: null });
  });

  it("finds the first broken link, as the API does", async () => {
    const chain = await chainOf(3);
    const head = headOf(chain[2]);
    const changed = [chain[0]!, { ...chain[1]!, details: '{"name":"other"}' }, chain[2]!];
    const rewritten = { ...chain[1]!, actorLogin: "mallory" };
    const relinked = [chain[0]!, { ...rewritten, hash: await auditHash(rewritten) }, chain[2]!];

    expect(await verifyChain(changed, head)).toEqual({ entries: 1, broken: { seq: 2, reason: "changed" } });
    expect(await verifyChain(relinked, head)).toEqual({ entries: 2, broken: { seq: 3, reason: "unlinked" } });
    expect(await verifyChain([chain[0]!, chain[2]!], head)).toEqual({ entries: 1, broken: { seq: 2, reason: "missing" } });
    expect(await verifyChain(chain.slice(0, 2), head)).toEqual({ entries: 2, broken: { seq: 3, reason: "missing" } });
    expect(await verifyChain(chain, headOf(chain[1]))).toEqual({ entries: 3, broken: { seq: 3, reason: "head" } });
    expect(await verifyChain(chain, null)).toEqual({ entries: 3, broken: { seq: 3, reason: "head" } });
  });
});

describe("describeAuditEntry", () => {
  const entry = (action: string, details: Record<string, string> | null, extra: Partial<AuditEntry> = {}): AuditEntry => ({
    seq: 1,
    at: "2026-12-06T10:00:00Z",
    actor: { id: "u1", login: "octocat" },
    action,
    projectId: null,
    subject: null,
    details,
    hash: "0".repeat(64),
    ...extra,
  });
  const names = (id: string) => (id === "p1" ? "Support bot" : undefined);
  const say = (e: AuditEntry) => describeAuditEntry(e, names);

  it("reads each action as a sentence", () => {
    expect(say(entry("organization.created", { name: "Acme" }))).toBe("Created the organisation “Acme”");
    expect(say(entry("organization.renamed", { name: "Acme", previousName: "octocat" }))).toBe(
      "Renamed the organisation from “octocat” to “Acme”",
    );
    expect(say(entry("member.added", { login: "hubot", role: "owner" }))).toBe("Added @hubot as an owner");
    expect(say(entry("member.role_changed", { login: "hubot", role: "member" }))).toBe("Made @hubot a member");
    expect(say(entry("member.removed", { login: "hubot" }, { subject: "u2" }))).toBe("Removed @hubot");
    expect(say(entry("member.removed", { login: "octocat" }, { subject: "u1" }))).toBe("Left the organisation");
    expect(say(entry("project.created", { name: "Support bot", slug: "support-bot", retentionDays: "1" }))).toBe(
      "Created the project “Support bot”, keeping traces for 1 day",
    );
    expect(say(entry("project.deleted", { name: "Old bot", slug: "old-bot" }, { projectId: "gone" }))).toBe(
      "Deleted the project “Old bot” and all of its data",
    );
    expect(say(entry("key.created", { name: "CI", prefix: "abcdefghij" }, { projectId: "p1" }))).toBe(
      "Created the key “CI” (pk_abcdefghij_…) in Support bot",
    );
    expect(say(entry("key.revoked", { name: "CI", prefix: "abcdefghij" }, { projectId: "gone" }))).toBe(
      "Revoked the key “CI” (pk_abcdefghij_…)",
    );
  });

  it("reads budget changes with their limits and policy", () => {
    const budget = (details: Record<string, string> | null, projectId = "p1") =>
      say(entry(details === null ? "budget.removed" : "budget.updated", details, { projectId }));

    expect(budget({ policy: "downgrade", monthlyUsd: "4400.00", dailyUsd: "150.00", downgrades: "openai/gpt-4.1 to gpt-5-mini" })).toBe(
      "Set the budget of Support bot to $4,400 a month and $150 a day, switching to cheaper models once a limit is reached (openai/gpt-4.1 to gpt-5-mini)",
    );
    expect(budget({ policy: "block", dailyUsd: "12.50", downgrades: "3 pairs" }, "gone")).toBe(
      "Set the budget to $12.50 a day, blocking model calls once a limit is reached",
    );
    expect(budget({ policy: "warn", monthlyUsd: "400.00" })).toBe("Set the budget of Support bot to $400 a month, warning once a limit is reached");
    expect(budget(null)).toBe("Removed the budget of Support bot");
  });

  it("reads alert rules with their conditions, and only what changed", () => {
    const alert = (action: string, details: Record<string, string>) => say(entry(action, details, { projectId: "p1" }));
    const created = {
      comparison: "above",
      enabled: "true",
      metric: "error_rate",
      name: "Model errors",
      threshold: "8",
      webhookHost: "hooks.example.com",
      windowMinutes: "10",
    };

    expect(alert("alert.created", created)).toBe(
      "Added the alert “Model errors” in Support bot: error rate above 8% over the last 10 minutes, sent to hooks.example.com",
    );
    expect(alert("alert.created", { ...created, metric: "cost", threshold: "9.5", windowMinutes: "60", enabled: "false" })).toBe(
      "Added the alert “Model errors” in Support bot: cost above $9.50 over the last hour, sent to hooks.example.com, turned off",
    );
    expect(alert("alert.created", { name: "Odd", metric: "tokens" })).toBe("Added the alert “Odd” in Support bot");
    expect(alert("alert.updated", { name: "Hourly spend", enabled: "false" })).toBe("Turned off the alert “Hourly spend” in Support bot");
    expect(alert("alert.updated", { name: "Hourly spend", enabled: "true" })).toBe("Turned on the alert “Hourly spend” in Support bot");
    expect(alert("alert.updated", { name: "Slow answers", threshold: "15000", windowMinutes: "30" })).toBe(
      "Changed the alert “Slow answers” in Support bot: the threshold to 15000 and the window to 30 minutes",
    );
    expect(alert("alert.updated", { name: "Slow", metric: "p95_latency", threshold: "15000", webhookHost: "oncall.example.org", enabled: "false" })).toBe(
      "Changed the alert “Slow” in Support bot: the metric to p95 latency, the threshold to 15,000 ms, the webhook to oncall.example.org and turned it off",
    );
    expect(alert("alert.updated", { ...created, comparison: "below" })).toBe(
      "Changed the alert “Model errors” in Support bot: the condition to error rate below 8% over the last 10 minutes, the webhook to hooks.example.com and turned it on",
    );
    expect(alert("alert.updated", { name: "Errors" })).toBe("Renamed an alert in Support bot to “Errors”");
    expect(alert("alert.removed", { name: "No traffic" })).toBe("Removed the alert “No traffic” in Support bot");
    expect(alert("alert.secret_rotated", { name: "No traffic" })).toBe("Made a new signing secret for the alert “No traffic” in Support bot");
  });

  it("reads evaluators with their rules, and only what changed", () => {
    const evaluator = (action: string, details: Record<string, string>) => say(entry(action, details, { projectId: "p1" }));

    expect(evaluator("evaluator.created", { enabled: "true", kind: "rule", name: "No refunds", rule: "not_contains", spanName: "draft_answer", value: "refund" })).toBe(
      "Added the evaluator “No refunds” in Support bot: reply does not contain “refund”, on draft_answer calls",
    );
    expect(evaluator("evaluator.created", { enabled: "false", kind: "rule", model: "gpt-5", name: "JSON", rule: "json" })).toBe(
      "Added the evaluator “JSON” in Support bot: reply is a JSON object or array, on calls to gpt-5, turned off",
    );
    expect(evaluator("evaluator.created", { name: "Odd", rule: "sentiment" })).toBe("Added the evaluator “Odd” in Support bot");
    expect(evaluator("evaluator.updated", { name: "JSON", enabled: "false" })).toBe("Turned off the evaluator “JSON” in Support bot");
    expect(evaluator("evaluator.updated", { name: "Short", rule: "max_length", value: "1200", model: "" })).toBe(
      "Changed the evaluator “Short” in Support bot: the rule to reply is at most 1,200 characters and checking calls to any model",
    );
    expect(evaluator("evaluator.updated", { name: "Order ids", value: "ORD-\d+", spanName: "reply", enabled: "true" })).toBe(
      "Changed the evaluator “Order ids” in Support bot: the rule's value to “ORD-\d+”, checking only reply calls and turned it on",
    );
    expect(evaluator("evaluator.updated", { name: "JSON", rule: "json", value: "", spanName: "" })).toBe(
      "Changed the evaluator “JSON” in Support bot: the rule to reply is a JSON object or array and checking calls of any name",
    );
    expect(evaluator("evaluator.updated", { name: "Refunds" })).toBe("Renamed an evaluator in Support bot to “Refunds”");
    expect(evaluator("evaluator.removed", { name: "Refunds" })).toBe("Removed the evaluator “Refunds” in Support bot, with its results");
    expect(evaluator("evaluator.checked_recent", { name: "Refunds", calls: "412", since: "2026-12-05T15:30:12.0000000Z" })).toBe(
      "Checked 412 recent calls made since 5 Dec 2026 with the evaluator “Refunds” in Support bot",
    );
    expect(evaluator("evaluator.checked_recent", { name: "Refunds", calls: "1" })).toBe("Checked 1 recent call with the evaluator “Refunds” in Support bot");
  });

  it("reads judges with their model, sample and criterion", () => {
    const evaluator = (action: string, details: Record<string, string>) => say(entry(action, details, { projectId: "p1" }));
    const judge = {
      criterion: "Answers politely, without blaming the customer.",
      dailyLimit: "200",
      enabled: "true",
      judgeModel: "claude-haiku-5-5",
      judgeProvider: "anthropic",
      kind: "judge",
      name: "Polite",
      samplePercent: "10",
      spanName: "draft_answer",
    };

    expect(evaluator("evaluator.created", judge)).toBe(
      "Added the evaluator “Polite” in Support bot: a judge, claude-haiku-5-5 (Anthropic), grading 10% of draft_answer calls, at most 200 a day, on “Answers politely, without blaming the customer.”",
    );
    expect(evaluator("evaluator.created", { ...judge, spanName: "", samplePercent: "100", enabled: "false", criterion: `Is ${"very ".repeat(40)}kind.` })).toMatch(
      /^Added the evaluator “Polite” in Support bot: a judge, claude-haiku-5-5 \(Anthropic\), grading every one of the model calls, at most 200 a day, on “Is (very ){23}v…”, turned off$/,
    );
    expect(evaluator("evaluator.updated", { name: "Polite", judgeProvider: "openai", judgeModel: "gpt-5-mini", samplePercent: "25", dailyLimit: "1" })).toBe(
      "Changed the evaluator “Polite” in Support bot: the judge to gpt-5-mini (OpenAI), grading 25% of calls and at most 1 call a day",
    );
    expect(evaluator("evaluator.updated", { name: "Polite", criterion: "Is kind." })).toBe("Changed the evaluator “Polite” in Support bot: the criterion to “Is kind.”");
    expect(evaluator("evaluator.updated", { name: "Polite", enabled: "true" })).toBe("Turned on the evaluator “Polite” in Support bot");
  });

  it("names only what changed in a project", () => {
    const update = (details: Record<string, string>) => say(entry("project.updated", details, { projectId: "p1" }));

    expect(update({ retentionDays: "90" })).toBe("Set Support bot to keep traces for 90 days");
    expect(update({ name: "Helpdesk" })).toBe("Renamed Support bot to “Helpdesk”");
    expect(update({ name: "Helpdesk", retentionDays: "7" })).toBe(
      "Renamed Support bot to “Helpdesk” and set it to keep traces for 7 days",
    );
  });

  it("reads an export with its window in UTC, its filters and what it left out", () => {
    const exported = (details: Record<string, string>, projectId = "p1") => say(entry("data.exported", details, { projectId }));
    const window = { from: "2026-12-06T09:00:00.0000000Z", to: "2026-12-07T09:00:00.0000000Z" };

    expect(exported({ ...window, content: "true" })).toBe("Exported traces in Support bot from 6 Dec 2026 09:00 to 7 Dec 2026 09:00 UTC");
    expect(exported({ ...window, content: "false", filters: "status=error; model=gpt-5", continued: "true" })).toBe(
      "Exported traces in Support bot from 6 Dec 2026 09:00 to 7 Dec 2026 09:00 UTC, matching status=error; model=gpt-5, without prompts or outputs, continuing an earlier export",
    );
    expect(exported({ content: "true" }, "gone")).toBe("Exported traces");
  });

  it("reads provider keys and replays without any key or prompt", () => {
    const inP1 = { projectId: "p1" };
    expect(say(entry("provider_key.set", { provider: "openai", replaced: "false" }, inP1))).toBe("Added the OpenAI key for Replay in Support bot");
    expect(say(entry("provider_key.set", { provider: "anthropic", replaced: "true" }, inP1))).toBe("Replaced the Anthropic key for Replay in Support bot");
    expect(say(entry("provider_key.removed", { provider: "openai" }, inP1))).toBe("Removed the OpenAI key for Replay in Support bot");
    const run = { traceId: "0193a0b411117000800000000000abcd", spanId: "0000000000000002", provider: "openai", model: "gpt-4.1-mini", maxTokens: "2048" };
    expect(say(entry("replay.run", { ...run, edited: "false" }, inP1))).toBe("Replayed a call in Support bot on gpt-4.1-mini (OpenAI), up to 2,048 tokens");
    expect(say(entry("replay.run", { ...run, provider: "anthropic", model: "claude-haiku-5-5", edited: "true" }, inP1))).toBe(
      "Replayed a call in Support bot on claude-haiku-5-5 (Anthropic) with an edited prompt, up to 2,048 tokens",
    );
  });

  it("reads retried and deleted failed batches", () => {
    const inP1 = { projectId: "p1" };
    expect(say(entry("dead_letters.retried", { count: "1", spans: "7" }, inP1))).toBe("Retried 1 failed batch (7 spans) in Support bot");
    expect(say(entry("dead_letters.retried", { count: "12", spans: "1" }, inP1))).toBe("Retried 12 failed batches (1 span) in Support bot");
    expect(say(entry("dead_letters.deleted", { count: "1" }, inP1))).toBe("Deleted 1 failed batch in Support bot");
    expect(say(entry("dead_letters.deleted", { count: "40", notKept: "1500" }, inP1))).toBe(
      "Deleted 40 failed batches and the count of 1,500 not kept in Support bot",
    );
    expect(say(entry("dead_letters.deleted", { count: "0", notKept: "3" }))).toBe("Reset the count of 3 not kept");
  });

  it("falls back to the action for what it does not know", () => {
    expect(say(entry("budget.paused", { limit: "5" }))).toBe("budget.paused");
    expect(say(entry("member.added", null))).toBe("Added @? as a member");
  });
});

describe("describeBreak", () => {
  it("says what happened at the broken link", () => {
    expect(describeBreak(3, "changed")).toMatch(/^Entry #3 was changed/);
    expect(describeBreak(4, "unlinked")).toMatch(/^Entry #4 no longer points/);
    expect(describeBreak(2, "missing")).toMatch(/^Entry #2 is missing/);
    expect(describeBreak(5, "head")).toMatch(/does not match #5/);
    expect(describeBreak(0, "head")).toMatch(/^The log is empty/);
  });
});

describe("the witness", () => {
  function memory(initial: Record<string, string> = {}) {
    const items = new Map(Object.entries(initial));
    return {
      getItem: (key: string) => items.get(key) ?? null,
      setItem: (key: string, value: string) => void items.set(key, value),
    };
  }

  const witness: AuditWitness = { seq: 2, hash: "a".repeat(64), checkedAt: "2026-12-01T10:00:00Z" };

  it("is kept per organisation", () => {
    const storage = memory();
    writeWitness(storage, "o1", witness);

    expect(readWitness(storage, "o1")).toEqual(witness);
    expect(readWitness(storage, "o2")).toBeNull();
    expect(readWitness(undefined, "o1")).toBeNull();
  });

  it("ignores what is not a witness", () => {
    for (const text of ["{", "null", "[]", '{"seq":0,"hash":"aa","checkedAt":"x"}', '{"seq":2,"hash":"AA","checkedAt":"x"}']) {
      expect(readWitness(memory({ "pulse.audit.witness.o1": text }), "o1")).toBeNull();
    }

    const broken = {
      getItem: () => {
        throw new Error("denied");
      },
      setItem: () => {
        throw new Error("full");
      },
    };
    expect(readWitness(broken, "o1")).toBeNull();
    expect(() => writeWitness(broken, "o1", witness)).not.toThrow();
  });

  it("finds the entry this browser saw, or that history was rewritten", async () => {
    const hashAt = async (seq: number) => (seq === 2 ? "a".repeat(64) : null);
    const other = async () => "b".repeat(64);

    expect(await checkWitness(null, { seq: 5, hash: "c".repeat(64) }, hashAt)).toEqual({ kind: "first" });
    expect(await checkWitness(witness, { seq: 5, hash: "c".repeat(64) }, hashAt)).toEqual({ kind: "kept", witness });
    expect(await checkWitness(witness, { seq: 2, hash: "a".repeat(64) }, other)).toEqual({ kind: "kept", witness });
    expect(await checkWitness(witness, { seq: 5, hash: "c".repeat(64) }, other)).toEqual({
      kind: "rewritten",
      witness,
      hash: "b".repeat(64),
    });
    // A chain that now ends before the entry this browser saw lost it.
    expect(await checkWitness(witness, { seq: 1, hash: "c".repeat(64) }, hashAt)).toEqual({ kind: "rewritten", witness, hash: null });
    expect(await checkWitness(witness, null, hashAt)).toEqual({ kind: "rewritten", witness, hash: null });
  });
});
