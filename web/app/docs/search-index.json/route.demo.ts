import { buildSearchIndex } from "@/lib/docs/searchIndex";

/** The docs' search index, written once with the pages (docs/decisions/0050-docs-search.md). */
export const dynamic = "force-static";

export function GET(): Response {
  return Response.json(buildSearchIndex());
}
