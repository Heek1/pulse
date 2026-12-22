"use client";

import Link from "next/link";
import { usePathname, useRouter, useSearchParams } from "next/navigation";
import { Suspense, useCallback, useMemo, useState, type ReactNode } from "react";
import { TimeChart } from "@/components/charts/TimeChart";
import { useApi } from "@/components/providers/ApiProvider";
import { useCurrentProject } from "@/components/providers/MeProvider";
import { Button, ButtonLink } from "@/components/ui/Button";
import { CodeBlock } from "@/components/ui/Copy";
import { RangePicker, Select } from "@/components/ui/Controls";
import { PageHeader, Section, Table } from "@/components/ui/Page";
import { EmptyState, ErrorState, NotFoundState, Notice, Skeleton, SkeletonRows } from "@/components/ui/States";
import { errorMessage } from "@/lib/api/client";
import type { PromptList, PromptReport, PromptVersion } from "@/lib/api/types";
import { rateText } from "@/lib/evals";
import { helpfulShare } from "@/lib/feedback";
import { formatCost, formatCount, formatDuration, formatWhole, plural } from "@/lib/format";
import { formatDurationTick, formatPercent, INTERVAL_LABEL, INTERVAL_MS } from "@/lib/metrics";
import {
  compareLatest,
  comparisonText,
  deltaText,
  errorShare,
  evalRows,
  hourText,
  MIN_CALLS_TO_COMPARE,
  MIN_CHECKS_TO_COMPARE,
  PROMPT_RANGES,
  promptsHref,
  promptsViewFromParams,
  promptsViewToParams,
  promptsWindow,
  ratingsOf,
  relativeChange,
  selectedPrompt,
  versionColor,
  versionLabel,
  versionLines,
  versionName,
  type PromptRange,
  type PromptsView,
} from "@/lib/prompts";
import { tracesHref } from "@/lib/traceFilters";
import { useQuery } from "@/lib/useQuery";
import styles from "./prompts.module.css";

const SDK_PROMPT_DOCS = "https://github.com/Heek1/pulse/blob/main/sdk/python/README.md#prompt-versions";

const EXAMPLE = `with pulse.prompt("support_reply", version="12"):
    reply = client.messages.create(model="claude-sonnet-5-5", max_tokens=1024, messages=messages)`;

const RANGE_VALUES = PROMPT_RANGES.map((r) => r.value);

/** What was last shown, kept on screen while the next range or prompt loads. */
interface Kept<T> {
  key: string;
  data: T;
}

const cx = (...names: (string | false | undefined)[]) => names.filter(Boolean).join(" ");

/**
 * The header stays outside the part that reads the view from the address, so
 * the static demo has it in its HTML before the scripts run.
 */
export default function PromptsPage() {
  const context = useCurrentProject();
  if (!context) {
    return <NotFoundState what="project" />;
  }

  const projectId = context.project.id;
  return (
    <>
      <PageHeader
        title="Prompts"
        description={`The prompt templates ${context.project.name} calls models with, and their versions side by side: what each costs, how fast it answers, how often it fails, and what evaluators and people think of its answers.`}
      />
      <Suspense fallback={<PromptsBody projectId={projectId} query="" />}>
        <PromptsBodyFromAddress projectId={projectId} />
      </Suspense>
    </>
  );
}

function PromptsBodyFromAddress({ projectId }: { projectId: string }) {
  return <PromptsBody projectId={projectId} query={useSearchParams().toString()} />;
}

function Loading() {
  return (
    <div className={styles.loading} aria-busy="true">
      <Skeleton height={76} />
      <Skeleton height={240} />
      <SkeletonRows rows={4} label="Loading prompts" />
    </div>
  );
}

