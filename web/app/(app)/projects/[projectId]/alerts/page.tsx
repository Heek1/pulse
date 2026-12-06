"use client";

import Link from "next/link";
import { useCallback, useEffect, useId, useState, type FormEvent } from "react";
import { useApi } from "@/components/providers/ApiProvider";
import { useCurrentProject } from "@/components/providers/MeProvider";
import { Button } from "@/components/ui/Button";
import { CopyButton } from "@/components/ui/Copy";
import { Dialog, DialogActions } from "@/components/ui/Dialog";
import { SelectField, TextField } from "@/components/ui/Field";
import { PageHeader, Section, Table } from "@/components/ui/Page";
import { Badge, ErrorState, NotFoundState, Notice, Skeleton } from "@/components/ui/States";
import { ApiError, errorMessage } from "@/lib/api/client";
import { ALERT_METRICS, type AlertDelivery, type AlertEvent, type AlertRule, type AlertSecret, type AlertsResponse } from "@/lib/api/types";
import {
  alertDays,
  alertFormOf,
  alertsHeadline,
  COMPARISON_TEXT,
  conditionText,
  daysSummary,
  deliveryOutcome,
  formatAlertValue,
  HISTORY_DAYS,
  KIND_LABEL,
  METRIC_TEXT,
  MIN_CALLS_FOR_RATES,
  readAlertForm,
  sameAlert,
  spanText,
  toggled,
  VERIFY_DOCS,
  WINDOW_CHOICES,
  windowChoice,
  type AlertForm,
  type AlertFormErrors,
} from "@/lib/alerts";
import { formatAgo, formatDate, formatDateTime, plural } from "@/lib/format";
import { useQuery } from "@/lib/useQuery";
import styles from "./alerts.module.css";

/** How often the page reads the rules again while it is in view: the workers evaluate them every 30 seconds. */
const POLL_MS = 30_000;
/** Rows of a table shown before "Show all". */
const FIRST_ROWS = 10;

interface Loaded {
  data: AlertsResponse;
  /** When the answer arrived: the page's "now". */
  at: number;
}

export default function AlertsPage() {
  const context = useCurrentProject();
  if (!context) {
    return <NotFoundState what="project" />;
  }

  const { project, organization } = context;
  return (
    <>
      <PageHeader
        title="Alerts"
        description={`Rules that watch ${project.name}'s model calls and call your webhook when a number crosses the line you set, and again when it is back.`}
      />
      <AlertsBody
        key={project.id}
        projectId={project.id}
        owner={organization.role === "owner"}
        organization={{ id: organization.id, name: organization.name }}
      />
    </>
  );
}

/** What the owner is doing with a rule, in a dialog. */
type Task =
  | { kind: "add" }
  | { kind: "edit"; rule: AlertRule }
  | { kind: "rotate"; rule: AlertRule }
  | { kind: "remove"; rule: AlertRule }
  | { kind: "secret"; secret: AlertSecret; created: boolean };

