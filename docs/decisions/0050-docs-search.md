# 0050. Search the docs in the browser

- **Status:** accepted
- **Date:** 2026-12-21

## Context

The docs site has 12 guides and 50 decision records, close to 400 KB of
Markdown. Decision 0047 left out a search box because the navigation covered a
site of that size. It no longer does: a question such as "what does
`PULSE_GUARD_ON_ERROR` do" or "why are there no email alerts" has its answer
deep in one page, and nothing in the navigation says which.

The site is a folder of static files, so there is no server to ask. A hosted
search such as Algolia would send what readers type to another company. Tools
that index a built site, such as Pagefind, add a build step, a binary and a
WebAssembly bundle.

## Decision

- **The build writes one index.** `/docs/search-index.json` is generated with
  the pages, from the same catalog and the same Markdown reader. It holds every
  section of every page: the heading, its anchor and its text, with tables and
  code, without diagram source.
- **The browser searches it.** The index is fetched the first time someone
  opens the search, and kept for as long as the tab stays on the site. What is
  typed never leaves the page.
- **What matches:**
  - Every word of the query has to appear in the section, its heading or its
    page's title, whatever the case. A word matches at the start of a word, so
    `budg` finds budgets, and names such as `session_ref` or `gen_ai.prompt`
    can be typed whole or by a part. The filler of a question ("how do I") is
    left out.
  - If no section has every word, their endings are dropped, so "streaming"
    finds streams. If there is still none, sections with all words but one are
    shown, and the dialog says so.
  - A match in a title counts more than one in a heading, and one in a heading
    more than one in the text. Whole words and the exact phrase count more too.
  - Guides come before decision records when both match as well.
  - One page fills at most three results, so that it cannot hide the others.
- **How it is used.** A field above the navigation opens a dialog, and so do
  `/` and Ctrl K (⌘K), as in the dashboard. Each result shows its page, its
  heading and the words around the match, and opens at that heading.
- **No dependencies.** Splitting pages into sections, matching and ranking are
  small functions with their own tests.

## Consequences

- The index grows with the docs. Compressed it is about 130 KB, and only
  readers who search download it. If the docs grow several times over, it can
  be split by section of the site.
- There is no spelling correction and there are no synonyms. A search without
  results says so and suggests other words.
- The index documents `main`, as the site does.
