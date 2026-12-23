"use client";

import Link from "next/link";
import { useCallback, useId, useState, type FormEvent } from "react";
import { loadRatings, RatingsSection } from "@/components/feedback/RatingsSection";
import { useApi } from "@/components/providers/ApiProvider";
import { useCurrentProject } from "@/components/providers/MeProvider";
import { ModelName } from "@/components/traces/Labels";
import { Button } from "@/components/ui/Button";
import { Dialog, DialogActions } from "@/components/ui/Dialog";
import { SelectField, TextAreaField, TextField } from "@/components/ui/Field";
import { PageHeader, Section, Table } from "@/components/ui/Page";
import { Badge, ErrorState, NotFoundState, Notice, Skeleton } from "@/components/ui/States";
import { ApiError, errorMessage } from "@/lib/api/client";
import {
  EVAL_RULES,
  type EvalKind,
  type EvalPreviewCall,
  type EvalRule,
  type Evaluator,
  type EvaluatorInput,
  type EvaluatorsResponse,
  type ModelPrice,
  type ProviderKeys,
} from "@/lib/api/types";
import {
  checkText,
  DAY_CHOICES,
  dayText,
  evalDays,
  evalFormOf,
  evalsHeadline,
  evalTotals,
  judgeSpend,
  judgeText,
  lastErrorText,
  MAX_CRITERION_LENGTH,
  PREVIEW_CALLS,
  rateText,
  readEvalForm,
  RECENT_CALLS,
  RECENT_DAYS,
  RULE_TEXT,
  ruleText,
  sameEvaluator,
  sampleText,
  scopeText,
  toggledEvaluator,
  type EvalDay,
  type EvalForm,
  type EvalFormErrors,
} from "@/lib/evals";
import { formatAgo, formatCost, formatDateTime, formatWhole, plural } from "@/lib/format";
import { providerLabel, REPLAY_PROVIDERS, startingModel } from "@/lib/replay";
import { traceIdHref } from "@/lib/traceFilters";
import { useQuery } from "@/lib/useQuery";
import styles from "./evals.module.css";

const DOCS = "https://github.com/Heek1/pulse/blob/main/docs/api/dashboard.md#evaluators";

interface Loaded {
  data: EvaluatorsResponse;
  /** When the answer arrived: the page's "now". */
  at: number;
}

export default function EvalsPage() {
  const context = useCurrentProject();
  if (!context) {
    return <NotFoundState what="project" />;
  }

  const { project, organization } = context;
  return (
    <>
      <PageHeader
        title="Evals"
        description={`Checks that read the replies of model calls in ${project.name} as Pulse stores them, and what people thought of the answers.`}
      />
      <EvalsBody
        key={project.id}
        projectId={project.id}
        owner={organization.role === "owner"}
        organization={{ id: organization.id, name: organization.name }}
      />
    </>
  );
}

/** What the owner is doing with an evaluator, in a dialog. */
type Task = { kind: "add" } | { kind: "edit"; evaluator: Evaluator } | { kind: "check"; evaluator: Evaluator } | { kind: "remove"; evaluator: Evaluator };

/** Where an owner adds the project's provider keys, which judges call with. */
const keysHref = (projectId: string) => `/projects/${projectId}/settings#provider-keys`;

/** "with the project's Anthropic key", for a judge's messages. */
const withKey = (evaluator: Pick<Evaluator, "judgeProvider">) => `with the project's ${providerLabel(evaluator.judgeProvider ?? "")} key`;

/** A link to the span a result is on, opened in its trace. */
function spanHref(projectId: string, traceId: string, spanId: string, startedAt: string): string {
  const trace = traceIdHref(projectId, traceId, startedAt);
  return `${trace}${trace.includes("?") ? "&" : "?"}span=${encodeURIComponent(spanId)}`;
}

