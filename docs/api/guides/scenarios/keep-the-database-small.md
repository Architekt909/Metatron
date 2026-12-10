# Keep the database small over years

An append-only log only grows. Over months or years, a log of large payloads or millions of events gets slow to
copy and slow to load. Metatron has two tools for this. Compression shrinks payloads as they are written, with no
change to your code. Maintenance removes old events on purpose, after a snapshot and an archive keep them
recoverable.

The code comes from [sample 14](https://github.com/Architekt909/Metatron/tree/main/samples/14-compression) and
[sample 15](https://github.com/Architekt909/Metatron/tree/main/samples/15-maintenance).

## Compress payloads

Pass a <xref:Metatron.Sqlite.ZstdPayloadCodec> to the store. Every payload of at least `compressionMinBytes` UTF-8
bytes is compressed with zstd before it is stored:

[!code-csharp[](../../../../samples/14-compression/Program.cs#scenario-codec)]

Reads return the original string, so your folds, replays and tests see no difference. Only the size on disk
changes. Compression runs before encryption, because encrypted bytes do not compress.

To see how large the log is, and which streams make it large, ask the maintenance API. It reports the stored bytes
after compression:

[!code-csharp[](../../../../samples/14-compression/Program.cs#scenario-sizes)]

Use these numbers to decide when to run the maintenance below.

## Remove old events safely

History leaves the log only through the maintenance API (`store.Maintenance`), never through the everyday append and
read calls. The safe order is snapshot, archive, truncate, reclaim:

[!code-csharp[](../../../../samples/15-maintenance/Program.cs#scenario-bound-the-log)]

1. **Snapshot** each projection at the watermark, so its state up to there survives without the old events.
2. **Archive** the old events to a file beside the database, so the history is moved, not lost. The archive is
   newline-delimited JSON compressed with zstd.
3. **Truncate** the events below the watermark. The overload that takes projection names reads their stored
   snapshots first. If any named projection has no snapshot that covers the removed events, it deletes nothing and
   names that projection.
4. **Reclaim** the freed space. Truncation alone only frees pages for reuse inside the file; `Reclaim` gives them
   back to the operating system.

Afterwards, a rebuild from the snapshot still reaches the exact state, and the archive can still be read:

[!code-csharp[](../../../../samples/15-maintenance/Program.cs#scenario-replay-across-gap)]

## Pitfalls

- **Rebuilding without the snapshot store.** After a truncation, a rebuild that needs removed events throws
  `TruncatedHistoryException` rather than return a state with a missing start. Pass the snapshot store to
  `RebuildTo` or `RebuildEphemeral`.
- **The archive is plain text.** `ArchiveSegment` decodes the events into a readable file. On an encrypted store it
  refuses unless you pass `allowPlaintextExport: true`, which says you will protect the file yourself, for example on
  an encrypted volume. The key stays in your key store and never travels with the archive.
- **The other truncation overload trusts you.** `TruncateBelow(keepFromSequence, coveredThroughSequence)` checks only
  the number you pass. A number that is too high deletes history no snapshot covers. Prefer the overload that takes
  projection names.
- **Maintenance re-chains the log.** Truncation and payload rewrites recompute the hash chain, so `verify` passes
  afterwards and the log keeps no copy of what was removed. Append an event that records the maintenance if you need
  an audit trail.
- **Snapshots in an old format.** When you change a projection's state format or its fold, raise its
  `ISnapshotable.StateVersion` and copy it into `Snapshot.StateVersion` when you save. A rebuild then refuses an old
  snapshot with `SnapshotStateVersionMismatchException`: rebuild in full and take a new snapshot. With the default
  version, 0, there is no such check. After a truncation, a full rebuild from the log alone is no longer possible:
  the removed events are only in the archive.

## Read next

- [Look at the past](time-travel.md): rebuilds that cross a truncated range.
- [Replicate to durable storage](replicate-and-restore.md): copies that survive a lost disk.
- The design: [ADR-0007](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0007-substrate-lifecycle.md)
  (compression, snapshots, truncation and archives) and
  [ADR-0070](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0070-snapshot-verified-truncation-guard.md)
  (snapshot-verified truncation).
