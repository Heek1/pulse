import { VERSION } from "./version.js";

/**
 * A value that belongs to the process, not to one copy of this package. Bundlers make
 * copies: a Next.js server has one for `instrumentation.ts` and another for its routes,
 * and `init` in the first must count in the second. Different versions do not share.
 */
export function shared<T>(name: string, create: () => T): T {
  const values = globalThis as Record<symbol, unknown>;
  return (values[Symbol.for(`pulse-llm@${VERSION}/${name}`)] ??= create()) as T;
}
