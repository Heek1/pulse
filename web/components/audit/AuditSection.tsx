"use client";

import { useCallback, useEffect, useRef, useState, type CSSProperties } from "react";
import { useApi } from "@/components/providers/ApiProvider";
import { Button } from "@/components/ui/Button";
import { CopyButton } from "@/components/ui/Copy";
import { Section } from "@/components/ui/Page";
import { ErrorState, Notice, SkeletonRows } from "@/components/ui/States";
import { errorMessage } from "@/lib/api/client";
import type { AuditCheck, AuditEntry, AuditPage, MeOrganization } from "@/lib/api/types";
import {
  AUDIT_GENESIS,
  checkWitness,
  describeAuditEntry,
  describeBreak,
  readWitness,
  writeWitness,
  type WitnessCheck,
} from "@/lib/audit";
import { formatDateTime, plural } from "@/lib/format";
import { useQuery } from "@/lib/useQuery";
import styles from "./AuditSection.module.css";

const PAGE_SIZE = 50;

type LinkState = "unchecked" | "intact" | "broken";

type EntryRowData = { kind: "entry"; entry: AuditEntry; state: LinkState; linkBroken: boolean };
type Row = EntryRowData | { kind: "missing"; seq: number };

type Check =
  | { status: "idle" }
  | { status: "checking" }
  | { status: "done"; result: AuditCheck; witness: WitnessCheck }
  | { status: "failed"; error: unknown };

function browserStorage(): Storage | undefined {
  try {
    return window.localStorage;
  } catch {
    return undefined;
  }
}

/** What a finished check says about one entry and the link to the entry before it. */
function stateOf(seq: number, check: Check): { state: LinkState; linkBroken: boolean } {
  const unchecked = { state: "unchecked", linkBroken: false } as const;
  // A rewritten history checks out on its own; none of it can be vouched for.
  if (check.status !== "done" || check.witness.kind === "rewritten") {
    return unchecked;
  }

  const { result } = check;
  if (result.broken === null) {
    return result.head !== null && seq <= result.head.seq ? { state: "intact", linkBroken: false } : unchecked;
  }

  const { seq: at, reason } = result.broken;
  if (seq < at || (reason === "head" && seq === at)) {
    return { state: "intact", linkBroken: false };
  }

  if (seq === at && (reason === "changed" || reason === "unlinked")) {
    return { state: "broken", linkBroken: reason === "unlinked" };
  }

  return unchecked;
}

/** The loaded entries as rows, with a placeholder where the check found an entry missing. */
function rowsOf(entries: readonly AuditEntry[], check: Check, complete: boolean): Row[] {
  const rows: Row[] = entries.map((entry) => ({ kind: "entry", entry, ...stateOf(entry.seq, check) }));
  if (check.status === "done" && check.result.broken?.reason === "missing") {
    const seq = check.result.broken.seq;
    const index = entries.findIndex((entry) => entry.seq < seq);
    if (index !== -1 || complete) {
      rows.splice(index === -1 ? rows.length : index, 0, { kind: "missing", seq });
    }
  }

  return rows;
}

function Actor({ entry }: { entry: AuditEntry }) {
  if (entry.actor === null) {
    return <span>Command line</span>;
  }

  return <span>{entry.actor.login === null ? "A former member" : `@${entry.actor.login}`}</span>;
}

function EntryRow({ row, delay, organization }: { row: EntryRowData; delay: number; organization: MeOrganization }) {
  const { entry, state, linkBroken } = row;
  const projectName = (id: string) => organization.projects.find((p) => p.id === id)?.name;
  return (
    <li
      className={styles.entry}
      data-state={state}
      data-link={linkBroken ? "broken" : undefined}
      style={{ "--delay": `${delay}ms` } as CSSProperties}
    >
      <span className={styles.seq}>#{entry.seq}</span>
      <span className={styles.node} aria-hidden="true" />
      <div className={styles.body}>
        <p className={styles.what}>
          {describeAuditEntry(entry, projectName)}
          {state === "intact" && <span className="visually-hidden"> Intact.</span>}
        </p>
        <p className={styles.meta}>
          {state === "broken" && <span className={styles.breaks}>The chain breaks here</span>}
          <Actor entry={entry} />
          <time dateTime={entry.at}>{formatDateTime(entry.at)}</time>
          <code className={styles.hash} title={entry.hash}>
            <span className="visually-hidden">Hash </span>
            {entry.hash.slice(0, 12)}
          </code>
        </p>
      </div>
    </li>
  );
}

