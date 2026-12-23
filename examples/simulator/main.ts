/**
 * Sends the live demo's simulated traffic to a real Pulse: a support assistant
 * answering tickets with six models from three providers, with retries, failing
 * tools, provider incidents and masked personal data (web/lib/demo/simulator.ts,
 * docs/decisions/0021-static-demo.md).
 *
 *   PULSE_API_KEY=pk_... node examples/simulator/main.ts [--hours 24] [--no-live] [--url http://localhost:8080]
 *
 * It first sends the requests that finished in the last `--hours`, with what
 * customers thought of the answers, then, every few seconds, what has happened
 * since, until you stop it. Pulse stores each span once and one rating per
 * request, so running it again adds nothing twice. Needs Node.js 22.18
 * or later, which runs TypeScript directly.
 */
import {
  feedbackOf,
  HOUR_MS,
  ingestSpans,
  MAX_RATING_DELAY_MS,
  MINUTE_MS,
  traceIdOf,
  tracesInMinute,
  type IngestSpan,
  type TracePlan,
} from "../../web/lib/demo/simulator.ts";

/** The API takes spans up to seven days old; a day less leaves room for slow runs. */
const MAX_HOURS = 6 * 24;
/** The ingest limits are 500 spans and 1 MiB a request. */
const MAX_SPANS = 500;
const MAX_BYTES = 900_000;
const TICK_MS = 5_000;
/** Longer than any simulated request, with its retries and timeouts. */
const LOOK_BACK_MS = 10 * MINUTE_MS;
const MAX_ATTEMPTS = 8;

interface Options {
  url: string;
  key: string;
  hours: number;
  live: boolean;
}

interface Totals {
  requests: number;
  spans: number;
  ratings: number;
}

/** The body of POST /v1/feedback (docs/api/ingest.md#user-feedback). */
interface RatingBody {
  traceId: string;
  rating: "up" | "down";
  comment?: string;
}

const USAGE = "Usage: PULSE_API_KEY=pk_... node examples/simulator/main.ts [--hours N] [--no-live] [--url URL]";

function fail(message: string, code = 1): never {
  console.error(`simulator: ${message}`);
  process.exit(code);
}

function parse(argv: readonly string[]): Options {
  let url = process.env.PULSE_API_URL || "http://localhost:8080";
  let hours = 24;
  let live = true;
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    if (arg === "--no-live") {
      live = false;
    } else if (arg === "--hours") {
      hours = Number(argv[++i]);
    } else if (arg === "--url") {
      url = argv[++i] ?? "";
    } else if (arg === "--help" || arg === "-h") {
      console.log(USAGE);
      process.exit(0);
    } else {
      fail(`unknown option ${arg}\n${USAGE}`, 2);
    }
  }

  if (!Number.isFinite(hours) || hours < 0 || hours > MAX_HOURS) {
    fail(`--hours must be a number from 0 to ${MAX_HOURS}`, 2);
  }

  if (!URL.canParse(url)) {
    fail(`${url} is not a URL`, 2);
  }

  // Pasted keys can carry spaces or terminal control characters; the value itself is never printed.
  const key = (process.env.PULSE_API_KEY ?? "").replace(/[^\x21-\x7e]/g, "");
  if (key === "") {
    fail("set PULSE_API_KEY to an API key from your project's settings in the dashboard", 2);
  }

  return { url: url.replace(/\/+$/, ""), key, hours, live };
}

const endOf = (plan: TracePlan) => plan.startMs + plan.durationMs;

/** The simulated requests that finished after `from` and by `to`, in the order they finished. */
function finishedBetween(from: number, to: number): TracePlan[] {
  const plans: TracePlan[] = [];
  for (let minute = Math.floor((from - LOOK_BACK_MS) / MINUTE_MS); minute <= Math.floor(to / MINUTE_MS); minute++) {
    for (const plan of tracesInMinute(minute)) {
      if (endOf(plan) > from && endOf(plan) <= to) {
        plans.push(plan);
      }
    }
  }

  return plans.sort((a, b) => endOf(a) - endOf(b));
}

/**
 * What customers said after `from` and by `to` about requests that finished after
 * `since`, the start of what this run sends: Pulse would never show the rating of
 * a request it does not have.
 */
function ratedBetween(from: number, to: number, since: number): RatingBody[] {
  const ratings: RatingBody[] = [];
  for (let minute = Math.floor((from - LOOK_BACK_MS - MAX_RATING_DELAY_MS) / MINUTE_MS); minute <= Math.floor(to / MINUTE_MS); minute++) {
    for (const plan of tracesInMinute(minute)) {
      const feedback = feedbackOf(plan);
      if (feedback !== null && feedback.ratedMs > from && feedback.ratedMs <= to && endOf(plan) > since) {
        ratings.push({ traceId: traceIdOf(plan), rating: feedback.rating, ...(feedback.comment !== null && { comment: feedback.comment }) });
      }
    }
  }

  return ratings;
}

