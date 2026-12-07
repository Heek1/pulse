import { describe, expect, it } from "vitest";
import type { ReplaySide } from "./api/types";
import {
  compareSides,
  diffWords,
  editablePrompt,
  finishReasonText,
  formatChange,
  keyProblem,
  modelProblem,
  nextRole,
  promptProblem,
  providerLabel,
  readMaxTokens,
  replayHeadline,
  samePrompt,
  suggestModel,
  type DiffPart,
} from "./replay";
import { DEMO_PRICES } from "./demo/prices";

describe("the checks the API makes", () => {
  it("takes a pasted key by its shape alone", () => {
    expect(keyProblem("test-" + "k".repeat(24))).toBeNull();
    expect(keyProblem("")).toBe("A key is required.");
    expect(keyProblem("short")).toBe("A provider key is 20 to 512 characters.");
    expect(keyProblem("k".repeat(513))).toBe("A provider key is 20 to 512 characters.");
    expect(keyProblem("test-" + "k".repeat(12) + " " + "k".repeat(12))).toMatch(/no spaces/);
    expect(keyProblem("test-" + "k".repeat(24) + "\n")).toMatch(/no spaces/);
    expect(keyProblem("test-" + "k".repeat(24) + "é")).toMatch(/printable/);
  });

  it("takes model ids of visible ASCII", () => {
    expect(modelProblem("gpt-4.1-mini")).toBeNull();
    expect(modelProblem("claude-haiku-5-5")).toBeNull();
    expect(modelProblem("")).toMatch(/1 to 128/);
    expect(modelProblem("gpt 4")).toMatch(/visible ASCII/);
    expect(modelProblem("m".repeat(129))).toMatch(/1 to 128/);
  });

  it("reads a token limit of 1 to 8,192", () => {
    expect(readMaxTokens(" 256 ")).toEqual({ value: 256, problem: null });
    expect(readMaxTokens("8192")).toEqual({ value: 8192, problem: null });
    for (const text of ["0", "8193", "", "1.5", "-4", "12abc", "1e3"]) {
      expect(readMaxTokens(text)).toEqual({ value: null, problem: "From 1 to 8,192 tokens." });
    }
  });

  it("refuses an edited prompt the way the API does", () => {
    const user = (text: string) => ({ role: "user" as const, text });
    const assistant = (text: string) => ({ role: "assistant" as const, text });
    expect(promptProblem({ system: "", messages: [user("Hi")] })).toBeNull();
    expect(promptProblem({ system: "Be brief.", messages: [user("Hi"), assistant("Hello"), user("Refund")] })).toBeNull();
    expect(promptProblem({ system: "", messages: [user("Hi"), assistant("  ")] })).toBe("Each turn needs some text.");
    expect(promptProblem({ system: "", messages: [user("Hi"), assistant("Hello")] })).toMatch(/end with a user turn/);
    expect(promptProblem({ system: "Be brief.", messages: [] })).toMatch(/end with a user turn/);
    expect(promptProblem({ system: "", messages: Array.from({ length: 201 }, () => user("Hi")) })).toMatch(/at most 200 turns/);
    expect(promptProblem({ system: "a".repeat(199_999), messages: [user("Hi")] })).toMatch(/200,000 characters/);
  });
});

describe("editing a prompt", () => {
  it("starts from the recorded prompt, or from one empty user turn", () => {
    const recorded = { system: null, messages: [{ role: "user" as const, text: "Hi" }] };
    const edited = editablePrompt(recorded);
    expect(edited).toEqual({ system: "", messages: [{ role: "user", text: "Hi" }] });
    edited.messages[0]!.text = "Changed";
    expect(recorded.messages[0]!.text).toBe("Hi");
    expect(editablePrompt(null)).toEqual({ system: "", messages: [{ role: "user", text: "" }] });
  });

  it("adds the other speaker's turn", () => {
    expect(nextRole([])).toBe("user");
    expect(nextRole([{ role: "user", text: "Hi" }])).toBe("assistant");
    expect(nextRole([{ role: "user", text: "Hi" }, { role: "assistant", text: "Hello" }])).toBe("user");
  });

  it("knows an unchanged prompt from an edited one", () => {
    const recorded = { system: "Be brief.", messages: [{ role: "user" as const, text: "Hi" }] };
    expect(samePrompt(editablePrompt(recorded), recorded)).toBe(true);
    expect(samePrompt({ system: " Be brief. ", messages: [{ role: "user", text: "Hi" }] }, recorded)).toBe(true);
    expect(samePrompt({ system: "Be brief.", messages: [{ role: "user", text: "Hi!" }] }, recorded)).toBe(false);
    expect(samePrompt({ system: "", messages: [{ role: "user", text: "Hi" }] }, recorded)).toBe(false);
    expect(samePrompt(editablePrompt(null), null)).toBe(false);
  });
});

