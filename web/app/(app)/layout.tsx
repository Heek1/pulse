"use client";

import type { ReactNode } from "react";
import { MeProvider } from "@/components/providers/MeProvider";
import { AppShell, ShellSkeleton } from "@/components/shell/AppShell";

/** Every page that needs a signed-in user. */
export default function SignedInLayout({ children }: { children: ReactNode }) {
  return (
    <MeProvider fallback={<ShellSkeleton />}>
      <AppShell>{children}</AppShell>
    </MeProvider>
  );
}
