# ADR-0086 - Metatron: bounded batched payload rewrite (`RewritePayloads`) and the re-chain marker

**Status:** Accepted · **Superseded in part by [ADR-0119](0119-a-keyed-store-vouches-only-for-what-its-chain-key-signed.md)** (a keyed store vouches only for what its chain key signed)
**Date:** 2026-09-13
**Builds on:** ADR-0007 (the maintenance door and `RewritePayload`), ADR-0017 (hash chain; maintenance re-anchors in
the same transaction as the mutation), ADR-0025 (head anchor), ADR-0018 / ADR-0036 (per-stream payload keys and the
stream AAD a rewrite re-encrypts under), ADR-0032 (appends re-read the committed head inside their transaction).
**Implements:** roadmap M-18 (non-freezing re-chain) for payload rewrites, via its design (a) - a chain-model change
to verification, made here deliberately and fail-closed.

## Context
A consumer ([internal project], through a cross-project request relayed by the owner) must rewrite about 200,000 payloads in a live
store of 364,570 events (1.78 GB, encrypted), while its capture appends keep running with a 1,500 ms client timeout.
The only primitive was `RewritePayload(sequence, payload)`: one IMMEDIATE transaction per row, each calling
`ReChainFrom(sequence)`, which recomputes and UPDATEs every chain hash from that row to the head. Rewriting *k* rows
therefore costs *k* × (suffix length) hashes and UPDATEs under the write lock, and every call holds the lock for a
whole suffix. Grouping rows into one transaction removes the *k* factor but not the hold: re-chaining ~264,000 rows
in one transaction holds the lock for seconds. The consumer's refined requirement is a **bounded hold (≈250 ms)**
with the chain valid between transactions.

A linear hash chain makes the hold hard to bound. Changing row *r* changes its hash and therefore every later hash,
so any single transaction that leaves a verifying log must rewrite the whole suffix. Roadmap M-18 recorded exactly
this and named the two ways out: (a) teach verification to accept a deliberate, recorded break; or (b) split one
re-chain across transactions, which leaves a log that no longer verifies between commits. (b) is rejected - it breaks
ADR-0017's promise that sanctioned maintenance never looks like tampering. This ADR takes (a), fail-closed.

## Decision

### Public surface
```csharp
PayloadRewriteProgress RewritePayloads(
    IEnumerable<PayloadRewrite> rewrites,
    PayloadRewriteOptions? options = null,          // MaxRowsPerTransaction (10,000), MaxTransactionDuration (200 ms)
    IProgress<PayloadRewriteProgress>? progress = null,
    CancellationToken cancellationToken = default);
```
plus `PayloadRewrite(Sequence, NewPayload)`, `PayloadRewriteProgress(RewrittenCount, CommittedTransactions,
LastRewrittenSequence, RechainedThroughSequence, IsChainComplete)`, `PayloadRewriteOptions`, the audit record
`Diagnostics.PayloadsRewritten(FromSequence, ThroughSequence, Count, Reason)` (kind, when a consumer registers it:
`metatron.payloads-rewritten.v1`), and `ChainHash.ComputeRechainMarker`.

### The rolling walk
A cursor walks the log **upward** from the lowest rewritten sequence to the head, in transactions. Each transaction,
under the writer gate and `BEGIN IMMEDIATE`, reads pages of rows (128 per page, plus one row of lookahead) and for each
row: applies the rewrite whose sequence it is (re-encode exactly like `RewritePayload` - codec, then encryption under
the row's stream key and AAD; a shredded scope stores the plaintext redaction; only `payload` and `payload_codec`
change), then recomputes and UPDATEs its chain hash from the already-final hash below it.

**The hold budget includes the commit.** The first cut timed only the work phase and overshot badly: the commit writes
the transaction's dirty pages to the WAL and syncs, and that cost grows with the work (MEASURED on a page-encrypted
store: the commit took 50-100% of the work time, so a 200 ms budget held the lock for up to 926 ms). The walk now keeps
a pessimistic running estimate of commit time ÷ work time (starts at 1.0, rises at once to a slower commit, decays by a
fifth per window, clamped to 0.1-4) and ends the work phase at the first page boundary after
`MaxTransactionDuration ÷ (1 + estimate)`, or after `MaxRowsPerTransaction` rows. The duration is a target, not a hard
cap: sync latency can still push one commit past it.