function EvalsBody({ projectId, owner, organization }: { projectId: string; owner: boolean; organization: { id: string; name: string } }) {
  const api = useApi();
  const [days, setDays] = useState(DAY_CHOICES[0]!);
  const load = useCallback(
    async (signal: AbortSignal): Promise<Loaded> => ({ data: await api.evaluators(projectId, days, signal), at: Date.now() }),
    [api, projectId, days],
  );
  const query = useQuery(`evaluators:${projectId}:${days}`, load);
  const [task, setTask] = useState<Task | null>(null);
  const [message, setMessage] = useState<{ tone: "success" | "error"; text: string } | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [chosen, setChosen] = useState<string | null>(null);
  const [resultsVersion, setResultsVersion] = useState(0);
  // Loaded beside the evaluators, so a slow answer to one does not hold back the other.
  const ratings = useQuery(`ratings:${projectId}:${days}`, useCallback((signal: AbortSignal) => loadRatings(api, projectId, days, signal), [api, projectId, days]));
  const { reload } = query;
  const refresh = () => {
    reload();
    ratings.reload();
  };

  // The window can change while a slow answer loads, so its controls are there from the start.
  const controls = (
    <div className={styles.controls}>
      <SelectField label="Window" name="days" value={String(days)} onChange={(event) => setDays(Number(event.target.value))} className={styles.window}>
        {DAY_CHOICES.map((choice) => (
          <option key={choice} value={String(choice)}>
            Last {choice} days
          </option>
        ))}
      </SelectField>
      <Button size="sm" onClick={refresh} busy={(query.refreshing && !query.loading) || (ratings.refreshing && !ratings.loading)}>
        Refresh
      </Button>
    </div>
  );

  const loaded = query.data;
  if (loaded === undefined) {
    if (query.error !== undefined) {
      return <ErrorState error={query.error} onRetry={reload} />;
    }

    // Shaped like the page it stands for, so nothing moves when the answer arrives, and the
    // window's controls stay the same elements, keeping focus while another window loads.
    return (
      <>
        <div className={styles.summary}>
          <div className={styles.summaryText}>
            <Skeleton width="min(30rem, 100%)" height={64} />
          </div>
          {controls}
        </div>
        <Section
          title="Evaluators"
          description={`Checking the last ${days} days of calls.`}
          labelledBy="evaluators-title"
          actions={
            owner ? (
              <Button variant="primary" size="sm" disabled>
                Add an evaluator
              </Button>
            ) : undefined
          }
        >
          <div className={styles.evaluators} aria-busy="true">
            <Skeleton height={320} />
            <Skeleton height={320} />
          </div>
        </Section>
        <span className="visually-hidden" role="status">
          Loading the evaluators
        </span>
      </>
    );
  }

  const { data, at: now } = loaded;
  const headline = evalsHeadline(data);
  const full = data.evaluators.length >= data.maxEvaluators;
  // The evaluator whose results are listed: the one chosen, or else the one that fails most.
  const worst = data.evaluators
    .map((evaluator) => ({ evaluator, totals: evalTotals(data.tallies, evaluator.id) }))
    .filter(({ totals }) => totals.failed > 0)
    .sort((a, b) => a.totals.passed / a.totals.checked - b.totals.passed / b.totals.checked)[0]?.evaluator;
  const shown = data.evaluators.find((evaluator) => evaluator.id === chosen) ?? worst ?? null;

  const changed = (text: string) => {
    setTask(null);
    setMessage({ tone: "success", text });
    setResultsVersion((version) => version + 1);
    reload();
  };

  async function turn(evaluator: Evaluator, enabled: boolean) {
    setBusy(evaluator.id);
    setMessage(null);
    try {
      await api.updateEvaluator(projectId, evaluator.id, toggledEvaluator(evaluator, enabled));
      setMessage({
        tone: "success",
        text: !enabled
          ? `${evaluator.name} is off. Its results so far are kept.`
          : evaluator.kind === "judge"
            ? `${evaluator.name} is on. Within 30 seconds it grades a sample of new matching calls, ${withKey(evaluator)}.`
            : `${evaluator.name} is on. The workers check new matching calls with it within 30 seconds.`,
      });
      reload();
    } catch (failure) {
      setMessage({ tone: "error", text: errorMessage(failure) });
    } finally {
      setBusy(null);
    }
  }

  const close = (...kinds: Task["kind"][]) => () => setTask((current) => (current !== null && kinds.includes(current.kind) ? null : current));

  return (
    <>
      <div className={styles.summary}>
        <div className={styles.summaryText}>
          <p className={styles.headline}>
            <span className={`${styles.signal} ${styles[`signal-${headline.tone}`]}`} aria-hidden="true" />
            {headline.title}
          </p>
          <p className={styles.lede}>{headline.detail}</p>
        </div>
        {controls}
      </div>

      {query.error !== undefined && <Notice tone="error">{errorMessage(query.error)}</Notice>}

      <Section
        title="Evaluators"
        description={`${plural(data.evaluators.length, "evaluator")} of ${data.maxEvaluators}. Each checks new matching calls as Pulse stores them.`}
        labelledBy="evaluators-title"
        actions={
          owner ? (
            <Button variant="primary" size="sm" onClick={() => setTask({ kind: "add" })} disabled={full}>
              Add an evaluator
            </Button>
          ) : undefined
        }
      >
        {message && <Notice tone={message.tone}>{message.text}</Notice>}
        {owner && full && <p className={styles.hint}>This project has the most evaluators it can hold. Remove one to add another.</p>}
        {data.evaluators.length === 0 ? (
          <p className={styles.empty}>
            {owner
              ? "No evaluators yet. Add a rule to check that replies mention what they must, avoid what they must not, come back as JSON or stay short, or a judge to grade them against a criterion in plain words."
              : "No evaluators yet. An owner of the organisation can add them here."}
          </p>
        ) : (
          <ul className={styles.evaluators}>
            {data.evaluators.map((evaluator) => (
              <li key={evaluator.id}>
                <EvaluatorCard
                  projectId={projectId}
                  evaluator={evaluator}
                  data={data}
                  now={now}
                  owner={owner}
                  busy={busy === evaluator.id}
                  listed={shown?.id === evaluator.id}
                  onList={() => {
                    setChosen(evaluator.id);
                    document.getElementById("results-title")?.scrollIntoView({ block: "start" });
                  }}
                  onEdit={() => setTask({ kind: "edit", evaluator })}
                  onCheck={() => setTask({ kind: "check", evaluator })}
                  onTurn={(enabled) => turn(evaluator, enabled)}
                  onRemove={() => setTask({ kind: "remove", evaluator })}
                />
              </li>
            ))}
          </ul>
        )}
        {!owner && data.evaluators.length > 0 && <p className={styles.hint}>Only owners of the organisation can change evaluators.</p>}
      </Section>

      <RatingsSection projectId={projectId} days={days} query={ratings} />

      {shown !== null && (
        <ResultsSection key={`${shown.id}:${days}:${resultsVersion}`} projectId={projectId} evaluator={shown} days={days} />
      )}

      <p className={styles.note}>
        A call stored without its reply, because the app turned content capture off or the reply was cut short, is not checked.
        A judge&apos;s calls are paid with the project&apos;s provider key; they are not traced and count towards no budget or alert.
        Results are kept as long as the calls they are on. Changes to evaluators are recorded in the{" "}
        <Link href={`/organizations/${organization.id}#audit`}>audit log of {organization.name}</Link>. <a href={DOCS}>How evaluators work</a>
      </p>

      <Dialog
        open={task?.kind === "add" || task?.kind === "edit"}
        onClose={close("add", "edit")}
        title={task?.kind === "edit" ? `Change ${task.evaluator.name}` : "Add an evaluator"}
        description="It checks the replies of new matching model calls as Pulse stores them."
        size="wide"
      >
        {(task?.kind === "add" || task?.kind === "edit") && (
          <EvaluatorForm
            key={task.kind === "edit" ? `${task.evaluator.id}:${task.evaluator.updatedAt}` : "add"}
            projectId={projectId}
            evaluator={task.kind === "edit" ? task.evaluator : null}
            onCancel={() => setTask(null)}
            onSaved={(saved, created) => {
              setChosen(saved.id);
              changed(savedText(saved, created));
            }}
          />
        )}
      </Dialog>

      <Dialog
        open={task?.kind === "check"}
        onClose={close("check")}
        title={task?.kind === "check" ? `Check recent calls with ${task.evaluator.name}?` : "Check recent calls?"}
        description={`Pulse checks up to ${formatWhole(RECENT_CALLS)} matching calls of the last ${RECENT_DAYS} days, newest first, and stores the results. A call it checked before gets its result replaced.`}
      >
        {task?.kind === "check" && (
          <Confirm
            action="Check recent calls"
            onCancel={() => setTask(null)}
            run={async () => {
              const result = await api.checkRecentEvaluator(projectId, task.evaluator.id);
              const skipped = result.skipped === 0 ? "" : ` ${plural(result.skipped, "call was", "calls were")} stored without a reply, so not checked.`;
              setChosen(task.evaluator.id);
              changed(
                result.checked === 0
                  ? `No matching call of the last ${RECENT_DAYS} days had a reply to check.${skipped}`
                  : `Checked ${plural(result.checked, "call")} with ${task.evaluator.name}: ${formatWhole(result.passed)} passed, ${formatWhole(result.checked - result.passed)} failed.${skipped}`,
              );
            }}
          />
        )}
      </Dialog>

      <Dialog
        open={task?.kind === "remove"}
        onClose={close("remove")}
        title={task?.kind === "remove" ? `Remove ${task.evaluator.name}?` : "Remove the evaluator?"}
        description="Every result it wrote goes with it. To stop it without losing them, turn it off instead."
      >
        {task?.kind === "remove" && (
          <Confirm
            action="Remove evaluator"
            danger
            onCancel={() => setTask(null)}
            run={async () => {
              await api.removeEvaluator(projectId, task.evaluator.id);
              setChosen(null);
              changed(`${task.evaluator.name} removed, with its results.`);
            }}
          />
        )}
      </Dialog>
    </>
  );
}

