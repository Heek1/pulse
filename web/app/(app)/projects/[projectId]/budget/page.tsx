"use client";

import Link from "next/link";
import { useCallback, useId, useMemo, useState, type FormEvent } from "react";
import { ForecastCone } from "@/components/budget/ForecastCone";
import { useApi } from "@/components/providers/ApiProvider";
import { useCurrentProject } from "@/components/providers/MeProvider";
import { Button } from "@/components/ui/Button";
import { Dialog, DialogActions } from "@/components/ui/Dialog";
import { TextField } from "@/components/ui/Field";
import { PageHeader, Section } from "@/components/ui/Page";
import { Badge, ErrorState, NotFoundState, Notice, Skeleton } from "@/components/ui/States";
import { ApiError, errorMessage } from "@/lib/api/client";
import {
  BUDGET_POLICIES,
  type Budget,
  type BudgetPeriod,
  type BudgetPeriodStatus,
  type BudgetResponse,
  type BudgetState,
} from "@/lib/api/types";
import {
  budgetHeadline,
  formOf,
  MAX_DOWNGRADES,
  periodDate,
  periodTitle,
  POLICY_TEXT,
  readBudgetForm,
  sameBudget,
  spentShare,
  STATE_LABEL,
  withoutBudget,
  type BudgetForm,
  type FormErrors,
} from "@/lib/budget";
import { formatCost } from "@/lib/format";
import { useQuery } from "@/lib/useQuery";
import styles from "./budget.module.css";

const SDK_GUARD_DOCS = "https://github.com/Heek1/pulse/blob/main/sdk/python/README.md#budget-guard";

const BADGE_TONE: Readonly<Record<BudgetState, "live" | "warn" | "error">> = { ok: "live", nearing: "warn", exceeded: "error" };

/** A saved or removed budget, shown until the next read of the page replaces it. */
interface Override {
  base: BudgetResponse | undefined;
  data: BudgetResponse;
}

export default function BudgetPage() {
  const context = useCurrentProject();
  if (!context) {
    return <NotFoundState what="project" />;
  }

  const { project, organization } = context;
  return (
    <>
      <PageHeader
        title="Budget Guard"
        description={`What ${project.name} spends today and this month, where spend is heading, and what the SDK does once a budget is used up.`}
      />
      <BudgetBody
        key={project.id}
        projectId={project.id}
        owner={organization.role === "owner"}
        organization={{ id: organization.id, name: organization.name }}
      />
    </>
  );
}

function BudgetBody({ projectId, owner, organization }: { projectId: string; owner: boolean; organization: { id: string; name: string } }) {
  const api = useApi();
  const load = useCallback((signal: AbortSignal) => api.budget(projectId, signal), [api, projectId]);
  const query = useQuery(`budget:${projectId}`, load);
  const [override, setOverride] = useState<Override | null>(null);
  const [message, setMessage] = useState<string | null>(null);

  const shown = override !== null && override.base === query.data ? override.data : query.data;
  const stale = shown !== undefined && query.refreshing && !query.loading;

  const replace = (data: BudgetResponse, note: string) => {
    setOverride({ base: query.data, data });
    setMessage(note);
  };

  if (shown === undefined) {
    return query.error !== undefined ? (
      <ErrorState error={query.error} onRetry={query.reload} />
    ) : (
      <div className={styles.loading} aria-busy="true">
        <Skeleton height={72} />
        <div className={styles.periods}>
          <Skeleton height={340} />
          <Skeleton height={340} />
        </div>
        <span className="visually-hidden" role="status">
          Loading the budget
        </span>
      </div>
    );
  }

  const headline = budgetHeadline(shown);
  return (
    <>
      {query.error !== undefined && <Notice tone="error">{errorMessage(query.error)}</Notice>}

      <div className={[styles.summary, stale ? styles.stale : ""].filter(Boolean).join(" ")}>
        <div className={styles.summaryText}>
          <p className={styles.headline}>
            <span className={`${styles.signal} ${styles[`signal-${headline.tone}`]}`} aria-hidden="true" />
            {headline.title}
          </p>
          <p className={styles.lede}>{headline.detail}</p>
        </div>
        <Button size="sm" onClick={query.reload} busy={stale}>
          Refresh
        </Button>
      </div>

      <div className={styles.periods}>
        <PeriodPanel which="month" period={shown.status.month} stale={stale} />
        <PeriodPanel which="day" period={shown.status.day} stale={stale} />
      </div>

      <Section
        title="Limits and policy"
        description="What the SDK does once spend reaches a limit. Until then, every call runs as asked."
        labelledBy="policy-title"
      >
        {message && <Notice tone="success">{message}</Notice>}
        {owner ? (
          <BudgetFormSection
            key={shown.budget?.updatedAt ?? "none"}
            projectId={projectId}
            budget={shown.budget}
            onSaved={(data) => replace(data, "Budget saved. The SDK applies it within 30 seconds.")}
            onRemoved={() => replace(withoutBudget(shown), "Budget removed. The SDK stops applying it within 30 seconds.")}
            onChange={() => setMessage(null)}
          />
        ) : (
          <BudgetSummary budget={shown.budget} />
        )}
      </Section>

      <p className={styles.note}>
        Days and months are UTC. Spend is the cost of the model calls Pulse could price, a few seconds behind the calls. The SDK
        reads where spend stands every 30 seconds and never waits for Pulse: if it cannot be reached, calls run as asked unless
        the app sets <code>guard_on_error=&quot;closed&quot;</code> (Python) or <code>guardOnError: &quot;closed&quot;</code>{" "}
        (TypeScript). Changes to the budget are recorded in the{" "}
        <Link href={`/organizations/${organization.id}#audit`}>audit log of {organization.name}</Link>.{" "}
        <a href={SDK_GUARD_DOCS}>How Budget Guard works</a>
      </p>
    </>
  );
}

