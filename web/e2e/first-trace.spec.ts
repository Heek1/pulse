import { randomBytes } from "node:crypto";
import { readFile } from "node:fs/promises";
import { expect, test } from "@playwright/test";
import { signIn } from "./sign-in";

/**
 * The first five minutes of Pulse: sign in with GitHub, create an API key,
 * send a trace with it and find that trace in the dashboard, export it, open it,
 * open Replay on its model call, see what a person thought of its answer, read
 * its session as a conversation, add a provider key, price it on another model,
 * ask about it in plain words, see what the SDK masked in it, set a budget, add
 * an alert rule and follow an error to the step that failed.
 */

const hex = (bytes: number) => randomBytes(bytes).toString("hex");

/** One trace of a chat: a chain step with a model call inside, as the SDK would send it. */
function traceBody(name: string, sessionRef: string) {
  const traceId = hex(16);
  const root = hex(8);
  const end = new Date();
  const start = new Date(end.getTime() - 1_200);
  return {
    traceId,
    body: {
      spans: [
        {
          traceId,
          spanId: root,
          kind: "chain",
          name,
          startedAt: start.toISOString(),
          endedAt: end.toISOString(),
          status: "ok",
          trace: { name, tags: ["e2e"], sessionRef, userRef: "user-42" },
        },
        {
          traceId,
          spanId: hex(8),
          parentSpanId: root,
          kind: "llm",
          name: "chat",
          startedAt: new Date(start.getTime() + 50).toISOString(),
          endedAt: new Date(end.getTime() - 50).toISOString(),
          status: "ok",
          provider: "openai",
          model: "gpt-4.1",
          inputTokens: 1_000,
          outputTokens: 500,
          input: {
            messages: [
              { role: "system", content: "Answer in one sentence." },
              { role: "user", content: "Where is my order?" },
            ],
          },
          output: { content: "It ships tomorrow." },
          // What the SDK's Privacy Shield replaced in this call: counts, never the values.
          attributes: { "pulse.privacy.email": 2, "pulse.privacy.phone": 1 },
        },
      ],
    },
  };
}

/** A trace whose tool failed, and so its agent did too, as an exception leaves them. */
function failedBody(order: number) {
  const traceId = hex(16);
  const root = hex(8);
  const end = new Date();
  const start = new Date(end.getTime() - 400);
  const span = {
    traceId,
    startedAt: start.toISOString(),
    endedAt: end.toISOString(),
    status: "error",
    errorMessage: `OrderError: order ${order} was not found`,
  };
  return {
    spans: [
      { ...span, spanId: root, kind: "agent", name: "track_order", trace: { name: "track_order", userRef: "user-42" } },
      { ...span, spanId: hex(8), parentSpanId: root, kind: "tool", name: "lookup_order" },
    ],
  };
}

