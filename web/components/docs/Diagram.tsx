import { CodeBlock } from "@/components/ui/Copy";
import { type Diagram, type Label, readDiagram } from "@/lib/docs/diagram";
import styles from "./Docs.module.css";

/**
 * A Mermaid diagram as what it says: a flowchart's connections or a sequence's
 * steps, with a link to the drawing on GitHub (docs/decisions/0047-docs-site.md).
 */
export function DiagramFigure({ source, href }: { source: string; href: string }) {
  const { diagram } = readDiagram(source);
  if (!diagram) {
    return <CodeBlock code={source} label="Mermaid" />;
  }

  return (
    <figure className={styles.diagram}>
      <figcaption className={styles.diagramCaption}>
        <span>{diagram.kind === "flowchart" ? "How the parts connect" : "The steps, in order"}</span>
        <a href={href}>See the drawing on GitHub</a>
      </figcaption>
      {diagram.kind === "flowchart" ? <Flowchart diagram={diagram} /> : <Sequence diagram={diagram} />}
    </figure>
  );
}

function Node({ label }: { label: Label }) {
  const [name, ...notes] = label;
  return (
    <>
      <span className={styles.node}>{name}</span>
      {notes.map((note, i) => (
        <span key={i} className={styles.nodeNote}>
          {note}
        </span>
      ))}
    </>
  );
}

function Flowchart({ diagram }: { diagram: Extract<Diagram, { kind: "flowchart" }> }) {
  return (
    <>
      <div className={styles.tableScroll} tabIndex={0} role="region" aria-label="Connections">
        <table className={styles.table}>
          <thead>
            <tr>
              <th scope="col">From</th>
              <th scope="col">To</th>
              <th scope="col">Via</th>
            </tr>
          </thead>
          <tbody>
            {diagram.edges.map((edge, i) => (
              <tr key={i}>
                <td>
                  <Node label={edge.from} />
                </td>
                <td>
                  <Node label={edge.to} />
                </td>
                <td>{edge.label ? edge.label.join(", ") : <span className="muted">Direct</span>}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      {diagram.groups.length > 0 ? (
        <p className={styles.groupsTitle}>Drawn inside a box:</p>
      ) : null}
      {diagram.groups.length > 0 ? (
        <dl className={styles.groups}>
          {diagram.groups.map((group, i) => (
            <div key={i}>
              <dt>{group.label.join(" ")}</dt>
              <dd>{group.nodes.map((node) => node[0]).join(", ")}</dd>
            </div>
          ))}
        </dl>
      ) : null}
    </>
  );
}

function Sequence({ diagram }: { diagram: Extract<Diagram, { kind: "sequence" }> }) {
  return (
    <ol className={styles.steps}>
      {diagram.steps.map((step, i) => {
        const from = step.from.join(" ");
        const to = step.to.join(" ");
        return (
          <li key={i}>
            <span className={styles.actors}>
              {from}
              {from === to ? null : (
                <>
                  <span className={step.reply ? styles.reply : styles.arrow} aria-hidden="true">
                    {step.reply ? "⇢" : "→"}
                  </span>
                  <span className="visually-hidden">{step.reply ? " answers " : " to "}</span>
                  {to}
                </>
              )}
            </span>
            <span className={styles.stepText}>{step.text}</span>
          </li>
        );
      })}
    </ol>
  );
}
