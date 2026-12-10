# ADR-0117: replication reads the files SQLite names, and a re-key replaces the file a link leads to

**Status:** Accepted · **Refined by [ADR-0125](0125-a-re-key-refuses-its-own-working-files-by-identity-and-a-completed-target-matches-the-sources-kept-facts.md)** (a re-key compares its working names with the source and the target by file identity; a sidecar entry that cannot be read is refused) · **Refined by [ADR-0128](0128-a-uri-query-stays-out-of-messages-and-export-refuses-a-taken-staging-name.md)** (decision 8's cut also applies where a factory refusal, a log-sink line or a `StorePath` names a `file:` URI data source; `ArchiveSegment` and a `file://` authority are refused)
**Date:** 2026-12-09
**Supersedes in part:** [ADR-0104](0104-a-raw-key-migration-keeps-the-salt.md): decision 2's sentence "On Linux and
macOS the repair resolves a symbolic link at the end of the path first, because SQLite names the journal after the
link's target." [ADR-0097](0097-the-replication-base-reads-through-sqlites-own-file-layer.md): its sentence "The
`-wal` tail (ADR-0071), the restore and the re-key reach the files by name, and a URI read as a path names another
file or none.", for the tail only; the `file:` URI refusal and the rest of ADR-0097 stand.
[ADR-0075](0075-faithful-ledger-rekey.md): where the target is a symbolic link, the "sibling `.rekey.partial`", the
"`.rekey.lock` beside the target" and the place step now mean the file the link leads to, not the link. The rest of
ADR-0075 and ADR-0104 stands.

## Context

SQLite's Unix layer resolves every symbolic link in a database path and names the `-wal`, `-shm` and `-journal` after
the real file (os_unix.c, `unixFullPathname`). Its Windows layer keeps the full path as spelled (os_win.c,
`winFullPathname`). Up to 0.55.7, Metatron built file names from the caller's spelling of `DataSource` instead. Five
faults followed.

1. **Replication through a link shipped no write-ahead log.** The pump read `<DataSource>-wal`. Through a link on Linux
   or macOS, SQLite writes the `-wal` beside the real file, so the pump found no tail, wrote no manifest, and still
   moved `DurableSequence` to the head. A copy of the sink restored to the base alone. `StorageStats.WalFileBytes`
   read the same wrong name and reported 0.
2. **An in-place re-key through a link left the real file under the old password.** On Linux and macOS the rename
   onto the link replaced the link with the re-keyed file, and the real file kept the old key. On Windows
   `File.Replace` onto a file link threw, and the re-key aborted. The partial, the lock and the sweep of leftovers sat
   beside the link, so a lock held beside the real file did not stop a re-key through the link. A source that was a
   link to a missing file made an empty ledger at the link's destination, and on Linux and macOS the re-key reported
   success with no events.
3. **The re-key never synced the folder after its swap.** On Linux and macOS a power loss after a reported success
   could bring back the old-key file.
4. **On Windows, a re-key or a raw-key migration could miss committed writes.** A store opened through one spelling (a
   link, or the real path) that did not close cleanly leaves its writes in a `-wal` named after that spelling. A
   re-key or `MigrateToRawKeyAsync` whose source opened through the other spelling did not read them. The re-key could
   report success with fewer events, and its clear of stale sidecars could delete that `-wal`.
5. **The `file:` URI refusal echoed the whole URI**, query included, so a `key=` or `hexkey=` value reached the
   exception text.

## Decision

1. **A live store's file names come from SQLite.** Right after the writer connection opens, the store records
   `SqliteEventStore.DatabaseFile` from that connection's `DataSource`, which Microsoft.Data.Sqlite takes from
   `sqlite3_db_filename`. It is null for a database with no file. The base snapshot, both `-wal` reads of the pump and
   `WalFileBytes` use it. `DataSource` keeps the caller's spelling, so every message still names what the caller
   wrote.
2. **With no connection open, one home answers where the database is.** `DatabaseFileLocation.Locate` resolves a
   spelling once and returns two names:
   - the real file, the one a rename must replace. On Linux and macOS it is realpath(3) of the path made absolute but
     not normalised, so `..` is resolved after the link before it, as the kernel and SQLite do. A name with no entry
     yet keeps its own name in its resolved folder. On Windows it is the final target of a link at the end of the
     path (`File.ResolveLinkTarget`); a rename already follows links among the folders.
   - the SQLite name, the one SQLite gives the database and its sidecars: the full path as spelled on Windows, the
     real file elsewhere.
   The realpath binding (`Posix.RealPath`, `realpath$DARWIN_EXTSN` on macOS) is the only one. The inspector's
   `ResolvedPath` now calls it, and the raw-key migration's own end-of-path resolver is deleted: it names the journal
   and checks the `-wal` and `-journal` through `Locate`.
3. **A path that leads to no file is refused before any write.** A link to nothing, a loop of links or more links
   than the system follows, a folder this account may not search, a part that cannot be read, or a path longer than
   the system allows throws `InvalidOperationException`: "{operation} cannot use '{spelling}': it does not resolve to
   a file, because {reason}. Nothing was changed." Advice follows only where one move helps.
4. **A re-key works beside the real target file and swaps that file.** The partial and the lock sit beside the real
   file. `File.Replace` (in place) or `File.Move` (a new target) renames onto it, so a link stays a link. In place is
   still decided by `FileIdentity.SameFile` of the two real files. The source and target opens use the SQLite
   names. The stale `-wal`,
   `-shm` and `-journal` cleared after the swap are the ones named after the target's SQLite name. Leftover partials and
   `.rekey.bak` files are swept beside the real file and beside the target as spelled, where older builds left them.
   Before any working file is made, the re-key refuses:
   - a working-file name that is a symbolic link or one of the request's own spellings;
   - a real folder whose network-filesystem check fails, with `StoreOpenException` that names the spelling and the
     real file;
   - a lock file the folder refuses, with `InvalidOperationException` that names the real folder.
   A failed copy of the source into the partial names the partial's folder.
5. **Just before the swap, the re-key resolves both spellings again.** When either now leads to another file than at
   the start, it throws `InvalidOperationException` ("stopped before the swap") and replaces nothing.
6. **A re-key reports success only after the real file's folder is synced.** After the swap it clears the stale
   sidecars and calls `DurableFileSystem.SyncDirectoryEntry` on the real file's folder (a no-op on Windows, where
   NTFS journals the entry). A failure there throws `IOException`: the ledger is in place, the swap is not proven to
   survive a power loss, and the caller should keep the old keys and any backup, restart the machine, then open the
   ledger with the new keys: an open after a restart reads what is on disk, so only that open proves the swap. It is
   never a `LedgerRekeyAbortedException`. Both no-op roads sync the folder before they return
   `Performed = false`, and fail the same way. The in-place no-op runs outside the build's abort handler.
