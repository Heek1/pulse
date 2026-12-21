import type { Metadata } from "next";
import Link from "next/link";
import { Fragment } from "react";
import { DOCS_HREF, DocsShell } from "@/components/docs/DocsShell";
import styles from "@/components/docs/Docs.module.css";
import { REPOSITORY_URL } from "@/lib/demo/mode";
import { DECISIONS_HREF, decisions, pageHref, pageName, SECTIONS, SITE_URL } from "@/lib/docs/catalog";
import { slugger } from "@/lib/docs/markdown";

const DESCRIPTION =
  "Pulse's documentation: the Python, TypeScript and .NET SDKs, the ingest and dashboard APIs, running and securing Pulse, and the decisions behind it.";

export const metadata: Metadata = {
  title: { absolute: "Pulse docs" },
  description: DESCRIPTION,
  alternates: { canonical: `${SITE_URL}${DOCS_HREF}` },
  openGraph: { title: "Pulse docs", description: DESCRIPTION },
};

/** The docs' front page (docs/decisions/0047-docs-site.md): every guide, and the latest decisions. */
export default function DocsHome() {
  const slug = slugger();
  const all = decisions();
  const latest = all.slice(-3).reverse();

  return (
    <DocsShell place={{ at: "home" }}>
      <h1 className={styles.title}>Pulse docs</h1>
      <p className={styles.lead}>
        How to send traces from your app, how to run Pulse, and why it is built the way it is. Every page here is a
        Markdown file in the repository.
      </p>
      <p>
        New to Pulse? The <a href={`${REPOSITORY_URL}#quick-start`}>quick start</a> runs it with one command, and the{" "}
        <Link href="/projects/demo/traces">live demo</Link> shows it with simulated traffic.
      </p>

      {SECTIONS.map((section) => (
        <Fragment key={section.title}>
          <h2 id={slug(section.title)}>{section.title}</h2>
          <ul className={styles.pageList}>
            {section.pages.map((page) => (
              <li key={page.slug}>
                <Link className={styles.pageLink} href={pageHref(page)}>
                  {page.title}
                </Link>
                <p>{page.summary}</p>
              </li>
            ))}
          </ul>
        </Fragment>
      ))}

      <h2 id="decisions">Decisions</h2>
      <p>
        {all.length} records of why Pulse is built the way it is, each with its context and consequences.{" "}
        <Link href={DECISIONS_HREF}>See all decisions</Link>.
      </p>
      <ul className={styles.pageList}>
        {latest.map((decision) => (
          <li key={decision.slug}>
            <Link className={styles.pageLink} href={pageHref(decision)}>
              {pageName(decision)}
            </Link>
            <p>{decision.date}</p>
          </li>
        ))}
      </ul>
    </DocsShell>
  );
}
