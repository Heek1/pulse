"use client";

import { usePathname, useRouter } from "next/navigation";
import {
  useCallback,
  useEffect,
  useId,
  useMemo,
  useRef,
  useState,
  useSyncExternalStore,
  type KeyboardEvent as ReactKeyboardEvent,
  type MouseEvent,
} from "react";
import { useApi } from "@/components/providers/ApiProvider";
import type { ProjectContext } from "@/components/providers/MeProvider";
import type { Me } from "@/lib/api/types";
import { askCommand, buildCommands, GROUPS, searchCommands, traceIdFrom, type Command } from "@/lib/commands";
import { withBasePath } from "@/lib/demo/mode";
import { plural, shortId } from "@/lib/format";
import { traceIdHref } from "@/lib/traceFilters";
import { useQuery } from "@/lib/useQuery";
import styles from "./CommandPalette.module.css";

const noChanges = () => () => {};
const onApple = () => /Mac|iPhone|iPad|iPod/.test(navigator.platform || navigator.userAgent);

function SearchIcon({ className }: { className?: string }) {
  return (
    <svg className={className} viewBox="0 0 16 16" width="16" height="16" aria-hidden="true" focusable="false">
      <circle cx="7" cy="7" r="4.75" fill="none" stroke="currentColor" strokeWidth="1.5" />
      <path d="m10.5 10.5 3.25 3.25" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" />
    </svg>
  );
}

interface CommandPaletteProps {
  me: Me;
  current: ProjectContext | null;
}

/**
 * ⌘K (Ctrl K elsewhere): jump to a page of this project, a quick trace view,
 * another project or organisation, or a trace by its id, from the keyboard;
 * or ask a question about the project's traces, shown as the filters it was
 * read as before it runs (docs/decisions/0023).
 */
