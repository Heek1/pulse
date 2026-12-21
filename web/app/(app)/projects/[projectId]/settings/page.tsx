"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { useCallback, useState, type FormEvent } from "react";
import { FirstTrace } from "@/components/onboarding/FirstTrace";
import { useApi } from "@/components/providers/ApiProvider";
import { useCurrentProject, useMe, type ProjectContext } from "@/components/providers/MeProvider";
import { FailedBatchesSection } from "@/components/settings/FailedBatches";
import { Button } from "@/components/ui/Button";
import { CopyButton } from "@/components/ui/Copy";
import { Dialog, DialogActions } from "@/components/ui/Dialog";
import { SelectField, TextField } from "@/components/ui/Field";
import { FormStack, PageHeader, Section, Table } from "@/components/ui/Page";
import { Badge, ErrorState, Notice, NotFoundState, SkeletonRows } from "@/components/ui/States";
import { ApiError, errorMessage } from "@/lib/api/client";
import { RETENTION_DAYS, type ApiKey, type CreatedApiKey, type ProviderKey } from "@/lib/api/types";
import { formatAgo, formatDate, formatDateTime, plural } from "@/lib/format";
import { keyProblem, providerLabel } from "@/lib/replay";
import { useQuery } from "@/lib/useQuery";
import styles from "./settings.module.css";

function fieldError(error: unknown, field: string): string | undefined {
  return error instanceof ApiError ? error.field(field) : undefined;
}

/** Names the key, then shows it once with the two lines that use it. */
function CreateKeyForm({ projectId, onCreated, onDone }: { projectId: string; onCreated: () => void; onDone: () => void }) {
  const api = useApi();
  const [name, setName] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [created, setCreated] = useState<CreatedApiKey | null>(null);

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    setBusy(true);
    setError(null);
    try {
      setCreated(await api.createKey(projectId, name.trim()));
      onCreated();
    } catch (failure) {
      setError(failure);
    } finally {
      setBusy(false);
    }
  }

  if (created) {
    return (
      <div className={styles.created}>
        <Notice tone="warn">Copy this key now. Pulse keeps only a hash of it, so this is the only time it is shown.</Notice>
        <div className={styles.secret}>
          <code className={styles.secretValue} aria-label={`API key ${created.name}`}>
            {created.key}
          </code>
          <CopyButton text={created.key} label="Copy key" />
        </div>
        <FirstTrace apiKey={created.key} />
        <DialogActions>
          <Button variant="primary" onClick={onDone}>
            Done
          </Button>
        </DialogActions>
      </div>
    );
  }

  const nameError = fieldError(error, "name");
  return (
    <FormStack onSubmit={submit}>
      <TextField
        label="Name"
        name="name"
        value={name}
        onChange={(event) => setName(event.target.value)}
        placeholder="production"
        hint="Where the key is used, so you can tell keys apart later."
        error={nameError}
        maxLength={100}
        autoComplete="off"
        required
        autoFocus
      />
      {error !== null && !nameError && <Notice tone="error">{errorMessage(error)}</Notice>}
      <DialogActions>
        <Button onClick={onDone}>Cancel</Button>
        <Button type="submit" variant="primary" busy={busy} disabled={name.trim() === ""}>
          Create key
        </Button>
      </DialogActions>
    </FormStack>
  );
}

function RevokeKeyForm({
  projectId,
  apiKey,
  onRevoked,
  onCancel,
}: {
  projectId: string;
  apiKey: ApiKey;
  onRevoked: () => void;
  onCancel: () => void;
}) {
  const api = useApi();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);

  async function revoke() {
    setBusy(true);
    setError(null);
    try {
      await api.revokeKey(projectId, apiKey.id);
      onRevoked();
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
        <Button variant="danger" onClick={revoke} busy={busy}>
          Revoke key
        </Button>
      </DialogActions>
    </>
  );
}

