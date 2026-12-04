import type { FormEvent, ReactNode, TableHTMLAttributes } from "react";
import styles from "./Page.module.css";

/** The top of a page: its name, what it is for, and its main actions. */
export function PageHeader({ title, description, actions }: { title: ReactNode; description?: ReactNode; actions?: ReactNode }) {
  return (
    <header className={styles.header}>
      <div className={styles.headerText}>
        <h1 className={styles.title}>{title}</h1>
        {description && <p className={styles.description}>{description}</p>}
      </div>
      {actions && <div className={styles.actions}>{actions}</div>}
    </header>
  );
}

/** A part of a page, divided from the previous one by a hairline. */
export function Section({
  title,
  description,
  actions,
  children,
  labelledBy,
}: {
  title: string;
  description?: ReactNode;
  actions?: ReactNode;
  children: ReactNode;
  labelledBy: string;
}) {
  return (
    <section className={styles.section} aria-labelledby={labelledBy}>
      <div className={styles.sectionHead}>
        <div className={styles.headerText}>
          <h2 id={labelledBy} className={styles.sectionTitle}>
            {title}
          </h2>
          {description && <p className={styles.description}>{description}</p>}
        </div>
        {actions && <div className={styles.actions}>{actions}</div>}
      </div>
      {children}
    </section>
  );
}

/** A data table that scrolls sideways on narrow screens instead of squeezing. */
export function Table({ label, className, ...props }: TableHTMLAttributes<HTMLTableElement> & { label: string }) {
  return (
    <div className={styles.tableWrap} role="region" aria-label={label} tabIndex={0}>
      <table {...props} className={[styles.table, className].filter(Boolean).join(" ")} />
    </div>
  );
}

/** A form laid out as a column of fields with the actions below. */
export function FormStack({ children, onSubmit }: { children: ReactNode; onSubmit: (event: FormEvent<HTMLFormElement>) => void }) {
  return (
    <form className={styles.form} onSubmit={onSubmit} noValidate>
      {children}
    </form>
  );
}
