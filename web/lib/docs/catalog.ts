/**
 * What the docs site publishes, and where (docs/decisions/0047-docs-site.md).
 *
 * Pages are read at build time from the repository's Markdown. The web app is
 * built and tested from web/, so the repository is the folder above it.
 */
import { existsSync, readdirSync, readFileSync, statSync } from "node:fs";
import path from "node:path";
import { REPOSITORY_URL } from "@/lib/demo/mode";
import { type Block, type Inline, parseMarkdown, plainText } from "./markdown";

export const REPOSITORY_ROOT = path.resolve(process.cwd(), "..");

export interface DocsPage {
  /** The page's address under /docs/, such as `sdk/python` or `decisions/0047-docs-site`. */
  readonly slug: string;
  /** Its Markdown file, from the repository's root. */
  readonly file: string;
  /** Its name in the navigation and the browser's tab. */
  readonly title: string;
  /** A sentence about it, for the front page of the docs and for search engines. */
  readonly summary: string;
}

export interface DocsSection {
  readonly title: string;
  readonly pages: readonly DocsPage[];
}

export interface Decision extends DocsPage {
  /** Its number, such as `0047`. */
  readonly number: string;
  readonly date: string;
  /** Its status line, such as "accepted; the refusal of gRPC is replaced by 0043". */
  readonly status: readonly Inline[];
}

/** The guides, in the order the navigation shows them. The decisions follow, read from their folder. */
export const SECTIONS: readonly DocsSection[] = [
  {
    title: "SDKs",
    pages: [
      {
        slug: "sdk/python",
        file: "sdk/python/README.md",
        title: "Python SDK",
        summary: "pulse-llm for Python: wrap your model client, trace the steps of an agent, mask personal data and set budgets.",
      },
      {
        slug: "sdk/typescript",
        file: "sdk/typescript/README.md",
        title: "TypeScript SDK",
        summary: "pulse-llm for Node.js: the same traces, Privacy Shield and Budget Guard as the Python SDK.",
      },
      {
        slug: "sdk/dotnet",
        file: "sdk/dotnet/README.md",
        title: ".NET SDK",
        summary: "Pulse.Llm for .NET 10: model calls, traces and spans, Privacy Shield and Budget Guard, with no dependencies.",
      },
    ],
  },
  {
    title: "APIs",
    pages: [
      {
        slug: "api/ingest",
        file: "docs/api/ingest.md",
        title: "Ingest API",
        summary: "POST /v1/spans and OTLP: what the SDKs send, its limits, and how to retry.",
      },
      {
        slug: "api/dashboard",
        file: "docs/api/dashboard.md",
        title: "Dashboard API",
        summary: "The dashboard's own API: sign-in, organisations, projects and keys, traces, metrics, alerts and live updates.",
      },
    ],
  },
  {
    title: "Running Pulse",
    pages: [
      {
        slug: "architecture",
        file: "docs/ARCHITECTURE.md",
        title: "Architecture",
        summary: "How Pulse works: the ingest path, the data model, the read path, security, scaling and the milestones.",
      },
      {
        slug: "observing-pulse",
        file: "docs/OBSERVING-PULSE.md",
        title: "Observing Pulse",
        summary: "Pulse's own traces and metrics over OpenTelemetry, sent to any backend or to Pulse itself.",
      },
      {
        slug: "load-test",
        file: "docs/LOAD-TEST.md",
        title: "Load test",
        summary: "How much traffic one Pulse node takes, measured with k6, and how to repeat the test.",
      },
      {
        slug: "releasing",
        file: "docs/RELEASING.md",
        title: "Releasing Pulse and its SDKs",
        summary: "Publishing to PyPI, npm and NuGet with trusted publishing, what to do when a release fails, and how Pulse itself is released.",
      },
    ],
  },
  {
    title: "Security",
    pages: [
      {
        slug: "threat-model",
        file: "docs/THREAT-MODEL.md",
        title: "Threat model",
        summary: "What Pulse protects, its trust boundaries, and every threat by component with its mitigation.",
      },
      {
        slug: "security",
        file: "SECURITY.md",
        title: "Security policy",
        summary: "Supported versions, how to report a vulnerability, and how Pulse is protected.",
      },
    ],
  },
  {
    title: "Project",
    pages: [
      {
        slug: "contributing",
        file: "CONTRIBUTING.md",
        title: "Contributing",
        summary: "Setting up, the workflow, commit messages and the quality bar for a pull request.",
      },
    ],
  },
];

