"use client";

import { useCallback, useState } from "react";
import { useApi } from "@/components/providers/ApiProvider";
import { Button } from "@/components/ui/Button";
import { Dialog, DialogActions } from "@/components/ui/Dialog";
import { Section, Table } from "@/components/ui/Page";
import { ErrorState, Notice, SkeletonRows } from "@/components/ui/States";
import { errorMessage } from "@/lib/api/client";
import type { DeadLetter, DeadLetterPage } from "@/lib/api/types";
import { batchContents, deleteAllText, errorPreview, gaveUp, notKeptText, retriedText } from "@/lib/deadLetters";
import { formatAgo, formatDate, formatDateTime, formatWhole, plural } from "@/lib/format";
import { useQuery } from "@/lib/useQuery";
import styles from "./FailedBatches.module.css";

type Loaded = { page: DeadLetterPage; at: number };
type Message = { tone: "success" | "error"; text: string };
type Asking = "retry" | "delete" | DeadLetter;

/** Asks before a change, and says why it failed without closing. */
function ConfirmAction({
  label,
  danger = false,
  run,
  onDone,
  onCancel,
}: {
  label: string;
  danger?: boolean;
  run: () => Promise<string>;
  onDone: (message: string) => void;
  onCancel: () => void;
}) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);

  async function confirm() {
    setBusy(true);
    setError(null);
    try {
      onDone(await run());
    } catch (failure) {
      setError(failure);
      setBusy(false);
    }
  }

  return (
    <>
      {error !== null && <Notice tone="error">{errorMessage(error)}</Notice>}
      <DialogActions>
        <Button onClick={onCancel}>Cancel</Button>
        <Button variant={danger ? "danger" : "primary"} onClick={confirm} busy={busy}>
          {label}
        </Button>
      </DialogActions>
    </>
  );
}

/** A short error in full; a long one shows its start and opens to the rest. */
function ErrorText({ error }: { error: string }) {
  const preview = errorPreview(error);
  if (preview === null) {
    return <p className={styles.error}>{error}</p>;
  }

  return (
    <details className={styles.more}>
      <summary>
        <span className={styles.closed}>
          <span className={styles.error}>{preview}</span> <span className={styles.toggle}>Show all</span>
        </span>
        <span className={`${styles.opened} ${styles.toggle}`}>Show less</span>
      </summary>
      <p className={styles.error}>{error}</p>
    </details>
  );
}

/**
 * The project's failed batches (docs/decisions/0041): what Pulse accepted but
 * could not store. Members see why each failed, never what was in it; owners
 * send them back to be stored or delete them.
 */
