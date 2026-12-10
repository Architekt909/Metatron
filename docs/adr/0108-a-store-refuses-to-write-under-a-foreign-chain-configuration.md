# ADR-0108: A store refuses to write over a log its chain configuration did not write

**Status:** Accepted
**Date:** 2026-12-08
**Supersedes:** the mint timing of [ADR-0018](0018-crypto-shredding-per-stream-keys.md) and
[ADR-0074](0074-race-safe-per-stream-key-mint.md) (a stream's data key committed before the append).
**Builds on:** [ADR-0017](0017-tamper-evident-hash-chain.md) (the hash chain),
[ADR-0025](0025-tamper-evident-head-anchor.md) (the head anchor), [ADR-0086](0086-batched-payload-rewrite.md)
(`RechainLog` and the re-chain marker), [ADR-0095](0095-inspector-exit-9-and-text-files.md) (the order of a
mismatch message: the safe reading first).

## Context

A store's chain configuration is its chain key, or no key for the unkeyed SHA-256 chain. Before 0.55.0, a store appended
under its own configuration whatever configuration wrote the log before it. Two real cases, found by the pre-release
newcomer test:

1. An unkeyed log reopened with a chain key provider.
2. A log chained under key A reopened with key B.

In both, the append succeeded, and from then on `VerifyIntegrity` reported tampering at the boundary. Nothing told the
writer at the moment of the mistake, and the log now held two chains that no single key verifies. `VerifyHead` was no
help either: the foreign append re-anchored the head under the new key, so it read Intact. When the recorded and
found sequences were equal, its message also said "the newest events were dropped", which nothing had done.

## Decision

- **A chain write first tests the committed head under the store's configuration.** Inside its own `BEGIN
  IMMEDIATE` transaction, under the write gate, it recomputes the newest link. If that link does not recompute, it
  recomputes the second-newest link.
- **Two links, not one.** When the newest link recomputes, or the second-newest does, an append goes on. When neither
  link recomputes, the configuration does not fit, or the log was
  changed outside the store; the write throws `StoreChainMismatchException` and its transaction rolls back whole.
  An empty log, or a pre-chain newest row, has no link to test, and the write goes on.
- **The message leads with the safe reading** (ADR-0095's order): the log was changed outside the store, or written
  under a different chain key or mode. It then names `VerifyIntegrity` on a store opened with the configuration that
  wrote the log. It names `Maintenance.RechainLog` last, and only for a deliberate change, because a forger without the
  key can make a changed log look like a key that does not fit.
- **`RechainLog` is not refused by this test.** It is the deliberate switch to a new chain configuration.
- **A memo keeps the hot path cheap.** Each store remembers the last head (sequence and stored hash) it verified or
  wrote. When the committed head still equals it, no link is recomputed. A head moved by another writer misses the
  memo and is tested again. The memo decides only whether to recompute, never what a link is.
- **Opening a store never refuses for its configuration.** Reads, both verifiers and `RechainLog` keep working.
- **An append mints a new stream's data key inside its own transaction, after the chain test.** Before 0.55.0 the
  mint committed on its own, before the append's transaction (ADR-0018, ADR-0074), so a refused append would leave a
  key wrapped under the refusing store's master key. The mint now commits or rolls back with the append, and an append
  that encrypted but did not commit evicts the keys it minted from the cache, as the payload rewrites do (ADR-0086).
  This supersedes the mint timing of ADR-0018 and ADR-0074.
- **`VerifyHead` gives each head-anchor fault its own sentence:** found below recorded keeps "the newest events were
  dropped"; found above recorded reads as a rolled-back anchor; equal sequences with a mismatched anchor read as a
  rewritten head row or anchor, or a log anchored under a different chain key or mode.

## Consequences

- A wrong chain key now fails at the first write, with a message naming the store and the sequence, instead of
  surfacing later as tampering. A log moved to a new chain configuration on purpose is converted once with
  `RechainLog`.
- A breaking change on the 0.x line: version 0.55.0, a minor bump.
- Cost, measured on the PC (Release, Append median): a long-lived store whose head no other writer moved pays nothing (the
  memo hits); a fresh store per append pays the test once, about +9% at a 16-byte payload and +35% at 1 MiB.