function AlertsBody({ projectId, owner, organization }: { projectId: string; owner: boolean; organization: { id: string; name: string } }) {
  const api = useApi();
  const load = useCallback(
    async (signal: AbortSignal): Promise<Loaded> => ({ data: await api.alerts(projectId, signal), at: Date.now() }),
    [api, projectId],
  );
  const query = useQuery(`alerts:${projectId}`, load);
  const [task, setTask] = useState<Task | null>(null);
  const [message, setMessage] = useState<{ tone: "success" | "error"; text: string } | null>(null);
  const [busyRule, setBusyRule] = useState<string | null>(null);
  const { reload } = query;

  useEffect(() => {
    const timer = window.setInterval(() => {
      if (document.visibilityState === "visible") {
        reload();
      }
    }, POLL_MS);
    return () => window.clearInterval(timer);
  }, [reload]);

  const loaded = query.data;
  if (loaded === undefined) {
    return query.error !== undefined ? (
      <ErrorState error={query.error} onRetry={reload} />
    ) : (
      <div className={styles.loading} aria-busy="true">
        <Skeleton height={72} />
        <div className={styles.rules}>
          <Skeleton height={260} />
          <Skeleton height={260} />
        </div>
        <span className="visually-hidden" role="status">
          Loading the alert rules
        </span>
      </div>
    );
  }

  const { data, at: now } = loaded;
  const headline = alertsHeadline(data, now);
  const full = data.rules.length >= data.maxRules;

  /** Runs one action on a rule, then reads the rules again. */
  async function act(rule: AlertRule, action: () => Promise<string>) {
    setBusyRule(rule.id);
    setMessage(null);
    try {
      setMessage({ tone: "success", text: await action() });
      reload();
    } catch (failure) {
      setMessage({ tone: "error", text: errorMessage(failure) });
    } finally {
      setBusyRule(null);
    }
  }

  const turn = (rule: AlertRule, enabled: boolean) =>
    act(rule, async () => {
      const input = toggled(rule, enabled);
      if (input === null) {
        throw new ApiError(403, "forbidden", "Only owners of the organisation can change alerts.");
      }

      await api.updateAlert(projectId, rule.id, input);
      if (enabled) {
        return `${rule.name} is on. Pulse evaluates it within 30 seconds.`;
      }

      return rule.state === "firing" ? `${rule.name} is off. Its webhook was sent a resolution, so the incident does not stay open.` : `${rule.name} is off.`;
    });

  const test = (rule: AlertRule) =>
    act(rule, async () => {
      await api.testAlert(projectId, rule.id);
      return `A test for ${rule.name} is queued. The workers send it within a few seconds; it shows under Deliveries.`;
    });

  /**
   * Closes a dialog, unless another task has taken its place: a dialog that
   * closes because the next one opens (a new rule's secret) must not end that one.
   */
  const close = (...kinds: Task["kind"][]) => () => setTask((current) => (current !== null && kinds.includes(current.kind) ? null : current));

  const done = (text: string) => {
    setTask(null);
    setMessage({ tone: "success", text });
    reload();
  };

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
        <Button size="sm" onClick={reload} busy={query.refreshing && !query.loading}>
          Refresh
        </Button>
      </div>

      {query.error !== undefined && <Notice tone="error">{errorMessage(query.error)}</Notice>}

      <Section
        title="Rules"
        description={`${plural(data.rules.length, "rule")} of ${data.maxRules}. Pulse evaluates the rules that are on every 30 seconds.`}
        labelledBy="rules-title"
        actions={
          owner ? (
            <Button variant="primary" size="sm" onClick={() => setTask({ kind: "add" })} disabled={full}>
              Add a rule
            </Button>
          ) : undefined
        }
      >
        {message && <Notice tone={message.tone}>{message.text}</Notice>}
        {owner && full && <p className={styles.hint}>This project has the most rules it can hold. Remove one to add another.</p>}
        {data.rules.length === 0 ? (
          <p className={styles.empty}>
            {owner
              ? "No rules yet. Add one to hear about failing, slow, costly or silent model calls before your users do."
              : "No rules yet. An owner of the organisation can add them here."}
          </p>
        ) : (
          <ul className={styles.rules}>
            {data.rules.map((rule) => (
              <li key={rule.id}>
                <RuleCard
                  rule={rule}
                  events={data.events}
                  now={now}
                  owner={owner}
                  busy={busyRule === rule.id}
                  onEdit={() => setTask({ kind: "edit", rule })}
                  onTest={() => test(rule)}
                  onRotate={() => setTask({ kind: "rotate", rule })}
                  onTurn={(enabled) => turn(rule, enabled)}
                  onRemove={() => setTask({ kind: "remove", rule })}
                />
              </li>
            ))}
          </ul>
        )}
        {!owner && data.rules.length > 0 && <p className={styles.hint}>Only owners of the organisation can change alerts.</p>}
      </Section>

      <Section
        title="Firings"
        description={`When each rule started and stopped firing, over the last ${HISTORY_DAYS} days.`}
        labelledBy="events-title"
      >
        <EventsTable rules={data.rules} events={data.events} now={now} />
      </Section>

      <Section
        title="Deliveries"
        description="Each webhook request, newest first. A failed attempt is tried again after 30 seconds, 2, 10 and 30 minutes, then 2 hours."
        labelledBy="deliveries-title"
      >
        <DeliveriesTable rules={data.rules} deliveries={data.deliveries} now={now} />
      </Section>

      <p className={styles.note}>
        Each webhook is a JSON <code>POST</code> signed with the rule&apos;s secret in the <code>Pulse-Signature</code> header. It goes
        to public <code>https://</code> addresses only: Pulse checks every address the host resolves to before it connects, and follows
        no redirects. Changes to rules are recorded in the{" "}
        <Link href={`/organizations/${organization.id}#audit`}>audit log of {organization.name}</Link>.{" "}
        <a href={VERIFY_DOCS}>How to check a webhook&apos;s signature</a>
      </p>

      <Dialog
        open={task?.kind === "add" || task?.kind === "edit"}
        onClose={close("add", "edit")}
        title={task?.kind === "edit" ? `Change ${task.rule.name}` : "Add an alert rule"}
        description="Pulse calls the webhook when the condition starts to hold, and again when it stops."
      >
        {(task?.kind === "add" || task?.kind === "edit") && (
          <RuleForm
            key={task.kind === "edit" ? `${task.rule.id}:${task.rule.updatedAt}` : "add"}
            projectId={projectId}
            rule={task.kind === "edit" ? task.rule : null}
            onCancel={() => setTask(null)}
            onCreated={(secret) => {
              setTask({ kind: "secret", secret, created: true });
              setMessage(null);
              reload();
            }}
            onSaved={(rule) => done(`${rule.name} saved. Pulse evaluates it with its new settings within 30 seconds.`)}
          />
        )}
      </Dialog>

      <Dialog
        open={task?.kind === "rotate"}
        onClose={close("rotate")}
        title="Make a new signing secret?"
        description={
          task?.kind === "rotate"
            ? `The current secret of ${task.rule.name} stops working at once. Give your receiver the new one, or it rejects every request.`
            : undefined
        }
      >
        {task?.kind === "rotate" && (
          <Confirm
            action="Make a new secret"
            onCancel={() => setTask(null)}
            run={async () => {
              const secret = await api.rotateAlertSecret(projectId, task.rule.id);
              setTask({ kind: "secret", secret, created: false });
              setMessage(null);
            }}
          />
        )}
      </Dialog>

      <Dialog
        open={task?.kind === "remove"}
        onClose={close("remove")}
        title={task?.kind === "remove" ? `Remove ${task.rule.name}?` : "Remove the rule?"}
        description="Its firings and deliveries go with it. Nothing is sent to its webhook, so close by hand any incident it left open."
      >
        {task?.kind === "remove" && (
          <Confirm
            action="Remove rule"
            danger
            onCancel={() => setTask(null)}
            run={async () => {
              await api.removeAlert(projectId, task.rule.id);
              done(`${task.rule.name} removed, with its firings and deliveries.`);
            }}
          />
        )}
      </Dialog>

      <Dialog
        open={task?.kind === "secret"}
        onClose={close("secret")}
        title="Copy the signing secret"
        closeOnBackdrop={false}
      >
        {task?.kind === "secret" && <SecretShown secret={task.secret} created={task.created} onDone={() => setTask(null)} />}
      </Dialog>
    </>
  );
}

