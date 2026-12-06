"use client";

import { usePathname, useRouter, useSearchParams } from "next/navigation";
import { Suspense, useCallback, useMemo, useState } from "react";
import { PrivacyMatrix } from "@/components/privacy/PrivacyMatrix";
import { useApi } from "@/components/providers/ApiProvider";
import { useCurrentProject } from "@/components/providers/MeProvider";
import { Button, ButtonLink } from "@/components/ui/Button";
import { RangePicker } from "@/components/ui/Controls";
import { PageHeader, Section } from "@/components/ui/Page";
import { EmptyState, ErrorState, NotFoundState, Notice, Skeleton, SkeletonRows } from "@/components/ui/States";
import { errorMessage } from "@/lib/api/client";
import type { MetricsInterval, PrivacyMetrics } from "@/lib/api/types";
import { formatWhole, plural } from "@/lib/format";
import { INTERVAL_LABEL } from "@/lib/metrics";
import {
  kindLabel,
  PRIVACY_RANGES,
  privacyMatrix,
  privacyQuery,
  privacyRangeFromParams,
  privacyRangeToParams,
  redactFailures,
  REDACT_FAILED,
  spanNameRows,
  type PrivacyRange,
} from "@/lib/privacy";
import { tracesHref } from "@/lib/traceFilters";
import { useQuery } from "@/lib/useQuery";
import styles from "./privacy.module.css";

const SDK_PRIVACY_DOCS = "https://github.com/Heek1/pulse/blob/main/sdk/python/README.md#privacy-shield";

/** What one dot of the matrix covers, in words. */
const DOT: Record<MetricsInterval, string> = {
  "1m": "one minute",
  "5m": "5 minutes",
  "15m": "15 minutes",
  "1h": "one hour",
  "6h": "6 hours",
  "1d": "one day",
};

const RANGE_VALUES = PRIVACY_RANGES.map((r) => r.value);

/** The data last shown for a project, kept on screen while another range loads. */
interface Kept {
  projectId: string;
  data: PrivacyMetrics;
}

/**
 * The header stays outside the part that reads the range from the address, so
 * the static demo has it in its HTML before the scripts run.
 */
export default function PrivacyPage() {
  const context = useCurrentProject();
  if (!context) {
    return <NotFoundState what="project" />;
  }

  const projectId = context.project.id;
  return (
    <>
      <PageHeader
        title="Privacy Shield"
        description={`What the SDK masked in ${context.project.name} before anything left the app. Pulse receives how many values of each kind were masked, never the values.`}
      />
      <Suspense fallback={<PrivacyBody projectId={projectId} query="" />}>
        <PrivacyBodyFromAddress projectId={projectId} />
      </Suspense>
    </>
  );
}

function PrivacyBodyFromAddress({ projectId }: { projectId: string }) {
  return <PrivacyBody projectId={projectId} query={useSearchParams().toString()} />;
}

function PrivacyBody({ projectId, query }: { projectId: string; query: string }) {
  const router = useRouter();
  const pathname = usePathname();
  const range = useMemo(() => privacyRangeFromParams(new URLSearchParams(query)), [query]);
  const api = useApi();

  const load = useCallback(
    (signal: AbortSignal) => api.privacyMetrics(projectId, privacyQuery(range, Date.now()), signal),
    [api, projectId, range],
  );
  const metrics = useQuery(projectId ? `privacy:${projectId}:${range}` : null, load);

  // Keep the frame while another range loads, instead of flashing skeletons.
  const [kept, setKept] = useState<Kept | null>(null);
  if (metrics.data && projectId && kept?.data !== metrics.data) {
    setKept({ projectId, data: metrics.data });
  }

  const setRange = useCallback(
    (next: PrivacyRange) => {
      const nextQuery = privacyRangeToParams(next).toString();
      router.replace(nextQuery ? `${pathname}?${nextQuery}` : pathname, { scroll: false });
    },
    [pathname, router],
  );

  const shown = metrics.data ?? (kept?.projectId === projectId ? kept.data : undefined);
  const stale = shown !== undefined && (metrics.data === undefined || (metrics.refreshing && !metrics.loading));
  const rangeIndex = PRIVACY_RANGES.findIndex((r) => r.value === range);
  const rangeLabel = PRIVACY_RANGES[rangeIndex]?.label ?? "7 days";
  const longer = PRIVACY_RANGES[rangeIndex + 1];

  return (
    <>
      <div className={styles.toolbar}>
        <RangePicker value={range} ranges={RANGE_VALUES} onChange={setRange} />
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
            <Skeleton height={64} />
            <Skeleton height={260} />
            <SkeletonRows rows={4} label="Loading Privacy Shield counts" />
          </div>
        )
      ) : shown.masked === 0 ? (
        <EmptyState title={`Nothing was masked in the last ${rangeLabel}`}>
          <p>
            The Python SDK masks email addresses, phone numbers, card numbers, IBANs, secrets and JSON Web Tokens before a span
            leaves the app, and counts them here. If your app handles personal data, check that it runs a recent SDK and that{" "}
            <code>privacy</code> is not turned off.
          </p>
          <div className={styles.emptyActions}>
            {longer && <Button onClick={() => setRange(longer.value)}>Look at the last {longer.label}</Button>}
            <ButtonLink href={SDK_PRIVACY_DOCS}>How Privacy Shield works</ButtonLink>
          </div>
        </EmptyState>
      ) : (
        <Privacy projectId={projectId} data={shown} range={range} rangeLabel={rangeLabel} stale={stale} error={metrics.error} />
      )}
    </>
  );
}

