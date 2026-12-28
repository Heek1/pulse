import { describe, expect, it, vi } from "vitest";
import { ApiError, createHttpApi, errorMessage, queryString, readExport } from "./client";

type Call = { url: string; method: string; headers: Record<string, string>; body?: string };

/** A fake fetch that records calls and answers from a handler. */
function fakeFetch(handler: (call: Call) => Response) {
  const calls: Call[] = [];
  const fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const call: Call = {
      url: String(input),
      method: init?.method ?? "GET",
      headers: (init?.headers ?? {}) as Record<string, string>,
      body: init?.body as string | undefined,
    };
    calls.push(call);
    return handler(call);
  });
  return { fetch: fetch as unknown as typeof globalThis.fetch, calls };
}

const json = (status: number, body: unknown) =>
  new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });

const problem = (status: number, code: string, detail: string, errors?: Record<string, string[]>) =>
  new Response(JSON.stringify({ status, code, title: "Title", detail, errors }), {
    status,
    headers: { "content-type": "application/problem+json" },
  });

describe("queryString", () => {
  it("skips empty values and repeats arrays", () => {
    expect(queryString({ status: "error", name: "", limit: 50, tag: ["a", "b", ""], user: undefined })).toBe(
      "?status=error&limit=50&tag=a&tag=b",
    );
  });

  it("is empty without values", () => {
    expect(queryString({ at: undefined })).toBe("");
  });

  it("escapes values", () => {
    expect(queryString({ name: "a&b=c %" })).toBe("?name=a%26b%3Dc+%25");
  });
});

