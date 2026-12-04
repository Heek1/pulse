// A stand-in for GitHub's OAuth endpoints, for end-to-end tests and for trying
// the dashboard without registering a GitHub OAuth App. Never expose it: anyone
// who can reach it can sign in as any of its users.
//
//   node web/e2e/fake-github/server.mjs          (listens on :9000)
//
// The browser opens /login/oauth/authorize and picks a user; the API exchanges
// the code at /login/oauth/access_token and reads /user, like with github.com.
import { createServer } from "node:http";

const port = Number(process.env.PORT ?? 9000);
const clientId = process.env.FAKE_GITHUB_CLIENT_ID ?? "fake-client-id";
const clientSecret = process.env.FAKE_GITHUB_CLIENT_SECRET ?? "fake-client-secret";
// Only redirect back to the dashboard, never to an address taken from a request.
const dashboard = new URL(process.env.FAKE_GITHUB_DASHBOARD_URL ?? "http://localhost:3000").origin;

const users = new Map(
  [
    { id: 583231, login: "octocat", name: "The Octocat" },
    { id: 9919, login: "hubot", name: "Hubot" },
    { id: 1024025, login: "monalisa", name: "Mona Lisa" },
  ].map((user) => [user.login, user]),
);

const escape = (text) =>
  String(text).replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);

function send(response, status, body, type = "application/json") {
  response.writeHead(status, {
    "Content-Type": `${type}; charset=utf-8`,
    "Cache-Control": "no-store",
    "Content-Security-Policy": "default-src 'none'; style-src 'unsafe-inline'; form-action 'none'",
  });
  response.end(typeof body === "string" ? body : JSON.stringify(body));
}

async function readBody(request) {
  let body = "";
  for await (const chunk of request) {
    body += chunk;
    if (body.length > 16_384) {
      throw new Error("Body too large");
    }
  }
  return body;
}

function authorize(url, response) {
  const redirect = url.searchParams.get("redirect_uri") ?? "";
  const state = url.searchParams.get("state") ?? "";
  if (
    url.searchParams.get("client_id") !== clientId ||
    !redirect.startsWith(`${dashboard}/`) ||
    !url.searchParams.get("code_challenge")
  ) {
    return send(response, 400, "Unknown client, redirect or missing PKCE challenge.", "text/plain");
  }

  const links = [...users.values()]
    .map((user) => {
      const target = new URL(redirect);
      target.searchParams.set("code", `code-${user.login}`);
      target.searchParams.set("state", state);
      return `<li><a href="${escape(target.href)}">Sign in as ${escape(user.login)}</a> (${escape(user.name)})</li>`;
    })
    .join("");
  send(
    response,
    200,
    `<!doctype html><html lang="en"><meta charset="utf-8"><title>Fake GitHub</title>` +
      `<body style="font:16px system-ui;background:#0d1117;color:#e6edf3;padding:40px">` +
      `<h1>Fake GitHub</h1><p>Test sign-in for Pulse. Choose a user:</p><ul>${links}</ul></body></html>`,
    "text/html",
  );
}

async function token(request, response) {
  const form = new URLSearchParams(await readBody(request));
  const login = form.get("code")?.replace(/^code-/, "");
  const valid =
    form.get("client_id") === clientId &&
    form.get("client_secret") === clientSecret &&
    Boolean(form.get("code_verifier")) &&
    login !== undefined &&
    users.has(login);
  send(response, 200, valid ? { access_token: `token-${login}`, token_type: "bearer", scope: "" } : { error: "bad_verification_code" });
}

function user(request, response) {
  const login = (request.headers.authorization ?? "").replace(/^Bearer token-/, "");
  const found = users.get(login);
  if (!found) {
    return send(response, 401, { message: "Bad credentials" });
  }

  // No avatar: tests must not depend on avatars.githubusercontent.com.
  send(response, 200, { ...found, email: null, site_admin: false, avatar_url: null });
}

createServer(async (request, response) => {
  try {
    const url = new URL(request.url ?? "/", "http://fake-github");
    if (request.method === "GET" && url.pathname === "/login/oauth/authorize") {
      return authorize(url, response);
    }

    if (request.method === "POST" && url.pathname === "/login/oauth/access_token") {
      return await token(request, response);
    }

    if (request.method === "GET" && url.pathname === "/user") {
      return user(request, response);
    }

    if (request.method === "GET" && url.pathname === "/healthz") {
      return send(response, 200, "ok", "text/plain");
    }

    send(response, 404, { message: "Not Found" });
  } catch {
    send(response, 400, { message: "Bad request" });
  }
}).listen(port, () => console.warn(`Fake GitHub on http://localhost:${port}, redirecting to ${dashboard}`));
