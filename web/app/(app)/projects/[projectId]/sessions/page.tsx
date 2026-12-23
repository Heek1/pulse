"use client";

import { usePathname, useRouter, useSearchParams } from "next/navigation";
import { Suspense, useCallback, useMemo, useState } from "react";
import { useApi } from "@/components/providers/ApiProvider";
import { useCurrentProject } from "@/components/providers/MeProvider";
import { SessionTable } from "@/components/sessions/SessionTable";
import { SessionView } from "@/components/sessions/SessionView";
import { GroupFilters } from "@/components/traces/GroupFilters";
import { Button } from "@/components/ui/Button";
import { CodeBlock } from "@/components/ui/Copy";
import { PageHeader } from "@/components/ui/Page";
import { EmptyState, ErrorState, NotFoundState, Notice, SkeletonRows } from "@/components/ui/States";
import { errorMessage } from "@/lib/api/client";
import type { SessionList, SessionTotals } from "@/lib/api/types";
import { formatWhole, plural } from "@/lib/format";
import {
  DEFAULT_SESSIONS_VIEW,
  SESSION_SORTS,
  sessionFilterQuery,
  sessionQuery,
  sessionsCounted,
  sessionsSummary,
  sessionsViewFromParams,
  sessionsViewToParams,
  type SessionsView,
} from "@/lib/sessions";
import { RANGES, windowFor } from "@/lib/traceFilters";
import { useMorePages } from "@/lib/useMorePages";
import { useQuery } from "@/lib/useQuery";
import styles from "./sessions.module.css";

const EXAMPLE = `with pulse.trace("answer_ticket", session_ref=chat.id, user_ref=user.id):
    reply = client.messages.create(model="claude-sonnet-5-5", max_tokens=1024, messages=messages)`;

/** A page of the list and the window it was read for, which its next pages keep. */
interface Listed extends SessionList {
  window: { from: string; to: string };
  view: SessionsView;
  at: number;
}

/** What was last shown, kept on screen while other filters load. */
interface Kept<T> {
  projectId: string;
  data: T;
}

/** `/sessions` lists them; `/sessions?session=` reads one. */
export default function SessionsPage() {
  const context = useCurrentProject();
  if (!context) {
    return <NotFoundState what="project" />;
  }

  const projectId = context.project.id;
  return (
    <Suspense fallback={<Sessions projectId={projectId} name={context.project.name} query="" />}>
      <SessionsFromAddress projectId={projectId} name={context.project.name} />
    </Suspense>
  );
}

function SessionsFromAddress({ projectId, name }: { projectId: string; name: string }) {
  const params = useSearchParams();
  const query = params.toString();
  const sessionRef = params.get("session");
  const view = useMemo(() => sessionsViewFromParams(new URLSearchParams(query)), [query]);
  return sessionRef ? (
    <SessionView key={sessionRef} projectId={projectId} sessionRef={sessionRef} view={view} />
  ) : (
    <Sessions projectId={projectId} name={name} query={query} />
  );
}

