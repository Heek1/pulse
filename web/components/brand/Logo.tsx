import styles from "./Logo.module.css";

const COLS = 9;
const ROWS = 5;
const STEP = 4;

/** One heartbeat on a 9 × 5 dot matrix: flat, P wave, the R spike, the S dip, T wave. */
const LIT = new Set(["0:3", "1:3", "2:2", "3:3", "4:0", "4:1", "4:2", "4:3", "5:4", "6:3", "7:2", "8:3"]);

/** The Pulse mark: a heartbeat on a dot matrix. */
export function LogoMark({ className }: { className?: string }) {
  const dots = [];
  for (let row = 0; row < ROWS; row++) {
    for (let col = 0; col < COLS; col++) {
      const lit = LIT.has(`${col}:${row}`);
      dots.push(
        <circle
          key={`${col}:${row}`}
          className={lit ? styles.lit : styles.dim}
          cx={col * STEP + STEP / 2}
          cy={row * STEP + STEP / 2}
          r={lit ? 1.45 : 0.9}
        />,
      );
    }
  }

  return (
    <svg
      className={[styles.mark, className].filter(Boolean).join(" ")}
      viewBox={`0 0 ${COLS * STEP} ${ROWS * STEP}`}
      aria-hidden="true"
      focusable="false"
    >
      {dots}
    </svg>
  );
}

/** The mark with the wordmark; `compact` drops the word on narrow screens. */
export function Logo({ className, compact = false }: { className?: string; compact?: boolean }) {
  return (
    <span className={[styles.logo, compact ? styles.compact : "", className].filter(Boolean).join(" ")}>
      <LogoMark />
      <span className={styles.word}>Pulse</span>
    </span>
  );
}
