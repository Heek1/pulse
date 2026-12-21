/**
 * Searches the docs in the browser (docs/decisions/0050-docs-search.md).
 *
 * The index is written at build time by searchIndex.ts. Nothing here reads
 * files, so this module is all the search box loads besides the index.
 */

/** A page as the index names it. */
export interface IndexedPage {
  readonly title: string;
  readonly href: string;
  /** Its section in the navigation, such as "APIs". */
  readonly group: string;
  /** Decision records come after guides that match as well. */
  readonly decision: boolean;
}

/** A part of a page under one heading; its opening part, before the first one, has the page's title and no anchor. */
export interface IndexedSection {
  /** The page's place in `pages`. */
  readonly page: number;
  readonly id: string;
  readonly heading: string;
  readonly text: string;
}

export interface SearchIndex {
  readonly pages: readonly IndexedPage[];
  readonly sections: readonly IndexedSection[];
}

/** A piece of a snippet or a heading, and whether the query matched it. */
export interface Piece {
  readonly text: string;
  readonly match: boolean;
}

export interface SearchHit {
  readonly href: string;
  readonly page: IndexedPage;
  readonly title: readonly Piece[];
  /** The section's heading; null for the opening part of a page. */
  readonly heading: readonly Piece[] | null;
  readonly snippet: readonly Piece[];
}

export interface SearchResult {
  readonly hits: readonly SearchHit[];
  /** False when nothing has every word and the hits have all but one. */
  readonly complete: boolean;
}

export const MAX_HITS = 20;
const MAX_PER_PAGE = 3;
const MAX_WORDS = 8;
const SNIPPET_LENGTH = 150;

/** A page's title counts in full for its opening part, and a little for its other sections. */
const TITLE_WEIGHT = 8;
const PAGE_WEIGHT = 2;
const HEADING_WEIGHT = 6;
const TEXT_WEIGHT = 1;
const DECISION_FACTOR = 0.75;

/** Words of a question that say nothing about its subject. */
const FILLER = new Set(
  "a an and are be can do does for from how i in is it my not of on or should the there to use what when where which why with".split(" "),
);

/** The words of a query, lower-cased, without the punctuation around them and the filler of a question. */
export function queryWords(query: string): string[] {
  const words = query
    .toLowerCase()
    .split(/\s+/)
    .map((word) => word.replace(/^[^\p{L}\p{N}]+|[^\p{L}\p{N}]+$/gu, ""))
    .filter((word) => word !== "");
  const telling = words.filter((word) => !FILLER.has(word));
  return [...new Set(telling.length > 0 ? telling : words)].slice(0, MAX_WORDS);
}

/** A word without its ending, so "streaming" finds streams and "caching" finds the cache. */
export function stem(word: string): string {
  const short = word.replace(/(?:ing|ed|es|s)$/, "");
  return short.length >= 4 ? short : word;
}

const isWordChar = (char: string | undefined) => char !== undefined && /[\p{L}\p{N}]/u.test(char);

/** Where `word` starts a word of `text`, both lower-cased. `_`, `.` and `-` end a word, so parts of names match too. */
export function occurrences(text: string, word: string): number[] {
  const found: number[] = [];
  for (let at = text.indexOf(word); at >= 0; at = text.indexOf(word, at + word.length)) {
    if (!isWordChar(text[at - 1])) {
      found.push(at);
    }
  }
  return found;
}

/** How well `word` matches a text: whole words count double, and more matches count for less and less. */
function strength(text: string, word: string): number {
  const found = occurrences(text, word);
  if (found.length === 0) {
    return 0;
  }

  const whole = found.some((at) => !isWordChar(text[at + word.length]));
  return (whole ? 2 : 1) * (1 + Math.log2(found.length) / 4);
}

interface Scored {
  readonly section: IndexedSection;
  readonly page: IndexedPage;
  readonly score: number;
}

/** How well a section answers the words, or 0 when it misses more of them than it may. */
function score(section: IndexedSection, page: IndexedPage, words: readonly string[], phrase: string, misses: number): number {
  const title = page.title.toLowerCase();
  const opening = section.id === "";
  const heading = opening ? "" : section.heading.toLowerCase();
  const text = section.text.toLowerCase();

  let total = 0;
  let missed = 0;
  let here = false;
  for (const word of words) {
    const inTitle = strength(title, word);
    const inHeading = strength(heading, word);
    const inText = strength(text, word);
    if (inTitle + inHeading + inText === 0) {
      missed += 1;
      if (missed > misses) {
        return 0;
      }
    }

    here ||= inHeading + inText > 0;
    total += inTitle * (opening ? TITLE_WEIGHT : PAGE_WEIGHT) + inHeading * HEADING_WEIGHT + inText * TEXT_WEIGHT;
  }

  // Only the title matched: the page is worth listing once, not each of its sections.
  if (!here && !opening) {
    return 0;
  }

  if (words.length > 1) {
    const inName = heading.includes(phrase) || (opening && title.includes(phrase));
    total += inName ? HEADING_WEIGHT : text.includes(phrase) ? 3 : 0;
  }

  return page.decision ? total * DECISION_FACTOR : total;
}

