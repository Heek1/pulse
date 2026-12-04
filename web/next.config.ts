import type { NextConfig } from "next";

const config: NextConfig = {
  // A self-contained server for the container image (web/Dockerfile).
  output: "standalone",
  poweredByHeader: false,
  reactStrictMode: true,
  // No image optimisation: the dashboard has no photos, and the optimiser's sharp
  // (libvips, LGPL-3.0) is replaced by a stub (stubs/sharp, decision 0018).
  images: { unoptimized: true },
  // The API is reached through proxy.ts, which also sets the security headers,
  // because the Content-Security-Policy needs a fresh nonce for every page.
};

export default config;
