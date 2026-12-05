"use client";

import Link from "next/link";
import { useParams, useRouter } from "next/navigation";
import { useCallback, useState, type FormEvent } from "react";
import { AuditSection } from "@/components/audit/AuditSection";
import { useApi } from "@/components/providers/ApiProvider";
import { useMe } from "@/components/providers/MeProvider";
import { Avatar } from "@/components/shell/UserMenu";
import { Button } from "@/components/ui/Button";
import { Dialog, DialogActions } from "@/components/ui/Dialog";
import { SelectField, TextField } from "@/components/ui/Field";
import { FormStack, PageHeader, Section, Table } from "@/components/ui/Page";
import { Badge, ErrorState, Notice, NotFoundState, SkeletonRows } from "@/components/ui/States";
import { ApiError, errorMessage } from "@/lib/api/client";
import { RETENTION_DAYS, type Me, type MeOrganization, type Member, type Role } from "@/lib/api/types";
import { formatDate, formatDateTime } from "@/lib/format";
import { useQuery } from "@/lib/useQuery";
import styles from "./organization.module.css";

function fieldError(error: unknown, field: string): string | undefined {
  return error instanceof ApiError ? error.field(field) : undefined;
}

function CreateProjectForm({ organizationId, onCancel }: { organizationId: string; onCancel: () => void }) {
  const api = useApi();
  const { reload } = useMe();
  const router = useRouter();
  const [name, setName] = useState("");
  const [slug, setSlug] = useState("");
  const [retention, setRetention] = useState(30);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const project = await api.createProject(organizationId, {
        name: name.trim(),
        slug: slug.trim() === "" ? undefined : slug.trim(),
        retentionDays: retention,
      });
      reload();
      router.push(`/projects/${project.id}/settings`);
    } catch (failure) {
      setError(failure);
      setBusy(false);
    }
  }

  const nameError = fieldError(error, "name");
  const slugError = error instanceof ApiError && error.code === "slug_taken" ? error.message : fieldError(error, "slug");
  return (
    <FormStack onSubmit={submit}>
      <TextField
        label="Name"
        name="name"
        value={name}
        onChange={(event) => setName(event.target.value)}
        placeholder="Support bot"
        error={nameError}
        maxLength={100}
        autoComplete="off"
        required
        autoFocus
      />
      <TextField
        label="Slug (optional)"
        name="slug"
        value={slug}
        onChange={(event) => setSlug(event.target.value)}
        placeholder="support-bot"
        hint="Lowercase letters, digits and dashes. Made from the name when empty; it never changes later."
        error={slugError}
        maxLength={64}
        autoComplete="off"
        mono
      />
      <SelectField
        label="Keep traces for"
        name="retentionDays"
        value={retention}
        onChange={(event) => setRetention(Number(event.target.value))}
      >
        {RETENTION_DAYS.map((days) => (
          <option key={days} value={days}>
            {days === 1 ? "1 day" : `${days} days`}
          </option>
        ))}
      </SelectField>
      {error !== null && !nameError && !slugError && <Notice tone="error">{errorMessage(error)}</Notice>}
      <DialogActions>
        <Button onClick={onCancel}>Cancel</Button>
        <Button type="submit" variant="primary" busy={busy} disabled={name.trim() === ""}>
          Create project
        </Button>
      </DialogActions>
    </FormStack>
  );
}

function ProjectsSection({ organization }: { organization: MeOrganization }) {
  const [creating, setCreating] = useState(false);
  const owner = organization.role === "owner";

  return (
    <Section
      title="Projects"
      labelledBy="projects-title"
      description="Each project has its own traces, keys and retention."
      actions={
        owner && (
          <Button variant="primary" onClick={() => setCreating(true)}>
            New project
          </Button>
        )
      }
    >
      {organization.projects.length > 0 ? (
        <ul className={styles.projects}>
          {organization.projects.map((project) => (
            <li key={project.id} className={styles.project}>
              <Link className={styles.projectName} href={`/projects/${project.id}/traces`}>
                {project.name}
              </Link>
              <code className={styles.projectSlug}>{project.slug}</code>
              <span className={styles.projectMeta}>
                Keeps traces for {project.retentionDays === 1 ? "1 day" : `${project.retentionDays} days`}
              </span>
              <Link
                className={styles.projectSettings}
                href={`/projects/${project.id}/settings`}
                aria-label={`Settings of ${project.name}`}
              >
                Settings
              </Link>
            </li>
          ))}
        </ul>
      ) : (
        <p className="muted">No projects yet. {owner ? "Create one to get an API key." : "Ask an owner to create one."}</p>
      )}

      <Dialog open={creating} onClose={() => setCreating(false)} title="New project">
        <CreateProjectForm organizationId={organization.id} onCancel={() => setCreating(false)} />
      </Dialog>
    </Section>
  );
}