function CheckResult({ check, onAccept }: { check: Check; onAccept: () => void }) {
  if (check.status === "failed") {
    return <Notice tone="error">The chain could not be checked. {errorMessage(check.error)}</Notice>;
  }

  if (check.status !== "done") {
    return null;
  }

  const { result, witness } = check;
  const checkedAt = formatDateTime(result.checkedAt);
  if (result.broken !== null) {
    const { seq, reason } = result.broken;
    return (
      <div className={styles.result} data-tone="broken" role="alert">
        <p className={styles.verdict}>
          {reason === "head" ? "Audit chain broken at its end" : `Audit chain broken at entry #${seq}`}
        </p>
        <p>{describeBreak(seq, reason)}</p>
        <p className={styles.resultMeta}>
          {result.entries === 0 ? "No entry before it could be confirmed." : `Entries #1 to #${result.entries} are intact.`}{" "}
          Checked {checkedAt}.
        </p>
      </div>
    );
  }

  if (witness.kind === "rewritten") {
    return (
      <div className={styles.result} data-tone="broken" role="alert">
        <p className={styles.verdict}>Audit history was rewritten</p>
        <p>
          The chain checks out on its own, but entry #{witness.witness.seq} is not the one this browser saw on{" "}
          {formatDateTime(witness.witness.checkedAt)}:{" "}
          {witness.hash === null ? "it is gone." : "its hash has changed, so the entries up to it were recomputed."}
        </p>
        <dl className={styles.hashes}>
          <dt>Seen then</dt>
          <dd>
            <code>{witness.witness.hash}</code>
          </dd>
          <dt>Now</dt>
          <dd>{witness.hash === null ? "No such entry" : <code>{witness.hash}</code>}</dd>
        </dl>
        <div>
          <Button size="sm" onClick={onAccept}>
            Accept the chain as it is now
          </Button>
        </div>
        <p className={styles.resultMeta}>Accept it only if you know why it changed, such as a database restored from a backup.</p>
      </div>
    );
  }

  const head = result.head;
  return (
    <div className={styles.result} data-tone="intact" role="status">
      <p className={styles.verdict}>Audit chain intact</p>
      <p>
        {head === null
          ? "Nothing is recorded yet, and nothing was removed."
          : `${plural(result.entries, "entry", "entries")} checked, from the first to the newest, #${head.seq}. Checked ${checkedAt}.`}
      </p>
      {head !== null && (
        <>
          <div className={styles.head}>
            <span className={styles.headLabel}>Newest hash</span>
            <code className={styles.headHash}>{head.hash}</code>
            <CopyButton text={head.hash} label="Copy hash" />
          </div>
          <p className={styles.resultMeta}>
            {witness.kind === "kept"
              ? `This browser last checked the chain on ${formatDateTime(witness.witness.checkedAt)}, at #${witness.witness.seq}, and that entry is unchanged.`
              : "This browser now remembers the newest hash, to notice if history is ever rewritten."}{" "}
            Keep a copy elsewhere too: a rewrite of the whole chain shows only against an earlier hash.
          </p>
        </>
      )}
    </div>
  );
}

/**
 * The organisation's audit log (docs/decisions/0024): every administrative
 * change in a hash chain, newest first, and a check of the whole chain that
 * lights it up link by link, or shows where it breaks.
 */
