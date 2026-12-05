import { defineConfig, devices } from "@playwright/test";

/**
 * End-to-end tests run against a whole stack: the dashboard, the API and the
 * worker, with the fake GitHub for sign-in (deploy/docker-compose.fake-github.yml).
 *
 *   PULSE_E2E_BASE_URL   the dashboard, default http://localhost:3000
 *   PULSE_E2E_CHANNEL    an installed browser to use instead of Playwright's
 *                        Chromium, such as "chrome" or "msedge"
 */
const baseURL = process.env.PULSE_E2E_BASE_URL ?? "http://localhost:3000";
const ci = process.env.CI !== undefined;

export default defineConfig({
  testDir: "./e2e",
  testMatch: "**/*.spec.ts",
  // One stack, one user: the journeys share it, so they run one at a time.
  workers: 1,
  fullyParallel: false,
  forbidOnly: ci,
  retries: ci ? 1 : 0,
  timeout: 90_000,
  expect: { timeout: 15_000 },
  outputDir: "test-results",
  reporter: ci ? [["list"], ["html", { open: "never", outputFolder: "playwright-report" }]] : "list",
  use: {
    baseURL,
    trace: "retain-on-failure",
    screenshot: "only-on-failure",
  },
  projects: [
    {
      name: "chromium",
      use: { ...devices["Desktop Chrome"], channel: process.env.PULSE_E2E_CHANNEL || undefined },
    },
  ],
});
