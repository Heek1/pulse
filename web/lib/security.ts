/**
 * Security rules of the dashboard's server: which requests go to the API, which
 * pages need a session, and the headers every page carries. proxy.app.ts applies
 * them; they live here so that they can be unit-tested.
 */

/** Session cookie names set by the API (docs/api/dashboard.md, "Sessions and cookies"). */
export const SESSION_COOKIES = ["__Host-pulse-session", "pulse-session"] as const;

/** Pages anyone may open without a session. */
const PUBLIC_PAGES = new Set(["/sign-in"]);

/** The first path segments the API serves: the dashboard API, sign-in and the CSRF token, and the live stream. */
const API_ROOTS = ["/v1", "/auth", "/hubs"] as const;

/** Paths served by the API rather than by the dashboard. */
export function isApiPath(pathname: string): boolean {
  return API_ROOTS.some((root) => pathname === root || pathname.startsWith(`${root}/`));
}

export function isPublicPage(pathname: string): boolean {
  return PUBLIC_PAGES.has(pathname);
}

/**
 * The API's origin from PULSE_API_URL (default http://localhost:8080). Only the
 * origin is used, so a path or query in the setting cannot redirect requests.
 */
export function apiOrigin(value: string | undefined): string {
  const url = new URL(value && value.trim() !== "" ? value : "http://localhost:8080");
  if (url.protocol !== "http:" && url.protocol !== "https:") {
    throw new Error("PULSE_API_URL must be an http:// or https:// URL");
  }

  return url.origin;
}

/**
 * Where a request for an API path goes. The path is assigned, never resolved
 * against the origin, so no request path can name another host.
 */
export function apiTarget(origin: string, pathname: string, search: string): URL {
  const target = new URL(origin);
  target.pathname = pathname;
  target.search = search;
  return target;
}

/**
 * A path on the dashboard to return to after signing in, or "/" when the value
 * is anything else: the same rule the API applies to returnUrl.
 */
export function safeReturnUrl(value: string | null | undefined): string {
  if (!value || !value.startsWith("/") || value.startsWith("//") || value.includes("\\")) {
    return "/";
  }

  return /[\u0000-\u001f\u007f]/.test(value) ? "/" : value;
}

/** The sign-in page, remembering where the user was going. */
export function signInPath(pathname: string, search: string): string {
  const returnUrl = safeReturnUrl(pathname + search);
  return returnUrl === "/" ? "/sign-in" : `/sign-in?returnUrl=${encodeURIComponent(returnUrl)}`;
}

/** A fresh nonce for one response: 128 random bits, base64. */
export function createNonce(): string {
  const bytes = new Uint8Array(16);
  crypto.getRandomValues(bytes);
  return btoa(String.fromCharCode(...bytes));
}

export interface PolicyOptions {
  /** Development servers need eval and inline styles for fast refresh. */
  dev: boolean;
  /** Served over https: upgrade any http sub-resource. */
  https: boolean;
}

/**
 * The page Content-Security-Policy: scripts only with this response's nonce,
 * everything else from the dashboard itself, GitHub avatars as the only
 * outside images, and no framing.
 */
export function contentSecurityPolicy(nonce: string, { dev, https }: PolicyOptions): string {
  const directives = [
    "default-src 'self'",
    `script-src 'self' 'nonce-${nonce}' 'strict-dynamic'${dev ? " 'unsafe-eval'" : ""}`,
    // Development injects <style> elements without a nonce; a nonce would disable 'unsafe-inline'.
    dev ? "style-src 'self' 'unsafe-inline'" : `style-src 'self' 'nonce-${nonce}'`,
    // Positions in charts and the waterfall are set with style attributes.
    "style-src-attr 'unsafe-inline'",
    "img-src 'self' data: blob: https://avatars.githubusercontent.com",
    "font-src 'self'",
    "connect-src 'self'",
    "object-src 'none'",
    "base-uri 'none'",
    "form-action 'self'",
    "frame-ancestors 'none'",
    "manifest-src 'self'",
    "worker-src 'self'",
  ];
  if (https) {
    directives.push("upgrade-insecure-requests");
  }

  return directives.join("; ");
}

/** Headers for every page besides the Content-Security-Policy. */
export function securityHeaders({ https }: Pick<PolicyOptions, "https">): Record<string, string> {
  const headers: Record<string, string> = {
    "X-Content-Type-Options": "nosniff",
    "X-Frame-Options": "DENY",
    // Trace and project ids stay on the dashboard.
    "Referrer-Policy": "no-referrer",
    "Permissions-Policy": "camera=(), microphone=(), geolocation=(), payment=(), usb=(), browsing-topics=()",
    "Cross-Origin-Opener-Policy": "same-origin",
  };
  if (https) {
    headers["Strict-Transport-Security"] = "max-age=63072000; includeSubDomains";
  }

  return headers;
}
