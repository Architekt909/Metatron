# ADR-0043 - Metatron: no append commits past the replication final flush (extends ADR-0029)

**Status:** Accepted · **Superseded in part by [ADR-0127](0127-the-pump-ships-committed-frames-a-close-fences-writes-and-restore-passes-over-a-stale-base.md)** (a close also refuses the maintenance, key and snapshot-delete writes; three projection writes still commit while the close drains the notifier)
**Date:** 2026-06-17
**Extends:** ADR-0029 (durable physical WAL replication). Does not supersede it - it closes a dispose-time
race that let a late append escape replication. Release-hardening cross-model audit finding **M-55**.

## Context
`SqliteEventStore.Dispose` stops and final-flushes the replication pump BEFORE closing the writer connection,
so the off-machine copy is durable up to close (ADR-0029). The final flush is a clean checkpoint + base
snapshot taken through the still-open writer gate.

M-55: the writer connection is still open during that flush, and `_disposed` was only set AFTER it. An append
on another thread passed its pre-gate `_disposed` check (still false), and - because the pump's sink work
happens OUTSIDE the write gate - could win the (free) gate AFTER the final flush already shipped the tail, then
commit a row. That row is **local-durable but never replicated**: the replica is silently missing the store's
true tail, even though the append returned success. The window is small but real under load.

## Decision
A second flag, **`_closing`**, fences appends the instant disposal begins.

1. `Dispose` sets `_closing = true` **under the write gate, BEFORE** the pump's final flush. Setting it under
   the gate orders it against any append already holding the gate: that append completes, then the next
   contender observes `_closing`.
2. Both append gates re-check `_closing` (and `_disposed`) **after acquiring the gate** (`ThrowIfClosingOrDisposed`).
   An append that won the gate once closing has begun fails closed with the typed `ObjectDisposedException`
   naming the store - never a commit past the final flush, never a raw vendor leak.
3. `_closing` is distinct from `_disposed`: during the final flush the connection is still open (this is
   "no new appends", not yet "connection closed"). The pump's own gated reads do NOT check `_closing`, so the
   final flush still runs to completion.
4. `_closing` also carries dispose idempotency: a second `Dispose` that finds it already set returns
   immediately, so the pump is never double-flushed and the connection never double-closed.

## Honest scope
- This guarantees the pump's final flush is the true replicated tail: nothing the local store accepted is left
  unreplicated at dispose. It does not change the asynchronous nature of replication mid-life - the durable copy
  still lags the live store by the unshipped tail while running (surfaced by ADR-0030); it only closes the
  *shutdown* seam.
- An append racing dispose now gets `ObjectDisposedException` (a closing store rejects writes) rather than a
  silent local-only commit. That is the correct, documented use-after-dispose contract - disposal is the
  caller's lifecycle boundary.

## Executable proof
`tests/Metatron.Tests/ReplicationDisposalRaceTests.cs`:
- `An_append_that_races_pump_shutdown_is_rejected_so_nothing_commits_past_the_final_flush` - a sink that BLOCKS
  inside the dispose-time final flush parks the pump mid-shutdown (connection open, gate free, `_closing` set,
  `_disposed` not). An append driven into that window must throw `ObjectDisposedException`; the flush is then
  released and the replica is restored and asserted to hold EXACTLY the pre-dispose events. Pre-fix the append
  silently committed (no throw), leaving a local-only row the replica never received.
- `Dispose_is_idempotent_under_the_new_closing_flag` - a second `Dispose` is a clean no-op.

## Consequences
- (+) No append can commit past the replication final flush; the replicated tail is complete at dispose.
- (+) Stronger, clearer use-after-dispose semantics (a closing store rejects writes), with dispose idempotency
  folded into the same flag.
- (+) No public API or on-disk change - purely internal gating; the public-API goldens are unchanged.
- (−) An append that races dispose now fails fast instead of silently succeeding locally - the intended,
  safer behavior; callers must order their own shutdown (stop appending before disposing).

**Versioning:** internal-only change (no public surface). Ships in the next release-hardening patch bump.
