/**
 * The ECG shape behind Pulse's dot-matrix motif: the logo, the sign-in page,
 * empty states and the Heartbeat all draw this waveform onto a grid of dots.
 */

interface Wave {
  /** Centre within one beat, 0–1. */
  at: number;
  /** Height, as a share of the R peak. */
  height: number;
  /** Width (standard deviation), as a share of one beat. */
  width: number;
}

/** P wave, QRS complex and T wave of one heartbeat. */
const BEAT: readonly Wave[] = [
  { at: 0.18, height: 0.12, width: 0.022 },
  { at: 0.3, height: -0.14, width: 0.008 },
  { at: 0.335, height: 1, width: 0.011 },
  { at: 0.37, height: -0.28, width: 0.01 },
  { at: 0.58, height: 0.24, width: 0.04 },
];

/** The waveform at phase t (any real number; one beat per unit), from about -0.3 to 1. */
export function ecg(t: number): number {
  const phase = t - Math.floor(t);
  let value = 0;
  for (const wave of BEAT) {
    const d = (phase - wave.at) / wave.width;
    value += wave.height * Math.exp(-0.5 * d * d);
  }

  return value;
}

export interface Dot {
  col: number;
  row: number;
}

export interface EcgGridOptions {
  cols: number;
  rows: number;
  /** Number of beats across the grid. */
  beats: number;
  /** Row of the flat line; defaults to two thirds of the way down. */
  baseline?: number;
  /** Rows from the baseline to the R peak; defaults to reaching the top row. */
  amplitude?: number;
  /** Phase of the first column, in beats. */
  offset?: number;
}

/**
 * The dots of a grid that the waveform passes through. Each column lights
 * every row between the lowest and highest point of the curve within it, so
 * steep strokes (the QRS spike) become solid vertical runs, as on a monitor.
 */
export function ecgDots({ cols, rows, beats, baseline, amplitude, offset = 0 }: EcgGridOptions): Dot[] {
  const base = baseline ?? Math.round((rows - 1) * (2 / 3));
  const scale = amplitude ?? base;
  const samples = 12;
  const dots: Dot[] = [];
  for (let col = 0; col < cols; col++) {
    let low = Infinity;
    let high = -Infinity;
    for (let s = 0; s <= samples; s++) {
      const x = col - 0.5 + s / samples;
      const y = base - ecg(offset + (x / cols) * beats) * scale;
      low = Math.min(low, y);
      high = Math.max(high, y);
    }

    const top = Math.max(0, Math.round(low));
    const bottom = Math.min(rows - 1, Math.round(high));
    for (let row = top; row <= bottom; row++) {
      dots.push({ col, row });
    }
  }

  return dots;
}
