import { describe, expect, it } from "vitest";
import { readDiagram } from "./diagram";

describe("readDiagram: flowcharts", () => {
  it("reads boxes, labelled arrows and the parts that hold them", () => {
    const { diagram, unread } = readDiagram(`flowchart LR
    subgraph App["Your app"]
        SDK["Pulse SDK<br/>(Python / TypeScript)"]
    end

    SDK -- "batched spans<br/>HTTPS + API key" --> ING["Ingest API<br/>ASP.NET Core"]
    ING -- "XADD" --> RS[("Redis Stream<br/>pulse:spans")]
    PS --> HUB["Query API + SignalR hub"]
    RS --> PS[("Redis Pub/Sub")]`);

    expect(unread).toEqual([]);
    expect(diagram).toEqual({
      kind: "flowchart",
      edges: [
        { from: ["Pulse SDK", "(Python / TypeScript)"], to: ["Ingest API", "ASP.NET Core"], label: ["batched spans", "HTTPS + API key"] },
        { from: ["Ingest API", "ASP.NET Core"], to: ["Redis Stream", "pulse:spans"], label: ["XADD"] },
        { from: ["Redis Pub/Sub"], to: ["Query API + SignalR hub"], label: null },
        { from: ["Redis Stream", "pulse:spans"], to: ["Redis Pub/Sub"], label: null },
      ],
      groups: [{ label: ["Your app"], nodes: [["Pulse SDK", "(Python / TypeScript)"]] }],
    });
  });

  it("reads chains, pipe labels, bare labels and nested parts", () => {
    const { diagram, unread } = readDiagram(`graph TD
    subgraph Pulse["Pulse deployment"]
        API["API"]
        subgraph Internal["Internal network"]
            DB[(Postgres)]
        end
    end
    A --> B --> C
    A -->|retries| API
    B -- reads --> DB`);

    expect(unread).toEqual([]);
    expect(diagram).toMatchObject({
      kind: "flowchart",
      edges: [
        { from: ["A"], to: ["B"], label: null },
        { from: ["B"], to: ["C"], label: null },
        { from: ["A"], to: ["API"], label: ["retries"] },
        { from: ["B"], to: ["Postgres"], label: ["reads"] },
      ],
      groups: [
        { label: ["Pulse deployment"], nodes: [["API"]] },
        { label: ["Internal network"], nodes: [["Postgres"]] },
      ],
    });
  });

  it("reads every kind of link, and labels that start with any character", () => {
    const { diagram, unread } = readDiagram(`flowchart LR
    A -- 2xx or 4xx --> B
    A -- #1 (first) --> C
    A == "bold" ==> D
    A -. dotted .-> E
    A -.->|later| F
    A --- G
    A === H
    A -.- I`);

    expect(unread).toEqual([]);
    expect(diagram).toMatchObject({
      kind: "flowchart",
      edges: [
        { to: ["B"], label: ["2xx or 4xx"] },
        { to: ["C"], label: ["#1 (first)"] },
        { to: ["D"], label: ["bold"] },
        { to: ["E"], label: ["dotted"] },
        { to: ["F"], label: ["later"] },
        { to: ["G"], label: null },
        { to: ["H"], label: null },
        { to: ["I"], label: null },
      ],
    });
  });

  it("returns the lines it does not understand", () => {
    expect(readDiagram("flowchart LR\n  A --> B\n  A ~~~ B\n  click A callback").unread).toEqual(["A ~~~ B", "click A callback"]);
  });
});

describe("readDiagram: sequence diagrams", () => {
  it("reads participants and numbered steps, with answers marked", () => {
    const { diagram, unread } = readDiagram(`sequenceDiagram
    participant App as App + SDK
    participant API as Ingest API

    App->>App: span finished → in-memory queue
    App->>API: POST /v1/spans (batch ≤ 500 spans or 1 MB, gzip)
    API-->>App: 202 Accepted {accepted: n}
    W->>R: XACK`);

    expect(unread).toEqual([]);
    expect(diagram).toEqual({
      kind: "sequence",
      participants: [["App + SDK"], ["Ingest API"], ["W"], ["R"]],
      steps: [
        { from: ["App + SDK"], to: ["App + SDK"], text: "span finished → in-memory queue", reply: false },
        { from: ["App + SDK"], to: ["Ingest API"], text: "POST /v1/spans (batch ≤ 500 spans or 1 MB, gzip)", reply: false },
        { from: ["Ingest API"], to: ["App + SDK"], text: "202 Accepted {accepted: n}", reply: true },
        { from: ["W"], to: ["R"], text: "XACK", reply: false },
      ],
    });
  });

  it("returns notes and blocks it does not read", () => {
    expect(readDiagram("sequenceDiagram\n  A->>B: hi\n  Note over A: thinking\n  loop every second").unread).toEqual(["Note over A: thinking", "loop every second"]);
  });
});

describe("readDiagram: other kinds", () => {
  it("reads nothing from a kind it does not know", () => {
    expect(readDiagram('pie title Pets\n  "Dogs" : 386')).toEqual({ diagram: null, unread: ["pie title Pets", '"Dogs" : 386'] });
  });
});
