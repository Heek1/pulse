/**
 * A reader for the Markdown in Pulse's docs (docs/decisions/0047-docs-site.md).
 *
 * It reads the subset the repository uses into a typed tree:
 * - blocks: ATX and setext headings, paragraphs, nested lists, quote blocks,
 *   fenced code, GitHub tables and dividers;
 * - inline: emphasis, code spans, links and bare web addresses.
 *
 * Everything else, HTML included, stays text. Nothing here produces markup,
 * so a page built from a document can never carry script from it.
 */

export type Inline =
  | { readonly type: "text"; readonly value: string }
  | { readonly type: "code"; readonly value: string }
  | { readonly type: "strong"; readonly children: readonly Inline[] }
  | { readonly type: "emphasis"; readonly children: readonly Inline[] }
  | { readonly type: "link"; readonly href: string; readonly children: readonly Inline[] };

export type Align = "left" | "center" | "right" | null;

export type HeadingDepth = 1 | 2 | 3 | 4 | 5 | 6;

export type Block =
  | { readonly type: "heading"; readonly depth: HeadingDepth; readonly id: string; readonly children: readonly Inline[] }
  | { readonly type: "paragraph"; readonly children: readonly Inline[] }
  | { readonly type: "code"; readonly lang: string; readonly value: string }
  | {
      readonly type: "list";
      readonly ordered: boolean;
      readonly start: number;
      /** A tight list shows its items' paragraphs without paragraph spacing, as GitHub does. */
      readonly tight: boolean;
      readonly items: readonly (readonly Block[])[];
    }
  | { readonly type: "quote"; readonly children: readonly Block[] }
  | {
      readonly type: "table";
      readonly align: readonly Align[];
      readonly head: readonly (readonly Inline[])[];
      readonly rows: readonly (readonly (readonly Inline[])[])[];
    }
  | { readonly type: "rule" };

/** Reads a document. Headings get the anchors GitHub gives them, unique within the document. */
export function parseMarkdown(source: string): Block[] {
  const lines = source.replace(/\r\n?/g, "\n").split("\n");
  return parseBlocks(lines, { slug: slugger() }).blocks;
}

/** The text of inline content without its formatting, as used for anchors and summaries. */
export function plainText(inlines: readonly Inline[]): string {
  return inlines.map((node) => (node.type === "text" || node.type === "code" ? node.value : plainText(node.children))).join("");
}

/**
 * GitHub's anchors for headings: lower case, punctuation and symbols removed
 * except `-` and `_`, spaces turned into `-`, and `-1`, `-2`… after repeats.
 */
export function slugger(): (text: string) => string {
  const seen = new Map<string, number>();
  return (text) => {
    const base = text
      .toLowerCase()
      .replace(/[^\p{L}\p{M}\p{N}\p{Pc} -]/gu, "")
      .replace(/ /g, "-");
    let slug = base;
    while (seen.has(slug)) {
      const count = (seen.get(base) ?? 0) + 1;
      seen.set(base, count);
      slug = `${base}-${count}`;
    }
    seen.set(slug, 0);
    return slug;
  };
}

// ---------------------------------------------------------------------------
// Blocks
// ---------------------------------------------------------------------------

interface Context {
  readonly slug: (text: string) => string;
}

interface Parsed {
  readonly blocks: Block[];
  /** Whether a blank line separates two of these blocks, which makes the list holding them loose. */
  readonly gaps: boolean;
}

