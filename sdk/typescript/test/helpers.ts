import { gunzipSync } from "node:zlib";
import type { WireFeedback } from "../src/feedback.js";
import type { WireSpan } from "../src/span.js";

export interface FeedbackRequest {
  url: string;
  headers: Record<string, string>;
  body: WireFeedback;
}

export interface Request {
  url: string;
  headers: Record<string, string>;
  spans: WireSpan[];
}

type Answer = number | Error | { status: number; headers?: Record<string, string> };

/** What the fake answers to `GET /v1/guard`: a status and a JSON body, or an error to throw. */
export type GuardAnswer = Error | { status: number; body?: unknown };

/**
 * A fetch that records every span request and gives the answers in turn (the last
 * one repeats). Budget Guard requests are recorded apart and get `guard.answer`,
 * by default a project without a budget. Users' feedback is recorded apart too and
 * takes its answers from `feedback.answers`, 204 once they run out.
 */
export function fakeFetch(...answers: Answer[]) {
  const requests: Request[] = [];
  const guard: { answer: GuardAnswer; requests: Array<{ url: string; headers: Record<string, string> }> } = {
    answer: { status: 200, body: { active: false } },
    requests: [],
  };
  const feedback: { answers: Answer[]; requests: FeedbackRequest[] } = { answers: [], requests: [] };
  const queue = answers.length === 0 ? [202] : answers;
  const fetch: typeof globalThis.fetch = async (input, init) => {
    if (String(input).endsWith("/v1/guard")) {
      guard.requests.push({ url: String(input), headers: init?.headers as Record<string, string> });
      const answer = guard.answer;
      if (answer instanceof Error) {
        throw answer;
      }

      return new Response(JSON.stringify(answer.body ?? {}), { status: answer.status });
    }

    const url = String(input);
    const headers = init?.headers as Record<string, string>;
    const body: unknown = JSON.parse(gunzipSync(init?.body as Uint8Array).toString("utf8"));
    if (url.endsWith("/v1/feedback")) {
      feedback.requests.push({ url, headers, body: body as WireFeedback });
      return respond(feedback.answers.shift() ?? 204);
    }

    requests.push({ url, headers, spans: (body as { spans: WireSpan[] }).spans });
    return respond(queue[Math.min(requests.length - 1, queue.length - 1)]!);
  };
  return { fetch, requests, guard, feedback, spans: () => requests.flatMap((request) => request.spans) };
}

function respond(answer: Answer): Response {
  if (answer instanceof Error) {
    throw answer;
  }

  const { status, headers = {} } = typeof answer === "number" ? { status: answer } : answer;
  return new Response(status === 204 ? null : "{}", { status, headers });
}

/** Collects the SDK's warnings instead of printing them. */
export function captureLog() {
  const warnings: string[] = [];
  return { logger: { warn: (message: string) => void warnings.push(message) }, warnings };
}
