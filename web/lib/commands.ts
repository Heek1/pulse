/**
 * The command palette's commands: pages of the current project, quick trace
 * views, every project and organisation the user can open, and the account.
 * Matching is fuzzy, so "mod" finds Models and "fail" the failed traces.
 */
import type { ProjectContext } from "@/components/providers/MeProvider";
import type { Me } from "./api/types";
import { parseQuestion, type KnownModel } from "./ask/parse";
import { askToParams, describeAsk } from "./ask/query";
import { DEMO } from "./demo/mode";
import { tracesHref } from "./traceFilters";

export type CommandGroup = "Pages" | "Traces" | "Projects" | "Organisations" | "Account";

/** Groups in the order the palette lists them. */
export const GROUPS: readonly CommandGroup[] = ["Pages", "Traces", "Projects", "Organisations", "Account"];

export interface Command {
  id: string;
  group: CommandGroup;
  label: string;
  /** Muted text on the right: the organisation of a project, say. */
  hint?: string;
  /** More words that should find it, such as "api keys" for Settings. */
  keywords?: readonly string[];
  /** Where it goes; commands without one run an action. */
  href?: string;
  action?: "sign-out";
  /** Marks the page or project already open. */
  current?: boolean;
  /** What a question was read as, shown under it before it runs. */
  chips?: readonly string[];
}

/** Every command for this user, the current project's first. */
export function buildCommands(me: Me, current: ProjectContext | null, pathname = ""): Command[] {
  const commands: Command[] = [];
  if (current) {
    const base = `/projects/${encodeURIComponent(current.project.id)}`;
    const pages: [string, string, readonly string[]][] = [
      ["traces", "Traces", ["requests", "list", "waterfall", "live"]],
      ["sessions", "Sessions", ["conversations", "chats", "threads", "turns"]],
      ["users", "Users", ["customers", "people", "who", "cost per user", "top spenders", "accounts"]],
      ["errors", "Errors", ["failures", "exceptions", "bugs", "crashes", "issues", "what broke", "new errors"]],
      ["models", "Models", ["cost", "spend", "latency", "charts"]],
      ["models/swap", "Model swap simulator", ["what if", "cheaper", "price", "compare", "switch model"]],
      ["prompts", "Prompts", ["prompt versions", "templates", "compare versions", "rollout", "a/b", "regression"]],
      ["ask", "Ask Pulse", ["question", "query", "how much", "how many", "plain words"]],
      ["privacy", "Privacy Shield", ["pii", "personal data", "masked", "redacted", "gdpr", "emails"]],
      ["budget", "Budget Guard", ["spend", "limit", "forecast", "cost cap", "money", "downgrade", "block"]],
      ["alerts", "Alerts", ["webhook", "notify", "incident", "on-call", "threshold", "error rate", "slack"]],
      ["evals", "Evals", ["evaluators", "checks", "quality", "pass rate", "json", "regex", "scores", "tests", "user feedback", "ratings"]],
      ["settings", "Settings", ["api keys", "members", "retention", "project"]],
    ];
    for (const [path, label, keywords] of pages) {
      const href = `${base}/${path}`;
      commands.push({
        id: `page:${path}`,
        group: "Pages",
        label,
        hint: current.project.name,
        keywords,
        href,
        current: pathname === href,
      });
    }

    const id = current.project.id;
    commands.push(
      {
        id: "traces:failed-1h",
        group: "Traces",
        label: "Failed in the last hour",
        keywords: ["errors", "status"],
        href: tracesHref(id, { range: "1h", status: "error" }),
      },
      {
        id: "traces:failed-24h",
        group: "Traces",
        label: "Failed in the last 24 hours",
        keywords: ["errors", "status", "day"],
        href: tracesHref(id, { range: "24h", status: "error" }),
      },
      {
        id: "traces:not-helpful-7d",
        group: "Traces",
        label: "Rated not helpful in the last 7 days",
        keywords: ["feedback", "thumbs down", "disliked", "complaints", "unhappy", "week"],
        href: tracesHref(id, { range: "7d", feedback: "down" }),
      },
      {
        id: "traces:7d",
        group: "Traces",
        label: "Everything in the last 7 days",
        keywords: ["week", "all"],
        href: tracesHref(id, { range: "7d" }),
      },
    );
  }

  for (const organization of me.organizations) {
    for (const project of organization.projects) {
      commands.push({
        id: `project:${project.id}`,
        group: "Projects",
        label: project.name,
        hint: organization.name,
        keywords: [project.slug, "switch", "project"],
        href: `/projects/${encodeURIComponent(project.id)}/traces`,
        current: project.id === current?.project.id,
      });
    }
  }

  for (const organization of me.organizations) {
    commands.push({
      id: `organization:${organization.id}`,
      group: "Organisations",
      label: `${organization.name} settings`,
      keywords: ["members", "invite", "organisation", "organization", "team"],
      href: `/organizations/${encodeURIComponent(organization.id)}`,
    });
  }

  commands.push(
    {
      id: "organization:new",
      group: "Organisations",
      label: "New organisation",
      keywords: ["create", "organization", "team"],
      href: "/organizations/new",
    },
  );
  if (!DEMO) {
    // The static demo has no session to end.
    commands.push({ id: "account:sign-out", group: "Account", label: "Sign out", keywords: ["log out", "logout"], action: "sign-out" });
  }

  return commands;
}