function PromptsBody({ projectId, query }: { projectId: string; query: string }) {
  const router = useRouter();
  const pathname = usePathname();
  const view = useMemo(() => promptsViewFromParams(new URLSearchParams(query)), [query]);
  const api = useApi();

  const loadList = useCallback(
    (signal: AbortSignal) => {
      const { from, to } = promptsWindow(view.range, Date.now());
      return api.prompts(projectId, { from, to }, signal);
    },
    [api, projectId, view.range],
  );
  const list = useQuery(`prompts:${projectId}:${view.range}`, loadList);
  const [keptList, setKeptList] = useState<Kept<PromptList> | null>(null);
  if (list.data && keptList?.data !== list.data) {
    setKeptList({ key: projectId, data: list.data });
  }

  const shownList = list.data ?? (keptList?.key === projectId ? keptList.data : undefined);
  // The prompt named in the address loads at once; if the list shows it made no calls, the most used one does.
  const listed = (name: string) => shownList === undefined || shownList.prompts.some((p) => p.name === name);
  const name = view.prompt !== undefined && listed(view.prompt) ? view.prompt : shownList && selectedPrompt(shownList)?.name;
  const missing = view.prompt !== undefined && list.data !== undefined && !listed(view.prompt);

  const loadReport = useCallback(
    (signal: AbortSignal) => api.promptVersions(projectId, { name: name ?? "", ...promptsWindow(view.range, Date.now()) }, signal),
    [api, projectId, view.range, name],
  );
  const report = useQuery(name ? `prompt-versions:${projectId}:${view.range}:${name}` : null, loadReport);
  const reportKey = `${projectId}:${name ?? ""}`;
  const [keptReport, setKeptReport] = useState<Kept<PromptReport> | null>(null);
  if (report.data && keptReport?.data !== report.data) {
    setKeptReport({ key: reportKey, data: report.data });
  }

  const shownReport = report.data ?? (keptReport?.key === reportKey ? keptReport.data : undefined);
  const reportStale = shownReport !== undefined && (report.data === undefined || (report.refreshing && !report.loading));
  const listStale = shownList !== undefined && (list.data === undefined || (list.refreshing && !list.loading));

  const setView = useCallback(
    (next: PromptsView) => {
      const nextQuery = promptsViewToParams(next).toString();
      router.replace(nextQuery ? `${pathname}?${nextQuery}` : pathname, { scroll: false });
    },
    [pathname, router],
  );

  const rangeIndex = PROMPT_RANGES.findIndex((r) => r.value === view.range);
  const rangeLabel = PROMPT_RANGES[rangeIndex]?.label ?? "7 days";
  const longer = PROMPT_RANGES[rangeIndex + 1];
  const refreshing = (list.refreshing && !list.loading) || (report.refreshing && !report.loading);

  return (
    <>
      <div className={styles.toolbar}>
        <RangePicker value={view.range} ranges={RANGE_VALUES} onChange={(range) => setView({ ...view, range })} />
        <Select
          aria-label="Prompt"
          value={name ?? ""}
          disabled={!shownList || shownList.prompts.length === 0}
          onChange={(event) => setView({ range: view.range, prompt: event.target.value })}
        >
          {shownList === undefined
            ? name && <option value={name}>{name}</option>
            : shownList.prompts.map((p) => (
                <option key={p.name} value={p.name}>
                  {p.name}
                </option>
              ))}
        </Select>
        <div className={styles.end}>
          <Button
            size="sm"
            onClick={() => {
              list.reload();
              report.reload();
            }}
            busy={refreshing}
          >
            Refresh
          </Button>
        </div>
      </div>

      {shownList === undefined ? (
        list.error !== undefined ? (
          <ErrorState error={list.error} onRetry={list.reload} />
        ) : (
          <Loading />
        )
      ) : shownList.prompts.length === 0 ? (
        <EmptyState title={`No model calls named a prompt in the last ${rangeLabel}`}>
          <p>
            Run the calls that use a prompt template inside <code>pulse.prompt</code>, with the template&apos;s version. The
            Python, TypeScript and .NET SDKs send both with each model call.
          </p>
          <div className={styles.emptyCode}>
            <CodeBlock code={EXAMPLE} label="Python" />
          </div>
          <div className={styles.emptyActions}>
            {longer && <Button onClick={() => setView({ range: longer.value })}>Look at the last {longer.label}</Button>}
            <ButtonLink href={SDK_PROMPT_DOCS}>How prompt versions work</ButtonLink>
          </div>
        </EmptyState>
      ) : (
        <>
          {list.error !== undefined && <Notice tone="error">{errorMessage(list.error)}</Notice>}
          {missing && (
            <Notice tone="warn">
              <code>{view.prompt}</code> made no model calls in the last {rangeLabel}. This shows the most used prompt instead.
            </Notice>
          )}
          {shownReport === undefined ? (
            report.error !== undefined ? (
              <ErrorState error={report.error} onRetry={report.reload} />
            ) : (
              <Loading />
            )
          ) : (
            <Versions
              projectId={projectId}
              report={shownReport}
              range={view.range}
              rangeLabel={rangeLabel}
              stale={reportStale}
              error={report.error}
            />
          )}
          <Section
            title="All prompts"
            description={`The most used first, with the version used last. A name opens its versions.${
              shownList.prompts.length >= 50 ? " The list holds the 50 most used." : ""
            }`}
            labelledBy="all-prompts-title"
          >
            <PromptTable projectId={projectId} list={shownList} current={name} range={view.range} stale={listStale} />
          </Section>
        </>
      )}
    </>
  );
}

