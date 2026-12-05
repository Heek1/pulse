import type { ReactNode } from "react";
import { DEMO_ORGANIZATION_ID } from "@/lib/demo/demoApi";

// The static demo has one organisation; its page is built once for it.
export const dynamicParams = false;

export function generateStaticParams() {
  return [{ organizationId: DEMO_ORGANIZATION_ID }];
}

export default function DemoOrganizationLayout({ children }: { children: ReactNode }) {
  return children;
}
