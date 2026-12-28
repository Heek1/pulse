"use client";

import { usePathname, useRouter, useSearchParams } from "next/navigation";
import { Suspense, useCallback, useMemo, useState } from "react";
import { TimeChart } from "@/components/charts/TimeChart";
import { ModelTable } from "@/components/models/ModelTable";
import { useApi } from "@/components/providers/ApiProvider";
import { useCurrentProject } from "@/components/providers/MeProvider";
import { Button, ButtonLink } from "@/components/ui/Button";
import { RangePicker, Select } from "@/components/ui/Controls";
import { PageHeader, Section } from "@/components/ui/Page";
import { EmptyState, ErrorState, NotFoundState, Notice, Skeleton, SkeletonRows } from "@/components/ui/States";
import { errorMessage } from "@/lib/api/client";
import type { ModelMetrics } from "@/lib/api/types";
import { formatCost, formatCount, formatDuration, plural } from "@/lib/format";
import {
  bucketGrid,
  chartedModels,
  errorRate,
  formatDurationTick,
  formatPercent,
  INTERVAL_LABEL,
  INTERVAL_MS,
  modelsViewFromParams,
  modelsViewToParams,
  selectedModel,
  type ModelsView,
} from "@/lib/metrics";
import { modelColor } from "@/lib/modelColor";
import { cacheSavingText, cacheUse } from "@/lib/promptCache";
import { RANGES, tracesHref, windowFor } from "@/lib/traceFilters";
import { useQuery } from "@/lib/useQuery";
import styles from "./models.module.css";

/** The data last shown for a project, kept on screen while another range loads. */
interface Kept {
  projectId: string;
  data: ModelMetrics;
}

/**
 * The header stays outside the part that reads the filters from the address.
 * The static demo builds this page before any address exists: from the
 * Suspense boundary down it shows the default models view until the scripts
 * run, while the header is ready in the HTML and never redrawn.
 */
export default function ModelsPage() {
  const context = useCurrentProject();
  if (!context) {
    return <NotFoundState what="project" />;
  }

  const projectId = context.project.id;
  return (
    <>
      <PageHeader
        title="Models"
        description={`Spend, speed and errors of the models ${context.project.name} called.`}
        actions={<ButtonLink href={`/projects/${encodeURIComponent(projectId)}/models/swap`}>Simulate a model swap</ButtonLink>}
      />
      <Suspense fallback={<ModelsBody projectId={projectId} query="" />}>
        <ModelsBodyFromAddress projectId={projectId} />
      </Suspense>
    </>
  );
}

function ModelsBodyFromAddress({ projectId }: { projectId: string }) {
  return <ModelsBody projectId={projectId} query={useSearchParams().toString()} />;
}