function Privacy({
  projectId,
  data,
  range,
  rangeLabel,
  stale,
  error,
}: {
  projectId: string;
  data: PrivacyMetrics;
  range: PrivacyRange;
  rangeLabel: string;
  stale: boolean;
  error: unknown;
}) {
  const matrix = privacyMatrix(data);
  const places = spanNameRows(data);
  const failures = redactFailures(data);
  const top = data.kinds.find((k) => k.kind !== REDACT_FAILED);
  const topLabel = kindLabel(top?.kind ?? "");
  const share = top ? Math.round((top.masked / data.masked) * 100) : 0;
  const kinds = data.kinds.filter((k) => k.kind !== REDACT_FAILED).length;
  // Kinds the API did not break out per bucket: they share the row "Other kinds".
  const hidden = data.kinds.filter((k) => !matrix.rows.some((row) => row.key === k.kind)).length;

  return (
    <>
      {error !== undefined && <Notice tone="error">{errorMessage(error)}</Notice>}
      {failures > 0 && (
        <Notice tone="warn">
          The app&apos;s own <code>redact</code> hook raised on {plural(failures, "string")} in the last {rangeLabel}. The SDK
          dropped {failures === 1 ? "it" : "them"} instead of sending {failures === 1 ? "it" : "them"}, so nothing leaked, but the
          hook needs fixing.{matrix.rows.some((row) => row.warn) && <> The row &ldquo;Dropped by the redact hook&rdquo; shows when.</>}
        </Notice>
      )}

      <div className={[styles.summary, stale ? styles.stale : ""].filter(Boolean).join(" ")}>
        <p className={styles.headline}>
          <span className={styles.count}>{formatWhole(data.masked)}</span>{" "}
          {data.masked === 1 ? "value" : "values"} masked before {data.masked === 1 ? "it" : "they"} left the app in the last{" "}
          {rangeLabel}.
        </p>
        {top && (
          <p className={styles.lede}>
            {plural(kinds, "kind")} of personal data. {topLabel.custom ? <code>{topLabel.label}</code> : topLabel.label} came up
            most often: {share < 1 ? "under 1" : share}% of the values.
          </p>
        )}
      </div>

      <Section
        title="By kind over time"
        description={`How many values of each kind were masked, per ${INTERVAL_LABEL[data.interval]}.${
          hidden > 0 ? ` ${plural(hidden, "rarer kind")} share the row “Other kinds”.` : ""
        }`}
        labelledBy="over-time-title"
      >
        <PrivacyMatrix
          label={`Masked values by kind, per ${INTERVAL_LABEL[data.interval]}`}
          matrix={matrix}
          per={DOT[data.interval]}
          stale={stale}
        />
      </Section>

      <Section
        title="Where values were masked"
        description="The span names that carried the most masked values. They come from your code, so they show where personal data enters the app."
        labelledBy="where-title"
        actions={<ButtonLink href={tracesHref(projectId, { range })}>Open traces</ButtonLink>}
      >
        <ol className={[styles.places, stale ? styles.stale : ""].filter(Boolean).join(" ")}>
          {places.map((place) => (
            <li key={place.name} className={styles.place}>
              <div className={styles.placeHead}>
                <code className={styles.placeName}>{place.name}</code>
                <span className={`num ${styles.placeCount}`}>{formatWhole(place.masked)}</span>
              </div>
              <div className={styles.bar} aria-hidden="true">
                <span style={{ width: `${Math.max(1, place.share * 100)}%` }} />
              </div>
              <ul className={styles.placeKinds} aria-label={`Kinds masked in ${place.name}`}>
                {place.kinds.map((k) => (
                  <li key={k.kind} className={k.kind === REDACT_FAILED ? styles.warnKind : undefined}>
                    {k.custom ? <code>{k.label}</code> : k.label} <span className="num">{formatWhole(k.count)}</span>
                  </li>
                ))}
              </ul>
            </li>
          ))}
        </ol>
      </Section>

      <p className={styles.note}>
        These counts come from the <code>pulse.privacy.*</code> attributes the SDK adds to each span after masking it. The
        original values never reach Pulse, so no page here can show them. <a href={SDK_PRIVACY_DOCS}>How Privacy Shield works</a>
      </p>
    </>
  );
}
