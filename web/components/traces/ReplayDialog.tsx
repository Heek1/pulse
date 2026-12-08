"use client";

import Link from "next/link";
import { useCallback, useEffect, useId, useMemo, useRef, useState, type FormEvent, type RefObject } from "react";
import { useApi } from "@/components/providers/ApiProvider";
import { Button } from "@/components/ui/Button";
import { Select } from "@/components/ui/Controls";
import { CopyButton } from "@/components/ui/Copy";
import { Dialog } from "@/components/ui/Dialog";
import { SelectField, TextAreaField, TextField } from "@/components/ui/Field";
import { Table } from "@/components/ui/Page";
import { ErrorState, Notice, Skeleton } from "@/components/ui/States";
import { ApiError, errorMessage } from "@/lib/api/client";
import type { ModelPrice, ProviderKeys, ReplayInput, ReplayPreview, ReplayPrompt, ReplayResult, ReplaySide, Span } from "@/lib/api/types";
import { DEMO } from "@/lib/demo/mode";
import { formatCost, formatCount, formatDuration } from "@/lib/format";
import {
  compareSides,
  diffWords,
  editablePrompt,
  finishReasonText,
  formatChange,
  modelProblem,
  nextRole,
  promptProblem,
  providerLabel,
  readMaxTokens,
  REPLAY_PROVIDERS,
  replayHeadline,
  samePrompt,
  suggestModel,
  type Change,
  type DiffPart,
  type EditablePrompt,
} from "@/lib/replay";
import { useQuery } from "@/lib/useQuery";
import { ModelName } from "./Labels";
import styles from "./ReplayDialog.module.css";

interface ReplayDialogProps {
  open: boolean;
  onClose: () => void;
  projectId: string;
  traceId: string;
  /** The trace's start, so the API reads only the days around it. */
  at: string;
  span: Span;
  /** Owners run replays; members see what one would send. */
  owner: boolean;
}

/** Re-runs a recorded model call on another model, or with an edited prompt, and shows both answers (docs/decisions/0035). */
export function ReplayDialog({ open, onClose, ...props }: ReplayDialogProps) {
  return (
    <Dialog
      open={open}
      onClose={onClose}
      title={`Replay “${props.span.name}”`}
      description="Sends this call again with the project's own provider key and shows both answers side by side. A replay is not recorded as a trace and does not count towards budgets or alerts."
      size="wide"
      closeOnBackdrop={false}
    >
      <ReplayBody {...props} onClose={onClose} />
    </Dialog>
  );
}

interface Prepared {
  preview: ReplayPreview;
  keys: ProviderKeys;
  prices: ModelPrice[];
}

function ReplayBody({ projectId, traceId, at, span, owner, onClose }: Omit<ReplayDialogProps, "open">) {
  const api = useApi();
  const load = useCallback(
    async (signal: AbortSignal): Promise<Prepared> => {
      const [preview, keys, prices] = await Promise.all([
        api.replayPreview(projectId, traceId, span.spanId, at, signal),
        api.providerKeys(projectId, signal),
        api.prices(signal),
      ]);
      return { preview, keys, prices: prices.models };
    },
    [api, projectId, traceId, span.spanId, at],
  );
  const { data, error, loading, reload } = useQuery(`replay:${traceId}:${span.spanId}`, load);

  if (loading) {
    return (
      <div className={styles.loading} role="status" aria-label="Preparing the replay">
        <Skeleton height={14} width="30%" />
        <Skeleton height={88} />
        <Skeleton height={40} />
      </div>
    );
  }

  if (error && !data) {
    return <ErrorState error={error} onRetry={reload} title="The replay could not be prepared" />;
  }

  return data ? <ReplayForm {...data} projectId={projectId} traceId={traceId} at={at} span={span} owner={owner} onClose={onClose} /> : null;
}

function fieldError(error: unknown, field: string): string | undefined {
  return error instanceof ApiError ? error.field(field) : undefined;
}

/** The provider the form starts with: the recorded one when the project has a key for it, else one it has a key for. */
function startingProvider(span: Span, keys: ProviderKeys): string {
  const has = (provider: string) => keys.keys.some((key) => key.provider === provider);
  const recorded = span.provider ?? "";
  const replayable = (REPLAY_PROVIDERS as readonly string[]).includes(recorded);
  if (replayable && has(recorded)) {
    return recorded;
  }

  return REPLAY_PROVIDERS.find(has) ?? (replayable ? recorded : REPLAY_PROVIDERS[0]);
}

interface FormProps extends Prepared {
  projectId: string;
  traceId: string;
  at: string;
  span: Span;
  owner: boolean;
  onClose: () => void;
}

