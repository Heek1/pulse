import { describe, expect, it } from "vitest";
import { mark, occurrences, type Piece, queryWords, searchDocs, type SearchHit, type SearchIndex, snippet, stem } from "./search";

const INDEX: SearchIndex = {
  pages: [
    { title: "Python SDK", href: "/docs/sdk/python/", group: "SDKs", decision: false },
    { title: "Budget Guard", href: "/docs/decisions/0026-budget-guard/", group: "Decisions", decision: true },
    { title: "Ingest API", href: "/docs/api/ingest/", group: "APIs", decision: false },
  ],
  sections: [
    { page: 0, id: "", heading: "Python SDK", text: "Observability for LLM applications." },
    { page: 0, id: "budget-guard", heading: "Budget Guard", text: "The SDK applies the policy of the project." },
    { page: 0, id: "model-clients", heading: "Model clients", text: "Streams pass every chunk through. Set session_ref to group them." },
    { page: 1, id: "", heading: "Budget Guard", text: "Status: accepted" },
    { page: 1, id: "context", heading: "Context", text: "A budget is spent before anyone looks at a chart." },
    { page: 1, id: "decision", heading: "Decision", text: "One budget per project, with a policy." },
    { page: 1, id: "consequences", heading: "Consequences", text: "Budgets are a brake, not a quota." },
    { page: 1, id: "alternatives", heading: "Alternatives", text: "A budget per key." },
    { page: 2, id: "", heading: "Ingest API", text: "POST /v1/spans takes a batch." },
    { page: 2, id: "over-grpc", heading: "Over gRPC", text: "The same spans on port 4317." },
  ],
};

const shown = (pieces: readonly Piece[]) => pieces.map((piece) => (piece.match ? `[${piece.text}]` : piece.text)).join("");
const hrefs = (query: string, limit?: number) => searchDocs(INDEX, query, limit).hits.map((hit: SearchHit) => hit.href);

describe("queryWords", () => {
  it("lower-cases words and drops repeats, punctuation and the filler of a question", () => {
    expect(queryWords("  Why is gRPC, (gRPC)?  ")).toEqual(["grpc"]);
    expect(queryWords("How do I set PULSE_GUARD_ON_ERROR?")).toEqual(["set", "pulse_guard_on_error"]);
    expect(queryWords("gen_ai.prompt /v1/spans")).toEqual(["gen_ai.prompt", "v1/spans"]);
  });

  it("keeps the filler when there is nothing else, and nothing of bare punctuation", () => {
    expect(queryWords("how to")).toEqual(["how", "to"]);
    expect(queryWords(" ?? - ")).toEqual([]);
  });
});

describe("matching", () => {
  it("finds the starts of words, parts of names included", () => {
    expect(occurrences("budgets and a budget", "budget")).toEqual([0, 14]);
    expect(occurrences("session_ref, preferred", "ref")).toEqual([8]);
    expect(occurrences("refused", "used")).toEqual([]);
  });

  it("drops an ending only from a word that stays long enough", () => {
    expect(["streaming", "caching", "streams", "retried", "keys", "used", "ring"].map(stem)).toEqual([
      "stream",
      "cach",
      "stream",
      "retri",
      "keys",
      "used",
      "ring",
    ]);
  });
});

describe("searchDocs", () => {
  it("finds nothing without a word", () => {
    expect(searchDocs(INDEX, "  ")).toEqual({ hits: [], complete: true });
    expect(searchDocs(INDEX, "zzzz")).toEqual({ hits: [], complete: true });
  });

  it("puts names before text and guides before decisions, with three results a page at most", () => {
    expect(hrefs("budget")).toEqual([
      "/docs/sdk/python/#budget-guard",
      "/docs/decisions/0026-budget-guard/",
      "/docs/decisions/0026-budget-guard/#context",
      "/docs/decisions/0026-budget-guard/#decision",
    ]);
    expect(hrefs("budget", 2)).toHaveLength(2);
  });

  it("lists a page once when only its title matches", () => {
    expect(hrefs("python")).toEqual(["/docs/sdk/python/"]);
  });

  it("wants every word, in the section or its page's title", () => {
    expect(hrefs("python policy")).toEqual(["/docs/sdk/python/#budget-guard"]);
    expect(searchDocs(INDEX, "python policy").complete).toBe(true);
  });

  it("tries words without their endings when none match as typed", () => {
    expect(hrefs("streaming")).toEqual(["/docs/sdk/python/#model-clients"]);
  });

  it("then shows what has all words but one, and says so", () => {
    const { hits, complete } = searchDocs(INDEX, "grpc port kubernetes");
    expect(hits.map((hit) => hit.href)).toEqual(["/docs/api/ingest/#over-grpc"]);
    expect(complete).toBe(false);
  });

  it("marks the matches in a hit's title, heading and snippet", () => {
    const [hit] = searchDocs(INDEX, "budget polic").hits;
    expect(shown(hit!.title)).toBe("Python SDK");
    expect(shown(hit!.heading!)).toBe("[Budget] Guard");
    expect(shown(hit!.snippet)).toBe("The SDK applies the [polic]y of the project.");
    expect(searchDocs(INDEX, "ingest").hits[0]!.heading).toBeNull();
  });
});

describe("mark", () => {
  it("joins matches that touch or overlap, and keeps every letter", () => {
    expect(shown(mark("gen_ai.prompt.name", ["gen_ai.prompt", "prompt"]))).toBe("[gen_ai.prompt].name");
    expect(shown(mark("No match", ["other"]))).toBe("No match");
    expect(mark("", ["a"])).toEqual([]);
  });

  it("marks nothing when lower case would move the letters", () => {
    expect(shown(mark("İstanbul budget", ["budget"]))).toBe("İstanbul budget");
  });
});

describe("snippet", () => {
  const filler = "lorem ipsum dolor sit amet ".repeat(12);

  it("shows a short text whole", () => {
    expect(shown(snippet("A budget per key.", ["budget"]))).toBe("A [budget] per key.");
  });

  it("cuts a long text at spaces around the place with most of the words", () => {
    const text = `${filler}a key alone ${filler}the key of a budget ${filler}`;
    const cut = shown(snippet(text, ["budget", "key"]));
    expect(cut).toMatch(/^….*the \[key\] of a \[budget\] lorem.*…$/);
    expect(cut.length).toBeLessThan(170);
    expect(text).toContain(cut.replace(/[[\]…]/g, ""));
  });

  it("starts at the beginning when no word is in the text", () => {
    expect(shown(snippet(filler, ["budget"]))).toMatch(/^lorem ipsum .*…$/);
  });
});
