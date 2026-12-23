"use client";

import Link from "next/link";
import { usePathname, useRouter, useSearchParams } from "next/navigation";
import { Suspense, useCallback, useEffect, useId, useMemo, useRef, useState, type FormEvent } from "react";
import { useApi } from "@/components/providers/ApiProvider";
import { useCurrentProject } from "@/components/providers/MeProvider";
import { TraceTable } from "@/components/traces/TraceTable";
import { Button } from "@/components/ui/Button";
import { Select } from "@/components/ui/Controls";
import { PageHeader } from "@/components/ui/Page";
import { EmptyState, ErrorState, NotFoundState, SkeletonRows } from "@/components/ui/States";
import type { TraceList, TraceTotals } from "@/lib/api/types";
import { parseQuestion, type KnownModel } from "@/lib/ask/parse";
import { readerFromParams, readerParams, readQuestion } from "@/lib/ask/read";
import {
  ANSWER_LABELS,
  ASK_ANSWERS,
  ASK_SORTS,
  askChips,
  askFilterQuery,
  askFromParams,
  askToParams,
  askTraceQuery,
  askWindowRange,
  DEFAULT_ASK,
  MAX_LIMIT,
  SORT_LABELS,
  WINDOW_CHOICES,
  windowLabel,
  windowLength,
  windowPhrase,
  withoutChip,
  type AskQuery,
} from "@/lib/ask/query";
import { formatCost, formatCount, formatDuration, plural } from "@/lib/format";
import { useQuery } from "@/lib/useQuery";
import styles from "./ask.module.css";

/** Questions that the demo's traffic answers well, and that show what the parser reads. */
const EXAMPLES = [
  "slowest Gemini calls from yesterday that failed",
  "how much did claude-sonnet-5-5 cost this week",
  "most expensive traces tagged billing in the last 7 days",
  "answers people disliked this week",
  "failed calls over 2s in the last 3 hours",
  "how many traces named answer_ticket today",
];

const NOTHING = new Set<string>();

type Answer = { kind: "list"; list: TraceList; at: number } | { kind: "total"; totals: TraceTotals };

/**
 * Ask Pulse (docs/decisions/0023): a question in plain words becomes a typed
 * query, shown as filters that can be changed, and the answer is a list of
 * traces or their totals. Where the instance has a model key, Claude reads the
 * question on the server (docs/decisions/0029), seeing only the question and
 * model names; otherwise, or when it cannot, rules read it in the browser. The
 * query lives in the address, so answers can be shared and reloaded.
 */
export default function AskPage() {
  const api = useApi();
  const loadStatus = useCallback((signal: AbortSignal) => api.askStatus(signal), [api]);
  // An API without the endpoint, or any failure, leaves the questions to the rules.
  const model = useQuery("ask-status", loadStatus).data?.model ?? null;
  const context = useCurrentProject();
  if (!context) {
    return <NotFoundState what="project" />;
  }

  const projectId = context.project.id;
  return (
    <>
      <PageHeader
        title="Ask Pulse"
        description={
          model
            ? `Ask about the traces of ${context.project.name} in plain words. Claude reads the question, never your traces, and it becomes filters you can check and change.`
            : `Ask about the traces of ${context.project.name} in plain words. The question becomes filters you can check and change, and it is never sent to a model.`
        }
      />
      {/* The address is only known in the browser; until then only the question box shows, so nothing moves. */}
      <Suspense fallback={<AskBody projectId={projectId} model={model} address="" placeholder />}>
        <AskBodyFromAddress projectId={projectId} model={model} />
      </Suspense>
    </>
  );
}

function AskBodyFromAddress({ projectId, model }: { projectId: string; model: string | null }) {
  return <AskBody projectId={projectId} model={model} address={useSearchParams().toString()} />;
}

function SearchIcon() {
  return (
    <svg className={styles.icon} viewBox="0 0 16 16" width="18" height="18" aria-hidden="true" focusable="false">
      <circle cx="7" cy="7" r="4.75" fill="none" stroke="currentColor" strokeWidth="1.5" />
      <path d="m10.5 10.5 3.25 3.25" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" />
    </svg>
  );
}

function RemoveIcon() {
  return (
    <svg viewBox="0 0 16 16" width="12" height="12" aria-hidden="true" focusable="false">
      <path d="m4 4 8 8M12 4l-8 8" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" />
    </svg>
  );
}