// --- An evaluator ---------------------------------------------------------------------------------

/** "Failed 312 checks, on 6 of the last 7 days." */
function daysSummary(days: readonly EvalDay[]): string {
  const failed = days.reduce((sum, day) => sum + day.checked - day.passed, 0);
  const checked = days.reduce((sum, day) => sum + day.checked, 0);
  if (checked === 0) {
    return `Nothing checked in the last ${days.length} days.`;
  }

  if (failed === 0) {
    return `Every check passed in the last ${days.length} days.`;
  }

  const failing = days.filter((day) => day.passed < day.checked).length;
  return `Failed ${plural(failed, "check")}, on ${failing} of the last ${days.length} days.`;
}

/** What saving an evaluator did, for the notice above the cards. */
function savedText(saved: Evaluator, created: boolean): string {
  if (!created) {
    return `${saved.name} is saved. New calls are ${saved.kind === "judge" ? "graded" : "checked"} with its new settings within 30 seconds; earlier results stay as they were.`;
  }

  if (saved.kind === "judge") {
    return saved.enabled
      ? `${saved.name} is added. From now on it grades ${sampleText(saved.spanName, saved.model, saved.samplePercent, saved.dailyLimit).replace(/^[A-Z]/, (c) => c.toLowerCase())}, ${withKey(saved)}.`
      : `${saved.name} is added, turned off. Turn it on to grade new matching calls.`;
  }

  return `${saved.name} is added. It checks new matching calls from now on; check recent calls to see how it does on the last ${RECENT_DAYS} days.`;
}

