"use client";

import { useParams } from "next/navigation";
import { createContext, useCallback, useContext, useMemo, type ReactNode } from "react";
import { ErrorState } from "@/components/ui/States";
import type { Me, MeOrganization, MeProject } from "@/lib/api/types";
import { useQuery } from "@/lib/useQuery";
import { useApi } from "./ApiProvider";

interface MeValue {
  me: Me;
  /** Loads the user's organisations and projects again, after a change. */
  reload: () => void;
}

const MeContext = createContext<MeValue | null>(null);
const KnownMeContext = createContext<Me | null>(null);

/**
 * Supplies the signed-in user up front, so `MeProvider` renders its pages at
 * once instead of loading them. The static demo knows its visitor at build
 * time, which lets every page be built as HTML (components/demo/DemoApiProvider.tsx).
 */
export function KnownMeProvider({ me, children }: { me: Me; children: ReactNode }) {
  return <KnownMeContext.Provider value={me}>{children}</KnownMeContext.Provider>;
}

/**
 * Loads the signed-in user with their organisations and projects once, and
 * shows `fallback` until they arrive (unless `KnownMeProvider` supplied them). An ended session is handled by the API
 * client, which sends the browser to sign in.
 */
export function MeProvider({ children, fallback }: { children: ReactNode; fallback: ReactNode }) {
  const api = useApi();
  const known = useContext(KnownMeContext);
  const load = useCallback((signal: AbortSignal) => api.me(signal), [api]);
  const { data, error, reload } = useQuery(known ? null : "me", load);
  const me = known ?? data;
  const value = useMemo(() => (me ? { me, reload } : null), [me, reload]);

  if (value) {
    return <MeContext.Provider value={value}>{children}</MeContext.Provider>;
  }

  if (error) {
    return <ErrorState error={error} onRetry={reload} />;
  }

  return fallback;
}

export function useMe(): MeValue {
  const value = useContext(MeContext);
  if (value === null) {
    throw new Error("useMe must be used inside <MeProvider>.");
  }

  return value;
}

export interface ProjectContext {
  organization: MeOrganization;
  project: MeProject;
}

/** Finds a project, and its organisation, among the user's own. */
export function findProject(me: Me, projectId: string | undefined): ProjectContext | null {
  for (const organization of me.organizations) {
    const project = organization.projects.find((p) => p.id === projectId);
    if (project) {
      return { organization, project };
    }
  }

  return null;
}

/** The project named in the page's address, if the user is a member of its organisation. */
export function useCurrentProject(): ProjectContext | null {
  const { me } = useMe();
  const { projectId } = useParams<{ projectId?: string }>();
  return findProject(me, projectId);
}
