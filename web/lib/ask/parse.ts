/**
 * The rule-based Ask Pulse parser (docs/decisions/0023). Common phrasings of a
 * question about traces become an AskQuery with no model and no network: time
 * ranges, failures, providers and models, "slowest" and "most expensive",
 * duration and cost thresholds, users, sessions, tags and names, what people
 * thought of an answer, and whether to list or to total. The same question always gives the same
 * query, and the words it did not use come back so the page can show them.
 */
import type { FeedbackFilter } from "@/lib/api/types";
import { feedbackFilter } from "@/lib/feedback";
import {
  DEFAULT_ASK,
  MAX_COST_USD,
  MAX_DURATION_MS,
  MAX_LIMIT,
  MAX_TAGS,
  relativeWindow,
  validateAskQuery,
  type AskQuery,
  type AskSort,
} from "./query";

/** A model Pulse can name, from the price list. */
export interface KnownModel {
  provider: string;
  model: string;
}

export interface ParsedQuestion {
  query: AskQuery;
  /** Words that did not become part of the query, as typed. */
  unused: string[];
  /** Whether the question set anything at all. */
  understood: boolean;
}

const MINUTE_MS = 60_000;
const HOUR_MS = 60 * MINUTE_MS;
const DAY_MS = 24 * HOUR_MS;
const MAX_TEXT = 256;
const MAX_TAG = 64;

/** Words for a provider, as people say them. */
const PROVIDER_WORDS: readonly (readonly [string, string])[] = [
  ["openai", "openai|open ai|chatgpt|gpt"],
  ["anthropic", "anthropic|claude"],
  ["google", "google|gemini|vertex"],
  ["mistral", "mistral"],
  ["cohere", "cohere"],
  ["deepseek", "deepseek"],
  ["xai", "xai|grok"],
];

/** Ids that look like a model even when the price list does not have them. */
const MODEL_LIKE = /(?<![\w.-])((?:gpt|claude|gemini|o[1-9]|mistral|llama|command|deepseek|grok)-[\w.-]*[a-z0-9])(?![\w.-])/i;

const SORT_WORDS: readonly (readonly [AskSort, RegExp])[] = [
  ["costliest", /\b(?:costliest|most expensive|priciest|(?<!least\s)expensive|most costly|highest cost|cost(?:ing)? the most)\b/i],
  ["slowest", /\b(?:slowest|slow|longest(?: running)?|took the longest|highest latency)\b/i],
  ["newest", /\b(?:newest|latest|most recent)\b/i],
];

/** Words that carry no filter: they are dropped, not reported. */
const STOP_WORDS = new Set(
  `a about all an and answer answers any are as at be been by call calls can did do does during each every find for from get give
   had has have how i in is it its last list llm me model models my of on ones only or our over past please previous
   recent recently request requests run runs show some that the their there these they this those to top trace traces
   us was we were what when where which who whose with within`.split(/\s+/),
);

/** What people thought of an answer, and who said so: "users disliked", "rated as helpful", "got a thumbs down". */
const PEOPLE = "people|users?|customers?";
const WHO = String.raw`(?:(?:that|which)\s+)?(?:(?:${PEOPLE})\s+)?(?:(?:were|was|are|got|get|have|has|had|found|find)\s+)?(?:a\s+)?`;
const RATED = String.raw`(?:(?:rated|marked|voted)\s+(?:as\s+)?)`;
const BY = String.raw`(?:\s+by\s+(?:${PEOPLE}))?`;
const HELPFUL = "helpful|useful";
/** Not after "not rated", "never liked" or "without a comment", which no field can express. */
const NOT_DENIED = String.raw`(?<!\b(?:not|never|without)\s+(?:(?:a|any)\s+)?)`;
const FEEDBACK_WORDS: readonly (readonly [FeedbackFilter, RegExp])[] = [
  [
    "down",
    new RegExp(
      String.raw`\b${WHO}(?:${RATED}?(?:(?:not|never|\w+n['’]t)\s+(?:very\s+|really\s+)?(?:${HELPFUL}|liked)|unhelpful|useless|thumbs?[\s-]?down|down-?vot(?:ed?|es)|dislik(?:ed?|es)|(?:bad|poor|negative)\s+(?:ratings?|feedback|reviews?))|${RATED}(?:down|badly|poorly))${BY}\b|👎`,
      "i",
    ),
  ],
  [
    "up",
    new RegExp(
      String.raw`${NOT_DENIED}\b${WHO}(?:${RATED}?(?:${HELPFUL}|thumbs?[\s-]?up|up-?vot(?:ed?|es)|liked|(?:good|positive)\s+(?:ratings?|feedback|reviews?))|${RATED}(?:up|well)|(?<=\b(?:${PEOPLE})\s)like)${BY}\b|👍`,
      "i",
    ),
  ],
  ["comment", new RegExp(String.raw`${NOT_DENIED}\b(?:(?:with|left|leaving|wrote)\s+(?:(?:a|any|some)\s+)?)?(?:(?:${PEOPLE})\s+)?comment(?:s|ed)?${BY}\b`, "i")],
  ["any", new RegExp(String.raw`${NOT_DENIED}\b(?:with\s+(?:a\s+|any\s+)?)?${WHO}(?:rated|ratings?|feedback)${BY}\b`, "i")],
];

