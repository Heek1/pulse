import { describe, expect, it } from "vitest";
import { DEMO_PRICES } from "@/lib/demo/prices";
import { parseQuestion } from "./parse";
import { DEFAULT_ASK, validateAskQuery, type AskQuery } from "./query";

const models = DEMO_PRICES.map(({ provider, model }) => ({ provider, model }));

function ask(question: string) {
  return parseQuestion(question, models);
}

function expectQuery(question: string, expected: Partial<AskQuery>, unused: string[] = []) {
  const parsed = ask(question);
  expect(parsed.query).toEqual({ ...DEFAULT_ASK, tags: [], ...expected });
  expect(parsed.unused).toEqual(unused);
  expect(parsed.understood).toBe(Object.keys(expected).length > 0);
}

describe("the rule-based Ask Pulse parser", () => {
  it("reads the questions from the brief", () => {
    expectQuery("slowest Gemini calls from yesterday that failed", {
      sort: "slowest",
      provider: "google",
      window: "yesterday",
      status: "error",
    });
    expectQuery("what did user 42 cost this week", { user: "42", window: "this-week", answer: "total" });
    expectQuery("how much did traces named checkout_1a2b3c4d cost in the last hour", {
      answer: "total",
      name: "checkout_1a2b3c4d",
      window: "1h",
    });
  });

  it("reads time ranges", () => {
    expectQuery("traces in the last 3 hours", { window: "3h" });
    expectQuery("past 90 minutes", { window: "90m" });
    expectQuery("over the last 24 hours", { window: "24h" });
    expectQuery("the past 2 weeks", { window: "14d" });
    expectQuery("last 3 months", { window: "90d" });
    expectQuery("past hour", { window: "1h" });
    expectQuery("past week", { window: "7d" });
    expectQuery("last week", { window: "last-week" });
    expectQuery("today", { window: "today" });
    expectQuery("errors 7d", { status: "error", window: "7d" });
  });

  it("reads thresholds", () => {
    expectQuery("failed calls over 2s in the past 30 minutes", { status: "error", minDurationMs: 2_000, window: "30m" });
    expectQuery("traces taking more than 1.5 seconds", { minDurationMs: 1_500 });
    expectQuery("longer than 500ms", { minDurationMs: 500 });
    expectQuery("traces costing more than $0.05", { minCostUsd: 0.05 });
    expectQuery("over 5 cents", { minCostUsd: 0.05 });
    expectQuery("at least 2 dollars", { minCostUsd: 2 });
  });

  it("reads models from the price list, longest name first, and providers from their nicknames", () => {
    expectQuery("how many errors on claude-sonnet-5-5 yesterday", {
      answer: "total",
      status: "error",
      model: "claude-sonnet-5-5",
      window: "yesterday",
    });
    expectQuery("gpt-4.1-mini calls", { model: "gpt-4.1-mini" });
    expectQuery("What about GPT-4.1?", { model: "gpt-4.1" });
    expectQuery("gpt-4.1-turbo calls", { model: "gpt-4.1-turbo" }); // not priced, but clearly a model
    expectQuery("Claude's slowest", { provider: "anthropic", sort: "slowest" });
    expectQuery("chatgpt traces", { provider: "openai" });
  });

  it("reads users, sessions, tags and names", () => {
    expectQuery("#support tagged billing for user_ab12cd last week", {
      tags: ["support", "billing"],
      user: "user_ab12cd",
      window: "last-week",
    });
    expectQuery("What did user-42 spend today?", { user: "user-42", answer: "total", window: "today" });
    expectQuery("session sess_9f8e7d6c", { session: "sess_9f8e7d6c" });
    expectQuery("user user_ab12cd", { user: "user_ab12cd" });
    expectQuery("top 5 slowest traces named answer_ticket", { limit: 5, sort: "slowest", name: "answer_ticket" });
    expectQuery('"refund request" in the last 2 weeks', { name: "refund request", window: "14d" });
    expectQuery('user "Ada L." errors', { user: "Ada L.", status: "error" });
    expectQuery("status:error provider:OpenAI sort:costliest", { status: "error", provider: "openai", sort: "costliest" });
  });

  it("reads what people thought of the answers", () => {
    expectQuery("answers people disliked this week", { feedback: "down", window: "this-week" });
    expectQuery("traces rated not helpful yesterday", { feedback: "down", window: "yesterday" });
    expectQuery("which answers weren't helpful?", { feedback: "down" });
    expectQuery("thumbs-down on gpt-4.1 in the last 7 days", { feedback: "down", model: "gpt-4.1", window: "7d" });
    expectQuery("what did users dislike", { feedback: "down" });
    expectQuery("👎 today", { feedback: "down", window: "today" });
    expectQuery("how many answers were rated as helpful by users", { feedback: "up", answer: "total" });
    expectQuery("slowest traces with a thumbs up", { feedback: "up", sort: "slowest" });
    expectQuery("answers customers like", { feedback: "up" });
    expectQuery("👍", { feedback: "up" });
    expectQuery("rated traces that failed", { feedback: "any", status: "error" });
    expectQuery("traces with user feedback", { feedback: "any" });
    expectQuery("latest comments", { feedback: "comment", sort: "newest" });
    expectQuery("traces with a comment from yesterday", { feedback: "comment", window: "yesterday" });
    expectQuery("feedback:down", { feedback: "down" });

    // One value at a time, as the API filters: the rest is given back.
    expectQuery("disliked with a comment", { feedback: "down" }, ["comment"]);
    // No field says "nobody rated it", so nothing pretends to.
    expect(ask("traces not rated yet").query.feedback).toBeUndefined();
    expect(ask("traces without a comment").query.feedback).toBeUndefined();
    expect(ask("traces without feedback").query.feedback).toBeUndefined();
    // Names, users and rates are not opinions.
    expectQuery("traces named feedback_form", { name: "feedback_form" });
    expectQuery("user liked_42 errors", { user: "liked_42", status: "error" });
    expect(ask("error rate up or down").query.feedback).toBeUndefined();
  });

  it("reads the order, the count and the kind of answer", () => {
    expectQuery("10 most expensive traces", { limit: 10, sort: "costliest" });
    expectQuery("latest successful runs", { sort: "newest", status: "ok" });
    expectQuery("how much did we spend yesterday", { answer: "total", window: "yesterday" });
    expectQuery("total cost of failed traces", { answer: "total", status: "error" });
  });

  it("gives back the words it did not use, and keeps the first of two conflicting ones", () => {
    expectQuery("cheapest calls about weather", {}, ["cheapest", "weather"]);
    expectQuery("least expensive traces", {}, ["least", "expensive"]);
    expectQuery("failed successful traces", { status: "error" }, ["successful"]);
    expectQuery("yesterday or today", { window: "yesterday" }, ["today"]);
    expectQuery("errors in the last 200 days", { status: "error" }, ["200", "days"]);
    expectQuery("costing over $5000000", {}, ["costing", "$5000000"]);
  });

  it("always produces a query that passes the schema", () => {
    for (const question of [
      "",
      "   ",
      "slowest Gemini calls from yesterday that failed",
      "#a #b #c #d #e #f #g #h #i #j #k #l",
      `name ${"x".repeat(300)}`,
      "top 999 slowest",
      "user ",
      "over $",
    ]) {
      const parsed = ask(question);
      expect(validateAskQuery(parsed.query).ok, question).toBe(true);
      expect(parsed.query.tags.length).toBeLessThanOrEqual(10);
    }
  });
});
