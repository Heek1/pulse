"use client";

import { useEffect, useRef, useState } from "react";
import { ModelTable } from "@/components/models/ModelTable";
import { useApi } from "@/components/providers/ApiProvider";
import { ErrorState, SkeletonRows } from "@/components/ui/States";
import type { ModelMetrics } from "@/lib/api/types";
import { DEMO_PROJECT_ID } from "@/lib/demo/demoApi";
import { windowFor } from "@/lib/traceFilters";
import styles from "./Landing.module.css";

/**
 * The demo's last 24 hours by model, in the Models page's table. A day of
 * traffic takes a moment to summarise, so it starts when the table is close to
 * the screen rather than while the page loads.
 */
export function LiveModels() {
  const api = useApi();
  const frame = useRef<HTMLDivElement>(null);
  const [near, setNear] = useState(false);
  const [metrics, setMetrics] = useState<ModelMetrics | null>(null);
  const [error, setError] = useState<unknown>(undefined);

  useEffect(() => {
    const element = frame.current;
    if (element === null || near) {
      return;
    }

    const observer = new IntersectionObserver(
      (entries) => {
        if (entries.some((entry) => entry.isIntersecting)) {
          setNear(true);
        }
      },
      { rootMargin: "600px 0px" },
    );
    observer.observe(element);
    return () => observer.disconnect();
  }, [near]);

  useEffect(() => {
    if (!near) {
      return;
    }

    const controller = new AbortController();
    api.modelMetrics(DEMO_PROJECT_ID, windowFor("24h", Date.now()), controller.signal).then(setMetrics, (failure: unknown) => {
      if (!controller.signal.aborted) {
        setError(failure);
      }
    });
    return () => controller.abort();
  }, [api, near]);

  return (
    <div ref={frame} className={styles.models}>
      {error !== undefined ? (
        <ErrorState error={error} title="The model summary could not be loaded" />
      ) : metrics === null ? (
        <SkeletonRows rows={7} label="Summarising the last 24 hours" />
      ) : (
        <ModelTable projectId={DEMO_PROJECT_ID} models={metrics.models} totals={metrics.totals} range="24h" />
      )}
    </div>
  );
}