// --- A rule -------------------------------------------------------------------------------

const STATE_BADGE = {
  firing: { tone: "error", label: "Firing" },
  ok: { tone: "live", label: "OK" },
  off: { tone: "neutral", label: "Off" },
} as const;

/** What the rule saw last, in words. */
function currentText(rule: AlertRule): string {
  if (!rule.enabled) {
    return "Not evaluated";
  }

  if (rule.evaluatedAt === null) {
    return "Not evaluated yet";
  }

  return rule.lastValue === null ? `Fewer than ${MIN_CALLS_FOR_RATES} calls` : formatAlertValue(rule.metric, rule.lastValue);
}

function RuleCard({
  rule,
  events,
  now,
  owner,
  busy,
  onEdit,
  onTest,
  onRotate,
  onTurn,
  onRemove,
}: {
  rule: AlertRule;
  events: readonly AlertEvent[];
  now: number;
  owner: boolean;
  busy: boolean;
  onEdit: () => void;
  onTest: () => void;
  onRotate: () => void;
  onTurn: (enabled: boolean) => void;
  onRemove: () => void;
}) {
  const titleId = useId();
  const firing = rule.enabled && rule.state === "firing";
  const state = !rule.enabled ? "off" : firing ? "firing" : "ok";
  const badge = STATE_BADGE[state];
  const days = alertDays(events, rule.id, now);
  return (
    <article className={`${styles.rule} ${styles[`rule-${state}`]}`} aria-labelledby={titleId}>
      <header className={styles.ruleHead}>
        <h3 id={titleId} className={styles.ruleName}>
          {rule.name}
        </h3>
        <Badge tone={badge.tone}>{badge.label}</Badge>
      </header>
      <p className={styles.condition}>{conditionText(rule)}</p>

      <dl className={styles.facts}>
        <div>
          <dt>Now</dt>
          <dd className="num">{currentText(rule)}</dd>
        </div>
        <div>
          <dt>{firing ? "Firing for" : rule.enabled ? "Quiet for" : "Off since"}</dt>
          <dd>{rule.enabled ? spanText(now - Date.parse(rule.stateSince)) : formatDate(rule.stateSince)}</dd>
        </div>
        <div>
          <dt>Webhook</dt>
          <dd className={styles.host} title={rule.webhookUrl ?? undefined}>
            {rule.webhookHost}
          </dd>
        </div>
      </dl>

      <div className={styles.history}>
        <div className={styles.days} aria-hidden="true">
          {days.map((day, i) => (
            <span
              key={day.start}
              className={styles.day}
              data-level={day.level}
              data-today={i === days.length - 1 ? (firing ? "firing" : "quiet") : undefined}
              title={`${formatDate(new Date(day.start).toISOString(), undefined, "UTC")}: ${
                day.minutes === 0 ? "quiet" : `firing ${spanText(day.minutes * 60_000)}`
              }`}
            />
          ))}
        </div>
        <p className={styles.daysText}>
          {daysSummary(days)}
          {rule.evaluatedAt !== null && <span className={styles.checked}> Evaluated {formatAgo(rule.evaluatedAt, now)}.</span>}
        </p>
      </div>

      {owner && (
        <div className={styles.ruleActions} role="group" aria-label={`Change ${rule.name}`}>
          <Button size="sm" onClick={onEdit} disabled={busy}>
            Edit
          </Button>
          <Button size="sm" onClick={onTest} disabled={busy}>
            Send a test
          </Button>
          <Button size="sm" variant="ghost" onClick={() => onTurn(!rule.enabled)} busy={busy}>
            {rule.enabled ? "Turn off" : "Turn on"}
          </Button>
          <Button size="sm" variant="ghost" onClick={onRotate} disabled={busy}>
            New secret
          </Button>
          <Button size="sm" variant="ghost" onClick={onRemove} disabled={busy}>
            Remove
          </Button>
        </div>
      )}
    </article>
  );
}