/** One measure across the versions, newest first; a cell may show its change from the version to its right. */
function MeasureRow({ label, cells }: { label: ReactNode; cells: { value: ReactNode; delta?: string; title?: string }[] }) {
  return (
    <tr>
      <th scope="row" className={styles.measure}>
        {label}
      </th>
      {cells.map((cell, i) => (
        <td key={i} className={`num ${styles.cell}`} title={cell.title}>
          <span className={styles.value}>{cell.value}</span>
          {cell.delta ? <span className={styles.delta}>{cell.delta}</span> : null}
        </td>
      ))}
    </tr>
  );
}

function soloText(report: PromptReport, rangeLabel: string): string {
  const [newest, previous] = report.prompt.versions;
  if (!newest) {
    return "";
  }

  if (!previous) {
    return newest.version === null
      ? "Its calls named no version. Give pulse.prompt a version, and each new one is compared here with the one before it."
      : `Only ${versionName(newest.version)} was used in the last ${rangeLabel}, so there is nothing to compare it with yet.`;
  }

  const few = newest.calls < MIN_CALLS_TO_COMPARE ? newest : previous;
  const name = versionName(few.version);
  return `${name.charAt(0).toUpperCase()}${name.slice(1)} made only ${plural(few.calls, "call")} in the last ${rangeLabel}, too few to compare. The comparison appears once both versions have made ${MIN_CALLS_TO_COMPARE}.`;
}

