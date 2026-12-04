import type { NextConfig } from "next";

const config: NextConfig = {
  // A self-contained server for the container image (web/Dockerfile).
  output: "standalone",
  poweredByHeader: false,
  reactStrictMode: true,
  // The API is reached through proxy.ts, which also sets the security headers,
  // because the Content-Security-Policy needs a fresh nonce for every page.
};

export default config;
