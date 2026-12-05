"use client";

import { useParams } from "next/navigation";
import { TraceView } from "@/components/traces/TraceView";

/** `/projects/{id}/traces/{traceId}`: one trace. The static demo uses `traces/view?id=` instead. */
export default function TracePage() {
  const { traceId } = useParams<{ traceId: string }>();
  return <TraceView traceId={traceId} />;
}
