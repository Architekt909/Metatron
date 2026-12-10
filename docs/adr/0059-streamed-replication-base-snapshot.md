# ADR-0059 - Metatron: streamed replication base snapshot (SQLite Online Backup API)

**Status:** Accepted - **Superseded by [ADR-0072](0072-streamed-raw-db-base-snapshot.md)**
**Date:** 2026-06-18
**Builds on:** ADR-0029 (durable physical replication), ADR-0030 (replication health). Round 2 finding **B-09**.

> **Superseded by ADR-0072.** The mechanism below (SQLite Online Backup API) was found incompatible with this
> design: Microsoft.Data.Sqlite's `BackupDatabase` blocks writers for the whole copy (no-freeze not met), and
> the pinned ChaCha20 cipher's per-database random KDF salt means a backup base cannot decrypt the source's
> physical `-wal` frames on restore (MEASURED). ADR-0072 keeps B-09's goals and streams the raw `.db` bytes
> instead. The decision text below is preserved unchanged for the record.

## Context
The replication base snapshot reads the **entire** database file into one `byte[]` via a raw `FileStream` **while the write gate is held**. Three real defects: a single array caps near ~2 GB and lands on the Large Object Heap (large DBs thrash or fail); appends freeze for the whole copy; a raw `FileShare.ReadWrite` read can produce a torn base. Same flavor as the forced SQLite-durability fix - a hard ceiling plus a liveness problem - and it quietly undercuts the ADR-0029 "durable physical replication" claim.

## Decision
Replace the whole-file slurp with the **SQLite Online Backup API**, which copies a consistent snapshot incrementally (page by page) without freezing writes for the whole duration, streamed **chunked** to the replication sink. Do not hand-roll paging of a raw file (that reintroduces torn-base risk). Change the `IDurableReplicationSink` base/frame port to accept a `Stream` (or chunked frames) rather than a single `byte[]` (exact port shape confirmed at spec time).

## Consequences
- (+) No 2 GB / LOH ceiling; appends are not frozen for the full copy; no torn base.
- (+) The "durable physical replication" claim holds for real-sized databases.
- (−) Sink port signature change (base/frames now streamed); a behavioral/API delta called out at landing.
- (=) Replicate-the-bytes-not-the-events invariant (ADR-0029) is preserved.

**Versioning:** port change → minor bump on landing; the signature delta noted in the chronicle.
