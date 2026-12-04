"use client";

import { useRouter } from "next/navigation";
import { useState, type FormEvent } from "react";
import { useApi } from "@/components/providers/ApiProvider";
import { useMe } from "@/components/providers/MeProvider";
import { Button } from "@/components/ui/Button";
import { TextField } from "@/components/ui/Field";
import { FormStack, PageHeader } from "@/components/ui/Page";
import { Notice } from "@/components/ui/States";
import { ApiError, errorMessage } from "@/lib/api/client";

export default function NewOrganizationPage() {
  const api = useApi();
  const { reload } = useMe();
  const router = useRouter();
  const [name, setName] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const organization = await api.createOrganization(name.trim());
      reload();
      router.push(`/organizations/${organization.id}`);
    } catch (failure) {
      setError(failure);
      setBusy(false);
    }
  }

  const nameError = error instanceof ApiError ? error.field("name") : undefined;
  return (
    <>
      <PageHeader
        title="New organisation"
        description="An organisation holds projects and the people who can see them. You will be its owner."
      />
      <FormStack onSubmit={submit}>
        <TextField
          label="Name"
          name="name"
          value={name}
          onChange={(event) => setName(event.target.value)}
          placeholder="Acme"
          error={nameError}
          maxLength={100}
          autoComplete="organization"
          required
          autoFocus
        />
        {error !== null && !nameError && <Notice tone="error">{errorMessage(error)}</Notice>}
        <div>
          <Button type="submit" variant="primary" busy={busy} disabled={name.trim() === ""}>
            Create organisation
          </Button>
        </div>
      </FormStack>
    </>
  );
}