function KeysSection({ projectId, owner }: { projectId: string; owner: boolean }) {
  const api = useApi();
  const load = useCallback(
    async (signal: AbortSignal) => ({ keys: await api.keys(projectId, signal), at: Date.now() }),
    [api, projectId],
  );
  const { data, error, loading, reload } = useQuery(`keys:${projectId}`, load);
  const [creating, setCreating] = useState(false);
  const [revoking, setRevoking] = useState<ApiKey | null>(null);
  const [message, setMessage] = useState<string | null>(null);
  const active = data?.keys.filter((k) => !k.revokedAt).length ?? 0;

  return (
    <Section
      title="API keys"
      labelledBy="keys-title"
      description="The SDK sends traces with a key. Each key belongs to this project; revoke one and Pulse refuses it within a minute."
      actions={
        owner && (
          <Button variant="primary" onClick={() => setCreating(true)}>
            Create key
          </Button>
        )
      }
    >
      {message && <Notice tone="success">{message}</Notice>}
      {loading ? (
        <SkeletonRows rows={3} label="Loading keys" />
      ) : error && !data ? (
        <ErrorState error={error} onRetry={reload} />
      ) : data && data.keys.length > 0 ? (
        <>
          <Table label="API keys">
            <thead>
              <tr>
                <th scope="col">Name</th>
                <th scope="col">Key</th>
                <th scope="col">Created</th>
                <th scope="col">Last used</th>
                <th scope="col">State</th>
                {owner && (
                  <th scope="col">
                    <span className="visually-hidden">Actions</span>
                  </th>
                )}
              </tr>
            </thead>
            <tbody>
              {data.keys.map((key) => (
                <tr key={key.id} className={key.revokedAt ? styles.revoked : undefined}>
                  <td className={styles.keyName}>{key.name}</td>
                  <td>
                    <code className={styles.prefix}>pk_{key.prefix}_…</code>
                  </td>
                  <td>
                    <time dateTime={key.createdAt} title={formatDateTime(key.createdAt)}>
                      {formatDate(key.createdAt)}
                    </time>
                  </td>
                  <td>
                    {key.lastUsedAt ? (
                      <time dateTime={key.lastUsedAt} title={formatDateTime(key.lastUsedAt)}>
                        {formatAgo(key.lastUsedAt, data.at)}
                      </time>
                    ) : (
                      <span className="muted">Never</span>
                    )}
                  </td>
                  <td>
                    {key.revokedAt ? <Badge>Revoked {formatDate(key.revokedAt)}</Badge> : <Badge tone="live">Active</Badge>}
                  </td>
                  {owner && (
                    <td className={styles.actionCell}>
                      {!key.revokedAt && (
                        <Button variant="ghost" size="sm" onClick={() => setRevoking(key)} aria-label={`Revoke ${key.name}`}>
                          Revoke
                        </Button>
                      )}
                    </td>
                  )}
                </tr>
              ))}
            </tbody>
          </Table>
          <p className={styles.footnote}>
            {plural(active, "active key")} of 20 allowed. Keys show only their prefix; the full key was shown once, when it
            was created.
          </p>
        </>
      ) : (
        <p className="muted">
          No keys yet. {owner ? "Create one to send your first trace." : "Ask an owner of the organisation to create one."}
        </p>
      )}

      <Dialog
        open={creating}
        onClose={() => setCreating(false)}
        title="New API key"
        closeOnBackdrop={false}
      >
        <CreateKeyForm projectId={projectId} onCreated={reload} onDone={() => setCreating(false)} />
      </Dialog>

      <Dialog
        open={revoking !== null}
        onClose={() => setRevoking(null)}
        title="Revoke this key?"
        description={
          revoking && (
            <>
              Apps sending traces with <strong>{revoking.name}</strong> (<code>pk_{revoking.prefix}_…</code>) are refused
              within a minute. This cannot be undone; create a new key to replace it.
            </>
          )
        }
      >
        {revoking && (
          <RevokeKeyForm
            projectId={projectId}
            apiKey={revoking}
            onCancel={() => setRevoking(null)}
            onRevoked={() => {
              setMessage(`Key ${revoking.name} revoked.`);
              setRevoking(null);
              reload();
            }}
          />
        )}
      </Dialog>
    </Section>
  );
}

