import Link from "next/link";
import type { ReactNode } from "react";
import { CodeBlock } from "@/components/ui/Copy";
import { githubHref, resolveLink } from "@/lib/docs/catalog";
import { type Align, type Block, type Inline, plainText } from "@/lib/docs/markdown";
import { DiagramFigure } from "./Diagram";
import styles from "./Docs.module.css";

/** Names for the code blocks' captions, by the language a fence gives. */
const LANGUAGES: Readonly<Record<string, string>> = {
  bash: "Shell",
  sh: "Shell",
  shell: "Shell",
  python: "Python",
  ts: "TypeScript",
  typescript: "TypeScript",
  js: "JavaScript",
  javascript: "JavaScript",
  csharp: "C#",
  json: "JSON",
  yaml: "YAML",
  text: "Text",
};

const ALIGN: Readonly<Record<Exclude<Align, null>, string | undefined>> = {
  left: undefined,
  center: styles.center,
  right: styles.right,
};

/**
 * A document read by lib/docs/markdown.ts, as React elements (docs/decisions/0047-docs-site.md).
 * `file` is where the document is in the repository, which is what its relative links start from.
 */
export function Markdown({ blocks, file }: { blocks: readonly Block[]; file: string }) {
  // Each diagram links to the drawing under the heading it follows.
  const sections = blocks.reduce<string[]>((ids, block, i) => {
    ids.push(block.type === "heading" ? block.id : (ids[i - 1] ?? ""));
    return ids;
  }, []);

  return blocks.map((block, i) => <BlockView key={i} block={block} file={file} section={sections[i] ?? ""} />);
}

function BlockView({ block, file, section }: { block: Block; file: string; section: string }): ReactNode {
  switch (block.type) {
    case "heading": {
      const content = <Inlines nodes={block.children} file={file} />;
      if (block.depth === 1) {
        return (
          <h1 id={block.id} className={styles.title}>
            {content}
          </h1>
        );
      }
      const Heading = `h${block.depth}` as "h2";
      const hasLink = block.children.some((node) => node.type === "link");
      return (
        <Heading id={block.id}>
          {hasLink ? (
            content
          ) : (
            <a className={styles.self} href={`#${block.id}`}>
              {content}
            </a>
          )}
        </Heading>
      );
    }

    case "paragraph":
      return (
        <p>
          <Inlines nodes={block.children} file={file} />
        </p>
      );

    case "code":
      if (block.lang === "mermaid") {
        return <DiagramFigure source={block.value} href={`${githubHref(file)}${section ? `#${section}` : ""}`} />;
      }
      return <CodeBlock code={block.value} label={LANGUAGES[block.lang] ?? (block.lang || "Code")} />;

    case "list": {
      const items = block.items.map((item, i) => (
        <li key={i}>
          {item.map((child, j) =>
            block.tight && child.type === "paragraph" ? (
              <Inlines key={j} nodes={child.children} file={file} />
            ) : (
              <BlockView key={j} block={child} file={file} section={section} />
            ),
          )}
        </li>
      ));
      return block.ordered ? <ol start={block.start === 1 ? undefined : block.start}>{items}</ol> : <ul>{items}</ul>;
    }

    case "quote":
      return (
        <blockquote className={styles.quote}>
          {block.children.map((child, i) => (
            <BlockView key={i} block={child} file={file} section={section} />
          ))}
        </blockquote>
      );

    case "table":
      return (
        <div className={styles.tableScroll} tabIndex={0} role="region" aria-label={`Table: ${block.head.map(plainText).join(", ")}`}>
          <table className={styles.table}>
            <thead>
              <tr>
                {block.head.map((cell, i) => (
                  <th key={i} scope="col" className={ALIGN[block.align[i] ?? "left"]}>
                    <Inlines nodes={cell} file={file} />
                  </th>
                ))}
              </tr>
            </thead>
            <tbody>
              {block.rows.map((row, i) => (
                <tr key={i}>
                  {row.map((cell, j) => (
                    <td key={j} className={ALIGN[block.align[j] ?? "left"]}>
                      <Inlines nodes={cell} file={file} />
                    </td>
                  ))}
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      );

    case "rule":
      return <hr className={styles.rule} />;
  }
}

/** Inline content, such as a decision's status, with its links resolved from `file`. */
export function MarkdownInlines({ nodes, file }: { nodes: readonly Inline[]; file: string }): ReactNode {
  return <Inlines nodes={nodes} file={file} />;
}

function Inlines({ nodes, file }: { nodes: readonly Inline[]; file: string }): ReactNode {
  return nodes.map((node, i) => {
    switch (node.type) {
      case "text":
        return node.value;
      case "code":
        return (
          <code key={i} className={styles.code}>
            {node.value}
          </code>
        );
      case "strong":
        return (
          <strong key={i}>
            <Inlines nodes={node.children} file={file} />
          </strong>
        );
      case "emphasis":
        return (
          <em key={i}>
            <Inlines nodes={node.children} file={file} />
          </em>
        );
      case "link": {
        const content = <Inlines nodes={node.children} file={file} />;
        const target = resolveLink(file, node.href);
        switch (target.kind) {
          case "page":
            return (
              <Link key={i} href={target.href}>
                {content}
              </Link>
            );
          case "anchor":
          case "external":
            return (
              <a key={i} href={target.href}>
                {content}
              </a>
            );
          case "broken":
            return <span key={i}>{content}</span>;
        }
      }
    }
  });
}
