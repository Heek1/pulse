"use client";

import { Heartbeat } from "@/components/heartbeat/Heartbeat";
import { DEMO_PROJECT_ID } from "@/lib/demo/demoApi";
import { filtersFromParams } from "@/lib/traceFilters";
import { useTraceFeed } from "@/lib/useTraceFeed";

const FILTERS = filtersFromParams(new URLSearchParams());

/** The demo's Heartbeat on the landing page: the same component and live feed as the traces page. */
export function LiveMonitor() {
  const feed = useTraceFeed(DEMO_PROJECT_ID, FILTERS, true);
  return (
    <Heartbeat
      projectId={DEMO_PROJECT_ID}
      traces={feed.items}
      at={feed.at}
      live
      ready={feed.items.length > 0 || (!feed.loading && feed.error === undefined)}
    />
  );
}
