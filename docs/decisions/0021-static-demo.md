# 0021. A static demo that simulates its traffic in the browser

- **Status:** accepted
- **Date:** 2026-12-05

## Context

Pulse needs a demo anyone can open without installing it: a recruiter or a
developer should see the dashboard working, with live traffic, within seconds
(Milestone 4). It is published on GitHub Pages, which serves static files only:
no API, no database, no server code and no response headers of our choosing.

The demo should be the real dashboard, not screenshots or a separate mock-up,
so that it stays true as the dashboard changes. It needs data that looks like a
real LLM application's: multi-step agents across several models, a daily
rhythm, errors and slow calls, masked personal data, and new traces arriving
while you watch. The same data should also feed the real stack (`make demo`).

## Decision

- **A deterministic simulator** (`web/lib/demo/simulator.ts`) generates the
  traffic of a support assistant: six flows, six models from three providers,
  retries, timeouts and failing tools. It also produces two provider incidents
  a day, Privacy Shield placeholders and spend that runs close to a budget.
  - Every minute's traces come from a random generator seeded with that minute
    alone. Any window can therefore be produced on its own, every visitor sees
    the same history, and the stream never ends.
  - Trace ids carry their minute and position, mixed by an invertible function
    so they still look random. A trace can be regenerated from its id alone,
    so links to traces work.
  - The file has no imports, so the `examples/simulator` CLI can run it with
    Node and send the same traffic to a real Pulse.
- **The dashboard's API is implemented in the browser** (`web/lib/demo/demoApi.ts`).
  - It implements the same `PulseApi` interface as the HTTP client, with the
    semantics of `docs/api/dashboard.md`: pages, cursors, filters, span trees,
    metrics with UTC buckets and histogram percentiles.
  - Pages are unchanged; `ApiProvider` receives the demo implementation.
  - A trace appears once it has finished, so the live list and the Heartbeat
    move with the clock. Writes fail with `demo_read_only`, and the page shows
    that message.
  - Hours that can no longer change are summarised once. Long scans hand the
    main thread back every few milliseconds and stop when their request is
    aborted.
- **One app, two builds.**
  - `npm run build:demo` sets `NEXT_PUBLIC_DEMO=1`. That gives a static export
    (`output: "export"`) served from `/pulse` with trailing slashes, so every
    page is a plain `index.html`.
  - Files that only one build may contain are named `*.app.tsx` or
    `*.demo.tsx`, and `pageExtensions` makes the other build ignore them:
    - the request proxy, sign-in, the server root layout and the trace route by
      id exist only in the real dashboard;
    - the demo root layout and the demo's route parameters exist only in the
      demo.
  - The real dashboard's bundles therefore contain none of the simulator. The
    demo contains no proxy, cookies or per-request rendering.
- **Pages are built as HTML, frame first.** The demo knows its visitor up
  front (`KnownMeProvider`), so the static files already contain the shell and
  each page's header, and the largest text on screen is painted before any
  script runs.
  - A page that reads its filters from the address renders that part under a
    Suspense boundary. In the HTML, the boundary holds the default view (the
    static build has no address yet), and the browser redraws it with the real
    filters.
  - The page header stays outside the boundary, so it is never redrawn. That
    is also why the header does not name the time range: the range picker
    below it shows it.
- **Trace pages in the demo are `traces/view?id=`.** A static export must
  build every dynamic route ahead of time, which is impossible for trace ids.
  `traceHref` returns this form in the demo build; links opened in a new tab
  add the base path themselves, because Next.js only adds it to its own
  navigation.
- **Published by a workflow.** `.github/workflows/pages.yml` builds the demo
  on Linux and deploys it with `actions/deploy-pages` whenever `main` changes
  `web/`, or when it is run by hand. There is no `gh-pages` branch and no
  Jekyll step.
- **The demo says what it is**:
  - a line above the bar explains that the traffic is simulated and that
    nothing is saved, with a link to run Pulse yourself;
  - the account menu offers that link instead of signing out.

## Consequences

- The demo costs nothing to host and cannot be abused: there is nothing behind
  it to call, and no visitor data is sent anywhere.
- GitHub Pages cannot send headers, so the demo has no Content-Security-Policy.
  This is acceptable for a site with no API, no secrets and no user input that
  leaves the page. The real dashboard keeps its per-request nonce policy
  (decision 0018).
- The simulator's numbers are realistic in shape, not measured. The price list
  test keeps its costs equal to the seed prices.
- Searching 30 days for something that does not exist takes a few seconds in
  the browser; the page stays responsive meanwhile. Other views answer in
  milliseconds once their hours are summarised.
- Lighthouse on a throttled phone: 100 for the front page and the traces list,
  99 for Models. A single trace (`traces/view?id=`) can only be drawn once the
  scripts have run, because its content depends on the id; it scores about 76.
- Next.js preloads fonts only for page files with one extension
  (`get-preloadable-fonts.js` strips `.tsx`, not `.demo.tsx`), so the demo's
  own pages load fonts from the stylesheet instead. The scores above include
  that.
- On Windows, `next build` writes the export's prefetch files into folders
  instead of the flat names the client asks for, so prefetching misses locally
  and pages load on click instead. CI and the Pages deployment build on Linux,
  where the files are correct.