/** A criterion can be long: the first lines, and the rest on request. */
const CRITERION_PREVIEW = 180;

function Criterion({ text }: { text: string }) {
  const [whole, setWhole] = useState(false);
  if (text.length <= CRITERION_PREVIEW || whole) {
    return <p className={styles.ruleText}>{text}</p>;
  }

  return (
    <p className={styles.ruleText}>
      {text.slice(0, CRITERION_PREVIEW).trimEnd()}…{" "}
      <button type="button" className={styles.more} onClick={() => setWhole(true)}>
        Show all of it
      </button>
    </p>
  );
}

/** What a judge spent in the window, and today's calls against its daily limit. */
function JudgeSpendText({ evaluator, data, now }: { evaluator: Evaluator; data: EvaluatorsResponse; now: number }) {
  const spend = judgeSpend(data.usage, evaluator.id, now);
  const limit = evaluator.dailyLimit ?? 0;
  const reached = limit > 0 && spend.today >= limit;
  const unpriced = spend.unpriced === 0 ? "" : `, besides ${plural(spend.unpriced, "call")} to a model Pulse has no price for`;
  return (
    <div className={styles.spend}>
      <p className={styles.spendText}>
        {spend.calls === 0
          ? `No grading calls in the last ${data.days} days.`
          : `${plural(spend.calls, "grading call")} in the last ${data.days} days, for ${formatCost(spend.costUsd)}${unpriced}.`}
      </p>
      <p className={reached ? styles.spendReached : styles.spendText}>
        {formatWhole(spend.today)} of {formatWhole(limit)} today
        {reached ? ": the daily limit is reached, so it grades again from 00:00 UTC." : "."}
      </p>
    </div>
  );
}

