"use client";

import { usePathname, useRouter, useSearchParams } from "next/navigation";
import { Suspense, useCallback, useId, useMemo, useState } from "react";
import { TimeChart } from "@/components/charts/TimeChart";
import { ModelHead, RowLink, SwapHeadline, SwapStats, SwapTable } from "@/components/models/SwapParts";
import { useApi } from "@/components/providers/ApiProvider";
import { useCurrentProject } from "@/components/providers/MeProvider";
import { Button, ButtonLink } from "@/components/ui/Button";
import { RangePicker, Select } from "@/components/ui/Controls";
import { PageHeader, Section } from "@/components/ui/Page";
import { EmptyState, ErrorState, NotFoundState, Notice, Skeleton, SkeletonRows } from "@/components/ui/States";
import { errorMessage } from "@/lib/api/client";
import type { ModelPrice, ModelSwap } from "@/lib/api/types";
import { formatCost, formatCount, plural } from "@/lib/format";
import {
  dayGrid,
  formatModelRef,
  parseModelRef,
  pickTarget,
  sameModel,
  SWAP_RANGES,
  swapViewFromParams,
  swapViewToParams,
  type ModelRef,
  type SwapView,
} from "@/lib/modelSwap";
import { modelColor } from "@/lib/modelColor";
import { RANGES, tracesHref, windowFor } from "@/lib/traceFilters";
import { useQuery } from "@/lib/useQuery";
import styles from "./swap.module.css";

const DAY_MS = 86_400_000;

/** The simulation last shown for a project, kept on screen while another one loads. */
interface Kept {
  projectId: string;
  data: ModelSwap;
}

/**
 * The Model Swap Simulator (docs/decisions/0022): what the recorded model
 * calls of a window would have cost on another model, per day, feature, user
 * and model. Like the Models page, the header stays outside the part that
 * reads the address, so the static demo can build it as HTML.
 */
export default function ModelSwapPage() {
  const context = useCurrentProject();
  if (!context) {
    return <NotFoundState what="project" />;
  }

  const projectId = context.project.id;
  return (
    <>
      <PageHeader
        title="Model swap"
        description={`What the model calls of ${context.project.name} would have cost on another model.`}
        actions={<ButtonLink href={`/projects/${encodeURIComponent(projectId)}/models`}>Back to Models</ButtonLink>}
      />
      <Suspense fallback={<SwapBody projectId={projectId} query="" />}>
        <SwapBodyFromAddress projectId={projectId} />
      </Suspense>
    </>
  );
}

function SwapBodyFromAddress({ projectId }: { projectId: string }) {
  return <SwapBody projectId={projectId} query={useSearchParams().toString()} />;
}

/** "gpt-4.1", or "gpt-4.1 (openai)" when two providers share the name. */
function modelLabel(model: ModelRef, all: readonly ModelRef[]): string {
  return all.some((other) => other !== model && other.model === model.model) ? `${model.model} (${model.provider})` : model.model;
}

