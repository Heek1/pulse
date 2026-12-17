import { describe, expect, it } from "vitest";
import { type Block, parseInline, parseMarkdown, plainText, slugger } from "./markdown";

const text = (value: string) => ({ type: "text", value });
const code = (value: string) => ({ type: "code", value });

describe("parseInline", () => {
  it("reads code spans, keeping what is inside as it is", () => {
    expect(parseInline("run `npm ci` then `**x**`")).toEqual([text("run "), code("npm ci"), text(" then "), code("**x**")]);
    expect(parseInline("`` a ` b ``")).toEqual([code("a ` b")]);
    expect(parseInline("an ` unclosed tick")).toEqual([text("an ` unclosed tick")]);
  });

  it("reads strong and emphasis, nested too", () => {
    expect(parseInline("**Status:** accepted")).toEqual([{ type: "strong", children: [text("Status:")] }, text(" accepted")]);
    expect(parseInline("*one* and _two_")).toEqual([
      { type: "emphasis", children: [text("one")] },
      text(" and "),
      { type: "emphasis", children: [text("two")] },
    ]);
    expect(parseInline("**bold with *italic* inside**")).toEqual([
      { type: "strong", children: [text("bold with "), { type: "emphasis", children: [text("italic")] }, text(" inside")] },
    ]);
  });

  it("leaves underscores inside words and lone stars alone", () => {
    expect(parseInline("pulse_api_key and snake_case_names")).toEqual([text("pulse_api_key and snake_case_names")]);
    expect(parseInline("5 * 3 * 2")).toEqual([text("5 * 3 * 2")]);
    expect(parseInline("glob dotnet-sdk/v* tags")).toEqual([text("glob dotnet-sdk/v* tags")]);
  });

  it("reads links, with code and emphasis in their text", () => {
    expect(parseInline("see [decision 0045](decisions/0045-dotnet-sdk.md).")).toEqual([
      text("see "),
      { type: "link", href: "decisions/0045-dotnet-sdk.md", children: [text("decision 0045")] },
      text("."),
    ]);
    expect(parseInline("[`publish-sdks.yml`](../.github/workflows/publish-sdks.yml)")).toEqual([
      { type: "link", href: "../.github/workflows/publish-sdks.yml", children: [code("publish-sdks.yml")] },
    ]);
    expect(parseInline('[a](<path with spaces.md> "title")')).toEqual([{ type: "link", href: "path with spaces.md", children: [text("a")] }]);
    expect(parseInline("[x](https://en.wikipedia.org/wiki/Foo_(bar))")).toEqual([
      { type: "link", href: "https://en.wikipedia.org/wiki/Foo_(bar)", children: [text("x")] },
    ]);
  });

  it("keeps brackets that are not links as text", () => {
    expect(parseInline("[not a link] and `[a](b)`")).toEqual([text("[not a link] and "), code("[a](b)")]);
    expect(parseInline("an array [1, 2] (of two)")).toEqual([text("an array [1, 2] (of two)")]);
  });

  it("turns bare web addresses into links, without the sentence's punctuation", () => {
    expect(parseInline("Open https://heek1.github.io/pulse/. Or http://localhost:3000, then")).toEqual([
      text("Open "),
      { type: "link", href: "https://heek1.github.io/pulse/", children: [text("https://heek1.github.io/pulse/")] },
      text(". Or "),
      { type: "link", href: "http://localhost:3000", children: [text("http://localhost:3000")] },
      text(", then"),
    ]);
    expect(parseInline("(see https://status.sigstore.dev)")).toEqual([
      text("(see "),
      { type: "link", href: "https://status.sigstore.dev", children: [text("https://status.sigstore.dev")] },
      text(")"),
    ]);
    expect(parseInline("[https://a.example](https://a.example)")).toEqual([
      { type: "link", href: "https://a.example", children: [text("https://a.example")] },
    ]);
  });

  it("shows HTML and escapes as text", () => {
    expect(parseInline("<script>alert(1)</script> and \\*not emphasis\\*")).toEqual([text("<script>alert(1)</script> and *not emphasis*")]);
  });
});