function ReplayForm({ preview, keys, prices, projectId, traceId, at, span, owner, onClose }: FormProps) {
  const api = useApi();
  const listId = useId();
  const [provider, setProvider] = useState(() => startingProvider(span, keys));
  const [model, setModel] = useState(() => suggestModel(prices, startingProvider(span, keys), span));
  const [maxTokens, setMaxTokens] = useState(String(preview.maxTokens));
  const [editing, setEditing] = useState(false);
  const [draft, setDraft] = useState<EditablePrompt>(() => editablePrompt(preview.prompt));
  const [problems, setProblems] = useState<{ model?: string; maxTokens?: string; messages?: string }>({});
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [result, setResult] = useState<ReplayResult | null>(null);
  const running = useRef<AbortController | null>(null);
  const headline = useRef<HTMLHeadingElement>(null);

  // A replay still running when the dialog closes is abandoned.
  useEffect(() => () => running.current?.abort(), []);

  // The answer takes focus, so keyboard and screen reader users land on it.
  useEffect(() => {
    if (result) {
      headline.current?.focus();
    }
  }, [result]);

  const key = keys.keys.find((k) => k.provider === provider);
  const settingsHref = `/projects/${projectId}/settings#provider-keys`;
  const canRun = key !== undefined && (editing || preview.prompt !== null);

  async function run(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const tokens = readMaxTokens(maxTokens);
    const found = {
      model: modelProblem(model.trim()) ?? undefined,
      maxTokens: tokens.problem ?? undefined,
      messages: editing ? (promptProblem(draft) ?? undefined) : undefined,
    };
    setProblems(found);
    if (found.model !== undefined || found.messages !== undefined || tokens.value === null) {
      return;
    }

    const input: ReplayInput = { provider, model: model.trim(), maxTokens: tokens.value };
    if (editing && !samePrompt(draft, preview.prompt)) {
      input.system = draft.system.trim() === "" ? null : draft.system;
      input.messages = draft.messages;
    }

    running.current?.abort();
    const controller = new AbortController();
    running.current = controller;
    setBusy(true);
    setError(null);
    try {
      setResult(await api.replay(projectId, traceId, span.spanId, input, at, controller.signal));
    } catch (failure) {
      if (!controller.signal.aborted) {
        setError(failure);
      }
    } finally {
      if (running.current === controller) {
        setBusy(false);
      }
    }
  }

  return (
    <div className={styles.body}>
      <section className={styles.prompt} aria-labelledby="replay-prompt-title">
        <div className={styles.promptHead}>
          <h3 id="replay-prompt-title" className={styles.sectionTitle}>
            {editing ? "Edited prompt" : "Prompt"}
          </h3>
          {owner && !editing && (
            <Button size="sm" onClick={() => setEditing(true)}>
              Edit prompt
            </Button>
          )}
          {editing && preview.prompt !== null && (
            <Button
              size="sm"
              variant="ghost"
              onClick={() => {
                setEditing(false);
                setDraft(editablePrompt(preview.prompt));
                setProblems((found) => ({ ...found, messages: undefined }));
              }}
            >
              Use the recorded prompt
            </Button>
          )}
        </div>

        {!editing && preview.problem !== null && (
          <Notice tone="warn">
            {preview.problem}
            {owner && " You can still edit the prompt and replay it as text."}
          </Notice>
        )}
        {editing ? (
          <PromptEditor draft={draft} onChange={setDraft} error={problems.messages ?? fieldError(error, "messages")} />
        ) : (
          preview.prompt !== null && <PromptView prompt={preview.prompt} />
        )}
      </section>

      {owner ? (
        <form className={styles.form} onSubmit={run} noValidate>
          <div className={styles.controls}>
            <SelectField
              label="Provider"
              name="provider"
              value={provider}
              onChange={(event) => {
                setProvider(event.target.value);
                setModel(suggestModel(prices, event.target.value, span));
                setProblems((found) => ({ ...found, model: undefined }));
              }}
              error={fieldError(error, "provider")}
            >
              {keys.providers.map((name) => {
                const stored = keys.keys.find((k) => k.provider === name);
                return (
                  <option key={name} value={name}>
                    {providerLabel(name)}
                    {stored ? ` (key …${stored.hint})` : " (no key yet)"}
                  </option>
                );
              })}
            </SelectField>
            <TextField
              label="Model"
              name="model"
              value={model}
              onChange={(event) => setModel(event.target.value)}
              list={listId}
              mono
              autoComplete="off"
              spellCheck={false}
              error={problems.model ?? fieldError(error, "model")}
            />
            <datalist id={listId}>
              {prices
                .filter((price) => price.provider === provider)
                .map((price) => (
                  <option key={price.model} value={price.model} />
                ))}
            </datalist>
            <TextField
              label="Token limit"
              name="maxTokens"
              value={maxTokens}
              onChange={(event) => setMaxTokens(event.target.value)}
              inputMode="numeric"
              autoComplete="off"
              error={problems.maxTokens ?? fieldError(error, "maxTokens")}
            />
            <div className={styles.runCell}>
              <Button type="submit" variant="primary" busy={busy} disabled={!canRun}>
                {busy ? "Replaying…" : "Run replay"}
              </Button>
            </div>
          </div>
          {key === undefined && (
            <Notice tone="warn">
              This project has no {providerLabel(provider)} key yet. Add one in{" "}
              <Link href={settingsHref} onClick={onClose}>
                project settings
              </Link>
              ; Replay uses it for these calls only.
            </Notice>
          )}
          {error !== null && <ReplayError error={error} settingsHref={settingsHref} onClose={onClose} />}
        </form>
      ) : (
        <Notice tone="info">
          Only owners of the organisation can run a replay: it spends the project&apos;s own provider key. Above is what it would send.
        </Notice>
      )}

      <div aria-live="polite" aria-busy={busy}>
        {result && <ReplayComparison result={result} headline={headline} />}
      </div>
    </div>
  );
}

