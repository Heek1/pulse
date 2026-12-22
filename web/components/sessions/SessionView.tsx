"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { useCallback, useEffect } from "react";
import { FeedbackNote, RatingCounts } from "@/components/feedback/Rating";
import { useApi } from "@/components/providers/ApiProvider";
import trace from "@/components/traces/TraceView.module.css";
import { Button, ButtonLink } from "@/components/ui/Button";
import { CopyButton } from "@/components/ui/Copy";
import { PageHeader } from "@/components/ui/Page";
import { Badge, EmptyState, ErrorState, Notice, Skeleton, SkeletonRows } from "@/components/ui/States";
import { ApiError, errorMessage } from "@/lib/api/client";
import type { SessionTurn, SessionTurns } from "@/lib/api/types";
import { formatCost, formatCount, formatDate, formatDateTime, formatDuration, formatTime } from "@/lib/format";
import { pauseText, sessionHref, sessionsHref, type SessionsView } from "@/lib/sessions";
import { rememberListHref, traceHref, tracesHref } from "@/lib/traceFilters";
import { useHotkeys } from "@/lib/useHotkeys";
import { useMorePages } from "@/lib/useMorePages";
import { useQuery } from "@/lib/useQuery";
import styles from "./SessionView.module.css";

/** One trace of the session: when and what it was beside the words that went in and came out. */
function Turn({ projectId, turn, previousEnd }: { projectId: string; turn: SessionTurn; previousEnd: string | null }) {
  const { trace, asked, answered } = turn;
  const pause = pauseText(previousEnd, trace.startedAt);
  // A time of day alone would not say that a later turn came on another day.
  const day = formatDate(trace.startedAt);
  const newDay = previousEnd !== null && formatDate(previousEnd) !== day;
  const failed = trace.status === "error";
  return (
    <li className={styles.turn}>
      {(pause || newDay) && <p className={styles.pause}>{[pause, newDay && day].filter(Boolean).join(", ")}</p>}
      <div className={styles.facts}>
        <time dateTime={trace.startedAt} title={formatDateTime(trace.startedAt)} className={`num ${styles.time}`}>
          {formatTime(trace.startedAt)}
        </time>
        <Link href={traceHref(projectId, trace)} className={styles.trace} prefetch={false}>
          {trace.name ?? "Unnamed trace"}
        </Link>
        <span className={`num ${styles.numbers}`}>
          <span>{trace.durationMs === null ? "Running" : formatDuration(trace.durationMs)}</span>
          <span>{formatCost(trace.costUsd)}</span>
        </span>
        {failed && <Badge tone="error">Failed</Badge>}
      </div>
      <div className={styles.words}>
        {asked === null && answered === null ? (
          <p className={styles.nothing}>
            {failed ? "This trace failed, and no text was captured." : "No text was captured. The trace has its steps and timing."}
          </p>
        ) : (
          <>
            {asked === null ? (
              <p className={styles.nothing}>No question was captured.</p>
            ) : (
              <p className={styles.asked}>
                <span className="visually-hidden">Asked: </span>
                {asked}
              </p>
            )}
            {answered === null ? (
              <p className={styles.nothing}>{failed ? "No answer: this trace failed." : "No answer was captured."}</p>
            ) : (
              <p className={styles.answered}>
                <span className="visually-hidden">Answered: </span>
                {answered}
              </p>
            )}
          </>
        )}
        {trace.feedback !== null && <FeedbackNote feedback={trace.feedback} className={styles.feedback} />}
      </div>
    </li>
  );
}

function SessionSkeleton() {
  return (
    <div className={trace.skeleton} role="status" aria-label="Loading session">
      <Skeleton width={260} height={34} />
      <Skeleton height={76} />
      <SkeletonRows rows={6} label="Loading turns" />
    </div>
  );
}

