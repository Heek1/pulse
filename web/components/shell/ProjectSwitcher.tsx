"use client";

import Link from "next/link";
import { useId } from "react";
import type { ProjectContext } from "@/components/providers/MeProvider";
import type { Me } from "@/lib/api/types";
import { useDisclosure } from "./useDisclosure";
import styles from "./Shell.module.css";

interface ProjectSwitcherProps {
  me: Me;
  current: ProjectContext | null;
  /** On organisation pages, the organisation being shown. */
  organizationId?: string;
}

/** Shows where the user is and lists every organisation and project to move to. */
export function ProjectSwitcher({ me, current, organizationId }: ProjectSwitcherProps) {
  const { open, toggle, close, root, button } = useDisclosure();
  const panelId = useId();
  const organization = current?.organization ?? me.organizations.find((o) => o.id === organizationId);

  return (
    <div className={styles.switcher} ref={root}>
      <button
        ref={button}
        type="button"
        className={styles.switcherButton}
        aria-expanded={open}
        aria-controls={panelId}
        onClick={toggle}
      >
        {/* The spaces between the items are not drawn (the button is a flex box), but they
            keep the words apart in its accessible name, so the name holds the visible text. */}
        <span className={styles.switcherOrg}>{organization?.name ?? "Projects"}</span>
        {current && (
          <>
            {" "}
            <span className={styles.switcherSlash} aria-hidden="true">
              /
            </span>{" "}
            <span className={styles.switcherProject}>{current.project.name}</span>
          </>
        )}
        <span className="visually-hidden">, switch project</span>
        <svg className={styles.chevron} viewBox="0 0 12 12" aria-hidden="true" focusable="false">
          <path d="M3 4.5 6 7.5 9 4.5" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" />
        </svg>
      </button>

      <div id={panelId} className={styles.panel} hidden={!open}>
        {me.organizations.map((org) => (
          <section key={org.id} className={styles.panelGroup} aria-labelledby={`${panelId}-${org.id}`}>
            <div className={styles.panelHeading}>
              <h2 id={`${panelId}-${org.id}`} className={styles.panelTitle}>
                {org.name}
              </h2>
              <Link className={styles.panelSmallLink} href={`/organizations/${org.id}`} onClick={close}>
                Organisation settings
              </Link>
            </div>
            <ul className={styles.panelList}>
              {org.projects.map((project) => (
                <li key={project.id}>
                  <Link
                    className={styles.panelLink}
                    href={`/projects/${project.id}/traces`}
                    aria-current={project.id === current?.project.id ? "page" : undefined}
                    onClick={close}
                  >
                    {project.name}
                    <span className={styles.panelSlug}>{project.slug}</span>
                  </Link>
                </li>
              ))}
              {org.projects.length === 0 && <li className={styles.panelEmpty}>No projects yet</li>}
            </ul>
          </section>
        ))}
        <div className={styles.panelFooter}>
          <Link className={styles.panelLink} href="/organizations/new" onClick={close}>
            New organisation
          </Link>
        </div>
      </div>
    </div>
  );
}
