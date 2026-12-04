import Link from "next/link";
import { Logo } from "@/components/brand/Logo";
import { EmptyState } from "@/components/ui/States";
import styles from "./not-found.module.css";

export default function NotFound() {
  return (
    <main className={styles.page}>
      <Link href="/" className={styles.home} aria-label="Pulse home">
        <Logo />
      </Link>
      <EmptyState title="There is no page at this address">
        <p>
          Check the address, or <Link href="/">go to your projects</Link>.
        </p>
      </EmptyState>
    </main>
  );
}