/** One session read as a conversation, oldest first. `view` is the list it was opened from. */
export function SessionView({ projectId, sessionRef, view }: { projectId: string; sessionRef: string; view: SessionsView }) {
  const api = useApi();
  const router = useRouter();
  const backHref = sessionsHref(projectId, view);

  const load = useCallback(
    (signal: AbortSignal) => api.sessionTurns(projectId, { session: sessionRef }, signal),
    [api, projectId, sessionRef],
  );
  const { data, error, loading, refreshing, reload } = useQuery(`session:${projectId}:${sessionRef}`, load);
  const loadNext = useCallback(
    (_: SessionTurns, cursor: string) => api.sessionTurns(projectId, { session: sessionRef, cursor }),
    [api, projectId, sessionRef],
  );
  const { pages, hasMore, loadMore, loadingMore, moreError } = useMorePages(data, loadNext);
  const turns = pages.flatMap((page) => page.turns);

  // A trace opened from here leads back here.
  useEffect(() => rememberListHref(sessionHref(projectId, sessionRef, view)), [projectId, sessionRef, view]);

  useHotkeys({ Escape: () => router.push(backHref) });

  const back = (
    <Link href={backHref} className={trace.back}>
      <svg viewBox="0 0 12 12" aria-hidden="true" focusable="false">
        <path d="M7.5 3 4.5 6l3 3" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" />
      </svg>
      Sessions
    </Link>
  );

  if (loading) {
    return (
      <>
        {back}
        <SessionSkeleton />
      </>
    );
  }

  if (error instanceof ApiError && error.status === 404) {
    return (
      <>
        {back}
        <EmptyState title="This session is not here">
          <p>Its traces may be older than the project keeps them, or the link is incomplete.</p>
        </EmptyState>
      </>
    );
  }

  if (!data) {
    return (
      <>
        {back}
        <ErrorState error={error} onRetry={reload} />
      </>
    );
  }

  const { session } = data;
  return (
    <>
      {back}
      <PageHeader
        title={<span className={styles.ref}>{session.sessionRef}</span>}
        description={
          <span className={trace.id}>
            {session.userRef === null ? (
              "No user named"
            ) : (
              <Link className={trace.ref} href={sessionsHref(projectId, { ...view, user: session.userRef })}>
                {session.userRef}
              </Link>
            )}
            <CopyButton text={session.sessionRef} label="Copy session" />
          </span>
        }
        actions={
          <>
            <ButtonLink href={tracesHref(projectId, { session: session.sessionRef, range: "30d" })}>Show as traces</ButtonLink>
            <Button onClick={reload} busy={refreshing}>
              Refresh
            </Button>
          </>
        }
      />

      <dl className={trace.stats}>
        <div>
          <dt>Traces</dt>
          <dd className="num">{formatCount(session.traces)}</dd>
        </div>
        <div>
          <dt>Failed</dt>
          <dd className="num">{formatCount(session.errorTraces)}</dd>
        </div>
        <div className={trace.started}>
          <dt>Started</dt>
          <dd className="num">
            <time dateTime={session.startedAt}>{formatDateTime(session.startedAt)}</time>
          </dd>
        </div>
        <div>
          <dt>Length</dt>
          <dd className="num">{formatDuration(session.durationMs)}</dd>
        </div>
        <div>
          <dt>Tokens</dt>
          <dd className="num" title={`${formatCount(session.inputTokens)} in, ${formatCount(session.outputTokens)} out`}>
            {formatCount(session.inputTokens + session.outputTokens)}
          </dd>
        </div>
        <div>
          <dt>Cost</dt>
          <dd className="num">{formatCost(session.costUsd)}</dd>
        </div>
        {session.ratedUp + session.ratedDown > 0 && (
          <div>
            <dt>Ratings</dt>
            <dd>
              <RatingCounts up={session.ratedUp} down={session.ratedDown} />
            </dd>
          </div>
        )}
      </dl>

      {error !== undefined && <Notice tone="error">{errorMessage(error)}</Notice>}
      <ol className={styles.turns} aria-label="Conversation">
        {turns.map((turn, i) => (
          <Turn key={turn.trace.traceId} projectId={projectId} turn={turn} previousEnd={turns[i - 1]?.trace.endedAt ?? null} />
        ))}
      </ol>
      {hasMore && (
        <div className={styles.more}>
          <p className="muted" aria-live="polite">
            {formatCount(turns.length)} of {formatCount(session.traces)} traces
          </p>
          <Button onClick={loadMore} busy={loadingMore}>
            Load more
          </Button>
        </div>
      )}
      {moreError !== undefined && <Notice tone="error">{errorMessage(moreError)}</Notice>}
    </>
  );
}