/**
 * The sections that match a query, best first; none for a query without a word.
 *
 * Every word has to match as it was typed. If no section has them all, their
 * endings are dropped, and then one of the words may be missing.
 */
export function searchDocs(index: SearchIndex, query: string, limit = MAX_HITS): SearchResult {
  const words = queryWords(query);
  const stems = [...new Set(words.map(stem))];
  for (const [forms, misses] of [
    [words, 0],
    [stems, 0],
    [stems, 1],
  ] as const) {
    // A single word cannot be the one that is missing.
    const hits = forms.length > misses ? rank(index, forms, misses, limit) : [];
    if (hits.length > 0) {
      return { hits, complete: misses === 0 };
    }
  }

  return { hits: [], complete: true };
}

function rank(index: SearchIndex, words: readonly string[], misses: number, limit: number): SearchHit[] {
  const phrase = words.join(" ");
  const scored: Scored[] = [];
  for (const section of index.sections) {
    const page = index.pages[section.page];
    const value = page ? score(section, page, words, phrase, misses) : 0;
    if (page && value > 0) {
      scored.push({ section, page, score: value });
    }
  }

  // The sort is stable: equal scores keep the order of the site.
  scored.sort((a, b) => b.score - a.score);
  const perPage = new Map<number, number>();
  const hits: SearchHit[] = [];
  for (const { section, page } of scored) {
    const listed = perPage.get(section.page) ?? 0;
    if (listed === MAX_PER_PAGE) {
      continue;
    }

    perPage.set(section.page, listed + 1);
    hits.push({
      href: section.id === "" ? page.href : `${page.href}#${section.id}`,
      page,
      title: mark(page.title, words),
      heading: section.id === "" ? null : mark(section.heading, words),
      snippet: snippet(section.text, words),
    });
    if (hits.length === limit) {
      break;
    }
  }

  return hits;
}

/** A text cut into matched and other pieces. */
export function mark(text: string, words: readonly string[]): Piece[] {
  const lower = text.toLowerCase();
  // A few letters change length in lower case; then nothing is marked rather than the wrong letters.
  const ranges =
    lower.length === text.length
      ? words.flatMap((word) => occurrences(lower, word).map((at) => [at, at + word.length] as const)).sort((a, b) => a[0] - b[0])
      : [];

  const pieces: Piece[] = [];
  let at = 0;
  for (const [start, end] of ranges) {
    if (end <= at) {
      continue;
    }

    const from = Math.max(start, at);
    if (from > at) {
      pieces.push({ text: text.slice(at, from), match: false });
    }

    const last = pieces.at(-1);
    if (last?.match && from === at) {
      pieces[pieces.length - 1] = { text: last.text + text.slice(from, end), match: true };
    } else {
      pieces.push({ text: text.slice(from, end), match: true });
    }

    at = end;
  }

  if (at < text.length) {
    pieces.push({ text: text.slice(at), match: false });
  }

  return pieces;
}

/** The part of a text where most of the words are, cut at spaces, with the matches marked. */
export function snippet(text: string, words: readonly string[], length = SNIPPET_LENGTH): Piece[] {
  if (text.length <= length) {
    return mark(text, words);
  }

  const lower = text.toLowerCase();
  const found = words.flatMap((word, index) => occurrences(lower, word).map((at) => ({ at, index }))).sort((a, b) => a.at - b.at);
  let best = 0;
  let most = 0;
  for (const { at } of found) {
    const seen = new Set(found.filter((other) => other.at >= at && other.at < at + length - 40).map((other) => other.index)).size;
    if (seen > most) {
      most = seen;
      best = at;
    }
  }

  // Some words before the match, so it reads as part of a sentence.
  let start = Math.max(0, best - 40);
  if (start > 0) {
    const space = text.indexOf(" ", start);
    start = space >= 0 && space < best ? space + 1 : best;
  }

  let end = Math.min(text.length, start + length);
  if (end < text.length) {
    const space = text.lastIndexOf(" ", end);
    end = space > best ? space : end;
  }

  const part = text.slice(start, end);
  const before = start > 0 && !part.startsWith("…") ? "…" : "";
  const after = end < text.length && !part.endsWith("…") ? "…" : "";
  return mark(before + part + after, words);
}
