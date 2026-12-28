import { readFileSync } from "node:fs";
import { describe, expect, it, vi } from "vitest";
import {
  BUDGET_USD,
  cacheAttributes,
  CACHED_PROMPTS,
  cacheSavedUsd,
  costUsd,
  DAY_MS,
  decodeSessionRef,
  decodeTraceId,
  DOWNGRADES,
  feedbackOf,
  findTrace,
  firstTokenAttributes,
  guardedAt,
  HOUR_MS,
  incidentsOn,
  releaseOn,
  ingestSpans,
  isBrief,
  maskedCounts,
  maskedTicket,
  MAX_RATING_DELAY_MS,
  MINUTE_MS,
  PRICES,
  ratePerMinute,
  REDACT_FAILED,
  redactFails,
  ROLLOUT_MS,
  rolloutOf,
  SESSION_MINUTES,
  spanIdOf,
  stepCost,
  stepContent,
  supportReplyVersion,
  TICKETS,
  traceIdOf,
  tracesInMinute,
  type TracePlan,
} from "./simulator";

/** Wednesday 2 December 2026, 00:00 UTC, in minutes. */
const DAY = Date.UTC(2026, 11, 2) / MINUTE_MS;

function plansIn(fromMinute: number, minutes: number): TracePlan[] {
  return Array.from({ length: minutes }, (_, i) => tracesInMinute(fromMinute + i)).flat();
}

const llmCalls = (plans: TracePlan[]) => plans.flatMap((plan) => plan.steps.filter((step) => step.kind === "llm"));

describe("sessions", () => {
  it("name a user's chat traces of one stretch, and the stretch can be read back", () => {
    const first = Math.ceil(DAY / SESSION_MINUTES);
    const byRef = new Map<string, Set<string>>();
    for (const plan of plansIn(first * SESSION_MINUTES, 2 * SESSION_MINUTES)) {
      if (plan.sessionRef === null) {
        continue;
      }

      const stretch = Math.floor(plan.minute / SESSION_MINUTES);
      expect(plan.sessionRef).toMatch(/^sess_[0-9a-z]{7}$/);
      expect(decodeSessionRef(plan.sessionRef)).toEqual({ stretch, userRef: plan.userRef });
      byRef.set(plan.sessionRef, (byRef.get(plan.sessionRef) ?? new Set()).add(`${stretch} ${plan.userRef}`));
    }

    expect(byRef.size).toBeGreaterThan(200);
    expect([...byRef.values()].every((sources) => sources.size === 1)).toBe(true);
  });

  it("does not read refs the demo never made", () => {
    for (const ref of ["", "chat-1", "sess_", "sess_zzzzzzz", "sess_1mfa7f", "SESS_1mfa7fk"]) {
      expect(decodeSessionRef(ref)).toBeNull();
    }
  });
});