/** Sets or replaces a provider key. The key goes to the API once and is never shown again, here or anywhere. */
function ProviderKeyForm({
  projectId,
  provider,
  replacing,
  onSaved,
  onCancel,
}: {
  projectId: string;
  provider: string;
  replacing: boolean;
  onSaved: (key: ProviderKey) => void;
  onCancel: () => void;
}) {
  const api = useApi();
  const [key, setKey] = useState("");
  const [problem, setProblem] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const pasted = key.trim();
    const found = keyProblem(pasted);
    setProblem(found);
    if (found !== null) {
      return;
    }

    setBusy(true);
    setError(null);
    try {
      onSaved(await api.setProviderKey(projectId, provider, pasted));
    } catch (failure) {
      setError(failure);
      setBusy(false);
    }
  }

  const keyError = problem ?? fieldError(error, "key");
  return (
    <FormStack onSubmit={submit}>
      <TextField
        label={`${providerLabel(provider)} API key`}
        name="key"
        type="password"
        value={key}
        onChange={(event) => {
          setKey(event.target.value);
          setProblem(null);
        }}
        hint="Pulse encrypts it and never shows it again. Only its last four characters are kept in view."
        error={keyError}
        autoComplete="off"
        spellCheck={false}
        mono
        required
        autoFocus
      />
      {error !== null && !keyError && <Notice tone="error">{errorMessage(error)}</Notice>}
      <DialogActions>
        <Button onClick={onCancel}>Cancel</Button>
        <Button type="submit" variant="primary" busy={busy} disabled={key.trim() === ""}>
          {replacing ? "Replace key" : "Save key"}
        </Button>
      </DialogActions>
    </FormStack>
  );
}

function RemoveProviderKeyForm({
  projectId,
  provider,
  onRemoved,
  onCancel,
}: {
  projectId: string;
  provider: string;
  onRemoved: () => void;
  onCancel: () => void;
}) {
  const api = useApi();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);

  async function remove() {
    setBusy(true);
    setError(null);
    try {
      await api.removeProviderKey(projectId, provider);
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
          Remove key
        </Button>
      </DialogActions>
    </>
  );
}