function AddMemberForm({
  organizationId,
  onAdded,
  onCancel,
}: {
  organizationId: string;
  onAdded: (member: Member) => void;
  onCancel: () => void;
}) {
  const api = useApi();
  const [login, setLogin] = useState("");
  const [role, setRole] = useState<Role>("member");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    setBusy(true);
    setError(null);
    try {
      onAdded(await api.addMember(organizationId, login.trim().replace(/^@/, ""), role));
    } catch (failure) {
      setError(failure);
      setBusy(false);
    }
  }

  const loginError =
    error instanceof ApiError && (error.code === "user_not_found" || error.code === "already_member")
      ? error.message
      : fieldError(error, "login");
  return (
    <FormStack onSubmit={submit}>
      <TextField
        label="GitHub login"
        name="login"
        value={login}
        onChange={(event) => setLogin(event.target.value)}
        placeholder="octocat"
        hint="They must have signed in to this Pulse server once."
        error={loginError}
        maxLength={40}
        autoComplete="off"
        autoCapitalize="none"
        spellCheck={false}
        required
        autoFocus
        mono
      />
      <SelectField label="Role" name="role" value={role} onChange={(event) => setRole(event.target.value as Role)}>
        <option value="member">Member: sees traces and settings</option>
        <option value="owner">Owner: also manages keys, projects and people</option>
      </SelectField>
      {error !== null && !loginError && <Notice tone="error">{errorMessage(error)}</Notice>}
      <DialogActions>
        <Button onClick={onCancel}>Cancel</Button>
        <Button type="submit" variant="primary" busy={busy} disabled={login.trim() === ""}>
          Add member
        </Button>
      </DialogActions>
    </FormStack>
  );
}

function RemoveMemberForm({
  organizationId,
  member,
  onRemoved,
  onCancel,
  leaving,
}: {
  organizationId: string;
  member: Member;
  onRemoved: () => void;
  onCancel: () => void;
  leaving: boolean;
}) {
  const api = useApi();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);

  async function remove() {
    setBusy(true);
    setError(null);
    try {
      await api.removeMember(organizationId, member.userId);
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
          {leaving ? "Leave organisation" : "Remove member"}
        </Button>
      </DialogActions>
    </>
  );
}

