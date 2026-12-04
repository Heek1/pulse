"use client";

import { useCallback, useEffect, useRef, useState } from "react";

export interface QueryState<T> {
  /** The latest data for this key; kept while a reload runs. */
  data: T | undefined;
  error: unknown;
  /** True until the first answer for this key arrives. */
  loading: boolean;
  /** True while any request for this key runs, including reloads. */
  refreshing: boolean;
  reload: () => void;
}

interface Settled<T> {
  key: string;
  version: number;
  data?: T;
  error?: unknown;
}

/**
 * Loads data for a key and reloads on demand. A new key cancels the previous
 * request; a null key loads nothing. Data from an earlier key is never shown.
 */
export function useQuery<T>(key: string | null, load: (signal: AbortSignal) => Promise<T>): QueryState<T> {
  const [settled, setSettled] = useState<Settled<T> | null>(null);
  const [version, setVersion] = useState(0);
  const loader = useRef(load);

  useEffect(() => {
    loader.current = load;
  });

  useEffect(() => {
    if (key === null) {
      return;
    }

    const controller = new AbortController();
    loader.current(controller.signal).then(
      (data) => {
        if (!controller.signal.aborted) {
          setSettled({ key, version, data });
        }
      },
      (error: unknown) => {
        if (!controller.signal.aborted) {
          setSettled((previous) => ({
            key,
            version,
            // A failed reload keeps what was already shown.
            data: previous?.key === key ? previous.data : undefined,
            error,
          }));
        }
      },
    );
    return () => controller.abort();
  }, [key, version]);

  const reload = useCallback(() => setVersion((v) => v + 1), []);
  const current = settled !== null && settled.key === key ? settled : null;
  return {
    data: current?.data,
    error: current?.version === version ? current.error : undefined,
    loading: key !== null && current === null,
    refreshing: key !== null && (current === null || current.version !== version),
    reload,
  };
}
