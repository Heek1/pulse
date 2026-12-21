import type { Metadata } from "next";
import { notFound } from "next/navigation";
import { DocsShell } from "@/components/docs/DocsShell";
import { Markdown } from "@/components/docs/Markdown";
import { findPage, pageHref, pageName, pages, readRepositoryFile, SITE_URL } from "@/lib/docs/catalog";
import { parseMarkdown, plainText } from "@/lib/docs/markdown";

/** Only the catalog's pages exist; the export builds each one. */
export const dynamicParams = false;

export function generateStaticParams(): { slug: string[] }[] {
  return pages().map((page) => ({ slug: page.slug.split("/") }));
}

interface Props {
  readonly params: Promise<{ slug: string[] }>;
}

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  const page = findPage((await params).slug.join("/"));
  if (!page) {
    return {};
  }

  const title = pageName(page);
  return {
    title: { absolute: `${title} · Pulse docs` },
    description: page.summary,
    alternates: { canonical: `${SITE_URL}${pageHref(page)}` },
    openGraph: { title, description: page.summary },
  };
}

/** A page of the docs, built from its Markdown file (docs/decisions/0047-docs-site.md). */
export default async function DocsPageRoute({ params }: Props) {
  const page = findPage((await params).slug.join("/"));
  if (!page) {
    notFound();
  }

  const blocks = parseMarkdown(readRepositoryFile(page.file));
  const toc = blocks.flatMap((block) => (block.type === "heading" && block.depth === 2 ? [{ id: block.id, text: plainText(block.children) }] : []));

  return (
    <DocsShell place={{ at: "page", page }} toc={toc}>
      <Markdown blocks={blocks} file={page.file} />
    </DocsShell>
  );
}