function Versions({
  projectId,
  report,
  range,
  rangeLabel,
  stale,
  error,
}: {
  projectId: string;
  report: PromptReport;
  range: PromptRange;
  rangeLabel: string;
  stale: boolean;
  error: unknown;
}) {
  const prompt = report.prompt;
  const versions = prompt.versions;
  const comparison = compareLatest(report);
  const text = comparison ? comparisonText(comparison) : null;
  const rows = evalRows(report);
  const { times, lines } = versionLines(report);
  const step = INTERVAL_MS[report.interval];
  const per = INTERVAL_LABEL[report.interval];

  /** A measure of each version with its change from the version to its right. */
  const measured = (of: (v: PromptVersion) => number | null, format: (value: number) => string) =>
    versions.map((v, i) => {
      const value = of(v);
      const next = versions[i + 1];
      return {
        value: value === null ? "–" : format(value),
        delta: next ? deltaText(relativeChange(of(next), value)) : undefined,
      };
    });
  const perCall = (total: (v: PromptVersion) => number) => (v: PromptVersion) => (v.calls === 0 ? null : total(v) / v.calls);
  const many = versions.length > 1;

  return (
    <>
      {error !== undefined && <Notice tone="error">{errorMessage(error)}</Notice>}

      <div className={cx(styles.summary, stale && styles.stale)}>
        <p className={styles.headline}>
          <span className={styles.count}>{formatWhole(prompt.calls)}</span> model {prompt.calls === 1 ? "call" : "calls"} with{" "}
          <code className={styles.name}>{prompt.name}</code> in the last {rangeLabel}
          {prompt.versionCount > 1 ? `, across ${prompt.versionCount} versions` : ""}.
        </p>
        {text ? (
          <>
            <p className={styles.lede}>{text.lede}</p>
            {text.people !== null && <p className={styles.lede}>{text.people}</p>}
            {text.evals.map((sentence) => (
              <p key={sentence} className={styles.lede}>
                {sentence}
              </p>
            ))}
          </>
        ) : (
          <p className={styles.lede}>{soloText(report, rangeLabel)}</p>
        )}
      </div>

      <Section
        title={many ? "Versions side by side" : "The version"}
        description={
          many
            ? `The most recently used first. Under a value, its change from the version to its right.${
                prompt.versionCount > versions.length ? ` The table holds the ${versions.length} most recently used of ${prompt.versionCount}.` : ""
              }`
            : undefined
        }
        labelledBy="versions-title"
      >
        <Table label={`Versions of ${prompt.name}`} className={cx(styles.versions, stale && styles.stale)}>
          <thead>
            <tr>
              <th scope="col" className={styles.measure}>
                <span className="visually-hidden">Measure</span>
              </th>
              {versions.map((v, i) => (
                <th key={v.version ?? ""} scope="col" className={styles.versionHead}>
                  {i < lines.length && many && (
                    <span className={styles.swatch} style={{ background: versionColor(i) }} aria-hidden="true" />
                  )}
                  {versionLabel(v.version)}
                </th>
              ))}
            </tr>
          </thead>
          <tbody>
            <MeasureRow label="Calls" cells={versions.map((v) => ({ value: formatCount(v.calls) }))} />
            <MeasureRow
              label="Errors"
              cells={versions.map((v) => ({
                value: (
                  <>
                    {formatPercent(errorShare(v))} <span className="muted">({formatCount(v.errors)})</span>
                  </>
                ),
              }))}
            />
            {report.ratings.length > 0 && (
              <MeasureRow
                label="Helpful answers"
                cells={versions.map((v) => {
                  const ratings = ratingsOf(report, v.version);
                  return ratings === null
                    ? { value: <span className="muted">–</span>, title: "Nobody rated an answer" }
                    : {
                        value: (
                          <>
                            {helpfulShare(ratings)} <span className="muted">({plural(ratings.up + ratings.down, "rating")})</span>
                          </>
                        ),
                        title: `People rated ${formatCount(ratings.up)} helpful and ${formatCount(ratings.down)} not helpful`,
                      };
                })}
              />
            )}
            <MeasureRow label="Cost per call" cells={measured((v) => v.costPerCallUsd, formatCost)} />
            <MeasureRow label="Cost" cells={versions.map((v) => ({ value: formatCost(v.costUsd) }))} />
            <MeasureRow label="Median latency" cells={measured((v) => v.p50Ms, formatDuration)} />
            <MeasureRow label="p95 latency" cells={measured((v) => v.p95Ms, formatDuration)} />
            <MeasureRow label="Tokens in per call" cells={measured(perCall((v) => v.inputTokens), (n) => formatCount(Math.round(n)))} />
            <MeasureRow label="Tokens out per call" cells={measured(perCall((v) => v.outputTokens), (n) => formatCount(Math.round(n)))} />
            <MeasureRow label="Models" cells={versions.map((v) => ({ value: <span className={styles.models}>{v.models.join(", ")}</span> }))} />
            <MeasureRow label="First used" cells={versions.map((v) => ({ value: hourText(v.firstSeen) }))} />
            <MeasureRow label="Last used" cells={versions.map((v) => ({ value: hourText(v.lastSeen) }))} />
            {rows.length > 0 && (
              <tr>
                <th scope="rowgroup" colSpan={versions.length + 1} className={styles.group}>
                  Evaluators: share of checked calls that passed
                </th>
              </tr>
            )}
            {rows.map((row) => (
              <MeasureRow
                key={row.evaluatorId}
                label={
                  <>
                    {row.name}
                    {row.kind === "judge" && <span className="muted"> (judge)</span>}
                  </>
                }
                cells={row.cells.map((cell) =>
                  cell === null
                    ? { value: <span className="muted">–</span>, title: "Not checked" }
                    : {
                        value: (
                          <>
                            {rateText(cell.passed, cell.checked)}
                            {cell.checked < MIN_CHECKS_TO_COMPARE && (
                              <span className="muted"> ({plural(cell.checked, "check")})</span>
                            )}
                          </>
                        ),
                        title: `${formatCount(cell.passed)} of ${plural(cell.checked, "checked call")} passed`,
                      },
                )}
              />
            ))}
            <tr>
              <th scope="row" className={styles.measure}>
                Traces
              </th>
              {versions.map((v) => (
                <td key={v.version ?? ""} className={styles.cell}>
                  {v.version === null ? (
                    <span className="muted">–</span>
                  ) : (
                    <Link
                      className={styles.traces}
                      href={tracesHref(projectId, { range, prompt: prompt.name, promptVersion: v.version })}
                      aria-label={`Open traces with ${versionName(v.version)} of ${prompt.name}`}
                    >
                      Open traces
                    </Link>
                  )}
                </td>
              ))}
            </tr>
          </tbody>
        </Table>
      </Section>

      <Section
        title="Over time"
        description={`Per ${per}${
          many ? `, ${lines.length < versions.length ? `the ${lines.length} most recently used versions` : "each version"}` : ""
        }. A line breaks where its version made no calls.`}
        labelledBy="over-time-title"
      >
        <div className={styles.charts}>
          <div className={styles.chart}>
            <h3 className={styles.chartTitle}>Calls</h3>
            <TimeChart
            label={`Calls per ${per}, by version`}
            kind="lines"
            times={times}
            step={step}
            series={lines.map((l) => ({ key: l.key, label: l.label, color: l.color, values: l.calls }))}
            format={formatCount}
            stale={stale}
            height={180}
            />
          </div>
          <div className={styles.chart}>
            <h3 className={styles.chartTitle}>Cost per call</h3>
            <TimeChart
            label={`Cost per call, by version, per ${per}`}
            kind="lines"
            times={times}
            step={step}
            series={lines.map((l) => ({ key: l.key, label: l.label, color: l.color, values: l.costPerCall }))}
            format={formatCost}
            stale={stale}
            height={180}
            />
          </div>
          <div className={styles.chart}>
            <h3 className={styles.chartTitle}>Median latency</h3>
            <TimeChart
            label={`Median latency, by version, per ${per}`}
            kind="lines"
            times={times}
            step={step}
            series={lines.map((l) => ({ key: l.key, label: l.label, color: l.color, values: l.p50 }))}
            format={formatDuration}
            formatAxis={formatDurationTick}
            stale={stale}
            height={180}
            />
          </div>
        </div>
      </Section>
    </>
  );
}