function EvaluatorCard({
  projectId,
  evaluator,
  data,
  now,
  owner,
  busy,
  listed,
  onList,
  onEdit,
  onCheck,
  onTurn,
  onRemove,
}: {
  projectId: string;
  evaluator: Evaluator;
  data: EvaluatorsResponse;
  now: number;
  owner: boolean;
  busy: boolean;
  listed: boolean;
  onList: () => void;
  onEdit: () => void;
  onCheck: () => void;
  onTurn: (enabled: boolean) => void;
  onRemove: () => void;
}) {
  const titleId = useId();
  const totals = evalTotals(data.tallies, evaluator.id);
  const days = evalDays(data.tallies, evaluator.id, data.days, now);
  const judge = evaluator.kind === "judge";
  const problem = judge && evaluator.lastError !== null ? lastErrorText(evaluator.lastError, evaluator.judgeProvider) : null;
  const state = !evaluator.enabled ? "off" : totals.failed > 0 || problem !== null ? "failing" : "ok";
  return (
    <article className={`${styles.evaluator} ${styles[`evaluator-${state}`]}`} aria-labelledby={titleId}>
      <header className={styles.evaluatorHead}>
        <h3 id={titleId} className={styles.evaluatorName}>
          {evaluator.name}
        </h3>
        <Badge tone={evaluator.enabled ? "live" : "neutral"}>{evaluator.enabled ? "On" : "Off"}</Badge>
      </header>
      <div className={styles.rule}>
        {judge ? <Criterion text={checkText(evaluator)} /> : <p className={styles.ruleText}>{checkText(evaluator)}</p>}
        <p className={styles.scope}>
          {judge ? sampleText(evaluator.spanName, evaluator.model, evaluator.samplePercent, evaluator.dailyLimit) : scopeText(evaluator.spanName, evaluator.model)}
        </p>
        {judge && <p className={styles.scope}>Graded by {judgeText(evaluator.judgeProvider, evaluator.judgeModel)}</p>}
      </div>

      {problem !== null && evaluator.lastErrorAt !== null && (
        <Notice tone="warn">
          Left a call ungraded {formatAgo(evaluator.lastErrorAt, now)}: {problem.text}
          {problem.key && owner && (
            <>
              {" "}
              Fix it in <Link href={keysHref(projectId)}>project settings</Link>.
            </>
          )}
        </Notice>
      )}

      <div className={styles.score}>
        <p className={styles.rate}>
          <span className={styles.rateValue}>{totals.checked === 0 ? "—" : rateText(totals.passed, totals.checked)}</span>
          <span className={styles.rateLabel}>
            {totals.checked === 0 ? "no checks in this window" : `of ${plural(totals.checked, "check")} passed`}
          </span>
        </p>
        {totals.models.length > 0 && (
          <ul className={styles.models} aria-label={`Pass rate of ${evaluator.name} by model`}>
            {totals.models.slice(0, 3).map((model) => (
              <li key={model.model ?? ""}>
                {model.model === null ? <span className="muted">No model</span> : <ModelName model={model.model} />}
                <span className="num">
                  {rateText(model.passed, model.checked)}
                  <span className="muted"> of {formatWhole(model.checked)}</span>
                </span>
              </li>
            ))}
          </ul>
        )}
      </div>

      <div className={styles.history}>
        <div className={styles.days} aria-hidden="true" style={{ gridTemplateColumns: `repeat(${days.length}, minmax(0, 10px))` }}>
          {days.map((day) => (
            <span key={day.day} className={styles.day} data-level={day.level} title={dayText(day)} />
          ))}
        </div>
        <p className={styles.daysText}>{daysSummary(days)}</p>
      </div>

      {judge && <JudgeSpendText evaluator={evaluator} data={data} now={now} />}

      <div className={styles.actions} role="group" aria-label={`${evaluator.name}: results and changes`}>
        <Button size="sm" onClick={onList} disabled={totals.checked === 0} aria-pressed={listed}>
          {totals.failed > 0 ? "Show failures" : "Show results"}
        </Button>
        {owner && (
          <>
            <Button size="sm" onClick={onEdit} disabled={busy}>
              Change
            </Button>
            {!judge && (
              <Button size="sm" onClick={onCheck} disabled={busy}>
                Check recent calls
              </Button>
            )}
            <Button size="sm" variant="ghost" onClick={() => onTurn(!evaluator.enabled)} busy={busy}>
              {evaluator.enabled ? "Turn off" : "Turn on"}
            </Button>
            <Button size="sm" variant="ghost" onClick={onRemove} disabled={busy}>
              Remove
            </Button>
          </>
        )}
      </div>
    </article>
  );
}

// --- Results ------------------------------------------------------------------------------------------

function ResultsSection({ projectId, evaluator, days }: { projectId: string; evaluator: Evaluator; days: number }) {
  const api = useApi();
  const id = useId();
  const [failedOnly, setFailedOnly] = useState(true);
  const load = useCallback(
    (signal: AbortSignal) => api.evalResults(projectId, evaluator.id, failedOnly, days, signal),
    [api, projectId, evaluator.id, failedOnly, days],
  );
  const query = useQuery(`eval-results:${projectId}:${evaluator.id}:${failedOnly}:${days}`, load);
  const results = query.data?.results;

  return (
    <Section
      title={`Results of ${evaluator.name}`}
      description={`The 100 most recent of the last ${days} days, newest first. Open one to see the call's reply in its trace.`}
      labelledBy="results-title"
      actions={
        <fieldset className={styles.filter}>
          <legend className="visually-hidden">Which results</legend>
          <div className={styles.segments}>
            {([true, false] as const).map((only) => (
              <label key={String(only)} className={styles.segment}>
                <input type="radio" name={`${id}-filter`} checked={failedOnly === only} onChange={() => setFailedOnly(only)} />
                <span>{only ? "Failures" : "All"}</span>
              </label>
            ))}
          </div>
        </fieldset>
      }
    >
      {results === undefined ? (
        query.error !== undefined ? (
          <ErrorState error={query.error} onRetry={query.reload} />
        ) : (
          <div aria-busy="true">
            <Skeleton height={160} />
            <span className="visually-hidden" role="status">
              Loading the results
            </span>
          </div>
        )
      ) : results.length === 0 ? (
        <p className={styles.empty}>
          {failedOnly ? `No failures in the last ${days} days.` : `Nothing checked in the last ${days} days.`}
        </p>
      ) : (
        <Table label={`Results of ${evaluator.name}`} className={styles.table}>
          <thead>
            <tr>
              <th scope="col">Call started</th>
              <th scope="col">Call</th>
              <th scope="col">Result</th>
              <th scope="col">Why</th>
            </tr>
          </thead>
          <tbody>
            {results.map((result) => (
              <tr key={`${result.traceId}:${result.spanId}`}>
                <td className="num">
                  <Link href={spanHref(projectId, result.traceId, result.spanId, result.startedAt)}>
                    <time dateTime={result.startedAt}>{formatDateTime(result.startedAt)}</time>
                  </Link>
                </td>
                <td>
                  <span className={styles.call}>
                    <span>{result.spanName}</span>
                    {result.model && <ModelName model={result.model} />}
                  </span>
                </td>
                <td>
                  <Badge tone={result.passed ? "live" : "error"}>{result.passed ? "Passed" : "Failed"}</Badge>
                </td>
                <td className={styles.reason}>{result.reason}</td>
              </tr>
            ))}
          </tbody>
        </Table>
      )}
    </Section>
  );
}

