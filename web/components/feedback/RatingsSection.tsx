import Link from "next/link";
import { TimeChart } from "@/components/charts/TimeChart";
import { Section } from "@/components/ui/Page";
import { ErrorState, Notice, Skeleton } from "@/components/ui/States";
import { errorMessage } from "@/lib/api/client";
import type { PulseApi } from "@/lib/api/source";
import type { FeedbackMetrics, Trace } from "@/lib/api/types";
import { ratedDays, ratingsText, ratingsWindow } from "@/lib/feedback";
import { formatDateTime, plural } from "@/lib/format";
import { formatPercent, INTERVAL_MS } from "@/lib/metrics";
import { traceHref, tracesHref } from "@/lib/traceFilters";
import type { QueryState } from "@/lib/useQuery";
import { FeedbackNote } from "./Rating";
import styles from "./RatingsSection.module.css";

const DOCS = "https://github.com/Heek1/pulse/blob/main/docs/api/ingest.md#user-feedback";
const LATEST_COMMENTS = 5;

export interface LoadedRatings {
  metrics: FeedbackMetrics;
  /** The latest traces rated with a comment. */
  commented: Trace[];
}

/** The ratings of the last `days` days, and the latest comments among them. */
export async function loadRatings(api: PulseApi, projectId: string, days: number, signal: AbortSignal): Promise<LoadedRatings> {
  const window = ratingsWindow(days, Date.now());
  const [metrics, page] = await Promise.all([
    api.feedbackMetrics(projectId, window, signal),
    api.traces(projectId, { from: window.from, to: window.to, feedback: "comment", limit: LATEST_COMMENTS }, signal),
  ]);
  return { metrics, commented: page.items };
}

/** What people thought of the answers: the share that helped, day by day, and their own words. */
export function RatingsSection({ projectId, days, query }: { projectId: string; days: number; query: QueryState<LoadedRatings> }) {
  return (
    <Section
      title="What people thought"
      description="Ratings your app sent for the answers people read."
      labelledBy="ratings-title"
    >
      {query.data !== undefined ? (
        <>
          {query.error !== undefined && <Notice tone="error">{errorMessage(query.error)}</Notice>}
          <Ratings projectId={projectId} days={days} loaded={query.data} />
        </>
      ) : query.error !== undefined ? (
        <ErrorState error={query.error} onRetry={query.reload} />
      ) : (
        <div aria-busy="true">
          <Skeleton height={260} />
          <span className="visually-hidden" role="status">
            Loading the ratings
          </span>
        </div>
      )}
    </Section>
  );
}

function Ratings({ projectId, days, loaded: { metrics, commented } }: { projectId: string; days: number; loaded: LoadedRatings }) {
  if (metrics.up + metrics.down === 0) {
    return (
      <p className={styles.empty}>
        Nobody rated an answer in the last {days} days. When someone presses a thumb in your app, send it with one call of the SDK, and it shows up
        here, on its trace and beside its prompt version. <a href={DOCS}>How to send ratings</a>
      </p>
    );
  }

  const { times, shares, counts } = ratedDays(metrics);
  // The traces list offers fewer windows than this page: the shortest that holds this one.
  const range = days <= 7 ? "7d" : "30d";
  return (
    <>
      <p className={styles.lede}>{ratingsText(metrics, days)}</p>
      <div className={styles.columns}>
        <div className={styles.column}>
          <h3 className={styles.title}>Helpful answers per day</h3>
          <TimeChart
            label="Share of rated answers people found helpful, per day"
            kind="lines"
            times={times}
            step={INTERVAL_MS[metrics.interval]}
            series={[{ key: "helpful", label: "Helpful", color: "var(--chart-ink)", values: shares }]}
            format={formatPercent}
            details={(index) => plural(counts[index]!, "rating")}
          />
        </div>
        <div className={styles.column}>
          <h3 className={styles.title}>Latest comments</h3>
          {commented.length === 0 ? (
            <p className={styles.empty}>Nobody left a comment.</p>
          ) : (
            <ul className={styles.comments}>
              {commented.map(
                (trace) =>
                  trace.feedback !== null && (
                    <li key={trace.traceId} className={styles.comment}>
                      <FeedbackNote feedback={trace.feedback} />
                      <Link className={styles.trace} href={traceHref(projectId, trace)}>
                        {trace.name}
                        <span className="visually-hidden">, rated {formatDateTime(trace.feedback.ratedAt)}</span>
                      </Link>
                    </li>
                  ),
              )}
            </ul>
          )}
          {commented.length === LATEST_COMMENTS && (
            <Link className={styles.all} href={tracesHref(projectId, { range, feedback: "comment" })}>
              All comments of the last {range === "7d" ? 7 : 30} days
            </Link>
          )}
        </div>
      </div>
    </>
  );
}