describe("the simulator", () => {
  it("makes the same traffic every time, in a fresh module too", async () => {
    const first = JSON.stringify(plansIn(DAY + 600, 5));
    vi.resetModules();
    const fresh = await import("./simulator");
    const again = JSON.stringify(Array.from({ length: 5 }, (_, i) => fresh.tracesInMinute(DAY + 600 + i)).flat());

    expect(again).toBe(first);
    expect(first.length).toBeGreaterThan(1000);
  });

  it("starts each minute's traces in that minute, in start order", () => {
    for (let minute = DAY; minute < DAY + 30; minute++) {
      const plans = tracesInMinute(minute);
      expect(plans.length).toBeGreaterThan(0);
      plans.forEach((plan, index) => {
        expect(plan.index).toBe(index);
        expect(Math.floor(plan.startMs / MINUTE_MS)).toBe(minute);
        if (index > 0) {
          expect(plan.startMs).toBeGreaterThanOrEqual(plans[index - 1]!.startMs);
        }
      });
    }
  });

  it("reads a trace's minute and position back from its id", () => {
    const plans = plansIn(DAY + 840, 60);
    const ids = new Set(plans.map(traceIdOf));

    expect(ids.size).toBe(plans.length);
    for (const plan of plans) {
      const id = traceIdOf(plan);
      expect(id).toMatch(/^[0-9a-f]{32}$/);
      expect(decodeTraceId(id)).toEqual({ minute: plan.minute, index: plan.index });
      expect(findTrace(id)).toBe(plan);
    }
  });

  it("does not recognise ids it did not make", () => {
    const id = traceIdOf(tracesInMinute(DAY)[0]!);
    const changed = (id[0] === "0" ? "1" : "0") + id.slice(1);

    expect(decodeTraceId(changed)).toBeNull();
    expect(decodeTraceId("4bf92f3577b34da6a3ce929d0e0e4736")).toBeNull();
    expect(decodeTraceId(id.toUpperCase())).toBeNull();
    expect(decodeTraceId("not a trace id")).toBeNull();
    expect(findTrace(`${id.slice(0, 20)}ff${id.slice(22)}`)).toBeNull();
  });

  it("builds well-formed span trees", () => {
    for (const plan of plansIn(DAY + 900, 20)) {
      const [root, ...rest] = plan.steps;
      expect(root!.parent).toBe(-1);
      expect(root!.offsetMs).toBe(0);
      expect(root!.durationMs).toBe(plan.durationMs);
      expect(new Set(plan.steps.map((_, i) => spanIdOf(plan, i))).size).toBe(plan.steps.length);

      rest.forEach((step, i) => {
        const parent = plan.steps[step.parent]!;
        expect(step.parent).toBeGreaterThanOrEqual(0);
        expect(step.parent).toBeLessThan(i + 1);
        expect(step.offsetMs).toBeGreaterThanOrEqual(parent.offsetMs);
        expect(step.offsetMs + step.durationMs).toBeLessThanOrEqual(parent.offsetMs + parent.durationMs);
        expect(step.durationMs).toBeGreaterThan(0);
      });

      for (const step of plan.steps) {
        expect(step.status === "error").toBe(step.errorMessage !== null);
        if (step.kind === "llm") {
          expect(PRICES[step.model!]?.provider).toBe(step.provider);
          expect(step.inputTokens).toBeGreaterThanOrEqual(0);
          expect(step.outputTokens).toBeGreaterThanOrEqual(0);
        } else {
          expect([step.provider, step.model, step.inputTokens, step.outputTokens]).toEqual([null, null, null, null]);
        }
      }
    }
  });

  it("prices calls as the seed price list does", () => {
    const seed = JSON.parse(readFileSync(new URL("../../../src/Pulse.Data/Seed/model-prices.json", import.meta.url), "utf8")) as {
      asOf: string;
      prices: {
        provider: string;
        model: string;
        validFrom: string;
        inputPerMTok: number;
        outputPerMTok: number;
        cacheReadPerMTok?: number;
        cacheWritePerMTok?: number;
      }[];
    };

    for (const [model, price] of Object.entries(PRICES)) {
      const row = seed.prices.filter((p) => p.model === model && p.validFrom <= seed.asOf).at(-1);
      expect(row, model).toMatchObject({ provider: price.provider, inputPerMTok: price.input, outputPerMTok: price.output });
      expect([row?.cacheReadPerMTok ?? null, row?.cacheWritePerMTok ?? null], model).toEqual([price.cacheRead, price.cacheWrite]);
    }

    expect(costUsd("gpt-4.1", 1_000, 500)).toBeCloseTo((1_000 * 2 + 500 * 8) / 1e6, 10);
    // 800 of the input read from the cache at $0.50, and 100 written at the input price (no write price).
    expect(costUsd("gpt-4.1", 1_000, 500, 800, 100)).toBeCloseTo((100 * 2 + 800 * 0.5 + 100 * 2 + 500 * 8) / 1e6, 10);
    expect(costUsd("unknown-model", 1_000, 500)).toBe(0);
  });

  it("streams the calls whose answer a person reads, with a first token inside the call", () => {
    const calls = plansIn(DAY + 12 * 60, 300)
      .flatMap((plan) => plan.steps)
      .filter((step) => step.kind === "llm" && step.status === "ok");
    const streamed = calls.filter((step) => step.firstTokenMs !== null);

    expect(new Set(streamed.map((step) => step.name))).toEqual(new Set(["draft_answer", "final_answer", "reply", "translate"]));
    expect(streamed.every((step) => step.firstTokenMs! > 0 && step.firstTokenMs! < step.durationMs)).toBe(true);
    expect(firstTokenAttributes(streamed[0]!)).toEqual({ "pulse.time_to_first_token_ms": streamed[0]!.firstTokenMs });
    expect(firstTokenAttributes(calls.find((step) => step.name === "classify")!)).toEqual({});
  });

  it("reads the cached system prompt in most calls that send one, and writes it when it has expired", () => {
    const calls = llmCalls(plansIn(DAY + 600, 120)).filter((step) => step.status === "ok");
    const cached = calls.filter((step) => CACHED_PROMPTS[step.name] !== undefined);
    const misses = cached.filter((step) => (step.cacheWriteTokens ?? 0) > 0);

    expect(cached.length).toBeGreaterThan(500);
    for (const step of cached) {
      expect(step.cacheReadTokens! + step.cacheWriteTokens!).toBe(CACHED_PROMPTS[step.name]!.tokens);
      expect(step.inputTokens).toBeGreaterThan(CACHED_PROMPTS[step.name]!.tokens);
    }

    expect(misses.length / cached.length).toBeGreaterThan(0.04);
    expect(misses.length / cached.length).toBeLessThan(0.16);
    expect(calls.filter((step) => CACHED_PROMPTS[step.name] === undefined).every((step) => step.cacheReadTokens === null)).toBe(true);

    // A read saves its tokens' price less the cache price; a write costs the difference more.
    const read = cached.find((step) => step.model === "claude-sonnet-5-5" && step.cacheReadTokens! > 0)!;
    expect(cacheSavedUsd(read)).toBeCloseTo((1_400 * (2 - 0.1)) / 1e6, 10);
    expect(stepCost(read)).toBeCloseTo(costUsd(read.model!, read.inputTokens!, read.outputTokens!) - cacheSavedUsd(read)!, 10);
    expect(cacheAttributes(read)).toEqual({
      "gen_ai.usage.cache_read.input_tokens": 1_400,
      "gen_ai.usage.cache_creation.input_tokens": 0,
    });
  });

  it("is busier in the afternoon than at night, and on weekdays than at weekends", () => {
    const at = (day: number, hour: number) => ratePerMinute(day + hour * 60);

    expect(at(DAY, 14.5)).toBeGreaterThan(at(DAY, 3) * 1.6);
    expect(at(DAY + 3 * 1440, 14.5)).toBeLessThan(at(DAY, 14.5) * 0.8); // Saturday
    expect(plansIn(DAY + 14 * 60, 60).length).toBeGreaterThan(plansIn(DAY + 3 * 60, 60).length * 1.4);
  });

  it("ships one bug a day, never the same twice while the first is kept", () => {
    const today = Math.floor(Date.UTC(2026, 11, 2) / DAY_MS);
    const releases = Array.from({ length: 31 }, (_, i) => releaseOn(today - i));
    expect(new Set(releases.map((r) => `${r.step}.${r.field}`)).size).toBe(31);
    for (const [i, release] of releases.entries()) {
      expect(release.startMinute).toBeGreaterThanOrEqual((today - i) * 1440 + 12 * 60);
      expect(release.endMinute).toBeGreaterThan(release.startMinute);
      expect(release.endMinute).toBeLessThan((today - i + 1) * 1440);
    }
  });

  it("has two incidents a day that show in the traffic", () => {
    const day = DAY / 1440;
    const [errors, slow] = incidentsOn(day);

    expect(errors).toMatchObject({ effect: "errors" });
    expect(slow).toMatchObject({ effect: "slow" });
    expect(incidentsOn(day)).toBe(incidentsOn(day));

    const callsOf = (from: number, to: number, provider: string) =>
      llmCalls(plansIn(from, to - from)).filter((step) => step.provider === provider);
    const during = callsOf(errors!.startMinute, errors!.endMinute, errors!.provider);
    const failed = during.filter((step) => step.status === "error").length / during.length;
    expect(failed).toBeGreaterThan(0.15);

    const quiet = DAY + 1440 - 120;
    const normal = callsOf(quiet, quiet + 60, errors!.provider);
    expect(normal.filter((step) => step.status === "error").length / normal.length).toBeLessThan(0.05);

    const median = (values: number[]) => values.sort((a, b) => a - b)[Math.floor(values.length / 2)]!;
    const slowCalls = callsOf(slow!.startMinute, slow!.endMinute, slow!.provider);
    const before = callsOf(slow!.startMinute - 60, slow!.startMinute - 5, slow!.provider);
    const sameModel = (steps: typeof slowCalls) => steps.filter((s) => s.model === slowCalls[0]!.model && s.status === "ok");
    expect(median(sameModel(slowCalls).map((s) => s.durationMs))).toBeGreaterThan(
      1.8 * median(sameModel(before).map((s) => s.durationMs)),
    );
  });

  it("fails some traces, a few of them slowly", () => {
    const plans = plansIn(DAY + 12 * 60, 180);
    const failed = plans.filter((plan) => plan.steps.some((step) => step.status === "error"));

    expect(failed.length / plans.length).toBeGreaterThan(0.003);
    expect(failed.length / plans.length).toBeLessThan(0.08);
    expect(llmCalls(plansIn(DAY, 1440)).some((step) => step.durationMs >= 30_000)).toBe(true);
  });

  it("reaches the daily budget on weekdays and ends the month under its own", () => {
    let week = 0;
    const daily: number[] = [];
    for (let day = 0; day < 7; day++) {
      const cost = llmCalls(plansIn(DAY + day * 1440, 1440)).reduce(
        (sum, step) => sum + stepCost(step),
        0,
      );
      daily.push(cost);
      week += cost;
    }

    // Wednesday to Tuesday: five weekdays over the daily limit, a weekend well under it.
    expect(daily.filter((cost) => cost >= BUDGET_USD.daily)).toHaveLength(5);
    expect(daily[3]! / BUDGET_USD.daily).toBeLessThan(0.85);
    const month = (week / 7) * 31;
    expect(month / BUDGET_USD.monthly).toBeGreaterThan(0.85);
    expect(month / BUDGET_USD.monthly).toBeLessThan(0.97);
  });

  it("downgrades calls from the minute after the day's budget is used up", () => {
    let spent = 0;
    let reachedAt: number | null = null;
    for (let minute = DAY; reachedAt === null && minute < DAY + 1440; minute++) {
      expect(guardedAt(minute)).toBe(false);
      for (const step of llmCalls(tracesInMinute(minute))) {
        expect(step.guard).toBeNull();
        spent += stepCost(step);
      }

      if (spent >= BUDGET_USD.daily) {
        reachedAt = minute;
      }
    }

    // A busy Wednesday reaches $140 in the evening (UTC).
    expect(reachedAt).not.toBeNull();
    expect((reachedAt! - DAY) / 60).toBeGreaterThan(18);
    expect((reachedAt! - DAY) / 60).toBeLessThan(22);

    const evening = llmCalls(plansIn(reachedAt! + 1, 60));
    expect(evening.every((step) => step.guard !== null)).toBe(true);
    expect(evening.some((step) => step.model === "claude-sonnet-5-5" || step.model === "gpt-4.1")).toBe(false);
    const downgraded = evening.filter((step) => step.guard!.action === "downgrade");
    expect(downgraded.length).toBeGreaterThan(0);
    for (const step of downgraded) {
      expect(step.model).toBe(DOWNGRADES[step.guard!.requestedModel!]);
    }

    expect(evening.filter((step) => step.guard!.action === "warn").every((step) => !(step.model! in DOWNGRADES))).toBe(true);

    // Midnight starts a new day under the limit again.
    expect(guardedAt(DAY + 1440 - 1)).toBe(true);
    expect(guardedAt(DAY + 1440)).toBe(false);
    expect(llmCalls(tracesInMinute(DAY + 1440)).every((step) => step.guard === null)).toBe(true);
  });

  it("puts what the guard did on the span, as the SDK does", () => {
    const plan = plansIn(DAY + 23 * 60, 10).find((p) => p.steps.some((step) => step.guard?.action === "downgrade"))!;
    const index = plan.steps.findIndex((step) => step.guard?.action === "downgrade");
    const step = plan.steps[index]!;

    expect(stepContent(plan, index).attributes).toMatchObject({
      "pulse.guard.action": "downgrade",
      "pulse.guard.reason": "exceeded",
      "pulse.guard.period": "day",
      "pulse.guard.requested_model": step.guard!.requestedModel!,
    });
    expect(ingestSpans(plan)[index]!.attributes).toMatchObject({ "pulse.guard.action": "downgrade" });
    expect(ingestSpans(plan)[index]!.model).toBe(step.model);
  });
});