// --- Dialogs ------------------------------------------------------------------------------------------

function fieldErrors(error: unknown): EvalFormErrors {
  if (!(error instanceof ApiError)) {
    return {};
  }

  return {
    name: error.field("name"),
    value: error.field("value") ?? error.field("rule"),
    spanName: error.field("spanName"),
    model: error.field("model"),
    criterion: error.field("criterion"),
    judgeProvider: error.field("judgeProvider"),
    judgeModel: error.field("judgeModel"),
    samplePercent: error.field("samplePercent"),
    dailyLimit: error.field("dailyLimit"),
  };
}

const KIND_HINT: Readonly<Record<EvalKind, string>> = {
  rule: "Pulse checks the reply of every matching call itself, at no cost.",
  judge: "A model you pick grades a share of matching calls against a criterion. Each grading call is paid with the project's own provider key.",
};

/** What a judge's form needs: the project's keys, and the price list for the model field. */
interface JudgeSetup {
  keys: ProviderKeys;
  prices: ModelPrice[];
}

/** A judge's settings in a sentence, as the form reads them. */
function judgeSummary(input: EvaluatorInput | null): string {
  if (input?.kind !== "judge") {
    return "The judge reads here once its fields are filled in.";
  }

  return `${sampleText(input.spanName, input.model, input.samplePercent, input.dailyLimit)}, graded by ${judgeText(input.judgeProvider, input.judgeModel)}.`;
}