describe("parseMarkdown", () => {
  it("reads headings with GitHub's anchors", () => {
    const blocks = parseMarkdown("# 0045. A .NET SDK\n\n## Quick start\n\n### `unauthorized`\n\n## Quick start\n\nTitle\n=====");
    expect(blocks.map((block) => (block.type === "heading" ? [block.depth, block.id] : block.type))).toEqual([
      [1, "0045-a-net-sdk"],
      [2, "quick-start"],
      [3, "unauthorized"],
      [2, "quick-start-1"],
      [1, "title"],
    ]);
  });

  it("joins the lines of a paragraph and ends it at a new block", () => {
    expect(parseMarkdown("one\ntwo\n- item\n\nthree")).toEqual([
      { type: "paragraph", children: [text("one\ntwo")] },
      { type: "list", ordered: false, start: 1, tight: true, items: [[{ type: "paragraph", children: [text("item")] }]] },
      { type: "paragraph", children: [text("three")] },
    ]);
  });

  it("reads fenced code with its language, also inside list items", () => {
    expect(parseMarkdown("```bash\nmake up\n\nmake test\n```")).toEqual([{ type: "code", lang: "bash", value: "make up\n\nmake test" }]);

    const [list] = parseMarkdown("- Run:\n  ```bash\n  git tag v1\n  ```\n- Done.");
    expect(list).toEqual({
      type: "list",
      ordered: false,
      start: 1,
      tight: true,
      items: [[{ type: "paragraph", children: [text("Run:")] }, { type: "code", lang: "bash", value: "git tag v1" }], [{ type: "paragraph", children: [text("Done.")] }]],
    });
  });

  it("does not read the inside of fenced code as Markdown", () => {
    expect(parseMarkdown("~~~\n# not a heading\n- not a list\n~~~")).toEqual([{ type: "code", lang: "", value: "# not a heading\n- not a list" }]);
  });

  it("nests lists by indentation and tells tight lists from loose ones", () => {
    const [tight] = parseMarkdown("1. First\n   - a\n   - b\n2. Second");
    expect(tight).toMatchObject({ type: "list", ordered: true, start: 1, tight: true });
    const items = (tight as Extract<Block, { type: "list" }>).items;
    expect(items[0]?.[1]).toMatchObject({ type: "list", ordered: false, items: [[{ children: [text("a")] }], [{ children: [text("b")] }]] });

    const [loose] = parseMarkdown("- one\n\n- two");
    expect(loose).toMatchObject({ type: "list", tight: false });

    const [paragraphs] = parseMarkdown("- one\n\n  more about one\n- two");
    expect(paragraphs).toMatchObject({ type: "list", tight: false });
  });

  it("keeps lazy continuation lines in their list item", () => {
    expect(parseMarkdown("- a long item\nthat goes on")).toEqual([
      { type: "list", ordered: false, start: 1, tight: true, items: [[{ type: "paragraph", children: [text("a long item\nthat goes on")] }]] },
    ]);
  });

  it("starts a new list when the bullet changes and keeps the start number", () => {
    expect(parseMarkdown("- a\n* b").map((block) => block.type)).toEqual(["list", "list"]);
    expect(parseMarkdown("3. three\n4. four")[0]).toMatchObject({ ordered: true, start: 3 });
  });

  it("reads quote blocks", () => {
    expect(parseMarkdown("> **Note.** One\n> two\n\nafter")).toEqual([
      { type: "quote", children: [{ type: "paragraph", children: [{ type: "strong", children: [text("Note.")] }, text(" One\ntwo")] }] },
      { type: "paragraph", children: [text("after")] },
    ]);
  });

  it("reads GitHub tables with alignment", () => {
    expect(parseMarkdown("| Job | Count |\n|:---|---:|\n| `build` | 1 |\n| publish |\n\nafter")).toEqual([
      {
        type: "table",
        align: ["left", "right"],
        head: [[text("Job")], [text("Count")]],
        rows: [
          [[code("build")], [text("1")]],
          [[text("publish")], []],
        ],
      },
      { type: "paragraph", children: [text("after")] },
    ]);
  });

  it("reads dividers but not list items that look alike", () => {
    expect(parseMarkdown("a\n\n---\n\n* * *\n\n- b").map((block) => block.type)).toEqual(["paragraph", "rule", "rule", "list"]);
  });
});

describe("slugger", () => {
  it("makes GitHub's anchors and numbers repeats", () => {
    const slug = slugger();
    expect(slug("Budget Guard (TypeScript)")).toBe("budget-guard-typescript");
    expect(slug("What's in `PulseOptions`?")).toBe("whats-in-pulseoptions");
    expect(slug("Budget Guard (TypeScript)")).toBe("budget-guard-typescript-1");
    expect(slug("Привіт, світ")).toBe("привіт-світ");
  });
});

describe("plainText", () => {
  it("drops formatting", () => {
    expect(plainText(parseInline("**Policy** for [`Pulse.Llm`](x)"))).toBe("Policy for Pulse.Llm");
  });
});
