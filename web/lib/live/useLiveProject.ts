"use client";

import { useEffect, useRef, useState } from "react";
import { DEMO } from "@/lib/demo/mode";
import { liveHub, type LiveUpdate } from "./hub";

/**
 * Watches a project on the tab's live connection while `projectId` is set.
 * Returns whether it is streaming: watched on an open connection. While it is
 * not (connecting, reconnecting, refused, or the static demo, which has no
 * hub), announcements may be missed and the caller should poll.
 */
export function useLiveProject(projectId: string | null, onUpdate: (update: LiveUpdate) => void): boolean {
  const [streaming, setStreaming] = useState<{ projectId: string; on: boolean } | null>(null);
  const latest = useRef(onUpdate);

  useEffect(() => {
    latest.current = onUpdate;
  });

  useEffect(() => {
    if (DEMO || projectId === null) {
      return;
    }

    const stop = liveHub().watch(
      projectId,
      (update) => latest.current(update),
      (on) => setStreaming({ projectId, on }),
    );
    return () => {
      stop();
      setStreaming(null);
    };
  }, [projectId]);

  // A state left over from another project, or from before the watch ended, does not count.
  return !DEMO && projectId !== null && streaming !== null && streaming.projectId === projectId && streaming.on;
}
