# 0020. The Heartbeat: five-second beats from the traces list

- **Status:** accepted
- **Date:** 2026-12-05

## Context

The Heartbeat is Pulse's signature: an ECG drawn on the dot matrix of decision
0018, driven by real traffic. Its amplitude follows throughput, its colour
follows latency, errors show as red spikes, a flat line says "No signal",
hovering a beat shows the request and a click opens its trace. It must run at
60 fps, stop when off screen and stand still for readers who ask for reduced
motion (Milestone 3).

A beat per request does not work: an ECG beat needs about a dozen dot columns
to read as one, so a busy project would pile beats on top of each other and a
quiet one would show a single blip a minute. The dashboard also learns of new
traces only when the list is read again, every five seconds, and spans take a
moment to arrive.

## Decision

- **A beat is five seconds of requests.** Traces are grouped by when they
  started, into slots aligned to the clock, so a beat never moves between
  slots as the strip scrolls. A slot with no traffic stays flat; a beat's
  height grows with the log of its request count (one request reaches half the
  height, eight or more fill it).
- **Colour is speed for this project, not an absolute threshold.** A beat is
  green up to 1.25 times the median duration of the listed traces and turns
  amber by 2.5 times, because "slow" means something different for a
  classifier and a long-running agent. A beat with a failed request is red.
  Text says the same: the readout and the tooltip carry the numbers.
- **The strip runs ten seconds behind the clock**, so each beat is complete by
  the time it scrolls in instead of growing on screen.
- **It reads the traces list it sits above**, with the same filters, instead of
  polling for more. Hover and the arrow keys therefore always point at traces
  the list can open. The readout beside it, like the numbers on a bedside
  monitor, counts requests and failures over the last minute and their median
  duration.
- **Canvas 2D, drawn by hand.** The dot grid is drawn once per size and slid
  under the beats; each frame draws only the lit dots, batched by colour.
  Columns are anchored to time, so the strip scrolls smoothly rather than in
  dot-sized steps. The loop stops when the strip is off screen or the tab is
  hidden, and under reduced motion the strip is a still picture redrawn when
  the list is read.
- **Pointing holds it still.** While the pointer is over the strip, or a beat is
  picked with the keyboard, the strip stops so the beat stays under the cursor,
  then catches up smoothly. Left and right arrows step through beats, Enter
  opens one and a live region reads it; on touch, the first tap shows a beat
  and a second tap opens it. A click opens the failed request if the beat has
  one, otherwise the slowest.

## Consequences

- The list reads 50 traces at a time. Above roughly ten requests a second the
  Heartbeat sees only the newest of each read and undercounts; reading the
  per-minute rollups for the readout is the way out if that matters.
- Narrow screens show less history (about 25 seconds on a phone against about
  80 on a laptop), because a beat keeps its width.
- Filtering the list filters the Heartbeat too: filtered to failures, it shows
  only red beats.