export const DECISIONS_FOLDER = "docs/decisions";
export const DECISIONS_TITLE = "Decisions";
const DECISION_FILE = /^(\d{4})-[a-z0-9-]+\.md$/;

/** Reads a file from the repository. */
export function readRepositoryFile(file: string): string {
  return readFileSync(path.join(REPOSITORY_ROOT, file), "utf8");
}

let decisionsCache: readonly Decision[] | undefined;

/** Every decision record except the template, in order. */
export function decisions(): readonly Decision[] {
  decisionsCache ??= readdirSync(path.join(REPOSITORY_ROOT, DECISIONS_FOLDER))
    .filter((name) => DECISION_FILE.test(name) && !name.startsWith("0000-"))
    .sort()
    .map((name) => readDecision(`${DECISIONS_FOLDER}/${name}`));
  return decisionsCache;
}

function readDecision(file: string): Decision {
  const blocks = parseMarkdown(readRepositoryFile(file));
  const heading = blocks.find((block) => block.type === "heading" && block.depth === 1);
  const fullTitle = heading?.type === "heading" ? plainText(heading.children) : path.posix.basename(file, ".md");
  const [, number = "", title = fullTitle] = /^(\d{4})\.\s*(.*)$/.exec(fullTitle) ?? [];
  const fields = decisionFields(blocks);

  return {
    slug: `decisions/${path.posix.basename(file, ".md")}`,
    file,
    number,
    title,
    date: plainText(fields.get("Date") ?? []),
    status: fields.get("Status") ?? [],
    summary: summarise(sectionText(blocks, "context")),
  };
}

/** The `- **Status:** …` and `- **Date:** …` lines under a decision's title. */
function decisionFields(blocks: readonly Block[]): Map<string, readonly Inline[]> {
  const fields = new Map<string, readonly Inline[]>();
  const list = blocks.find((block) => block.type === "list");
  if (list?.type !== "list") {
    return fields;
  }

  for (const item of list.items) {
    const first = item[0];
    const [label, ...rest] = first?.type === "paragraph" ? first.children : [];
    if (label?.type !== "strong") {
      continue;
    }
    const name = plainText(label.children).replace(/:$/, "");
    const [head, ...tail] = rest;
    const value = head?.type === "text" ? [{ ...head, value: head.value.replace(/^\s+/, "") }, ...tail] : rest;
    fields.set(name, value.map((node) => (node.type === "text" ? { ...node, value: node.value.replace(/\s*\n\s*/g, " ") } : node)));
  }
  return fields;
}

/** The text of the first paragraph under the heading with this anchor. */
function sectionText(blocks: readonly Block[], id: string): string {
  const start = blocks.findIndex((block) => block.type === "heading" && block.id === id);
  const paragraph = blocks.slice(start + 1).find((block) => block.type === "paragraph");
  return start >= 0 && paragraph?.type === "paragraph" ? plainText(paragraph.children) : "";
}

/** Text shortened at a word to fit a search result. */
function summarise(text: string, length = 200): string {
  const flat = text.replace(/\s+/g, " ").trim();
  if (flat.length <= length) {
    return flat;
  }
  const cut = flat.slice(0, length);
  return `${cut.slice(0, cut.lastIndexOf(" ")).replace(/[,;:.]$/, "")}…`;
}

/** Every published page: the guides, then the decisions. */
export function pages(): readonly DocsPage[] {
  return [...SECTIONS.flatMap((section) => section.pages), ...decisions()];
}

export function isDecision(page: DocsPage): page is Decision {
  return "number" in page;
}

/** A page's name where it is listed: decisions keep their number. */
export function pageName(page: DocsPage): string {
  return isDecision(page) ? `${page.number}. ${page.title}` : page.title;
}

export function findPage(slug: string): DocsPage | undefined {
  return pages().find((page) => page.slug === slug);
}

/** The section a page belongs to in the navigation. */
export function sectionOf(page: DocsPage): string {
  return SECTIONS.find((section) => section.pages.includes(page))?.title ?? DECISIONS_TITLE;
}

