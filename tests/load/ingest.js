// Load test of Pulse's ingest path: POST /v1/spans at a fixed rate
// (docs/LOAD-TEST.md, docs/decisions/0036). Run it with tests/load/run.sh,
// which starts an isolated stack, creates a key and checks that the worker
// stored every span the API accepted.
//
// Settings, from the environment:
//   PULSE_URL       the API (default http://api:8080, inside the load stack)
//   PULSE_API_KEY   an ingest key for the project the spans go to (required)
//   RATE            batches per second (default 200)
//   DURATION        how long to send them (default 60s)
//   SPANS           spans per batch, in traces of five (default 50)
//   WARMUP          seconds at a fifth of the rate before measuring (default 10)

import http from "k6/http";
import { check } from "k6";
import { Counter } from "k6/metrics";

const url = `${__ENV.PULSE_URL || "http://api:8080"}/v1/spans`;
const key = __ENV.PULSE_API_KEY;
const rate = Number(__ENV.RATE || 200);
const duration = __ENV.DURATION || "60s";
const spansPerBatch = Number(__ENV.SPANS || 50);
const warmup = Number(__ENV.WARMUP || 10);

if (!key) {
  throw new Error("Set PULSE_API_KEY to an ingest key (tests/load/run.sh creates one).");
}
if (spansPerBatch % 5 !== 0 || spansPerBatch < 5 || spansPerBatch > 500) {
  throw new Error("SPANS must be a multiple of 5 between 5 and 500.");
}

const accepted = new Counter("spans_accepted");
const refused = new Counter("batches_refused");

export const options = {
  scenarios: {
    // A gentle start, so the first measured second is not the JIT warming up.
    warmup: {
      executor: "constant-arrival-rate",
      rate: Math.max(1, Math.round(rate / 5)),
      timeUnit: "1s",
      duration: `${warmup}s`,
      preAllocatedVUs: 20,
      maxVUs: 200,
      tags: { phase: "warmup" },
    },
    ingest: {
      executor: "constant-arrival-rate",
      rate,
      timeUnit: "1s",
      duration,
      startTime: `${warmup}s`,
      preAllocatedVUs: Math.max(20, Math.ceil(rate / 10)),
      maxVUs: Math.max(200, rate * 2),
      tags: { phase: "ingest" },
    },
  },
  // The targets in docs/ARCHITECTURE.md: the API answers without touching
  // PostgreSQL, so p99 stays under 20 ms, and accepted data is never refused.
  thresholds: {
    "http_req_duration{phase:ingest}": ["p(95)<10", "p(99)<20"],
    "http_req_failed{phase:ingest}": ["rate<0.001"],
  },
  summaryTrendStats: ["avg", "min", "med", "p(90)", "p(95)", "p(99)", "max"],
};

const MODELS = [
  ["openai", "gpt-4.1-mini", 1_200, 300],
  ["anthropic", "claude-haiku-5-5", 900, 250],
  ["openai", "gpt-4.1", 2_000, 600],
  ["anthropic", "claude-sonnet-5-5", 1_600, 500],
  ["google", "gemini-2.5-flash", 1_000, 400],
];

const HEX = "0123456789abcdef";

function hex(length) {
  let out = "";
  for (let i = 0; i < length; i++) {
    out += HEX[(Math.random() * 16) | 0];
  }
  return out;
}

