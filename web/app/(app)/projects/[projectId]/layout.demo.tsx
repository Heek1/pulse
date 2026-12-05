import type { ReactNode } from "react";
import { DEMO_PROJECT_ID } from "@/lib/demo/demoApi";

// The static demo has one project; its pages are built once for it.
export const dynamicParams = false;

export function generateStaticParams() {
  return [{ projectId: DEMO_PROJECT_ID }];
}

export default function DemoProjectLayout({ children }: { children: ReactNode }) {
  return children;
}
