/**
 * Span content is whatever the instrumented application sent. It is shown as
 * text only: never parsed as HTML, never used as a link or a style.
 */

export interface Message {
  role: string;
  text: string;
}

const MAX_MESSAGES = 500;

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

/** The text of a message's content: a string, or the text parts of a content list. */
function contentText(content: unknown): string | null {
  if (typeof content === "string") {
    return content;
  }

  if (Array.isArray(content)) {
    const parts = content.map((part) => {
      if (typeof part === "string") {
        return part;
      }

      if (isRecord(part) && typeof part.text === "string") {
        return part.text;
      }

      return isRecord(part) && typeof part.type === "string" ? `[${part.type}]` : null;
    });
    return parts.every((part) => part !== null) ? parts.join("\n") : null;
  }

  return null;
}

function message(value: unknown): Message | null {
  if (!isRecord(value) || typeof value.role !== "string") {
    return null;
  }

  const text = contentText(value.content ?? (typeof value.text === "string" ? value.text : null));
  return text === null ? null : { role: value.role, text };
}

/**
 * Reads chat messages from the shapes the SDK records: a list of messages, an
 * object holding one under `messages`, or a single message. Null for anything else.
 */
export function asMessages(value: unknown): Message[] | null {
  const list = Array.isArray(value) ? value : isRecord(value) && Array.isArray(value.messages) ? value.messages : isRecord(value) ? [value] : null;
  if (list === null || list.length === 0 || list.length > MAX_MESSAGES) {
    return null;
  }

  const messages = list.map(message);
  return messages.every((m) => m !== null) ? (messages as Message[]) : null;
}

/** Any content as readable text: strings as they are, everything else as indented JSON. */
export function contentToText(value: unknown): string {
  if (typeof value === "string") {
    return value;
  }

  try {
    return JSON.stringify(value, null, 2) ?? String(value);
  } catch {
    return String(value);
  }
}

/** True when nothing was captured, for example with content capture turned off. */
export function isEmptyContent(value: unknown): boolean {
  return (
    value === null ||
    value === undefined ||
    value === "" ||
    (Array.isArray(value) && value.length === 0) ||
    (isRecord(value) && Object.keys(value).length === 0)
  );
}