function MembersSection({ organization, me, onChanged }: { organization: MeOrganization; me: Me; onChanged: () => void }) {
  const api = useApi();
  const router = useRouter();
  const { reload: reloadMe } = useMe();
  const load = useCallback((signal: AbortSignal) => api.members(organization.id, signal), [api, organization.id]);
  const { data: members, error, loading, reload } = useQuery(`members:${organization.id}`, load);
  const [adding, setAdding] = useState(false);
  const [removing, setRemoving] = useState<Member | null>(null);
  const [message, setMessage] = useState<{ tone: "success" | "error"; text: string } | null>(null);
  const owner = organization.role === "owner";
  const leaving = removing?.userId === me.user.id;

  async function changeRole(member: Member, role: Role) {
    setMessage(null);
    try {
      await api.changeRole(organization.id, member.userId, role);
      setMessage({ tone: "success", text: `@${member.login} is now ${role === "owner" ? "an owner" : "a member"}.` });
      reload();
      onChanged();
      if (member.userId === me.user.id) {
        reloadMe();
      }
    } catch (failure) {
      setMessage({ tone: "error", text: errorMessage(failure) });
      reload();
    }
  }

  return (
    <Section
      title="Members"
      labelledBy="members-title"
      description="Everyone here sees every project in the organisation. Owners also manage keys, projects and people."
      actions={
        owner && (
          <Button variant="primary" onClick={() => setAdding(true)}>
            Add member
          </Button>
        )
      }
    >
      {message && <Notice tone={message.tone}>{message.text}</Notice>}
      {loading ? (
        <SkeletonRows rows={3} label="Loading members" />
      ) : error && !members ? (
        <ErrorState error={error} onRetry={reload} />
      ) : (
        <Table label="Members">
          <thead>
            <tr>
              <th scope="col">Person</th>
              <th scope="col">Role</th>
              <th scope="col">Joined</th>
              <th scope="col">
                <span className="visually-hidden">Actions</span>
              </th>
            </tr>
          </thead>
          <tbody>
            {(members ?? []).map((member) => {
              const self = member.userId === me.user.id;
              return (
                <tr key={member.userId}>
                  <td>
                    <span className={styles.person}>
                      <Avatar user={member} size={28} />
                      <span className={styles.personNames}>
                        <span className={styles.personName}>
                          {member.name ?? member.login}
                          {self && <span className="muted"> (you)</span>}
                        </span>
                        <span className={styles.personLogin}>@{member.login}</span>
                      </span>
                    </span>
                  </td>
                  <td>
                    {owner ? (
                      <select
                        className={styles.roleSelect}
                        value={member.role}
                        aria-label={`Role of @${member.login}`}
                        onChange={(event) => changeRole(member, event.target.value as Role)}
                      >
                        <option value="owner">Owner</option>
                        <option value="member">Member</option>
                      </select>
                    ) : (
                      <Badge tone={member.role === "owner" ? "live" : "neutral"}>
                        {member.role === "owner" ? "Owner" : "Member"}
                      </Badge>
                    )}
                  </td>
                  <td>
                    <time dateTime={member.joinedAt} title={formatDateTime(member.joinedAt)}>
                      {formatDate(member.joinedAt)}
                    </time>
                  </td>
                  <td className={styles.actionCell}>
                    {(owner || self) && (
                      <Button
                        variant="ghost"
                        size="sm"
                        onClick={() => setRemoving(member)}
                        aria-label={self ? "Leave the organisation" : `Remove @${member.login}`}
                      >
                        {self ? "Leave" : "Remove"}
                      </Button>
                    )}
                  </td>
                </tr>
              );
            })}
          </tbody>
        </Table>
      )}

      <Dialog open={adding} onClose={() => setAdding(false)} title={`Add someone to ${organization.name}`}>
        <AddMemberForm
          organizationId={organization.id}
          onCancel={() => setAdding(false)}
          onAdded={(member) => {
            setAdding(false);
            setMessage({
              tone: "success",
              text: `@${member.login} added as ${member.role === "owner" ? "an owner" : "a member"}.`,
            });
            reload();
            onChanged();
          }}
        />
      </Dialog>

      <Dialog
        open={removing !== null}
        onClose={() => setRemoving(null)}
        title={leaving ? `Leave ${organization.name}?` : "Remove this member?"}
        description={
          removing &&
          (leaving
            ? "You will no longer see its projects. An owner can add you again."
            : `@${removing.login} will no longer see the projects of ${organization.name}.`)
        }
      >
        {removing && (
          <RemoveMemberForm
            organizationId={organization.id}
            member={removing}
            leaving={leaving}
            onCancel={() => setRemoving(null)}
            onRemoved={() => {
              const removed = removing;
              setRemoving(null);
              if (removed.userId === me.user.id) {
                reloadMe();
                router.push("/");
                return;
              }

              setMessage({ tone: "success", text: `@${removed.login} removed.` });
              reload();
              onChanged();
            }}
          />
        )}
      </Dialog>
    </Section>
  );
}

function RenameSection({ organization, onChanged }: { organization: MeOrganization; onChanged: () => void }) {
  const api = useApi();
  const { reload } = useMe();
  const [name, setName] = useState(organization.name);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [saved, setSaved] = useState(false);

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    setBusy(true);
    setError(null);
    setSaved(false);
    try {
      await api.renameOrganization(organization.id, name.trim());
      setSaved(true);
      reload();
      onChanged();
    } catch (failure) {
      setError(failure);
    } finally {
      setBusy(false);
    }
  }

  const nameError = fieldError(error, "name");
  return (
    <Section title="Organisation" labelledBy="organization-title">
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
          required
        />
        {error !== null && !nameError && <Notice tone="error">{errorMessage(error)}</Notice>}
        {saved && <Notice tone="success">Organisation renamed.</Notice>}
        <div>
          <Button
            type="submit"
            variant="primary"
            busy={busy}
            disabled={name.trim() === "" || name.trim() === organization.name}
          >
            Rename
          </Button>
        </div>
      </FormStack>
    </Section>
  );
}

export default function OrganizationPage() {
  const { organizationId } = useParams<{ organizationId: string }>();
  const { me } = useMe();
  // Changes made on this page, so the audit log shows them without a reload.
  const [changes, setChanges] = useState(0);
  const changed = useCallback(() => setChanges((n) => n + 1), []);
  const organization = me.organizations.find((o) => o.id === organizationId);

  if (!organization) {
    return <NotFoundState what="organisation" />;
  }

  const owner = organization.role === "owner";
  return (
    <>
      <PageHeader
        title={organization.name}
        description={owner ? "You are an owner of this organisation." : "You are a member of this organisation."}
      />
      <ProjectsSection organization={organization} />
      <MembersSection organization={organization} me={me} onChanged={changed} />
      {owner && <RenameSection key={organization.id} organization={organization} onChanged={changed} />}
      <AuditSection key={`audit-${organization.id}`} organization={organization} changes={changes} />
    </>
  );
}
