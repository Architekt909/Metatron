# Metatron roadmap

This page says what Metatron is for, what may come next, and what it will never do. What has shipped is in the
[changelog](../CHANGELOG.md), and the reason for each decision is an architecture decision record (ADR) in
[`adr/`](adr/).

## What Metatron is for

Metatron is an embedded, encrypted event store for .NET. It needs no server, and its replay is exact, so a recorded
run can serve as a regression test and as a flight recorder for AI agents. Every item on this page serves that, or is
on the list of things it will never do.

## What may come next

These are candidates, not promises. None has a date. Each becomes a Proposed ADR only when the maintainer approves it,
and is built only after that.

| Candidate | What it would add | Where it starts |
| --- | --- | --- |
| **A signature over the head of the log** | Today a holder of the chain key can check that a log is intact, but anyone with that key could also write a different log that checks out. A private-key signature over the head anchor would let anyone prove that a log is the author's own, without being able to forge one. It would stay a library feature: no server and no witness service. | [ADR-0017](adr/0017-tamper-evident-hash-chain.md), [ADR-0025](adr/0025-tamper-evident-head-anchor.md), [ADR-0026](adr/0026-verify-without-reading.md) |
| **Truncation that does not block the writer** | `TruncateBelow` and `RechainLog` re-chain the retained log in one transaction, which blocks appends on a large log while it runs. Payload rewrites already re-chain in bounded steps ([ADR-0086](adr/0086-batched-payload-rewrite.md)); truncation and a full re-chain could use the same walk. | [`specs/metatron-hash-chain.md`](specs/metatron-hash-chain.md) |
| **Tide & Tender** | A proposed third sample game. Replay a trading voyage and see how rival merchants learn about the market. | [Trading and replay](adr/0133-tide-and-tender-trading-and-replay.md), [merchant knowledge](adr/0134-tide-and-tender-merchant-knowledge.md) |

## What Metatron will never do

Each of these would make it a different product:

- **No server, no daemon, no hosting.** Metatron is embedded. Hosting, if anyone needs it, belongs in a layer above it.
- **No Postgres or SQL Server adapters.** Other libraries serve those databases well.
- **No aggregate framework, sagas, process managers or command bus.** Payloads stay opaque to Metatron
  ([ADR-0001](adr/0001-metatron-scope.md)). Optimistic concurrency (an expected stream version on append) is as close
  to aggregates as it gets.
- **No CRDTs or multi-writer sync, no vector search, no multi-tenancy, no dependency-injection package.**
- **No GraphQL or HTTP query layer.** Each application owns its query surface.

## How an idea gets in

An idea starts as a Proposed ADR that says what it adds and why. The maintainer decides whether it is built. Security
reports go through [SECURITY.md](../SECURITY.md).