export function AuditSection({ organization, changes }: { organization: MeOrganization; changes: number }) {
  const api = useApi();
  const id = organization.id;
  const load = useCallback((signal: AbortSignal) => api.audit(id, { limit: PAGE_SIZE }, signal), [api, id]);
  const { data: first, error, loading, reload } = useQuery(`audit:${id}`, load);
  const [older, setOlder] = useState<{ after: AuditPage; items: AuditEntry[]; nextBefore: number | null } | null>(null);
  const [olderBusy, setOlderBusy] = useState(false);
  const [olderError, setOlderError] = useState<unknown>(null);
  const [check, setCheck] = useState<Check>({ status: "idle" });
  const seenChanges = useRef(changes);

  // A change made elsewhere on the page is in the log by the time it is shown as done.
  useEffect(() => {
    if (seenChanges.current !== changes) {
      seenChanges.current = changes;
      reload();
    }
  }, [changes, reload]);

  // Older pages belong to the first page they were read after.
  const pages = older !== null && older.after === first ? older : null;
  const entries = [...(first?.items ?? []), ...(pages?.items ?? [])];
  const nextBefore = pages !== null ? pages.nextBefore : (first?.nextBefore ?? null);

  async function showOlder() {
    if (first === undefined || nextBefore === null) {
      return;
    }

    setOlderBusy(true);
    setOlderError(null);
    try {
      const page = await api.audit(id, { before: nextBefore, limit: PAGE_SIZE });
      setOlder({ after: first, items: [...(pages?.items ?? []), ...page.items], nextBefore: page.nextBefore });
    } catch (failure) {
      setOlderError(failure);
    } finally {
      setOlderBusy(false);
    }
  }

  async function verify() {
    setCheck({ status: "checking" });
    try {
      const result = await api.verifyAudit(id);
      let witness: WitnessCheck = { kind: "first" };
      if (result.intact) {
        const storage = browserStorage();
        witness = await checkWitness(readWitness(storage, id), result.head, async (seq) => {
          const page = await api.audit(id, { before: seq + 1, limit: 1 });
          return page.items[0]?.seq === seq ? page.items[0].hash : null;
        });
        if (witness.kind !== "rewritten" && result.head !== null) {
          writeWitness(storage, id, { ...result.head, checkedAt: result.checkedAt });
        }
      }

      setCheck({ status: "done", result, witness });
      // Show every entry the check covered, including any added since the list was read.
      if (result.head !== null && result.head.seq > (first?.items[0]?.seq ?? 0)) {
        reload();
      }
    } catch (failure) {
      setCheck({ status: "failed", error: failure });
    }
  }

  function accept() {
    if (check.status !== "done" || check.result.head === null) {
      return;
    }

    writeWitness(browserStorage(), id, { ...check.result.head, checkedAt: check.result.checkedAt });
    setCheck({ ...check, witness: { kind: "first" } });
  }

  const complete = first !== undefined && nextBefore === null;
  const rows = rowsOf(entries, check, complete);
  const checking = check.status === "checking";
  return (
    <Section
      title="Audit log"
      labelledBy="audit"
      description="Every change to members, projects and keys, newest first. Each entry holds the SHA-256 of the one before it, so changing or removing any entry breaks the chain from there on."
      actions={
        <Button variant="primary" onClick={verify} busy={checking}>
          {checking ? "Verifying…" : "Verify the chain"}
        </Button>
      }
    >
      <CheckResult check={check} onAccept={accept} />
      {loading ? (
        <SkeletonRows rows={4} label="Loading the audit log" />
      ) : error && first === undefined ? (
        <ErrorState error={error} onRetry={reload} />
      ) : entries.length === 0 ? (
        <p className="muted">
          Nothing recorded yet. Changes to members, projects and keys show up here from now on, each one linked to the last.
        </p>
      ) : (
        <>
          <ol className={styles.chain} aria-label="Audit log, newest first" data-checking={checking || undefined}>
            {rows.map((row, i) =>
              row.kind === "missing" ? (
                <li key={`missing-${row.seq}`} className={styles.entry} data-state="missing">
                  <span className={styles.seq}>#{row.seq}</span>
                  <span className={styles.node} aria-hidden="true" />
                  <div className={styles.body}>
                    <p className={styles.what}>Entry #{row.seq} is missing</p>
                    <p className={styles.meta}>
                      <span className={styles.breaks}>The chain breaks here</span>
                      <span>It was removed from the log.</span>
                    </p>
                  </div>
                </li>
              ) : (
                <EntryRow
                  key={row.entry.seq}
                  row={row}
                  organization={organization}
                  // A check lights the chain up from its first entry to its newest.
                  delay={Math.min((rows.length - 1 - i) * 45, 900)}
                />
              ),
            )}
            {complete && (
              <li className={styles.genesis}>
                <span className={styles.seq} />
                <span className={styles.node} aria-hidden="true" />
                <p className={styles.meta}>
                  Start of the chain: entry #1 points to <code className={styles.hash}>{AUDIT_GENESIS.slice(0, 12)}</code>
                </p>
              </li>
            )}
          </ol>
          {olderError !== null && <Notice tone="error">{errorMessage(olderError)}</Notice>}
          {nextBefore !== null && (
            <div>
              <Button onClick={showOlder} busy={olderBusy}>
                Show older entries
              </Button>
            </div>
          )}
        </>
      )}
    </Section>
  );
}
