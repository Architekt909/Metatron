# ADR-0032 - Metatron: cross-process-safe append (chain off the committed head)

**Status:** Accepted
**Date:** 2026-06-16
**Amends:** ADR-0017 (tamper-evident hash chain) and ADR-0025 (tamper-evident head anchor) - both stand in
full; this ADR fixes the predecessor *source* their guarantees depend on so they hold across OS processes,
not just threads.
**Builds on:** ADR-0006 (the synchronized event writer), ADR-0012 (the thread-safe connection model),
ADR-0001 (the log is the source of truth).

## Context
ADR-0017's chain is a single **global, backward-linked** hash: each row's chain hash digests the *previous*
row's chain hash plus this row's canonical bytes; genesis anchors the chain, and `VerifyIntegrity()`
recomputes the walk and localizes the first divergence. ADR-0025 then commits a single `chain_head` anchor -
explicitly "in the same critical section / transaction as the row insert" - so a truncated tail can no longer
verify clean.

Both the chain link and that anchor are only as sound as the **predecessor each append chains off of**. The
implementation took that predecessor from an **in-memory, per-process field** (`_lastChainHash` on
`SqliteEventStore`), and the "critical section" ADR-0025 leaned on was the **in-process write gate**
(`_writeGate`, ADR-0006/0012) - a lock visible only to threads inside one process.

That is correct for a single process and **wrong for two**. When two separate OS processes open the *same*
database file and both append - the driving real case is [internal project]: its per-tool **hook** processes and its
long-lived **MCP server** process all write one `book.db` - each process holds its own `_lastChainHash`, so
each chains its new event off **its own stale head** and the single global chain **forks**. The sequence is
DB-assigned (`AUTOINCREMENT`), so the two processes never collide on the primary key; they silently both
reference the same predecessor and diverge. SQLite's WAL *serializes* the physical writes cross-process, but
nothing **re-read the committed head** before computing the next link, so serialized writes still produced a
forked logical chain. `VerifyIntegrity()` then fails at the first divergence - observed in a real incident:
`book.db` forked at sequence 66 and verify failed at 89. A second symptom - the "Sequence prediction
diverged" self-check throwing - had the same per-process-staleness root: `NextSequence` predicted off stale
in-process state.

This is a kernel-correctness defect, not a consumer concern: nothing in Metatron's surface told a consumer
that two writers on one file was unsafe, and a forked chain is exactly the silent-tampering signal the chain
exists to make impossible.

## Decision
**The chain predecessor is the COMMITTED head, read inside the write transaction - never a per-process cache.**

- **Predecessor = committed head.** `SqliteEventStore.InsertEvent` now computes each event's chain hash from
  `ReadActualHead(connection, transaction)?.ChainHash ?? ChainHash.Genesis` - the head row as committed in the
  database, read under the write lock - instead of the in-memory `_lastChainHash`. Whatever the last writer
  committed (this process or another) is what the next event links off.
- **Atomic against every writer via `BEGIN IMMEDIATE`.** Both append paths (the plain append and the
  expected-version append) now open their transaction with `_writeConnection.BeginTransaction(deferred: false)`
  \- i.e. `BEGIN IMMEDIATE`, which takes SQLite's write lock **up front**, before `InsertEvent` reads the head,
  rather than a `DEFERRED` begin that acquires the lock only at the first write. The head-read + row insert +
  `chain_head` UPSERT are therefore one atomic unit against **every** other writer, in-process and
  cross-process. Because SQLite serializes write transactions, the next writer's `BEGIN IMMEDIATE` blocks until
  this one commits, then reads *this* commit's head and links off it. No fork is possible.
- **`_lastChainHash` is demoted to a read cache.** It survives only as the construction/adoption seed and the
  re-chain (`RechainLog`) cache - reconciled to the actual head - never as the source of a live append's
  predecessor.
- **The self-check is fixed by the same change.** `NextSequence` is accurate under the up-front write lock, so
  the "Sequence prediction diverged" guard no longer trips on a stale per-process prediction.
- **Fully transparent.** Concurrent cross-process append "just works": no new public API, no consumer wiring,
  and **no `ConcurrencyException`** - a contending writer waits for the lock and then links off the now-current
  head, rather than failing.

### Why this, not an expected-version global-head protocol
The considered alternative was to expose the divergence: treat the global head like ADR-0013's per-stream
expected version - make each append assert the global head it observed and **throw a concurrency conflict +
retry** when another writer moved it. Rejected:

- It **pushes a correctness burden onto every consumer.** Any process appending to a shared file would have to
  catch a new global-head `ConcurrencyException` and implement a retry loop - for a property (a single
  un-forked global chain) that is Metatron's invariant, not the consumer's. That contradicts ADR-0001's "the
  log is the source of truth": the kernel must keep its own chain intact without conditioning correctness on
  consumer retry code.
- It is **strictly more surface and more failure modes** for no extra guarantee. `BEGIN IMMEDIATE` +
  committed-head read already makes the fork impossible by serializing writers; an expected-version protocol
  would re-serialize the same writers while *also* surfacing spurious conflicts under contention.
- The transparent read costs **one extra indexed head-read per append** (see Consequences) - negligible, and
  paid by the kernel, where it belongs.

The retry/expected-version model stays the right tool for **per-stream** optimistic concurrency (ADR-0013),
which is a genuine consumer concern (two writers intending to extend the *same* logical stream). The *global*
chain link is not - it must simply never fork.

## Consequences
- (+) **Transparent cross-process correctness.** Multiple OS processes appending to one database file now
  produce one valid global chain; `VerifyIntegrity()` and `metatron verify` pass. The headline real case
  ([internal project]'s hook processes + MCP server on one `book.db`) is fixed with zero consumer changes.
- (+) **The self-check stops false-firing.** The "Sequence prediction diverged" guard reflects the committed
  head, so it fires only on genuine corruption, never on benign cross-process interleaving.
- (−) **One extra indexed head-read per append**, inside the existing write transaction. Measured at append-path
  parity within `synchronous=FULL` fsync variance (before ≈ 2555.7, after ≈ 2412.2 µs/append) - the read is in
  the WAL fsync noise and never touches the hot read path.
- (=) **Goldens, trace, and in-process chain bytes are UNCHANGED.** For a single writer, the committed head
  read returns exactly what `_lastChainHash` held, so the chain bytes, the NDJSON trace, the replay goldens, and
  the `VerifyIntegrity` signature are all byte-for-byte identical. No migration, no envelope change.
- (=) **The ceiling is unchanged.** This raises the floor (cross-process appends no longer fork the chain); it
  does not change ADR-0017's inherent limit that a key-holder can re-chain, nor add any external/witness anchor.

**ADR-0025 interplay (important):** ADR-0025's "commit the head anchor in the same critical section as the row
insert" guarantee now rests on the **committed-head read under `BEGIN IMMEDIATE`**, not on the in-process
`_writeGate` alone. The in-process lock was never sufficient across OS processes; the up-front SQLite write
lock plus the committed-head predecessor is what actually makes the anchor - and the chain it anchors - correct
for every writer of a shared file. ADR-0025 stands unchanged; this ADR supplies the cross-process foundation
its wording assumed.

**Versioning:** behavior-only fix, no schema or public-API change; the committed-head read and `BEGIN
IMMEDIATE` are internal to the adapter. Minor bump on landing (0.x), shipped in 0.25.0. Proven by a new
cross-process regression test (three concurrent OS processes appending to one file: RED on the pre-fix code -
`IsValid=False`, chain mismatch - → GREEN after, all events present and verified), with the full suite green.
