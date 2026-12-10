# ADR-0126: a restore stages, checks and folds the generation, then publishes it by one rename

**Status:** Accepted · **Superseded in part by [ADR-0127](0127-the-pump-ships-committed-frames-a-close-fences-writes-and-restore-passes-over-a-stale-base.md)** (restore also passes over a generation with no manifest below an older manifest's head; `CommittedWalBytes` counts committed frames of one log run)
**Date:** 2026-12-10
**Supersedes in part:** [ADR-0053](0053-replication-restore-head-watermark.md), its decision at lines 45-49: "after
writing the files it reads the generation's manifest; if present, it opens the reconstructed database and compares the
opened head". The restore now reads the manifest first and checks a staged copy before it writes the target's name.
Lines 31-32, "`ReplicationManifest { long HeadSequence }` ... Seq-only by deliberate scope": the manifest also
records `CommittedWalBytes`, and the restore checks the frames against it. Lines 73-74, "now opens the
reconstructed database once (read-only) to read its head when a manifest is present": a restore now opens the
staged copy whenever its base holds a page or more, and folds its frames into it. The rest of ADR-0053 stands.
[ADR-0029](0029-durable-physical-replication.md), decision 2 at line 28: "Restore = base snapshot + ordered frames → the
exact file." The restore now folds the frames into one file and publishes that file; the restored database has no
`-wal`. Decision 5, lines 41-43: the restore itself opens the rebuilt copy before it publishes it. The consumer still
opens the store and runs `VerifyIntegrity`. The rest of ADR-0029 stands.
[ADR-0120](0120-retention-keeps-each-stream-version.md), its open item at lines 93-94: "the replica restore's
completeness check compares only the restored event head ... It reads no floor row, so it cannot tell a restored copy
that lacks them." When the manifest records `CommittedWalBytes`, the restore now refuses a copy whose frames were lost
or damaged, whatever the frames held. It still reads no floor row. The rest of ADR-0120 stands.

## Context

`SqliteEventStore.RestoreFromArchiveAsync` rebuilds a database from the newest generation of a replication archive
that has a base. Up to 0.59.2, three faults lost data or published a state shorter than the archive's.

- **A torn base (R5-008).** `FileSystemReplicationSink.PutBaseAsync` copied the snapshot straight into `base.db` with
  `FileMode.Create`. A crash or a full disk during the copy left a torn or empty `base.db`. The restore took any base
  the sink returned, and a new generation has no manifest yet, so it published the torn base. A 0-byte or 1-byte base
  was published as the restored database (the proof's R08b rows, red at the base on Windows and macOS).
- **A refused restore left its files (R5-029).** The restore wrote the base as the `.db` and the frames as the `-wal`
  at the target, and only then opened them to compare the head with the manifest. A refusal left the shortened
  database at the target, and a "restore if absent, then open" startup ran on it. A process that died between the
  write and the check left the same. Before it published, the restore deleted the target's `-wal` and `-shm`.
- **Lost frames that held no event (#63573).** The check compared only the event head. After a truncation that
  removed every event, the head is 0 with and without the truncation's frames. A generation that lost them restored
  without the floor rows of ADR-0120, and the restored store accepted a second create of an emptied stream.

## Decision

1. **Stage under a fresh name, publish by one rename.** The restore stages the generation at
   `<DataSource>.<random>.tmp` (`DurableFileSystem.TempSiblingPath`, `DurableFileSystem.cs:50`), in the target's
   folder, so the rename stays on one volume. `RestoreGenerationAsync` (`ReplicaRestore.cs:78-112`) runs these steps
   in order:
   - It builds the target's connection factory, then the stage's, so options a factory refuses are refused before
     anything is written, and the refusal names the target.
   - It reads the manifest, then the frames (`:89-90`). A pump writes frames before the manifest that records them, so
     frames read after the manifest hold at least what it records.
   - It creates the target's folder when it is missing, removes the legacy `<DataSource>.partial` and
     `<DataSource>-wal.partial` names an earlier version staged under, and writes the base to the stage and the frames
     to the stage's `-wal` (`StageAsync`, `:118-147`), each copied in bounded chunks (ADR-0072).
   - It opens the stage, where SQLite applies the frames, checks it against the manifest (points 3 and 4), folds the
     frames into the file with `wal_checkpoint(TRUNCATE)` and closes it (`CheckStage`, `:163-192`). A fold that is not
     complete, or a `-wal` or `-journal` that still holds writes after the close, refuses with
     `InvalidOperationException`: another connection was reading the staged copy.
   - It flushes the staged file to disk (`FlushToDisk`, `:294-298`), folds the target's own writes (point 6), deletes
     the target's `-wal`, `-shm` and `-journal`, syncs the folder, renames the stage onto the `DataSource` with
     `DurableFileSystem.ReplaceDurably` (`DurableFileSystem.cs:62-78`) and syncs the folder again (`Publish`,
     `:356-366`). On Windows the folder sync is a no-op, so the rename is `MoveFileExW` with `MOVEFILE_WRITE_THROUGH`,
     which returns once the rename is on disk; `File.Move` passes no such flag. Elsewhere it is `File.Move`.

   From `CheckStage` to the rename nothing awaits and nothing reads the token (`:96-97`), so a cancellation cannot stop
   the restore between the sidecar deletes and the rename. Before the rename, the restore changes the target in two
   ways only: it folds the target's own writes into its file, and then deletes its sidecars. A `finally` removes the
   staged files it can (`RemoveStage`, `:371-377`) and zeroes both factories' key copies. Each working file opens
   through `SqliteDatabaseOptions.ForWorkingFile` (`SqliteDatabaseOptions.cs:290-323`): every setting of the caller's
   options, key and hook included, except the `DataSource`, with pooling off, because on Windows a pooled handle blocks
   the rename.
2. **An empty or short base is refused.** A 0-byte base throws `IncompleteRestoreException` ("found its base empty",
   `ReplicaRestore.cs:123-128`). A base of 1 to 511 bytes throws `StoreOpenException` with
   `StoreOpenFailure.NotADatabaseOrWrongKey` (`:133-139`). 512 bytes is SQLite's smallest page, and a database file
   holds at least one page. The check runs before any open, because SQLite's Unix file layer reports a 1-byte file as
   empty (`os_unix.c`, `unixFileSize`) and would open it as a new database. The premise that this build's sink writes
   no 0-byte base was measured on Windows and macOS for a store's first base and for the base after a rotation (R08a).
   The newest-first walk passes over a generation only when the sink returns no base (`:58-62`). Any other failure ends
   the restore: passing over a base that does not open, or that falls short of its manifest, would restore an older
   state without saying so.
3. **The sink names `base.db` by one rename.** `PutBaseAsync` writes the snapshot to `base.db.<random>.tmp` in the
   generation's folder (`FileMode.CreateNew`), flushes it to disk, and renames it onto `base.db`, replacing an earlier
   base of that generation (`FileSystemReplicationSink.cs:40-85`), by `ReplaceDurably`, as the manifest is too. A put
   that fails before the rename tries to remove its temp file and leaves the earlier `base.db`, or none. Then it syncs
   the folder, and the root for a new folder, before it returns. A put that creates the root first creates it with
   `CreateDirectoryDurably`, which syncs each new folder's entry into its parent. The port's documentation now asks
   the same of a sink: `OpenBaseAsync` returns a base only once its whole snapshot is stored, and may return one whose
   put failed after that, as when a folder sync fails after the rename (`IDurableReplicationSink.cs:56-59`).
4. **The manifest records the write-ahead log bytes shipped.** `ReplicationManifest` gains
   `public long? CommittedWalBytes { get; init; }` (`ReplicationManifest.cs:17-21`): the bytes the generation's frames
   file held when the manifest was written, rolled-back frames included, or `null` in a manifest an earlier version
   wrote. The pump sets it from its shipped offset after each append (`WalReplicationPump.cs:213-220`, `:261-267`).
   `FileSystemReplicationSink` stores the manifest as invariant decimal text, `"{head}"` or `"{head} {bytes}"`
   (`FileSystemReplicationSink.cs:159-161`). When a manifest records it, `CheckFrames` (`ReplicaRestore.cs:205-235`)
   runs three checks after the head check, in order:
   - a figure that is neither 0 nor 32 + n × (24 + page size), for the staged copy's page size, throws
     `InvalidDataException`: the manifest is damaged;
   - a frames file shorter than the figure throws `IncompleteRestoreException`: frames were lost;
   - when SQLite applied fewer bytes than the end of the last commit frame the frames file holds, it throws
     `IncompleteRestoreException`: a frame before that commit is damaged. The applied bytes are 32 + n × (24 + page
     size), where n is the frame count SQLite recovered, or 0 when it recovered none. `WalCommitScan.LastCommitEnd`
     (`WalCommitScan.cs:34-66`) reads the frame headers alone: the end of the last whole frame whose salts equal the
     log header's and whose commit size is non-zero. It takes the page size from the log header as SQLite writes it
     there, a power of two from 512 to 65536. A frames file with no header SQLite would read, or whose frames
     carry none of the header's salts, refuses the same way. Frames that a rolled-back
     transaction left after the last commit carry commit size 0 and ask for nothing, so an archive whose frames end in
     a rolled-back spill restores.
5. **A damaged manifest is refused.** `FileSystemReplicationSink.ReadManifestAsync` throws `InvalidDataException` when
   the text has two fields and either is not plain digits: cut off, empty, after a doubled space, or a damaged digit
   (`FileSystemReplicationSink.cs:196-224`). Only this version writes two fields, and reading one as absent would drop
   the check its other field still carries. A one-field text that is not a head still reads as absent, as before
   (`:205-210`).
6. **The target keeps its writes.** When the target's file holds bytes and its `-wal` or `-journal` holds writes,
   `FoldTarget` (`ReplicaRestore.cs:304-332`) opens it, sets `synchronous=FULL` and `checkpoint_fullfsync=ON` on that
   connection whatever the caller set, folds those writes into the file, and checks that no sidecar still holds writes
   before `Publish` deletes the sidecars. At `FULL`, SQLite syncs the file after the checkpoint copies the pages and
   before it truncates the `-wal`; at `Off` it skips that sync, and a power loss after the truncation could lose
   writes the old `-wal` alone held. `checkpoint_fullfsync` makes that sync `F_FULLFSYNC` on macOS. When it cannot
   (the file does not open, another connection is reading it, or writes remain), it throws `InvalidOperationException`
   that names the sidecar, and the target keeps every write it held. Beside an absent or empty file there is nothing to
   fold, and the restore opens nothing: an open there would create an empty database at the target and drop the `-wal`.
   The target's factory is built with `neverCheckpointOnClose` (`ReplicaRestore.cs:81`,
   `SqliteConnectionFactory.cs:131`). Each of its connections sets `SQLITE_DBCONFIG_NO_CKPT_ON_CLOSE` before it is keyed
   or reads a page (`:303-304`). A `Password` is then keyed through `sqlite3_key_v2` (`KeyWithPassword`, `:489`), as a
   raw key is, and not through the connection string, and the connection does not pool (`:218`). The reason: the
   `Password` keyword keys the connection and reads page 1 inside `SqliteConnection.Open`, before the factory holds it.
   When that read failed, SQLite's checkpoint on close deleted a `-wal` that held no frame it could read (R13 with a
   1-byte `-wal`, red before this change on Windows and macOS). Now a refused open of the target leaves its `-wal` in
   place. The public constructor is unchanged.
7. **Count the frames with PASSIVE, fold with TRUNCATE.** `SqliteEventStore.CheckpointTruncateCounted`
   (`SqliteEventStore.Replication.cs:176-187`) reads the log column of `PRAGMA wal_checkpoint(PASSIVE)`, then calls the
   unchanged `CheckpointTruncate`, whose result says whether the fold completed. A `TRUNCATE` that succeeds resets the
   log header before it reports, so its own log column reads 0. Measured on SQLite 3.50.4 with a 7-frame log:
   `TRUNCATE` returned (0, 0, 0) and `PASSIVE` returned (0, 7, 7). The count and the fold are two statements with no
   lock between them.
8. **The hook must not write.** `OnConnectionOpened` runs on the staged copy's connection, and on the target's when
   the restore folds it, because the working files open as the caller's database would. Its documentation now says the
   hook must not write to the database or checkpoint it (`SqliteDatabaseOptions.cs:284-286`). A writing hook is misuse.

## Consequences

- New refusals, each thrown before the target's name is written: an empty base (`IncompleteRestoreException`); a base
  of 1 to 511 bytes (`StoreOpenException`, `NotADatabaseOrWrongKey`); a staged base that does not open, with a wrong
  key among the causes (`StoreOpenException`) or SQLite's own `SqliteException` for a damaged one; frames shorter than
  the manifest records, or applied short of their last commit (`IncompleteRestoreException`); a damaged manifest
  (`InvalidDataException`); a staged copy another connection reads, and target writes that cannot be folded
  (`InvalidOperationException`). Options a factory refuses are refused before anything is written, and a restore whose
  base holds a page or more opens the staged copy, so a wrong key is refused with or without a manifest. Up to 0.59.2 a restore with no manifest opened nothing.
- An existing target whose `-wal` or `-journal` holds writes and does not open is refused. Up to 0.59.2 the restore
  replaced it. The message says to move the target's files aside, or delete them if those writes are not needed.
- The restored database is one file with no `-wal`, flushed to disk before the rename. `IncompleteRestoreException`'s
  messages now say "Nothing was written to" the target.
- A process that dies during a restore leaves the target as it was, absent, or the complete restore. It can leave the
  stage and its sidecars beside the target under the random name; a later restore neither reads nor removes them
  (R15). Only the legacy `.partial` names are removed. The stage is the archive's database under the same keys, so
  it still decrypts a scope a later shred erases from the live file: the erasure matrix
  ([crypto-shredding](../specs/metatron-crypto-shredding.md), the Replicas row) and the restore's documentation name
  its shape, `<DataSource>.<8 characters>.<3 characters>.tmp` with its `-wal` and `-shm`, and say to delete it while
  no restore of that target runs. If the folder sync after the rename throws, the restored file is in place, but its
  entry may not survive a power loss.
- A put cut off by a crash can leave `base.db.<random>.tmp` in the generation's folder. No restore reads it. It is a
  copy of the database under its keys, and the erasure matrix names it too.
- `ReplicationManifest.CommittedWalBytes` is a new public property, and the manifest text gains a second field, so
  this ships as a minor, 0.60.0. The public API fixture of `Metatron.Sqlite` gains that one line.
- Archive compatibility. A manifest an earlier version wrote reads with `CommittedWalBytes` null, and only its head is
  checked. The pump of this version writes both fields into the generation it ships, at its next ship. Versions 0.28.0
  to 0.59.2 parse the manifest as one number (`long.TryParse` with `NumberStyles.None`), so they read a two-field
  manifest as absent and restore that generation with no manifest check. A third-party sink that does not persist the
  new property gets the head check only.
- Rejected: a digest of the `stream_floors` table in the manifest. It covers one table, and the pump would scan and
  hash that table on each ship. The bytes shipped are tied to no table: they span floor, anchor, chain and schema
  pages alike, read no table, and cost one pragma column the fold already runs.
- Rejected: comparing the applied bytes with `CommittedWalBytes`. The pump's offset runs to the `-wal`'s physical end,
  which can hold a rolled-back transaction's frames. Measured: after a refused batch of 1200 events that spilled into
  the `-wal`, and one more append, that check refused an archive that held every acknowledged event. The earlier
  restore restored the same archive whole.
- Rejected: comparing only the frames file's length with `CommittedWalBytes`. It misses a frame damaged in place.
  Measured on a 30-frame generation with one byte flipped in one frame at a time: a head-and-length check restored
  every one, and in 24 of the 30 the restored store accepted a second create of the emptied stream. The scan refuses
  all 30.
- Rejected here: recording only bytes up to the last commit frame in the pump. That changes the pump's tail read,
  which its own change owns. `WalCommitScan` reads frame headers alone, so that change can absorb it.
- Rejected: opening the newest base first and falling back past one that does not open. A damaged newest base would
  restore older data without saying so.
- Rejected: one fixed staging name. Two restores at once into one target would share it and could publish a torn
  stage. Each run takes a random name, and no lock is held.
- Rejected: copying the target's `-wal` aside before its open and back after a refusal. It costs a copy on each fold,
  and a death between SQLite's delete and the copy back leaves the bytes under the temporary name only.
- Rejected: opening the staged copy without the hook. The staged copy opens as the caller's database would, with any
  extension the hook loads.
- Open: damage to the salt bytes or the commit-size bytes of the final commit frame alone makes the scan take that
  frame for a leftover or a frame inside a transaction. The scan then ends at the commit before it, and that one
  commit is lost without a refusal (`WalCommitScan.cs:31-33`). When that commit is a retention that removed the last
  events, the head the manifest records is reached without it, and the restore publishes the rows it removed.
- Open: an `OnConnectionOpened` hook that writes on the staged copy adds its frames to the count SQLite reports, which
  can hide a damaged frame. One that checkpoints it leaves nothing counted, which refuses a complete archive
  (`ReplicaRestore.cs:203-204`). The hook's documentation forbids both; the restore does not detect them.
- Open: on Windows, a staged file that a hook's connection keeps open stays beside the target. The refusal names it
  and says to delete it.
- Open: a generation with no manifest, or one an earlier version wrote, gets no frame check. A base from an earlier
  sink that is torn only in its last page opens, and without a manifest it is published.
- Open: a second process that writes the target between the target's last sidecar check and the rename loses those
  writes, and a target file deleted between `FoldTarget`'s length read and its open is created empty there. Both need
  another process on the target during a restore; the method's documentation asks for a wiped or absent target.
- Open: the result review measured, at 0.59.1, a pump that did not ship commits written over a rolled-back spill
  region while `DurableSequence` advanced. That is the pump's fault and its own change.