describe("prompt versions", () => {
  const replies = (plans: TracePlan[]) =>
    plans.flatMap((plan) =>
      plan.steps.flatMap((step, index) => (step.name === "draft_answer" && step.status === "ok" && step.guard === null ? [{ plan, step, index }] : [])),
    );
  const mean = (values: number[]) => values.reduce((sum, value) => sum + value, 0) / values.length;

  it("rolls out a new support_reply version every Tuesday at 14:00 UTC, to a growing share of traces for six hours", () => {
    const start = rolloutOf(10);
    expect(new Date(start).toISOString()).toBe("2026-12-01T14:00:00.000Z");
    expect(supportReplyVersion(start - 1, 0)).toBe(9);
    expect(supportReplyVersion(start, 0.01)).toBe(9);
    expect(supportReplyVersion(start + ROLLOUT_MS / 2, 0.4)).toBe(10);
    expect(supportReplyVersion(start + ROLLOUT_MS / 2, 0.6)).toBe(9);
    expect(supportReplyVersion(start + ROLLOUT_MS, 0.99)).toBe(10);
    expect(supportReplyVersion(rolloutOf(11) - 1, 0.99)).toBe(10);

    const versionsIn = (from: number) =>
      new Set(replies(plansIn(from / MINUTE_MS, 60)).map(({ step }) => step.prompt!.version));
    expect(versionsIn(start + HOUR_MS)).toEqual(new Set(["9", "10"]));
    // The next morning, before Budget Guard marks the calls of a busy day.
    expect(versionsIn(start + 18 * HOUR_MS)).toEqual(new Set(["10"]));
  });

  it("marks model calls with their prompt, as the SDKs do", () => {
    const plans = plansIn(DAY + 9 * 60, 20);
    const attributesOf = (name: string) => {
      const plan = plans.find((p) => p.steps.some((step) => step.name === name && step.status === "ok"))!;
      const index = plan.steps.findIndex((step) => step.name === name && step.status === "ok");
      expect(ingestSpans(plan)[index]!.attributes).toEqual(stepContent(plan, index).attributes);
      return stepContent(plan, index).attributes;
    };

    expect(attributesOf("draft_answer")).toMatchObject({ "gen_ai.prompt.name": "support_reply", "gen_ai.prompt.version": "10" });
    expect(attributesOf("classify")).toMatchObject({ "gen_ai.prompt.name": "classify_ticket", "gen_ai.prompt.version": "3" });
    expect(attributesOf("summarize")).toMatchObject({ "gen_ai.prompt.name": "summarize_thread" });
    expect(attributesOf("summarize")).not.toHaveProperty("gen_ai.prompt.version");
    expect(attributesOf("rank_titles")).not.toHaveProperty("gen_ai.prompt.name");
    expect(plans.flatMap((plan) => plan.steps).filter((step) => step.kind !== "llm").every((step) => step.prompt === null)).toBe(true);
  });

  it("has brief versions reply in under 160 characters and sooner, for about the same cost", () => {
    // Wednesday mornings a week apart, before the daily budget is near: version 9, then the brief version 10.
    const full = replies(plansIn(DAY - 7 * 24 * 60 + 8 * 60, 120));
    const brief = replies(plansIn(DAY + 8 * 60, 120));
    expect(full.every(({ step }) => step.prompt!.version === "9" && !isBrief(step.prompt))).toBe(true);
    expect(brief.every(({ step }) => step.prompt!.version === "10" && isBrief(step.prompt))).toBe(true);

    const replyLength = ({ plan, index }: { plan: TracePlan; index: number }) =>
      (stepContent(plan, index).output as { content: string }).content.length;
    expect(Math.max(...brief.map(replyLength))).toBeLessThan(160);
    expect(Math.max(...full.map(replyLength))).toBeGreaterThan(180);
    expect(mean(brief.map(({ step }) => step.outputTokens!)) / mean(full.map(({ step }) => step.outputTokens!))).toBeCloseTo(0.62, 1);
    expect(mean(brief.map(({ step }) => step.durationMs)) / mean(full.map(({ step }) => step.durationMs))).toBeLessThan(0.85);
    expect(mean(brief.map(({ step }) => stepCost(step))) / mean(full.map(({ step }) => stepCost(step)))).toBeCloseTo(1, 1);
  });
});

