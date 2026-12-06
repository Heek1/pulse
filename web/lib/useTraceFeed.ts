"use client";

import { useCallback, useEffect, useRef, useState } from "react";
import { useApi } from "@/components/providers/ApiProvider";
import type { Trace } from "@/lib/api/types";
import { useLiveProject } from "@/lib/live/useLiveProject";
import { filtersKey, mergeTraces, traceQuery, windowFor, type TraceFilters } from "@/lib/traceFilters";

/** How often live mode asks for new traces while the tab is visible and the stream is not open (or in the static demo). */
export const LIVE_INTERVAL_MS = 5_000;

/** While the stream is open it says when to read; this read only catches what it might have missed. */
export const STREAMING_INTERVAL_MS = 30_000;

/** The stream can announce four times a second; the list is read at most once a second. */
export const ANNOUNCED_GAP_MS = 1_000;

const NONE: ReadonlySet<string> = new Set();

interface Page {
  key: string;
  version: number;
  items: Trace[];
  nextCursor: string | null;
  /** The window every page of this list reads, frozen at the first page. */
  bounds: { from: string; to: string };
  /** When the newest data was read, so "5 s ago" is measured from then. */
  at: number;
  /** Traces that live mode just added, to highlight them once. */
  added: ReadonlySet<string>;
}

export interface TraceFeed {
  items: Trace[];
  at: number;
  added: ReadonlySet<string>;
  hasMore: boolean;
  /** True until the first page for these filters arrives (earlier rows may still show). */
  loading: boolean;
  /** Rows on screen belong to the previous filters while the new ones load. */
  stale: boolean;
  refreshing: boolean;
  error: unknown;
  reload: () => void;
  loadMore: () => void;
  loadingMore: boolean;
  moreError: unknown;
  /** Live mode's last attempt failed; it keeps trying. */
  liveFailed: boolean;
  /** Live mode hears about new traces from the stream, rather than only by asking every few seconds. */
  streaming: boolean;
}

/**
 * The traces list: the first page for a set of filters, more pages on request
 * (same window, next cursor), and in live mode the newest page, merged into
 * what is shown. Live mode reads it when the stream announces new spans in the
 * project, or every few seconds while there is no stream.
 */