function AskBody({
  projectId,
  model,
  address,
  placeholder = false,
}: {
  projectId: string;
  model: string | null;
  address: string;
  placeholder?: boolean;
}) {
  const api = useApi();
  const router = useRouter();
  const pathname = usePathname();
  const inputId = useId();
  const params = useMemo(() => new URLSearchParams(address), [address]);
  const asked = params.get("q") ?? "";
  const ask = useMemo(() => askFromParams(params), [params]);
  const asking = address !== "";
  // A question Claude read keeps that in the address, with what it could not use.
  const reader = useMemo(() => readerFromParams(params), [params]);

  // The box shows the question of the address, and follows it when the address changes.
  const [question, setQuestion] = useState(asked);
  const [shown, setShown] = useState(asked);
  if (shown !== asked) {
    setShown(asked);
    setQuestion(asked);
  }

  const loadPrices = useCallback((signal: AbortSignal) => api.prices(signal), [api]);
  const prices = useQuery("prices", loadPrices);
  const models: readonly KnownModel[] = useMemo(() => prices.data?.models ?? [], [prices.data]);
  const unused = useMemo(() => (asked && !reader.byModel ? parseQuestion(asked, models).unused : []), [asked, models, reader]);

  const go = useCallback(
    (next: AskQuery, text: string | undefined, push = false, extra: Readonly<Record<string, string>> = {}) => {
      const params = askToParams(next, text);
      for (const [name, value] of Object.entries(extra)) {
        params.set(name, value);
      }

      const search = params.toString();
      const href = search ? `${pathname}?${search}` : pathname;
      if (push) {
        router.push(href, { scroll: false });
      } else {
        router.replace(href, { scroll: false });
      }
    },
    [pathname, router],
  );

  // While Claude reads a question; a new question cancels the one before.
  const [reading, setReading] = useState(false);
  const [notice, setNotice] = useState<string | null>(null);
  const pending = useRef<AbortController | null>(null);
  useEffect(() => () => pending.current?.abort(), []);

  const askQuestion = async (text: string) => {
    pending.current?.abort();
    pending.current = null;
    setReading(false);
    const trimmed = text.trim();
    if (trimmed === "") {
      setNotice(null);
      go(DEFAULT_ASK, undefined, true);
      return;
    }

    const controller = new AbortController();
    pending.current = controller;
    setReading(model !== null);
    setNotice(null);
    try {
      const read = await readQuestion(api, projectId, trimmed, model, models, controller.signal);
      setNotice(read.notice);
      go(read.query, trimmed, true, read.params);
    } catch {
      // A newer question, or leaving the page, cancelled this one.
    } finally {
      if (pending.current === controller) {
        pending.current = null;
        setReading(false);
      }
    }
  };

  const onSubmit = (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    void askQuestion(question);
  };

  const change = (next: AskQuery) => go(next, asked || undefined, false, readerParams(reader));
  const status = reading ? "Claude is reading the question…" : notice;

  const key = asking ? `ask:${projectId}:${askToParams(ask).toString()}` : null;
  const load = useCallback(
    async (signal: AbortSignal): Promise<Answer> => {
      const range = askWindowRange(ask.window, Date.now());
      if (ask.answer === "total") {
        return { kind: "total", totals: await api.traceTotals(projectId, askFilterQuery(ask, range), signal) };
      }

      return { kind: "list", list: await api.traces(projectId, askTraceQuery(ask, range), signal), at: Date.now() };
    },
    [api, ask, projectId],
  );
  const answer = useQuery(key, load);

  const windows = (WINDOW_CHOICES as readonly string[]).includes(ask.window) ? WINDOW_CHOICES : [ask.window, ...WINDOW_CHOICES];
  const chips = askChips(ask);
  const longer = longerWindow(ask.window);

  return (
    <div className={styles.ask}>
      <form role="search" className={styles.form} onSubmit={onSubmit} aria-busy={reading || undefined}>
        <div className={styles.field}>
          <SearchIcon />
          <label htmlFor={inputId} className="visually-hidden">
            Question about this project&apos;s traces
          </label>
          <input
            id={inputId}
            className={styles.input}
            type="text"
            value={question}
            onChange={(event) => setQuestion(event.target.value)}
            placeholder={EXAMPLES[0]}
            autoComplete="off"
            spellCheck={false}
            maxLength={300}
            enterKeyHint="search"
          />
        </div>
        <Button type="submit" variant="primary" className={styles.submit}>
          Ask
        </Button>
      </form>

      {/* Always present, so screen readers hear what changes in it. */}
      <p className="visually-hidden" role="status">
        {status ?? ""}
      </p>
      {status !== null && (
        <p className={reading ? styles.reading : styles.notice} aria-hidden="true">
          {status}
        </p>
      )}

      {placeholder ? null : asking ? (
        <>
          <div className={styles.query} role="group" aria-label="How Pulse reads the question">
            <Select
              aria-label="Answer"
              value={ask.answer}
              onChange={(event) => change({ ...ask, answer: event.target.value as AskQuery["answer"] })}
            >
              {ASK_ANSWERS.map((value) => (
                <option key={value} value={value}>
                  {ANSWER_LABELS[value]}
                </option>
              ))}
            </Select>
            {ask.answer === "list" && (
              <Select
                aria-label="Order"
                value={ask.sort}
                onChange={(event) => change({ ...ask, sort: event.target.value as AskQuery["sort"] })}
              >
                {ASK_SORTS.map((value) => (
                  <option key={value} value={value}>
                    {SORT_LABELS[value]}
                  </option>
                ))}
              </Select>
            )}
            <Select aria-label="Window" value={ask.window} onChange={(event) => change({ ...ask, window: event.target.value })}>
              {windows.map((value) => (
                <option key={value} value={value}>
                  {windowLabel(value)}
                </option>
              ))}
            </Select>
            {chips.length > 0 && (
              <ul className={styles.chips} aria-label="Filters">
                {chips.map((chip) => (
                  <li key={chip.key} className={styles.chip}>
                    <span className={styles.chipLabel}>{chip.label}</span>
                    <button
                      type="button"
                      className={styles.remove}
                      aria-label={`Remove filter: ${chip.label}`}
                      onClick={() => change(withoutChip(ask, chip.key))}
                    >
                      <RemoveIcon />
                    </button>
                  </li>
                ))}
              </ul>
            )}
          </div>

          {reader.byModel ? (
            <p className={styles.unused}>
              Read by Claude.{" "}
              {reader.note ? (
                <>
                  Not used: <q>{reader.note}</q>. Change the filters above, or ask again in other words.
                </>
              ) : (
                "Check the filters above; you can change any of them."
              )}
            </p>
          ) : unused.length > 0 && (
            <p className={styles.unused}>
              Not used:{" "}
              {unused.map((word, index) => (
                <span key={word}>
                  {index > 0 && ", "}
                  <q>{word}</q>
                </span>
              ))}
              . Change the filters above, or ask again in other words.
            </p>
          )}

          <section className={styles.answer} aria-label="Answer" aria-busy={answer.loading || undefined}>
            {answer.error !== undefined && answer.data === undefined ? (
              <ErrorState error={answer.error} onRetry={answer.reload} />
            ) : answer.data === undefined ? (
              <SkeletonRows rows={6} label="Looking for the answer" />
            ) : answer.data.kind === "total" ? (
              <TotalsAnswer
                projectId={projectId}
                totals={answer.data.totals}
                ask={ask}
                onList={() => change({ ...ask, answer: "list" })}
                onLonger={longer ? () => change({ ...ask, window: longer }) : undefined}
              />
            ) : (
              <ListAnswer
                projectId={projectId}
                list={answer.data.list}
                at={answer.data.at}
                ask={ask}
                onMore={() => change({ ...ask, limit: MAX_LIMIT })}
                onLonger={longer ? () => change({ ...ask, window: longer }) : undefined}
              />
            )}
          </section>
        </>
      ) : (
        <section className={styles.start} aria-labelledby={`${inputId}-examples`}>
          <h2 id={`${inputId}-examples`} className={styles.startTitle}>
            Try a question
          </h2>
          <ul className={styles.examples}>
            {EXAMPLES.map((example) => (
              <li key={example}>
                <button type="button" className={styles.example} onClick={() => void askQuestion(example)}>
                  {example}
                </button>
              </li>
            ))}
          </ul>
        </section>
      )}

      {!placeholder && <Understands model={model} />}
    </div>
  );
}