function PromptTable({
  projectId,
  list,
  current,
  range,
  stale,
}: {
  projectId: string;
  list: PromptList;
  current: string | undefined;
  range: PromptRange;
  stale: boolean;
}) {
  return (
    <Table label="All prompts" className={cx(styles.prompts, stale && styles.stale)}>
      <thead>
        <tr>
          <th scope="col">Prompt</th>
          <th scope="col">Used last</th>
          <th scope="col" className={styles.right}>
            Versions
          </th>
          <th scope="col" className={styles.right}>
            Calls
          </th>
          <th scope="col" className={styles.right}>
            Errors
          </th>
          <th scope="col" className={styles.right}>
            Cost
          </th>
        </tr>
      </thead>
      <tbody>
        {list.prompts.map((p) => (
          <tr key={p.name} aria-current={p.name === current ? "true" : undefined} className={p.name === current ? styles.currentRow : undefined}>
            <th scope="row">
              <Link className={styles.promptLink} href={promptsHref(projectId, { prompt: p.name, range })} scroll={false}>
                {p.name}
              </Link>
            </th>
            <td>{p.versions[0] ? versionLabel(p.versions[0].version) : "–"}</td>
            <td className={`num ${styles.right}`}>{formatCount(p.versionCount)}</td>
            <td className={`num ${styles.right}`}>{formatCount(p.calls)}</td>
            <td className={`num ${styles.right}`}>
              {formatCount(p.errors)} <span className="muted">({formatPercent(errorShare(p))})</span>
            </td>
            <td className={`num ${styles.right}`}>{formatCost(p.costUsd)}</td>
          </tr>
        ))}
      </tbody>
    </Table>
  );
}
