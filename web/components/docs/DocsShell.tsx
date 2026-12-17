import Link from "next/link";
import type { ReactNode } from "react";
import { Logo } from "@/components/brand/Logo";
import landing from "@/components/landing/Landing.module.css";
import { REPOSITORY_URL } from "@/lib/demo/mode";
import {
  DECISIONS_HREF,
  DECISIONS_TITLE,
  type Decision,
  type DocsPage,
  githubHref,
  neighbours,
  pageHref,
  SECTIONS,
} from "@/lib/docs/catalog";
import styles from "./Docs.module.css";

export interface TocEntry {
  readonly id: string;
  readonly text: string;
}

/** Where a page is: the docs' front page, the decisions index, or a page from the catalog. */
export type DocsPlace = { readonly at: "home" } | { readonly at: "decisions" } | { readonly at: "page"; readonly page: DocsPage };

export const DOCS_HREF = "/docs/";

function isDecision(page: DocsPage): page is Decision {
  return "number" in page;
}

/** The frame of every docs page: the site's header, the navigation, the page and its end. */
export function DocsShell({ place, toc = [], children }: { place: DocsPlace; toc?: readonly TocEntry[]; children: ReactNode }) {
  const page = place.at === "page" ? place.page : undefined;
  const { previous, next } = page ? neighbours(page) : {};

  return (
    <>
      <a className="skip-link" href="#main">
        Skip to content
      </a>
      <header className={landing.top}>
        <Link href="/" className={landing.brand} aria-label="Pulse home">
          <Logo compact />
        </Link>
        <nav className={landing.nav} aria-label="Pulse">
          <Link href={DOCS_HREF} className={styles.navCurrent} aria-current={place.at === "home" ? "page" : "true"}>
            Docs
          </Link>
          <Link href="/projects/demo/traces">Live demo</Link>
          <a href={REPOSITORY_URL}>GitHub</a>
        </nav>
      </header>

      <div className={styles.layout}>
        <details className={styles.mobileNav}>
          <summary>All docs pages</summary>
          {/* Only one of the two lists is shown at a time, so only one is read out. */}
          <nav aria-label="Docs">
            <PageNav place={place} />
          </nav>
        </details>
        <nav className={styles.sideNav} aria-label="Docs">
          <PageNav place={place} />
        </nav>

        <main id="main" className={styles.main}>
          <article className={styles.article}>{children}</article>

          {page ? (
            <footer className={styles.pageEnd}>
              <a className={styles.edit} href={githubHref(page.file, "edit")}>
                Edit this page on GitHub
              </a>
              {previous || next ? (
                <nav className={styles.pager} aria-label={isDecision(page) ? "Other decisions" : "Other pages"}>
                  {previous ? (
                    <Link href={pageHref(previous)} rel="prev">
                      <span>Previous</span>
                      {pageName(previous)}
                    </Link>
                  ) : null}
                  {next ? (
                    <Link href={pageHref(next)} rel="next" className={styles.next}>
                      <span>Next</span>
                      {pageName(next)}
                    </Link>
                  ) : null}
                </nav>
              ) : null}
            </footer>
          ) : null}
        </main>

        {toc.length > 1 ? (
          <nav className={styles.toc} aria-labelledby="toc-title">
            <p id="toc-title" className={styles.tocTitle}>
              On this page
            </p>
            <ul>
              {toc.map((entry) => (
                <li key={entry.id}>
                  <a href={`#${entry.id}`}>{entry.text}</a>
                </li>
              ))}
            </ul>
          </nav>
        ) : null}
      </div>

      <footer className={landing.footer}>
        <p>Pulse is open source under the MIT licence. Built by Vladyslav Yuzevych.</p>
        <p className={landing.footerLinks}>
          <a href={REPOSITORY_URL}>Source on GitHub</a>
          <a href={`${REPOSITORY_URL}/blob/main/SECURITY.md`}>Report a vulnerability</a>
        </p>
      </footer>
    </>
  );
}

/** A page's name where it is listed: decisions keep their number. */
export function pageName(page: DocsPage): string {
  return isDecision(page) ? `${page.number}. ${page.title}` : page.title;
}

function NavLink({ href, current, children }: { href: string; current: boolean; children: ReactNode }) {
  return (
    <Link href={href} className={styles.navLink} aria-current={current ? "page" : undefined}>
      {children}
    </Link>
  );
}

/** The docs' sections and pages; on a decision, that decision is listed under the index. */
function PageNav({ place }: { place: DocsPlace }) {
  const current = place.at === "page" ? place.page.slug : place.at;
  const decision = place.at === "page" && isDecision(place.page) ? place.page : undefined;

  return (
    <>
      <ul className={styles.navList}>
        <li>
          <NavLink href={DOCS_HREF} current={current === "home"}>
            Overview
          </NavLink>
        </li>
      </ul>
      {SECTIONS.map((section) => (
        <div key={section.title}>
          <p className={styles.navTitle}>{section.title}</p>
          <ul className={styles.navList}>
            {section.pages.map((page) => (
              <li key={page.slug}>
                <NavLink href={pageHref(page)} current={current === page.slug}>
                  {page.title}
                </NavLink>
              </li>
            ))}
          </ul>
        </div>
      ))}
      <div>
        <p className={styles.navTitle}>{DECISIONS_TITLE}</p>
        <ul className={styles.navList}>
          <li>
            <NavLink href={DECISIONS_HREF} current={current === "decisions"}>
              All decisions
            </NavLink>
          </li>
          {decision ? (
            <li>
              <NavLink href={pageHref(decision)} current>
                {pageName(decision)}
              </NavLink>
            </li>
          ) : null}
        </ul>
      </div>
    </>
  );
}