const FENCE = /^( {0,3})(`{3,}|~{3,})[ \t]*(.*?)[ \t]*$/;
const HEADING = /^ {0,3}(#{1,6})(?:[ \t]+(.*?))?(?:[ \t]+#+)?[ \t]*$/;
const RULE = /^ {0,3}(?:(?:-[ \t]*){3,}|(?:\*[ \t]*){3,}|(?:_[ \t]*){3,})$/;
const SETEXT = /^ {0,3}(=+|-+)[ \t]*$/;
const QUOTE = /^ {0,3}> ?/;
const BULLET = /^( {0,3})([-*+])(?:( +)(.*))?$/;
const ORDERED = /^( {0,3})(\d{1,9})([.)])(?:( +)(.*))?$/;
const DELIMITER_ROW = /^ {0,3}\|?[ \t]*:?-+:?[ \t]*(?:\|[ \t]*:?-+:?[ \t]*)*\|?[ \t]*$/;

function isBlank(line: string): boolean {
  return line.trim() === "";
}

function indentOf(line: string): number {
  return line.length - line.trimStart().length;
}

/** The line that closes a fence opened with `marker`. */
function fenceCloser(marker: string): RegExp {
  return new RegExp(`^ {0,3}${marker.startsWith("`") ? "`" : "~"}{${marker.length},}[ \\t]*$`);
}

function parseBlocks(lines: readonly string[], context: Context): Parsed {
  const blocks: Block[] = [];
  let gaps = false;
  let blank = false;
  let i = 0;

  while (i < lines.length) {
    const line = lines[i] ?? "";
    if (isBlank(line)) {
      blank = true;
      i++;
      continue;
    }

    if (blank && blocks.length > 0) {
      gaps = true;
    }
    blank = false;

    const [block, next] = parseBlock(lines, i, context);
    blocks.push(block);
    i = next;
  }

  return { blocks, gaps };
}

/** Reads the block that starts at line `i`; returns it and the line after it. */
function parseBlock(lines: readonly string[], i: number, context: Context): [Block, number] {
  const line = lines[i] ?? "";

  const fence = FENCE.exec(line);
  if (fence && !(fence[2]?.startsWith("`") && fence[3]?.includes("`"))) {
    return parseFence(lines, i, fence);
  }

  const heading = HEADING.exec(line);
  if (heading) {
    const children = parseInline(heading[2] ?? "");
    const depth = (heading[1] ?? "#").length as HeadingDepth;
    return [{ type: "heading", depth, id: context.slug(plainText(children)), children }, i + 1];
  }

  if (RULE.test(line)) {
    return [{ type: "rule" }, i + 1];
  }

  if (QUOTE.test(line)) {
    return parseQuote(lines, i, context);
  }

  if (listMarker(line)) {
    return parseList(lines, i, context);
  }

  if (line.includes("|") && DELIMITER_ROW.test(lines[i + 1] ?? "")) {
    const table = parseTable(lines, i);
    if (table) {
      return table;
    }
  }

  return parseParagraph(lines, i, context);
}

function parseFence(lines: readonly string[], i: number, open: RegExpExecArray): [Block, number] {
  const indent = (open[1] ?? "").length;
  const close = fenceCloser(open[2] ?? "```");
  const lang = (open[3] ?? "").split(/\s+/)[0] ?? "";

  const body: string[] = [];
  let j = i + 1;
  for (; j < lines.length; j++) {
    const line = lines[j] ?? "";
    if (close.test(line)) {
      j++;
      break;
    }
    body.push(line.slice(Math.min(indent, indentOf(line))));
  }

  return [{ type: "code", lang, value: body.join("\n") }, j];
}

/** Whether a line starts a block other than a paragraph, and so ends the paragraph before it. */
function interruptsParagraph(line: string): boolean {
  if (FENCE.test(line) || HEADING.test(line) || RULE.test(line) || QUOTE.test(line)) {
    return true;
  }

  const marker = listMarker(line);
  // As in CommonMark, an empty item, or a numbered list that does not start at 1, cannot interrupt a paragraph.
  return marker !== null && marker.content.trim() !== "" && (!marker.ordered || marker.start === 1);
}

function parseParagraph(lines: readonly string[], i: number, context: Context): [Block, number] {
  const text: string[] = [(lines[i] ?? "").trim()];
  let j = i + 1;
  for (; j < lines.length; j++) {
    const line = lines[j] ?? "";
    const setext = SETEXT.exec(line);
    if (setext) {
      const children = parseInline(text.join("\n"));
      const depth = (setext[1] ?? "=").startsWith("=") ? 1 : 2;
      return [{ type: "heading", depth, id: context.slug(plainText(children)), children }, j + 1];
    }
    if (isBlank(line) || interruptsParagraph(line)) {
      break;
    }
    text.push(line.trim());
  }

  return [{ type: "paragraph", children: parseInline(text.join("\n")) }, j];
}

function parseQuote(lines: readonly string[], i: number, context: Context): [Block, number] {
  const inner: string[] = [];
  let j = i;
  for (; j < lines.length; j++) {
    const line = lines[j] ?? "";
    if (QUOTE.test(line)) {
      inner.push(line.replace(QUOTE, ""));
    } else if (!isBlank(line) && !interruptsParagraph(line) && !isBlank(inner.at(-1) ?? "")) {
      // A lazy continuation line of the quote's last paragraph.
      inner.push(line);
    } else {
      break;
    }
  }

  return [{ type: "quote", children: parseBlocks(inner, context).blocks }, j];
}

interface Marker {
  readonly ordered: boolean;
  /** The bullet character, or the delimiter after the number. */
  readonly char: string;
  readonly start: number;
  /** The column where the item's content starts. */
  readonly contentIndent: number;
  /** The item's first line, without the marker. */
  readonly content: string;
}

