import { readdirSync } from "node:fs";
import path from "node:path";
import { describe, expect, it } from "vitest";
import { REPOSITORY_URL } from "@/lib/demo/mode";
import { DECISIONS_HREF, decisions, type DocsPage, pageHref, pages, readRepositoryFile, REPOSITORY_ROOT, resolveLink } from "./catalog";
import { readDiagram } from "./diagram";
import { type Block, type Inline, parseMarkdown } from "./markdown";

const BLOB = `${REPOSITORY_URL}/blob/main`;

describe("resolveLink", () => {
  it.each([
    ["docs/ARCHITECTURE.md", "decisions/0045-dotnet-sdk.md", "page", "/docs/decisions/0045-dotnet-sdk/"],
    ["SECURITY.md", "docs/THREAT-MODEL.md#2-actors", "page", "/docs/threat-model/#2-actors"],
    ["docs/api/dashboard.md", "../decisions/", "page", DECISIONS_HREF],
    ["docs/ARCHITECTURE.md", "../sdk/python", "page", "/docs/sdk/python/"],
    ["sdk/python/README.md", `${BLOB}/docs/api/ingest.md`, "page", "/docs/api/ingest/"],
    ["docs/RELEASING.md", "../.github/workflows/publish-sdks.yml", "external", `${BLOB}/.github/workflows/publish-sdks.yml`],
    ["docs/ARCHITECTURE.md", "../web", "external", `${REPOSITORY_URL}/tree/main/web`],
    ["docs/ARCHITECTURE.md", "../#quick-start", "external", `${REPOSITORY_URL}#quick-start`],
    ["docs/ARCHITECTURE.md", "https://k6.io", "external", "https://k6.io"],
    ["docs/ARCHITECTURE.md", "#2-system-overview", "anchor", "#2-system-overview"],
    ["docs/ARCHITECTURE.md", "missing.md", "broken", `${BLOB}/docs/missing.md`],
    ["docs/ARCHITECTURE.md", "../../outside.md", "broken", "../../outside.md"],
    ["sdk/python/README.md", `${BLOB}/docs/MISSING.md`, "broken", `${BLOB}/docs/MISSING.md`],
    ["docs/ARCHITECTURE.md", "javascript:alert(1)", "broken", "javascript:alert(1)"],
    ["SECURITY.md", "mailto:security@example.com", "external", "mailto:security@example.com"],
  ])("from %s, %s is a %s link to %s", (from, href, kind, target) => {
    expect(resolveLink(from, href)).toEqual({ kind, href: target });
  });
});

describe("the catalog", () => {
  it("publishes every Markdown file in docs/", () => {
    const published = new Set(pages().map((page) => page.file));
    const files = ["docs", "docs/api", "docs/decisions"].flatMap((folder) =>
      readdirSync(path.join(REPOSITORY_ROOT, folder))
        .filter((name) => name.endsWith(".md") && name !== "0000-template.md")
        .map((name) => `${folder}/${name}`),
    );

    expect(files.filter((file) => !published.has(file))).toEqual([]);
  });

  it("gives every page its own address", () => {
    const slugs = pages().map((page) => page.slug);
    expect(new Set(slugs).size).toBe(slugs.length);
  });

  it("reads each decision's number, date and status", () => {
    for (const decision of decisions()) {
      expect(decision.slug).toMatch(new RegExp(`^decisions/${decision.number}-`));
      expect(decision.title).not.toBe("");
      expect(decision.date).toMatch(/^\d{4}-\d{2}-\d{2}$/);
      expect(decision.status.length).toBeGreaterThan(0);
      expect(decision.summary).not.toBe("");
    }
  });
});

// ---------------------------------------------------------------------------
// The corpus: every page, read the way the site reads it.
// ---------------------------------------------------------------------------

/** The inline content a block holds itself, not through blocks inside it. */
function inlinesOf(block: Block): readonly Inline[] {
  switch (block.type) {
    case "heading":
    case "paragraph":
      return block.children;
    case "table":
      return [...block.head.flat(), ...block.rows.flat(2)];
    default:
      return [];
  }
}

function nodesOf(inlines: readonly Inline[]): Inline[] {
  return inlines.flatMap((node) => (node.type === "text" || node.type === "code" ? [node] : [node, ...nodesOf(node.children)]));
}

/** Every block, with those inside lists and quotes. */
function blocksOf(blocks: readonly Block[]): Block[] {
  return blocks.flatMap((block) => [
    block,
    ...(block.type === "list" ? block.items.flatMap(blocksOf) : block.type === "quote" ? blocksOf(block.children) : []),
  ]);
}

const parsed = new Map<string, readonly Block[]>();
function read(page: DocsPage): readonly Block[] {
  let blocks = parsed.get(page.slug);
  if (!blocks) {
    blocks = parseMarkdown(readRepositoryFile(page.file));
    parsed.set(page.slug, blocks);
  }
  return blocks;
}

function anchors(page: DocsPage): Set<string> {
  return new Set(blocksOf(read(page)).flatMap((block) => (block.type === "heading" ? [block.id] : [])));
}

/** What would show on the site as stray Markdown, or lead nowhere. */
function problems(page: DocsPage): string[] {
  const blocks = blocksOf(read(page));
  const found: string[] = [];

  if (!blocks.some((block) => block.type === "heading" && block.depth === 1)) {
    found.push("no title");
  }

  for (const block of blocks) {
    if (block.type === "paragraph" && block.children[0]?.type === "text" && block.children[0].value.startsWith("|")) {
      found.push(`a table read as text: ${block.children[0].value.slice(0, 60)}`);
    }
    if (block.type === "code" && block.lang === "mermaid") {
      const { diagram, unread } = readDiagram(block.value);
      if (!diagram || unread.length > 0) {
        found.push(`a diagram not read in full: ${unread.join(" / ")}`);
      }
    }
  }

  for (const node of nodesOf(blocks.flatMap(inlinesOf))) {
    if (node.type === "text") {
      for (const leftover of ["**", "`", "]("]) {
        if (node.value.includes(leftover)) {
          found.push(`stray ${leftover} in: ${node.value.slice(0, 80)}`);
        }
      }
    }

    if (node.type === "link") {
      const target = resolveLink(page.file, node.href);
      const [address = "", fragment] = target.href.split("#");
      if (target.kind === "broken") {
        found.push(`a link that leads nowhere: ${node.href}`);
      } else if (target.kind === "anchor" && !anchors(page).has(fragment ?? "")) {
        found.push(`a link to a missing heading: ${node.href}`);
      } else if (target.kind === "page" && fragment !== undefined) {
        const other = pages().find((candidate) => pageHref(candidate) === address);
        if (!other || !anchors(other).has(fragment)) {
          found.push(`a link to a missing heading: ${node.href}`);
        }
      }
    }
  }

  return found;
}

describe("every published page", () => {
  it.each(pages().map((page) => [page.file, page] as const))("reads %s in full, with every link going somewhere", (_, page) => {
    expect(problems(page)).toEqual([]);
  });
});
