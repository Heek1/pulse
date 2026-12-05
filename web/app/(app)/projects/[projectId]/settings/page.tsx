"use client";

import Link from "next/link";
import { useCallback, useState, type FormEvent } from "react";
import { FirstTrace } from "@/components/onboarding/FirstTrace";
import { useApi } from "@/components/providers/ApiProvider";
import { useCurrentProject, useMe, type ProjectContext } from "@/components/providers/MeProvider";
import { Button } from "@/components/ui/Button";
import { CopyButton } from "@/components/ui/Copy";
import { Dialog, DialogActions } from "@/components/ui/Dialog";
import { SelectField, TextField } from "@/components/ui/Field";
import { FormStack, PageHeader, Section, Table } from "@/components/ui/Page";
import { Badge, ErrorState, Notice, NotFoundState, SkeletonRows } from "@/components/ui/States";
import { ApiError, errorMessage } from "@/lib/api/client";
import { RETENTION_DAYS, type ApiKey, type CreatedApiKey } from "@/lib/api/types";
import { formatAgo, formatDate, formatDateTime, plural } from "@/lib/format";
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
      <ProjectSection key={context.project.id} context={context} owner={owner} onSaved={reload} />
      <p className={styles.auditNote}>
        Creating and revoking keys and changing these settings are recorded in the{" "}
        <Link href={`/organizations/${context.organization.id}#audit`}>audit log of {context.organization.name}</Link>, where
        anyone in the organisation can verify that nothing was changed or removed since.
      </p>
    </>
  );
}