// --- Firings and deliveries ------------------------------------------------------------------

function useFirstRows<T>(rows: readonly T[]): { shown: readonly T[]; more: number; toggle: () => void; all: boolean } {
  const [all, setAll] = useState(false);
  return {
    shown: all ? rows : rows.slice(0, FIRST_ROWS),
    more: Math.max(0, rows.length - FIRST_ROWS),
    toggle: () => setAll((value) => !value),
    all,
  };
}

function Time({ iso }: { iso: string }) {
  return <time dateTime={iso}>{formatDateTime(iso)}</time>;
}

function EventsTable({ rules, events, now }: { rules: readonly AlertRule[]; events: readonly AlertEvent[]; now: number }) {
  const rows = useFirstRows(events);
  if (events.length === 0) {
    return <p className={styles.empty}>No rule has fired in the last {HISTORY_DAYS} days.</p>;
  }

  return (
    <>
      <Table label="Firings" className={styles.table}>
        <thead>
          <tr>
            <th scope="col">Rule</th>
            <th scope="col">Fired</th>
            <th scope="col" className={styles.right}>
              Value
            </th>
            <th scope="col">Resolved</th>
            <th scope="col" className={styles.right}>
              Lasted
            </th>
          </tr>
        </thead>
        <tbody>
          {rows.shown.map((event) => {
            const rule = rules.find((r) => r.id === event.ruleId);
            const value = (v: number | null) => (v === null || rule === undefined ? "" : formatAlertValue(rule.metric, v));
            const end = event.resolvedAt === null ? now : Date.parse(event.resolvedAt);
            return (
              <tr key={event.id}>
                <th scope="row" className={styles.ruleCell}>
                  {rule?.name ?? "A removed rule"}
                </th>
                <td className="num">
                  <Time iso={event.firedAt} />
                </td>
                <td className={`num ${styles.right}`}>{value(event.firedValue)}</td>
                <td className="num">
                  {event.resolvedAt === null ? (
                    <Badge tone="error">Still firing</Badge>
                  ) : (
                    <>
                      <Time iso={event.resolvedAt} />
                      {event.resolvedValue !== null && <span className={styles.muted}> at {value(event.resolvedValue)}</span>}
                    </>
                  )}
                </td>
                <td className={`num ${styles.right}`}>
                  {spanText(end - Date.parse(event.firedAt))}
                  {event.resolvedAt === null && " so far"}
                </td>
              </tr>
            );
          })}
        </tbody>
      </Table>
      {rows.more > 0 && (
        <Button size="sm" variant="ghost" className={styles.more} onClick={rows.toggle} aria-expanded={rows.all}>
          {rows.all ? "Show fewer" : `Show all ${events.length}`}
        </Button>
      )}
    </>
  );
}

