import { useId } from "react";
import { ecgDots, type EcgGridOptions } from "@/lib/ecg";
import styles from "./DotEcg.module.css";

const STEP = 8;

interface DotEcgProps extends EcgGridOptions {
  className?: string;
  /** Older dots, on the left, fade out like a monitor's sweep. */
  fade?: boolean;
  /** Dims the line, for "no signal" states. */
  muted?: boolean;
}

/**
 * The ECG drawn on a dot matrix, as a static picture. Decorative: hidden from
 * assistive technology, so the surrounding text must carry the meaning.
 */
export function DotEcg({ className, fade = true, muted = false, ...grid }: DotEcgProps) {
  const pattern = `grid-${useId().replace(/[^a-zA-Z0-9_-]/g, "")}`;
  const dots = ecgDots(grid);
  const width = grid.cols * STEP;
  const height = grid.rows * STEP;

  return (
    <svg
      className={[styles.ecg, muted ? styles.muted : "", className].filter(Boolean).join(" ")}
      viewBox={`0 0 ${width} ${height}`}
      preserveAspectRatio="xMinYMid meet"
      aria-hidden="true"
      focusable="false"
    >
      <defs>
        <pattern id={pattern} width={STEP} height={STEP} patternUnits="userSpaceOnUse">
          <circle className={styles.grid} cx={STEP / 2} cy={STEP / 2} r={1.1} />
        </pattern>
      </defs>
      <rect width={width} height={height} fill={`url(#${pattern})`} />
      {dots.map(({ col, row }) => (
        <circle
          key={`${col}:${row}`}
          className={styles.lit}
          cx={col * STEP + STEP / 2}
          cy={row * STEP + STEP / 2}
          r={2}
          opacity={fade ? (0.18 + 0.82 * (col / Math.max(1, grid.cols - 1)) ** 1.6).toFixed(3) : undefined}
        />
      ))}
    </svg>
  );
}
