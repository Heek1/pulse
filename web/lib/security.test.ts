import { describe, expect, it } from "vitest";
import {
  apiOrigin,
  apiTarget,
  contentSecurityPolicy,
  createNonce,
  isApiPath,
  isPublicPage,
  safeReturnUrl,
  securityHeaders,
  signInPath,
} from "./security";

describe("isApiPath", () => {
  it.each([
    "/v1",
    "/v1/me",
    "/v1/projects/x/traces",
    "/auth",
    "/auth/github",
    "/auth/github/callback",
    "/auth/csrf",
    "/hubs/live",
    "/hubs/live/negotiate",
  ])("sends %s to the API", (path) => expect(isApiPath(path)).toBe(true));

  it.each(["/", "/sign-in", "/v1x", "/v10/me", "/authors", "/hubsy", "/projects/v1/traces", "/projects/x/hubs/live"])(
    "serves %s itself",
    (path) => expect(isApiPath(path)).toBe(false),
  );
});

describe("isPublicPage", () => {
  it("needs a session everywhere but the sign-in page", () => {
    expect(isPublicPage("/sign-in")).toBe(true);
    expect(isPublicPage("/")).toBe(false);
    expect(isPublicPage("/sign-in/extra")).toBe(false);
    expect(isPublicPage("/projects/a/traces")).toBe(false);
  });
});

describe("apiOrigin", () => {
  it("defaults to the local API", () => {
    expect(apiOrigin(undefined)).toBe("http://localhost:8080");
    expect(apiOrigin(" ")).toBe("http://localhost:8080");
  });

  it("keeps only the origin", () => {
    expect(apiOrigin("http://api:8080/some/path?x=1")).toBe("http://api:8080");
  });

  it("refuses anything but http and https", () => {
    expect(() => apiOrigin("file:///etc/passwd")).toThrow();
    expect(() => apiOrigin("not a url")).toThrow();
  });
});

describe("apiTarget", () => {
  it("keeps the path and query on the API origin", () => {
    expect(apiTarget("http://api:8080", "/v1/projects/p/traces", "?status=error&tag=a").href).toBe(
      "http://api:8080/v1/projects/p/traces?status=error&tag=a",
    );
  });

  it("never leaves the API origin", () => {
    expect(apiTarget("http://api:8080", "//evil.example/v1/me", "").origin).toBe("http://api:8080");
    expect(apiTarget("http://api:8080", "/v1/../../x", "").origin).toBe("http://api:8080");
  });
});

describe("safeReturnUrl", () => {
  it.each(["/", "/projects/p/traces?model=gpt-4.1", "/organizations/o"])("keeps %s", (path) =>
    expect(safeReturnUrl(path)).toBe(path),
  );

  it.each([
    null,
    undefined,
    "",
    "https://evil.example/",
    "//evil.example/",
    "/\\evil.example",
    "javascript:alert(1)",
    "/a\nb",
    "/a\u0000b",
    "projects",
  ])("replaces %j with /", (value) => expect(safeReturnUrl(value)).toBe("/"));
});

describe("signInPath", () => {
  it("remembers where the user was going", () => {
    expect(signInPath("/projects/p/traces", "?status=error")).toBe(
      "/sign-in?returnUrl=%2Fprojects%2Fp%2Ftraces%3Fstatus%3Derror",
    );
  });

  it("omits returnUrl for the root", () => {
    expect(signInPath("/", "")).toBe("/sign-in");
  });
});

describe("createNonce", () => {
  it("is 128 random bits in base64 and differs every time", () => {
    const nonces = new Set(Array.from({ length: 100 }, () => createNonce()));
    expect(nonces.size).toBe(100);
    for (const nonce of nonces) {
      expect(nonce).toMatch(/^[A-Za-z0-9+/]{22}==$/);
    }
  });
});

describe("contentSecurityPolicy", () => {
  const directives = (policy: string) => new Map(policy.split("; ").map((d) => [d.split(" ")[0], d] as const));

  it("allows scripts and styles only with the nonce in production", () => {
    const policy = directives(contentSecurityPolicy("abc", { dev: false, https: true }));

    expect(policy.get("script-src")).toBe("script-src 'self' 'nonce-abc' 'strict-dynamic'");
    expect(policy.get("style-src")).toBe("style-src 'self' 'nonce-abc'");
    expect(policy.get("frame-ancestors")).toBe("frame-ancestors 'none'");
    expect(policy.get("object-src")).toBe("object-src 'none'");
    expect(policy.get("base-uri")).toBe("base-uri 'none'");
    expect(policy.get("connect-src")).toBe("connect-src 'self'");
    expect(policy.has("upgrade-insecure-requests")).toBe(true);
    expect([...policy.values()].join(" ")).not.toContain("unsafe-eval");
  });

  it("relaxes only what the development server needs", () => {
    const policy = directives(contentSecurityPolicy("abc", { dev: true, https: false }));

    expect(policy.get("script-src")).toContain("'unsafe-eval'");
    expect(policy.get("style-src")).toBe("style-src 'self' 'unsafe-inline'");
    expect(policy.has("upgrade-insecure-requests")).toBe(false);
  });
});

describe("securityHeaders", () => {
  it("sets HSTS only over https", () => {
    expect(securityHeaders({ https: true })["Strict-Transport-Security"]).toBeDefined();
    expect(securityHeaders({ https: false })["Strict-Transport-Security"]).toBeUndefined();
  });

  it("denies framing and sniffing and sends no referrer", () => {
    const headers = securityHeaders({ https: false });

    expect(headers["X-Frame-Options"]).toBe("DENY");
    expect(headers["X-Content-Type-Options"]).toBe("nosniff");
    expect(headers["Referrer-Policy"]).toBe("no-referrer");
  });
});