describe("createHttpApi", () => {
  it("reads without a CSRF token", async () => {
    const { fetch, calls } = fakeFetch(() => json(200, { user: {}, organizations: [] }));

    await createHttpApi({ fetch }).me();

    expect(calls).toHaveLength(1);
    expect(calls[0]!.url).toBe("/v1/me");
    expect(calls[0]!.headers["X-CSRF-Token"]).toBeUndefined();
  });

  it("fetches the CSRF token once and sends it with every change", async () => {
    const { fetch, calls } = fakeFetch((call) =>
      call.url === "/auth/csrf" ? json(200, { token: "t1" }) : json(201, { id: "k", key: "pk_x" }),
    );
    const api = createHttpApi({ fetch });

    await api.createKey("p1", "production");
    await api.createOrganization("Acme");

    expect(calls.map((c) => `${c.method} ${c.url}`)).toEqual([
      "GET /auth/csrf",
      "POST /v1/projects/p1/keys",
      "POST /v1/organizations",
    ]);
    expect(calls[1]!.headers["X-CSRF-Token"]).toBe("t1");
    expect(calls[2]!.headers["X-CSRF-Token"]).toBe("t1");
    expect(JSON.parse(calls[1]!.body!)).toEqual({ name: "production" });
  });

  it("fetches a new token once when the old one is rejected", async () => {
    let tokens = 0;
    let posts = 0;
    const { fetch, calls } = fakeFetch((call) => {
      if (call.url === "/auth/csrf") {
        tokens++;
        return json(200, { token: `t${tokens}` });
      }

      posts++;
      return posts === 1 ? problem(403, "csrf_rejected", "Rejected") : new Response(null, { status: 204 });
    });

    await createHttpApi({ fetch }).revokeKey("p1", "k1");

    expect(calls.map((c) => c.headers["X-CSRF-Token"] ?? "-")).toEqual(["-", "t1", "-", "t2"]);
  });

  it("gives up after one retry", async () => {
    const { fetch } = fakeFetch((call) =>
      call.url === "/auth/csrf" ? json(200, { token: "t" }) : problem(403, "csrf_rejected", "Rejected"),
    );

    await expect(createHttpApi({ fetch }).signOut()).rejects.toMatchObject({ code: "csrf_rejected" });
  });

  it("reports an ended session", async () => {
    const onUnauthorized = vi.fn();
    const { fetch } = fakeFetch(() => problem(401, "not_signed_in", "Sign in again."));

    await expect(createHttpApi({ fetch, onUnauthorized }).me()).rejects.toMatchObject({ status: 401 });
    expect(onUnauthorized).toHaveBeenCalledOnce();
  });

  it("turns problem documents into errors that name the field", async () => {
    const { fetch } = fakeFetch((call) =>
      call.url === "/auth/csrf"
        ? json(200, { token: "t" })
        : problem(400, "validation_failed", "One or more fields are invalid.", { slug: ["Use lowercase letters."] }),
    );

    const error = await createHttpApi({ fetch })
      .createProject("o1", { name: "Web", slug: "Web" })
      .catch((e: unknown) => e);

    expect(error).toBeInstanceOf(ApiError);
    expect((error as ApiError).code).toBe("validation_failed");
    expect((error as ApiError).field("slug")).toBe("Use lowercase letters.");
    expect((error as ApiError).message).toBe("Use lowercase letters.");
  });

  it("reports responses without a problem document by status", async () => {
    const { fetch } = fakeFetch(() => new Response("Bad gateway", { status: 502 }));

    const error = (await createHttpApi({ fetch }).me().catch((e: unknown) => e)) as ApiError;

    expect(error.code).toBe("http_502");
    expect(error.message).toBe("The request failed (502).");
  });

  it("escapes ids and repeats tags", async () => {
    const { fetch, calls } = fakeFetch(() => json(200, { items: [], nextCursor: null }));

    await createHttpApi({ fetch }).traces("p/1", { status: "error", tags: ["a b", "c"], cursor: "x" });

    expect(calls[0]!.url).toBe("/v1/projects/p%2F1/traces?status=error&cursor=x&tag=a+b&tag=c");
  });

  it("deletes a project with its slug as confirmation", async () => {
    const { fetch, calls } = fakeFetch((call) => (call.url === "/auth/csrf" ? json(200, { token: "t" }) : new Response(null, { status: 204 })));

    await createHttpApi({ fetch }).deleteProject("p/1", "web app");

    expect(calls.map((c) => [c.method, c.url, c.headers["X-CSRF-Token"] ?? "-"])).toEqual([
      ["GET", "/auth/csrf", "-"],
      ["DELETE", "/v1/projects/p%2F1?confirm=web+app", "t"],
    ]);
  });

  it("asks for sorted lists, thresholds and totals", async () => {
    const { fetch, calls } = fakeFetch(() => json(200, {}));
    const api = createHttpApi({ fetch });

    await api.traces("p1", { sort: "slowest", minDurationMs: 2000, minCostUsd: 0.05, limit: 20 });
    await api.traceTotals("p1", { user: "user 42", tags: ["a"] });

    expect(calls.map((c) => c.url)).toEqual([
      "/v1/projects/p1/traces?sort=slowest&minDurationMs=2000&minCostUsd=0.05&limit=20",
      "/v1/projects/p1/traces/summary?user=user+42&tag=a",
    ]);
  });

  it("asks how people rated the answers, and for the rated traces", async () => {
    const { fetch, calls } = fakeFetch(() => json(200, {}));
    const api = createHttpApi({ fetch });

    await api.feedbackMetrics("p/1", { from: "2026-12-06T00:00:00Z", interval: "1d" });
    await api.traces("p1", { feedback: "comment", limit: 5 });

    expect(calls.map((c) => c.url)).toEqual([
      "/v1/projects/p%2F1/metrics/feedback?from=2026-12-06T00%3A00%3A00Z&interval=1d",
      "/v1/projects/p1/traces?feedback=comment&limit=5",
    ]);
  });

  it("lists and totals sessions, and reads one by its ref in the query", async () => {
    const { fetch, calls } = fakeFetch(() => json(200, {}));
    const api = createHttpApi({ fetch });

    await api.sessions("p/1", { status: "error", user: "user 42", sort: "busiest", limit: 50 });
    await api.sessionTotals("p1", { from: "2026-12-06T00:00:00Z" });
    await api.sessionTurns("p1", { session: "chat 1/2", cursor: "abc" });

    expect(calls.map((c) => [c.method, c.url])).toEqual([
      ["GET", "/v1/projects/p%2F1/sessions?status=error&user=user+42&sort=busiest&limit=50"],
      ["GET", "/v1/projects/p1/sessions/summary?from=2026-12-06T00%3A00%3A00Z"],
      ["GET", "/v1/projects/p1/sessions/turns?session=chat+1%2F2&cursor=abc"],
    ]);
  });

  it("reads users and their totals", async () => {
    const { fetch, calls } = fakeFetch(() => json(200, {}));
    const api = createHttpApi({ fetch });

    await api.users("p/1", { status: "error", user: "user 42", sort: "failing", limit: 50 });
    await api.userTotals("p1", { from: "2026-12-06T00:00:00Z" });

    expect(calls.map((c) => [c.method, c.url])).toEqual([
      ["GET", "/v1/projects/p%2F1/users?status=error&user=user+42&sort=failing&limit=50"],
      ["GET", "/v1/projects/p1/users/summary?from=2026-12-06T00%3A00%3A00Z"],
    ]);
  });

  it("reads errors and one of them", async () => {
    const { fetch, calls } = fakeFetch(() => json(200, {}));
    const api = createHttpApi({ fetch });

    await api.errors("p/1", { kind: "tool", model: "gpt-4.1", sort: "newest", limit: 50 });
    await api.error("p1", "10aa3e501b1853315f1dc94dc14929a0", { from: "2026-12-06T00:00:00Z" });

    expect(calls.map((c) => [c.method, c.url])).toEqual([
      ["GET", "/v1/projects/p%2F1/errors?kind=tool&model=gpt-4.1&sort=newest&limit=50"],
      ["GET", "/v1/projects/p1/errors/10aa3e501b1853315f1dc94dc14929a0?from=2026-12-06T00%3A00%3A00Z"],
    ]);
  });

  it("passes the trace start to narrow the lookup", async () => {
    const { fetch, calls } = fakeFetch(() => json(200, {}));
    const api = createHttpApi({ fetch });

    await api.trace("p1", "t1", "2026-12-02T12:00:00Z");
    await api.spanContent("p1", "t1", "s1");

    expect(calls.map((c) => c.url)).toEqual([
      "/v1/projects/p1/traces/t1?at=2026-12-02T12%3A00%3A00Z",
      "/v1/projects/p1/traces/t1/spans/s1",
    ]);
  });

  it("reads the audit log in pages and verifies it without a CSRF token", async () => {
    const { fetch, calls } = fakeFetch(() => json(200, {}));
    const api = createHttpApi({ fetch });

    await api.audit("o/1", {});
    await api.audit("o1", { before: 51, limit: 50 });
    await api.verifyAudit("o1");

    expect(calls.map((c) => [c.method, c.url])).toEqual([
      ["GET", "/v1/organizations/o%2F1/audit"],
      ["GET", "/v1/organizations/o1/audit?before=51&limit=50"],
      ["GET", "/v1/organizations/o1/audit/verify"],
    ]);
  });

  it("lists failed batches in pages, and retries or deletes one or all with the CSRF token", async () => {
    const { fetch, calls } = fakeFetch((call) =>
      call.url === "/auth/csrf"
        ? json(200, { token: "t" })
        : call.method === "DELETE"
          ? new Response(null, { status: 204 })
          : json(call.method === "POST" ? 202 : 200, { retried: 1, remaining: 0 }),
    );
    const api = createHttpApi({ fetch });

    await api.deadLetters("p/1");
    await api.deadLetters("p1", "d/9");
    expect(await api.retryDeadLetters("p1", "d1")).toEqual({ retried: 1, remaining: 0 });
    await api.retryDeadLetters("p1");
    await api.deleteDeadLetters("p1", "d1");
    await api.deleteDeadLetters("p1");

    expect(calls.map((c) => [c.method, c.url, c.headers["X-CSRF-Token"] ?? "-"])).toEqual([
      ["GET", "/v1/projects/p%2F1/dead-letters", "-"],
      ["GET", "/v1/projects/p1/dead-letters?before=d%2F9", "-"],
      ["GET", "/auth/csrf", "-"],
      ["POST", "/v1/projects/p1/dead-letters/d1/retry", "t"],
      ["POST", "/v1/projects/p1/dead-letters/retry", "t"],
      ["DELETE", "/v1/projects/p1/dead-letters/d1", "t"],
      ["DELETE", "/v1/projects/p1/dead-letters", "t"],
    ]);
  });
});

