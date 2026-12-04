"use client";

import { useCallback } from "react";
import { DotEcg } from "@/components/brand/DotEcg";
import { Logo } from "@/components/brand/Logo";
import { useApi } from "@/components/providers/ApiProvider";
import { Notice } from "@/components/ui/States";
import { useQuery } from "@/lib/useQuery";
import styles from "./SignIn.module.css";

function GitHubMark() {
  // Octicons mark-github (MIT).
  return (
    <svg className={styles.githubMark} viewBox="0 0 16 16" aria-hidden="true" focusable="false">
      <path
        fill="currentColor"
        d="M8 0c4.42 0 8 3.58 8 8a8.013 8.013 0 0 1-5.45 7.59c-.4.08-.55-.17-.55-.38 0-.27.01-1.13.01-2.2 0-.75-.25-1.23-.54-1.48 1.78-.2 3.65-.88 3.65-3.95 0-.88-.31-1.59-.82-2.15.08-.2.36-1.02-.08-2.12 0 0-.67-.22-2.2.82-.64-.18-1.32-.27-2-.27-.68 0-1.36.09-2 .27-1.53-1.03-2.2-.82-2.2-.82-.44 1.1-.16 1.92-.08 2.12-.51.56-.82 1.28-.82 2.15 0 3.06 1.86 3.75 3.64 3.95-.23.2-.44.55-.51 1.07-.46.21-1.61.55-2.33-.66-.15-.24-.6-.83-1.23-.82-.67.01-.27.38.01.53.34.19.73.9.82 1.13.16.45.68 1.31 2.69.94 0 .67.01 1.3.01 1.49 0 .21-.15.45-.55.38A7.995 7.995 0 0 1 0 8c0-4.42 3.58-8 8-8Z"
      />
    </svg>
  );
}

export function SignIn({ message, returnUrl }: { message?: string; returnUrl: string }) {
  const api = useApi();
  const load = useCallback((signal: AbortSignal) => api.providers(signal), [api]);
  const { data: providers } = useQuery("providers", load);
  const disabled = providers?.github === false;
  const href = returnUrl === "/" ? "/auth/github" : `/auth/github?returnUrl=${encodeURIComponent(returnUrl)}`;

  return (
    <main className={styles.page}>
      <div className={styles.top}>
        <Logo />
      </div>

      <div className={styles.monitor}>
        {/* Fewer, same-sized dots on a phone rather than the wide strip shrunk to specks. */}
        <DotEcg className={styles.wide} cols={120} rows={13} beats={2.6} offset={0.62} />
        <DotEcg className={styles.narrow} cols={44} rows={13} beats={1.2} offset={0.55} />
      </div>

      <div className={styles.content}>
        <h1 className={styles.title}>Sign in to Pulse</h1>
        <p className={styles.lead}>
          Every LLM call your app makes, as it happens: the prompt, the answer, tokens, cost and latency.
        </p>

        {message && <Notice tone="error">{message}</Notice>}

        {disabled ? (
          <Notice tone="warn">
            GitHub sign-in is not set up on this server yet. Whoever runs it registers a GitHub OAuth App and sets{" "}
            <code>PULSE_GITHUB_CLIENT_ID</code> and <code>PULSE_GITHUB_CLIENT_SECRET</code>, as the{" "}
            <a href="https://github.com/Heek1/pulse/blob/main/docs/api/dashboard.md#configuration">configuration guide</a>{" "}
            describes.
          </Notice>
        ) : (
          // A plain link: sign-in is a full-page trip to GitHub and back.
          <a className={styles.github} href={href}>
            <GitHubMark />
            Sign in with GitHub
          </a>
        )}

        <p className={styles.foot}>
          Pulse is open source and runs on your own server, so your traces stay there. Signing in shares only your
          public GitHub profile.
        </p>
      </div>
    </main>
  );
}