const FIELDS = ["model", "maxTokens", "messages", "provider"];

/** A failed replay in the API's words, with the way to fix it. */
function ReplayError({ error, settingsHref, onClose }: { error: unknown; settingsHref: string; onClose: () => void }) {
  if (!(error instanceof ApiError)) {
    return <Notice tone="error">{errorMessage(error)}</Notice>;
  }

  if (error.code === "validation_failed" && Object.keys(error.fields).some((field) => FIELDS.includes(field))) {
    // The field shows it.
    return null;
  }

  if (error.code === "provider_key_missing" || error.code === "provider_key_unreadable") {
    return (
      <Notice tone="warn">
        {error.message}{" "}
        <Link href={settingsHref} onClick={onClose}>
          Open project settings
        </Link>
      </Notice>
    );
  }

  return (
    <Notice tone="error">
      {error.title && <strong>{error.title} </strong>}
      {error.message}
    </Notice>
  );
}

function PromptView({ prompt }: { prompt: ReplayPrompt }) {
  return (
    <ol className={styles.turns} aria-label="The prompt, turn by turn" tabIndex={0}>
      {prompt.system !== null && (
        <li className={styles.turn} data-role="system">
          <span className={styles.role}>system</span>
          <p className={styles.text}>{prompt.system}</p>
        </li>
      )}
      {prompt.messages.map((turn, index) => (
        <li key={index} className={styles.turn} data-role={turn.role}>
          <span className={styles.role}>{turn.role}</span>
          <p className={styles.text}>{turn.text}</p>
        </li>
      ))}
    </ol>
  );
}

function PromptEditor({ draft, onChange, error }: { draft: EditablePrompt; onChange: (draft: EditablePrompt) => void; error?: string }) {
  const update = (index: number, change: Partial<EditablePrompt["messages"][number]>) =>
    onChange({ ...draft, messages: draft.messages.map((turn, i) => (i === index ? { ...turn, ...change } : turn)) });

  return (
    <div className={styles.editor}>
      <TextAreaField
        label="System"
        hint="Optional instructions that come before the conversation."
        value={draft.system}
        onChange={(event) => onChange({ ...draft, system: event.target.value })}
        rows={2}
      />
      {draft.messages.map((turn, index) => (
        <div key={index} className={styles.editTurn}>
          <div className={styles.editTurnHead}>
            <Select
              aria-label={`Who speaks in turn ${index + 1}`}
              value={turn.role}
              onChange={(event) => update(index, { role: event.target.value === "assistant" ? "assistant" : "user" })}
            >
              <option value="user">User</option>
              <option value="assistant">Assistant</option>
            </Select>
            <Button
              size="sm"
              variant="ghost"
              onClick={() => onChange({ ...draft, messages: draft.messages.filter((_, i) => i !== index) })}
              disabled={draft.messages.length === 1}
              aria-label={`Remove turn ${index + 1}`}
            >
              Remove
            </Button>
          </div>
          <TextAreaField label={`Turn ${index + 1}`} value={turn.text} onChange={(event) => update(index, { text: event.target.value })} rows={3} />
        </div>
      ))}
      <div>
        <Button size="sm" onClick={() => onChange({ ...draft, messages: [...draft.messages, { role: nextRole(draft.messages), text: "" }] })}>
          Add a turn
        </Button>
      </div>
      {error && (
        <p className={styles.fieldError} role="alert">
          {error}
        </p>
      )}
    </div>
  );
}

/** Cheaper and faster read in the accent, dearer and slower in amber; the sign says it too. */
function ChangeCell({ value, unit }: { value: Change | null; unit: "share" | "ms" }) {
  const text = formatChange(value, unit);
  if (text === null || value === null) {
    return <td className="muted">–</td>;
  }

  return <td className={`num ${value.diff < 0 ? styles.better : styles.worse}`}>{text}</td>;
}

