"use client";

import { usePathname, useRouter, useSearchParams } from "next/navigation";
import { Suspense, useCallback, useMemo, useState } from "react";
import { useApi } from "@/components/providers/ApiProvider";
import { useCurrentProject } from "@/components/providers/MeProvider";
import { GroupFilters } from "@/components/traces/GroupFilters";
import { Button } from "@/components/ui/Button";
import { CodeBlock } from "@/components/ui/Copy";
import { PageHeader } from "@/components/ui/Page";
import { EmptyState, ErrorState, NotFoundState, Notice, SkeletonRows } from "@/components/ui/States";
import { UserTable } from "@/components/users/UserTable";
import { errorMessage } from "@/lib/api/client";
import type { UserList, UserTotals } from "@/lib/api/types";
import { formatWhole, plural } from "@/lib/format";
import { RANGES, windowFor } from "@/lib/traceFilters";
import { useMorePages } from "@/lib/useMorePages";
import { useQuery } from "@/lib/useQuery";
import {
  DEFAULT_USERS_VIEW,
  unnamedText,
  USER_SORTS,
  userFilterQuery,
  userQuery,
  USERS_PAGE,
  usersCounted,
  usersSummary,
  usersViewFromParams,
  usersViewToParams,
  type UsersView,
} from "@/lib/users";
import styles from "../sessions/sessions.module.css";

const EXAMPLE = `with pulse.trace("answer_ticket", user_ref=user.id, session_ref=chat.id):
    reply = client.messages.create(model="claude-sonnet-5-5", max_tokens=1024, messages=messages)`;

/** A page of the list and the window it was read for, which its next pages keep. */
interface Listed extends UserList {
  window: { from: string; to: string };
  view: UsersView;
  at: number;
}

/** What was last shown, kept on screen while other filters load. */
interface Kept<T> {
  projectId: string;
  data: T;
}

export default function UsersPage() {
  const context = useCurrentProject();
  if (!context) {
    return <NotFoundState what="project" />;
  }

  const projectId = context.project.id;
  return (
    <Suspense fallback={<Users projectId={projectId} name={context.project.name} query="" />}>
      <UsersFromAddress projectId={projectId} name={context.project.name} />
    </Suspense>
  );
}

function UsersFromAddress({ projectId, name }: { projectId: string; name: string }) {
  return <Users projectId={projectId} name={name} query={useSearchParams().toString()} />;
}

function Users({ projectId, name, query }: { projectId: string; name: string; query: string }) {
  const api = useApi();
  const router = useRouter();
  const pathname = usePathname();
  const view = useMemo(() => usersViewFromParams(new URLSearchParams(query)), [query]);
  const key = `${projectId}?${usersViewToParams(view).toString()}`;

  const loadList = useCallback(
    async (signal: AbortSignal): Promise<Listed> => {
      const at = Date.now();
      const window = windowFor(view.range, at);
      return { ...(await api.users(projectId, userQuery(view, window), signal)), window, view, at };
    },
    [api, projectId, view],
  );
  const loadNext = useCallback(
    async (first: Listed, cursor: string): Promise<Listed> => ({
      ...first,
      ...(await api.users(projectId, userQuery(first.view, first.window, cursor))),
    }),
    [api, projectId],
  );
  const loadTotals = useCallback(
    (signal: AbortSignal) => api.userTotals(projectId, userFilterQuery(view, windowFor(view.range, Date.now())), signal),
    [api, projectId, view],
  );
  const list = useQuery(`users:${key}`, loadList);
  const totals = useQuery(`user-totals:${key}`, loadTotals);

  const [kept, setKept] = useState<Kept<Listed> | null>(null);
  if (list.data && kept?.data !== list.data) {
    setKept({ projectId, data: list.data });
  }

  const shown = list.data ?? (kept?.projectId === projectId ? kept.data : undefined);
  const { pages, hasMore, loadMore, loadingMore, moreError } = useMorePages(shown, loadNext);
  const users = pages.flatMap((page) => page.items);
  const stale = shown !== undefined && list.data === undefined && list.error === undefined;

  const setView = useCallback(
    (next: UsersView) => {
      const nextQuery = usersViewToParams(next).toString();
      router.replace(nextQuery ? `${pathname}?${nextQuery}` : pathname, { scroll: false });
    },
    [pathname, router],
  );

  const rangeIndex = RANGES.findIndex((r) => r.value === view.range);
  const rangeLabel = RANGES[rangeIndex]?.label ?? "24 hours";
  const longer = RANGES[rangeIndex + 1];
  const filtered = view.status !== undefined || view.user !== undefined;
  const unnamed = totals.data ? unnamedText(totals.data) : null;

  return (
    <>
      <PageHeader
        title="Users"
        description={`What the requests of each person who uses ${name} add up to: who costs the most, and whose requests fail.`}
      />
      <GroupFilters
        view={view}
        onChange={setView}
        sorts={USER_SORTS}
        searchLabel="Only this user"
        refreshing={(list.refreshing && !list.loading) || (totals.refreshing && !totals.loading)}
        onRefresh={() => {
          list.reload();
          totals.reload();
        }}
      />

      {list.error !== undefined && list.data === undefined ? (
        <ErrorState error={list.error} onRetry={list.reload} />
      ) : shown === undefined ? (
        <SkeletonRows rows={8} label="Loading users" />
      ) : users.length > 0 ? (
        <>
          <Totals totals={totals.data} error={totals.error} view={view} rangeLabel={rangeLabel} />
          {list.error !== undefined && <Notice tone="error">{errorMessage(list.error)}</Notice>}
          <UserTable projectId={projectId} users={users} view={view} totalUsd={totals.data?.costUsd} now={shown.at} stale={stale} />
          <div className={styles.footer}>
            <p className={styles.count} aria-live="polite">
              {shown.view.sort === "recent" || users.length < USERS_PAGE
                ? `${plural(users.length, "user")}${hasMore ? " so far" : ""}`
                : `The top ${users.length}`}
              {unnamed && `. ${unnamed}`}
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
        <EmptyState title="No users match these filters">
          <p>Nobody in the last {rangeLabel} matches. A user has to match exactly.</p>
          <div className={styles.emptyActions}>
            {longer && <Button onClick={() => setView({ ...view, range: longer.value })}>Search the last {longer.label}</Button>}
            <Button onClick={() => setView({ ...DEFAULT_USERS_VIEW, range: view.range, sort: view.sort })}>Clear filters</Button>
          </div>
        </EmptyState>
      ) : (
        <EmptyState title={`No users in the last ${rangeLabel}`}>
          <p>
            {unnamed && `${unnamed} `}Name the person each trace is for with <code>user_ref</code>, and their traces are added up
            here. Use your own id for them, never an email address. The TypeScript SDK calls it <code>userRef</code>.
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

/** The users in one sentence, over the whole window rather than the page of the list. */
function Totals({
  totals,
  error,
  view,
  rangeLabel,
}: {
  totals: UserTotals | undefined;
  error: unknown;
  view: UsersView;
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
        <span className={styles.total}>{formatWhole(totals.users)}</span> {usersCounted(totals.users, view, rangeLabel)}
      </p>
      <p className={styles.lede}>{usersSummary(totals, view)}</p>
    </div>
  );
}
