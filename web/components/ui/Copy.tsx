"use client";

import { useEffect, useState } from "react";
import styles from "./Copy.module.css";

type CopyState = "idle" | "copied" | "failed";

/** Copies text to the clipboard and says so, also to screen readers. */
export function CopyButton({ text, label = "Copy", className }: { text: string; label?: string; className?: string }) {
  const [state, setState] = useState<CopyState>("idle");

  useEffect(() => {
    if (state === "idle") {
      return;
    }

    const timer = setTimeout(() => setState("idle"), 2000);
    return () => clearTimeout(timer);
  }, [state]);

  async function copy() {
    try {
      await navigator.clipboard.writeText(text);
      setState("copied");
    } catch {
      setState("failed");
    }
  }

  return (
    <>
      <button type="button" className={[styles.copy, className].filter(Boolean).join(" ")} onClick={copy}>
        {state === "copied" ? "Copied" : state === "failed" ? "Select and copy" : label}
      </button>
      <span className="visually-hidden" role="status">
        {state === "copied" ? "Copied to the clipboard." : state === "failed" ? "Copying failed; select the text instead." : ""}
      </span>
    </>
  );
}

/** One line of a code block: plain code, a comment, or code with strings picked out. */
function Line({ text }: { text: string }) {
  if (text.trimStart().startsWith("#") || text.trimStart().startsWith("//")) {
    return <span className={styles.comment}>{text}</span>;
  }

  const parts = text.split(/("[^"]*")/g);
  return (
    <>
      {parts.map((part, i) =>
        part.startsWith('"') ? (
          <span key={i} className={styles.string}>
            {part}
          </span>
        ) : (
          part
        ),
      )}
    </>
  );
}

/** Code to copy, such as the two lines that send a first trace. */
export function CodeBlock({ code, label }: { code: string; label: string }) {
  const lines = code.split("\n");
  return (
    <figure className={styles.block}>
      <figcaption className={styles.caption}>
        <span>{label}</span>
        <CopyButton text={code} />
      </figcaption>
      <pre className={styles.pre} tabIndex={0}>
        <code>
          {lines.map((line, i) => (
            <span key={i} className={styles.line}>
              <Line text={line} />
              {i < lines.length - 1 ? "\n" : ""}
            </span>
          ))}
        </code>
      </pre>
    </figure>
  );
}
