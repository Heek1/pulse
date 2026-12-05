import type { SpanKind, SpanStatus } from "@/lib/api/types";
import { plural } from "@/lib/format";
import { modelColor } from "@/lib/modelColor";
import { Badge } from "@/components/ui/States";
import styles from "./Labels.module.css";

/** "OK", or how many spans failed. */
export function TraceStatus({ status, errorCount }: { status: SpanStatus; errorCount: number }) {
  return status === "error" ? <Badge tone="error">{plural(Math.max(errorCount, 1), "error")}</Badge> : <Badge tone="live">OK</Badge>;
}

/** A model's name with its colour, the same colour on every page. */
export function ModelName({ model }: { model: string }) {
  return (
    <span className={styles.model}>
      <span className={styles.swatch} style={{ background: modelColor(model) }} aria-hidden="true" />
      {model}
    </span>
  );
}

export function ModelList({ models }: { models: string[] }) {
  if (models.length === 0) {
    return <span className="muted">None</span>;
  }

  return (
    <ul className={styles.models}>
      {models.map((model) => (
        <li key={model}>
          <ModelName model={model} />
        </li>
      ))}
    </ul>
  );
}

const KIND_LABELS: Record<SpanKind, string> = {
  llm: "LLM",
  tool: "Tool",
  retrieval: "Retrieval",
  chain: "Step",
  agent: "Agent",
};

export function kindLabel(kind: SpanKind): string {
  return KIND_LABELS[kind] ?? kind;
}

export function KindTag({ kind }: { kind: SpanKind }) {
  return (
    <span className={styles.kind} data-kind={kind}>
      {kindLabel(kind)}
    </span>
  );
}