/**
 * Asks Pulse a question typed into the palette (docs/decisions/0023). The
 * command carries what the question was read as, so it shows before anything
 * runs; null when nothing in the question was understood.
 */
export function askCommand(projectId: string, text: string, models: readonly KnownModel[] = []): Command | null {
  const question = text.trim();
  if (question === "" || traceIdFrom(question) !== null) {
    return null;
  }

  const parsed = parseQuestion(question, models);
  if (!parsed.understood) {
    return null;
  }

  return {
    id: "ask",
    group: "Traces",
    label: `Ask Pulse: ${question}`,
    chips: describeAsk(parsed.query),
    href: `/projects/${encodeURIComponent(projectId)}/ask?${askToParams(parsed.query, question).toString()}`,
  };
}

const TRACE_ID = /^[0-9a-f]{32}$/i;

/** A pasted trace id (32 hex characters), lowercased, or null. */
export function traceIdFrom(query: string): string | null {
  const value = query.trim();
  return TRACE_ID.test(value) ? value.toLowerCase() : null;
}

function isWordStart(text: string, index: number): boolean {
  return index === 0 || /[\s/_.-]/.test(text[index - 1]!);
}

/**
 * How well a query matches a text, or null when it does not. A run of the
 * query inside the text beats scattered letters; matches at the start of a
 * word beat matches inside one.
 */
export function matchScore(query: string, text: string): number | null {
  const q = query.trim().toLowerCase();
  const t = text.toLowerCase();
  if (q.length === 0) {
    return 0;
  }

  const at = t.indexOf(q);
  if (at !== -1) {
    return 1_000 - at + (isWordStart(t, at) ? 200 : 0) + (at === 0 ? 100 : 0);
  }

  // Letters in order, scattered: "fh" finds "failed in the last hour".
  let score = 0;
  let from = 0;
  let previous = -2;
  for (const char of q) {
    if (char === " ") {
      continue;
    }

    const index = t.indexOf(char, from);
    if (index === -1) {
      return null;
    }

    score += 10 + (index === previous + 1 ? 15 : 0) + (isWordStart(t, index) ? 20 : 0);
    previous = index;
    from = index + 1;
  }

  return score;
}

function weighted(score: number | null, weight: number): number | null {
  return score === null ? null : score * weight;
}

/** The best score of a command for a query, over its label, hint and keywords. */
function commandScore(command: Command, query: string): number | null {
  const scores = [
    matchScore(query, command.label),
    command.hint === undefined ? null : weighted(matchScore(query, command.hint), 0.5),
    ...(command.keywords ?? []).map((keyword) => weighted(matchScore(query, keyword), 0.7)),
  ].filter((score): score is number => score !== null);
  return scores.length > 0 ? Math.max(...scores) : null;
}

/**
 * The commands that match a query: all of them in group order when it is
 * empty, otherwise the matches best first (ties keep their order).
 */
export function searchCommands(commands: readonly Command[], query: string): Command[] {
  if (query.trim().length === 0) {
    return GROUPS.flatMap((group) => commands.filter((c) => c.group === group));
  }

  return commands
    .map((command, index) => ({ command, index, score: commandScore(command, query) }))
    .filter((entry): entry is { command: Command; index: number; score: number } => entry.score !== null)
    .sort((a, b) => b.score - a.score || a.index - b.index)
    .map((entry) => entry.command);
}
