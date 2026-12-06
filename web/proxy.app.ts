import { NextResponse, type NextRequest } from "next/server";
import {
  SESSION_COOKIES,
  apiOrigin,
  apiTarget,
  contentSecurityPolicy,
  createNonce,
  isApiPath,
  isPublicPage,
  securityHeaders,
  signInPath,
} from "@/lib/security";

/**
 * Runs before every page and API request:
 *
 * - `/auth/*`, `/v1/*` and the live stream's `/hubs/*` (WebSockets included)
 *   go to the Pulse API (PULSE_API_URL, read at run time), so the browser
 *   talks to one origin and the session cookie never leaves it.
 * - Pages other than /sign-in need a session cookie; without one the browser is
 *   sent to sign in. The API still checks the session on every request.
 * - Every page gets a fresh CSP nonce and the security headers.
 */
export function proxy(request: NextRequest) {
  const { pathname, search } = request.nextUrl;
  if (isApiPath(pathname)) {
    return NextResponse.rewrite(apiTarget(apiOrigin(process.env.PULSE_API_URL), pathname, search));
  }

  if (!isPublicPage(pathname) && !SESSION_COOKIES.some((name) => request.cookies.has(name))) {
    return NextResponse.redirect(new URL(signInPath(pathname, search), request.url));
  }

  const https = request.nextUrl.protocol === "https:" || request.headers.get("x-forwarded-proto") === "https";
  const nonce = createNonce();
  const policy = contentSecurityPolicy(nonce, { dev: process.env.NODE_ENV === "development", https });

  // Next.js reads the nonce from the request's policy and puts it on its own scripts.
  const requestHeaders = new Headers(request.headers);
  requestHeaders.set("x-nonce", nonce);
  requestHeaders.set("Content-Security-Policy", policy);

  const response = NextResponse.next({ request: { headers: requestHeaders } });
  response.headers.set("Content-Security-Policy", policy);
  for (const [name, value] of Object.entries(securityHeaders({ https }))) {
    response.headers.set(name, value);
  }

  return response;
}

export const config = {
  // Everything except build assets and the icons in app/.
  matcher: ["/((?!_next/static|_next/image|favicon\\.ico|icon\\.svg|apple-icon\\.png|robots\\.txt).*)"],
};
