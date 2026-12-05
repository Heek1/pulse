"use client";

import { useSearchParams } from "next/navigation";
import { Suspense } from "react";
import { TraceView } from "@/components/traces/TraceView";

function DemoTrace() {
  const traceId = useSearchParams().get("id") ?? "";
  return <TraceView key={traceId} traceId={traceId} />;
}

/**
 * `/projects/demo/traces/view?id=`: one trace in the static demo, which cannot
 * build a page for every trace id ahead of time (lib/traceFilters.ts links here).
 */
export default function DemoTracePage() {
  return (
    <Suspense>
      <DemoTrace />
    </Suspense>
  );
}