describe("customers' ratings", () => {
  const day = plansIn(DAY, 1440);
  const rated = day.flatMap((plan) => {
    const feedback = feedbackOf(plan);
    return feedback === null ? [] : [{ plan, feedback }];
  });
  const shareDown = (items: typeof rated) => items.filter(({ feedback }) => feedback.rating === "down").length / items.length;

  it("come for a few of the answers customers read, minutes after them at most", () => {
    const read = day.filter((plan) => plan.name === "answer_ticket" || plan.name === "refund_request");
    expect(rated.length / read.length).toBeGreaterThan(0.03);
    expect(rated.length / read.length).toBeLessThan(0.06);
    for (const { plan, feedback } of rated) {
      expect(read).toContain(plan);
      const waited = feedback.ratedMs - plan.startMs - plan.durationMs;
      expect(waited).toBeGreaterThanOrEqual(4_000);
      expect(waited).toBeLessThanOrEqual(MAX_RATING_DELAY_MS);
      expect(feedbackOf(plan)).toEqual(feedback);
    }
  });

  it("are mostly good, and bad when there was no answer", () => {
    const failed = rated.filter(({ plan }) => plan.steps[0]!.status === "error");
    expect(failed.length).toBeGreaterThan(10);
    expect(shareDown(failed)).toBeGreaterThan(0.8);
    expect(shareDown(rated.filter(({ plan }) => plan.steps[0]!.status === "ok"))).toBeLessThan(0.35);
  });

  it("carry a comment now and then, with personal data masked", () => {
    const comments = plansIn(DAY, 5 * 1440).flatMap((plan) => feedbackOf(plan)?.comment ?? []);
    expect(comments.length).toBeGreaterThan(100);
    expect(comments.some((comment) => /<phone:[a-p]{10}>/.test(comment))).toBe(true);
    expect(comments.join("\n")).not.toMatch(/[{}]|@/);
    for (const comment of comments) {
      expect(comment.trim()).not.toBe("");
    }
  });
});