function ModelsBody({ projectId, query }: { projectId: string; query: string }) {
  const router = useRouter();
  const pathname = usePathname();
  const view = useMemo(() => modelsViewFromParams(new URLSearchParams(query)), [query]);
  const api = useApi();

  const load = useCallback(
    (signal: AbortSignal) => api.modelMetrics(projectId, windowFor(view.range, Date.now()), signal),
    [api, projectId, view.range],
  );
  const metrics = useQuery(projectId ? `models:${projectId}:${view.range}` : null, load);

  // Keep the frame while another range loads, instead of flashing skeletons.
  const [kept, setKept] = useState<Kept | null>(null);
  if (metrics.data && projectId && kept?.data !== metrics.data) {
    setKept({ projectId, data: metrics.data });
  }

  const setView = useCallback(
    (next: ModelsView) => {
      const nextQuery = modelsViewToParams(next).toString();
      router.replace(nextQuery ? `${pathname}?${nextQuery}` : pathname, { scroll: false });
    },
    [pathname, router],
  );

  const shown = metrics.data ?? (kept?.projectId === projectId ? kept.data : undefined);
  const stale = shown !== undefined && (metrics.data === undefined || (metrics.refreshing && !metrics.loading));
  const rangeIndex = RANGES.findIndex((r) => r.value === view.range);
  const rangeLabel = RANGES[rangeIndex]?.label ?? "24 hours";
  const longer = RANGES[rangeIndex + 1];
  const charted = shown ? chartedModels(shown) : [];
  const selected = selectedModel(charted, view);

  return (
    <>
      <div className={styles.toolbar}>
        <RangePicker value={view.range} onChange={(range) => setView({ ...view, range })} />
        <Select
          aria-label="Chart"
          value={selected ? String(charted.indexOf(selected)) : ""}
          disabled={charted.length === 0}
          onChange={(event) => {
            const model = charted[Number(event.target.value)];
            setView(
              event.target.value === "" || !model
                ? { range: view.range }
                : { range: view.range, model: model.model, provider: model.provider },
            );
          }}
        >
          <option value="">All models</option>
          {charted.map((m, i) => (
            <option key={`${m.provider}/${m.model}`} value={i}>
              {m.model}
              {charted.some((other) => other !== m && other.model === m.model) ? ` (${m.provider})` : ""}
            </option>
          ))}
        </Select>
        <div className={styles.end}>
          <Button size="sm" onClick={metrics.reload} busy={metrics.refreshing && !metrics.loading}>
            Refresh
          </Button>
        </div>
      </div>

      {shown === undefined ? (
        metrics.error !== undefined ? (
          <ErrorState error={metrics.error} onRetry={metrics.reload} />
        ) : (
          <div className={styles.loading} aria-busy="true">
            <Skeleton height={76} />
            <Skeleton height={200} />
            <SkeletonRows rows={4} label="Loading models" />
          </div>
        )
      ) : shown.totals.calls === 0 ? (
        <EmptyState title={`No model calls in the last ${rangeLabel}`}>
          <p>
            Pulse charts the spans that name a model. Wrap your client with <code>pulse.wrap()</code>, or call{" "}
            <code>set_model()</code> and <code>set_usage()</code> on your own spans.
          </p>
          <div className={styles.emptyActions}>
            {longer && <Button onClick={() => setView({ range: longer.value })}>Look at the last {longer.label}</Button>}
            <ButtonLink href={tracesHref(projectId, { range: view.range })}>Open traces</ButtonLink>
          </div>
        </EmptyState>
      ) : (
        <Models
          projectId={projectId}
          data={shown}
          view={view}
          stale={stale}
          error={metrics.error}
          rangeLabel={rangeLabel}
        />
      )}
    </>
  );
}

