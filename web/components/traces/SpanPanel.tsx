"use client";

import Link from "next/link";
import { useCallback, useEffect, useRef, useState } from "react";
import { useApi } from "@/components/providers/ApiProvider";
import { useCurrentProject } from "@/components/providers/MeProvider";
import { Button } from "@/components/ui/Button";
import { CopyButton } from "@/components/ui/Copy";
import { Badge, ErrorState, Notice, Skeleton } from "@/components/ui/States";
import type { Span, SpanEval } from "@/lib/api/types";
import { describeGuard } from "@/lib/budget";
import { asMessages, contentToText, isEmptyContent } from "@/lib/content";
import { errorsHref, rangeSince } from "@/lib/errors";
import { checksText } from "@/lib/evals";
import { formatCost, formatCount, formatDuration } from "@/lib/format";
import { cacheSavingText, cacheTokensText, cacheUse } from "@/lib/promptCache";
import { promptsHref } from "@/lib/prompts";
import { useQuery } from "@/lib/useQuery";
import { KindTag, ModelName } from "./Labels";
import { ReplayDialog } from "./ReplayDialog";
import styles from "./SpanPanel.module.css";

interface SpanPanelProps {
  projectId: string;
  traceId: string;
  /** The trace's start, so the API reads only the days around it. */
  at: string;
  span: Span;
  /** The evaluators' results on this span (docs/decisions/0044). */
  checks: readonly SpanEval[];
  /** Where the waterfall starts, to show when the span began within the trace. */
  traceStartMs: number;
  onClose: () => void;
}

/** Content is shown as text only; it never becomes markup, a link or a style. */
const NOT_CAPTURED = "Not captured. The SDK records content unless the app turns it off (capture_content=False).";

function ContentView({ value, emptyText = NOT_CAPTURED }: { value: unknown; emptyText?: string }) {
  if (isEmptyContent(value)) {
    return <p className={styles.empty}>{emptyText}</p>;
  }

  const messages = asMessages(value);
  if (messages) {
    return (
      <ol className={styles.messages}>
        {messages.map((message, index) => (
          <li key={index} className={styles.message} data-role={message.role}>
            <span className={styles.role}>{message.role}</span>
            <pre className={styles.text}>{message.text}</pre>
          </li>
        ))}
      </ol>
    );
  }

  return <pre className={styles.code}>{contentToText(value)}</pre>;
}

function ContentSection({
  title,
  value,
  optional = false,
  emptyText,
}: {
  title: string;
  value: unknown;
  optional?: boolean;
  emptyText?: string;
}) {
  if (optional && isEmptyContent(value)) {
    return null;
  }

  return (
    <section className={styles.section}>
      <div className={styles.sectionHead}>
        <h3 className={styles.sectionTitle}>{title}</h3>
        {!isEmptyContent(value) && <CopyButton text={contentToText(value)} label={`Copy ${title.toLowerCase()}`} />}
      </div>
      <ContentView value={value} emptyText={emptyText} />
    </section>
  );
}

/** What the project's evaluators made of the span's reply. */
function ChecksSection({ projectId, checks }: { projectId: string; checks: readonly SpanEval[] }) {
  return (
    <section className={styles.section} aria-labelledby="span-checks">
      <div className={styles.sectionHead}>
        <h3 id="span-checks" className={styles.sectionTitle}>
          Checks
        </h3>
        <span className={styles.checksSummary}>{checksText(checks)}</span>
      </div>
      <ul className={styles.checks}>
        {checks.map((check) => (
          <li key={check.evaluatorId} className={styles.check} data-passed={check.passed}>
            <Badge tone={check.passed ? "live" : "error"}>{check.passed ? "Passed" : "Failed"}</Badge>
            <span className={styles.checkName}>{check.name}</span>
            <span className={styles.checkReason}>{check.reason}</span>
          </li>
        ))}
      </ul>
      <Link className={styles.checksLink} href={`/projects/${encodeURIComponent(projectId)}/evals`}>
        All evaluators
      </Link>
    </section>
  );
}