describe("trace content", () => {
  const PLACEHOLDER = /<(secret|jwt|email|iban|card|phone):[a-p]{10}>/g;

  it("masks personal data the way Privacy Shield does, and counts it", () => {
    for (const [ticket] of TICKETS.entries()) {
      const plan = { ...tracesInMinute(DAY)[0]!, ticket };
      const { text, masked } = maskedTicket(plan);
      const found = [...text.matchAll(PLACEHOLDER)].map((match) => match[1]!);

      expect(text).not.toMatch(/[{}@]/);
      expect(text).not.toMatch(/\d{6,}/);
      expect(Object.values(masked).reduce((sum, n) => sum + n, 0)).toBe(found.length);
      for (const kind of found) {
        expect(masked[`pulse.privacy.${kind}`]).toBeGreaterThan(0);
      }
    }
  });

  it("gives the same person the same placeholders", () => {
    const plan = tracesInMinute(DAY)[0]!;
    const one = maskedTicket({ ...plan, ticket: 0 }).text.match(PLACEHOLDER)![0];
    const two = maskedTicket({ ...plan, ticket: 1, minute: plan.minute + 7 }).text.match(PLACEHOLDER)![0];

    expect(one).toBe(two);
  });

  it("counts on each span exactly the pulse.privacy attributes its content carries", () => {
    let failures = 0;
    for (const plan of plansIn(DAY + 600, 600)) {
      plan.steps.forEach((step, index) => {
        const attributes = stepContent(plan, index).attributes;
        const privacy = Object.fromEntries(Object.entries(attributes).filter(([key]) => key.startsWith("pulse.privacy.")));
        expect(maskedCounts(plan, index)).toEqual(privacy);
        if (REDACT_FAILED in privacy) {
          failures++;
          expect(step.name).toBe("summarize");
          expect(JSON.stringify(stepContent(plan, index).input)).toContain("<redact failed>");
        }
      });
    }

    expect(failures).toBeGreaterThan(0);
    expect(failures).toBeLessThan(plansIn(DAY + 600, 600).filter((plan) => redactFails(plan)).length + 1);
  });

  it("captures what each step received and returned", () => {
    for (const plan of plansIn(DAY + 700, 10)) {
      plan.steps.forEach((step, index) => {
        const content = stepContent(plan, index);
        expect(JSON.stringify(content)).not.toContain("undefined");
        if (step.kind === "llm" && step.status === "ok") {
          expect(content.output).not.toBeNull();
          expect(JSON.stringify(content.input)).toContain("messages");
        }
      });
    }
  });
});

