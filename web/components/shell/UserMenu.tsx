"use client";

import { useRouter } from "next/navigation";
import { useId, useState } from "react";
import { useApi } from "@/components/providers/ApiProvider";
import { Button, ButtonLink } from "@/components/ui/Button";
import type { MeUser } from "@/lib/api/types";
import { DEMO, REPOSITORY_URL } from "@/lib/demo/mode";
import { useDisclosure } from "./useDisclosure";
import styles from "./Shell.module.css";

export function Avatar({ user, size = 28 }: { user: Pick<MeUser, "login" | "avatarUrl">; size?: number }) {
  if (user.avatarUrl) {
    // GitHub avatars are loaded directly (the CSP allows only avatars.githubusercontent.com);
    // next/image would make the dashboard's server fetch them instead.
    // eslint-disable-next-line @next/next/no-img-element
    return <img className={styles.avatar} src={user.avatarUrl} alt="" width={size} height={size} referrerPolicy="no-referrer" />;
  }

  return (
    <span className={styles.avatarInitial} style={{ width: size, height: size }} aria-hidden="true">
      {user.login.slice(0, 1).toUpperCase()}
    </span>
  );
}

/** The signed-in user, and signing out. */
export function UserMenu({ user }: { user: MeUser }) {
  const api = useApi();
  const router = useRouter();
  const { open, toggle, root, button } = useDisclosure();
  const [signingOut, setSigningOut] = useState(false);
  const panelId = useId();

  async function signOut() {
    setSigningOut(true);
    try {
      await api.signOut();
    } finally {
      // Even if the request failed, the sign-in page is the right place to go next.
      router.replace("/sign-in");
    }
  }

  return (
    <div className={styles.user} ref={root}>
      <button
        ref={button}
        type="button"
        className={styles.userButton}
        aria-expanded={open}
        aria-controls={panelId}
        onClick={toggle}
      >
        <Avatar user={user} />
        <span className="visually-hidden">Account of {user.login}</span>
      </button>
      <div id={panelId} className={`${styles.panel} ${styles.panelEnd}`} hidden={!open}>
        <div className={styles.userCard}>
          <Avatar user={user} size={40} />
          <div className={styles.userNames}>
            {user.name && <span className={styles.userName}>{user.name}</span>}
            <span className={styles.userLogin}>@{user.login}</span>
          </div>
        </div>
        <div className={styles.panelFooter}>
          {DEMO ? (
            // The static demo has no account to sign out of.
            <ButtonLink variant="secondary" size="sm" href={REPOSITORY_URL}>
              Run Pulse yourself
            </ButtonLink>
          ) : (
            <Button variant="secondary" size="sm" onClick={signOut} busy={signingOut}>
              Sign out
            </Button>
          )}
        </div>
      </div>
    </div>
  );
}
