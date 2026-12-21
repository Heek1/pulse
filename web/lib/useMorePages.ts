"use client";

import { useCallback, useState } from "react";

interface Paged {
  nextCursor: string | null;
}

interface More<P> {
  first: P;
  pages: P[];
  busy: boolean;
  error?: unknown;
}

/**
 * The pages after the first one of a list. `first` is what `useQuery` holds;
 * more are read on request and dropped as soon as `first` changes, so a reload
 * or new filters start again from one page.
 */
export function useMorePages<P extends Paged>(first: P | undefined, load: (first: P, cursor: string) => Promise<P>) {
  const [more, setMore] = useState<More<P> | null>(null);
  const current = more !== null && more.first === first ? more : null;
  const pages = first === undefined ? [] : [first, ...(current?.pages ?? [])];
  const cursor = pages.at(-1)?.nextCursor ?? null;
  const loading = current?.busy ?? false;

  const loadMore = useCallback(() => {
    if (first === undefined || cursor === null || loading) {
      return;
    }

    const loaded = current?.pages ?? [];
    setMore({ first, pages: loaded, busy: true });
    load(first, cursor).then(
      (page) => setMore((m) => (m?.first === first ? { first, pages: [...loaded, page], busy: false } : m)),
      (error: unknown) => setMore((m) => (m?.first === first ? { first, pages: loaded, busy: false, error } : m)),
    );
  }, [current, cursor, first, load, loading]);

  return { pages, hasMore: cursor !== null, loadMore, loadingMore: loading, moreError: current?.error };
}
