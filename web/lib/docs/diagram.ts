/**
 * Diagrams in the docs, read from their Mermaid source (docs/decisions/0047-docs-site.md).
 *
 * Drawing Mermaid needs a large library in the browser, so the docs site reads
 * the two kinds the docs use and shows what they say:
 * - a flowchart as its connections, and the parts that hold each box;
 * - a sequence diagram as its numbered steps.
 *
 * Lines that are not understood are returned, so a test can insist that every
 * diagram is read in full.
 */

/** A box's text, one entry per line of it (`<br/>` in the source). */
export type Label = readonly string[];

export interface FlowEdge {
  readonly from: Label;
  readonly to: Label;
  readonly label: Label | null;
}

export interface FlowGroup {
  readonly label: Label;
  readonly nodes: readonly Label[];
}

export interface SequenceStep {
  readonly from: Label;
  readonly to: Label;
  readonly text: string;
  /** A dashed arrow: an answer or something that happens after. */
  readonly reply: boolean;
}

export type Diagram =
  | { readonly kind: "flowchart"; readonly edges: readonly FlowEdge[]; readonly groups: readonly FlowGroup[] }
  | { readonly kind: "sequence"; readonly participants: readonly Label[]; readonly steps: readonly SequenceStep[] };

export interface ReadDiagram {
  /** Null when the source is not a flowchart or a sequence diagram. */
  readonly diagram: Diagram | null;
  /** Source lines that were not understood. */
  readonly unread: readonly string[];
}

export function readDiagram(source: string): ReadDiagram {
  const lines = source
    .split("\n")
    .map((line) => line.trim())
    .filter((line) => line !== "" && !line.startsWith("%%"));
  const kind = lines[0] ?? "";

  if (/^(flowchart|graph)\b/.test(kind)) {
    return readFlowchart(lines.slice(1));
  }
  if (kind === "sequenceDiagram") {
    return readSequence(lines.slice(1));
  }
  return { diagram: null, unread: lines };
}

function label(raw: string): Label {
  return raw
    .split(/<br\s*\/?>/i)
    .map((line) => line.replace(/\s+/g, " ").trim())
    .filter((line) => line !== "");
}

// ---------------------------------------------------------------------------
// Flowcharts
// ---------------------------------------------------------------------------

/** Box shapes, opening and closing: rectangles, rounded boxes, databases, circles and the rest. */
const SHAPES: readonly (readonly [string, string])[] = [
  ["[(", ")]"],
  ["([", "])"],
  ["[[", "]]"],
  ["((", "))"],
  ["{{", "}}"],
  ["[/", "/]"],
  ["[\\", "\\]"],
  ["[", "]"],
  ["(", ")"],
  ["{", "}"],
  [">", "]"],
];

/**
 * Links with nothing in the middle, `A --> B` or `A -->|label| B`. Longer ones come first,
 * so `-.->` is not read as `-.-`. Plain strings, not patterns: a label may hold any character.
 */
const LINKS = ["-.->", "-->", "==>", "---", "===", "-.-"] as const;

/** Links with their label in the middle, `A -- label --> B`: how each one opens and closes. */
const LABELLED_LINKS = [
  ["--", "-->"],
  ["==", "==>"],
  ["-.", ".->"],
] as const;

interface Link {
  /** How many characters the link takes, label included. */
  readonly length: number;
  readonly label: string | null;
}

/** Reads the link at the start of `rest`: `-->`, `-->|label|`, `-- label -->` or `-- "label" -->`. */
function readLink(rest: string): Link | null {
  const plain = LINKS.find((link) => rest.startsWith(link));
  if (plain) {
    const piped = /^\s*\|([^|]*)\|/.exec(rest.slice(plain.length));
    return piped ? { length: plain.length + piped[0].length, label: piped[1] ?? "" } : { length: plain.length, label: null };
  }

  const labelled = LABELLED_LINKS.find(([open]) => rest.startsWith(open));
  if (!labelled) {
    return null;
  }
  const [open, close] = labelled;
  const text = rest.slice(open.length);
  const start = text.length - text.trimStart().length;

  if (text[start] === '"') {
    const quote = text.indexOf('"', start + 1);
    const after = text.slice(quote + 1);
    const gap = after.length - after.trimStart().length;
    if (quote < 0 || !after.startsWith(close, gap)) {
      return null;
    }
    return { length: open.length + quote + 1 + gap + close.length, label: text.slice(start + 1, quote) };
  }

  const end = text.indexOf(close);
  const words = end < 0 ? "" : text.slice(start, end).trim();
  return words === "" ? null : { length: open.length + end + close.length, label: words };
}

interface NodeRef {
  readonly id: string;
  readonly label: Label | null;
  readonly end: number;
}