export function CommandPalette({ me, current }: CommandPaletteProps) {
  const api = useApi();
  const router = useRouter();
  const pathname = usePathname();
  const apple = useSyncExternalStore(noChanges, onApple, () => false);
  const dialogRef = useRef<HTMLDialogElement>(null);
  const listRef = useRef<HTMLDivElement>(null);
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState("");
  const [active, setActive] = useState(0);
  const listId = useId();

  // The price list names the models a question can mention; it is read while the palette is open.
  const loadPrices = useCallback((signal: AbortSignal) => api.prices(signal), [api]);
  const prices = useQuery(open && current ? "palette-prices" : null, loadPrices);

  const commands = useMemo(() => buildCommands(me, current, pathname), [me, current, pathname]);
  const results = useMemo(() => {
    const matches = searchCommands(commands, query);
    const ask = current ? askCommand(current.project.id, query, prices.data?.models) : null;
    // A question of several words is most likely meant as one; a single word is more likely a page.
    const found = ask === null ? matches : query.trim().split(/\s+/).length > 1 ? [ask, ...matches] : [...matches, ask];
    const traceId = current ? traceIdFrom(query) : null;
    if (!current || traceId === null) {
      return found;
    }

    const jump: Command = {
      id: `trace:${traceId}`,
      group: "Traces",
      label: `Open trace ${shortId(traceId)}…`,
      hint: current.project.name,
      href: traceIdHref(current.project.id, traceId),
    };
    return [jump, ...found];
  }, [commands, current, query, prices.data]);

  const searching = query.trim().length > 0;
  const activeIndex = Math.min(active, results.length - 1);
  const optionId = (index: number) => `${listId}-option-${index}`;

  // Without a query the list is grouped under headings; with one it is a single ranked list.
  const sections = useMemo(() => {
    const indexed = results.map((command, index) => ({ command, index }));
    if (searching) {
      return [{ group: null, items: indexed }];
    }

    return GROUPS.map((group) => ({ group, items: indexed.filter((entry) => entry.command.group === group) })).filter(
      (section) => section.items.length > 0,
    );
  }, [results, searching]);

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
      setQuery("");
      setActive(0);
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

  useEffect(() => {
    if (open && activeIndex >= 0) {
      listRef.current?.querySelector(`[data-index="${activeIndex}"]`)?.scrollIntoView({ block: "nearest" });
    }
  }, [open, activeIndex]);

  const show = () => {
    setQuery("");
    setActive(0);
    setOpen(true);
  };

  const close = () => setOpen(false);

  const run = (command: Command | undefined, newTab: boolean) => {
    if (command === undefined) {
      return;
    }

    close();
    if (command.action === "sign-out") {
      // Even if the request fails, the sign-in page is the right place to go next.
      void api.signOut().finally(() => router.replace("/sign-in"));
      return;
    }

    if (command.href === undefined) {
      return;
    }

    if (newTab) {
      window.open(withBasePath(command.href), "_blank", "noopener");
    } else {
      router.push(command.href);
    }
  };

  const onKeyDown = (event: ReactKeyboardEvent<HTMLInputElement>) => {
    const count = results.length;
    switch (event.key) {
      case "ArrowDown":
        event.preventDefault();
        if (count > 0) {
          setActive((activeIndex + 1) % count);
        }

        break;
      case "ArrowUp":
        event.preventDefault();
        if (count > 0) {
          setActive((activeIndex - 1 + count) % count);
        }

        break;
      case "PageDown":
        event.preventDefault();
        setActive(Math.min(count - 1, activeIndex + 5));
        break;
      case "PageUp":
        event.preventDefault();
        setActive(Math.max(0, activeIndex - 5));
        break;
      case "Enter":
        event.preventDefault();
        run(results[activeIndex], event.metaKey || event.ctrlKey);
        break;
      default:
        break;
    }
  };

  const onBackdrop = (event: MouseEvent<HTMLDialogElement>) => {
    // A click on the backdrop lands on the dialog element itself.
    if (event.target === dialogRef.current) {
      close();
    }
  };

  const shortcut = apple ? "⌘K" : "Ctrl K";

  return (
    <>
      <button
        type="button"
        className={styles.trigger}
        onClick={show}
        aria-haspopup="dialog"
        aria-label="Jump to a page or project"
        aria-keyshortcuts={apple ? "Meta+K" : "Control+K"}
      >
        <SearchIcon />
        <span className={styles.triggerLabel} aria-hidden="true">
          Jump to
        </span>
        {/* Drawn by CSS from data-key, so the shortcut is not text of the button: its visible
            label "Jump to" stays part of its name (WCAG 2.5.3); aria-keyshortcuts announces the keys. */}
        <kbd className={styles.triggerKey} data-key={shortcut} aria-hidden="true" />
      </button>

      <dialog
        ref={dialogRef}
        className={styles.dialog}
        aria-label="Jump to"
        onClose={close}
        onCancel={(event) => {
          event.preventDefault();
          close();
        }}
        onClick={onBackdrop}
      >
        {open && (
          <div className={styles.body}>
            <div className={styles.search}>
              <SearchIcon className={styles.searchIcon} />
              <input
                className={styles.input}
                type="text"
                role="combobox"
                aria-label="Search pages and projects, or ask about traces"
                aria-expanded={results.length > 0}
                aria-controls={listId}
                aria-autocomplete="list"
                aria-activedescendant={activeIndex >= 0 ? optionId(activeIndex) : undefined}
                placeholder={current ? "Go to a page, ask about traces, or paste a trace id" : "Go to a project or organisation"}
                autoComplete="off"
                spellCheck={false}
                autoFocus
                value={query}
                onChange={(event) => {
                  setQuery(event.target.value);
                  setActive(0);
                }}
                onKeyDown={onKeyDown}
              />
              <kbd className={styles.key}>Esc</kbd>
            </div>

            <div ref={listRef} id={listId} className={styles.list} role="listbox" aria-label="Results">
              {sections.map(({ group, items }) => (
                <div
                  key={group ?? "results"}
                  role="group"
                  aria-labelledby={group ? `${listId}-${group}` : undefined}
                  aria-label={group ? undefined : "Best matches"}
                  className={styles.group}
                >
                  {group && (
                    <div id={`${listId}-${group}`} className={styles.groupLabel} role="presentation">
                      {group}
                    </div>
                  )}
                  {items.map(({ command, index }) => (
                    <div
                      key={command.id}
                      id={optionId(index)}
                      role="option"
                      aria-selected={index === activeIndex}
                      data-index={index}
                      className={styles.option}
                      onPointerMove={() => {
                        if (index !== activeIndex) {
                          setActive(index);
                        }
                      }}
                      onClick={(event) => run(command, event.metaKey || event.ctrlKey)}
                    >
                      {command.current && <span className={styles.currentDot} aria-hidden="true" />}
                      {command.chips ? (
                        <span className={styles.question}>
                          <span className={styles.label}>{command.label}</span>
                          <span className={styles.previews}>
                            {command.chips.map((chip) => (
                              <span key={chip} className={styles.preview}>
                                {chip}
                              </span>
                            ))}
                          </span>
                        </span>
                      ) : (
                        <span className={styles.label}>
                          {command.label}
                          {command.current && <span className="visually-hidden">, open now</span>}
                        </span>
                      )}
                      {command.hint && <span className={styles.hint}>{command.hint}</span>}
                      <kbd className={styles.enter} aria-hidden="true">
                        ↵
                      </kbd>
                    </div>
                  ))}
                </div>
              ))}
            </div>
            {results.length === 0 && <p className={styles.empty}>Nothing matches “{query.trim()}”.</p>}

            <p className="visually-hidden" role="status">
              {searching ? plural(results.length, "result") : ""}
            </p>
            <p className={styles.footer} aria-hidden="true">
              <span>
                <kbd className={styles.key}>↑</kbd> <kbd className={styles.key}>↓</kbd> move
              </span>
              <span>
                <kbd className={styles.key}>Enter</kbd> opens
              </span>
              <span>
                <kbd className={styles.key}>{apple ? "⌘" : "Ctrl"}</kbd> <kbd className={styles.key}>Enter</kbd> new tab
              </span>
            </p>
          </div>
        )}
      </dialog>
    </>
  );
}
