import type { NextConfig } from "next";

/**
 * Two builds come from this app (docs/decisions/0021-static-demo.md):
 *
 * - `npm run build`: the real dashboard, a server behind proxy.app.ts.
 * - `npm run build:demo` (or NEXT_PUBLIC_DEMO=1): a static export that answers
 *   from the simulator in the browser, served from NEXT_PUBLIC_BASE_PATH
 *   (default `/pulse`, for GitHub Pages).
 *
 * Files that belong to one build only are named `*.app.tsx` or `*.demo.tsx`;
 * `pageExtensions` makes the other build ignore them.
 */
const demo = process.env.NEXT_PUBLIC_DEMO === "1" || process.env.npm_lifecycle_event?.endsWith(":demo") === true;
const basePath = demo ? (process.env.NEXT_PUBLIC_BASE_PATH ?? "/pulse") : "";

const config: NextConfig = {
  ...(demo
    ? // Plain files for any static host; `/page/index.html` works without rewrites.
      { output: "export", basePath, trailingSlash: true }
    : // A self-contained server for the container image (web/Dockerfile).
      { output: "standalone" }),
  pageExtensions: demo ? ["demo.tsx", "demo.ts", "tsx", "ts"] : ["app.tsx", "app.ts", "tsx", "ts"],
  // Read by lib/demo/mode.ts; set here so both builds see constants.
  env: { NEXT_PUBLIC_DEMO: demo ? "1" : "", NEXT_PUBLIC_BASE_PATH: basePath },
  poweredByHeader: false,
  reactStrictMode: true,
  // No image optimisation: the dashboard has no photos, and the optimiser's sharp
  // (libvips, LGPL-3.0) is replaced by a stub (stubs/sharp, decision 0018).
  images: { unoptimized: true },
  // The API is reached through proxy.app.ts, which also sets the security headers,
  // because the Content-Security-Policy needs a fresh nonce for every page.
};

export default config;