export function SpanPanel({ projectId, traceId, at, span, checks, traceStartMs, onClose }: SpanPanelProps) {
  const api = useApi();
  const heading = useRef<HTMLHeadingElement>(null);
  const load = useCallback(
    (signal: AbortSignal) => api.spanContent(projectId, traceId, span.spanId, at, signal),
    [api, projectId, traceId, span.spanId, at],
  );
  const { data, error, loading, reload } = useQuery(`span:${traceId}:${span.spanId}`, load);
  const startsAt = Date.parse(span.startedAt) - traceStartMs;
  const tokens = (span.inputTokens ?? 0) + (span.outputTokens ?? 0);
  const cache = cacheUse(span);
  const saving = cache && cacheSavingText(cache);
  const owner = useCurrentProject()?.organization.role === "owner";
  const [replaying, setReplaying] = useState(false);
  const [openedAt] = useState(() => Date.now());

  // A new span starts at the top of the panel; on narrow screens, where the panel
  // sits under the waterfall, the page scrolls to it.
  useEffect(() => {
    const panel = heading.current?.closest("aside");
    panel?.scrollTo({ top: 0 });
    if (panel && window.matchMedia("(max-width: 1279px)").matches) {
      const still = window.matchMedia("(prefers-reduced-motion: reduce)").matches;
      panel.scrollIntoView({ block: "start", behavior: still ? "auto" : "smooth" });
    }
  }, [span.spanId]);

  return (
    <aside className={styles.panel} aria-labelledby="span-title">
      <div className={styles.head}>
        <KindTag kind={span.kind} />
        <h2 id="span-title" ref={heading} className={styles.title}>
          {span.name}
        </h2>
        <button type="button" className={styles.close} onClick={onClose} aria-label="Close span details">
          <svg viewBox="0 0 12 12" aria-hidden="true" focusable="false">
            <path d="m3 3 6 6M9 3l-6 6" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" />
          </svg>
        </button>
      </div>

      {span.status === "error" && (
        <Notice tone="error">
          {span.errorMessage ?? "This step failed without a message."}
          {span.errorId && (
            <>
              {" "}
              <Link href={errorsHref(projectId, { error: span.errorId, range: rangeSince(span.startedAt, openedAt) })}>
                How often this happens
              </Link>
            </>
          )}
        </Notice>
      )}
      {span.guard && <Notice tone={span.guard.action === "block" ? "error" : "warn"}>{describeGuard(span.guard, span.model)}</Notice>}

      <dl className={styles.facts}>
        <div>
          <dt>Duration</dt>
          <dd className="num">{formatDuration(span.durationMs)}</dd>
        </div>
        {typeof span.firstTokenMs === "number" && (
          <div>
            <dt>First token</dt>
            <dd className="num">after {formatDuration(span.firstTokenMs)}</dd>
          </div>
        )}
        <div>
          <dt>Starts at</dt>
          <dd className="num">+{formatDuration(Math.max(startsAt, 0))}</dd>
        </div>
        {span.model && (
          <div className={styles.wideFact}>
            <dt>Model</dt>
            <dd>
              <ModelName model={span.model} />
              {span.provider && <span className="muted"> · {span.provider}</span>}
            </dd>
          </div>
        )}
        {span.prompt && (
          <div className={styles.wideFact}>
            <dt>Prompt</dt>
            <dd>
              <Link className={styles.promptLink} href={promptsHref(projectId, { prompt: span.prompt.name })}>
                {span.prompt.name}
              </Link>
              <span className="muted">{span.prompt.version === null ? ", no version" : `, version ${span.prompt.version}`}</span>
            </dd>
          </div>
        )}
        {(span.inputTokens !== null || span.outputTokens !== null) && (
          <div>
            <dt>Tokens</dt>
            <dd className="num" title={`${formatCount(span.inputTokens ?? 0)} in, ${formatCount(span.outputTokens ?? 0)} out`}>
              {formatCount(tokens)}
              <span className="muted">
                {" "}
                ({formatCount(span.inputTokens ?? 0)} in)
              </span>
            </dd>
          </div>
        )}
        {span.costUsd !== null && (
          <div>
            <dt>Cost</dt>
            <dd className="num">{formatCost(span.costUsd)}</dd>
          </div>
        )}
        {cache && (
          <div className={styles.wideFact}>
            <dt>Cached input</dt>
            <dd className="num">
              {cacheTokensText(cache)}
              {saving && <span className="muted">, {saving}</span>}
            </dd>
          </div>
        )}
      </dl>

      {span.kind === "llm" && (
        <div className={styles.replay}>
          <p className={styles.replayText}>Try this call on another model, or with an edited prompt.</p>
          <Button size="sm" onClick={() => setReplaying(true)}>
            Replay
          </Button>
          <ReplayDialog
            key={span.spanId}
            open={replaying}
            onClose={() => setReplaying(false)}
            projectId={projectId}
            traceId={traceId}
            at={at}
            span={span}
            owner={owner}
          />
        </div>
      )}

      {checks.length > 0 && <ChecksSection projectId={projectId} checks={checks} />}

      {loading ? (
        <div className={styles.loading} role="status" aria-label="Loading span content">
          <Skeleton height={14} width="40%" />
          <Skeleton height={64} />
          <Skeleton height={14} width="40%" />
          <Skeleton height={96} />
        </div>
      ) : error && !data ? (
        <ErrorState error={error} onRetry={reload} title="The content could not be loaded" />
      ) : data ? (
        <>
          <ContentSection title="Input" value={data.input} />
          <ContentSection
            title="Output"
            value={data.output}
            emptyText={span.status === "error" ? "No output: this step failed before it returned one." : undefined}
          />
          <ContentSection title="Attributes" value={data.attributes} optional />
        </>
      ) : null}
    </aside>
  );
}