export function FailedBatchesSection({ projectId, owner }: { projectId: string; owner: boolean }) {
  const api = useApi();
  const load = useCallback(
    async (signal: AbortSignal): Promise<Loaded> => ({ page: await api.deadLetters(projectId, undefined, signal), at: Date.now() }),
    [api, projectId],
  );
  const { data, error, loading, reload } = useQuery(`dead-letters:${projectId}`, load);
  const [more, setMore] = useState<{ base: Loaded; items: DeadLetter[]; next: string | null } | null>(null);
  const [fetching, setFetching] = useState(false);
  const [message, setMessage] = useState<Message | null>(null);
  const [retrying, setRetrying] = useState<string | null>(null);
  const [asking, setAsking] = useState<Asking | null>(null);

  // Later pages belong to the first page they followed; a reload starts again from the newest.
  const extra = more !== null && more.base === data ? more : null;
  const page = data?.page;
  const items = page ? [...page.items, ...(extra?.items ?? [])] : [];
  const next = extra ? extra.next : (page?.next ?? null);
  const counted = data ? notKeptText(data.page, data.at) : null;
  const single = typeof asking === "object" ? asking : null;
  const close = () => setAsking(null);

  async function showMore() {
    if (!data || next === null) {
      return;
    }

    setFetching(true);
    try {
      const following = await api.deadLetters(projectId, next);
      setMore({ base: data, items: [...(extra?.items ?? []), ...following.items], next: following.next });
    } catch (failure) {
      setMessage({ tone: "error", text: errorMessage(failure) });
    } finally {
      setFetching(false);
    }
  }

  async function retry(letter: DeadLetter) {
    setRetrying(letter.id);
    setMessage(null);
    try {
      setMessage({ tone: "success", text: retriedText(await api.retryDeadLetters(projectId, letter.id), false) });
      reload();
    } catch (failure) {
      setMessage({ tone: "error", text: errorMessage(failure) });
    } finally {
      setRetrying(null);
    }
  }

  function done(text: string) {
    setMessage({ tone: "success", text });
    setAsking(null);
    reload();
  }

  return (
    <Section
      title="Failed batches"
      labelledBy="failed-batches"
      description="Batches Pulse accepted but could not store, after three tries or because it could not read them. Each waits here for the project's retention, at most 7 days. The list shows why a batch failed, never what was in it."
      actions={
        owner &&
        page !== undefined &&
        (page.total > 0 || page.notKept > 0) && (
          <>
            {page.total > 0 && <Button onClick={() => setAsking("retry")}>Retry all</Button>}
            <Button onClick={() => setAsking("delete")}>Delete all</Button>
          </>
        )
      }
    >
      {message && <Notice tone={message.tone}>{message.text}</Notice>}
      {counted && <Notice tone="warn">{counted}</Notice>}
      {loading ? (
        <SkeletonRows rows={2} label="Loading failed batches" />
      ) : error && !data ? (
        <ErrorState error={error} onRetry={reload} />
      ) : data && items.length > 0 ? (
        <>
          <Table label="Failed batches">
            <thead>
              <tr>
                <th scope="col">Failed</th>
                <th scope="col">Batch</th>
                <th scope="col">Error</th>
                <th scope="col">Kept until</th>
                {owner && (
                  <th scope="col">
                    <span className="visually-hidden">Actions</span>
                  </th>
                )}
              </tr>
            </thead>
            <tbody>
              {items.map((letter) => {
                const ago = formatAgo(letter.failedAt, data.at);
                return (
                  <tr key={letter.id}>
                    <td className={styles.when}>
                      <time dateTime={letter.failedAt} title={formatDateTime(letter.failedAt)}>
                        {ago}
                      </time>
                    </td>
                    <td className={styles.batch}>
                      <span className={styles.contents}>{batchContents(letter)}</span>
                      {letter.spanNames.length > 0 && <span className={styles.names}>{letter.spanNames.join(", ")}</span>}
                    </td>
                    <td className={styles.errorCell}>
                      <ErrorText error={letter.error} />
                      <span className={styles.tries}>{gaveUp(letter)}</span>
                    </td>
                    <td className={styles.when}>
                      <time dateTime={letter.expiresAt} title={formatDateTime(letter.expiresAt)}>
                        {formatDate(letter.expiresAt)}
                      </time>
                    </td>
                    {owner && (
                      <td className={styles.actionCell}>
                        <div className={styles.rowActions}>
                          <Button
                            variant="ghost"
                            size="sm"
                            busy={retrying === letter.id}
                            onClick={() => retry(letter)}
                            aria-label={`Retry the batch that failed ${ago}`}
                          >
                            Retry
                          </Button>
                          <Button variant="ghost" size="sm" onClick={() => setAsking(letter)} aria-label={`Delete the batch that failed ${ago}`}>
                            Delete
                          </Button>
                        </div>
                      </td>
                    )}
                  </tr>
                );
              })}
            </tbody>
          </Table>
          {next !== null && (
            <div>
              <Button onClick={showMore} busy={fetching}>
                Show older
              </Button>
            </div>
          )}
          <p className={styles.footnote}>
            {plural(data.page.total, "failed batch", "failed batches")} kept, of {formatWhole(data.page.limit)} allowed. Each is
            deleted on the date in its row, or with the project.
            {!owner && " Only owners of the organisation can retry or delete them."}
          </p>
        </>
      ) : (
        <p className="muted">
          No failed batches. If the workers cannot store a batch, it waits here so {owner ? "you" : "an owner"} can retry it.
        </p>
      )}

      <Dialog
        open={asking === "retry"}
        onClose={close}
        title="Retry all failed batches?"
        description="Pulse sends them back to be stored, oldest first, and stops if it gets busy; the rest stay here. A batch that fails again comes back here."
      >
        {asking === "retry" && (
          <ConfirmAction
            label="Retry all"
            run={async () => retriedText(await api.retryDeadLetters(projectId), true)}
            onDone={done}
            onCancel={close}
          />
        )}
      </Dialog>

      <Dialog open={asking === "delete"} onClose={close} title="Delete all failed batches?" description={page && deleteAllText(page)}>
        {asking === "delete" && (
          <ConfirmAction
            danger
            label="Delete all"
            run={async () => {
              await api.deleteDeadLetters(projectId);
              return "Failed batches deleted.";
            }}
            onDone={done}
            onCancel={close}
          />
        )}
      </Dialog>

      <Dialog
        open={single !== null}
        onClose={close}
        title="Delete this failed batch?"
        description={
          single &&
          data &&
          `${batchContents(single)}, failed ${formatAgo(single.failedAt, data.at)}. It is deleted for good; its spans were never stored.`
        }
      >
        {single && (
          <ConfirmAction
            danger
            label="Delete batch"
            run={async () => {
              await api.deleteDeadLetters(projectId, single.id);
              return "The failed batch was deleted.";
            }}
            onDone={done}
            onCancel={close}
          />
        )}
      </Dialog>
    </Section>
  );
}