function DeliveriesTable({ rules, deliveries, now }: { rules: readonly AlertRule[]; deliveries: readonly AlertDelivery[]; now: number }) {
  const rows = useFirstRows(deliveries);
  if (deliveries.length === 0) {
    return <p className={styles.empty}>No webhook has been sent yet. Send a test from a rule to see one here.</p>;
  }

  return (
    <>
      <Table label="Deliveries" className={styles.table}>
        <thead>
          <tr>
            <th scope="col">Queued</th>
            <th scope="col">Rule</th>
            <th scope="col">Event</th>
            <th scope="col">Result</th>
            <th scope="col">Detail</th>
          </tr>
        </thead>
        <tbody>
          {rows.shown.map((delivery) => {
            const outcome = deliveryOutcome(delivery, now);
            return (
              <tr key={delivery.id}>
                <td className="num">
                  <Time iso={delivery.createdAt} />
                </td>
                <th scope="row" className={styles.ruleCell}>
                  {rules.find((r) => r.id === delivery.ruleId)?.name ?? "A removed rule"}
                </th>
                <td>{KIND_LABEL[delivery.kind]}</td>
                <td>
                  <Badge tone={outcome.tone}>{outcome.label}</Badge>
                </td>
                <td className={styles.detail}>{outcome.detail}</td>
              </tr>
            );
          })}
        </tbody>
      </Table>
      {rows.more > 0 && (
        <Button size="sm" variant="ghost" className={styles.more} onClick={rows.toggle} aria-expanded={rows.all}>
          {rows.all ? "Show fewer" : `Show all ${deliveries.length}`}
        </Button>
      )}
    </>
  );
}

// --- Dialogs ------------------------------------------------------------------------------

function fieldErrors(error: unknown): AlertFormErrors {
  if (!(error instanceof ApiError)) {
    return {};
  }

  return {
    name: error.field("name"),
    threshold: error.field("threshold") ?? error.field("metric") ?? error.field("comparison"),
    windowMinutes: error.field("windowMinutes"),
    webhookUrl: error.field("webhookUrl"),
  };
}

