import type { Feedback, Rating } from "@/lib/api/types";
import { ratingLabel } from "@/lib/feedback";
import { formatCount, formatDateTime, plural } from "@/lib/format";
import styles from "./Rating.module.css";

/** A thumbs up, or the same drawing upside down. Always beside words, seen or for screen readers. */
export function Thumb({ rating }: { rating: Rating }) {
  return (
    <svg className={styles.thumb} data-rating={rating} viewBox="0 0 16 16" aria-hidden="true" focusable="false">
      <g transform={rating === "down" ? "matrix(1 0 0 -1 0 16)" : undefined} fill="currentColor">
        <rect x="1.5" y="7" width="2.75" height="7" rx="0.9" />
        <path d="M5.5 7.1 8 1.9c.1-.3.4-.4.7-.4 1 0 1.8.8 1.8 1.8v2.6h2.6c1 0 1.7.9 1.5 1.9l-.8 4.7c-.2.9-.9 1.5-1.8 1.5H6.6c-.6 0-1.1-.5-1.1-1.1V7.1Z" />
      </g>
    </svg>
  );
}

/** The rating of a trace in a list: a thumb, with its words for screen readers and on hover. */
export function RatingMark({ feedback }: { feedback: Feedback }) {
  const text = `Rated ${ratingLabel(feedback.rating).toLowerCase()}${feedback.comment === null ? "" : ", with a comment"}`;
  return (
    <span className={styles.mark} title={text}>
      <Thumb rating={feedback.rating} />
      <span className="visually-hidden">{text}</span>
    </span>
  );
}

/** How many answers were rated up and down; a side without ratings is left out. */
export function RatingCounts({ up, down }: { up: number; down: number }) {
  return (
    <span className={styles.counts}>
      {(["up", "down"] as const).map((rating) => {
        const count = rating === "up" ? up : down;
        const text = `${plural(count, "answer")} rated ${ratingLabel(rating).toLowerCase()}`;
        return (
          count > 0 && (
            <span key={rating} className={`num ${styles.mark}`} title={text}>
              <Thumb rating={rating} />
              <span aria-hidden="true">{formatCount(count)}</span>
              <span className="visually-hidden">{text}</span>
            </span>
          )
        );
      })}
    </span>
  );
}

/** What a person thought of an answer, in their own words when they wrote any. */
export function FeedbackNote({ feedback, className }: { feedback: Feedback; className?: string }) {
  return (
    <div className={[styles.note, className].filter(Boolean).join(" ")}>
      <Thumb rating={feedback.rating} />
      <div className={styles.noteText}>
        <p className={styles.noteHead}>
          <span className={styles.noteRating}>Rated {ratingLabel(feedback.rating).toLowerCase()}</span>
          <time dateTime={feedback.ratedAt}>{formatDateTime(feedback.ratedAt)}</time>
        </p>
        {feedback.comment !== null && <p className={styles.comment}>{feedback.comment}</p>}
      </div>
    </div>
  );
}