**The caller's sequence never runs under the lock.** The input is enumerated only between transactions, into an off-lock
prefetch of at most 4,096 rewrites; a window that drains the prefetch before its budget ends at that row. So a lazy
sequence that computes payloads cannot stretch a hold, and an enumerator failure (or an invalid entry) is parked behind
the valid entries and surfaces in the transaction that reaches it.

- **Ending below the head**, the transaction commits the **re-chain marker** in the same transaction: the single row of
  table `chain_rechain` (migration #13) recording `break_sequence` (the next row to walk), `old_predecessor_hash` (the
  OLD hash of the last walked row - what every row at or above the break still chains from), `new_predecessor_hash`
  (the NEW hash now stored on that row), and `marker = ComputeRechainMarker(key, break, old, new)`.
- **Reaching the head**, it re-commits the head anchor (ADR-0025) from the actual head and deletes the marker. The chain
  is whole again.

The whole call re-chains the suffix **once**: O(head − lowest rewritten sequence + rewrites), however many rows it
rewrites and however it is sliced.

### Verification across the break
`VerifyIntegrity` and the independent `metatron verify` walk read the marker in the same read snapshot as the rows.
At the first row at or above `break_sequence` (rows can have benign AUTOINCREMENT gaps), the walk accepts the recorded
old predecessor **only if** the marker authenticates under the chain's mode/key **and** `new_predecessor_hash` equals
the stored hash of the row just below the break. Otherwise it is a divergence at that row. A marker whose break lies
beyond the head (an orphan - a sanctioned walk never commits one) is a divergence. A ranged walk starting above the
break anchors on the old-chain predecessor and needs no marker. `VerifyHead` is unchanged: a walk below the head never
touches the head row, and appends (which re-read the committed head, ADR-0032) keep extending the old-chain suffix,
which later windows carry along.

The marker MAC uses a distinct domain tag (`"metatron:rechain\0"`), so it can never collide with a row hash or a head
anchor. Binding BOTH hashes is what stops a splice: a marker cannot glue a prefix and a suffix that the key holder did
not produce together.

