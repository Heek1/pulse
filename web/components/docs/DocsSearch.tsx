"use client";

import { useRouter } from "next/navigation";
import { useEffect, useId, useMemo, useRef, useState, type KeyboardEvent } from "react";
import palette from "@/components/palette/CommandPalette.module.css";
import { SearchIcon } from "@/components/palette/SearchIcon";
import { moveSelection, useSearchDialog } from "@/components/palette/useSearchDialog";
import { Button } from "@/components/ui/Button";
import { withBasePath } from "@/lib/demo/mode";
import { type Piece, searchDocs, type SearchHit, type SearchIndex } from "@/lib/docs/search";
import { plural } from "@/lib/format";
import { useHotkeys } from "@/lib/useHotkeys";
import { useQuery } from "@/lib/useQuery";
import styles from "./DocsSearch.module.css";

/** Kept for as long as the tab stays on the site; a failed request is tried again. */
let loaded: Promise<SearchIndex> | undefined;

function loadIndex(): Promise<SearchIndex> {
  loaded ??= fetch(withBasePath("/docs/search-index.json"))
    .then((response) => {
      if (!response.ok) {
        throw new Error(`The search index answered ${response.status}.`);
      }

      return response.json() as Promise<SearchIndex>;
    })
    .catch((error: unknown) => {
      loaded = undefined;
      throw error;
    });
  return loaded;
}

/** The guides, listed until something is typed. */
function guides(index: SearchIndex): SearchHit[] {
  return index.pages
    .filter((page) => !page.decision)
    .map((page) => ({ href: page.href, page, title: [{ text: page.title, match: false }], heading: null, snippet: [] }));
}

/**
 * What a result is called, and what it belongs to. Every decision record has
 * the same few headings, so those go by the decision's title instead.
 */
function names(hit: SearchHit): { name: readonly Piece[]; of: readonly Piece[] } {
  if (hit.heading === null) {
    return { name: hit.title, of: [{ text: hit.page.group, match: false }] };
  }

  return hit.page.decision ? { name: hit.title, of: hit.heading } : { name: hit.heading, of: hit.title };
}

function Pieces({ pieces }: { pieces: readonly Piece[] }) {
  return pieces.map((piece, i) => (piece.match ? <mark key={i}>{piece.text}</mark> : <span key={i}>{piece.text}</span>));
}

/** Finds a section of the docs by its words, in the browser (docs/decisions/0050-docs-search.md). */
export function DocsSearch() {
  const router = useRouter();
  const listId = useId();
  const listRef = useRef<HTMLDivElement>(null);
  const [query, setQuery] = useState("");
  const [active, setActive] = useState(0);
  const { open, show, close, dialogRef, dialogHandlers, apple } = useSearchDialog(() => {
    setQuery("");
    setActive(0);
  });
  useHotkeys({
    "/": (event) => {
      event.preventDefault();
      show();
    },
  });

  const { data: index, error, loading, reload } = useQuery(open ? "docs-search" : null, loadIndex);
  const searching = query.trim() !== "";
  const { hits, complete } = useMemo(() => {
    if (!index) {
      return { hits: [], complete: true };
    }

    return searching ? searchDocs(index, query) : { hits: guides(index), complete: true };
  }, [index, query, searching]);

  const activeIndex = Math.min(active, hits.length - 1);
  const optionId = (at: number) => `${listId}-option-${at}`;

  useEffect(() => {
    if (open && activeIndex >= 0) {
      listRef.current?.querySelector(`[data-index="${activeIndex}"]`)?.scrollIntoView({ block: "nearest" });
    }
  }, [open, activeIndex]);

  const go = (hit: SearchHit | undefined, newTab: boolean) => {
    if (!hit) {
      return;
    }

    close();
    if (newTab) {
      window.open(withBasePath(hit.href), "_blank", "noopener");
    } else {
      router.push(hit.href);
    }
  };

  const onKeyDown = (event: KeyboardEvent<HTMLInputElement>) => {
    const next = moveSelection(event.key, activeIndex, hits.length);
    if (next !== null) {
      event.preventDefault();
      setActive(next);
    } else if (event.key === "Enter") {
      event.preventDefault();
      go(hits[activeIndex], event.metaKey || event.ctrlKey);
    }
  };

  return (
    <>
      <button type="button" className={styles.trigger} onClick={show} aria-haspopup="dialog" aria-keyshortcuts={apple ? "/ Meta+K" : "/ Control+K"}>
        <SearchIcon />
        Search the docs
        <kbd className={styles.key} data-key="/" aria-hidden="true" />
      </button>

      <dialog ref={dialogRef} className={palette.dialog} aria-label="Search the docs" {...dialogHandlers}>
        {open && (
          <div className={palette.body}>
            <div className={palette.search}>
              <SearchIcon className={palette.searchIcon} />
              <input
                className={palette.input}
                type="text"
                role="combobox"
                aria-label="Search the docs"
                aria-expanded={hits.length > 0}
                aria-controls={listId}
                aria-autocomplete="list"
                aria-activedescendant={activeIndex >= 0 ? optionId(activeIndex) : undefined}
                placeholder="A setting, an endpoint or a question"
                autoComplete="off"
                spellCheck={false}
                enterKeyHint="go"
                maxLength={200}
                autoFocus
                value={query}
                onChange={(event) => {
                  setQuery(event.target.value);
                  setActive(0);
                }}
                onKeyDown={onKeyDown}
              />
              <kbd className={palette.key}>Esc</kbd>
            </div>

            {!complete && <p className={styles.note}>No section has all of these words. These come closest.</p>}
            <div ref={listRef} id={listId} className={palette.list} role="listbox" aria-label={searching ? "Results" : "Guides"}>
              {hits.map((hit, at) => {
                const { name, of } = names(hit);
                return (
                  <div
                    key={hit.href}
                    id={optionId(at)}
                    role="option"
                    aria-selected={at === activeIndex}
                    data-index={at}
                    className={palette.option}
                    onPointerMove={() => {
                      if (at !== activeIndex) {
                        setActive(at);
                      }
                    }}
                    onClick={(event) => go(hit, event.metaKey || event.ctrlKey)}
                  >
                    <span className={styles.result}>
                      <span className={styles.name}>
                        <Pieces pieces={name} />
                      </span>
                      <span className={styles.of}>
                        <Pieces pieces={of} />
                      </span>
                      {hit.snippet.length > 0 && (
                        <span className={styles.snippet}>
                          <Pieces pieces={hit.snippet} />
                        </span>
                      )}
                    </span>
                  </div>
                );
              })}
            </div>
            {loading && <p className={palette.empty}>Loading the docs…</p>}
            {error !== undefined && !index && (
              <div className={palette.empty}>
                <p>The search could not be loaded.</p>
                <Button size="sm" className={styles.retry} onClick={reload}>
                  Try again
                </Button>
              </div>
            )}
            {index && searching && hits.length === 0 && (
              <p className={palette.empty}>Nothing in the docs matches “{query.trim()}”. Try fewer or other words.</p>
            )}

            <p className="visually-hidden" role="status">
              {index && searching ? plural(hits.length, "result") : ""}
            </p>
            <p className={palette.footer} aria-hidden="true">
              <span>
                <kbd className={palette.key}>↑</kbd> <kbd className={palette.key}>↓</kbd> move
              </span>
              <span>
                <kbd className={palette.key}>Enter</kbd> opens
              </span>
              <span>
                <kbd className={palette.key}>{apple ? "⌘" : "Ctrl"}</kbd> <kbd className={palette.key}>Enter</kbd> new tab
              </span>
            </p>
          </div>
        )}
      </dialog>
    </>
  );
}