export function useTraceFeed(projectId: string | null, filters: TraceFilters, live: boolean): TraceFeed {
  const api = useApi();
  const key = projectId === null ? null : `${projectId}?${filtersKey(filters)}`;
  const [version, setVersion] = useState(0);
  const [page, setPage] = useState<Page | null>(null);
  const [failure, setFailure] = useState<{ key: string; version: number; error: unknown } | null>(null);
  const [more, setMore] = useState<{ key: string; busy: boolean; error?: unknown } | null>(null);
  const [liveFailed, setLiveFailed] = useState(false);
  const latest = useRef({ api, projectId, filters });
  /** What an announcement does: set by the live effect while it runs. */
  const announced = useRef<() => void>(() => {});
  const streaming = useLiveProject(live ? projectId : null, () => announced.current());
  const streamed = useRef(false);

  useEffect(() => {
    latest.current = { api, projectId, filters };
  });

  useEffect(() => {
    const { api, projectId, filters } = latest.current;
    if (key === null || projectId === null) {
      return;
    }

    const controller = new AbortController();
    const at = Date.now();
    const bounds = windowFor(filters.range, at);
    api.traces(projectId, traceQuery(filters, bounds), controller.signal).then(
      (list) => {
        if (!controller.signal.aborted) {
          setPage({ key, version, items: list.items, nextCursor: list.nextCursor, bounds, at, added: NONE });
          setFailure(null);
        }
      },
      (error: unknown) => {
        if (!controller.signal.aborted) {
          setFailure({ key, version, error });
        }
      },
    );
    return () => controller.abort();
  }, [key, version]);

  useEffect(() => {
    if (key === null || !live) {
      streamed.current = false;
      return;
    }

    let running: AbortController | null = null;
    let again = false;
    let started = 0;
    let soonTimer: number | undefined;

    const poll = () => {
      const { api, projectId, filters } = latest.current;
      if (document.hidden || projectId === null) {
        return;
      }

      if (running !== null) {
        // Announced while a read is out: read once more after it.
        again = true;
        return;
      }

      const controller = new AbortController();
      running = controller;
      const at = Date.now();
      started = at;
      api
        .traces(projectId, traceQuery(filters, windowFor(filters.range, at)), controller.signal)
        .then(
          (list) => {
            if (controller.signal.aborted) {
              return;
            }

            setLiveFailed(false);
            setPage((current) => {
              if (current === null || current.key !== key) {
                return current;
              }

              const merged = mergeTraces(current.items, list.items);
              return { ...current, items: merged.items, at, added: merged.added.length > 0 ? new Set(merged.added) : NONE };
            });
          },
          () => {
            if (!controller.signal.aborted) {
              setLiveFailed(true);
            }
          },
        )
        .finally(() => {
          if (running === controller) {
            running = null;
            if (again) {
              again = false;
              soon();
            }
          }
        });
    };

    /** Reads soon, but never sooner than ANNOUNCED_GAP_MS after the last read began. */
    const soon = () => {
      if (soonTimer !== undefined) {
        return;
      }

      soonTimer = window.setTimeout(
        () => {
          soonTimer = undefined;
          poll();
        },
        Math.max(0, started + ANNOUNCED_GAP_MS - Date.now()),
      );
    };

    announced.current = soon;
    if (streaming && !streamed.current) {
      // The stream just opened: read once for whatever came before it.
      soon();
    }

    streamed.current = streaming;
    const timer = window.setInterval(poll, streaming ? STREAMING_INTERVAL_MS : LIVE_INTERVAL_MS);
    const onVisibility = () => {
      if (!document.hidden) {
        poll();
      }
    };
    document.addEventListener("visibilitychange", onVisibility);
    return () => {
      announced.current = () => {};
      window.clearInterval(timer);
      window.clearTimeout(soonTimer);
      document.removeEventListener("visibilitychange", onVisibility);
      running?.abort();
    };
  }, [key, live, streaming]);

  const current = page !== null && page.key === key ? page : null;
  // While new filters load, the previous rows stay (dimmed) instead of a flash of skeleton.
  const shown = current ?? (page !== null && projectId !== null && page.key.startsWith(`${projectId}?`) ? page : null);
  const failed = failure !== null && failure.key === key && failure.version === version ? failure.error : undefined;

  const loadMore = useCallback(() => {
    const { api, projectId } = latest.current;
    if (current === null || current.nextCursor === null || projectId === null || (more?.key === current.key && more.busy)) {
      return;
    }

    const from = current;
    setMore({ key: from.key, busy: true });
    api.traces(projectId, traceQuery(latest.current.filters, from.bounds, from.nextCursor ?? undefined)).then(
      (list) => {
        setPage((p) =>
          p !== null && p.key === from.key && p.version === from.version
            ? { ...p, items: mergeTraces(p.items, list.items).items, nextCursor: list.nextCursor }
            : p,
        );
        setMore(null);
      },
      (error: unknown) => setMore({ key: from.key, busy: false, error }),
    );
  }, [current, more]);

  const reload = useCallback(() => setVersion((v) => v + 1), []);

  return {
    items: shown?.items ?? [],
    at: shown?.at ?? 0,
    added: current?.added ?? NONE,
    hasMore: current !== null && current.nextCursor !== null,
    loading: key !== null && current === null && failed === undefined,
    stale: current === null && shown !== null,
    refreshing: key !== null && failed === undefined && (current === null || current.version !== version),
    error: failed,
    reload,
    loadMore,
    loadingMore: more !== null && more.key === key && more.busy,
    moreError: more !== null && more.key === key ? more.error : undefined,
    liveFailed: live && liveFailed,
    streaming: live && streaming,
  };
}