/** The next longer of the windows the page offers, for an empty answer. */
function longerWindow(window: string): string | null {
  const length = windowLength(window) ?? (window === "today" || window === "yesterday" ? 86_400_000 : 7 * 86_400_000);
  for (const choice of ["24h", "7d", "30d"]) {
    if (windowLength(choice)! > length) {
      return choice;
    }
  }

  return null;
}

function NoMatch({ ask, onLonger }: { ask: AskQuery; onLonger?: () => void }) {
  return (
    <EmptyState title="No traces match">
      <p>Nothing {windowPhrase(ask.window)} matches these filters. Remove one, or look further back.</p>
      {onLonger && (
        <div>
          <Button onClick={onLonger}>Search a longer window</Button>
        </div>
      )}
    </EmptyState>
  );
}

function ListAnswer({
  projectId,
  list,
  at,
  ask,
  onMore,
  onLonger,
}: {
  projectId: string;
  list: TraceList;
  at: number;
  ask: AskQuery;
  onMore: () => void;
  onLonger?: () => void;
}) {
  if (list.items.length === 0) {
    return <NoMatch ask={ask} onLonger={onLonger} />;
  }

  const count = list.items.length;
  const full = count >= ask.limit;
  return (
    <>
      <p className={styles.count} role="status">
        {full
          ? `The ${count} ${ask.sort} traces ${windowPhrase(ask.window)}.`
          : `${plural(count, "trace")} ${windowPhrase(ask.window)}, ${ask.sort} first.`}
      </p>
      <TraceTable projectId={projectId} traces={list.items} now={at} added={NOTHING} stale={false} />
      {full && ask.limit < MAX_LIMIT && (
        <div className={styles.more}>
          <Button onClick={onMore}>Show up to {MAX_LIMIT}</Button>
        </div>
      )}
    </>
  );
}