function readNode(line: string, at: number): NodeRef | null {
  const id = /^[A-Za-z0-9_]+/.exec(line.slice(at))?.[0];
  if (!id) {
    return null;
  }

  let p = at + id.length;
  const shape = SHAPES.find(([open]) => line.startsWith(open, p));
  if (!shape) {
    return { id, label: null, end: p };
  }

  const [open, close] = shape;
  p += open.length;
  let text: string;
  if (line[p] === '"') {
    const quote = line.indexOf('"', p + 1);
    if (quote < 0) {
      return null;
    }
    text = line.slice(p + 1, quote);
    p = quote + 1;
  } else {
    const end = line.indexOf(close, p);
    if (end < 0) {
      return null;
    }
    text = line.slice(p, end);
    p = end;
  }

  const end = line.indexOf(close, p);
  return end < 0 ? null : { id, label: label(text), end: end + close.length };
}

function readFlowchart(lines: readonly string[]): ReadDiagram {
  const labels = new Map<string, Label>();
  const groupOf = new Map<string, number>();
  const groups: { label: Label; ids: string[] }[] = [];
  const stack: number[] = [];
  const edges: { from: string; to: string; label: Label | null }[] = [];
  const unread: string[] = [];

  const define = (node: NodeRef) => {
    if (node.label && !labels.has(node.id)) {
      labels.set(node.id, node.label);
    }
    const group = stack.at(-1);
    if (group !== undefined && !groupOf.has(node.id)) {
      groupOf.set(node.id, group);
      groups[group]?.ids.push(node.id);
    }
  };

  for (const line of lines) {
    const subgraph = /^subgraph\s+(.+)$/.exec(line);
    if (subgraph) {
      const node = readNode(subgraph[1] ?? "", 0);
      const title = node?.label ?? label((subgraph[1] ?? "").replace(/^"|"$/g, ""));
      stack.push(groups.length);
      groups.push({ label: title, ids: [] });
      continue;
    }
    if (line === "end") {
      stack.pop();
      continue;
    }
    if (/^(direction|classDef|class|style|linkStyle)\b/.test(line)) {
      continue;
    }

    let node = readNode(line, 0);
    if (!node) {
      unread.push(line);
      continue;
    }
    define(node);

    let p = node.end;
    let understood = true;
    while (understood && p < line.length) {
      const rest = line.slice(p).trimStart();
      if (rest === "") {
        break;
      }
      const link = readLink(rest);
      if (!link) {
        understood = false;
        break;
      }
      const at = line.length - rest.length + link.length;
      const start = at + (line.slice(at).length - line.slice(at).trimStart().length);
      const target = readNode(line, start);
      if (!target) {
        understood = false;
        break;
      }
      define(target);
      edges.push({ from: node.id, to: target.id, label: link.label ? label(link.label) : null });
      node = target;
      p = target.end;
    }
    if (!understood) {
      unread.push(line);
    }
  }

  const name = (id: string): Label => labels.get(id) ?? [id];
  return {
    diagram: {
      kind: "flowchart",
      edges: edges.map((edge) => ({ from: name(edge.from), to: name(edge.to), label: edge.label })),
      groups: groups.filter((group) => group.ids.length > 0).map((group) => ({ label: group.label, nodes: group.ids.map(name) })),
    },
    unread,
  };
}

// ---------------------------------------------------------------------------
// Sequence diagrams
// ---------------------------------------------------------------------------

const PARTICIPANT = /^(?:participant|actor)\s+(\S+?)(?:\s+as\s+(.+))?$/;
const MESSAGE = /^([^\s:>-]+)\s*(--?>>|--?>|--?x|--?\))\s*([^\s:>-]+)\s*:\s*(.*)$/;

function readSequence(lines: readonly string[]): ReadDiagram {
  const names = new Map<string, Label>();
  const order: string[] = [];
  const steps: { from: string; to: string; text: string; reply: boolean }[] = [];
  const unread: string[] = [];

  const meet = (id: string, title?: string) => {
    if (!names.has(id)) {
      order.push(id);
      names.set(id, label(title ?? id));
    } else if (title) {
      names.set(id, label(title));
    }
  };

  for (const line of lines) {
    const participant = PARTICIPANT.exec(line);
    if (participant) {
      meet(participant[1] ?? "", participant[2]);
      continue;
    }
    const message = MESSAGE.exec(line);
    if (message) {
      const from = message[1] ?? "";
      const to = message[3] ?? "";
      meet(from);
      meet(to);
      steps.push({ from, to, text: (message[4] ?? "").trim(), reply: (message[2] ?? "").startsWith("--") });
      continue;
    }
    if (/^autonumber\b/.test(line)) {
      continue;
    }
    unread.push(line);
  }

  const name = (id: string): Label => names.get(id) ?? [id];
  return {
    diagram: {
      kind: "sequence",
      participants: order.map(name),
      steps: steps.map((step) => ({ from: name(step.from), to: name(step.to), text: step.text, reply: step.reply })),
    },
    unread,
  };
}
