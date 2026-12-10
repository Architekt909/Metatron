# ADR-0007 - Metatron: substrate-lifecycle storage primitives (0.4.0)

**Status:** Accepted
**Date:** 2026-06-03
**Builds on:** ADR-0001 (foundation scope, append-only log, encrypted SQLite substrate, migrations),
ADR-0002 (NDJSON trace + replay oracle), ADR-0005 (bounded reads), the KER-1 log.

## Context
Metatron's append-only log is the source of truth and **never erases** - that is what makes replay exact.
But an unbounded log grows forever: eventually large on disk, and slow to start because every projection
rebuilds by folding from sequence 0. A consumer needs to **bound that growth WITHOUT reaching into
storage** - Metatron must own the storage-lifecycle *primitives*, and the consumer owns the *policy*
(when/what to compact, snapshot, expire). By the foundation litmus (describe it with only
*events / log / replay / encryption / storage*, no product noun) every primitive below is domain-agnostic, so
it belongs in Metatron rather than being hand-rolled in each consumer. This is the **third consumer-driven
foundation addition** (after ADR-0005 stream reads and ADR-0006 the synchronized writer).

The hard tension: scavenge requires actually *removing* old events, which violates strict append-only
immutability. We accept that relaxation deliberately and **only** behind a guarded, clearly-separate surface -
the same pattern as Kafka log compaction and EventStoreDB scavenge.

## Decision
Add six primitives, each behind a clean public port, on the encrypted SQLite substrate. Pure ports/types land
in **`Metatron`** core; concrete implementations land in **`Metatron.Sqlite`** (the only place that may touch
`System.IO`, SQLite, and the zstd backend), mirroring how `IKeyProvider` is a core port with an adapter-only
implementation. A double (`InMemorySnapshotStore`) lands in **`Metatron.Testing`**.

1. **Transparent payload compression.** `IPayloadCodec` (core port: a stable `CodecId` marker + `Encode`/
   `Decode`). `Metatron.Sqlite.ZstdPayloadCodec` implements it with **zstd** (`ZstdSharp.Port`, pure-managed,
   MIT). A new `payload_codec` column on `events` stamps each row with its codec; `0` = stored verbatim. The
   store compresses payloads at/above a threshold on append and decodes on read, so compression is **invisible
   to fold/replay/serialization**. The `DEFAULT 0` migration leaves every pre-existing row readable, and the
   per-row marker keeps codecs swappable forever (an unreadable codec is a loud error, never silent corruption).
   Compression runs on the value **before** SQLite's page-level encryption (compressing ciphertext would not
   shrink it). Expect ~5–10× on JSON text.

2. **Controlled payload-rewrite / compaction.** `ICompactionMaintenance.RewritePayload(sequence, newPayload)`
   replaces a stored payload in place, **preserving id, sequence, occurred-at, kind, schema_version**. This is
   the deliberate, audited relaxation of immutability - exposed only on the maintenance door, never the append
   path. `Diagnostics.PayloadRewritten` is a first-class event a consumer records so the rewrite is visible in
   the trace and the oracle stays honest.

3. **Snapshot + log-truncation / scavenge.** `ISnapshotStore` persists projection `Snapshot`s (opaque `State`
   blob + watermark) in a `snapshots` table **inside the same encrypted DB**; `ISnapshotable` lets a projection
   capture/restore its own opaque state; `Replayer.RebuildFromSnapshot` resumes from the newest covering
   snapshot instead of folding from 0. `ICompactionMaintenance.TruncateBelow(keepFromSequence,
   coveredThroughSequence)` physically removes events below the watermark, **refusing** unless
   `coveredThroughSequence >= keepFromSequence - 1` (the consumer passes the lowest snapshot watermark across
   all of its projections). Replay correctness holds across snapshot+truncation - proved by a committed golden.

4. **Cold-archive / segment export+import.** `ICompactionMaintenance.ArchiveSegment(from, to)` writes a
   contiguous range to a zstd-compressed NDJSON file **beside the database**
   (`<db>.seg-<lo>-<hi>.ndjson.zst`), so truncation can be "archive then drop." `SegmentArchive.Read(path)`
   re-reads it. Archives are **read-only history** - sequences are immutable global positions, never
   re-appended.

5. **Size introspection.** `ICompactionMaintenance.GetStorageStats()` (DB + WAL bytes, event count,
   lowest/highest sequence) and `GetStreamSizes()` (per-stream event count + stored payload bytes) so a
   consumer can drive a size-based retention trigger. Byte figures are the **stored** (post-compression) sizes.

6. **Space reclaim.** `ICompactionMaintenance.Reclaim()` runs `VACUUM` + `wal_checkpoint(TRUNCATE)` to return
   freed pages to the OS after truncation.

The maintenance surface is reached only via `SqliteEventStore.Maintenance` - the everyday `IEventWriter` /
`IEventLog` ports are unchanged, so the rare, powerful operations cannot be triggered by accident.

**Versioning:** additive API across the existing three packages → **0.3.0 → 0.4.0**. `Metatron.Sqlite` gains
one dependency (`ZstdSharp.Port`). No new package; ADR-0004's `packageSourceMapping` list is unchanged. No
consumer is forced to bump (compression is opt-in via the codec ctor argument; the maintenance door is purely
additive).

## Consequences
- (+) A consumer (and any future consumer) can bound an unbounded log - compress, snapshot, archive, truncate,
  reclaim - entirely through ports, never reaching into storage. The consumer owns policy; Metatron owns
  mechanism + guards.
- (+) Replay-from-snapshot also fixes slow startup on very large logs, independent of truncation.
- (+) The one immutability relaxation is cordoned behind a guarded, named door and is observable
  (`PayloadRewritten` / `LogTruncated` / `SnapshotTaken` / `SegmentArchived`), with a committed
  snapshot+truncate replay golden keeping it honest.
- (+) The per-row codec marker makes compression forward/backward-compatible and codec-swappable; old rows and
  old archives always remain readable.
- (−) `Metatron.Sqlite` takes a third-party dependency (`ZstdSharp.Port`). Pure-managed + MIT, so no native
  deployment burden beyond the existing SQLite bundle.
- (−) Truncation trusts the consumer's `coveredThroughSequence`. Metatron enforces the arithmetic guard, but
  ensuring *all* of a consumer's projections are snapshotted to that watermark is the consumer's contract.
- (−) More public surface in core (ports/records) and the adapter (the maintenance implementation), kept
  minimal and single-purpose.