function SwapBody({ projectId, query }: { projectId: string; query: string }) {
  const router = useRouter();
  const pathname = usePathname();
  const api = useApi();
  const sourceId = useId();
  const targetId = useId();
  const view = useMemo(() => swapViewFromParams(new URLSearchParams(query)), [query]);

  const loadPrices = useCallback((signal: AbortSignal) => api.prices(signal), [api]);
  const prices = useQuery("prices", loadPrices);
  const picked = prices.data ? pickTarget(prices.data.models, view.target) : undefined;
  const target = picked?.price;

  const { range, source } = view;
  const load = useCallback(
    (signal: AbortSignal) =>
      api.modelSwap(
        projectId,
        {
          ...windowFor(range, Date.now()),
          targetProvider: target!.provider,
          targetModel: target!.model,
          sourceProvider: source?.provider,
          sourceModel: source?.model,
        },
        signal,
      ),
    [api, projectId, range, source, target],
  );
  const swap = useQuery(
    target ? `swap:${projectId}:${range}:${formatModelRef(target)}:${source ? formatModelRef(source) : ""}` : null,
    load,
  );

  // Keep the frame while another simulation loads, instead of flashing skeletons.
  const [kept, setKept] = useState<Kept | null>(null);
  if (swap.data && kept?.data !== swap.data) {
    setKept({ projectId, data: swap.data });
  }

  // The models to swap from: every model call lists them all. With one model
  // chosen, the list of the window is asked for once.
  const listKey = `${projectId}:${range}`;
  const [known, setKnown] = useState<{ key: string; models: readonly ModelRef[] } | null>(null);
  const loadModels = useCallback(
    (signal: AbortSignal) =>
      api.modelSwap(projectId, { ...windowFor(range, Date.now()), targetProvider: target!.provider, targetModel: target!.model }, signal),
    [api, projectId, range, target],
  );
  const needList = source !== undefined && target !== undefined && known?.key !== listKey;
  const everything = useQuery(needList ? `swap-models:${listKey}` : null, loadModels);
  const listed = source === undefined ? swap.data?.models : everything.data?.models;
  if (listed && (known?.key !== listKey || known.models !== listed)) {
    setKnown({ key: listKey, models: listed });
  }

  const sources: readonly ModelRef[] = [
    ...(known?.key === listKey ? known.models : []),
    ...(source && !(known?.key === listKey && known.models.some((m) => sameModel(m, source))) ? [source] : []),
  ];

  const setView = useCallback(
    (next: SwapView) => {
      const nextQuery = swapViewToParams(next).toString();
      router.replace(nextQuery ? `${pathname}?${nextQuery}` : pathname, { scroll: false });
    },
    [pathname, router],
  );

  const shown = swap.data ?? (kept?.projectId === projectId ? kept.data : undefined);
  const stale = shown !== undefined && (swap.data === undefined || (swap.refreshing && !swap.loading));
  const rangeIndex = RANGES.findIndex((r) => r.value === range);
  const rangeLabel = RANGES[rangeIndex]?.label ?? "30 days";
  const longer = SWAP_RANGES.find((r) => RANGES.findIndex((x) => x.value === r) > rangeIndex);
  const providers = useMemo(() => {
    const groups = new Map<string, ModelPrice[]>();
    for (const price of prices.data?.models ?? []) {
      groups.set(price.provider, [...(groups.get(price.provider) ?? []), price]);
    }

    return [...groups];
  }, [prices.data]);

  const error = prices.error ?? swap.error;
  return (
    <>
      <div className={styles.toolbar}>
        <div className={styles.sentence}>
          <label className={styles.word} htmlFor={sourceId}>
            Swap
          </label>
          <Select
            id={sourceId}
            aria-label="Swap"
            className={styles.select}
            value={source ? formatModelRef(source) : ""}
            onChange={(event) => setView({ ...view, source: parseModelRef(event.target.value) })}
          >
            <option value="">every model call</option>
            {sources.map((m) => (
              <option key={formatModelRef(m)} value={formatModelRef(m)}>
                {modelLabel(m, sources)} calls
              </option>
            ))}
          </Select>
          <label className={styles.word} htmlFor={targetId}>
            for
          </label>
          <Select
            id={targetId}
            aria-label="For model"
            className={styles.select}
            value={target ? formatModelRef(target) : ""}
            disabled={!target}
            onChange={(event) => setView({ ...view, target: parseModelRef(event.target.value) })}
          >
            {!target && <option value="">Loading models</option>}
            {providers.map(([provider, models]) => (
              <optgroup key={provider} label={provider}>
                {models.map((m) => (
                  <option key={m.model} value={formatModelRef(m)}>
                    {m.model}
                  </option>
                ))}
              </optgroup>
            ))}
          </Select>
        </div>
        <RangePicker ranges={SWAP_RANGES} value={range} onChange={(next) => setView({ ...view, range: next })} />
        <div className={styles.end}>
          <Button size="sm" onClick={swap.reload} busy={swap.refreshing && !swap.loading} disabled={!target}>
            Refresh
          </Button>
        </div>
      </div>

      {picked?.unknown && view.target && target && (
        <Notice tone="warn">
          Pulse has no price for <code>{view.target.model}</code>, so this shows <code>{target.model}</code>. Choose a model
          from the list.
        </Notice>
      )}

      {prices.data && prices.data.models.length === 0 ? (
        <EmptyState title="Pulse has no model prices">
          <p>
            The simulator prices calls from the <code>model_prices</code> table, which Pulse fills from its seed list when
            it starts.
          </p>
        </EmptyState>
      ) : shown === undefined ? (
        error !== undefined ? (
          <ErrorState error={error} onRetry={prices.error !== undefined ? prices.reload : swap.reload} />
        ) : (
          <div className={styles.loading} aria-busy="true">
            <Skeleton height={168} />
            <Skeleton height={76} />
            <SkeletonRows rows={4} label="Working out the swap" />
          </div>
        )
      ) : shown.totals.calls === 0 ? (
        <EmptyState title={`No priced model calls in the last ${rangeLabel}`}>
          <p>
            The simulator re-prices model calls whose cost Pulse recorded: spans that name a priced model and carry token
            counts.
            {shown.unpricedCalls > 0 &&
              ` ${plural(shown.unpricedCalls, "call")} in this window went to models without a price.`}
          </p>
          <div className={styles.emptyActions}>
            {longer && (
              <Button onClick={() => setView({ ...view, range: longer })}>
                Look at the last {RANGES.find((r) => r.value === longer)!.label}
              </Button>
            )}
            <ButtonLink href={`/projects/${encodeURIComponent(projectId)}/models`}>Open Models</ButtonLink>
          </div>
        </EmptyState>
      ) : (
        <Swap projectId={projectId} data={shown} range={range} stale={stale} error={swap.error} rangeLabel={rangeLabel} />
      )}
    </>
  );
}

