import Link from "next/link";
import type { CSSProperties, ReactNode } from "react";
import { DotEcg } from "@/components/brand/DotEcg";
import { errorMessage } from "@/lib/api/client";
import { PROJECTS_HREF } from "@/lib/demo/mode";
import { Button } from "./Button";
import styles from "./States.module.css";

/** An empty page section: what is missing and the next step, over a flat line. */
export function EmptyState({ title, children, flatline = true }: { title: string; children?: ReactNode; flatline?: boolean }) {
  return (
    <section className={styles.empty}>
      {flatline && (
        <div className={styles.flatline}>
          <DotEcg cols={64} rows={5} beats={1} amplitude={0} baseline={2} muted />
        </div>
      )}
      <h2 className={styles.emptyTitle}>{title}</h2>
      {children && <div className={styles.emptyBody}>{children}</div>}
    </section>
  );
}

/** Something the user asked for that is not there, or not theirs to see. */
export function NotFoundState({ what }: { what: string }) {
  return (
    <EmptyState title={`This ${what} does not exist`}>
      <p>
        It may have been deleted, or it belongs to an organisation you are not a member of.{" "}
        <Link href={PROJECTS_HREF}>Go to your projects</Link>.
      </p>
    </EmptyState>
  );
}

/** A request that failed, with the API's explanation and a retry. */
export function ErrorState({ error, onRetry, title = "This could not be loaded" }: { error: unknown; onRetry?: () => void; title?: string }) {
  return (
    <section className={styles.errorState} role="alert">
      <h2 className={styles.emptyTitle}>{title}</h2>
      <p className={styles.muted}>{errorMessage(error)}</p>
      {onRetry && (
        <div>
          <Button onClick={onRetry}>Try again</Button>
        </div>
      )}
    </section>
  );
}

/** A placeholder in the shape of content that is loading. */
export function Skeleton({ width = "100%", height = 16, className }: { width?: string | number; height?: number; className?: string }) {
  const style: CSSProperties = { width, height };
  return <span className={[styles.skeleton, className].filter(Boolean).join(" ")} style={style} aria-hidden="true" />;
}

/** Rows of placeholders, with one announcement for screen readers. */
export function SkeletonRows({ rows = 5, label = "Loading" }: { rows?: number; label?: string }) {
  return (
    <div className={styles.rows} role="status">
      <span className="visually-hidden">{label}</span>
      {Array.from({ length: rows }, (_, i) => (
        <Skeleton key={i} height={20} width={`${92 - ((i * 17) % 30)}%`} />
      ))}
    </div>
  );
}

type Tone = "info" | "success" | "warn" | "error";

/** A short message in the flow of a page. Errors are announced at once. */
export function Notice({ tone = "info", children }: { tone?: Tone; children: ReactNode }) {
  return (
    <div className={`${styles.notice} ${styles[tone]}`} role={tone === "error" ? "alert" : "status"}>
      {children}
    </div>
  );
}

/** A small label, such as a role or a key's state. */
export function Badge({ tone = "neutral", children }: { tone?: "neutral" | "live" | "error" | "warn"; children: ReactNode }) {
  return <span className={`${styles.badge} ${styles[`badge-${tone}`]}`}>{children}</span>;
}
