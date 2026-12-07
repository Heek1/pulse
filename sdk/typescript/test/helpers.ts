import { gunzipSync } from "node:zlib";
import type { WireSpan } from "../src/span.js";

export interface Request {
  url: string;
  headers: Record<string, string>;
  spans: WireSpan[];
}

type Answer = number | Error | { status: number; headers?: Record<string, string> };

/** A fetch that records every request and gives the answers in turn (the last one repeats). */
export function fakeFetch(...answers: Answer[]) {
  const requests: Request[] = [];
  const queue = answers.length === 0 ? [202] : answers;
  const fetch: typeof globalThis.fetch = async (input, init) => {
    const body = init?.body as Uint8Array;
    requests.push({
      url: String(input),
      headers: init?.headers as Record<string, string>,
      spans: (JSON.parse(gunzipSync(body).toString("utf8")) as { spans: WireSpan[] }).spans,
    });
    const answer = queue[Math.min(requests.length - 1, queue.length - 1)]!;
    if (answer instanceof Error) {
      throw answer;
    }

    const { status, headers = {} } = typeof answer === "number" ? { status: answer } : answer;
    return new Response("{}", { status, headers });
  };
  return { fetch, requests, spans: () => requests.flatMap((request) => request.spans) };
}

/** Collects the SDK's warnings instead of printing them. */
export function captureLog() {
  const warnings: string[] = [];
  return { logger: { warn: (message: string) => void warnings.push(message) }, warnings };
}
