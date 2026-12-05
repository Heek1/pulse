# 0019. Models page: hand-drawn SVG charts and a checked model palette

- **Status:** accepted
- **Date:** 2026-12-05

## Context

The Models page shows what each model costs, how fast it answers and how often
it fails (Milestone 3). The metrics API (decision 0017) returns totals, a series
for the whole project and series for the eight costliest models; a series lists
only the buckets that had calls. Decision 0018 gives every model one colour on
every page, from a hash of its name.

Checking that first palette showed it failed for charts: two cyans were nearly
the same colour to anyone, five pairs merged for colour-blind readers, and
several hues were too light for the dark surface. Because the colour comes from
a hash, any two models can meet, so a palette must work for every pair, not
only for neighbours in a fixed order. No set of eight hues does that once green,
red and amber are kept for health, errors and warnings.

## Decision

- **Six model colours, checked on every pair.** Blue, violet, teal, orchid,
  deep cyan and plum. Every pair is told apart with normal vision (OKLab
  ΔE ≥ 16.8) and stays above the colour-blind floor (ΔE ≥ 7.9 under
  protanopia and deuteranopia); every hue sits at least 30° from the status
  colours (45° from amber), inside the lightness band for a dark surface, and
  at 3:1 or more on it. The palette was chosen by a search over OKLCH and
  checked with a palette validator, not by eye. It replaces the first palette
  of decision 0018; the hash stays.
- **A colour never stands alone.** Six colours and a hash mean two models can
  share one, so a model's name is always printed next to its colour, and the
  charts do not use colour to tell models apart.
- **Charts show one thing at a time.** Spend is one series of columns; latency
  is two lines, p95 and the median, told apart by lightness and labelled at
  their ends. The whole project is drawn in a light grey ink; choosing a model
  redraws both charts in that model's colour. Models are compared in a table
  with a cost-share bar and a median-to-p95 bar on one scale for every row.
- **Hand-drawn SVG, no chart library.** Two chart shapes do not justify a
  dependency. The chart measures its width and draws at real size, so text
  stays crisp; it fills the buckets the API leaves out, puts time ticks on round
  local times, and keeps value ticks on round numbers.
- **Readable without a mouse or colour.** Pointer and arrow keys read any
  bucket; a live region speaks it; every chart has a table of its numbers;
  forced-colours mode draws marks in the system text colour.
- **The view is in the URL** (`range`, `model`, `provider`), like the traces
  filters, and the time range control is shared with the traces list.

## Consequences

- Six colours collide more often than eight; the printed names carry identity,
  and the waterfall and lists already show names beside colours.
- Only the eight costliest models can be charted alone; the others appear in
  the table, and the page says so.
- New chart shapes (a stacked split, a heatmap) would extend `TimeChart` or sit
  beside it; adding a library stays an option if the shapes multiply.