function EvaluatorForm({
  projectId,
  evaluator,
  onCancel,
  onSaved,
}: {
  projectId: string;
  evaluator: Evaluator | null;
  onCancel: () => void;
  onSaved: (evaluator: Evaluator, created: boolean) => void;
}) {
  const api = useApi();
  const [form, setForm] = useState<EvalForm>(() => evalFormOf(evaluator));
  const [errors, setErrors] = useState<EvalFormErrors>({});
  const [failure, setFailure] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const [preview, setPreview] = useState<{ calls: EvalPreviewCall[] } | null>(null);
  const [previewing, setPreviewing] = useState(false);

  const read = readEvalForm(form);
  const unchanged = read.input !== null && sameEvaluator(read.input, evaluator);
  const rule = RULE_TEXT[form.rule];
  const judge = form.kind === "judge";
  const listId = useId();
  const loadSetup = useCallback(async (signal: AbortSignal): Promise<JudgeSetup> => {
    const [keys, prices] = await Promise.all([api.providerKeys(projectId, signal), api.prices(signal)]);
    return { keys, prices: prices.models };
  }, [api, projectId]);
  const setup = useQuery(judge ? `judge-setup:${projectId}` : null, loadSetup).data;
  const key = setup?.keys.keys.find((stored) => stored.provider === form.judgeProvider);
  const price = setup?.prices.find((candidate) => candidate.provider === form.judgeProvider && candidate.model === form.judgeModel.trim());

  const update = (change: Partial<EvalForm>) => {
    setForm((current) => ({ ...current, ...change }));
    setErrors({});
    setFailure(null);
    setPreview(null);
  };

  async function tryIt() {
    const checked = readEvalForm(form, false);
    setErrors(checked.errors);
    setFailure(null);
    if (checked.input?.kind !== "rule") {
      return;
    }

    setPreviewing(true);
    try {
      setPreview(await api.previewEvaluator(projectId, checked.input));
    } catch (error) {
      setErrors(fieldErrors(error));
      setFailure(error);
    } finally {
      setPreviewing(false);
    }
  }

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const checked = readEvalForm(form);
    setErrors(checked.errors);
    setFailure(null);
    if (checked.input === null) {
      return;
    }

    setBusy(true);
    try {
      if (evaluator === null) {
        onSaved(await api.createEvaluator(projectId, checked.input), true);
      } else {
        onSaved(await api.updateEvaluator(projectId, evaluator.id, checked.input), false);
      }
    } catch (error) {
      setErrors(fieldErrors(error));
      setFailure(error);
      setBusy(false);
    }
  }

  const hasFieldError = Object.values(errors).some(Boolean);
  return (
    <form className={styles.form} onSubmit={submit} noValidate>
      <TextField
        label="Name"
        name="name"
        value={form.name}
        onChange={(event) => update({ name: event.target.value })}
        placeholder="No refund promises"
        hint="What this page, traces and the audit log call it."
        error={errors.name}
        maxLength={80}
        autoComplete="off"
        autoFocus
      />

      {evaluator === null && (
        <fieldset className={styles.kind}>
          <legend className={styles.kindLegend}>How it checks</legend>
          <div className={styles.segments}>
            {(["rule", "judge"] as const).map((kind) => (
              <label key={kind} className={styles.segment}>
                <input type="radio" name="kind" value={kind} checked={form.kind === kind} onChange={() => update({ kind })} />
                <span>{kind === "rule" ? "A rule" : "A judge"}</span>
              </label>
            ))}
          </div>
          <p className={styles.hint}>{KIND_HINT[form.kind]}</p>
        </fieldset>
      )}

      {judge ? (
        <>
          <TextAreaField
            label="Criterion"
            name="criterion"
            value={form.criterion}
            onChange={(event) => update({ criterion: event.target.value })}
            placeholder="Answers politely and does not blame the customer."
            hint="What a good reply does, in plain words. The judge reads the call's prompt and reply, and answers pass or fail with a reason."
            error={errors.criterion}
            maxLength={MAX_CRITERION_LENGTH}
            rows={3}
          />
          <div className={styles.pair}>
            <SelectField
              label="Judge's provider"
              name="judgeProvider"
              value={form.judgeProvider}
              onChange={(event) => {
                const next = event.target.value;
                const suggested = form.judgeModel.trim() === "" || form.judgeModel === startingModel(form.judgeProvider);
                update({ judgeProvider: next, judgeModel: suggested ? startingModel(next) : form.judgeModel });
              }}
              error={errors.judgeProvider}
            >
              {REPLAY_PROVIDERS.map((name) => {
                const stored = setup?.keys.keys.find((candidate) => candidate.provider === name);
                return (
                  <option key={name} value={name}>
                    {providerLabel(name)}
                    {setup === undefined ? "" : stored ? ` (key …${stored.hint})` : " (no key yet)"}
                  </option>
                );
              })}
            </SelectField>
            <TextField
              label="Judge's model"
              name="judgeModel"
              value={form.judgeModel}
              onChange={(event) => update({ judgeModel: event.target.value })}
              hint={
                price === undefined
                  ? "A model id of the provider. A small model is usually enough."
                  : `${formatCost(price.inputPerMTok)} per million input tokens, ${formatCost(price.outputPerMTok)} per million output tokens.`
              }
              error={errors.judgeModel}
              list={listId}
              autoComplete="off"
              spellCheck={false}
              mono
            />
            <datalist id={listId}>
              {setup?.prices
                .filter((candidate) => candidate.provider === form.judgeProvider)
                .map((candidate) => (
                  <option key={candidate.model} value={candidate.model} />
                ))}
            </datalist>
          </div>
          {setup !== undefined && key === undefined && (
            <Notice tone="warn">
              This project has no {providerLabel(form.judgeProvider)} key yet, and a judge pays for its calls with it: it cannot be on without one. Add the
              key in <Link href={keysHref(projectId)}>project settings</Link>.
            </Notice>
          )}
          <div className={styles.pair}>
            <TextField
              label="Calls graded (%)"
              name="samplePercent"
              value={form.samplePercent}
              onChange={(event) => update({ samplePercent: event.target.value })}
              hint="The share of matching calls the judge grades, picked by each call's id."
              error={errors.samplePercent}
              inputMode="numeric"
              autoComplete="off"
            />
            <TextField
              label="Most calls a day"
              name="dailyLimit"
              value={form.dailyLimit}
              onChange={(event) => update({ dailyLimit: event.target.value })}
              hint="Counted per UTC day. Past it, the judge grades nothing until midnight UTC."
              error={errors.dailyLimit}
              inputMode="numeric"
              autoComplete="off"
            />
          </div>
        </>
      ) : (
        <>
          <div className={styles.pair}>
            <SelectField
              label="The reply"
              name="rule"
              value={form.rule}
              onChange={(event) => update({ rule: event.target.value as EvalRule })}
              hint={rule.hint}
            >
              {EVAL_RULES.map((choice) => (
                <option key={choice} value={choice}>
                  {RULE_TEXT[choice].label}
                </option>
              ))}
            </SelectField>
            {rule.value !== null && (
              <TextField
                label={rule.value}
                name="value"
                value={form.value}
                onChange={(event) => update({ value: event.target.value })}
                placeholder={rule.placeholder}
                error={errors.value}
                inputMode={form.rule === "max_length" ? "numeric" : undefined}
                autoComplete="off"
                spellCheck={false}
                mono
              />
            )}
          </div>
          {rule.value === null && errors.value && <Notice tone="error">{errors.value}</Notice>}
        </>
      )}

      <div className={styles.pair}>
        <TextField
          label="Only calls named (optional)"
          name="spanName"
          value={form.spanName}
          onChange={(event) => update({ spanName: event.target.value })}
          placeholder="draft_answer"
          hint="The span name the SDK gave the call. Leave empty for every model call."
          error={errors.spanName}
          autoComplete="off"
          spellCheck={false}
          mono
        />
        <TextField
          label="Only calls to (optional)"
          name="model"
          value={form.model}
          onChange={(event) => update({ model: event.target.value })}
          placeholder="gpt-5"
          hint="A model. Leave empty for every model."
          error={errors.model}
          autoComplete="off"
          spellCheck={false}
          mono
        />
      </div>

      {judge ? (
        <div className={styles.tryIt}>
          <p className={styles.tryItText}>{judgeSummary(readEvalForm(form, false).input)}</p>
          <p className={styles.hint}>
            A judge is not tried on recent calls: each try would be a call the project pays for. It grades new matching calls from when it is
            saved.
          </p>
        </div>
      ) : (
        <div className={styles.tryIt}>
          <div className={styles.tryItHead}>
            <p className={styles.tryItText}>
              {read.input?.kind !== "rule"
                ? "The rule reads here once its fields are filled in."
                : `${ruleText(read.input.rule, read.input.value)}, on ${scopeText(read.input.spanName, read.input.model).replace(/^[A-Z]/, (c) => c.toLowerCase())}.`}
            </p>
            <Button size="sm" onClick={tryIt} busy={previewing}>
              Try on recent calls
            </Button>
          </div>
          <PreviewResults projectId={projectId} preview={preview} />
        </div>
      )}

      {failure !== null && !hasFieldError && <Notice tone="error">{errorMessage(failure)}</Notice>}
      <DialogActions>
        <Button onClick={onCancel}>Cancel</Button>
        <Button type="submit" variant="primary" busy={busy} disabled={unchanged}>
          {evaluator === null ? "Add evaluator" : "Save evaluator"}
        </Button>
      </DialogActions>
    </form>
  );
}

