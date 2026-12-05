"use client";

import { useState, type ReactNode } from "react";
import { ApiProvider } from "@/components/providers/ApiProvider";
import { createDemoApi } from "@/lib/demo/demoApi";

/** The dashboard API of the static demo, created in the browser (app/layout.demo.tsx). */
export function DemoApiProvider({ children }: { children: ReactNode }) {
  const [api] = useState(() => createDemoApi());
  return <ApiProvider api={api}>{children}</ApiProvider>;
}
