import type { Metadata, Viewport } from "next";
import type { ReactNode } from "react";
import { DemoApiProvider } from "@/components/demo/DemoApiProvider";
import { fontVariables } from "./fonts";
import "./globals.css";

const DESCRIPTION =
  "Pulse is open-source observability for LLM applications: traces of every agent step, cost and latency per model, and personal data masked before it leaves your app. Try the live demo.";

export const metadata: Metadata = {
  metadataBase: new URL("https://heek1.github.io/pulse/"),
  title: { default: "Pulse — open-source LLM observability", template: "%s · Pulse demo" },
  description: DESCRIPTION,
  robots: { index: true, follow: true },
  openGraph: { type: "website", siteName: "Pulse", title: "Pulse — open-source LLM observability", description: DESCRIPTION },
};

export const viewport: Viewport = {
  themeColor: "#121212",
  colorScheme: "dark",
};

/** The static demo (docs/decisions/0021-static-demo.md): every page is built once and reads from the simulator. */
export default function DemoRootLayout({ children }: { children: ReactNode }) {
  return (
    <html lang="en" className={fontVariables}>
      <body>
        <DemoApiProvider>{children}</DemoApiProvider>
      </body>
    </html>
  );
}
