/**
 * Who reads an Ask Pulse question (docs/decisions/0029). Where the instance
 * has a model key, Claude reads it on the server, seeing only the question and
 * model names; its query is checked again here. Without a key, or when Claude
 * cannot read it, the rules in parse.ts do, and the page says why.
 */
import { ApiError } from "@/lib/api/client";
import type { PulseApi } from "@/lib/api/source";
import { parseQuestion, type KnownModel } from "./parse";
import { askFromReading, type AskQuery } from "./query";

/** The longest note of what Claude could not use that the page shows. */
export const MAX_NOTE = 200;

export interface QuestionReading {
  query: AskQuery;
  /** Address parameters that say Claude read the question, and what it could not use. */
  params: Readonly<Record<string, string>>;
  /** Why the rules read a question that Claude was to read. */
  notice: string | null;
}

/** Who read the question in an address, and what Claude could not use. */
export interface Reader {
  byModel: boolean;
  note: string | null;
}

export function readerFromParams(params: Pick<URLSearchParams, "get">): Reader {
  const byModel = params.get("read") === "model";
  const note = byModel ? params.get("note")?.trim().slice(0, MAX_NOTE) || null : null;
  return { byModel, note };
}

export function readerParams(reader: Reader): Record<string, string> {
  if (!reader.byModel) {
    return {};
  }

  return reader.note ? { read: "model", note: reader.note } : { read: "model" };
}

/** Why Claude did not read a question. */
export function unreadReason(error: unknown): string {
  if (!(error instanceof ApiError)) {
    return "Claude could not be reached";
  }

  switch (error.code) {
    case "rate_limited":
      return "Claude has had too many questions this minute";
    case "ask_model_declined":
      return "Claude declined this question";
    case "ask_model_off":
      return "No model reads questions any more";
    default:
      return "Claude did not answer";
  }
}

/**
 * Reads a question with Claude when there is a model, and with the rules
 * otherwise or when Claude cannot. Rejects only when the signal aborts.
 */
export async function readQuestion(
  api: Pick<PulseApi, "ask">,
  projectId: string,
  question: string,
  model: string | null,
  models: readonly KnownModel[],
  signal: AbortSignal,
): Promise<QuestionReading> {
  const byRules = (reason?: string): QuestionReading => ({
    query: parseQuestion(question, models).query,
    params: {},
    notice: reason ? `${reason}, so Pulse's own rules read it.` : null,
  });
  if (model === null) {
    return byRules();
  }

  try {
    const reading = await api.ask(projectId, question, signal);
    const query = askFromReading(reading.query);
    if (query === null) {
      return byRules("Claude's answer was not a query Pulse can run");
    }

    return { query, params: readerParams({ byModel: true, note: reading.unsupported?.trim().slice(0, MAX_NOTE) || null }), notice: null };
  } catch (error) {
    if (signal.aborted) {
      throw error;
    }

    return byRules(unreadReason(error));
  }
}
