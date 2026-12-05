/**
 * Which build this is. `npm run build:demo` makes the static demo
 * (docs/decisions/0021-static-demo.md); next.config.ts sets both values at
 * build time, so the real dashboard's bundles hold plain constants.
 */

/** True in the static demo, which answers from the simulator instead of an API. */
export const DEMO = process.env.NEXT_PUBLIC_DEMO === "1";

/** Where the build is served from, such as `/pulse` on GitHub Pages; empty for the real dashboard. */
export const BASE_PATH = process.env.NEXT_PUBLIC_BASE_PATH ?? "";

/**
 * A path for `window.open` and other plain URLs. Next.js adds the base path to
 * its own links and navigation, but not to these.
 */
export function withBasePath(href: string): string {
  return href.startsWith("/") ? `${BASE_PATH}${href}` : href;
}

/** The project's home on GitHub, for "run it yourself" links. */
export const REPOSITORY_URL = "https://github.com/Heek1/pulse";

/** Where "go to your projects" leads: the dashboard's home, or in the demo its one project (the demo's home is the front page). */
export const PROJECTS_HREF = DEMO ? "/projects/demo/traces" : "/";
