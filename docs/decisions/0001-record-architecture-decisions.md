# 0001. Record architecture decisions

- **Status:** accepted
- **Date:** 2026-12-02

## Context

Pulse is built in small pull requests over many sessions. Decisions made early
(why Redis Streams, why a certain test library, why a default) are easy to
forget and expensive to re-litigate. Reviewers and future contributors need the
reasoning, not just the code.

## Decision

Every decision that is hard to reverse, surprising, or that deviates from
`docs/ARCHITECTURE.md` gets a short record in `docs/decisions/NNNN-title.md`,
using [`0000-template.md`](0000-template.md): context, decision, consequences.
Records are numbered sequentially and never rewritten; a later record
supersedes an earlier one.

When a decision changes the architecture, `docs/ARCHITECTURE.md` is updated in
the same pull request.

## Consequences

- The "why" lives next to the code and is reviewed with it.
- Writing a record takes a few minutes per decision; that cost is accepted.
