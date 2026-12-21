"use client";

import { useCallback, useEffect, useMemo, useRef, useState, useSyncExternalStore, type MouseEvent, type SyntheticEvent } from "react";

const noChanges = () => () => {};
const onApple = () => /Mac|iPhone|iPad|iPod/.test(navigator.platform || navigator.userAgent);

/**
 * A search in a dialog over the page, opened by a button or by ⌘K (Ctrl K
 * elsewhere), which also closes it: the dashboard's command palette and the
 * docs' search. `reset` clears it each time.
 */
export function useSearchDialog(reset: () => void) {
  const apple = useSyncExternalStore(noChanges, onApple, () => false);
  const dialogRef = useRef<HTMLDialogElement>(null);
  const resetRef = useRef(reset);
  const [open, setOpen] = useState(false);

  useEffect(() => {
    resetRef.current = reset;
  });

  useEffect(() => {
    const onKeyDown = (event: KeyboardEvent) => {
      if (!(event.metaKey || event.ctrlKey) || event.altKey || event.shiftKey || event.key.toLowerCase() !== "k") {
        return;
      }

      // Another dialog (a key shown once, say) keeps the keyboard.
      const other = document.querySelector("dialog[open]");
      if (other !== null && other !== dialogRef.current) {
        return;
      }

      event.preventDefault();
      resetRef.current();
      setOpen((wasOpen) => !wasOpen);
    };
    document.addEventListener("keydown", onKeyDown);
    return () => document.removeEventListener("keydown", onKeyDown);
  }, []);

  useEffect(() => {
    const dialog = dialogRef.current;
    if (!dialog) {
      return;
    }

    if (open && !dialog.open) {
      dialog.showModal();
    } else if (!open && dialog.open) {
      dialog.close();
    }
  }, [open]);

  const show = useCallback(() => {
    resetRef.current();
    setOpen(true);
  }, []);
  const close = useCallback(() => setOpen(false), []);

  const dialogHandlers = useMemo(
    () => ({
      onClose: close,
      onCancel: (event: SyntheticEvent) => {
        event.preventDefault();
        close();
      },
      onClick: (event: MouseEvent<HTMLDialogElement>) => {
        // A click on the backdrop lands on the dialog element itself.
        if (event.target === event.currentTarget) {
          close();
        }
      },
    }),
    [close],
  );

  return { open, show, close, dialogRef, dialogHandlers, apple };
}

/** Where a key moves the selection in a list of `count` options, or null when it does not move it. */
export function moveSelection(key: string, active: number, count: number): number | null {
  if (count === 0) {
    return null;
  }

  switch (key) {
    case "ArrowDown":
      return (active + 1) % count;
    case "ArrowUp":
      return (active - 1 + count) % count;
    case "PageDown":
      return Math.min(count - 1, active + 5);
    case "PageUp":
      return Math.max(0, active - 5);
    default:
      return null;
  }
}
