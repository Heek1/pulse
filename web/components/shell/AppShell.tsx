"use client";

import Link from "next/link";
import { useParams, usePathname } from "next/navigation";
import { useEffect, useRef, type ReactNode } from "react";
import { Logo } from "@/components/brand/Logo";
import { CommandPalette } from "@/components/palette/CommandPalette";
import { findProject, useMe } from "@/components/providers/MeProvider";
import { DEMO, REPOSITORY_URL } from "@/lib/demo/mode";
import { ProjectSwitcher } from "./ProjectSwitcher";
import { UserMenu } from "./UserMenu";
import styles from "./Shell.module.css";

/** Where the root page sends the user: the project they looked at last. */
export const LAST_PROJECT_KEY = "pulse:last-project";

function ProjectNav({ projectId }: { projectId: string }) {
  const pathname = usePathname();
  const nav = useRef<HTMLElement>(null);

  // On a phone the pills scroll sideways; bring the current one into view.
  useEffect(() => {
    const frame = nav.current;
    const pill = frame?.querySelector<HTMLElement>('[aria-current="page"]');
    if (!frame || !pill || frame.scrollWidth <= frame.clientWidth) {
      return;
    }

    const room = frame.getBoundingClientRect();
    const box = pill.getBoundingClientRect();
    if (box.right > room.right) {
      frame.scrollLeft += box.right - room.right + 16;
    } else if (box.left < room.left) {
      frame.scrollLeft -= room.left - box.left + 16;
    }
  }, [pathname]);

  const items = [
    { href: `/projects/${projectId}/traces`, label: "Traces" },
    { href: `/projects/${projectId}/sessions`, label: "Sessions" },
    { href: `/projects/${projectId}/users`, label: "Users" },
    { href: `/projects/${projectId}/errors`, label: "Errors" },
    { href: `/projects/${projectId}/models`, label: "Models" },
    { href: `/projects/${projectId}/prompts`, label: "Prompts" },
    { href: `/projects/${projectId}/ask`, label: "Ask" },
    { href: `/projects/${projectId}/privacy`, label: "Privacy" },
    { href: `/projects/${projectId}/budget`, label: "Budget" },
    { href: `/projects/${projectId}/alerts`, label: "Alerts" },
    { href: `/projects/${projectId}/evals`, label: "Evals" },
    { href: `/projects/${projectId}/settings`, label: "Settings" },
  ];

  return (
    <nav ref={nav} className={styles.nav} aria-label="Project">
      <ul className={styles.pills}>
        {items.map((item) => {
          const current = pathname === item.href || pathname.startsWith(`${item.href}/`);
          return (
            <li key={item.href}>
              <Link className={styles.pill} href={item.href} aria-current={current ? "page" : undefined}>
                {item.label}
              </Link>
            </li>
          );
        })}
      </ul>
    </nav>
  );
}

/** The frame of every signed-in page: brand, project switcher, project pages and the user. */
export function AppShell({ children }: { children: ReactNode }) {
  const params = useParams<{ projectId?: string; organizationId?: string }>();
  const { me } = useMe();
  const current = findProject(me, params.projectId);
  const currentProjectId = current?.project.id;

  useEffect(() => {
    if (currentProjectId) {
      try {
        localStorage.setItem(LAST_PROJECT_KEY, currentProjectId);
      } catch {
        // Storage can be unavailable (private windows); the root page then picks the first project.
      }
    }
  }, [currentProjectId]);

  return (
    <div className={styles.shell}>
      <a className="skip-link" href="#main">
        Skip to content
      </a>
      {DEMO && (
        <aside className={styles.demoBar} aria-label="About this demo">
          <span>Live demo: a simulated support assistant sends traces as you watch. Nothing you change here is saved.</span>{" "}
          <a href={REPOSITORY_URL}>Run Pulse yourself</a>
        </aside>
      )}
      <header className={styles.bar}>
        <div className={styles.barInner}>
          <Link href="/" className={styles.brand} aria-label="Pulse home">
            <Logo compact />
          </Link>
          <ProjectSwitcher me={me} current={current} organizationId={params.organizationId} />
          {current && <ProjectNav projectId={current.project.id} />}
          <CommandPalette me={me} current={current} />
          <UserMenu user={me.user} />
        </div>
      </header>
      <main id="main" className={styles.main} tabIndex={-1}>
        {children}
      </main>
    </div>
  );
}

/** The shell's shape while the user loads. */
export function ShellSkeleton() {
  return (
    <div className={styles.shell} aria-busy="true">
      <header className={styles.bar}>
        <div className={styles.barInner}>
          <span className={styles.brand}>
            <Logo />
          </span>
        </div>
      </header>
      <main className={styles.main}>
        <p className="visually-hidden" role="status">
          Loading
        </p>
      </main>
    </div>
  );
}