function StateBadge({ period }: { period: BudgetPeriodStatus }) {
  return period.limitUsd === null ? <Badge>No limit</Badge> : <Badge tone={BADGE_TONE[period.state]}>{STATE_LABEL[period.state]}</Badge>;
}

function PeriodPanel({ which, period, stale }: { which: BudgetPeriod; period: BudgetPeriodStatus; stale: boolean }) {
  const titleId = useId();
  const title = periodTitle(which);
  const share = spentShare(period);
  return (
    <article className={styles.panel} aria-labelledby={titleId}>
      <header className={styles.panelHead}>
        <div>
          <h2 id={titleId} className={styles.panelTitle}>
            {title}
          </h2>
          <p className={styles.panelDate}>{periodDate(which, period)}, UTC</p>
        </div>
        <StateBadge period={period} />
      </header>
      <dl className={styles.figures}>
        <div>
          <dt>Spent</dt>
          <dd>
            <span className={`num ${styles.figure}`}>{formatCost(period.spentUsd)}</span>
            <span className={styles.figureNote}>
              {period.limitUsd === null ? "no limit set" : `of ${formatCost(period.limitUsd)} (${share}%)`}
            </span>
          </dd>
        </div>
        <div>
          <dt>Expected by the end</dt>
          <dd>
            <span className={`num ${styles.figure}`}>{formatCost(period.midUsd)}</span>
            <span className={styles.figureNote}>
              likely {formatCost(period.lowUsd)} to {formatCost(period.highUsd)}
            </span>
          </dd>
        </div>
      </dl>
      <ForecastCone label={`${title}: spend so far and forecast`} period={period} stale={stale} />
    </article>
  );
}

/** The budget as members see it: they read it, owners change it. */
function BudgetSummary({ budget }: { budget: Budget | null }) {
  if (budget === null) {
    return <p className="muted">No budget is set. An owner of the organisation can set one here.</p>;
  }

  return (
    <dl className={styles.readOnly}>
      <div>
        <dt>Monthly limit</dt>
        <dd className="num">{budget.monthlyUsd === null ? "None" : formatCost(budget.monthlyUsd)}</dd>
      </div>
      <div>
        <dt>Daily limit</dt>
        <dd className="num">{budget.dailyUsd === null ? "None" : formatCost(budget.dailyUsd)}</dd>
      </div>
      <div>
        <dt>Once a limit is reached</dt>
        <dd>
          <strong>{POLICY_TEXT[budget.policy].label}.</strong> {POLICY_TEXT[budget.policy].summary}
        </dd>
      </div>
      {budget.downgrades.length > 0 && (
        <div>
          <dt>Cheaper models</dt>
          <dd>
            <ul className={styles.pairList}>
              {budget.downgrades.map((pair) => (
                <li key={`${pair.provider}/${pair.from}`}>
                  <code>
                    {pair.provider}/{pair.from}
                  </code>{" "}
                  to <code>{pair.to}</code>
                </li>
              ))}
            </ul>
          </dd>
        </div>
      )}
      <p className={styles.ownersOnly}>Only owners of the organisation can change the budget.</p>
    </dl>
  );
}

