/**
 * Writes the index the docs are searched with, at build time
 * (docs/decisions/0050-docs-search.md).
 */
import { isDecision, pageHref, pageName, pages, readRepositoryFile, sectionOf } from "./catalog";
import { type Block, parseMarkdown, plainText } from "./markdown";
import type { IndexedSection, SearchIndex } from "./search";

/** The text of a block, blocks inside it included. */
function blockText(block: Block): string[] {
  switch (block.type) {
    case "heading":
    case "paragraph":
      return [plainText(block.children)];
    case "code":
      // A diagram is read as a figure on its page; its source says nothing to a reader.
      return block.lang === "mermaid" ? [] : [block.value];
    case "list":
      return block.items.flatMap((item) => item.flatMap(blockText));
    case "quote":
      return block.children.flatMap(blockText);
    case "table":
      return [block.head, ...block.rows].map((row) => row.map(plainText).join(" "));
    case "rule":
      return [];
  }
}

/** A page's sections, one for each heading and one for what stands before the first. */
export function sectionsOf(title: string, blocks: readonly Block[], page: number): IndexedSection[] {
  const sections: { id: string; heading: string; text: string[] }[] = [{ id: "", heading: title, text: [] }];
  for (const block of blocks) {
    if (block.type !== "heading") {
      sections.at(-1)?.text.push(...blockText(block));
    } else if (block.depth > 1) {
      sections.push({ id: block.id, heading: plainText(block.children), text: [] });
    }
  }

  return sections.map(({ id, heading, text }) => ({ page, id, heading, text: text.join(" ").replace(/\s+/g, " ").trim() }));
}

/** Every section of every published page, in the order of the site. */
export function buildSearchIndex(): SearchIndex {
  const all = pages();
  return {
    pages: all.map((page) => ({ title: pageName(page), href: pageHref(page), group: sectionOf(page), decision: isDecision(page) })),
    sections: all.flatMap((page, at) => sectionsOf(pageName(page), parseMarkdown(readRepositoryFile(page.file)), at)),
  };
}
