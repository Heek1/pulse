import type { Metadata } from "next";
import Link from "next/link";
import { DocsShell } from "@/components/docs/DocsShell";
import styles from "@/components/docs/Docs.module.css";
import { MarkdownInlines } from "@/components/docs/Markdown";
import { DECISIONS_FOLDER, DECISIONS_HREF, decisions, githubHref, pageHref, SITE_URL } from "@/lib/docs/catalog";
import type { Inline } from "@/lib/docs/markdown";

const DESCRIPTION = "Every architecture decision behind Pulse, with its context and its consequences.";

export const metadata: Metadata = {
  title: { absolute: "Decisions · Pulse docs" },
  description: DESCRIPTION,
  alternates: { canonical: `${SITE_URL}${DECISIONS_HREF}` },
  openGraph: { title: "Pulse decisions", description: DESCRIPTION },
};

/**
 * What a status adds to "accepted", such as "the refusal of gRPC is replaced by 0043";
 * nothing when the decision simply stands.
 */
function statusNote(status: readonly Inline[]): readonly Inline[] {
  const [first, ...rest] = status;
  if (first?.type === "text") {
    const at = first.value.indexOf(";");
    if (at >= 0) {
      return [{ type: "text", value: first.value.slice(at + 1).trimStart() }, ...rest];
    }
    if (first.value.trim() === "accepted" && rest.length === 0) {
      return [];
    }
  }
  return status;
}

/** Every decision record, in the order it was made (docs/decisions/0047-docs-site.md). */
export default function DecisionsIndex() {
  const all = decisions();
  const first = all[0];

  return (
    <DocsShell place={{ at: "decisions" }}>
      <h1 className={styles.title}>Decisions</h1>
      <p className={styles.lead}>
        Why Pulse is built the way it is: {all.length} records, each with its context, the decision and its
        consequences.
      </p>
      <p>
        When a later decision changes an earlier one, the earlier one says so under its title. New records start from
        the <a href={githubHref(`${DECISIONS_FOLDER}/0000-template.md`)}>template</a>
        {first ? (
          <>
            , as <Link href={pageHref(first)}>the first decision</Link> explains
          </>
        ) : null}
        .
      </p>
      <ol className={styles.decisions}>
        {all.map((decision) => {
          const note = statusNote(decision.status);
          return (
            <li key={decision.slug}>
              <span className={styles.decisionNumber}>{decision.number}</span>
              <span>
                <Link className={styles.decisionTitle} href={pageHref(decision)}>
                  {decision.title}
                </Link>
                {note.length > 0 ? (
                  <span className={styles.decisionNote}>
                    <MarkdownInlines nodes={note} file={decision.file} />
                  </span>
                ) : null}
              </span>
              <time className={styles.decisionDate} dateTime={decision.date}>
                {decision.date}
              </time>
            </li>
          );
        })}
      </ol>
    </DocsShell>
  );
}