/** The pages before and after this one: guides lead to guides, decisions to decisions. */
export function neighbours(page: DocsPage): { readonly previous?: DocsPage; readonly next?: DocsPage } {
  const list: readonly DocsPage[] = isDecision(page) ? decisions() : SECTIONS.flatMap((section) => section.pages);
  const at = list.indexOf(page);
  return { previous: at > 0 ? list[at - 1] : undefined, next: list[at + 1] };
}

/** A page's address in the site, without the base path that Next.js adds. */
export function pageHref(page: DocsPage): string {
  return `/docs/${page.slug}/`;
}

export const DECISIONS_HREF = "/docs/decisions/";

/** Where a page's Markdown is on GitHub, to read or to edit. */
export function githubHref(file: string, mode: "blob" | "edit" = "blob"): string {
  return `${REPOSITORY_URL}/${mode}/main/${file}`;
}

// ---------------------------------------------------------------------------
// Links
// ---------------------------------------------------------------------------

export type LinkTarget =
  /** Another docs page, opened by the site's own navigation. */
  | { readonly kind: "page"; readonly href: string }
  /** A heading on the same page. */
  | { readonly kind: "anchor"; readonly href: string }
  /** GitHub or another site. */
  | { readonly kind: "external"; readonly href: string }
  /** A file that is not in the repository, or an address that is not a web page; shown as text, and kept out by the corpus test. */
  | { readonly kind: "broken"; readonly href: string };

/** The site's own address, for canonical links. */
export const SITE_URL = "https://heek1.github.io/pulse";

const SCHEME = /^[a-z][a-z0-9+.-]*:/i;
const SAFE_SCHEME = /^(?:https?:\/\/|mailto:)/i;

/**
 * Where a link written in `from` leads on the site.
 *
 * A link to a published file, relative or to the file on GitHub, opens its
 * page; a link to anything else in the repository opens it on GitHub.
 */
export function resolveLink(from: string, href: string): LinkTarget {
  if (href.startsWith("#")) {
    return { kind: "anchor", href };
  }

  const repository = [`${REPOSITORY_URL}/blob/main/`, `${REPOSITORY_URL}/tree/main/`].find((prefix) => href.startsWith(prefix));
  if ((SCHEME.test(href) || href.startsWith("//")) && !repository) {
    // Only web and mail addresses become links; `javascript:` and the like stay text.
    return SAFE_SCHEME.test(href) ? { kind: "external", href } : { kind: "broken", href };
  }

  const hashAt = href.indexOf("#");
  const fragment = hashAt < 0 ? "" : href.slice(hashAt);
  let link = (hashAt < 0 ? href : href.slice(0, hashAt)).replace(/\?.*$/, "");
  if (repository) {
    link = `/${link.slice(repository.length)}`;
  }
  try {
    link = decodeURI(link);
  } catch {
    // Kept as written; the file will not be found.
  }

  const joined = link.startsWith("/") ? link.slice(1) : path.posix.join(path.posix.dirname(from), link);
  const target = path.posix.normalize(joined === "" ? "." : joined).replace(/\/$/, "");
  if (target === ".." || target.startsWith("../")) {
    return { kind: "broken", href };
  }
  if (target === ".") {
    return { kind: "external", href: `${REPOSITORY_URL}${fragment}` };
  }

  const page = pages().find((candidate) => candidate.file === target);
  if (page) {
    return { kind: "page", href: `${pageHref(page)}${fragment}` };
  }

  const absolute = path.join(REPOSITORY_ROOT, target);
  if (!existsSync(absolute)) {
    return { kind: "broken", href: `${githubHref(target)}${fragment}` };
  }
  if (statSync(absolute).isDirectory()) {
    if (target === DECISIONS_FOLDER) {
      return { kind: "page", href: `${DECISIONS_HREF}${fragment}` };
    }
    const readme = pages().find((candidate) => candidate.file === `${target}/README.md`);
    return readme
      ? { kind: "page", href: `${pageHref(readme)}${fragment}` }
      : { kind: "external", href: `${REPOSITORY_URL}/tree/main/${encodeURI(target)}${fragment}` };
  }
  return { kind: "external", href: `${githubHref(encodeURI(target))}${fragment}` };
}
