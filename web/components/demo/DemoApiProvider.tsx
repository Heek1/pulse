"use client";

import { useState, type ReactNode } from "react";
import { ApiProvider } from "@/components/providers/ApiProvider";
import { KnownMeProvider } from "@/components/providers/MeProvider";
import { createDemoApi, DEMO_ME } from "@/lib/demo/demoApi";

/**
 * The dashboard API of the static demo, created in the browser (app/layout.demo.tsx).
 * The visitor is known up front, so pages are built as HTML with their header
 * and frame, and only their data waits for the scripts.
 */
export function DemoApiProvider({ children }: { children: ReactNode }) {
  const [api] = useState(() => createDemoApi());
  return (
    <ApiProvider api={api}>
      <KnownMeProvider me={DEMO_ME}>{children}</KnownMeProvider>
    </ApiProvider>
  );
}
