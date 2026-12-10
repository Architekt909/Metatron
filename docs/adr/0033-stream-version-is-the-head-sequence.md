# ADR-0033 - Metatron: stream version is the head sequence, not the event count

**Status:** Accepted · **Refined by [ADR-0120](0120-retention-keeps-each-stream-version.md)** (a truncation keeps the version of each stream it empties)
**Date:** 2026-06-16
**Amends:** ADR-0013 (expected-version / optimistic-concurrency append). ADR-0013 stands in full - the
atomic verify-and-append, the `ConcurrencyException`, and "version 0 == the stream must not exist yet" are
all unchanged. This ADR pins down *which number* the stream version is, where ADR-0013 left two readings of
it equivalent that physical truncation pulls apart.
**Builds on:** ADR-0005 (per-stream reads - the stream as a first-class scope), ADR-0007 (the maintenance
door, including prefix truncation/scavenge), ADR-0001 (the log is the source of truth).

## Context
ADR-0013 defined **stream version** as "the count of events in a stream (equivalently, the position of its
last event within the stream)." For an append-only stream that never loses rows, those two readings are the
same number, so the implementation took the cheaper-looking one: `SELECT COUNT(*) FROM events WHERE
stream_id = …`, used both by `IEventLog.StreamVersion` and by the expected-version check inside `Append`.

ADR-0007's maintenance door breaks that equivalence. **Prefix truncation** (`TruncateBelow`, scavenge)
physically deletes the oldest rows of a stream once a snapshot covers them. After it, `COUNT(*)` for that
stream **drops** - a stream that was at version 6 reports version 2 once four older rows are scavenged -
while the *position of its last event* (its head sequence) is unchanged. The count is therefore **not
monotonic**, and stream version is exactly the value optimistic concurrency compares against:

- A handler that read version 6, then a truncation runs, then it appends with `expectedStreamVersion: 6`
  now fails with a **bogus `ConcurrencyException`** (actual reports 2) even though nothing else wrote.
- Worse for safety: a *stale* expectation of `2` - a value that genuinely conflicted before the truncation -
  now **passes**, because the regressed count happens to equal it. Optimistic concurrency silently admits a
  write it should reject.

This is a kernel-determinism defect (cross-model finding M-39): the version a consumer keys concurrency on
must not move just because retention reclaimed old space. ADR-0013 already named the correct, retention-stable
reading - "the position of its last event" - as equivalent; it simply was never the one implemented.

## Decision
**Stream version = the global `EventEnvelope.Sequence` of the stream's last event (0 when the stream has
no events).** Both `IEventLog.StreamVersion` and the expected-version check use
`SELECT COALESCE(MAX(sequence), 0) FROM events WHERE stream_id = …`.

- **Monotonic by construction.** `sequence` is the global `AUTOINCREMENT` position, never reissued. Dropping
  *older* rows of a stream cannot lower the `MAX` over the survivors, so a retained event keeps its version
  across any prefix truncation. The fork-free global chain (ADR-0032) guarantees the head sequence is the
  real committed head.
- **"Must not exist yet" is preserved.** `COALESCE(…, 0)` yields `0` for a stream with no rows, so
  `expectedStreamVersion: 0` still means "first write wins" exactly as ADR-0013 specified.
- **Index-served, no schema change.** `MAX(sequence)` over a stream is the last entry of the existing
  `ix_events_stream (stream_id, sequence)` index - an index-only read, no table scan, no new column, no
  migration. (The considered alternative - a persisted contiguous per-stream ordinal `stream_sequence`
  backfilled by a new migration - would keep version values counting up by one per stream, but it is an
  on-disk format change for a property the head sequence already delivers. Rejected as unnecessary surface;
  see below.)
- **Identical in both implementations.** `InMemoryEventLog` and the in-memory test doubles report the same
  head-sequence value, so the real store and the doubles a consumer tests against do not diverge.

### What changes for consumers (and why it is acceptable on 0.x)
The version is now a **position, not a count**: it does not increase by exactly one per stream, because the
global sequence interleaves other streams' appends (stream "a"'s versions might be 1, 3, 7 if "b" wrote in
between). The supported way to obtain the next expected value was always - and remains - to read it back from
the appended envelope's `Sequence` or from `StreamVersion`; code that did that is unaffected. Code that
*assumed* a dense 0,1,2,… per stream must instead treat the value as opaque-and-monotonic. This is a
behavioral change to a 0.x contract (no stability promise), and it trades a latent correctness bug for a
slightly looser but honest guarantee. The single-stream common case (no interleaving) still reads 1,2,3,…,
so the typical aggregate write loop is visually unchanged.

### Why the head sequence, not a persisted per-stream counter
A per-stream `stream_sequence` would preserve dense numbering *and* survive truncation, and was the finding's
first suggestion. It is rejected here because:

- It requires a new migration plus a backfill of every existing row - an on-disk format change - to recover
  a property (monotonic, truncation-stable concurrency) the head sequence already provides with zero schema
  cost.
- Optimistic concurrency only needs the version to be **monotonic and comparable**, not dense. The head
  sequence is both. Densely numbering each stream is a convenience, not a correctness requirement, and not
  worth a format change on the system-of-record table.

If a consumer ever genuinely needs a dense per-stream ordinal (e.g. to display "event 5 of this aggregate"),
that is a consumer projection over `ReadStream`, not a kernel column - consistent with ADR-0001 (no domain
or presentation concern in the core).

## Consequences
- (+) **Optimistic concurrency is correct across retention.** A stream's version no longer regresses when its
  prefix is scavenged, so neither bogus conflicts nor silently-accepted stale writes can arise from
  truncation. Proven by a regression test: append six events, `TruncateBelow` the first four, assert
  `StreamVersion` stays at 6 (RED on the old `COUNT(*)` - reported 2) and that a stale expectation of 2 is
  rejected while the true head version still appends.
- (=) **No schema change, no migration, no public-API change.** `MAX(sequence)` reuses `ix_events_stream`;
  the method signatures and `ConcurrencyException` shape are untouched.
- (=) **Goldens, trace, and chain bytes are UNCHANGED.** Stream version is a *read*, never part of an
  event's stored bytes or the tamper-evident chain frame - the replay goldens, NDJSON trace, and
  `VerifyIntegrity` signature are byte-for-byte identical.
- (−) **Version values are no longer dense per stream.** Consumers must read the next expected version back
  (from the envelope or `StreamVersion`) rather than assume `previous + 1` when multiple streams interleave.
  Documented on `IEventWriter.Append(EventData, long)` and `IEventLog.StreamVersion`.

**Versioning:** behavior-only fix (read SQL + doubles), no schema or public-API change. Minor bump on landing
(0.x). The behavioral contract change is called out in the chronicle and the two port doc-comments.