function listMarker(line: string): Marker | null {
  if (RULE.test(line)) {
    return null;
  }

  const bullet = BULLET.exec(line);
  const ordered = bullet ? null : ORDERED.exec(line);
  const match = bullet ?? ordered;
  if (!match) {
    return null;
  }

  const indent = (match[1] ?? "").length;
  const markerWidth = bullet ? 1 : (match[2] ?? "").length + 1;
  const spaces = (bullet ? match[3] : match[4]) ?? "";
  const rest = (bullet ? match[4] : match[5]) ?? "";
  // Content after five or more spaces is indented code, so the content column is one space after the marker.
  const width = rest === "" || spaces.length > 4 ? 1 : spaces.length;

  return {
    ordered: !bullet,
    char: bullet ? (match[2] ?? "-") : (match[3] ?? "."),
    start: bullet ? 1 : Number(match[2]),
    contentIndent: indent + markerWidth + width,
    content: spaces.length > 4 ? spaces.slice(1) + rest : rest,
  };
}

function parseList(lines: readonly string[], i: number, context: Context): [Block, number] {
  const first = listMarker(lines[i] ?? "");
  if (!first) {
    throw new Error("parseList needs a list item");
  }

  const items: string[][] = [];
  let current: string[] = [first.content];
  let contentIndent = first.contentIndent;
  let closer: RegExp | null = null;
  let loose = false;
  let blank = false;
  let end = i + 1;

  // Keeps track of fenced code inside the item, whose lines are never list items or lazy text.
  const track = (content: string) => {
    if (closer) {
      if (closer.test(content)) {
        closer = null;
      }
      return;
    }
    const open = FENCE.exec(content);
    if (open) {
      closer = fenceCloser(open[2] ?? "```");
    }
  };
  track(first.content);

  for (let j = i + 1; j < lines.length; j++) {
    const line = lines[j] ?? "";
    if (isBlank(line)) {
      current.push("");
      blank = true;
      continue;
    }

    if (indentOf(line) >= contentIndent) {
      const content = line.slice(contentIndent);
      current.push(content);
      track(content);
      blank = false;
      end = j + 1;
      continue;
    }

    const next = closer ? null : listMarker(line);
    if (next && next.ordered === first.ordered && next.char === first.char) {
      items.push(current);
      loose ||= blank;
      current = [next.content];
      contentIndent = next.contentIndent;
      track(next.content);
      blank = false;
      end = j + 1;
      continue;
    }

    if (!blank && !closer && !interruptsParagraph(line)) {
      // A lazy continuation line of the item's last paragraph.
      current.push(line.trim());
      end = j + 1;
      continue;
    }

    break;
  }
  items.push(current);

  const parsed = items.map((item) => {
    while (item.length > 0 && isBlank(item.at(-1) ?? "")) {
      item.pop();
    }
    return parseBlocks(item, context);
  });
  loose ||= parsed.some((item) => item.gaps);

  return [{ type: "list", ordered: first.ordered, start: first.start, tight: !loose, items: parsed.map((item) => item.blocks) }, end];
}

function splitRow(line: string): string[] {
  let row = line.trim();
  if (row.startsWith("|")) {
    row = row.slice(1);
  }
  if (row.endsWith("|") && !row.endsWith("\\|")) {
    row = row.slice(0, -1);
  }

  const cells: string[] = [];
  let cell = "";
  for (let k = 0; k < row.length; k++) {
    const char = row[k];
    if (char === "\\" && row[k + 1] === "|") {
      cell += "|";
      k++;
    } else if (char === "|") {
      cells.push(cell.trim());
      cell = "";
    } else {
      cell += char;
    }
  }
  cells.push(cell.trim());
  return cells;
}

function parseTable(lines: readonly string[], i: number): [Block, number] | null {
  const head = splitRow(lines[i] ?? "");
  const delimiters = splitRow(lines[i + 1] ?? "");
  if (head.length !== delimiters.length) {
    return null;
  }

  const align: Align[] = delimiters.map((cell) => {
    const left = cell.startsWith(":");
    const right = cell.endsWith(":");
    return left && right ? "center" : right ? "right" : left ? "left" : null;
  });

  const rows: Inline[][][] = [];
  let j = i + 2;
  for (; j < lines.length; j++) {
    const line = lines[j] ?? "";
    if (isBlank(line) || interruptsParagraph(line)) {
      break;
    }
    const cells = splitRow(line);
    rows.push(head.map((_, column) => parseInline(cells[column] ?? "")));
  }

  return [{ type: "table", align, head: head.map((cell) => parseInline(cell)), rows }, j];
}

