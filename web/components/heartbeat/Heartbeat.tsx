"use client";

import { useRouter } from "next/navigation";
import { useEffect, useId, useLayoutEffect, useMemo, useRef, useState, type KeyboardEvent, type MouseEvent, type PointerEvent } from "react";
import type { Trace } from "@/lib/api/types";
import { formatAgo, formatCount, formatDuration, plural } from "@/lib/format";
import {
  COLS_PER_BEAT,
  COLUMN_MS,
  DELAY_MS,
  columnRun,
  groupBeats,
  hasTraffic,
  mixHex,
  readout,
  slowness,
  usualDuration,
  type Beat,
  type Run,
} from "@/lib/heartbeat";
import { withBasePath } from "@/lib/demo/mode";
import { traceHref } from "@/lib/traceFilters";
import styles from "./Heartbeat.module.css";

/** Distance between dots, in CSS pixels. */
const STEP = 6;
const ROWS = 13;
const BASELINE = 8;
const HEIGHT = ROWS * STEP;
const STRIP = { rows: ROWS, baseline: BASELINE };
const PX_PER_MS = STEP / COLUMN_MS;
/** The R spike sits this many columns into a beat (phase 0.335 of 12). */
const SPIKE_COL = 4;
const GRID_RADIUS = 0.9;
const LIT_RADIUS = 1.7;
/** How quickly the strip catches up after it was held still, in ms. */
const CATCH_UP_MS = 350;
/** A hold longer than this snaps back instead of racing to catch up. */
const MAX_LAG_MS = 30_000;
const TOOLTIP_ROWS = 3;

interface Palette {
  pulse: string;
  warn: string;
  error: string;
  dot: string;
  quiet: string;
}

const FALLBACK: Palette = { pulse: "#30d158", warn: "#ff9f0a", error: "#ff453a", dot: "#303034", quiet: "#6e6e73" };

/** The design tokens, read once so the canvas uses the same colours as the CSS. */
function readPalette(): Palette {
  const style = getComputedStyle(document.documentElement);
  const token = (name: string, fallback: string) => {
    const value = style.getPropertyValue(name).trim().toLowerCase();
    return /^#[0-9a-f]{6}$/.test(value) ? value : fallback;
  };
  return {
    pulse: token("--pulse", FALLBACK.pulse),
    warn: token("--warn", FALLBACK.warn),
    error: token("--error", FALLBACK.error),
    dot: token("--dot", FALLBACK.dot),
    quiet: token("--chart-ink-dim", FALLBACK.quiet),
  };
}

/** What the drawing loop reads on every frame; React writes it after each render. */
interface Scene {
  beats: Map<number, Beat>;
  colors: Map<number, string>;
  live: boolean;
  at: number;
  ready: boolean;
  quiet: boolean;
  /** The beat under the pointer or picked with the keyboard. */
  focus: number | null;
  /** Hold the strip still: the pointer is over it or a beat is picked. */
  hold: boolean;
  /** The time at the strip's right edge, as last drawn. */
  shown: number;
  /** How far the strip is behind the clock because it was held. */
  lag: number;
  width: number;
}

interface Engine {
  /** Draw now, and run or stop the loop to suit the scene. */
  sync: () => void;
  /** The beat under a horizontal position in the strip, if it had traffic. */
  beatAt: (x: number) => number | null;
  /** Horizontal position of a beat's spike. */
  spikeX: (slot: number) => number;
  /** Beats with traffic whose spike is on screen, oldest first. */
  visibleBeats: () => number[];
}

interface Picked {
  slot: number;
  x: number;
  /** How it was picked, which says how to open it. */
  by: "pointer" | "touch" | "keyboard";
}

interface HeartbeatProps {
  projectId: string;
  /** The traces of the list, newest first. */
  traces: readonly Trace[];
  /** When the list was last read, in epoch milliseconds. */
  at: number;
  live: boolean;
  /** False until the first page has arrived. */
  ready: boolean;
  stale?: boolean;
}

const clock = new Intl.DateTimeFormat(undefined, { hour: "2-digit", minute: "2-digit", second: "2-digit", hourCycle: "h23" });

function traceLabel(trace: Trace): string {
  return trace.name?.trim() || "Unnamed trace";
}

/** "the failed one", "the slowest", or "it" for a single request. */
function opensWhat(beat: Beat): string {
  if (beat.traces.length === 1) {
    return "it";
  }

  return beat.errors > 0 ? "the failed one" : "the slowest";
}