describe("diffWords", () => {
  const show = (parts: DiffPart[]) => parts.map((part) => (part.changed ? `[${part.text}]` : part.text)).join("");

  it("marks the words only one side has", () => {
    const diff = diffWords("It ships tomorrow by courier.", "It ships on Friday by courier.")!;
    expect(show(diff.before)).toBe("It ships [tomorrow] by courier.");
    expect(show(diff.after)).toBe("It ships [on Friday] by courier.");
  });

  it("keeps the text exactly, spaces and line breaks included", () => {
    const before = "- One\n- Two\n\n- Three";
    const after = "- One\n- Three\n- Four";
    const diff = diffWords(before, after)!;
    expect(diff.before.map((part) => part.text).join("")).toBe(before);
    expect(diff.after.map((part) => part.text).join("")).toBe(after);
    // "Three" is the one word both middles share; the bullet before it on the left goes with "Two".
    expect(show(diff.before)).toBe("- One\n- [Two\n\n-] Three");
    expect(show(diff.after)).toBe("- One\n- Three\n[- Four]");
  });

  it("handles equal, empty and wholly different texts", () => {
    expect(show(diffWords("Same text.", "Same text.")!.after)).toBe("Same text.");
    expect(diffWords("", "")).toEqual({ before: [], after: [] });
    expect(show(diffWords("", "New answer")!.after)).toBe("[New answer]");
    expect(show(diffWords("Yes", "No")!.before)).toBe("[Yes]");
  });

  it("gives up on outputs too long to compare quickly", () => {
    const words = (prefix: string) => Array.from({ length: 1_500 }, (_, i) => `${prefix}${i}`).join(" ");
    expect(diffWords(words("a"), words("b"))).toBeNull();
  });
});

describe("comparing the two sides", () => {
  const side = (costUsd: number | null, durationMs: number, outputTokens: number | null = 100): ReplaySide => ({
    provider: "openai",
    model: "gpt-4.1",
    output: "x",
    inputTokens: 1_000,
    outputTokens,
    costUsd,
    durationMs,
    finishReason: "stop",
  });

  it("says what changed in a sentence", () => {
    expect(replayHeadline(compareSides(side(0.006, 1_200), side(0.00056, 800)))).toBe("The replay costs 91% less and answered 400 ms faster.");
    expect(replayHeadline(compareSides(side(0.001, 900), side(0.0012, 2_100)))).toBe("The replay costs 20% more and answered 1.20 s slower.");
    expect(replayHeadline(compareSides(side(0.001, 900), side(0.001, 920)))).toBe("The replay costs the same and answered as fast.");
    expect(replayHeadline(compareSides(side(null, 900), side(0.001, 700)))).toBe("The replay answered 200 ms faster.");
    expect(replayHeadline(compareSides(side(0, 900), side(0.001, 900)))).toBe("The replay costs more and answered as fast.");
  });

  it("shows changes as a table would", () => {
    const comparison = compareSides(side(0.006, 1_200, 500), side(0.00056, 800, 100));
    expect(formatChange(comparison.costUsd, "share")).toBe("−91%");
    expect(formatChange(comparison.outputTokens, "share")).toBe("−80%");
    expect(formatChange(comparison.durationMs, "ms")).toBe("−400 ms");
    expect(formatChange(comparison.inputTokens, "share")).toBeNull();
    expect(formatChange(compareSides(side(0.001, 900), side(0.001, 920)).durationMs, "ms")).toBeNull();
    expect(formatChange(compareSides(side(null, 900), side(0.001, 920)).costUsd, "share")).toBeNull();
  });
});

describe("labels", () => {
  it("names providers and finish reasons", () => {
    expect(providerLabel("openai")).toBe("OpenAI");
    expect(providerLabel("anthropic")).toBe("Anthropic");
    expect(providerLabel("mistral")).toBe("mistral");
    expect(finishReasonText("stop")).toBe("Finished");
    expect(finishReasonText("end_turn")).toBe("Finished");
    expect(finishReasonText("max_tokens")).toBe("Hit the token limit");
    expect(finishReasonText('["length"]')).toBe("Hit the token limit");
    expect(finishReasonText("stop,length")).toBe("Finished");
    expect(finishReasonText("pause_turn")).toBe("pause_turn");
    expect(finishReasonText(null)).toBeNull();
    expect(finishReasonText(" ")).toBeNull();
  });
});

describe("suggestModel", () => {
  const suggest = (provider: string, recordedProvider: string | null, model: string | null) =>
    suggestModel(DEMO_PRICES, provider, { provider: recordedProvider, model });

  it("suggests a cheaper sibling of the recorded model", () => {
    expect(suggest("openai", "openai", "gpt-4.1")).toBe("gpt-4.1-mini");
    expect(suggest("openai", "openai", "gpt-5-mini")).toBe("gpt-5-nano");
    expect(suggest("openai", "openai", "gpt-4o")).toBe("gpt-4o-mini");
    expect(suggest("anthropic", "anthropic", "claude-sonnet-5-5")).toBe("claude-haiku-5-5");
  });

  it("keeps the recorded model when there is nothing cheaper to try", () => {
    expect(suggest("openai", "openai", "gpt-5-nano")).toBe("gpt-5-nano");
    expect(suggest("anthropic", "anthropic", "claude-haiku-5-5")).toBe("claude-haiku-5-5");
    expect(suggest("openai", "openai", "o3")).toBe("o3");
  });

  it("starts from a small current model on another provider", () => {
    expect(suggest("openai", "google", "gemini-2.5-flash")).toBe("gpt-5-mini");
    expect(suggest("anthropic", "openai", "gpt-4.1")).toBe("claude-haiku-5-5");
    expect(suggest("openai", null, null)).toBe("gpt-5-mini");
  });
});