/** Requests packed into batches within the ingest limits; a request's spans stay together. */
function* batches(plans: readonly TracePlan[]): Generator<IngestSpan[]> {
  let batch: IngestSpan[] = [];
  let bytes = 0;
  for (const plan of plans) {
    const spans = ingestSpans(plan);
    const size = Buffer.byteLength(JSON.stringify(spans));
    if (batch.length > 0 && (batch.length + spans.length > MAX_SPANS || bytes + size > MAX_BYTES)) {
      yield batch;
      batch = [];
      bytes = 0;
    }

    batch.push(...spans);
    bytes += size;
  }

  if (batch.length > 0) {
    yield batch;
  }
}

const sleep = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

function describe(error: unknown): string {
  return error instanceof Error ? (error.cause instanceof Error ? `${error.message} (${error.cause.message})` : error.message) : String(error);
}

/** Why the API refused a request, from its problem document (docs/api/ingest.md). */
async function refusal(response: Response): Promise<string> {
  const problem = (await response.json().catch(() => null)) as { code?: string; detail?: string; title?: string; errors?: Record<string, string[]> } | null;
  const errors = Object.entries(problem?.errors ?? {})
    .slice(0, 3)
    .map(([path, problems]) => `${path}: ${problems.join(", ")}`);
  return [`${response.status} ${problem?.code ?? response.statusText}`, problem?.detail ?? problem?.title, ...errors].filter(Boolean).join("; ");
}

/** Sends one request, waiting and retrying when Pulse asks for it (429, 503) or cannot be reached. */
async function post(options: Options, path: string, body: object): Promise<void> {
  for (let attempt = 1; ; attempt++) {
    const wait = Math.min(30_000, 500 * 2 ** attempt);
    let response: Response;
    try {
      response = await fetch(`${options.url}${path}`, {
        method: "POST",
        headers: { authorization: `Bearer ${options.key}`, "content-type": "application/json" },
        body: JSON.stringify(body),
        signal: AbortSignal.timeout(30_000),
      });
    } catch (error) {
      if (attempt >= MAX_ATTEMPTS) {
        fail(`could not reach ${options.url}: ${describe(error)}`);
      }

      await sleep(wait);
      continue;
    }

    if (response.ok) {
      await response.body?.cancel();
      return;
    }

    if ((response.status === 429 || response.status === 503) && attempt < MAX_ATTEMPTS) {
      const retryAfter = Number(response.headers.get("retry-after"));
      await response.body?.cancel();
      await sleep(Number.isFinite(retryAfter) && retryAfter > 0 ? retryAfter * 1_000 : wait);
      continue;
    }

    fail(`Pulse refused a request to ${path}: ${await refusal(response)}`);
  }
}

/** Sends the requests that finished after `from` and by `to`, then the ratings given in that time. */
async function sendBetween(options: Options, from: number, to: number, since: number, totals: Totals): Promise<void> {
  const plans = finishedBetween(from, to);
  for (const spans of batches(plans)) {
    await post(options, "/v1/spans", { spans });
    totals.spans += spans.length;
  }

  totals.requests += plans.length;
  for (const rating of ratedBetween(from, to, since)) {
    await post(options, "/v1/feedback", rating);
    totals.ratings += 1;
  }
}

const count = (n: number) => n.toLocaleString("en");
const summary = (totals: Totals) => `${count(totals.requests)} requests (${count(totals.spans)} spans) and ${count(totals.ratings)} ratings`;

async function main(): Promise<void> {
  const options = parse(process.argv.slice(2));
  const totals: Totals = { requests: 0, spans: 0, ratings: 0 };
  process.on("SIGINT", () => {
    console.log(`\nStopped after ${summary(totals)}.`);
    process.exit(0);
  });
  process.on("SIGTERM", () => process.exit(0));

  let sentUntil = Date.now();
  const since = sentUntil - options.hours * HOUR_MS;
  if (options.hours > 0) {
    console.log(`Sending the last ${options.hours === 1 ? "hour" : `${options.hours} hours`} to ${options.url}.`);
    await sendBetween(options, since, sentUntil, since, totals);
    console.log(`Sent ${summary(totals)}.`);
  }

  if (!options.live) {
    return;
  }

  console.log("Now sending requests as they finish. Stop with Ctrl+C.");
  let reported = Date.now();
  for (;;) {
    await sleep(TICK_MS);
    const now = Date.now();
    await sendBetween(options, sentUntil, now, since, totals);
    sentUntil = now;
    if (now - reported >= MINUTE_MS) {
      console.log(`${new Date(now).toISOString()}  Sent ${summary(totals)} so far.`);
      reported = now;
    }
  }
}

await main();
