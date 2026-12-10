# ADR-0120: retention keeps each stream's version

**Status:** Accepted · **Superseded in part by [ADR-0125](0125-a-re-key-refuses-its-own-working-files-by-identity-and-a-completed-target-matches-the-sources-kept-facts.md)** (an existing re-key target must hold the source's stream versions, floors included) · **Superseded in part by [ADR-0126](0126-a-restore-stages-checks-and-folds-the-generation-then-publishes-it-by-one-rename.md)** (restore refuses a copy whose frames, floor rows included, were lost or damaged, when the manifest records the bytes shipped)
**Date:** 2026-12-10
**Refines:** [ADR-0033](0033-stream-version-is-the-head-sequence.md), whose line 85 reads "(=) **No schema change, no
migration, no public-API change.**" and whose Decision (lines 35-37) reads the version from the `events` table alone.
This ADR adds a floor that a truncation records for each stream it empties, through migration #14. The rest of
ADR-0033 stands: a stream's version is a position, not a count, and a stream that keeps a row keeps its head sequence
as its version.

## Context

ADR-0033 made a stream's version the global sequence of its last event, `COALESCE(MAX(sequence), 0)` over the stream's
rows. `StreamVersion` and the expected-version check of `Append` both ran that query. ADR-0033 argued that dropping
older rows cannot lower the `MAX` over the survivors (lines 39-42). That holds while a stream keeps a row.

`Maintenance.TruncateBelow` deletes every event below the kept sequence, whatever its stream. A stream whose last event
lies below that sequence keeps no row, so its `MAX` was empty and its version read 0. Measured on 0.57.0 in the result
review: a stream emptied by `TruncateBelow` read version 0, and an append to it expecting 0 succeeded. A "create if
absent" append therefore wrote a second time, and a writer holding the true version got a `ConcurrencyException`.
Normal use reaches this: snapshot, then truncate past a stream that is no longer written. ADR-0033 lines 80-81 promise
that "neither bogus conflicts nor silently-accepted stale writes can arise from truncation". For an emptied stream that
was false.

After the delete, no row holds the emptied stream's last sequence. Keeping it needs stored state, so this is a schema
change.

## Decision

1. **A stream's version is the larger of the sequence of its last event and its floor, or 0 when it has neither.** One
   private member, `ReadStreamVersion`, runs one SQL statement that reads both: `MAX(sequence)` over the stream's range
   of `ix_events_stream`, and the stream's floor row by its primary key. The expected-version check, inside the append
   transaction, and `StreamVersion` both call it, so the two cannot drift. Both subqueries run in one statement, so
   they read one snapshot.
2. **A floor is the sequence of the last event of a stream that a truncation emptied.** Migration #14 adds the table
   `stream_floors`: `stream_id` is the primary key, and `head_sequence` carries `CHECK (head_sequence > 0)`. The schema
   version is 14.
3. **`TruncateBelow` writes the floors before it deletes, in its own transaction.** The call runs in one IMMEDIATE
   transaction. After the chain check of the rows it keeps (ADR-0119), one set-based statement selects each stream with
   no event at or above the kept sequence, with its last sequence, and upserts it into `stream_floors`. A stream that
   already has a floor keeps the larger of the two values, so a floor never falls. The `DELETE` follows as a command of
   its own, so the call still returns the number of events it removed. The floors commit or roll back with the delete.
   A truncation that removes nothing writes no floor and returns 0. The snapshot-verified overload reaches the same
   code.
4. **A floor row stays.** An append to an emptied stream writes nothing to `stream_floors`. Its sequence is larger than
   the floor, so the larger value wins. The append path gains no write. No code deletes a floor row.
5. **No backfill.** The migration only creates the table and writes no row. A stream emptied before the migration has
   no floor and reads 0.
6. **The in-memory double is unchanged.** `InMemoryEventLog` has no truncation path, so it never empties a stream. For
   every log it can hold, its head sequence is the version the store reads.
7. **Older builds and the new file.** 0.57.0 and 0.58.0 refuse a version-14 file with `StoreSchemaVersionException`,
   writable and read-only (ADR-0119, decision 6). 0.52.0 to 0.56.x refuse it read-only (ADR-0101) and open it writable.
   No build before this release reads or writes a floor. So every consumer that opens one store moves to this release
   together.

## Consequences

- On an emptied stream, an append expecting 0 throws `ConcurrencyException` with the floor as `ActualStreamVersion`,
  and an append expecting the floor passes the version check. `RetentionStreamVersionTests` checks both.
- A consumer that read version 0 as "this stream has no events" now sees the floor for a stream a truncation emptied.
  To learn whether a stream holds events, it reads the stream.
- A keyed append that expected 0, retried after a truncation emptied its stream, is now refused with
  `ConcurrencyException`. Before, it wrote the event a second time. A retry that expected a nonzero version was refused
  before too: the stream's version was then 0 or a retained sequence above the expected one.
- `StreamVersion` and the check read one more row, by primary key. A truncation that removes rows scans
  `ix_events_stream` one more time; the same transaction already re-chains every kept row (ADR-0017). Neither is measured:
  this change is not about speed.
- Floor rows stay for good, after `Reclaim` too. Each holds an emptied stream's id, as `events.stream_id` does. They lie
  outside the hash chain: `VerifyIntegrity` and `VerifyHead` do not check them.
- A read-only open of this release refuses a file at an older schema version (ADR-0101). A writable open of this
  release migrates it first.
- Other ADRs whose sentences this changes:
  - [ADR-0033](0033-stream-version-is-the-head-sequence.md) lines 35-37 (both readers use the events-only query), lines
    43-44 (0 means "first write wins" for a stream with no rows; now only for a stream with no rows and no floor),
    lines 45-50 and 85 (no schema change, no migration), and lines 80-81 (correct across retention). Each now holds
    only for a stream that keeps a row, or is replaced by the decision above.
  - [ADR-0007](0007-substrate-lifecycle.md) line 47: `TruncateBelow` "physically removes events below the watermark".
    That stays true; the same call now also writes a floor row for each stream it empties.
  - [ADR-0102](0102-a-raw-file-key-and-its-in-place-migration.md) line 85 counts the commits that one transaction saves
    a new log by the migrations of its day. A new log now applies one more migration in that one transaction.
- Rejected: a dense per-stream counter, ADR-0033's rejected `stream_sequence`. It needs a backfill of every row and a
  write on every append, for a property the floor already gives.
- Rejected: a floor row for every stream, kept current on each append. It puts a write on the append path, a hot path,
  for streams no truncation empties.
- Rejected: deleting a floor when its stream is written again. The larger value already wins, and the delete would be a
  write on the append path.
- Rejected: rebuilding lost floors from `stream_keys`. That table says nothing about a stream's version.
- Open: a table named `stream_floors` that a consumer keeps in the store's file stops migration #14. Every writable
  open throws SQLite's "table stream_floors already exists" as a raw `SqliteException`, and the file stays at its older
  schema version. Every earlier migration has the same shape: the migrator runs its DDL as written.
- Open: the re-key's check of an existing distinct target compares a digest of the decoded events only
  (`SqliteLedgerRekey.cs:194-203`). A target that lacks the source's floor rows passes it as a completed re-key.
- Open: the replica restore's completeness check compares only the restored event head (`ReplicaRestore.cs:49-50`,
  read at `:100`) with the manifest's head. It reads no floor row, so it cannot tell a restored copy that lacks them.