// ---------------------------------------------------------------------------
// Inline
// ---------------------------------------------------------------------------

interface Delimiter {
  readonly kind: "delimiter";
  readonly char: "*" | "_";
  count: number;
  readonly original: number;
  readonly canOpen: boolean;
  canClose: boolean;
}

type Piece = { readonly kind: "node"; readonly node: Inline } | Delimiter;

const PUNCTUATION = /[\p{P}\p{S}]/u;
const ESCAPABLE = /[!"#$%&'()*+,\-./:;<=>?@[\\\]^_`{|}~]/;
const BARE_URL = /^https?:\/\/[^\s<]+/i;

function isSpace(char: string | undefined): boolean {
  return char === undefined || /\s/.test(char);
}

function isPunctuation(char: string | undefined): boolean {
  return char !== undefined && PUNCTUATION.test(char);
}

/**
 * Reads inline content: code spans, links, bare web addresses and emphasis.
 * Inside a link's text (`links` false) nothing else becomes a link, since links cannot nest.
 */
export function parseInline(text: string, links = true): Inline[] {
  const pieces: Piece[] = [];
  let buffer = "";
  const flush = () => {
    if (buffer !== "") {
      pieces.push({ kind: "node", node: { type: "text", value: buffer } });
      buffer = "";
    }
  };

  let p = 0;
  while (p < text.length) {
    const char = text[p] ?? "";

    if (char === "\\" && ESCAPABLE.test(text[p + 1] ?? "")) {
      buffer += text[p + 1];
      p += 2;
      continue;
    }

    if (char === "`") {
      const run = runLength(text, p, "`");
      const close = findBacktickRun(text, p + run, run);
      if (close < 0) {
        buffer += "`".repeat(run);
        p += run;
        continue;
      }
      flush();
      pieces.push({ kind: "node", node: { type: "code", value: codeSpan(text.slice(p + run, close)) } });
      p = close + run;
      continue;
    }

    if (links && (char === "[" || (char === "!" && text[p + 1] === "["))) {
      const link = parseLink(text, char === "!" ? p + 1 : p);
      if (link) {
        flush();
        pieces.push({ kind: "node", node: { type: "link", href: link.href, children: link.children } });
        p = link.end;
        continue;
      }
    }

    if (links && (char === "h" || char === "H") && !/[\p{L}\p{N}]/u.test(text[p - 1] ?? " ")) {
      const url = bareUrl(text.slice(p));
      if (url) {
        flush();
        pieces.push({ kind: "node", node: { type: "link", href: url, children: [{ type: "text", value: url }] } });
        p += url.length;
        continue;
      }
    }

    if (char === "*" || char === "_") {
      const run = runLength(text, p, char);
      const before = text[p - 1];
      const after = text[p + run];
      const left = !isSpace(after) && (!isPunctuation(after) || isSpace(before) || isPunctuation(before));
      const right = !isSpace(before) && (!isPunctuation(before) || isSpace(after) || isPunctuation(after));
      flush();
      pieces.push({
        kind: "delimiter",
        char,
        count: run,
        original: run,
        canOpen: char === "*" ? left : left && (!right || isPunctuation(before)),
        canClose: char === "*" ? right : right && (!left || isPunctuation(after)),
      });
      p += run;
      continue;
    }

    buffer += char;
    p++;
  }
  flush();

  return emphasise(pieces);
}

function runLength(text: string, at: number, char: string): number {
  let end = at;
  while (text[end] === char) {
    end++;
  }
  return end - at;
}

/** Where the next run of exactly `length` backticks starts, or -1. */
function findBacktickRun(text: string, from: number, length: number): number {
  let p = from;
  while (p < text.length) {
    if (text[p] === "`") {
      const run = runLength(text, p, "`");
      if (run === length) {
        return p;
      }
      p += run;
    } else {
      p++;
    }
  }
  return -1;
}

function codeSpan(raw: string): string {
  const value = raw.replace(/\n/g, " ");
  return value.length > 1 && value.startsWith(" ") && value.endsWith(" ") && value.trim() !== "" ? value.slice(1, -1) : value;
}

/** A bare web address, without the trailing punctuation that ends the sentence around it. */
function bareUrl(text: string): string | null {
  const match = BARE_URL.exec(text);
  if (!match) {
    return null;
  }

  let url = match[0];
  for (;;) {
    const last = url.at(-1) ?? "";
    if ("?!.,:*_~'\"".includes(last)) {
      url = url.slice(0, -1);
    } else if (last === ")" && (url.match(/\(/g)?.length ?? 0) < (url.match(/\)/g)?.length ?? 0)) {
      url = url.slice(0, -1);
    } else {
      break;
    }
  }
  return /^https?:\/\/(?:localhost|[^/?#]+\.[^/?#])/i.test(url) ? url : null;
}

/** Reads `[text](destination "title")` starting at the `[`; returns null when it is not a link. */
function parseLink(text: string, open: number): { href: string; children: Inline[]; end: number } | null {
  let depth = 0;
  let close = -1;
  for (let p = open; p < text.length; p++) {
    const char = text[p];
    if (char === "\\") {
      p++;
    } else if (char === "`") {
      const run = runLength(text, p, "`");
      const end = findBacktickRun(text, p + run, run);
      p = end < 0 ? p + run - 1 : end + run - 1;
    } else if (char === "[") {
      depth++;
    } else if (char === "]") {
      depth--;
      if (depth === 0) {
        close = p;
        break;
      }
    }
  }
  if (close < 0 || text[close + 1] !== "(") {
    return null;
  }

  let p = close + 2;
  while (p < text.length && isSpace(text[p])) {
    p++;
  }

  let destination = "";
  if (text[p] === "<") {
    const end = text.indexOf(">", p);
    if (end < 0) {
      return null;
    }
    destination = text.slice(p + 1, end);
    p = end + 1;
  } else {
    let parens = 0;
    for (; p < text.length; p++) {
      const char = text[p] ?? "";
      if (char === "\\" && ESCAPABLE.test(text[p + 1] ?? "")) {
        destination += text[p + 1];
        p++;
      } else if (isSpace(char)) {
        break;
      } else if (char === "(") {
        parens++;
        destination += char;
      } else if (char === ")") {
        if (parens === 0) {
          break;
        }
        parens--;
        destination += char;
      } else {
        destination += char;
      }
    }
  }

  while (p < text.length && isSpace(text[p])) {
    p++;
  }
  const quote = text[p];
  if (quote === '"' || quote === "'" || quote === "(") {
    const end = text.indexOf(quote === "(" ? ")" : quote, p + 1);
    if (end < 0) {
      return null;
    }
    p = end + 1;
    while (p < text.length && isSpace(text[p])) {
      p++;
    }
  }
  if (text[p] !== ")") {
    return null;
  }

  return { href: destination, children: parseInline(text.slice(open + 1, close), false), end: p + 1 };
}

/** CommonMark's emphasis rules over the pieces of one run of inline content. */
function emphasise(pieces: Piece[]): Inline[] {
  let closer = 0;
  while (closer < pieces.length) {
    const piece = pieces[closer];
    if (piece?.kind !== "delimiter" || !piece.canClose || piece.count === 0) {
      closer++;
      continue;
    }

    let opener = closer - 1;
    for (; opener >= 0; opener--) {
      const candidate = pieces[opener];
      if (candidate?.kind !== "delimiter" || candidate.char !== piece.char || !candidate.canOpen || candidate.count === 0) {
        continue;
      }
      const both = candidate.canClose || piece.canOpen;
      if (both && (candidate.original + piece.original) % 3 === 0 && !(candidate.original % 3 === 0 && piece.original % 3 === 0)) {
        continue;
      }
      break;
    }

    const found = opener >= 0 ? pieces[opener] : undefined;
    if (found?.kind !== "delimiter") {
      if (!piece.canOpen) {
        piece.canClose = false;
      }
      closer++;
      continue;
    }

    const used = found.count >= 2 && piece.count >= 2 ? 2 : 1;
    const inner = toInlines(pieces.slice(opener + 1, closer));
    const node: Inline = used === 2 ? { type: "strong", children: inner } : { type: "emphasis", children: inner };
    found.count -= used;
    piece.count -= used;
    pieces.splice(opener + 1, closer - opener - 1, { kind: "node", node });
    closer = opener + 2;

    if (found.count === 0) {
      pieces.splice(opener, 1);
      closer--;
    }
    if (piece.count === 0) {
      pieces.splice(closer, 1);
    }
  }

  return toInlines(pieces);
}

/** Turns pieces into inline nodes; unmatched delimiters become text, and neighbouring text is joined. */
function toInlines(pieces: readonly Piece[]): Inline[] {
  const result: Inline[] = [];
  for (const piece of pieces) {
    const node: Inline = piece.kind === "node" ? piece.node : { type: "text", value: piece.char.repeat(piece.count) };
    const last = result.at(-1);
    if (node.type === "text" && last?.type === "text") {
      result[result.length - 1] = { type: "text", value: last.value + node.value };
    } else if (node.type !== "text" || node.value !== "") {
      result.push(node);
    }
  }
  return result;
}