function fieldErrors(error: unknown): FormErrors {
  if (!(error instanceof ApiError)) {
    return {};
  }

  return {
    monthlyUsd: error.field("monthlyUsd"),
    dailyUsd: error.field("dailyUsd"),
    downgrades: error.field("downgrades") ?? error.field("policy"),
  };
}

function BudgetFormSection({
  projectId,
  budget,
  onSaved,
  onRemoved,
  onChange,
}: {
  projectId: string;
  budget: Budget | null;
  onSaved: (data: BudgetResponse) => void;
  onRemoved: () => void;
  onChange: () => void;
}) {
  const api = useApi();
  const id = useId();
  const [form, setForm] = useState<BudgetForm>(() => formOf(budget));
  const [nextKey, setNextKey] = useState(() => form.pairs.length);
  const [errors, setErrors] = useState<FormErrors>({});
  const [failure, setFailure] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const [removing, setRemoving] = useState(false);

  const loadPrices = useCallback((signal: AbortSignal) => api.prices(signal), [api]);
  const prices = useQuery("prices", loadPrices);
  const providers = useMemo(() => [...new Set((prices.data?.models ?? []).map((m) => m.provider))].sort(), [prices.data]);

  const read = readBudgetForm(form);
  const unchanged = read.input !== null && sameBudget(read.input, budget);

  const update = (change: Partial<BudgetForm>) => {
    setForm((current) => ({ ...current, ...change }));
    setErrors({});
    setFailure(null);
    onChange();
  };

  const setPair = (key: number, field: "provider" | "from" | "to", value: string) =>
    update({ pairs: form.pairs.map((pair) => (pair.key === key ? { ...pair, [field]: value } : pair)) });

  const addPair = () => {
    update({ pairs: [...form.pairs, { key: nextKey, provider: form.pairs.at(-1)?.provider ?? "", from: "", to: "" }] });
    setNextKey((key) => key + 1);
  };

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const checked = readBudgetForm(form);
    setErrors(checked.errors);
    setFailure(null);
    if (checked.input === null) {
      return;
    }

    setBusy(true);
    try {
      onSaved(await api.saveBudget(projectId, checked.input));
    } catch (error) {
      setErrors(fieldErrors(error));
      setFailure(error);
    } finally {
      setBusy(false);
    }
  }

  const hasFieldError = Boolean(errors.monthlyUsd || errors.dailyUsd || errors.downgrades);
  const downgrade = form.policy === "downgrade";
  return (
    <>
      <form className={styles.form} onSubmit={submit} noValidate>
        <div className={styles.limits}>
          <TextField
            label="Monthly limit, US$"
            name="monthlyUsd"
            inputMode="decimal"
            autoComplete="off"
            placeholder="No limit"
            value={form.monthly}
            onChange={(event) => update({ monthly: event.target.value })}
            hint="Spend from the 1st of the month, UTC."
            error={errors.monthlyUsd}
            mono
          />
          <TextField
            label="Daily limit, US$"
            name="dailyUsd"
            inputMode="decimal"
            autoComplete="off"
            placeholder="No limit"
            value={form.daily}
            onChange={(event) => update({ daily: event.target.value })}
            hint="Spend since midnight UTC."
            error={errors.dailyUsd}
            mono
          />
        </div>

        <fieldset className={styles.policies}>
          <legend className={styles.legend}>Once a limit is reached</legend>
          {BUDGET_POLICIES.map((policy) => (
            <label key={policy} className={styles.policy}>
              <input
                type="radio"
                name="policy"
                value={policy}
                checked={form.policy === policy}
                onChange={() => update({ policy })}
                className={styles.radio}
              />
              <span className={styles.policyName}>{POLICY_TEXT[policy].label}</span>
              <span className={styles.policySummary}>{POLICY_TEXT[policy].summary}</span>
            </label>
          ))}
        </fieldset>

        <fieldset className={styles.pairs} aria-describedby={`${id}-pairs-hint`}>
          <legend className={styles.legend}>Cheaper models</legend>
          <p id={`${id}-pairs-hint`} className={styles.hint}>
            {downgrade
              ? "Once a limit is reached, calls to the first model of a pair go to the second. Model ids match with or without a date at the end."
              : "Used by the downgrade policy. They are kept with the others, but the SDK only receives them with downgrade."}
          </p>
          {form.pairs.length > 0 && (
            <ol className={styles.pairRows}>
              {form.pairs.map((pair, index) => {
                const problem = errors.pairs?.[pair.key];
                const problemId = `${id}-pair-${pair.key}-error`;
                const field = (name: "provider" | "from" | "to", label: string, list: string) => (
                  <label className={styles.pairField}>
                    <span className={styles.pairLabel}>{label}</span>
                    <input
                      className={styles.pairInput}
                      value={pair[name]}
                      onChange={(event) => setPair(pair.key, name, event.target.value)}
                      list={list}
                      autoComplete="off"
                      spellCheck={false}
                      aria-invalid={problem ? true : undefined}
                      aria-describedby={problem ? problemId : undefined}
                    />
                  </label>
                );
                return (
                  <li key={pair.key} className={styles.pairRow} aria-label={`Pair ${index + 1}`}>
                    {field("provider", "Provider", `${id}-providers`)}
                    {field("from", "Model", `${id}-models`)}
                    {field("to", "Cheaper model", `${id}-models`)}
                    <Button
                      variant="ghost"
                      size="sm"
                      className={styles.removePair}
                      onClick={() => update({ pairs: form.pairs.filter((p) => p.key !== pair.key) })}
                      aria-label={`Remove pair ${index + 1}`}
                    >
                      Remove
                    </Button>
                    {problem && (
                      <p id={problemId} className={styles.pairError}>
                        {problem}
                      </p>
                    )}
                  </li>
                );
              })}
            </ol>
          )}
          <datalist id={`${id}-providers`}>
            {providers.map((provider) => (
              <option key={provider} value={provider} />
            ))}
          </datalist>
          <datalist id={`${id}-models`}>
            {(prices.data?.models ?? []).map((model) => (
              <option key={`${model.provider}/${model.model}`} value={model.model} label={model.provider} />
            ))}
          </datalist>
          <div>
            <Button size="sm" onClick={addPair} disabled={form.pairs.length >= MAX_DOWNGRADES}>
              Add a pair
            </Button>
          </div>
          {errors.downgrades && (
            <p className={styles.error} role="alert">
              {errors.downgrades}
            </p>
          )}
        </fieldset>

        {failure !== null && !hasFieldError && <Notice tone="error">{errorMessage(failure)}</Notice>}
        <div className={styles.actions}>
          <Button type="submit" variant="primary" busy={busy} disabled={unchanged}>
            {budget === null ? "Set budget" : "Save budget"}
          </Button>
          {budget !== null && (
            <Button variant="ghost" onClick={() => setRemoving(true)}>
              Remove budget
            </Button>
          )}
        </div>
      </form>

      <Dialog
        open={removing}
        onClose={() => setRemoving(false)}
        title="Remove the budget?"
        description="The SDK stops applying the policy within 30 seconds. Spend and the forecast stay on this page, without limits."
      >
        <RemoveBudget
          projectId={projectId}
          onCancel={() => setRemoving(false)}
          onRemoved={() => {
            setRemoving(false);
            onRemoved();
          }}
        />
      </Dialog>
    </>
  );
}

function RemoveBudget({ projectId, onCancel, onRemoved }: { projectId: string; onCancel: () => void; onRemoved: () => void }) {
  const api = useApi();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);

  async function remove() {
    setBusy(true);
    setError(null);
    try {
      await api.removeBudget(projectId);
      onRemoved();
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
        <Button variant="danger" onClick={remove} busy={busy}>
          Remove budget
        </Button>
      </DialogActions>
    </>
  );
}
