# ADR-0088 - Metatron: a cancellable integrity walk, and Dispose drains in-flight reads before zeroing keys

**Status:** Accepted
**Date:** 2026-09-14
**Supersedes (in part):** ADR-0038's dispose contract ("`Dispose` must not race an in-flight read on another thread").
The rest of ADR-0038 (zero all key material at dispose) stands. **Refines:** ADR-0017 (the keyed chain), ADR-0025 (the
head anchor), ADR-0046 (the single-snapshot walk). Requested by [internal project] over ISLC (RF-13: a startup full integrity walk
that must be cancellable on shutdown).

## Context
`SqliteEventStore.VerifyIntegrity(from, to)` walks the whole log inside one pinned WAL snapshot and takes no
`CancellationToken`, so a consumer that runs a full walk at startup cannot abandon it when the host shuts down.
Splitting the walk into ranges is not an answer: a ranged walk skips the head-anchor check and restarts the pre-chain
state per range.

Investigating the shutdown path found a worse problem. `Dispose` kept no count of reads in progress. After closing
the writer connection and clearing the pool, it zeroed the chain HMAC key, the payload master key, and the data-key
cache in place. A walk running on its own read connection (every file-backed store) kept hashing rows with the zeroed
key and returned `IsValid = false` - "Chain hash mismatch at sequence N… altered outside a sanctioned append", or a
false "Log head was truncated or altered" - with no exception. A tamper-evidence walk reported tampering that never
happened. ADR-0038 said `Dispose` must not race an in-flight read, but nothing enforced that, the class remarks
promised concurrency safety, and no test covered it. Decrypting reads were exposed to the same race through the
zeroed payload keys.

## Decision
1. **Dispose drains in-flight reads before it zeroes keys.** Every off-gate read (`ExecuteRead` on a per-operation
   connection) registers in an `_activeReads` counter before it checks `_disposed`, and unregisters in `finally`.
   `_disposed` is now volatile. `Dispose`/`DisposeAsync` set `_disposed` and then wait for the counter to reach zero
   before clearing the pool and zeroing key material. This register-then-check against set-then-wait handshake means
   either a read sees `_disposed` and never opens a connection, or `Dispose` sees the registration and waits for the
   read to finish. Reads that serialize on the write gate (`:memory:` and Exclusive locking) already finish before
   `Dispose` takes the gate. The wait is unbounded because every read is finite internal work: the streaming APIs
   materialize each page inside one read and never yield to the caller while holding it.
2. **The walk stops at the next row once the store is disposed.** `VerifyIntegrity` checks `_disposed` before every
   row and before the head-anchor check, and throws `ObjectDisposedException`. So disposal during a long walk ends the
   walk promptly instead of making `Dispose` wait for the whole O(N) walk, and a walk never produces a verdict after
   disposal began.
3. **A cancellable overload.** `VerifyIntegrity(long fromSequence, long toSequence, CancellationToken cancellationToken)`
   is the same walk, report and single snapshot, with the token checked before every row and before the anchor check.
   Cancellation throws `OperationCanceledException` and returns no partial report, so a cancelled walk is never
   mistaken for a pass or a failure. The existing `VerifyIntegrity(long, long)` keeps its signature and delegates with
   `CancellationToken.None`. It is an added overload rather than a new optional parameter, so code compiled against
   the old signature keeps binding. The re-key pipeline now forwards its own token into its two verification walks.

## Consequences
- Disposing a store while any read runs is safe: the read finishes, or the walk stops with `ObjectDisposedException`,
  and only then are keys zeroed. No read can observe zeroed key material.
- A consumer can abandon a startup walk on shutdown with a token. Cancelling and then disposing is the clean order.
  Disposing alone is also safe, since the walk stops at its next row.
- `Dispose` may now wait for a short read already in progress, bounded by that read's own work.
- The per-row cost of the walk grows by one volatile read and one token check, next to an HMAC and a row decode per
  row (INFERRED negligible; the `VerifyIntegrityFullLog` benchmark is the measurement to consult).
- A deterministic regression test disposes the store from another thread at an exact row, through an internal
  per-row test seam, and asserts `ObjectDisposedException`, never a verdict, with `Dispose` blocked until the walk
  ends.
