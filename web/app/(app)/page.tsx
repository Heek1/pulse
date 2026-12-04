"use client";

import { useRouter } from "next/navigation";
import { useEffect } from "react";
import { useMe } from "@/components/providers/MeProvider";
import { LAST_PROJECT_KEY } from "@/components/shell/AppShell";
import { SkeletonRows } from "@/components/ui/States";

function lastProjectId(): string | null {
  try {
    return localStorage.getItem(LAST_PROJECT_KEY);
  } catch {
    return null;
  }
}

/** Opens the project the user looked at last, or the first one they have. */
export default function Home() {
  const { me } = useMe();
  const router = useRouter();

  useEffect(() => {
    const projects = me.organizations.flatMap((organization) => organization.projects);
    const last = lastProjectId();
    const project = projects.find((p) => p.id === last) ?? projects[0];
    if (project) {
      router.replace(`/projects/${project.id}/traces`);
    } else if (me.organizations[0]) {
      router.replace(`/organizations/${me.organizations[0].id}`);
    } else {
      router.replace("/organizations/new");
    }
  }, [me, router]);

  return <SkeletonRows rows={6} label="Opening your project" />;
}