7. **A re-key never runs past writes its source open does not read.** On every road it refuses a non-empty `-wal` or
   rollback `-journal` named after the real source file that is not the one of the source's SQLite name; in place it
   also checks the `-wal` and `-journal` of the target's SQLite name. In every journal mode `SqliteJournalMode` offers,
   such a sidecar is non-empty only while it holds writes. The re-key checks before it compares an existing target,
   takes its lock, sweeps or builds anything. `MigrateToRawKeyAsync` checks the real file's `-wal` and `-journal` the
   same way, before it opens the file. The refusal names the sidecar, says nothing was changed, and says to open the
   ledger once through the spelling that owns it, dispose the store, and run again.
8. **The URI refusal shows the URI only up to its query or fragment**, which it replaces with `?...`.

## Why

A key rotation exists to retire a leaked password, and replication exists to survive a lost disk. Through a link,
each did the opposite of what it reported: the old-key file survived a successful re-key, and the replica held only
the base while `DurableSequence` said every event was safe. Both came from one shape: a file name built from the
caller's text while SQLite used another file. SQLite's own answer is the truth for an open store, and realpath(3) is
the operating system's own answer for a path with no connection open. The .NET link API differs from SQLite on
Unix: `File.ResolveLinkTarget` resolves only a link at the end of the path, and `Path.GetFullPath` joins `..` as
text.

## Accepted residual

- **Replication's wider "never".** `DurableSequence` still moves to the head after an empty tail read
  (`WalReplicationPump.ShipPendingAsync`). Through a link the tail now holds the frames SQLite wrote, so on that road
  the durable position comes from shipped frames. The other roads to an empty tail are a separate fault with its own
  fix.
- **Restore and the inspector through a link.** `RestoreFromArchiveAsync` still moves the restored file onto the
  `DataSource` spelling, so a link there becomes a plain file. The inspector's `-wal` read check
  (`FileReadability.WhyDatabaseUnreadable`) still names the `-wal` after the spelling, so through a Unix link it finds
  none and checks nothing. Both are left to a separate fix, which reuses `DatabaseFileLocation`.
- **A hot `-wal` or `-journal` under a third spelling.** On Windows, a sidecar named after a link the request never
  names is not found: finding it would take a scan of every folder.
- **Hard links.** `FileIdentity.SameFile` calls two hard-link names one file, so the re-key runs in place, but the
  swap replaces one name and the other keeps the old-key file. SQLite documents several links to one database as
  unsupported.
- **The pre-swap check compares path strings.** It cannot see a different file put at the same path, and on Windows
  it cannot see a folder link re-pointed during the build. Both need deliberate interference during the re-key.
- **A re-key that keeps the database password, run again after a failed post-swap sync.** The in-place re-run reaches
  the no-op only when the current password no longer opens the file. With the password kept, the source opens under
  it; a new chain key then fails `VerifyIntegrity` and reports a tampered ledger (`SourceIntegrityFailed`), and a new
  payload master alone fails the decode (`SourceUnopenable`). The `IOException` therefore promises no re-run.

## Consequences

- (+) A store opened through a link replicates the file SQLite writes: a copy of the sink restores to the durable
  head, and `WalFileBytes` counts the real `-wal`.
- (+) An in-place re-key through a link re-keys the real file on Linux, macOS and Windows, and the link stays a link.
- (+) On Linux and macOS a successful re-key's swap is synced to disk before it returns.
- (+) A link to nothing, a loop, or a working file that is a link is refused with nothing changed.
- (+) A key in a `file:` URI no longer reaches an exception text.
- (-) A re-key whose link leads to another folder or volume needs write access and a local disk there, not beside the
  link.
- (-) A caller can now meet new refusals: a path that leads to no file, an unread `-wal` on Windows, a working-file
  name in use, and a link changed during the build. Each says nothing was changed.
- (-) A re-key resolves each path at the start and again before the swap, and syncs a folder: a few more system
  calls per re-key.
- **Versioning:** no public signature changes and no stored-format change: a patch bump, all four packages in
  lockstep.
