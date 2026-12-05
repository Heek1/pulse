"use client";

import Link from "next/link";
import { useEffect, useState } from "react";
import { useApi } from "@/components/providers/ApiProvider";
import { Waterfall } from "@/components/traces/Waterfall";
import { ErrorState, SkeletonRows } from "@/components/ui/States";
import type { Trace, TraceDetail } from "@/lib/api/types";
import { DEMO_PROJECT_ID } from "@/lib/demo/demoApi";
import { formatCost, formatDuration, plural } from "@/lib/format";
import { traceHref } from "@/lib/traceFilters";
import styles from "./Landing.module.css";

const LOOK_BACK_MS = 15 * 60_000;

/** The richest recent request that worked: most steps, newest first on a tie. */
function pick(traces: readonly Trace[]): Trace | undefined {
  const finished = traces.filter((trace) => trace.status === "ok");
  return (finished.length > 0 ? finished : traces).reduce<Trace | undefined>(
    (best, trace) => (best === undefined || trace.spanCount > best.spanCount ? trace : best),
    undefined,
  );
}

/** A recent `answer_ticket` request from the demo, drawn by the dashboard's own waterfall. */
export function LiveTrace() {
  const api = useApi();
  const [detail, setDetail] = useState<TraceDetail | null>(null);
  const [error, setError] = useState<unknown>(undefined);
  const [selected, setSelected] = useState<string | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    const now = Date.now();
    const bounds = { from: new Date(now - LOOK_BACK_MS).toISOString(), to: new Date(now).toISOString() };
    api
      .traces(DEMO_PROJECT_ID, { ...bounds, name: "answer_ticket", limit: 20 }, controller.signal)
      .then((list) => {
        const trace = pick(list.items);
        if (trace === undefined) {
          throw new Error("No recent request to show.");
        }

        return api.trace(DEMO_PROJECT_ID, trace.traceId, trace.startedAt, controller.signal);
      })
      .then(
        (found) => setDetail(found),
        (failure: unknown) => {
          if (!controller.signal.aborted) {
            setError(failure);
          }
        },
      );
    return () => controller.abort();
  }, [api]);

  if (error !== undefined) {
    return <ErrorState error={error} title="The example request could not be loaded" />;
  }

  if (detail === null) {
    return (
      <div className={styles.traceLoading}>
        <SkeletonRows rows={9} label="Loading an example request" />
      </div>
    );
  }

  const { trace, spans } = detail;
  return (
    <div className={styles.trace}>
      <p className={styles.traceSummary}>
        <code>{trace.name}</code>: {plural(spans.length, "step")} in {formatDuration(trace.durationMs ?? 0)}, costing{" "}
        {formatCost(trace.costUsd)}.{" "}
        <Link href={traceHref(DEMO_PROJECT_ID, trace)}>Open it with its inputs and outputs</Link>
      </p>
      <Waterfall trace={trace} spans={spans} selectedId={selected} onSelect={setSelected} />
    </div>
  );
}