function TotalsAnswer({
  projectId,
  totals,
  ask,
  onList,
  onLonger,
}: {
  projectId: string;
  totals: TraceTotals;
  ask: AskQuery;
  onList: () => void;
  onLonger?: () => void;
}) {
  if (totals.traces === 0) {
    return <NoMatch ask={ask} onLonger={onLonger} />;
  }

  const failedShare = totals.errorTraces / totals.traces;
  return (
    <div className={styles.totals}>
      <p className={styles.headline} role="status">
        <span className={styles.figure}>{formatCost(totals.costUsd)}</span> across {plural(totals.traces, "trace")}{" "}
        {windowPhrase(ask.window)}.
      </p>
      <dl className={styles.stats}>
        <div>
          <dt>Traces</dt>
          <dd className="num">{formatCount(totals.traces)}</dd>
        </div>
        <div>
          <dt>Failed</dt>
          <dd>
            <span className="num">{formatCount(totals.errorTraces)}</span>{" "}
            <span className={styles.share}>({(failedShare * 100).toFixed(failedShare > 0 && failedShare < 0.01 ? 1 : 0)}%)</span>
          </dd>
        </div>
        <div>
          <dt>Tokens in and out</dt>
          <dd>
            <span className="num">{formatCount(totals.inputTokens)}</span> / <span className="num">{formatCount(totals.outputTokens)}</span>
          </dd>
        </div>
        <div>
          <dt>Median duration</dt>
          <dd className="num">{totals.p50Ms === null ? "–" : formatDuration(totals.p50Ms)}</dd>
        </div>
        <div>
          <dt>95th percentile</dt>
          <dd className="num">{totals.p95Ms === null ? "–" : formatDuration(totals.p95Ms)}</dd>
        </div>
      </dl>
      {(ask.model || ask.provider) && (
        <p className={styles.note}>
          These are whole traces that called {ask.model ?? `a ${ask.provider} model`}, with their other calls included.{" "}
          <Link href={`/projects/${encodeURIComponent(projectId)}/models`}>Models</Link> shows what each model cost on its own.
        </p>
      )}
      <div className={styles.more}>
        <Button onClick={onList}>List these traces</Button>
      </div>
    </div>
  );
}

/** What the parser reads, so people can phrase a question it understands. */
function Understands({ model }: { model: string | null }) {
  return (
    <details className={styles.help}>
      <summary>What Pulse understands</summary>
      {model && (
        <p className={styles.helpNote}>
          Claude reads questions here, so other phrasings work too. When it cannot, Pulse&apos;s own rules read them, and they
          understand these.
        </p>
      )}
      <dl>
        <dt>When</dt>
        <dd>last 3 hours, past 2 weeks, today, yesterday, this week, last week</dd>
        <dt>Outcome</dt>
        <dd>failed, errors, successful</dd>
        <dt>Model</dt>
        <dd>OpenAI, Claude or Gemini, or a model such as gpt-5-mini</dd>
        <dt>Order</dt>
        <dd>slowest, most expensive, newest, top 10</dd>
        <dt>Thresholds</dt>
        <dd>over 2s, longer than 500ms, over $0.05, more than 5 cents</dd>
        <dt>Who and what</dt>
        <dd>user 42, session sess_8f3a, #support or tagged billing, named answer_ticket, a name in quotes</dd>
        <dt>Totals</dt>
        <dd>how much, how many, what did … cost</dd>
      </dl>
    </details>
  );
}