function Models({
  projectId,
  data,
  view,
  stale,
  error,
  rangeLabel,
}: {
  projectId: string;
  data: ModelMetrics;
  view: ModelsView;
  stale: boolean;
  error: unknown;
  rangeLabel: string;
}) {
  const charted = chartedModels(data);
  const selected = selectedModel(charted, view);
  const totals = selected?.totals ?? data.totals;
  const cache = cacheUse(totals);
  const streamed = totals.streamedCalls ?? 0;
  const grid = bucketGrid(data.from, data.to, data.interval, selected?.series ?? data.series);
  const times = grid.map((b) => b.at);
  const step = INTERVAL_MS[data.interval];
  const per = INTERVAL_LABEL[data.interval];
  const ink = selected ? modelColor(selected.model) : "var(--chart-ink)";
  const calls = (i: number) => {
    const stats = grid[i]?.stats;
    return stats
      ? `${plural(stats.calls, "call")}${stats.errors > 0 ? `, ${plural(stats.errors, "error")}` : ""}`
      : "No model calls";
  };

  return (
    <>
      {error !== undefined && <Notice tone="error">{errorMessage(error)}</Notice>}
      {view.model && !selected && (
        <Notice tone="warn">
          <code>{view.model}</code> has no chart for the last {rangeLabel}: it made no calls, or it is not among the{" "}
          {charted.length} costliest models. The charts show every model.
        </Notice>
      )}

      <dl className={[styles.stats, stale ? styles.stale : ""].filter(Boolean).join(" ")}>
        <div>
          <dt>Cost</dt>
          <dd className="num">{formatCost(totals.costUsd)}</dd>
        </div>
        <div>
          <dt>Calls</dt>
          <dd className="num">{formatCount(totals.calls)}</dd>
        </div>
        <div>
          <dt>Errors</dt>
          <dd className="num">
            {formatCount(totals.errors)} <span className="muted">({formatPercent(errorRate(totals))})</span>
          </dd>
        </div>
        <div>
          <dt>Median latency</dt>
          <dd className="num">{totals.p50Ms === null ? "–" : formatDuration(totals.p50Ms)}</dd>
        </div>
        <div>
          <dt>p95 latency</dt>
          <dd className="num">{totals.p95Ms === null ? "–" : formatDuration(totals.p95Ms)}</dd>
        </div>
        {streamed > 0 && (
          <div>
            <dt>Median first token</dt>
            <dd className="num">{formatDuration(totals.firstTokenP50Ms ?? 0)}</dd>
          </div>
        )}
        <div>
          <dt>Tokens in / out</dt>
          <dd className="num">
            {formatCount(totals.inputTokens)} <span className="muted">/</span> {formatCount(totals.outputTokens)}
          </dd>
        </div>
        {cache && (
          <div className={styles.wideStat}>
            <dt>Prompt cache</dt>
            <dd className="num">
              {cacheSavingText(cache) ?? "no difference"}{" "}
              <span className="muted">({formatPercent(cache.read / Math.max(1, totals.inputTokens))} of input read)</span>
            </dd>
          </div>
        )}
      </dl>

      <Section
        title="Spend"
        description={`Cost per ${per}${selected ? ` for ${selected.model}` : ", all models"}.`}
        labelledBy="spend-title"
      >
        <TimeChart
          label={`Cost per ${per}`}
          kind="columns"
          times={times}
          step={step}
          // A bucket without calls cost nothing; latency, below, has no value there.
          series={[{ key: "cost", label: "Cost", color: ink, values: grid.map((b) => b.stats?.costUsd ?? 0) }]}
          format={formatCost}
          details={calls}
          stale={stale}
        />
      </Section>

      <Section
        title="Latency"
        description={`How long model calls took, per ${per}: p95 and the median${selected ? ` for ${selected.model}` : ""}.`}
        labelledBy="latency-title"
      >
        <TimeChart
          label={`Latency per ${per}`}
          kind="lines"
          times={times}
          step={step}
          series={[
            { key: "p95", label: "p95", color: ink, values: grid.map((b) => b.stats?.p95Ms ?? null) },
            { key: "p50", label: "Median", color: "var(--chart-ink-dim)", values: grid.map((b) => b.stats?.p50Ms ?? null) },
          ]}
          format={formatDuration}
          formatAxis={formatDurationTick}
          details={calls}
          stale={stale}
        />
      </Section>

      {streamed > 0 && (
        <Section
          title="Time to first token"
          description={`How long people waited before an answer started to appear, per ${per}. ${formatCount(streamed)} of ${plural(totals.calls, "call")} streamed.`}
          labelledBy="first-token-title"
        >
          <TimeChart
            label={`Time to first token per ${per}`}
            kind="lines"
            times={times}
            step={step}
            series={[
              { key: "p95", label: "p95", color: ink, values: grid.map((b) => b.stats?.firstTokenP95Ms ?? null) },
              { key: "p50", label: "Median", color: "var(--chart-ink-dim)", values: grid.map((b) => b.stats?.firstTokenP50Ms ?? null) },
            ]}
            format={formatDuration}
            formatAxis={formatDurationTick}
            details={(i) => {
              const count = grid[i]?.stats?.streamedCalls ?? 0;
              return count > 0 ? `${plural(count, "streamed call")}` : "No streamed calls";
            }}
            stale={stale}
          />
        </Section>
      )}

      <Section
        title="By model"
        description={`Costliest first. A model's name opens its traces.${
          data.models.length > charted.length ? ` The charts cover the ${charted.length} costliest.` : ""
        }`}
        labelledBy="by-model-title"
      >
        <ModelTable projectId={projectId} models={data.models} totals={data.totals} range={view.range} stale={stale} />
      </Section>
    </>
  );
}