### One break, always
The log carries at most one break (the table's `CHECK (id = 1)`), and every writer preserves that:
- Each window decides its start from the marker **as read under the write lock**. A call that finds the marker moved
  by another instance or process stops with a typed error; the other walk continues; the log stays consistent.
- A call whose lowest rewrite lies **below** a pending break first finishes that re-chain (no rewrites applied), then
  starts its own walk.
- Every single-transaction re-chain - `RewritePayload`, `RechainLog`, `TruncateBelow` - **folds** a pending break: it
  starts no higher than the break and deletes the marker in its own transaction.
- A window **fails closed** rather than re-blessing tampering: it refuses to continue from a marker that does not
  authenticate, whose prefix hash does not match the stored row, or that names no row (an orphan) - the same states
  `VerifyIntegrity` reports as divergences.

### Guarantees
- **Equivalence:** a finished call leaves exactly the state - payloads and every stored chain hash - that the same
  rewrites leave when applied one row at a time, for any slicing (pinned by a property test).
- **Every commit verifies**, through the store, a reopened instance, and the CLI.
- **Concurrency:** a walk that finds its break moved by another instance or process stops with a typed error; the
  walk that moved it continues. Windows of the two interleave safely, because each decides from the marker read under
  the write lock.
- **Resumable, not atomic as a whole:** a crash, a failure, or a cancellation (honoured only between transactions)
  keeps every committed transaction and its marker. Calling again with the rewrites above `LastRewrittenSequence`
  resumes; an empty call just finishes a pending re-chain.
- **Validation** is streamed: sequences strictly ascending, existing, non-null payloads; an invalid entry fails the
  transaction the cursor has reached. A log that still has pre-chain rows is refused until `RechainLog` adopts them.

### Also fixed (found while building this)
A rewrite MINTS a missing stream key inside its maintenance transaction, and the key cache stored it immediately. When
that transaction rolled back, the cached key outlived its deleted row: the next append to the stream encrypted under a
key that was never saved, and after a restart the event could not be read. Both rewrite paths now evict the touched
scopes from the cache on failure, under the write gate. The append paths never had this defect (they mint in
autocommit, before their transaction opens).

## Alternatives rejected
- **One transaction per batch, re-chained once** (the first cut of this ADR): removes the *k* factor but holds the lock
  for a whole suffix; fails the bounded-hold requirement.
- **Split one re-chain across transactions without a marker** (M-18 b): the log does not verify between commits.
- **Precompute hashes outside the lock and swap them in:** every suffix row still needs an UPDATE under the lock, and
  concurrent appends invalidate the precomputation.
- **A permanent per-row "epoch" or watermark column:** changes the chain frame for every row forever (golden-pinned),
  where one transient row is enough.

## Measurements
MEASURED on the development box (Windows 11, NVMe), scratch harness never committed. Store: SQLite3MultipleCiphers page
encryption + zstd payloads + keyed (HMAC) chain; a continuous background appender (one append every ~5 ms) running
throughout; the log verified after every run.

| Shape | Path | Result |
| --- | --- | --- |
| 364,570 events × ~4.8 KB (1.5 GB), 182,285 rewrites (every 2nd row) - [internal project]'s shape | `RewritePayload` per row (before) | **20.3 s per rewrite, holding the lock the whole time** (20 rows sampled in the lower half); projected ≈ 1,030 h |
| same | `RewritePayloads`, 200 ms budget | **27.7–30.6 s total**, 140–158 transactions; concurrent append latency p50 ≈ 182 ms, p99 284–462 ms, max 446–1,007 ms (4 runs) |
| 200,000 events × ~2 KB (423 MB), 100,000 rewrites | `RewritePayloads`, 200 ms budget, work-phase-only timing (first cut) | max hold 926 ms, append p99 915 ms - the commit overrun that led to commit-aware budgeting |
| same | `RewritePayloads`, 200 ms budget, commit-aware | total 7.5 s; max hold 263 ms; append p99 264 ms |
| same | `RewritePayloads`, 50 ms budget, commit-aware | total 7.3 s; append p50 26 ms, p99 151 ms, max 179 ms |

Per-transaction instrumentation at [internal project]'s shape shows where the tail comes from, and it is not the walk's work: the
work phase stays near its share of the budget (≈ 115 ms), while COMMIT time spikes to 200–480 ms roughly every 26
transactions (storage flush latency, which ordinary appends pay too), and the first commit on a freshly opened, cold
1.5 GB file costs ≈ 410–460 ms regardless of how little work precedes it (a 4× more cautious starting estimate cut that
window's work from 103 ms to 44 ms and did not move its commit). A consumer that needs a tighter tail lowers the budget:
the transaction count rises, total time barely moves.

## Consequences
- (+) A large compaction runs in one suffix walk with a bounded, tunable lock hold; appenders make progress throughout.
- (+) Resumable after a crash and cancellable between transactions; one audit record for a whole batch.
- (+) The key-mint rollback defect is closed for the single-row rewrite too.
- (−) **Verification semantics grow**: every verifier of a Metatron log must understand the marker. The store and the
  CLI do. An OLDER Metatron (≤ 0.42) opening a database while a re-chain is in progress reports a chain mismatch at the
  break (its migrator skips the unknown migration #13), and an older WRITER running `RewritePayload` / `RechainLog` /
  `TruncateBelow` has no fold, so it leaves a stale marker that 0.43 then reports as a divergence. Finish the walk (an
  empty `RewritePayloads`) before an older version touches the file.
- (−) The public port gains a member; an external implementer of `ICompactionMaintenance` must add it (additive for
  every consumer of the SQLite adapter; acceptable on the 0.x line).
- **Versioning:** additive → minor bump (0.43.0).