const QUOTED = String.raw`(?:"([^"]+)"|“([^”]+)”|'([^']+)')`;
const MORE = String.raw`(?:\b(?:over|above|more than|greater than|at least|exceeding)\b|>=?)`;
const LONGER = String.raw`(?:\b(?:over|above|more than|longer than|slower than|at least|exceeding)\b|>=?)`;
const MONEY = String.raw`(?:\$\s*(\d+(?:\.\d+)?)|(\d+(?:\.\d+)?)\s*(?:usd|dollars?|bucks)\b|(\d+(?:\.\d+)?)\s*(?:cents?|¢))`;
const TIME_UNIT = String.raw`(minutes?|mins?|m|hours?|hrs?|h|days?|d|weeks?|wks?|w|months?)`;

function unitMs(unit: string): number {
  const word = unit.toLowerCase();
  if (/^m(?:ins?|inutes?)?$/.test(word)) {
    return MINUTE_MS;
  }

  if (/^h(?:rs?|ours?)?$/.test(word)) {
    return HOUR_MS;
  }

  if (/^d(?:ays?)?$/.test(word)) {
    return DAY_MS;
  }

  return /^w(?:ks?|eeks?)?$/.test(word) ? 7 * DAY_MS : 30 * DAY_MS;
}

function escapeRegExp(text: string): string {
  return text.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

/** The question as it is being read: each rule blanks out what it used. */
class Rest {
  constructor(public text: string) {}

  /** Runs a rule over what is left; every match the handler accepts is used up. */
  take(pattern: RegExp, accept: (match: RegExpExecArray) => boolean): void {
    const re = new RegExp(pattern.source, pattern.flags.includes("g") ? pattern.flags : `${pattern.flags}g`);
    const used: [number, number][] = [];
    for (let match = re.exec(this.text); match !== null; match = re.exec(this.text)) {
      if (match[0].length === 0) {
        re.lastIndex += 1;
      } else if (accept(match)) {
        used.push([match.index, match.index + match[0].length]);
      }
    }

    for (const [start, end] of used) {
      this.text = this.text.slice(0, start) + " ".repeat(end - start) + this.text.slice(end);
    }
  }
}

/** Turns a question into a query. `models` (the price list) lets it recognise model names. */
export function parseQuestion(question: string, models: readonly KnownModel[] = []): ParsedQuestion {
  const query: AskQuery = { ...DEFAULT_ASK, tags: [] };
  const seen = new Set<keyof AskQuery>();

  // The first mention of a field wins; a different one later is left unused, so the page shows it.
  function set<K extends keyof AskQuery>(key: K, value: AskQuery[K]): boolean {
    if (seen.has(key)) {
      return query[key] === value;
    }

    seen.add(key);
    query[key] = value;
    return true;
  }

  const fits = (value: string, max: number) => value.length > 0 && value.length <= max;

  function addTag(tag: string): boolean {
    if (!fits(tag, MAX_TAG) || (query.tags.length >= MAX_TAGS && !query.tags.includes(tag))) {
      return false;
    }

    if (!query.tags.includes(tag)) {
      query.tags.push(tag);
    }

    return true;
  }

  function assign(kind: string, value: string): boolean {
    const trimmed = value.trim();
    switch (kind.toLowerCase()) {
      case "user":
        return fits(trimmed, MAX_TEXT) && set("user", trimmed);
      case "session":
        return fits(trimmed, MAX_TEXT) && set("session", trimmed);
      case "tag":
      case "tagged":
        return addTag(trimmed);
      case "name":
      case "named":
      case "called":
        return fits(trimmed, MAX_TEXT) && set("name", trimmed);
      case "status": {
        const status = trimmed.toLowerCase();
        return status === "ok" || status === "error" ? set("status", status) : status === "failed" && set("status", "error");
      }
      case "provider":
        return /^[a-z0-9][a-z0-9_.-]{0,63}$/i.test(trimmed) && set("provider", trimmed.toLowerCase());
      case "model":
        return fits(trimmed, 128) && set("model", trimmed);
      case "feedback": {
        const feedback = feedbackFilter(trimmed.toLowerCase());
        return feedback !== undefined && set("feedback", feedback);
      }
      case "sort": {
        const sort = trimmed.toLowerCase();
        return (sort === "newest" || sort === "slowest" || sort === "costliest") && set("sort", sort);
      }
      default:
        return false;
    }
  }

  const rest = new Rest(` ${question} `);

  // Quoted values first, so nothing inside them is read as anything else.
  rest.take(new RegExp(String.raw`\b(named|called|name|user|session|tagged|tag)\s*:?\s*${QUOTED}`, "i"), (m) =>
    assign(m[1]!, m[2] ?? m[3] ?? m[4] ?? ""),
  );
  rest.take(new RegExp(QUOTED), (m) => assign("name", m[1] ?? m[2] ?? m[3] ?? ""));

  // Sentence punctuation and possessives ("Gemini's") are not part of any value.
  rest.text = rest.text
    .replace(/[?!,;]+/g, " ")
    .replace(/\.(?=\s|$)/g, " ")
    .replace(/(\w)['’]s\b/g, "$1");

  rest.take(/\b(status|provider|model|user|session|tag|name|feedback|sort)\s*[:=]\s*([^\s"“']+)/i, (m) => assign(m[1]!, m[2]!));

  // Users, sessions, tags and names.
  rest.take(/(?:\buser\s+)?(?<![\w@.-])(user[-_][\w@.+-]*\w)(?![\w-])/i, (m) => assign("user", m[1]!));
  rest.take(/(?:\bsession\s+)?(?<![\w@.-])(sess(?:ion)?[-_][\w.+-]*\w)(?![\w-])/i, (m) => assign("session", m[1]!));
  rest.take(
    /\b(user|session)\s+(?:id\s+|ref\s+)?(?!(?:who|that|which|with|in|on|and|or|calls?|traces?|id|ref|rated|ratings?|feedback|comments?|commented|liked?|dislik(?:ed?|es)|found)\b)([\w@.+-]*\w)/i,
    (m) => assign(m[1]!, m[2]!),
  );
  rest.take(/(?<![\w&])#(\w[\w.-]*\w|\w)/, (m) => addTag(m[1]!));
  rest.take(/\btag(?:ged)?(?:\s+(?:with|as))?\s+(\w[\w.-]*\w|\w)/i, (m) => addTag(m[1]!));
  rest.take(/\b(?:named|called|with (?:the )?name|name)\s+(\w[\w.-]*\w|\w)/i, (m) => assign("name", m[1]!));

  // What people thought, before "failed" and "ok" are read: a disliked answer may be neither.
  for (const [feedback, pattern] of FEEDBACK_WORDS) {
    rest.take(pattern, () => set("feedback", feedback));
  }

  // Models: the price list's names, longest first so "gpt-4.1-mini" wins over "gpt-4.1".
  for (const known of [...models].sort((a, b) => b.model.length - a.model.length)) {
    rest.take(new RegExp(`(?<![\\w.-])${escapeRegExp(known.model)}(?![\\w.-])`, "i"), () => set("model", known.model));
  }

  rest.take(MODEL_LIKE, (m) => set("model", m[1]!.toLowerCase()));

  // Thresholds, before time ranges: "over 2s" is a duration, "over the last day" a window.
  rest.take(new RegExp(String.raw`(?:\b(?:that\s+)?(?:costs?|costing)\s+)?${MORE}\s*${MONEY}`, "i"), (m) => {
    const usd = m[1] !== undefined ? Number(m[1]) : m[2] !== undefined ? Number(m[2]) : Number(m[3]) / 100;
    return usd <= MAX_COST_USD && set("minCostUsd", Math.round(usd * 1e8) / 1e8);
  });
  rest.take(
    new RegExp(
      String.raw`(?:\b(?:taking|took|takes|lasting|lasted|running|ran)\s+)?${LONGER}\s*(\d+(?:\.\d+)?)\s*(ms|milliseconds?|s|secs?|seconds?|m|mins?|minutes?)\b`,
      "i",
    ),
    (m) => {
      const unit = m[2]!.toLowerCase();
      const scale = unit === "ms" || unit.startsWith("milli") ? 1 : unit.startsWith("s") ? 1_000 : MINUTE_MS;
      const ms = Math.round(Number(m[1]) * scale);
      return ms <= MAX_DURATION_MS && set("minDurationMs", ms);
    },
  );

  // Time ranges.
  rest.take(
    new RegExp(String.raw`\b(?:(?:in|during|over|from|for|within)\s+)?(?:the\s+)?(?:last|past|previous)\s+(\d{1,4})\s*${TIME_UNIT}\b`, "i"),
    (m) => {
      const window = relativeWindow(Number(m[1]) * unitMs(m[2]!));
      return window !== null && set("window", window);
    },
  );
  rest.take(/\b(?:(?:in|during|over|from|for|within)\s+)?(?:the\s+)?(last|past|previous)\s+(hour|day|week|month)\b/i, (m) => {
    const calendar = m[1]!.toLowerCase() === "last" && m[2]!.toLowerCase() === "week";
    return set("window", calendar ? "last-week" : relativeWindow(unitMs(m[2]!))!);
  });
  rest.take(/\b(?:(?:from|for|on|since|during)\s+)?(today|yesterday)\b/i, (m) => set("window", m[1]!.toLowerCase()));
  rest.take(/\b(?:(?:in|during|for|from)\s+)?this\s+week\b/i, () => set("window", "this-week"));
  rest.take(/(?<![\w.$-])(\d{1,4})(m|h|d)(?![\w.-])/i, (m) => {
    const window = relativeWindow(Number(m[1]) * unitMs(m[2]!));
    return window !== null && set("window", window);
  });

  // How many, in what order, and what kind of answer.
  const limit = (text: string) => {
    const count = Number(text);
    return count >= 1 && count <= MAX_LIMIT && set("limit", count);
  };
  rest.take(/\b(?:top|first)\s+(\d{1,3})\b/i, (m) => limit(m[1]!));
  rest.take(/\b(\d{1,3})(?=\s+(?:slowest|costliest|most expensive|priciest|newest|latest|most recent|longest)\b)/i, (m) => limit(m[1]!));
  for (const [sort, pattern] of SORT_WORDS) {
    rest.take(pattern, () => set("sort", sort));
  }

  rest.take(/\b(?:failed|failing|fails?|failures?|errors?|errored|erroring|broken|crash(?:ed|es|ing)?|exceptions?)\b/i, () =>
    set("status", "error"),
  );
  rest.take(/\b(?:successful|successfully|succeeded|success(?:es)?|ok|okay|passed|healthy|working)\b/i, () => set("status", "ok"));
  rest.take(/\b(?:how much|how many|in total|totals?|sum|count|number of|spend|spending|spent|tally)\b/i, () => set("answer", "total"));
  rest.take(/\bcosts?\b/i, () => set("answer", "total"));

  // Providers last: a model named earlier is the more precise filter.
  for (const [provider, words] of PROVIDER_WORDS) {
    rest.take(new RegExp(`\\b(?:${words})\\b`, "i"), () => seen.has("model") || set("provider", provider));
  }

  const unused = [
    ...new Set(
      rest.text
        .split(/\s+/)
        .map((word) => word.replace(/^[^\w$#@]+|[^\w%]+$/g, ""))
        .filter((word) => word !== "" && !STOP_WORDS.has(word.toLowerCase())),
    ),
  ];

  const checked = validateAskQuery(query);
  if (!checked.ok) {
    // The rules keep within the limits; if one ever does not, nothing is half-applied.
    return { query: { ...DEFAULT_ASK, tags: [] }, unused: question.split(/\s+/).filter(Boolean), understood: false };
  }

  return { query: checked.query, unused, understood: seen.size > 0 || query.tags.length > 0 };
}