describe("Ask Pulse with a model", () => {
  it("reads who reads questions, and sends a question with the CSRF token", async () => {
    const { fetch, calls } = fakeFetch((call) =>
      call.url === "/auth/csrf" ? json(200, { token: "t1" }) : json(200, { model: "claude-opus-5-5" }),
    );
    const api = createHttpApi({ fetch });

    await api.askStatus();
    await api.ask("p/1", "errors today");

    expect(calls.map((c) => [c.method, c.url])).toEqual([
      ["GET", "/v1/ask"],
      ["GET", "/auth/csrf"],
      ["POST", "/v1/projects/p%2F1/ask"],
    ]);
    expect(calls[2]!.headers["X-CSRF-Token"]).toBe("t1");
    expect(JSON.parse(calls[2]!.body!)).toEqual({ question: "errors today" });
  });
});

describe("Export", () => {
  /** A response whose body arrives in the given pieces, as a stream does. */
  const streamed = (pieces: string[], headers: Record<string, string> = {}) => {
    const encoder = new TextEncoder();
    const body = new ReadableStream<Uint8Array>({
      start(controller) {
        for (const piece of pieces) {
          controller.enqueue(encoder.encode(piece));
        }

        controller.close();
      },
    });
    return new Response(body, { status: 200, headers: { "content-type": "application/x-ndjson", ...headers } });
  };

  it("asks for the list's filters, leaving out prompts only when told to", async () => {
    const { fetch, calls } = fakeFetch(() => streamed([]));
    const api = createHttpApi({ fetch });

    await api.exportTraces("p/1", { from: "2026-12-06T00:00:00Z", status: "error", tags: ["a", "b"], content: true });
    await api.exportTraces("p1", { model: "gpt-5", content: false });

    expect(calls.map((c) => [c.method, c.url])).toEqual([
      ["GET", "/v1/projects/p%2F1/export?from=2026-12-06T00%3A00%3A00Z&status=error&tag=a&tag=b"],
      ["GET", "/v1/projects/p1/export?model=gpt-5&content=false"],
    ]);
  });

  it("counts the traces across pieces and keeps the file name the API gave", async () => {
    const lines = ['{"traceId":"a","spans":[]}\n', '{"traceId":"b",', '"spans":[]}\n{"traceId":"c","spans":[]}\n'];
    const result = await readExport(
      streamed(lines, { "content-disposition": 'attachment; filename="pulse-support-20261206T0000-20261207T0000.jsonl"' }),
    );

    expect(result.traces).toBe(3);
    expect(result.complete).toBe(true);
    expect(result.fileName).toBe("pulse-support-20261206T0000-20261207T0000.jsonl");
    expect(await result.file.text()).toBe(lines.join(""));
    expect(result.file.type).toBe("application/x-ndjson");
  });

  it("notices a file that stopped at the limit", async () => {
    const long = `{"traceId":"a","name":"${"x".repeat(5000)}","spans":[]}\n`;
    const result = await readExport(streamed([long, '{"next":"MjAyNi0xMi0wNlQ"}\n']));

    expect(result).toMatchObject({ traces: 1, complete: false, fileName: "pulse-traces.jsonl" });
  });

  it("reads an empty export as an empty file", async () => {
    const result = await readExport(streamed([]));

    expect(result).toMatchObject({ traces: 0, complete: true });
    expect(result.file.size).toBe(0);
  });

  it("reads a refused export like any other failure", async () => {
    const onUnauthorized = vi.fn();
    const { fetch } = fakeFetch(() => problem(429, "rate_limited", "Too many exports; try again in a minute."));

    await expect(createHttpApi({ fetch, onUnauthorized }).exportTraces("p1", { content: true })).rejects.toMatchObject({
      status: 429,
      code: "rate_limited",
      message: "Too many exports; try again in a minute.",
    });
    expect(onUnauthorized).not.toHaveBeenCalled();
  });
});

describe("errorMessage", () => {
  it("uses the API's message or a plain fallback", () => {
    expect(errorMessage(new ApiError(409, "slug_taken", "Choose another slug."))).toBe("Choose another slug.");
    expect(errorMessage(new TypeError("Failed to fetch"))).toMatch(/could not be reached/);
  });
});
