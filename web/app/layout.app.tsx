import type { Metadata, Viewport } from "next";
import { connection } from "next/server";
import type { ReactNode } from "react";
import { ApiProvider } from "@/components/providers/ApiProvider";
import { fontVariables } from "./fonts";
import "./globals.css";

export const metadata: Metadata = {
  title: { default: "Pulse", template: "%s · Pulse" },
  description: "Open-source observability for LLM applications: traces, cost and latency.",
  robots: { index: false, follow: false },
};

export const viewport: Viewport = {
  themeColor: "#121212",
  colorScheme: "dark",
};

export default async function RootLayout({ children }: { children: ReactNode }) {
  // Pages are rendered per request so that each one gets its own CSP nonce (proxy.app.ts).
  await connection();

  return (
    <html lang="en" className={fontVariables}>
      <body>
        <ApiProvider>{children}</ApiProvider>
      </body>
    </html>
  );
}
