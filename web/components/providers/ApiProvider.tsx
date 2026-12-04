"use client";

import { createContext, useContext, useState, type ReactNode } from "react";
import { createHttpApi } from "@/lib/api/client";
import type { PulseApi } from "@/lib/api/source";
import { signInPath } from "@/lib/security";

const ApiContext = createContext<PulseApi | null>(null);

/** Sends the browser to sign in again, back to this page afterwards. */
function signInAgain() {
  if (window.location.pathname !== "/sign-in") {
    window.location.assign(signInPath(window.location.pathname, window.location.search));
  }
}

/** Provides the dashboard API to every client component. */
export function ApiProvider({ children, api }: { children: ReactNode; api?: PulseApi }) {
  const [value] = useState(() => api ?? createHttpApi({ onUnauthorized: signInAgain }));
  return <ApiContext.Provider value={value}>{children}</ApiContext.Provider>;
}

export function useApi(): PulseApi {
  const api = useContext(ApiContext);
  if (api === null) {
    throw new Error("useApi must be used inside <ApiProvider>.");
  }

  return api;
}
