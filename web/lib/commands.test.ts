import { describe, expect, it } from "vitest";
import type { Me } from "./api/types";
import { askCommand, buildCommands, matchScore, searchCommands, traceIdFrom } from "./commands";

const me = {
  user: { id: "u1", login: "octocat", name: "The Octocat", avatarUrl: null },
  organizations: [
    {
      id: "org-a",
      name: "Acme",
      role: "owner",
      projects: [
        { id: "p-shop", name: "Shop", slug: "shop", retentionDays: 30 },
        { id: "p-support", name: "Support bot", slug: "support-bot", retentionDays: 30 },
      ],
    },
    { id: "org-b", name: "Side", role: "member", projects: [] },
  ],
} as unknown as Me;

const current = { organization: me.organizations[0]!, project: me.organizations[0]!.projects[0]! };

describe("askCommand", () => {
  it("previews what a question was read as and links to its answer", () => {
    const command = askCommand("p/1", " slowest Gemini calls from yesterday that failed ");
    expect(command).toMatchObject({
      group: "Traces",
      label: "Ask Pulse: slowest Gemini calls from yesterday that failed",
      chips: ["Failed", "Provider: google", "Slowest first", "Yesterday"],
      href: "/projects/p%2F1/ask?q=slowest+Gemini+calls+from+yesterday+that+failed&window=yesterday&status=error&provider=google&sort=slowest",
    });
  });

  it("stays out of the way when nothing is understood or a trace id is pasted", () => {
    expect(askCommand("p1", "settings")).toBeNull();
    expect(askCommand("p1", "")).toBeNull();
    expect(askCommand("p1", "4bf92f3577b34da6a3ce929d0e0e4736")).toBeNull();
  });
});

describe("buildCommands", () => {
  it("lists the current project's pages and trace views first, then every project", () => {
    const commands = buildCommands(me, current, "/projects/p-shop/models");
    expect(commands.slice(0, 13).map((c) => c.label)).toEqual([
      "Traces",
      "Sessions",
      "Users",
      "Errors",
      "Models",
      "Model swap simulator",
      "Prompts",
      "Ask Pulse",
      "Privacy Shield",
      "Budget Guard",
      "Alerts",
      "Evals",
      "Settings",
    ]);
    expect(commands.find((c) => c.id === "page:privacy")?.href).toBe("/projects/p-shop/privacy");
    expect(commands.find((c) => c.id === "page:sessions")?.href).toBe("/projects/p-shop/sessions");
    expect(commands.find((c) => c.id === "page:users")?.href).toBe("/projects/p-shop/users");
    expect(commands.find((c) => c.id === "page:errors")?.href).toBe("/projects/p-shop/errors");
    expect(commands.find((c) => c.id === "page:prompts")?.href).toBe("/projects/p-shop/prompts");
    expect(commands.find((c) => c.id === "page:budget")?.href).toBe("/projects/p-shop/budget");
    expect(commands.find((c) => c.id === "page:alerts")?.href).toBe("/projects/p-shop/alerts");
    expect(commands.find((c) => c.id === "page:evals")?.href).toBe("/projects/p-shop/evals");
    expect(commands.find((c) => c.id === "page:ask")?.href).toBe("/projects/p-shop/ask");
    expect(commands.find((c) => c.label === "Models")?.current).toBe(true);
    expect(commands.find((c) => c.id === "page:models/swap")?.href).toBe("/projects/p-shop/models/swap");
    expect(commands.find((c) => c.id === "traces:failed-1h")?.href).toBe("/projects/p-shop/traces?range=1h&status=error");
    expect(commands.filter((c) => c.group === "Projects").map((c) => [c.label, c.hint, c.current])).toEqual([
      ["Shop", "Acme", true],
      ["Support bot", "Acme", false],
    ]);
    expect(commands.at(-1)).toMatchObject({ label: "Sign out", action: "sign-out" });
  });

  it("leaves out project pages outside a project", () => {
    const commands = buildCommands(me, null);
    expect(commands.some((c) => c.group === "Pages" || c.group === "Traces")).toBe(false);
    expect(commands.filter((c) => c.group === "Organisations").map((c) => c.label)).toEqual([
      "Acme settings",
      "Side settings",
      "New organisation",
    ]);
  });
});

describe("matchScore", () => {
  it("prefers a run at the start of a word over scattered letters", () => {
    const run = matchScore("mod", "Models")!;
    const inside = matchScore("del", "Models")!;
    const scattered = matchScore("mls", "Models")!;
    expect(run).toBeGreaterThan(inside);
    expect(inside).toBeGreaterThan(scattered);
  });

  it("does not match letters out of order or missing", () => {
    expect(matchScore("sledom", "Models")).toBeNull();
    expect(matchScore("x", "Models")).toBeNull();
  });

  it("matches everything with an empty query", () => {
    expect(matchScore("  ", "Models")).toBe(0);
  });
});

describe("searchCommands", () => {
  const commands = buildCommands(me, current);

  it("keeps the group order without a query", () => {
    expect(searchCommands(commands, "").map((c) => c.group)).toEqual(commands.map((c) => c.group));
  });

  it("finds commands by label, keyword and hint", () => {
    expect(searchCommands(commands, "mod")[0]?.label).toBe("Models");
    expect(searchCommands(commands, "api keys")[0]?.label).toBe("Settings");
    expect(searchCommands(commands, "fail").slice(0, 2).map((c) => c.label)).toEqual([
      "Failed in the last hour",
      "Failed in the last 24 hours",
    ]);
    expect(searchCommands(commands, "support")[0]?.label).toBe("Support bot");
    expect(searchCommands(commands, "logout")[0]?.label).toBe("Sign out");
    expect(searchCommands(commands, "zzz")).toEqual([]);
  });
});

describe("traceIdFrom", () => {
  it("recognises a pasted trace id", () => {
    expect(traceIdFrom("  0AF7651916CD43DD8448EB211C80319C ")).toBe("0af7651916cd43dd8448eb211c80319c");
    expect(traceIdFrom("0af7651916cd43dd")).toBeNull();
    expect(traceIdFrom("models")).toBeNull();
  });
});