function Swap({
  projectId,
  data,
  range,
  stale,
  error,
  rangeLabel,
}: {
  projectId: string;
  data: ModelSwap;
  range: SwapView["range"];
  stale: boolean;
  error: unknown;
  rangeLabel: string;
}) {
  const period = `the last ${rangeLabel}`;
  const targetName = data.target.model;
  const grid = dayGrid(data.from, data.to, data.days);
  const calls = (i: number) => {
    const day = grid[i]?.day;
    return day ? plural(day.calls, "call") : "No model calls";
  };

  return (
    <>
      {error !== undefined && <Notice tone="error">{errorMessage(error)}</Notice>}
      {data.unpricedCalls > 0 && (
        <Notice>
          {formatCount(data.unpricedCalls)} {data.unpricedCalls === 1 ? "call" : "calls"} to models without a price{" "}
          {data.unpricedCalls === 1 ? "is" : "are"} left out of both costs.
        </Notice>
      )}

      <SwapHeadline swap={data} period={period} stale={stale} />
      <SwapStats swap={data} period={period} stale={stale} />

      {grid.length > 1 && (
        <Section
          title="By day"
          description={`What each day's calls cost, and what they would have cost on ${targetName}. Days are UTC; the first and last are only partly in the window.`}
          labelledBy="by-day-title"
        >
          <TimeChart
            label={`Cost per day, recorded and on ${targetName}`}
            kind="lines"
            times={grid.map((point) => point.at)}
            step={DAY_MS}
            series={[
              {
                key: "recorded",
                label: "Recorded",
                color: "var(--chart-ink)",
                values: grid.map((point) => point.day?.recordedCostUsd ?? 0),
              },
              {
                key: "simulated",
                label: `On ${targetName}`,
                color: modelColor(targetName),
                values: grid.map((point) => point.day?.simulatedCostUsd ?? 0),
              },
            ]}
            format={formatCost}
            details={calls}
            stale={stale}
          />
        </Section>
      )}

      <Section title="By feature" description="Traces by name, the 10 costliest. A name opens its traces." labelledBy="by-feature-title">
        <SwapTable
          label="Cost by feature"
          headLabel="Feature"
          target={targetName}
          stale={stale}
          rows={data.features.map((f) => ({
            id: f.name ?? "",
            head:
              f.name === null ? (
                <span className={styles.unnamed}>Unnamed traces</span>
              ) : (
                <RowLink href={tracesHref(projectId, { range, name: f.name })}>{f.name}</RowLink>
              ),
            totals: f,
          }))}
        />
      </Section>

      {data.users.length > 0 && (
        <Section title="By user" description="The 10 costliest users. A user opens their traces." labelledBy="by-user-title">
          <SwapTable
            label="Cost by user"
            headLabel="User"
            target={targetName}
            stale={stale}
            rows={data.users.map((u) => ({
              id: u.userRef,
              head: (
                <RowLink mono href={tracesHref(projectId, { range, user: u.userRef })}>
                  {u.userRef}
                </RowLink>
              ),
              totals: u,
            }))}
          />
        </Section>
      )}

      <Section
        title="By model"
        description={
          data.source
            ? `Only the calls to ${data.source.model} are swapped.`
            : `Every model the calls went to, costliest first. Calls already on ${targetName} cost the same.`
        }
        labelledBy="by-model-title"
      >
        <SwapTable
          label="Cost by model"
          headLabel="Model"
          target={targetName}
          stale={stale}
          rows={data.models.map((m) => ({
            id: formatModelRef(m),
            head: (
              <ModelHead
                href={tracesHref(projectId, { range, model: m.model })}
                provider={m.provider}
                model={m.model}
                note={m.unpricedCalls > 0 ? `${formatCount(m.unpricedCalls)} without a price` : undefined}
              />
            ),
            totals: m,
          }))}
        />
      </Section>
    </>
  );
}