test("sign in, create a key, send a trace and see it", async ({ page, request }) => {
  await signIn(page, "hubot");
  const project = page.getByRole("navigation", { name: "Project" });
  const dialog = page.getByRole("dialog", { name: "New API key" });

  await test.step("create an API key", async () => {
    await project.getByRole("link", { name: "Settings" }).click();
    await page.getByRole("button", { name: "Create key" }).click();
    await dialog.getByLabel("Name").fill(`e2e ${hex(3)}`);
    await dialog.getByRole("button", { name: "Create key" }).click();
    await expect(dialog.getByText("this is the only time it is shown")).toBeVisible();
  });

  // The key stays in this test: it is never printed, and the stack is thrown away.
  const key = (await dialog.getByLabel(/^API key /).textContent())?.trim() ?? "";
  expect(key.length).toBeGreaterThan(20);
  await dialog.getByRole("button", { name: "Done" }).click();

  const name = `checkout_${hex(4)}`;
  const chat = `chat-${hex(4)}`;
  const { traceId, body } = traceBody(name, chat);

  await test.step("send a trace with the key", async () => {
    // The dashboard forwards /v1 to the API, so it works as the SDK's endpoint too.
    const response = await request.post("/v1/spans", {
      headers: { Authorization: `Bearer ${key}` },
      data: body,
    });
    expect(response.status()).toBe(202);
  });

  await test.step("the trace shows up in the list", async () => {
    await project.getByRole("link", { name: "Traces" }).click();
    await expect(page.getByRole("region", { name: "Heartbeat" })).toBeVisible();
    // Live mode reads the list every five seconds; the worker stores a trace within about a second.
    await expect(page.getByRole("link", { name, exact: true })).toBeVisible({ timeout: 45_000 });
  });

  const next = `refund_${hex(4)}`;
  await test.step("the live stream brings the next trace without a reload", async () => {
    const live = page.getByRole("button", { name: "Live" });
    // Paused and resumed, so the next scheduled read is a full 30 seconds away:
    // only the stream's announcement can bring the trace in sooner.
    await live.click();
    await expect(live).toHaveAttribute("data-state", "off");
    await live.click();
    await expect(live).toHaveAttribute("data-state", "on");
    await expect(live).toHaveAttribute("title", "New traces appear as they arrive");

    const response = await request.post("/v1/spans", {
      headers: { Authorization: `Bearer ${key}` },
      data: traceBody(next, chat).body,
    });
    expect(response.status()).toBe(202);
    await expect(page.getByRole("link", { name: next, exact: true })).toBeVisible({ timeout: 10_000 });
  });

  await test.step("the traces download as JSON Lines", async () => {
    await page.getByRole("button", { name: "Export", exact: true }).click();
    const exporting = page.getByRole("dialog", { name: "Export traces" });
    await exporting.getByLabel("Prompts and outputs").selectOption("omit");
    const download = page.waitForEvent("download");
    await exporting.getByRole("button", { name: "Download" }).click();
    const file = await download;

    expect(file.suggestedFilename()).toMatch(/^pulse-[a-z0-9-]+-\d{8}T\d{4}-\d{8}T\d{4}\.jsonl$/);
    const lines = (await readFile(await file.path(), "utf8"))
      .trim()
      .split("\n")
      .map((line) => JSON.parse(line) as { traceId: string; spans: Record<string, unknown>[] });
    const exported = lines.find((line) => line.traceId === traceId);
    expect(exported?.spans).toHaveLength(2);
    expect(exported?.spans.some((span) => "input" in span)).toBe(false);
    await expect(exporting.getByText(/^Downloaded \d+ traces? as pulse-/)).toBeVisible();
    await exporting.getByRole("button", { name: "Close" }).click();
  });

  await test.step("the trace opens as a waterfall", async () => {
    await page.getByRole("link", { name, exact: true }).click();
    await expect(page).toHaveURL(new RegExp(`/traces/${traceId}`));
    await expect(page.getByRole("heading", { level: 1, name })).toBeVisible();
    const spans = page.getByRole("list", { name: "Spans, in order" });
    await expect(spans.getByRole("listitem")).toHaveCount(2);
    await expect(spans.getByRole("listitem").filter({ hasText: name })).toBeVisible();
    await expect(spans.getByRole("listitem").filter({ hasText: "chat" })).toBeVisible();
    await expect(page.getByText("gpt-4.1").first()).toBeVisible();
  });

  await test.step("Replay shows the recorded prompt of the model call", async () => {
    await page.getByRole("list", { name: "Spans, in order" }).getByRole("button", { name: /^LLM chat\b/ }).click();
    await page.getByRole("button", { name: "Replay", exact: true }).click();
    const replay = page.getByRole("dialog", { name: "Replay “chat”" });
    await expect(replay.getByText("Where is my order?")).toBeVisible();
    await expect(replay.getByText("Answer in one sentence.")).toBeVisible();
    // No provider key yet; the replay itself is never run here, since it would call a real provider.
    await expect(replay.getByRole("option", { name: "OpenAI (no key yet)" })).toBeAttached();
    await page.keyboard.press("Escape");
    await expect(replay).toBeHidden();
  });

  const comment = "It does not say which day.";
  await test.step("a person's rating and comment show on the trace", async () => {
    const response = await request.post("/v1/feedback", {
      headers: { Authorization: `Bearer ${key}` },
      data: { traceId, rating: "down", comment },
    });
    expect(response.status()).toBe(204);
    await page.getByRole("button", { name: "Refresh" }).click();
    await expect(page.getByText("Rated not helpful")).toBeVisible();
    await expect(page.getByText(comment)).toBeVisible();
  });

  await test.step("the two traces read as one session", async () => {
    await page.getByRole("link", { name: chat, exact: true }).click();
    await expect(page.getByRole("heading", { level: 1, name: chat })).toBeVisible();
    const turns = page.getByRole("list", { name: "Conversation" }).getByRole("listitem");
    await expect(turns).toHaveCount(2);
    // Oldest first, each with the last user message and the model's answer.
    await expect(turns.first().getByRole("link", { name, exact: true })).toBeVisible();
    await expect(turns.first()).toContainText("Where is my order?");
    await expect(turns.first()).toContainText("It ships tomorrow.");
    await expect(turns.first()).not.toContainText("Answer in one sentence.");
    await expect(turns.first()).toContainText(comment);
    await expect(turns.last()).not.toContainText("Rated");
    await expect(turns.last().getByRole("link", { name: next, exact: true })).toBeVisible();

    await project.getByRole("link", { name: "Sessions" }).click();
    await expect(page.getByText("1 session in the last 24 hours")).toBeVisible();
    const row = page.getByRole("row").filter({ has: page.getByRole("link", { name: chat, exact: true }) });
    await expect(row.getByRole("link", { name: "user-42" })).toBeVisible();
    await expect(row.getByRole("cell", { name: "$0.012" })).toBeVisible();
  });

  await test.step("the person behind them is listed with what they cost", async () => {
    await project.getByRole("link", { name: "Users" }).click();
    await expect(page.getByText("1 user in the last 24 hours")).toBeVisible();
    const row = page.getByRole("row").filter({ has: page.getByRole("link", { name: "user-42", exact: true }) });
    await expect(row.getByRole("cell", { name: "$0.012" })).toBeVisible();
    await expect(row.getByRole("cell", { name: "100%" })).toBeVisible();
    await expect(row.getByText("1 answer rated not helpful").first()).toBeAttached();
    await row.getByRole("link", { name: "user-42", exact: true }).click();
    await expect(page.getByRole("link", { name: next, exact: true })).toBeVisible();
  });

  await test.step("an owner adds a provider key for Replay", async () => {
    await project.getByRole("link", { name: "Settings" }).click();
    const keys = page.getByRole("region", { name: "Provider keys" });
    await keys.getByRole("button", { name: "Add key for OpenAI" }).click();
    const adding = page.getByRole("dialog", { name: "Add OpenAI key" });
    // A made-up key: Pulse only encrypts and stores it, and nothing here calls OpenAI.
    await adding.getByLabel("OpenAI API key").fill(`e2e-${"k".repeat(24)}`);
    await adding.getByRole("button", { name: "Save key" }).click();
    await expect(page.getByText("OpenAI key …kkkk saved.")).toBeVisible();
    await expect(keys.getByRole("cell", { name: "…kkkk" })).toBeVisible();
  });

  await test.step("the model swap simulator prices the call on another model", async () => {
    await project.getByRole("link", { name: "Models" }).click();
    await page.getByRole("link", { name: "Simulate a model swap" }).click();
    await expect(page.getByRole("heading", { level: 1, name: "Model swap" })).toBeVisible();
    await page.getByLabel("For model").selectOption("openai/gpt-4.1-mini");
    // 1,000 tokens in and 500 out cost $0.006 on gpt-4.1 and $0.0012 on gpt-4.1-mini.
    await expect(page.getByText(/^Saves \$[\d.]+ over the last 30 days: 80% less than recorded\.$/)).toBeVisible();
    await expect(page.getByRole("region", { name: "Cost by model" }).getByText("gpt-4.1", { exact: true })).toBeVisible();
  });

  await test.step("Ask Pulse answers a question in plain words", async () => {
    await project.getByRole("link", { name: "Ask" }).click();
    await expect(page.getByRole("heading", { level: 1, name: "Ask Pulse" })).toBeVisible();
    await page.getByLabel("Question about this project's traces").fill(`how much did traces named ${name} cost in the last hour`);
    await page.getByRole("button", { name: "Ask", exact: true }).click();
    // The question is shown as the filters it was read as, then answered with them.
    await expect(page.getByRole("list", { name: "Filters" }).getByText(`Name contains “${name}”`)).toBeVisible();
    await expect(page.getByRole("combobox", { name: "Answer" })).toHaveValue("total");
    const answer = page.getByRole("region", { name: "Answer" });
    await expect(answer.getByRole("status")).toHaveText("$0.006 across 1 trace in the last hour.");
    await answer.getByRole("button", { name: "List these traces" }).click();
    await expect(answer.getByRole("status")).toHaveText("1 trace in the last hour, newest first.");
    await expect(answer.getByRole("link", { name, exact: true })).toBeVisible();
  });

  await test.step("Evals shows what people thought of the answers", async () => {
    await project.getByRole("link", { name: "Evals" }).click();
    const ratings = page.getByRole("region", { name: "What people thought" });
    await expect(ratings.getByText("People rated 1 answer of the last 7 days and found 0% helpful. 1 rating came with a comment.")).toBeVisible();
    await expect(ratings.getByText(comment)).toBeVisible();
    await expect(ratings.getByRole("link", { name })).toBeVisible();
  });

  await test.step("Privacy Shield counts what was masked, by kind and span name", async () => {
    await project.getByRole("link", { name: "Privacy" }).click();
    await expect(page.getByRole("heading", { level: 1, name: "Privacy Shield" })).toBeVisible();
    const matrix = page.getByRole("group", { name: /^Masked values by kind/ });
    await expect(matrix.getByText("Email addresses")).toBeVisible();
    await expect(matrix.getByText("Phone numbers")).toBeVisible();
    await expect(page.getByRole("list", { name: "Kinds masked in chat" })).toContainText("Email addresses");
  });

  await test.step("Budget Guard takes a limit and a policy", async () => {
    await project.getByRole("link", { name: "Budget" }).click();
    await expect(page.getByRole("heading", { level: 1, name: "Budget Guard" })).toBeVisible();
    await expect(page.getByText("No budget yet.")).toBeVisible();
    await page.getByLabel("Daily limit, US$").fill("5");
    await page.getByRole("radio", { name: /^Block/ }).check();
    await page.getByRole("button", { name: "Set budget" }).click();
    await expect(page.getByText("Budget saved. The SDK applies it within 30 seconds.")).toBeVisible();
    await expect(page.getByText("Spend is on track.")).toBeVisible();
    await expect(page.getByRole("button", { name: "Save budget" })).toBeDisabled();
  });

  await test.step("an alert rule shows its secret once and queues a test", async () => {
    await project.getByRole("link", { name: "Alerts" }).click();
    await expect(page.getByRole("heading", { level: 1, name: "Alerts" })).toBeVisible();
    await expect(page.getByText("No alert rules yet")).toBeVisible();
    await page.getByRole("button", { name: "Add a rule" }).click();
    const form = page.getByRole("dialog", { name: "Add an alert rule" });
    await form.getByLabel("Name").fill("Checkout errors");
    await form.getByLabel("Threshold, %").fill("3");
    await form.getByLabel("Webhook URL").fill("https://hooks.example.com/pulse");
    await expect(form.getByText("Fires when error rate above 3% over the last 10 minutes.")).toBeVisible();
    await form.getByRole("button", { name: "Add rule" }).click();

    const shown = page.getByRole("dialog", { name: "Copy the signing secret" });
    await expect(shown.getByLabel("Signing secret of Checkout errors")).toHaveText(/^pulse_whsec_\S+$/);
    await shown.getByRole("button", { name: "Done" }).click();
    await expect(shown).toBeHidden();

    const rule = page.getByRole("article", { name: "Checkout errors" });
    await expect(rule.getByText("error rate above 3% over the last 10 minutes")).toBeVisible();
    await rule.getByRole("button", { name: "Send a test" }).click();
    await expect(page.getByText(/^A test for Checkout errors is queued\./)).toBeVisible();
    await expect(page.getByRole("cell", { name: "Test", exact: true })).toBeVisible();
  });

  await test.step("two failures of one kind are one error, which opens at the step that failed", async () => {
    for (const order of [88_213, 90_417]) {
      const response = await request.post("/v1/spans", {
        headers: { Authorization: `Bearer ${key}` },
        data: failedBody(order),
      });
      expect(response.status()).toBe(202);
    }

    await project.getByRole("link", { name: "Errors" }).click();
    await expect(async () => {
      await page.getByRole("button", { name: "Refresh" }).click();
      await expect(page.getByText("It is new. It happened 2 times, in 2 traces of 1 user.")).toBeVisible({ timeout: 2_000 });
    }).toPass({ timeout: 30_000 });

    await page.getByRole("link", { name: /^OrderError: order \d+ was not found$/ }).click();
    const heading = page.getByRole("heading", { level: 1, name: /^OrderError: order \d+ was not found$/ });
    await expect(heading).toBeVisible();
    const traces = page.getByRole("region", { name: "Traces with this error" });
    await expect(traces.getByRole("link", { name: "track_order" })).toHaveCount(2);
    await traces.getByRole("link", { name: "track_order" }).first().click();

    // The tool is selected, not the agent around it, and it knows its error.
    await expect(page.getByRole("heading", { level: 2, name: "lookup_order" })).toBeVisible();
    await page.getByRole("link", { name: "How often this happens" }).click();
    await expect(heading).toBeVisible();
  });

  await test.step("an owner deletes a project by typing its slug", async () => {
    await project.getByRole("link", { name: "Alerts" }).click();
    await page.getByRole("link", { name: "audit log of hubot" }).click();
    await page.getByRole("button", { name: "New project" }).click();
    const create = page.getByRole("dialog", { name: "New project" });
    await create.getByLabel("Name").fill("Scratch");
    await create.getByRole("button", { name: "Create project" }).click();
    await expect(page.getByText("Scratch, in hubot.")).toBeVisible();

    await page.getByRole("region", { name: "Delete this project" }).getByRole("button", { name: "Delete project" }).click();
    const confirm = page.getByRole("dialog", { name: "Delete “Scratch”?" });
    const remove = confirm.getByRole("button", { name: "Delete project" });
    await expect(remove).toBeDisabled();
    await confirm.getByLabel("Type scratch to confirm").fill("scratch");
    await remove.click();

    await expect(page.getByRole("heading", { level: 1, name: "hubot" })).toBeVisible();
    await expect(page.getByText("Deleted the project “Scratch” and all of its data")).toBeVisible();
    await expect(page.getByRole("link", { name: "Scratch", exact: true })).toHaveCount(0);
  });
});
