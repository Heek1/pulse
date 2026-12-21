"use client";

import { useRouter } from "next/navigation";
import { useRef, type MouseEvent } from "react";
import { withBasePath } from "@/lib/demo/mode";
import { useHotkeys } from "@/lib/useHotkeys";

/** Moves focus to the next or previous row's link; from outside the table, to the first row. */
function moveFocus(container: HTMLElement | null, step: 1 | -1) {
  const links = [...(container?.querySelectorAll<HTMLAnchorElement>("a[data-row-link]") ?? [])];
  if (links.length === 0) {
    return;
  }

  const index = links.findIndex((link) => link === document.activeElement);
  const next = index === -1 ? (step === 1 ? 0 : links.length - 1) : Math.min(Math.max(index + step, 0), links.length - 1);
  links[next]?.focus();
  links[next]?.closest("tr")?.scrollIntoView({ block: "nearest" });
}

/**
 * A table whose rows open a page: J and K move between the links marked
 * `data-row-link`, and a click anywhere on a row follows its link, which stays
 * the accessible way there.
 */
export function useRowLinks() {
  const router = useRouter();
  const container = useRef<HTMLDivElement>(null);

  useHotkeys({
    j: (event) => {
      event.preventDefault();
      moveFocus(container.current, 1);
    },
    k: (event) => {
      event.preventDefault();
      moveFocus(container.current, -1);
    },
  });

  function openRow(event: MouseEvent<HTMLTableRowElement>, href: string) {
    const target = event.target as HTMLElement;
    if (target.closest("a, button") || window.getSelection()?.toString()) {
      return;
    }

    if (event.metaKey || event.ctrlKey) {
      window.open(withBasePath(href), "_blank", "noopener");
    } else {
      router.push(href);
    }
  }

  return { container, openRow };
}
