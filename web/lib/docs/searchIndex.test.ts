import { gzipSync } from "node:zlib";
import { describe, expect, it } from "vitest";
import { pageHref, pages, readRepositoryFile } from "./catalog";
import { parseMarkdown } from "./markdown";
import { searchDocs } from "./search";
import { buildSearchIndex, sectionsOf } from "./searchIndex";

describe("sectionsOf", () => {
  it("cuts a page at its headings, with the text of everything under them", () => {
    const blocks = parseMarkdown(
      [
        "# The title",
        "Opening *words*.",
        "## A `setting`",
        "- one",
        "  - two",
        "",
        "> quoted",
        "",
        "| Name | Meaning |",
        "|---|---|",
        "| `limit` | How many |",
        "",
        "```python",
        "pulse.init()",
        "```",
        "```mermaid",
        "flowchart LR",
        "```",
        "### Deeper",
        "[A link](https://example.com)",
      ].join("\n"),
    );

    expect(sectionsOf("Name", blocks, 3)).toEqual([
      { page: 3, id: "", heading: "Name", text: "Opening words." },
      { page: 3, id: "a-setting", heading: "A setting", text: "one two quoted Name Meaning limit How many pulse.init()" },
      { page: 3, id: "deeper", heading: "Deeper", text: "A link" },
    ]);
  });
});

describe("the index", () => {
  const index = buildSearchIndex();
  const first = (query: string) => searchDocs(index, query).hits[0]?.href;

  it("has every page, and an anchor for each of its headings", () => {
    expect(index.pages.map((page) => page.href)).toEqual(pages().map(pageHref));
    for (const [at, page] of pages().entries()) {
      const anchors = parseMarkdown(readRepositoryFile(page.file)).flatMap((b) => (b.type === "heading" && b.depth > 1 ? [b.id] : []));
      expect(index.sections.filter((s) => s.page === at).map((s) => s.id)).toEqual(["", ...anchors]);
    }
  });

  it("stays small enough to load when the search opens", () => {
    expect(gzipSync(JSON.stringify(index)).length).toBeLessThan(250_000);
  });

  it("answers what readers ask", () => {
    expect(first("why grpc")).toBe("/docs/api/ingest/#over-grpc");
    expect(first("how do I report a vulnerability")).toBe("/docs/security/#reporting-a-vulnerability");
    expect(first("webhook signature")).toBe("/docs/api/dashboard/#webhooks");
    expect(first("0026")).toBe("/docs/decisions/0026-budget-guard/");
    expect(searchDocs(index, "PULSE_GUARD_ON_ERROR").hits.map((hit) => hit.href)).toEqual(
      expect.arrayContaining(["/docs/sdk/python/#configuration", "/docs/sdk/typescript/#configuration", "/docs/sdk/dotnet/#configuration"]),
    );
  });
});