/** The project's own keys for OpenAI and Anthropic, which Replay calls with (docs/decisions/0035). */
function ProviderKeysSection({ projectId, owner }: { projectId: string; owner: boolean }) {
  const api = useApi();
  const load = useCallback((signal: AbortSignal) => api.providerKeys(projectId, signal), [api, projectId]);
  const { data, error, loading, reload } = useQuery(`provider-keys:${projectId}`, load);
  const [editing, setEditing] = useState<string | null>(null);
  const [removing, setRemoving] = useState<string | null>(null);
  const [message, setMessage] = useState<string | null>(null);
  const stored = (provider: string) => data?.keys.find((k) => k.provider === provider);

  return (
    <Section
      title="Provider keys"
      labelledBy="provider-keys"
      description="Replay re-runs a recorded call on another model with the project's own OpenAI or Anthropic key, so the provider bills the project. Keys are encrypted and never shown again; replays are rate-limited and recorded in the audit log."
    >
      {message && <Notice tone="success">{message}</Notice>}
      {loading ? (
        <SkeletonRows rows={2} label="Loading provider keys" />
      ) : error && !data ? (
        <ErrorState error={error} onRetry={reload} />
      ) : data ? (
        <Table label="Provider keys">
          <thead>
            <tr>
              <th scope="col">Provider</th>
              <th scope="col">Key</th>
              <th scope="col">Set</th>
              {owner && (
                <th scope="col">
                  <span className="visually-hidden">Actions</span>
                </th>
              )}
            </tr>
          </thead>
          <tbody>
            {data.providers.map((provider) => {
              const key = stored(provider);
              return (
                <tr key={provider}>
                  <td className={styles.keyName}>{providerLabel(provider)}</td>
                  <td>{key ? <code className={styles.prefix}>…{key.hint}</code> : <span className="muted">No key</span>}</td>
                  <td>
                    {key ? (
                      <time dateTime={key.updatedAt} title={formatDateTime(key.updatedAt)}>
                        {formatDate(key.updatedAt)}
                      </time>
                    ) : (
                      <span className="muted">–</span>
                    )}
                  </td>
                  {owner && (
                    <td className={styles.actionCell}>
                      <div className={styles.rowActions}>
                        <Button variant="ghost" size="sm" onClick={() => setEditing(provider)} aria-label={key ? `Replace the ${providerLabel(provider)} key` : `Add key for ${providerLabel(provider)}`}>
                          {key ? "Replace" : "Add key"}
                        </Button>
                        {key && (
                          <Button variant="ghost" size="sm" onClick={() => setRemoving(provider)} aria-label={`Remove the ${providerLabel(provider)} key`}>
                            Remove
                          </Button>
                        )}
                      </div>
                    </td>
                  )}
                </tr>
              );
            })}
          </tbody>
        </Table>
      ) : null}
      {!owner && <p className={styles.footnote}>Only owners of the organisation can add, replace or remove these keys.</p>}

      <Dialog
        open={editing !== null}
        onClose={() => setEditing(null)}
        title={editing && stored(editing) ? `Replace the ${providerLabel(editing)} key` : `Add ${editing ? providerLabel(editing) : ""} key`}
        description="Paste a key from the provider's console. Give it access only to the models you want to try: Replay spends from it."
      >
        {editing && (
          <ProviderKeyForm
            projectId={projectId}
            provider={editing}
            replacing={stored(editing) !== undefined}
            onCancel={() => setEditing(null)}
            onSaved={(key) => {
              setMessage(`${providerLabel(key.provider)} key …${key.hint} saved.`);
              setEditing(null);
              reload();
            }}
          />
        )}
      </Dialog>

      <Dialog
        open={removing !== null}
        onClose={() => setRemoving(null)}
        title={`Remove the ${removing ? providerLabel(removing) : ""} key?`}
        description="Pulse deletes its encrypted copy. Replays on this provider stop until an owner adds a key again; the key itself keeps working at the provider until you revoke it there."
      >
        {removing && (
          <RemoveProviderKeyForm
            projectId={projectId}
            provider={removing}
            onCancel={() => setRemoving(null)}
            onRemoved={() => {
              setMessage(`${providerLabel(removing)} key removed.`);
              setRemoving(null);
              reload();
            }}
          />
        )}
      </Dialog>
    </Section>
  );
}

function ProjectSection({ context, owner, onSaved }: { context: ProjectContext; owner: boolean; onSaved: () => void }) {
  const api = useApi();
  const { project } = context;
  const [name, setName] = useState(project.name);
  const [retention, setRetention] = useState(project.retentionDays);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [saved, setSaved] = useState(false);
  const changed = name.trim() !== project.name || retention !== project.retentionDays;

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    setBusy(true);
    setError(null);
    setSaved(false);
    try {
      await api.updateProject(project.id, {
        name: name.trim() !== project.name ? name.trim() : undefined,
        retentionDays: retention !== project.retentionDays ? retention : undefined,
      });
      setSaved(true);
      onSaved();
    } catch (failure) {
      setError(failure);
    } finally {
      setBusy(false);
    }
  }

  const nameError = fieldError(error, "name");
  const retentionError = fieldError(error, "retentionDays");
  return (
    <Section
      title="Project"
      labelledBy="project-title"
      description={owner ? undefined : "Only owners of the organisation can change these settings."}
    >
      <FormStack onSubmit={submit}>
        <TextField
          label="Name"
          name="name"
          value={name}
          onChange={(event) => {
            setName(event.target.value);
            setSaved(false);
          }}
          error={nameError}
          maxLength={100}
          disabled={!owner}
          required
        />
        <SelectField
          label="Keep traces for"
          name="retentionDays"
          value={retention}
          onChange={(event) => {
            setRetention(Number(event.target.value));
            setSaved(false);
          }}
          hint="A change applies to traces received from now on."
          error={retentionError}
          disabled={!owner}
        >
          {RETENTION_DAYS.map((days) => (
            <option key={days} value={days}>
              {days === 1 ? "1 day" : `${days} days`}
            </option>
          ))}
        </SelectField>
        <dl className={styles.facts}>
          <div>
            <dt>Slug</dt>
            <dd>
              <code>{project.slug}</code>
            </dd>
          </div>
          <div>
            <dt>Project id</dt>
            <dd className={styles.idRow}>
              <code>{project.id}</code>
              <CopyButton text={project.id} label="Copy id" />
            </dd>
          </div>
        </dl>
        {error !== null && !nameError && !retentionError && <Notice tone="error">{errorMessage(error)}</Notice>}
        {saved && <Notice tone="success">Project saved.</Notice>}
        {owner && (
          <div>
            <Button type="submit" variant="primary" busy={busy} disabled={!changed || name.trim() === ""}>
              Save changes
            </Button>
          </div>
        )}
      </FormStack>
    </Section>
  );
}