function describeBeat(beat: Beat, now: number): string {
  const first = beat.traces[0]!;
  const parts = [plural(beat.traces.length, "request"), formatAgo(first.startedAt, now)];
  if (beat.errors > 0) {
    parts.push(`${formatCount(beat.errors)} failed`);
  }

  const duration = first.durationMs !== null ? `, ${formatDuration(first.durationMs)}` : "";
  return `${parts.join(", ")}. ${traceLabel(first)}${duration}. Enter opens ${opensWhat(beat)}.`;
}

/**
 * The Heartbeat: the project's traffic as an ECG drawn on a dot matrix. Each
 * beat is five seconds of requests: taller with more of them, amber when they
 * were slower than usual, red when one failed, and flat when there were none.
 * Hover or arrow keys pick a beat; a click or Enter opens its request.
 */
export function Heartbeat({ projectId, traces, at, live, ready, stale = false }: HeartbeatProps) {
  const router = useRouter();
  const frameRef = useRef<HTMLDivElement>(null);
  const canvasRef = useRef<HTMLCanvasElement>(null);
  const engine = useRef<Engine | null>(null);
  const pointerInside = useRef(false);
  const lastPointer = useRef<string>("mouse");
  const [width, setWidth] = useState(0);
  const [hover, setHover] = useState<Picked | null>(null);
  const [picked, setPicked] = useState<Picked | null>(null);
  const [announcement, setAnnouncement] = useState("");
  const [palette, setPalette] = useState<Palette>(FALLBACK);
  const hintId = useId();

  const beats = useMemo(() => groupBeats(traces), [traces]);
  const usual = useMemo(() => usualDuration(traces), [traces]);
  const stats = useMemo(() => readout(traces, at - DELAY_MS), [traces, at]);
  const colors = useMemo(() => {
    const map = new Map<number, string>();
    for (const beat of beats.values()) {
      map.set(beat.slot, beat.errors > 0 ? palette.error : mixHex(palette.pulse, palette.warn, slowness(usualDuration(beat.traces), usual)));
    }

    return map;
  }, [beats, usual, palette]);

  const spanMs = (width / STEP) * COLUMN_MS;
  const quiet = ready && width > 0 && !hasTraffic(traces, at - DELAY_MS - spanMs, at);
  const focus = picked ?? hover;
  const focusBeat = focus !== null ? beats.get(focus.slot) : undefined;

  const scene = useRef<Scene>({
    beats,
    colors,
    live,
    at,
    ready,
    quiet,
    focus: null,
    hold: false,
    shown: 0,
    lag: 0,
    width: 0,
  });

  useLayoutEffect(() => {
    const s = scene.current;
    s.beats = beats;
    s.colors = colors;
    s.live = live;
    s.at = at;
    s.ready = ready;
    s.quiet = quiet;
    s.focus = focusBeat !== undefined && focus !== null ? focus.slot : null;
    s.hold = pointerInside.current || picked !== null;
    engine.current?.sync();
  });

  useEffect(() => {
    const frame = frameRef.current;
    const canvas = canvasRef.current;
    const ctx = canvas?.getContext("2d");
    if (!frame || !canvas || !ctx) {
      return;
    }

    const tones = readPalette();
    setPalette(tones);
    const s = scene.current;
    const reduced = window.matchMedia("(prefers-reduced-motion: reduce)");
    let raf = 0;
    let last = 0;
    let onScreen = true;
    let dpr = 1;
    let grid: HTMLCanvasElement | null = null;
    const runs = new Map<number, Run>();
    let runsOf: Map<number, Beat> | null = null;

    const xOf = (t: number) => s.width - STEP / 2 - (s.shown - t) * PX_PER_MS;

    const buildGrid = () => {
      const cols = Math.ceil(s.width / STEP) + 3;
      const sheet = document.createElement("canvas");
      sheet.width = Math.max(1, Math.round(cols * STEP * dpr));
      sheet.height = Math.max(1, Math.round(HEIGHT * dpr));
      const g = sheet.getContext("2d");
      if (g) {
        g.scale(dpr, dpr);
        g.fillStyle = tones.dot;
        g.beginPath();
        for (let c = 0; c < cols; c++) {
          for (let r = 0; r < ROWS; r++) {
            const x = c * STEP + STEP / 2;
            const y = r * STEP + STEP / 2;
            g.moveTo(x + GRID_RADIUS, y);
            g.arc(x, y, GRID_RADIUS, 0, Math.PI * 2);
          }
        }

        g.fill();
      }

      grid = sheet;
    };

    const paint = (time: number) => {
      const moving = s.live && !reduced.matches;
      if (moving) {
        const dt = last > 0 ? Math.min(100, Math.max(0, time - last)) : 0;
        if (s.hold) {
          s.lag += dt;
        } else {
          s.lag *= Math.exp(-dt / CATCH_UP_MS);
          if (s.lag < 1) {
            s.lag = 0;
          }
        }

        if (s.lag > MAX_LAG_MS) {
          s.lag = 0;
        }

        s.shown = Date.now() - DELAY_MS - s.lag;
      } else if (!s.hold || s.shown === 0) {
        s.lag = 0;
        s.shown = s.at - DELAY_MS;
      }

      const w = s.width;
      ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
      ctx.clearRect(0, 0, w, HEIGHT);
      if (w <= 0) {
        return;
      }

      const lastCol = Math.floor(s.shown / COLUMN_MS);
      const firstCol = lastCol - Math.ceil(w / STEP) - 1;

      if (s.focus !== null) {
        const left = xOf(s.focus * COLS_PER_BEAT * COLUMN_MS) - STEP / 2;
        ctx.fillStyle = "rgb(255 255 255 / 0.05)";
        ctx.beginPath();
        ctx.roundRect(left, 0, COLS_PER_BEAT * STEP, HEIGHT, 4);
        ctx.fill();
      }

      if (grid) {
        ctx.drawImage(grid, xOf(firstCol * COLUMN_MS) - STEP / 2, 0, grid.width / dpr, HEIGHT);
      }

      if (runsOf !== s.beats || runs.size > 4 * (lastCol - firstCol)) {
        runs.clear();
        runsOf = s.beats;
      }

      const paths = new Map<number | null, Path2D>();
      for (let col = firstCol; col <= lastCol; col++) {
        let run = runs.get(col);
        if (run === undefined) {
          run = columnRun(col, s.beats, STRIP);
          runs.set(col, run);
        }

        let path = paths.get(run.slot);
        if (path === undefined) {
          path = new Path2D();
          paths.set(run.slot, path);
        }

        const x = xOf(col * COLUMN_MS);
        for (let row = run.top; row <= run.bottom; row++) {
          const y = row * STEP + STEP / 2;
          path.moveTo(x + LIT_RADIUS, y);
          path.arc(x, y, LIT_RADIUS, 0, Math.PI * 2);
        }
      }

      for (const [slot, path] of paths) {
        if (slot === null) {
          ctx.fillStyle = s.ready && !s.quiet ? tones.pulse : tones.quiet;
          ctx.globalAlpha = s.ready && !s.quiet ? 0.35 : 0.7;
        } else {
          ctx.fillStyle = s.colors.get(slot) ?? tones.pulse;
          ctx.globalAlpha = s.focus === null || s.focus === slot ? 1 : 0.4;
        }

        ctx.fill(path);
      }

      ctx.globalAlpha = 1;

      // Older dots fade out to the left, like the trail of a monitor's sweep.
      const fade = ctx.createLinearGradient(0, 0, Math.min(w * 0.5, 420), 0);
      fade.addColorStop(0, "rgb(0 0 0 / 0.08)");
      fade.addColorStop(1, "rgb(0 0 0 / 1)");
      ctx.globalCompositeOperation = "destination-in";
      ctx.fillStyle = fade;
      ctx.fillRect(0, 0, w, HEIGHT);
      ctx.globalCompositeOperation = "source-over";

      // The pen: the newest dot glows while the strip is live.
      const head = runs.get(lastCol);
      if (head && s.ready && moving) {
        const x = xOf(lastCol * COLUMN_MS);
        const y = head.top * STEP + STEP / 2;
        const color = head.slot === null ? (s.quiet ? tones.quiet : tones.pulse) : (s.colors.get(head.slot) ?? tones.pulse);
        const glow = ctx.createRadialGradient(x, y, 0, x, y, 9);
        glow.addColorStop(0, `${color}99`);
        glow.addColorStop(1, `${color}00`);
        ctx.fillStyle = glow;
        ctx.fillRect(x - 9, y - 9, 18, 18);
        ctx.fillStyle = mixHex(color, "#ffffff", 0.45);
        ctx.beginPath();
        ctx.arc(x, y, 2.2, 0, Math.PI * 2);
        ctx.fill();
      }
    };

    const tick = (time: number) => {
      paint(time);
      last = time;
      raf = requestAnimationFrame(tick);
    };

    const sync = () => {
      const run = s.live && !reduced.matches && onScreen && !document.hidden;
      if (run) {
        if (raf === 0) {
          last = 0;
          raf = requestAnimationFrame(tick);
        }

        return;
      }

      if (raf !== 0) {
        cancelAnimationFrame(raf);
        raf = 0;
      }

      paint(performance.now());
    };

    const resize = () => {
      const w = Math.round(frame.clientWidth);
      dpr = Math.min(2, window.devicePixelRatio || 1);
      canvas.width = Math.max(1, Math.round(w * dpr));
      canvas.height = Math.round(HEIGHT * dpr);
      s.width = w;
      buildGrid();
      setWidth(w);
      if (raf === 0) {
        paint(performance.now());
      }
    };

    engine.current = {
      sync,
      beatAt: (x) => {
        const t = s.shown - (s.width - STEP / 2 - x) / PX_PER_MS;
        const slot = Math.floor(Math.round(t / COLUMN_MS) / COLS_PER_BEAT);
        return s.beats.has(slot) ? slot : null;
      },
      spikeX: (slot) => xOf((slot * COLS_PER_BEAT + SPIKE_COL) * COLUMN_MS),
      visibleBeats: () =>
        [...s.beats.keys()]
          .filter((slot) => {
            const x = xOf((slot * COLS_PER_BEAT + SPIKE_COL) * COLUMN_MS);
            return x >= 0 && x <= s.width;
          })
          .sort((a, b) => a - b),
    };

    const resizer = new ResizeObserver(resize);
    resizer.observe(frame);
    const watcher = new IntersectionObserver((entries) => {
      onScreen = entries.some((entry) => entry.isIntersecting);
      sync();
    });
    watcher.observe(frame);
    document.addEventListener("visibilitychange", sync);
    reduced.addEventListener("change", sync);
    resize();
    sync();

    return () => {
      cancelAnimationFrame(raf);
      raf = 0;
      resizer.disconnect();
      watcher.disconnect();
      document.removeEventListener("visibilitychange", sync);
      reduced.removeEventListener("change", sync);
      engine.current = null;
    };
  }, []);

  const xIn = (clientX: number) => clientX - (canvasRef.current?.getBoundingClientRect().left ?? 0);

  const pick = (slot: number | null, by: Picked["by"]) => {
    const e = engine.current;
    if (slot === null || e === null) {
      setPicked(null);
      return;
    }

    setPicked({ slot, x: e.spikeX(slot), by });
    const beat = beats.get(slot);
    if (by === "keyboard" && beat) {
      setAnnouncement(describeBeat(beat, Date.now()));
    }
  };

  const open = (slot: number, newTab: boolean) => {
    const trace = beats.get(slot)?.traces[0];
    if (!trace) {
      return;
    }

    const href = traceHref(projectId, trace);
    if (newTab) {
      window.open(withBasePath(href), "_blank", "noopener");
    } else {
      router.push(href);
    }
  };

  const onPointerEnter = (event: PointerEvent<HTMLDivElement>) => {
    lastPointer.current = event.pointerType;
    pointerInside.current = true;
    scene.current.hold = true;
  };

  const onPointerMove = (event: PointerEvent<HTMLDivElement>) => {
    lastPointer.current = event.pointerType;
    if (event.pointerType === "touch") {
      return;
    }

    const e = engine.current;
    const slot = e?.beatAt(xIn(event.clientX)) ?? null;
    if (slot !== (hover?.slot ?? null)) {
      setHover(slot === null || e === null ? null : { slot, x: e.spikeX(slot), by: "pointer" });
    }
  };

  const onPointerLeave = () => {
    pointerInside.current = false;
    scene.current.hold = picked !== null;
    setHover(null);
  };

  const onPointerDown = (event: PointerEvent<HTMLDivElement>) => {
    lastPointer.current = event.pointerType;
  };

  const onClick = (event: MouseEvent<HTMLDivElement>) => {
    const slot = engine.current?.beatAt(xIn(event.clientX)) ?? null;
    if (lastPointer.current === "touch") {
      // A tap shows the beat first; a second tap on it opens the request.
      if (slot !== null && picked?.slot === slot) {
        open(slot, false);
      } else {
        pick(slot, "touch");
      }

      return;
    }

    if (slot !== null) {
      open(slot, event.metaKey || event.ctrlKey);
    }
  };

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    const e = engine.current;
    if (e === null) {
      return;
    }

    const visible = e.visibleBeats();
    const current = picked !== null ? visible.indexOf(picked.slot) : -1;
    let next: number | undefined;
    switch (event.key) {
      case "ArrowLeft":
        next = current === -1 ? visible.at(-1) : visible[Math.max(0, current - 1)];
        break;
      case "ArrowRight":
        next = current === -1 ? visible.at(-1) : visible[Math.min(visible.length - 1, current + 1)];
        break;
      case "Home":
        next = visible[0];
        break;
      case "End":
        next = visible.at(-1);
        break;
      case "Enter":
        if (picked !== null) {
          event.preventDefault();
          open(picked.slot, event.metaKey || event.ctrlKey);
        }

        return;
      case "Escape":
        if (picked !== null) {
          event.preventDefault();
          pick(null, "keyboard");
          setAnnouncement("");
        }

        return;
      default:
        return;
    }

    event.preventDefault();
    if (next === undefined) {
      setAnnouncement(quiet ? "No signal: no requests on the strip." : "No requests on the strip yet.");
      return;
    }

    pick(next, "keyboard");
  };

  const onBlur = () => {
    pick(null, "keyboard");
    setAnnouncement("");
  };

  const by = hover === null ? picked?.by : "pointer";
  const action = by === "touch" ? "Tap again" : by === "keyboard" ? "Enter" : "Click";

  return (
    <section className={stale ? `${styles.heartbeat} ${styles.stale}` : styles.heartbeat} aria-label="Heartbeat">
      <div
        ref={frameRef}
        className={hover !== null ? `${styles.frame} ${styles.pointing}` : styles.frame}
        tabIndex={0}
        role="group"
        aria-label="Heartbeat of recent requests"
        aria-describedby={hintId}
        onPointerEnter={onPointerEnter}
        onPointerMove={onPointerMove}
        onPointerLeave={onPointerLeave}
        onPointerDown={onPointerDown}
        onClick={onClick}
        onKeyDown={onKeyDown}
        onBlur={onBlur}
      >
        <canvas ref={canvasRef} className={styles.canvas} aria-hidden="true" />
        {quiet && (
          <p className={styles.noSignal}>
            <span className={styles.noSignalTitle}>No signal</span>
            <span className={styles.noSignalText}>Requests show up here as they arrive.</span>
          </p>
        )}
        {focus !== null && focusBeat !== undefined && (
          <div
            className={styles.tooltip}
            style={{ left: Math.min(Math.max(focus.x, 116), Math.max(116, width - 116)) }}
            aria-hidden="true"
          >
            <p className={styles.tipHead}>
              {plural(focusBeat.traces.length, "request")}
              <span className={styles.tipTime}>{clock.format(focusBeat.slot * COLS_PER_BEAT * COLUMN_MS)}</span>
            </p>
            <ul className={styles.tipRows}>
              {focusBeat.traces.slice(0, TOOLTIP_ROWS).map((trace) => (
                <li key={trace.traceId}>
                  <span className={trace.status === "error" ? styles.tipFailed : styles.tipOk} aria-hidden="true" />
                  <span className={styles.tipName}>{traceLabel(trace)}</span>
                  <span className="num">{trace.durationMs !== null ? formatDuration(trace.durationMs) : "–"}</span>
                </li>
              ))}
            </ul>
            {focusBeat.traces.length > TOOLTIP_ROWS && (
              <p className={styles.tipMore}>and {formatCount(focusBeat.traces.length - TOOLTIP_ROWS)} more</p>
            )}
            <p className={styles.tipAction}>
              {action} opens {opensWhat(focusBeat)}
            </p>
          </div>
        )}
      </div>

      <div className={stats.count > 0 ? styles.readout : `${styles.readout} ${styles.idle}`}>
        <p className={styles.rate}>
          <span className={styles.rateValue}>{ready ? formatCount(stats.count) : "–"}</span>
          <span className={styles.rateUnit}>{stats.count === 1 ? "request" : "requests"} a minute</span>
        </p>
        <p className={styles.line}>
          {stats.errors > 0 ? (
            <span className={styles.failures}>
              <span className={styles.errorDot} aria-hidden="true" />
              {formatCount(stats.errors)} failed
            </span>
          ) : (
            "No failures"
          )}
        </p>
        <p className={styles.line}>
          Median <span className="num">{stats.medianMs !== null ? formatDuration(stats.medianMs) : "–"}</span>
        </p>
      </div>

      <p id={hintId} className="visually-hidden">
        Each beat is five seconds of requests: taller with more of them, amber when slower than usual, red when one failed. Left
        and right arrow keys pick a beat, Enter opens its request.
      </p>
      <p className="visually-hidden" aria-live="polite">
        {announcement}
      </p>
    </section>
  );
}