function tokenText(value: number | null): string {
  return value === null ? "–" : formatCount(value);
}

function costText(value: number | null): string {
  return value === null ? "No price" : formatCost(value);
}

function ReplayComparison({ result, headline }: { result: ReplayResult; headline: RefObject<HTMLHeadingElement | null> }) {
  const { original, replay } = result;
  const comparison = compareSides(original, replay);
  const diff = useMemo(() => diffWords(original.output ?? "", replay.output ?? ""), [original.output, replay.output]);
  const providerChange =
    original.provider !== null && replay.provider !== null && original.provider !== replay.provider
      ? `${providerLabel(original.provider)} to ${providerLabel(replay.provider)}`
      : null;

  return (
    <section className={styles.result} aria-labelledby="replay-headline">
      <h3 id="replay-headline" ref={headline} tabIndex={-1} className={styles.headline}>
        {replayHeadline(comparison)}
      </h3>
      {DEMO && (
        <Notice tone="info">
          Simulated: the demo calls no model. The answer is the recorded one, shortened when the model is much cheaper, then priced and timed
          for {replay.model}.
        </Notice>
      )}
      {result.edited && <p className={styles.note}>Sent with the edited prompt.</p>}

      <Table label="The recorded call and the replay">
        <thead>
          <tr>
            <th scope="col">
              <span className="visually-hidden">Measure</span>
            </th>
            <th scope="col">Recorded</th>
            <th scope="col">Replay</th>
            <th scope="col">Change</th>
          </tr>
        </thead>
        <tbody>
          <tr>
            <th scope="row">Model</th>
            <td>{original.model ? <ModelName model={original.model} /> : <span className="muted">Not recorded</span>}</td>
            <td>{replay.model ? <ModelName model={replay.model} /> : "–"}</td>
            <td className="muted">{providerChange ?? "–"}</td>
          </tr>
          <tr>
            <th scope="row">Input tokens</th>
            <td className="num">{tokenText(original.inputTokens)}</td>
            <td className="num">{tokenText(replay.inputTokens)}</td>
            <ChangeCell value={comparison.inputTokens} unit="share" />
          </tr>
          <tr>
            <th scope="row">Output tokens</th>
            <td className="num">{tokenText(original.outputTokens)}</td>
            <td className="num">{tokenText(replay.outputTokens)}</td>
            <ChangeCell value={comparison.outputTokens} unit="share" />
          </tr>
          <tr>
            <th scope="row">Cost</th>
            <td className="num">{costText(original.costUsd)}</td>
            <td className="num">{costText(replay.costUsd)}</td>
            <ChangeCell value={comparison.costUsd} unit="share" />
          </tr>
          <tr>
            <th scope="row">Latency</th>
            <td className="num">{formatDuration(original.durationMs)}</td>
            <td className="num">{formatDuration(replay.durationMs)}</td>
            <ChangeCell value={comparison.durationMs} unit="ms" />
          </tr>
          <tr>
            <th scope="row">Stopped</th>
            <td>{finishReasonText(original.finishReason) ?? <span className="muted">Not recorded</span>}</td>
            <td>{finishReasonText(replay.finishReason) ?? "–"}</td>
            <td className="muted">–</td>
          </tr>
        </tbody>
      </Table>

      <div className={styles.answers}>
        <Answer title="Recorded answer" side={original} parts={diff?.before ?? null} />
        <Answer title="Replay answer" side={replay} parts={diff?.after ?? null} />
      </div>
      <p className={styles.note}>
        {diff === null
          ? "The answers are too long to compare word by word."
          : diff.before.some((part) => part.changed) || diff.after.some((part) => part.changed)
            ? "Marked words are only in that answer."
            : "Both answers have the same words."}
      </p>
    </section>
  );
}

function Answer({ title, side, parts }: { title: string; side: ReplaySide; parts: DiffPart[] | null }) {
  return (
    <section className={styles.answer} aria-label={title}>
      <div className={styles.answerHead}>
        <h4 className={styles.answerTitle}>{title}</h4>
        {side.output && <CopyButton text={side.output} label={`Copy ${title.toLowerCase()}`} />}
      </div>
      {side.output ? (
        <p className={styles.output}>
          {parts === null
            ? side.output
            : parts.map((part, index) =>
                part.changed ? (
                  <mark key={index} className={styles.changed}>
                    {part.text}
                  </mark>
                ) : (
                  <span key={index}>{part.text}</span>
                ),
              )}
        </p>
      ) : (
        <p className="muted">No text in this answer.</p>
      )}
    </section>
  );
}