function Sessions({ projectId, name, query }: { projectId: string; name: string; query: string }) {
  const api = useApi();
  const router = useRouter();
  const pathname = usePathname();
  const view = useMemo(() => sessionsViewFromParams(new URLSearchParams(query)), [query]);
  const key = `${projectId}?${sessionsViewToParams(view).toString()}`;

  const loadList = useCallback(
    async (signal: AbortSignal): Promise<Listed> => {
      const at = Date.now();
      const window = windowFor(view.range, at);
      return { ...(await api.sessions(projectId, sessionQuery(view, window), signal)), window, view, at };
    },
    [api, projectId, view],
  );
  const loadNext = useCallback(
    async (first: Listed, cursor: string): Promise<Listed> => ({
      ...first,
      ...(await api.sessions(projectId, sessionQuery(first.view, first.window, cursor))),
    }),
    [api, projectId],
  );
  const loadTotals = useCallback(
    (signal: AbortSignal) => api.sessionTotals(projectId, sessionFilterQuery(view, windowFor(view.range, Date.now())), signal),
    [api, projectId, view],
  );
  const list = useQuery(`sessions:${key}`, loadList);
  const totals = useQuery(`session-totals:${key}`, loadTotals);

  const [kept, setKept] = useState<Kept<Listed> | null>(null);
  if (list.data && kept?.data !== list.data) {
    setKept({ projectId, data: list.data });
  }

  const shown = list.data ?? (kept?.projectId === projectId ? kept.data : undefined);
  const { pages, hasMore, loadMore, loadingMore, moreError } = useMorePages(shown, loadNext);
  const sessions = pages.flatMap((page) => page.items);
  const stale = shown !== undefined && list.data === undefined && list.error === undefined;

  const setView = useCallback(
    (next: SessionsView) => {
      const nextQuery = sessionsViewToParams(next).toString();
      router.replace(nextQuery ? `${pathname}?${nextQuery}` : pathname, { scroll: false });
    },
    [pathname, router],
  );

  const rangeIndex = RANGES.findIndex((r) => r.value === view.range);
  const rangeLabel = RANGES[rangeIndex]?.label ?? "24 hours";
  const longer = RANGES[rangeIndex + 1];
  const filtered = view.status !== undefined || view.user !== undefined;

  return (
    <>
      <PageHeader title="Sessions" description={`The traces of ${name} that belong together, such as one chat, read as a conversation.`} />
      <GroupFilters
        view={view}
        onChange={setView}
        sorts={SESSION_SORTS}
        searchLabel="Only this user's sessions"
        refreshing={(list.refreshing && !list.loading) || (totals.refreshing && !totals.loading)}
        onRefresh={() => {
          list.reload();
          totals.reload();
        }}
      />

      {list.error !== undefined && list.data === undefined ? (
        <ErrorState error={list.error} onRetry={list.reload} />
      ) : shown === undefined ? (
        <SkeletonRows rows={8} label="Loading sessions" />
      ) : sessions.length > 0 ? (
        <>
          <Totals totals={totals.data} error={totals.error} view={view} rangeLabel={rangeLabel} />
          {list.error !== undefined && <Notice tone="error">{errorMessage(list.error)}</Notice>}
          <SessionTable projectId={projectId} sessions={sessions} view={view} now={shown.at} stale={stale} />
          <div className={styles.footer}>
            <p className={styles.count} aria-live="polite">
              {shown.view.sort === "recent" || sessions.length < 50
                ? `${plural(sessions.length, "session")}${hasMore ? " so far" : ""}`
                : `The top ${sessions.length}`}
            </p>
            {hasMore && (
              <Button onClick={loadMore} busy={loadingMore}>
                Load more
              </Button>
            )}
            <p className={styles.keys}>
              <kbd>J</kbd> <kbd>K</kbd> move, <kbd>Enter</kbd> opens
            </p>
          </div>
          {moreError !== undefined && <Notice tone="error">{errorMessage(moreError)}</Notice>}
        </>
      ) : filtered ? (
        <EmptyState title="No sessions match these filters">
          <p>Nothing in the last {rangeLabel} matches. A user has to match exactly.</p>
          <div className={styles.emptyActions}>
            {longer && <Button onClick={() => setView({ ...view, range: longer.value })}>Search the last {longer.label}</Button>}
            <Button onClick={() => setView({ ...DEFAULT_SESSIONS_VIEW, range: view.range, sort: view.sort })}>Clear filters</Button>
          </div>
        </EmptyState>
      ) : (
        <EmptyState title={`No sessions in the last ${rangeLabel}`}>
          <p>
            Give every trace of a conversation the same <code>session_ref</code>, and they are read here as one. The TypeScript
            SDK calls it <code>sessionRef</code>.
          </p>
          <div className={styles.emptyCode}>
            <CodeBlock code={EXAMPLE} label="Python" />
          </div>
          {longer && (
            <div className={styles.emptyActions}>
              <Button onClick={() => setView({ ...view, range: longer.value })}>Look at the last {longer.label}</Button>
            </div>
          )}
        </EmptyState>
      )}
    </>
  );
}

/** The sessions in one sentence, over the whole window rather than the page of the list. */
function Totals({
  totals,
  error,
  view,
  rangeLabel,
}: {
  totals: SessionTotals | undefined;
  error: unknown;
  view: SessionsView;
  rangeLabel: string;
}) {
  if (totals === undefined) {
    return error === undefined ? (
      <div className={styles.summary} aria-busy="true" />
    ) : (
      <Notice tone="error">The totals could not be loaded. {errorMessage(error)}</Notice>
    );
  }

  return (
    <div className={styles.summary}>
      <p className={styles.headline}>
        <span className={styles.total}>{formatWhole(totals.sessions)}</span> {sessionsCounted(totals.sessions, view, rangeLabel)}
      </p>
      <p className={styles.lede}>{sessionsSummary(totals, view)}</p>
    </div>
  );
}