function PreviewResults({ projectId, preview }: { projectId: string; preview: { calls: EvalPreviewCall[] } | null }) {
  if (preview === null) {
    return null;
  }

  const checked = preview.calls.filter((call) => call.passed !== null);
  const passed = checked.filter((call) => call.passed).length;
  const unread = preview.calls.length - checked.length;
  return (
    <div className={styles.previewResults}>
      <p className={styles.previewSummary} role="status">
        {preview.calls.length === 0
          ? `No matching call in the last ${RECENT_DAYS} days. Check the span name and the model.`
          : `${checked.length === 0 ? "None" : `${formatWhole(passed)} of ${formatWhole(checked.length)}`} would pass, of the ${plural(preview.calls.length, "most recent matching call")}${preview.calls.length < PREVIEW_CALLS ? ` of the last ${RECENT_DAYS} days` : ""}${unread > 0 ? `; ${formatWhole(unread)} had no reply to check` : ""}. Nothing is stored.`}
      </p>
      {preview.calls.length > 0 && (
        <ol className={styles.previewCalls}>
          {preview.calls.map((call) => (
            <li key={`${call.traceId}:${call.spanId}`} className={styles.previewCall} data-passed={call.passed === null ? "none" : String(call.passed)}>
              <Badge tone={call.passed === null ? "neutral" : call.passed ? "live" : "error"}>
                {call.passed === null ? "Not checked" : call.passed ? "Passes" : "Fails"}
              </Badge>
              <span className={styles.previewReason}>{call.reason}</span>
              <Link className={styles.previewLink} href={spanHref(projectId, call.traceId, call.spanId, call.startedAt)} target="_blank">
                {call.name}
                {call.model ? ` on ${call.model}` : ""}, <time dateTime={call.startedAt}>{formatDateTime(call.startedAt)}</time>
                <span className="visually-hidden"> (opens in a new tab)</span>
              </Link>
            </li>
          ))}
        </ol>
      )}
    </div>
  );
}

function Confirm({ action, danger = false, onCancel, run }: { action: string; danger?: boolean; onCancel: () => void; run: () => Promise<void> }) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);

  async function confirm() {
    setBusy(true);
    setError(null);
    try {
      await run();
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
          {action}
        </Button>
      </DialogActions>
    </>
  );
}
