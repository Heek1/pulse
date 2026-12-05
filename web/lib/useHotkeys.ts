"use client";

import { useEffect, useRef } from "react";

export type Hotkeys = Partial<Record<string, (event: KeyboardEvent) => void>>;

/** Typing in a field, an open dialog or a held modifier means the key is not a shortcut. */
export function isShortcutEvent(event: KeyboardEvent): boolean {
  if (event.defaultPrevented || event.ctrlKey || event.metaKey || event.altKey || event.isComposing) {
    return false;
  }

  const target = event.target;
  if (target instanceof HTMLElement) {
    if (target.isContentEditable || target.closest("input, textarea, select, [contenteditable]") !== null) {
      return false;
    }
  }

  return document.querySelector("dialog[open]") === null;
}

/**
 * Single-key shortcuts for a page, by `KeyboardEvent.key` ("j", "k", "/",
 * "ArrowLeft", "Escape"). Handlers may change between renders.
 */
export function useHotkeys(keys: Hotkeys, enabled = true): void {
  const current = useRef(keys);

  useEffect(() => {
    current.current = keys;
  });

  useEffect(() => {
    if (!enabled) {
      return;
    }

    const onKeyDown = (event: KeyboardEvent) => {
      const handler = current.current[event.key];
      if (handler && isShortcutEvent(event)) {
        handler(event);
      }
    };
    document.addEventListener("keydown", onKeyDown);
    return () => document.removeEventListener("keydown", onKeyDown);
  }, [enabled]);
}