/** One request of a support assistant: a chain with retrieval, two model calls and a tool. */
function trace(now) {
  const traceId = hex(32);
  const root = hex(16);
  const [provider, model, inputTokens, outputTokens] = MODELS[(Math.random() * MODELS.length) | 0];
  const end = now;
  const start = end - 1_500 - Math.round(Math.random() * 1_000);
  const at = (ms) => new Date(ms).toISOString();
  const failed = Math.random() < 0.02;
  const child = (kind, name, from, to, extra) => ({
    traceId,
    spanId: hex(16),
    parentSpanId: root,
    kind,
    name,
    startedAt: at(from),
    endedAt: at(to),
    status: "ok",
    ...extra,
  });
  const llm = {
    provider,
    model,
    inputTokens,
    outputTokens,
    input: { messages: [{ role: "user", content: "Where is my order? It was due on Monday." }] },
    output: { content: "Your order left the warehouse yesterday and arrives on Thursday." },
    attributes: { "pulse.privacy.email": 1 },
  };

  return [
    {
      traceId,
      spanId: root,
      kind: "chain",
      name: "answer_ticket",
      startedAt: at(start),
      endedAt: at(end),
      status: failed ? "error" : "ok",
      ...(failed ? { errorMessage: "TimeoutError: the order service did not answer in time." } : {}),
      trace: { name: "answer_ticket", userRef: `user-${(Math.random() * 500) | 0}`, sessionRef: `session-${hex(6)}`, tags: ["load"] },
    },
    child("retrieval", "search_orders", start + 20, start + 140, { attributes: { "db.system": "postgresql" } }),
    child("llm", "plan", start + 150, start + 700, llm),
    child("tool", "lookup_order", start + 710, start + 820, {}),
    child("llm", "reply", start + 830, end - 10, llm),
  ];
}

export default function () {
  const now = Date.now();
  const spans = [];
  for (let i = 0; i < spansPerBatch / 5; i++) {
    spans.push(...trace(now));
  }

  const response = http.post(url, JSON.stringify({ spans }), {
    headers: { Authorization: `Bearer ${key}`, "Content-Type": "application/json" },
    tags: { name: "POST /v1/spans" },
  });

  const ok = check(response, { "batch accepted (202)": (r) => r.status === 202 });
  if (ok) {
    accepted.add(spansPerBatch);
  } else {
    refused.add(1, { status: String(response.status), code: problemCode(response) });
    if (!reported) {
      reported = true;
      console.warn(`Refused: ${response.status} ${String(response.body).slice(0, 400)}`);
    }
  }
}

// Each VU shows its first refusal, so a misconfigured run explains itself.
let reported = false;

function problemCode(response) {
  try {
    return JSON.parse(response.body).code || "none";
  } catch {
    return "none";
  }
}

function metric(data, name, stat) {
  const entry = data.metrics[name];
  return entry && entry.values ? entry.values[stat] : undefined;
}

/** A short report on standard output, and the full numbers for run.sh and the docs. */
export function handleSummary(data) {
  const ms = (value) => (value === undefined ? "n/a" : `${value.toFixed(2)} ms`);
  const latency = "http_req_duration{phase:ingest}";
  const lines = [
    "",
    `Pulse ingest: ${rate} batches/s of ${spansPerBatch} spans (${rate * spansPerBatch} spans/s) for ${duration}, after ${warmup}s of warm-up`,
    `  requests   ${metric(data, "http_reqs", "count") ?? 0}, warm-up included`,
    `  accepted   ${metric(data, "spans_accepted", "count") ?? 0} spans`,
    `  refused    ${metric(data, "batches_refused", "count") ?? 0} batches`,
    `  failed     ${((metric(data, "http_req_failed{phase:ingest}", "rate") ?? 0) * 100).toFixed(3)}% of measured requests`,
    `  latency    med ${ms(metric(data, latency, "med"))}, p95 ${ms(metric(data, latency, "p(95)"))}, p99 ${ms(metric(data, latency, "p(99)"))}, max ${ms(metric(data, latency, "max"))}`,
    `  dropped    ${metric(data, "dropped_iterations", "count") ?? 0} iterations k6 could not start on time`,
    "",
  ];
  return {
    stdout: lines.join("\n"),
    "/results/summary.json": JSON.stringify(data, null, 2),
    // run.sh waits until PostgreSQL holds this many spans.
    "/results/accepted.txt": `${metric(data, "spans_accepted", "count") ?? 0}\n`,
  };
}