function RuleForm({
  projectId,
  rule,
  onCancel,
  onCreated,
  onSaved,
}: {
  projectId: string;
  rule: AlertRule | null;
  onCancel: () => void;
  onCreated: (secret: AlertSecret) => void;
  onSaved: (rule: AlertRule) => void;
}) {
  const api = useApi();
  const id = useId();
  const [form, setForm] = useState<AlertForm>(() => alertFormOf(rule));
  const [errors, setErrors] = useState<AlertFormErrors>({});
  const [failure, setFailure] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);

  const read = readAlertForm(form);
  const unchanged = read.input !== null && sameAlert(read.input, rule);
  const metric = METRIC_TEXT[form.metric];
  const windows = WINDOW_CHOICES.includes(Number(form.window)) ? WINDOW_CHOICES : [...WINDOW_CHOICES, Number(form.window)].sort((a, b) => a - b);

  const update = (change: Partial<AlertForm>) => {
    setForm((current) => ({ ...current, ...change }));
    setErrors({});
    setFailure(null);
  };

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const checked = readAlertForm(form);
    setErrors(checked.errors);
    setFailure(null);
    if (checked.input === null) {
      return;
    }

    setBusy(true);
    try {
      if (rule === null) {
        onCreated(await api.createAlert(projectId, checked.input));
      } else {
        onSaved(await api.updateAlert(projectId, rule.id, checked.input));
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
        placeholder="Model errors"
        hint="What the webhook and this page call the rule."
        error={errors.name}
        maxLength={80}
        autoComplete="off"
        autoFocus
      />

      <SelectField
        label="Watch"
        name="metric"
        value={form.metric}
        onChange={(event) => update({ metric: event.target.value as AlertForm["metric"] })}
        hint={metric.hint}
      >
        {ALERT_METRICS.map((m) => (
          <option key={m} value={m}>
            {METRIC_TEXT[m].label}
          </option>
        ))}
      </SelectField>

      <fieldset className={styles.comparison}>
        <legend className={styles.legend}>Fire when it is</legend>
        <div className={styles.segments}>
          {(["above", "below"] as const).map((comparison) => (
            <label key={comparison} className={styles.segment}>
              <input
                type="radio"
                name={`${id}-comparison`}
                value={comparison}
                checked={form.comparison === comparison}
                onChange={() => update({ comparison })}
              />
              <span>{COMPARISON_TEXT[comparison]}</span>
            </label>
          ))}
        </div>
      </fieldset>

      <div className={styles.pair}>
        <TextField
          label={`Threshold, ${metric.unit}`}
          name="threshold"
          inputMode={metric.decimals === 0 ? "numeric" : "decimal"}
          autoComplete="off"
          value={form.threshold}
          onChange={(event) => update({ threshold: event.target.value })}
          error={errors.threshold}
          mono
        />
        <SelectField
          label="Over the last"
          name="windowMinutes"
          value={form.window}
          onChange={(event) => update({ window: event.target.value })}
          error={errors.windowMinutes}
        >
          {windows.map((minutes) => (
            <option key={minutes} value={String(minutes)}>
              {windowChoice(minutes)}
            </option>
          ))}
        </SelectField>
      </div>

      <TextField
        label="Webhook URL"
        name="webhookUrl"
        type="url"
        inputMode="url"
        autoComplete="off"
        spellCheck={false}
        placeholder="https://hooks.example.com/pulse"
        value={form.webhookUrl}
        onChange={(event) => update({ webhookUrl: event.target.value })}
        hint="A public https:// address. Each request is signed; the secret is shown once the rule is added."
        error={errors.webhookUrl}
        mono
      />

      <p className={styles.preview} aria-live="polite">
        {read.input === null ? (
          "The rule reads here once every field is filled in."
        ) : (
          <>
            Fires when <strong>{conditionText(read.input)}</strong>.
          </>
        )}
      </p>

      {failure !== null && !hasFieldError && <Notice tone="error">{errorMessage(failure)}</Notice>}
      <DialogActions>
        <Button onClick={onCancel}>Cancel</Button>
        <Button type="submit" variant="primary" busy={busy} disabled={unchanged}>
          {rule === null ? "Add rule" : "Save rule"}
        </Button>
      </DialogActions>
    </form>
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

function SecretShown({ secret, created, onDone }: { secret: AlertSecret; created: boolean; onDone: () => void }) {
  return (
    <div className={styles.created}>
      <Notice tone="warn">
        {created ? `${secret.rule.name} is added. ` : `${secret.rule.name} has a new secret. `}
        Copy the secret now: Pulse keeps it encrypted and never shows it again.
      </Notice>
      <div className={styles.secret}>
        <code className={styles.secretValue} aria-label={`Signing secret of ${secret.rule.name}`}>
          {secret.secret}
        </code>
        <CopyButton text={secret.secret} label="Copy secret" />
      </div>
      <p className={styles.secretNote}>
        Your receiver checks the <code>Pulse-Signature</code> header of each request with it, and refuses requests older than five
        minutes. <a href={VERIFY_DOCS}>How to check the signature</a>
      </p>
      <DialogActions>
        <Button variant="primary" onClick={onDone}>
          Done
        </Button>
      </DialogActions>
    </div>
  );
}