describe("ingest spans", () => {
  it("are what POST /v1/spans accepts", () => {
    const plans = plansIn(DAY + 1000, 5);
    for (const plan of plans) {
      const spans = ingestSpans(plan);
      const ids = new Set(spans.map((span) => span.spanId));

      expect(spans).toHaveLength(plan.steps.length);
      expect(spans[0]!.trace).toMatchObject({ name: plan.name, userRef: plan.userRef, tags: plan.tags });
      expect(spans.slice(1).every((span) => span.trace === undefined)).toBe(true);
      for (const span of spans) {
        expect(span.traceId).toMatch(/^[0-9a-f]{32}$/);
        expect(span.spanId).toMatch(/^(?!0{16})[0-9a-f]{16}$/);
        expect(span.parentSpanId === undefined || ids.has(span.parentSpanId)).toBe(true);
        expect(span.name.length).toBeLessThanOrEqual(256);
        expect(Date.parse(span.endedAt)).toBeGreaterThanOrEqual(Date.parse(span.startedAt));
        expect(Object.keys(span.attributes ?? {}).length).toBeLessThanOrEqual(64);
        expect(JSON.stringify(span.input ?? null).length).toBeLessThan(32 * 1024);
      }
    }

    expect(DAY_MS).toBe(1440 * MINUTE_MS);
  });
});