function DeleteProjectForm({ context, onCancel }: { context: ProjectContext; onCancel: () => void }) {
  const api = useApi();
  const { reload } = useMe();
  const router = useRouter();
  const { project, organization } = context;
  const [typed, setTyped] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const matches = typed === project.slug;

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!matches) {
      return;
    }

    setBusy(true);
    setError(null);
    try {
      await api.deleteProject(project.id, typed);
      // The organisation's page lists what is left; its audit log shows the deletion first.
      router.replace(`/organizations/${organization.id}`);
      reload();
    } catch (failure) {
      setError(failure);
      setBusy(false);
    }
  }

  const confirmError = fieldError(error, "confirm");
  return (
    <FormStack onSubmit={submit}>
      <TextField
        label={`Type ${project.slug} to confirm`}
        name="confirm"
        value={typed}
        onChange={(event) => setTyped(event.target.value)}
        error={confirmError}
        autoComplete="off"
        autoCapitalize="none"
        spellCheck={false}
        mono
        required
      />
      {error !== null && !confirmError && <Notice tone="error">{errorMessage(error)}</Notice>}
      <DialogActions>
        <Button onClick={onCancel}>Cancel</Button>
        <Button type="submit" variant="danger" busy={busy} disabled={!matches}>
          Delete project
        </Button>
      </DialogActions>
    </FormStack>
  );
}

function DeleteProjectSection({ context }: { context: ProjectContext }) {
  const [open, setOpen] = useState(false);
  const { project } = context;

  return (
    <Section
      title="Delete this project"
      labelledBy="delete-title"
      description="Removes the project and everything in it, for good."
      actions={
        <Button variant="danger" onClick={() => setOpen(true)}>
          Delete project
        </Button>
      }
    >
      <p className={styles.dangerNote}>
        Its keys stop working at once, its budget, alert rules and provider keys go with it, and its traces are removed
        within minutes. To keep the traces, <Link href={`/projects/${project.id}/traces`}>export them from Traces</Link>{" "}
        first. The audit log keeps its record of the project.
      </p>
      <Dialog
        open={open}
        onClose={() => setOpen(false)}
        title={`Delete “${project.name}”?`}
        description="This cannot be undone. Apps still sending with its keys will be refused."
      >
        <DeleteProjectForm context={context} onCancel={() => setOpen(false)} />
      </Dialog>
    </Section>
  );
}

export default function ProjectSettingsPage() {
  const { reload } = useMe();
  const context = useCurrentProject();

  if (!context) {
    return <NotFoundState what="project" />;
  }

  const owner = context.organization.role === "owner";
  return (
    <>
      <PageHeader title="Project settings" description={`${context.project.name}, in ${context.organization.name}.`} />
      <KeysSection projectId={context.project.id} owner={owner} />
      <ProviderKeysSection projectId={context.project.id} owner={owner} />
      <FailedBatchesSection projectId={context.project.id} owner={owner} />
      <ProjectSection key={context.project.id} context={context} owner={owner} onSaved={reload} />
      {owner && <DeleteProjectSection key={`delete-${context.project.id}`} context={context} />}
      <p className={styles.auditNote}>
        Creating and revoking keys, setting provider keys, running replays, retrying and deleting failed batches, changing
        these settings and deleting the project are recorded in the{" "}
        <Link href={`/organizations/${context.organization.id}#audit`}>audit log of {context.organization.name}</Link>, where
        anyone in the organisation can verify that nothing was changed or removed since.
      </p>
    </>
  );
}
