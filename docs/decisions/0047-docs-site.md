# 0047. A docs site built from the repository's Markdown

- **Status:** accepted
- **Date:** 2026-12-17

## Context

Pulse's documentation is Markdown in the repository, read on GitHub:

- the architecture, the APIs, the threat model and the operations guides in
  `docs/`;
- the three SDK READMEs;
- `CONTRIBUTING.md` and `SECURITY.md`;
- 46 decision records.

The v1.0 roadmap lists a docs site. GitHub Pages already serves the static
demo and its front page from `web/` at heek1.github.io/pulse (decision 0021).

A separate site generator such as MkDocs or Docusaurus would bring its own
toolchain, theme, deployment and dozens of packages. The dashboard keeps its
runtime dependencies to three packages and its components its own (decision
0018).

## Decision

- **The demo build renders the docs.**
  - `npm run build:demo` builds pages under `/pulse/docs/` from the
    repository's Markdown at build time.
  - The Markdown stays the only source: nothing is copied or converted in the
    repository, and GitHub keeps rendering the same files.
  - The page files are `*.demo.tsx`. The dashboard's container image has no
    `docs/` folder and no docs pages.
- **A catalog says what is published.** `web/lib/docs/catalog.ts` lists each
  page's file, address and section:
  - the SDKs;
  - the ingest and dashboard APIs;
  - the architecture and the operations guides;
  - the threat model and the security policy;
  - contributing;
  - every decision record except the template, with a generated index.

  The root README stays the repository's front page, and the docs link to it.
- **Our own Markdown reader.** `web/lib/docs/markdown.ts` turns Markdown into
  a typed tree, rendered as React elements. It reads what the docs use:
  - ATX headings, paragraphs, nested lists, quote blocks, fenced code,
    GitHub tables and dividers;
  - emphasis, code spans, links and bare web addresses.

  No HTML string is ever inserted into a page, and HTML written in Markdown
  is shown as text. The reader has no dependencies.
- **A test reads every page.** It fails on anything left unparsed (stray `**`
  or backticks, half-read links) and on a relative link that leads nowhere.
  An unsupported construct therefore fails CI instead of reaching the site.
- **Links work on both sites.**
  - A relative link to another published file opens its docs page.
  - A link to anything else in the repository opens it on GitHub.
  - Headings get the anchors GitHub gives them, so links to `#a-section` keep
    working.
- **Diagrams come from their Mermaid source.** Drawing Mermaid needs a large
  library in the browser. The site reads the two kinds the docs use instead:
  - flowcharts, listed as their connections;
  - sequence diagrams, listed as numbered steps between participants.

  Each figure links to the drawing on GitHub.
- **Pages rebuilds when the docs change.** `pages.yml` also runs on changes to
  `docs/`, the SDK READMEs, `CONTRIBUTING.md` and `SECURITY.md`.

## Consequences

- The site documents `main` as it is, not a release. Each SDK page says which
  package it describes, and its README notes what is not published yet.
- Markdown outside the subset fails the corpus test. Using such a construct
  in a document means teaching the reader about it first.
- The reader is a few hundred lines of our own code, kept honest by its unit
  tests and the corpus test.
- There is no search box at first. The navigation, the decision index and the
  browser's own find cover a site of this size. (It outgrew them, and got one
  in [decision 0050](0050-docs-search.md).)
