# Changelog

All notable changes to Metatron (the four packages: `Metatron`, `Metatron.Sqlite`, `Metatron.Testing`,
`Metatron.Tool`) are recorded here. The format follows [Keep a Changelog](https://keepachangelog.com/);
this project is on the `0.x` line, so a minor bump may carry a breaking change (no stability promise yet).
The *why* behind each decision lives in `docs/adr/`.

## [0.63.4]

### Fixed
- **Several processes can open one new password-encrypted store at the same moment.** The first one created the file,
  and the others failed with a `StoreOpenException` that called a correct password wrong. An open that meets this now
  opens once more and reads the salt the first one wrote (ADR-0136). Stores with a `RawKey`, and unencrypted stores, did
  not have the fault. No stored event was lost; a process whose open failed did not record its event.

### Samples (not packaged)
- **The agent flight recorder, a companion to sample 16.** A small program that Claude Code or Codex starts from a hook
  once per event. It records which tools ran, in which session and when, in an encrypted log, and never the prompts, the
  tools' input and output, or the messages. `show` reads a session back and `verify` checks the log. The guide "Record an
  AI agent's run" shows how to set it up on Windows and macOS.

## [0.63.3]
### Changed
- **Each package's page reads plainly.** The four descriptions and package readmes say what Metatron is and what each
  package gives you, in plain words, without internal jargon. The packages carry an icon (the logo's linked boxes)
  and declare their licence as the `MIT` expression, so nuget.org and IDEs show "MIT"; the licence text still travels
  in each package. No code changes.

## [0.63.2]
### Changed
- **The packages on the private feed link to the private repository.** Each package's repository and project links, and
  its readme's link, name the private repository. The packages on nuget.org name the public one. No code changes.

## [0.63.1]

### Fixed
- **A replication restart base no longer undoes a write that adds no event.** A shred, `RewritePayload`, a
  partial `TruncateBelow`, `RechainLog` or a snapshot delete leaves the head where it was. A restart base copied before
  such a write then tied the restore's floor, the restore chose it, and the old data came back; after a shred the old
  key returned. Every base the pump puts (the first generation, a fault restart, a broken restart, the retry of a final
  flush and a rotation) now follows a `TRUNCATE` checkpoint that emptied the `-wal`, taken under the write gate
  (ADR-0130).

### Changed
- **Replication can stall while a local reader holds the checkpoint.** The restart's checkpoint does not wait for
  readers. When another connection keeps it from emptying the `-wal`, the pump puts no base and retries after a backoff.
  Replication lags with the lag visible in the status, raises no fault, and catches up when the reader ends.
- **A close with such a reader can fault.** While the store is closing, a refused restart counts against the pump's six
  failed attempts. The close is bounded (4.5 s measured) and the pump is then faulted. The archive lacks the last
  events until the next open, which ships them.
- **A generation holds its base snapshot until its first frames ship.** Until the sink acknowledges them, a checkpoint
  by another connection cannot pass the base and reports busy, and the `-wal` grows in that time. This keeps an outside
  `TRUNCATE` from dropping an append or a shred the pump had not shipped yet.
- The failed-attempt count now runs across passes. It resets after a manifest put and once after the startup pass.
- The fault message names two causes, a refused sink put or a checkpoint another connection kept from finishing,
  and a remedy for each.

### Known limit
- An archive that a 0.63.0 or older pump wrote can still end in a stale base-only generation, and a restore may return
  the old data from it. One open with 0.63.1 of the database that still holds the erasure puts a fresh checkpointed
  generation, which cures it. A copy restored from the stale generation itself still holds the old data: apply the
  erasure again before it replicates.

No public API changed. The manifest format, the sink port and `ReplicaRestore` are unchanged.

## [0.63.0]

### Fixed
- **A libsecret revoke, lookup or first mint no longer trusts an empty search beside a locked collection.** A
  Secret Service may leave a locked collection's items out of a search; KeePassXC does so for a locked database. So
  `LibsecretKeyProvider.RevokeKey` could report a key gone while it survived, `TryGetKey` could answer absent, and a
  first `GetOrCreateKey` could store a second key beside the hidden one. When the search finds no item, the provider
  now reads each listed collection's `Locked` property live, through `org.freedesktop.DBus.Properties.Get`, just before
  and just after the search. If any reads as locked, or cannot be read, it throws `CryptographicException`, and it
  throws too when the two reads disagree: a collection appeared, went, locked or unlocked between them. The message
  names each such collection and says "cannot prove the key is gone" for a revoke, or "cannot prove the key is absent"
  for a lookup or a mint; a change between the reads also says "the Secret Service's collections changed during the
  call" and asks for a retry (ADR-0129). A search that finds an item throws the same words as before.
- **A key file that is a dangling link is unreadable, not absent.** `DpapiKeyProvider.TryGetKey` and
  `UnprotectedFileKeyProvider.TryGetKey` answered false when the key file was a link whose target was missing or on a
  volume that was not mounted. A `NeverMintKeys` open then threw `StoreKeyMissingException`, whose advice to provision
  the key sent the operator to make a new key while the real key sat on the target. A file-not-found or folder-not-found through a link now throws
  `CryptographicException` that names the link and its target. A link whose target cannot be read throws too.
- **A DPAPI revoke no longer deletes a key file that is a link.** `DpapiKeyProvider.RevokeKey` deleted the
  link and returned, and the protected key stayed at the target. It now throws `CryptographicException` before any
  delete, naming the link and its target, and leaves both in place. `UnprotectedFileKeyProvider` has no revoke.

### Changed
- **`LibsecretKeyProvider` also loads `libgio-2.0`**, for the collection reads, with the same `.so.0`, `.so.1` and
  unversioned fallbacks. A machine without it fails closed. The missing-library message names GIO when libsecret
  itself loads; when libsecret cannot load because GIO is missing, the message names libsecret.
- **The file providers' `GetOrCreateKey` documentation** and the key-providers spec now say that it creates a missing
  key folder and mints a new key whenever no key file is found there, so a key folder whose volume is not mounted can
  receive a new key. An existing deployment should open with `TryGetKey`, which `NeverMintKeys` uses.
- **Messages.** A lookup's refusal for a path it cannot examine now ends "Whether the key exists is unknown. Failing
  closed; fix the access or the device and retry." The missing-function message names "libsecret or GLib". Code that
  matches the old words must follow.

- **Upgrading:** a caller can meet these new refusals, each a `CryptographicException`:
  - from `LibsecretKeyProvider.RevokeKey`, with "cannot prove the key is gone", when no item holds the name and a listed
    collection reads as locked or cannot be read. On GNOME Keyring a locked collection that holds no Metatron key counts
    too. `ShredStreamKey`, `ShredKeyScope`, `RevokeScopeKey` and `RevokeKeyScope` meet it after the local tombstone is
    written; unlock the collections the message names and call the same method again, which revokes again;
  - from `LibsecretKeyProvider.TryGetKey` and a first `GetOrCreateKey`, with "cannot prove the key is absent", in the
    same state. A `NeverMintKeys` open, `GetExistingPassword`, and any open or write that mints a new key under this
    provider meet it. Unlock the collections and retry;
  - from all three, with "the Secret Service's collections changed during the call", when no item holds the name and a
    collection appeared, went, locked or unlocked between the two reads. Retry;
  - from all three, when the Secret Service's collection list cannot be read or is not a list of object paths;
  - from `DpapiKeyProvider.TryGetKey` and `UnprotectedFileKeyProvider.TryGetKey`, when the key file is a link and no
    file was found through it, or its target cannot be read. Up to 0.62.0 they answered false, and a `NeverMintKeys`
    open or `GetExistingPassword` threw `StoreKeyMissingException`. Mount or restore the target, or remove the link if
    the key is truly gone, and retry;
  - from `DpapiKeyProvider.RevokeKey`, when the key file is a link, live or dangling. Up to 0.62.0 it deleted the link
    and returned. The message names the file the link chain ends at, when it can follow the chain; if that file holds
    the key, delete it, then remove the link and retry. When it cannot follow the chain, follow every link to the final
    file and delete that file, never an intermediate link.

  KeePassXC users: with the recycle bin on, its default, a revoke moves the item to the bin, where no Secret Service
  client can see it, so `RevokeKey` returns while the key stays restorable from KeePassXC. After a revoke, permanently
  delete that one recycled entry (or turn the recycle bin off for the database that holds Metatron keys). Open items,
  named in ADR-0129: a database KeePassXC has closed is not listed, so it is not seen; a collection that locks and
  unlocks again between the two reads is not seen; the collection reads always ask the D-Bus Secret Service, even where
  libsecret keeps the items in its own file backend, as it can in a Flatpak or Snap, so a locked collection in the
  desktop service refuses a revoke, lookup or mint there; a DPAPI revoke of a link to an unreachable share waits for the
  share before it refuses; and the collection reads have no overall deadline.
- **Versioning:** no public signature changes, and the public API fixtures do not change. The new refusals change
  public behaviour, so this is a minor bump on `0.x`, all four packages in lockstep.

## [0.62.0]

### Fixed
- **A `file:` URI data source's query no longer reaches Metatron.Sqlite's refusals, log-sink lines or `StorePath`.**
  A SQLite `file:` URI can carry a key in its query (`key=`, `hexkey=`). The factory's open refusals, the
  schema check, the network-filesystem guard's refusals and its two `ILogSink` warnings, the file-access refusals, and
  the four exceptions with a `StorePath` printed the data source whole. They now show a `file:` URI up to its first `?`
  or `#`, followed by `?...` (ADR-0128). The scheme is matched in any letter case. A data source that does not start
  with `file:` is shown whole, as before.
- **A `file://` data source whose authority SQLite refuses is refused before SQLite parses it.** SQLite reads a
  `file://` authority up to the next `/`, and refuses any authority but an empty one or `localhost` with an error that
  repeats it. Written before a Windows backslash path or a bare file name, `file://` puts the query in the authority,
  so SQLite's own `SqliteException` carried the key. The `SqliteConnectionFactory` constructor now throws
  `ArgumentException` that shows the data source up to its query, and says to write `file:/var/lib/app/ledger.db`,
  `file:///C:/data/ledger.db`, or the plain path. Only the lower-case `file://` is checked: Microsoft.Data.Sqlite hands
  SQLite a URI only for that spelling.
- **`ArchiveSegment` refuses a `file:` URI data source.** The archive's name is built from the data source, so a URI's
  query could reach the file name, `ArchiveResult.Path` and the messages that name the file. On a writable store whose
  data source is a `file:` URI, other than an in-memory one, it now throws `ArgumentException` before it names any
  file. A read-only store still throws `StoreReadOnlyException` first.
- **A data source that starts with `FILE:` or `File:` is a plain path, as SQLite reads it.** SQLite reads a data
  source as a URI only when it starts with the lower-case `file:`. `ArchiveSegment`, durable replication, restore,
  re-key and raw-key migration refused any spelling as a URI, so a Linux store opened as `FILE:ledger.db` could append
  and then fail to archive. An encrypted store at such a path had `?cipher=chacha20` appended to its file name, which
  names another file. Every check now uses SQLite's rule: such a data source is no longer refused as a URI, and an
  encrypted store at it gets the cipher through a `file:` URI built from the path. Messages still cut the query of a
  data source that starts with `file:` in any letter case.
- **`metatron export` no longer deletes a file at `FILE.partial`.** An export to a new or ordinary
  `--output FILE` deleted whatever was at `FILE.partial` before it staged there. Exporting to `report.ndjson` destroyed
  a saved `report.ndjson.partial`, and two exports to one output on Linux or macOS could unlink each other's staging
  file. The export now creates `FILE.partial` with `FileMode.CreateNew`, only when nothing is at that name. When a
  file, a folder or a link, dangling or not, is there, it exits 1, names it, and leaves it as it is. The database guard
  still runs first. A failure after the create deletes the staging file by its name and leaves `FILE` as it was. When
  that delete fails, because another program has the staging file open, a line on stderr names `FILE.partial`, says
  it holds decoded plaintext when the store is encrypted, and says to delete it.
- **The refusal of a `FILE.partial` whose file identity cannot be read no longer says to remove it.** That file may
  be the database under another name. The refusal now says the file is as it was, and to choose another `--output`
  name.

### Changed
- **`StorePath` holds the shown form.** `StoreReadOnlyException`, `StoreSchemaVersionException`,
  `StoreKeyMissingException` and `StoreChainMismatchException` set `StorePath` to the path their message shows: a
  `file:` URI up to its query or fragment, then `?...`. A plain path is unchanged. `SqliteConnectionFactory.DataSource`
  still returns the data source as the options give it.
- **The export documentation** (README, `metatron --help`) says where a killed export leaves the events it wrote,
  decoded plaintext when the store is encrypted: in `FILE.partial` for a staged output, and in the file a link leads
  to for a link. The README's sentence on a failed export
  now speaks of a half-written `FILE`, where it said "file". The exit-1 lists gain the taken staging name.

- **Upgrading:** a caller or a user can meet these refusals and exit codes:
  - `ArgumentException` (`ParamName` `options`) from the `SqliteConnectionFactory` constructor for a `file://` data
    source whose authority, up to the next `/`, is neither empty nor `localhost`. Up to 0.61.0 the open threw SQLite's
    `SqliteException` ("invalid uri authority"). Write `file:` and the path with forward slashes, or the plain path;
  - `ArgumentException` (`ParamName` `DataSource`) from `Maintenance.ArchiveSegment` on a writable store whose data
    source is a `file:` URI, other than an in-memory one. Give the plain path;
  - exit 1 from `metatron export --output FILE` when anything is at `FILE.partial` and `FILE` is new or an ordinary
    file. Up to 0.61.0 the export deleted a file or a link there and exited 0, or exited 2 for a folder and, on
    Windows, for a read-only file or one another process held open. If the file is yours, move it aside or choose
    another `--output`. If an interrupted export left it and no other export to `FILE` is running, remove it and run
    the export again. An output that is a link, a device or a pipe is written directly and does not read that name;
  - exit 2, rarely, on Linux and macOS, with an empty `FILE.partial` left behind, when another process locks the new
    staging file between its create and the export's own lock. The next export exits 1 and names the file.

  Messages and the four `StorePath` values change for a `file:` URI data source that holds `?` or `#`. Code that
  compares `StorePath` with its own data source must compare with the shown form. Open items, named in ADR-0128: the
  network probe's detail can still show the query for a data source over 32,767 characters on Windows;
  `ArchiveSegment` still names its archive from an in-memory `file:` URI and its query; and the staging file's cleanup
  and publish go by name, so two exports at once to `X` and `X.partial` can disturb each other.
- **Versioning:** no public signature changes. `StorePath`'s value and the new refusals change public behaviour, so this
  is a minor bump on `0.x`, all four packages in lockstep. The public API fixtures do not change.

## [0.61.0]

### Fixed
- **A close whose final replication flush fails is now visible after the close.** `GetReplicationStatus`
  read the head through the closed connection and threw `ObjectDisposedException`, so a host could not learn that the
  last frames never reached the sink. The store now reads its head as the close begins, and the status keeps answering
  after the close: `IsFaulted` is the signal that the flush failed, with the pump's fault in `FaultMessage`.
  `DurableSequence` is the position the flush reached; it can equal `LastSequence` when every event was already durable
  and only the final base upload failed. After a close, `LastSequence` is the head of the latest reading since the close
  began: the head read then, or the final flush's own capture (ADR-0127).
- **A write that races `Dispose` no longer commits past the final flush.** `RewritePayload`, `RechainLog`,
  `TruncateBelow`, `ShredStreamKey`, `ShredKeyScope`, `RevokeScopeKey`, `RevokeKeyScope` and
  `SqliteSnapshotStore.Delete` checked only that the store was not yet closed. One that won the write lock after the
  close began could commit after the replication pump's final flush, so a restore brought back a payload or a key the
  caller was told was erased. They now throw `ObjectDisposedException` once a close began, before any tombstone, cache
  poison or key revocation runs.
- **After a blocked rotation and a WAL reset, the pump no longer reports frames it never shipped as durable.**
  A reader that held the `-wal` made the rotation's checkpoint busy; once it let go, SQLite wrote the
  `-wal` again from its first frame at the same length, and the pump, which compared only lengths, saw nothing new.
  The pump now reads the log header's salts. When they change under a generation, or the `-wal` shrinks during the
  pump's read of it, it starts a new generation: a fresh base, then the `-wal` from its start.
- **Commits written over a rolled-back spill now ship.** A transaction that spilled into the `-wal` and rolled
  back left frames past the last commit, and the pump's offset ran to the file's end. Later commits written below that
  offset never shipped, yet `DurableSequence` advanced: an archive that reported 9 events durable restored 6. The pump
  now ships frames up to the last commit frame only, and moves its offset only by the bytes the sink acknowledged.
- **Restore no longer picks a stale restarted base.** A restarted generation puts the database as of its last
  checkpoint as its base, then ships the frames that complete it. A failure between the two left a base-only
  generation, and `RestoreFromArchiveAsync` restored it, below what the status had reported durable. A generation with
  no manifest whose staged copy's `AUTOINCREMENT` high-water mark is below the head the nearest older manifest records
  is now passed over, and the older generation is restored, or the restore refuses. The walk also carries the highest
  head a newer generation's manifest records, so it never publishes an older generation below a head the archive
  recorded as durable.
- **A complete archive whose last capture straddled a truncation restores again.** Restore compared the manifest's head
  with the highest sequence still present, which a truncation committed between the pump's head read and its tail read
  had lowered, so it refused a complete archive. It now compares the `AUTOINCREMENT` high-water mark, which a truncation
  never lowers.
- **A failed first listing no longer reuses generation 1.** When the sink's first `ListGenerationsAsync`
  failed at open, the retry numbered its generation from 0 and took generation 1. It replaced that generation's base and
  appended to its frames. The pump now chooses a number only from a listing that succeeded, and a retry lists again.
  `FileSystemReplicationSink.ListGenerationsAsync` returns an empty listing only when its root folder does not exist;
  a root it cannot read (an unreachable share, no permission) now throws instead of reading as an empty archive.

### Changed
- **What a generation's frames hold.** A `frames.wal` the pump writes is the WAL header plus committed frames of one
  salt pair, and ends at a commit frame. `ReplicationManifest.CommittedWalBytes` counts those bytes only; its
  documentation no longer says "rolled-back frames included". A WAL reset now starts a new generation, so an archive
  can hold more generations than before. With two stores on one file, the pump can put one more manifest of the same
  shape before it raises `DurableSequence`. `base.db`, `frames.wal` and `manifest` keep their names and layout.
- **What restore picks.** `RestoreFromArchiveAsync` restores the newest generation that has a base and is complete. Each
  manifest is read from the sink at most once per restore.
- **Three projection writes still commit while a close drains the notifier**: `SqliteCheckpointStore.SetPosition`,
  `SqliteTransactionalProjectionPump.RunToHead`'s page commit and `SqliteSnapshotStore.Save` are not refused once a
  close began, so a notifier callback the close drains can still run them. One that commits before the pump's final
  capture reaches the replica; one that commits after it does not.
- **`GetReplicationStatus` documentation.** It no longer says reading it never blocks. On a replicating store with
  `SqliteLockingMode.Exclusive`, the live read takes the write lock and waits behind a write or a pump capture.

- **Upgrading:** a caller can meet these refusals and status changes:
  - `ObjectDisposedException`, once `Dispose` or `DisposeAsync` has begun, from `Maintenance.RewritePayload`,
    `RechainLog`, `TruncateBelow`, `ShredStreamKey`, `ShredKeyScope`, `RevokeScopeKey`, `RevokeKeyScope`,
    `SqliteSnapshotStore.Delete`, and `Reclaim` on a store without a sink, where they used to commit. Appends and
    `RewritePayloads` already threw it;
  - `GetReplicationStatus()` returns a status after the store is closed, where it threw `ObjectDisposedException`. It
    still returns `null` when no sink is configured;
  - `ReplicationStatus.IsFaulted` is also `true` when the store could not read its head as it closed. `FaultMessage`
    then ends with "The head sequence could not be read when the store closed (...), so LastSequence is the highest
    head the replication pump read and may be below the head of the file.", after the pump's own message when the pump
    also faulted;
  - `RestoreFromArchiveAsync` can restore an older generation than it did up to 0.60.0 for the same archive, when a
    newer generation with no manifest falls below an older manifest's head;
  - `RestoreFromArchiveAsync` throws `IncompleteRestoreException` when a manifest records a head that no generation
    with a base reaches. Up to 0.60.0 it restored a stale or older base and returned `true`. It does not return
    `false` ("start fresh") in that case;
  - `RestoreFromArchiveAsync` throws `InvalidDataException` when a manifest it reads on its walk is damaged: that of a
    newer generation whose base is missing, or the nearest older one of a generation with no manifest. Up to 0.60.0 it
    read only the restored generation's manifest;
  - `FileSystemReplicationSink.ListGenerationsAsync` throws when it cannot read its root folder, where it returned an
    empty listing. It still returns one when the folder does not exist.

  A sink on the default no-op `PutManifestAsync` records no floor, so restore passes over none of its generations;
  implement `PutManifestAsync` and `ReadManifestAsync` to gain the pass-over. Open items, named in ADR-0127: after a
  truncation of all events, `DurableSequence` can stand above `LastSequence` until the next pass ships it, or after a
  close whose final flush failed; a truncation of all events shipped under a manifest lowers the floor to 0; a restart
  base taken before a shred ties the floor and is chosen.
- **Archive compatibility:** either version reads the archives the other wrote. An archive an earlier pump wrote can
  still hold rolled-back frames; the restore's frame-header scan handles them as before.
- **Versioning:** no public member changed, and the public API fixtures are unchanged. Stored behaviour and the
  refusals above changed, so this is a minor bump on `0.x`, all four packages in lockstep.

## [0.60.0]

### Added
- **`ReplicationManifest.CommittedWalBytes`** (`long?`, init-only): the write-ahead log bytes a generation's frames file
  held when its manifest was written, rolled-back frames included. The replication pump sets it each time it ships
  frames. `null` in a manifest an earlier version wrote. `FileSystemReplicationSink` stores the manifest as
  `"{head} {bytes}"` when the property is set, and as `"{head}"` when it is `null` (ADR-0126).

### Fixed
- **A refused or interrupted `RestoreFromArchiveAsync` no longer leaves a shortened database at the target.** The
  restore wrote the base and the frames at the target, then opened them to check the head, so a refusal left the short
  database there for the next open to run on. It now stages the generation beside the target under a fresh name,
  `<DataSource>.<random>.tmp`, checks the staged copy against the manifest, folds its frames into that one file,
  flushes it to disk, and renames it onto the `DataSource`, a rename written through to disk on Windows. If it throws
  before that rename, the target's database file is as it was, or still absent. The restored database has no `-wal`.
  A restore killed before its cleanup can leave the staged copy, which still decrypts what a later shred erases from
  the live file; the erasure matrix in `docs/specs/metatron-crypto-shredding.md` names its shape and says to delete it.
- **A torn base is no longer restored.** `FileSystemReplicationSink.PutBaseAsync` copied the snapshot straight into
  `base.db`, so a crash or a full disk during the copy left a torn or empty base, and the restore published it. The
  sink now writes `base.db.<random>.tmp`, flushes it to disk and renames it onto `base.db`, a rename written through to
  disk on Windows, as the manifest's now is; a put that fails before the rename tries to remove its temp file and
  leaves the earlier `base.db`, or none. A put that creates the archive root syncs the root's entry into its parent. The restore refuses a 0-byte base with
  `IncompleteRestoreException`, and a base of 1 to 511 bytes, less than SQLite's smallest page, with
  `StoreOpenException` (`NotADatabaseOrWrongKey`). A longer torn base is refused when the staged copy does not open or
  falls short of its manifest; one torn only in its last page can still open, and without a manifest it is restored.
  The restore still passes over a generation only when the sink returns no base for it.
- **A restore refuses a generation that lost or damaged frames holding no event.** The completeness check compared
  only the event head. After a truncation that emptied the log, the head is 0 with and without the truncation's
  frames, so a generation that lost them restored without its stream floors, and the restored store accepted a second
  create of an emptied stream. When the manifest records `CommittedWalBytes`, the restore now throws
  `IncompleteRestoreException` when the frames file is shorter than that, or when SQLite applied fewer bytes than the
  end of the last commit frame the frames file holds. It throws `InvalidDataException` when the figure is one no log
  of the base's page size can hold.
- **`FileSystemReplicationSink.ReadManifestAsync` refuses a damaged two-field manifest.** A manifest with two fields,
  either of which is not plain digits, throws `InvalidDataException`; reading it as absent would drop the check its
  other field still carries. A one-field manifest that is not a number still reads as absent.
- **A restore over an existing target keeps the target's writes until the rename.** It deleted the target's `-wal`
  and `-shm` before anything was checked. When the target's file holds bytes and its `-wal` or `-journal` holds
  writes, the restore now folds those writes into the file at `synchronous=FULL`, whatever the caller set, so the file
  is on disk before the fold truncates the `-wal` and before the restore deletes the sidecars. When it
  cannot, it throws `InvalidOperationException` that names the sidecar, and the target keeps the writes. The target is
  opened with SQLite's checkpoint on close turned off, and a `Password` is keyed through the native call, so a refused
  open of the target leaves its `-wal` in place.
- **Upgrading:** `RestoreFromArchiveAsync` can now throw where it used to return `true`:
  - `IncompleteRestoreException` for an empty base, for frames shorter than `CommittedWalBytes`, and for frames SQLite
    could not apply up to their last commit;
  - `StoreOpenException` (`NotADatabaseOrWrongKey`) for a base of 1 to 511 bytes;
  - `StoreOpenException` or `SqliteException` for a staged base that does not open: a wrong key, or damage. A restore
    opens the staged copy whether or not the generation has a manifest; up to 0.59.2 a restore without a manifest
    opened nothing, so a wrong key surfaced only at the caller's own open;
  - options that `SqliteConnectionFactory`'s constructor refuses (no key without `AllowUnencryptedAtRest`, a journal
    mode other than WAL with a sink) are now refused before anything is written; up to 0.59.2 a restore without a
    manifest wrote the files and returned `true`;
  - `InvalidDataException` for a damaged manifest;
  - `InvalidOperationException` when another connection reads the staged copy (close any connection the
    `OnConnectionOpened` hook keeps open), and when the target's `-wal` or `-journal` holds writes that cannot be
    folded into its file. An existing target whose sidecar holds writes and which does not open was replaced up to
    0.59.2; it is now refused, and the message says to move its files aside or delete them.

  The `OnConnectionOpened` hook now runs on the connection that opens the staged file, `<DataSource>.<random>.tmp`,
  and on the target's connection when the restore folds the target. The hook must not write to
  the database or checkpoint it: a write or a checkpoint there can make the frame check wrong. The
  `IncompleteRestoreException` messages now say "Nothing was written to" the target and "Fetch a newer or complete
  generation"; code that matches the old words must follow.
- **Archive compatibility:** a manifest an earlier version wrote holds one field, so `CommittedWalBytes` reads `null`
  and the restore checks its head only. The pump of this version writes both fields into the generation it ships, at
  its next ship. Versions 0.28.0 to 0.59.2 parse the manifest as one number, so they read a two-field manifest as
  absent and restore that generation with no manifest check. A third-party sink that does not persist
  `CommittedWalBytes` gets the head check only. `base.db`, `frames.wal` and the generation folders keep their names and
  bytes.
- **Versioning:** a new public property and a new stored manifest field, so this is a minor bump on `0.x`, all four
  packages in lockstep. The public API fixture of `Metatron.Sqlite` gains one line.

## [0.59.2]

### Fixed
- **`RekeyAsync` no longer deletes or empties a source that sits at one of its own working names (ADR-0125).** The
  re-key deletes or creates files beside the target: a `.rekey.partial` with its `-wal`, `-shm` and `-journal`, a
  stale `.rekey.bak`, the `.rekey.lock`, and, after the swap, the target's own `-wal`, `-shm` and `-journal`. It
  refused a source only when the source's full path matched the partial's or the lock's name as text. A source at
  `<target>.rekey.bak`, or at the partial's `-wal`, `-shm` or `-journal`, was deleted by the start sweep; the source
  open then made an empty ledger there, and the call returned `Performed = true` with 0 events. A source that was a
  symbolic link to the `.rekey.bak` lost the ledger it leads to. A source whose name was the lock's in another case, on a filesystem that folds case, was truncated by the
  lock's create. A source at the target's `-wal` or `-shm` was deleted after the swap. Before its first write the
  re-key now compares each of its working names with the source's real file and the target's real file by file
  identity. When one is the same file, it throws `InvalidOperationException` that names the source or target and the
  working name, and says nothing was changed. When it cannot tell, because a file identity cannot be read, it throws
  `InvalidOperationException` that says so. A partial or a lock that is a symbolic link is still refused, now in the
  words "it is a symbolic link".
- **An existing distinct target counts as a completed re-key only when it matches the source in six kept facts (ADR-0125).** The
  check compared the replay digest alone, which covers only the events the log still holds. After
  `Maintenance.TruncateBelow` removed every event of the source, an empty store at the target path had the same
  digest, and `RekeyAsync` returned `Performed = false`; an operator who then retired the source lost its snapshots
  and its sequence high-water. A target that lacked the source's stream floors (ADR-0120) passed the same way, and
  after the cut-over it accepted an append that the source refused. The check now compares six facts: the replayed
  events, the stream versions (every stream with an event or a floor, read by the rule the append path uses), the
  schema version, the sequence high-water, the head sequence and the event count. When a target that opens under the
  new keys differs in any of them, `RekeyAsync` throws `InvalidOperationException`: "... is not a completed re-key of
  THIS source under the new keys: it differs from the source in {facts}". The build's own re-verify compares the same
  six facts, and its `LedgerRekeyAbortedException` (`TargetVerificationFailed`) names those that differ. A completed
  re-key run again still returns `Performed = false`, and so does the completed re-key of a source that never held an
  event. `Performed = false` proves that the target holds those six facts, and no more: snapshots, checkpoints, the
  tombstones of shredded streams and idempotency keys are not compared, so it is not by itself a reason to retire the
  source. When the target opens and the source cannot be opened or read under the current keys, the refusal now names
  the source and its keys, where it used to say that the target's contents differ.
- **The check for unread writes refuses a `-wal` or `-journal` whose file entry it cannot read.** `RekeyAsync` and
  `MigrateToRawKeyAsync` refuse a non-empty `-wal` or `-journal` beside the ledger that the source open does not read
  (ADR-0117). They read the sidecar's presence with `FileInfo.Exists`, which returns false when the entry's metadata
  cannot be read, so such a sidecar was taken for an absent one, and the call could finish without the writes it held.
  The check now reads the entry with the store's file identity. An entry that cannot be read, or a present sidecar
  whose length cannot be read, throws `InvalidOperationException`: "{operation} cannot read the file entry of
  '{sidecar}' ... Nothing was changed." Where the database's own entry cannot be read either, the sidecar's presence
  is read by its name, as before.
- **Upgrading:** each new refusal replaces a data loss or a false success, and each is an `InvalidOperationException`.
  The refusals of the working-name and sidecar-entry checks come before the re-key writes anything. The existing-target refusal comes after the
  probes, which open the target and the source writable and can bring their schema up to this release's; a zero-byte
  file at the target path is left an empty store. A caller can now meet:
  - from `RekeyAsync`, "cannot use the source '...': it is the same file as '...'" (or "the target"), where the call
    used to delete or empty the source and return `Performed = true`;
  - from `RekeyAsync`, "cannot tell whether '...' is the same file as the source '...'" (or "the target"), where a
    working file exists beside the target and its file identity cannot be read while the source's can. Where the
    source's own file shows no identity, as on a volume or share that reports no file id, the names are compared by
    full path with case folded instead, and an in-place re-key spelled as the source runs as before. Move that file out of the folder, or let this account read it. When the file is the target's own `-wal`,
    `-shm` or `-journal`, the message says instead to open that ledger once under its current keys and dispose the
    store, then retry: such a file can hold committed writes, so do not move it;
  - from `RekeyAsync`, "already exists and is not a completed re-key of THIS source under the new keys: it differs
    from the source in ...", where the call used to return `Performed = false`. Choose a fresh target path;
  - from `RekeyAsync`, "already exists and opens under the new keys, but the source '...' could not be opened,
    verified or fully read under the supplied current keys", where the call used to say the target's contents differ.
    Check the source's password and key providers;
  - from `RekeyAsync` and `MigrateToRawKeyAsync`, "cannot read the file entry of '...'", where the call used to go on
    without the sidecar's writes.
  Code that matches message words must follow three changes. The symbolic-link refusal no longer says "or a data
  source of this request". The `TargetVerificationFailed` message now reads "The re-keyed
  target differs from the source in {facts}", in place of "does not replay identically" and "diverged from the
  source in schema version, head sequence, or event count". A source spelled as the target's `.rekey.partial` that
  does not exist now gets "does not exist".
- **Versioning:** no public member changes, the public API fixtures are unchanged, and the stored format does not
  change, so this is a patch.

## [0.59.1]

### Fixed
- **`metatron verify` no longer reports duplicate event ids on a healthy log that a writer changes while it runs.**
  It read the event count and the count of distinct ids in two statements, so an append or a truncation that committed
  between them made the two counts differ, and verify exited 3 with "duplicate event ids". A full verify now reads every
  count, row, chain link and anchor it compares in one read snapshot of the log. `verify --head` reads its head check
  and the key evidence that weighs it in one snapshot too. A log that really holds a repeated id still fails with exit
  3. SQLite's page check runs after the snapshot ends.
- **The inspector reads every payload codec marker the store writes.** A row stored by a consumer's own
  `IPayloadCodec` with an id from 6 to 255 failed `verify` with exit 3, and `inspect` and `export` with exit 8. Such a
  row now shows as the placeholder `{"metatron.custom-codec":N}`, where `N` is the codec id, and is not damage. The tool
  and the store read the markers from one list in `Metatron.Sqlite` (`PayloadCodecMarker`). A marker below 0 or above
  257 is still a damaged row, and its message now names the custom range. A consumer compressor that takes marker 1 is
  still decoded as zstd, so its rows still read as damage. When `export --output` writes rows with a placeholder
  payload, encrypted or custom, its summary line ends with how many.
- **`metatron export` refuses an output it cannot tell from the database.** It compares an existing output, and the
  `.partial` file it writes first, with the database and each sidecar by file identity, which catches a hard link.
  When an identity could not be read, as in a 32-bit Linux process or with a glibc before 2.33, it took the output for
  a different file, so an export to a hard link of the database could truncate the database. File identity now
  answers same, different or cannot tell. An output, or its `.partial` file, that the tool cannot tell from the
  database or its sidecar files is refused with exit 1 before anything is written, and the message names the file
  whose identity could not be read. This covers an existing file on a volume or share that reports no file id, and a
  path in a folder this account cannot search.
- **File identity reads each system's full id.** On Windows it is the volume serial number and the 128-bit file id of
  `FILE_ID_INFO`, read through a handle that asks only to read attributes. The 64-bit file index read before is not
  unique on ReFS. A file id of 0 or all ones counts as no identity. On Linux it is the device and inode from
  `statx(2)`, which has one layout on every architecture, so a 32-bit process and a C library with no plain `stat`
  export (glibc before 2.33) get an answer wherever `statx` is exported. Where it is not, 64-bit Linux reads `stat(2)`.
  On macOS it is `stat(2)`. On Linux and macOS the read opens nothing, so it takes no lock.
- **`RekeyAsync` decides whether a re-key is in place by the same identity.** On ReFS two different files could share
  a 64-bit index, so a re-key to an existing distinct target could be taken as in place, skip its existing-target
  guard and replace that file. The decision now uses the 128-bit id. When the identity of the source or the target
  cannot be read, `RekeyAsync` throws `InvalidOperationException` before it changes anything, saying it cannot tell
  the two apart. A target spelled exactly as the source is still in place with no read. The check for writes in a
  sidecar the source does not read, which `RekeyAsync` and `MigrateToRawKeyAsync` both run, still refuses when it
  cannot tell, and its message now says the identity could not be read.
- **Export asks the system the type of every Windows device-namespace output but a named pipe.** It took any `\\.\`
  or `\\?\` path that did not go on with a drive letter, `UNC\` or `Volume{` as a device from its spelling. It now asks
  the system (`GetFileType`). `\\.\NUL` is still written in place, and a `\\?\GLOBALROOT\` path that names an ordinary
  file is staged and compared with the database like any file, so a hard link of the database spelled that way is
  refused. A named pipe (`\\.\pipe\NAME` or `\\?\pipe\NAME`) is still taken as a pipe from its spelling and written in
  place, because opening one to ask its type connects to it. On Linux and macOS the type comes from the same `statx`
  or `stat` read as the identity. An entry whose type cannot be read is refused, where it used to be written in place.
- **Upgrading:** a caller can now see these exit codes where it saw others. `verify` on a log that a writer changes
  while it runs no longer reports false duplicate ids (exit 3). Rows of a custom codec from 6 to 255 no longer read
  as an unknown codec: `verify` no longer exits 3 for them, and `inspect` and `export` no longer exit 8. Every other
  exit, such as 9 for a chained log checked without its key, is unchanged. `export --output` to an output it cannot
  tell from the database exits 1 where it used to write (0) or fail (2). A Windows device path the tool cannot open to
  ask its type exits 1; it used to go straight to the write, whose open decided between 0 and 2. In a process that can read no file identity at all
  (a big-endian process, or 32-bit Linux without `statx`), every `export --output` exits 1, a new file included, and
  `RekeyAsync` throws `InvalidOperationException` for a target spelled other than the source. No exit code changes its
  meaning: exit 1 gains one cause, in `--help`, the README and the adoption spec. Code that matches the export's
  summary line, or the message of the sidecar-writes refusal, must follow their new words.
- **Versioning:** no public member changes, and the public API fixtures are unchanged, so this is a patch.

## [0.59.0]

### Fixed
- **A truncation that empties a stream no longer lowers the stream's version (ADR-0120).** A stream's version was the
  sequence of its last surviving event. After `Maintenance.TruncateBelow` removed every event of a stream, its
  `StreamVersion` read 0, an append expecting 0 passed the version check a second time, and an append expecting the true
  version threw `ConcurrencyException`. `TruncateBelow` now writes, for each stream it empties, the sequence of that stream's last
  event as the stream's floor. It writes the floors in its own transaction, before the delete, and never lowers a
  floor. `StreamVersion` and the expected-version check of `Append` and `AppendAsync` read the same value through one
  member: the larger of the stream's last event and its floor, or 0 when it has neither. On an emptied stream, an append
  expecting 0 now throws `ConcurrencyException` with the floor as `ActualStreamVersion`, and an append expecting the
  floor passes the version check. `TruncateBelow` still returns the number of events it removed. The snapshot-verified overload takes
  the same path.
- **A writable open refuses another program's SQLite database at every nonzero schema version this release knows.**
  The open refused a database with no `events` table only at the current schema version. At an older version it ran
  the later migrations over the file, added their tables and moved its `user_version` on. It now throws
  `StoreOpenException` (`NotADatabaseOrWrongKey`) before any migration, and the file stays as it was. A file at version
  0 is a new store and is still migrated.

### Changed
- **Schema version 14.** Migration #14 adds the `stream_floors` table and writes no row. A writable open of this release
  migrates an older file at open. A read-only open of this release refuses a file at an older schema version with
  `StoreSchemaVersionException`; a writable open of this release migrates it first. 0.57.0 and 0.58.0 refuse a version-14
  file with `StoreSchemaVersionException`, writable and read-only. 0.52.0 to 0.56.x refuse it read-only and open it
  writable. No build before 0.59.0 reads or writes a floor. So every consumer that opens one store moves to 0.59.0
  together.
- Floor rows stay for good, after `Reclaim` too, and each holds an emptied stream's id, as the `events` table does.
  They lie outside the hash chain: `VerifyIntegrity` and `VerifyHead` do not check them.
- **Upgrading:** a consumer that read `StreamVersion` 0 as "this stream has no events" now sees the floor for a stream
  a truncation emptied; read the stream to learn whether it holds events. A stream that an older build emptied has no
  floor: it still reads 0, and an append expecting 0 still passes its version check. A keyed append that expected 0,
  retried after a truncation emptied its stream, now throws `ConcurrencyException`; it used to write the event a second
  time. A retry that expected a nonzero version was refused before too. A table named
  `stream_floors` that a consumer keeps in the store's file stops the migration: every writable open throws SQLite's
  "table stream_floors already exists" and the file stays at its older schema version, so rename that table first.
- **Versioning:** no public member changes. The stored format changes (schema version 14), so this is a minor bump on
  `0.x`, all four packages in lockstep.

## [0.58.2]

### Fixed
- **`ArchiveSegment` never replaces a file at the archive's name.** It published its export with a rename that
  replaced any file there. So the "archive, then drop" recipe (`ArchiveSegment(1, w)`, then `TruncateBelow(w + 1, w)`),
  run a second time for the same range, replaced the only archive of the dropped events with an empty one and returned
  success. The publish now creates the archive's name only if no file is there (`link(2)` on POSIX, a move that does
  not replace on Windows). A file already at the name is never changed. When it holds exactly the events this call
  exported, compared after decompression, the call flushes that file to stable storage and returns it, and `FileBytes`
  is that file's size; a flush that fails throws `IOException` naming the file. Otherwise the call
  throws `IOException` naming the file; a file that cannot be read as an archive, a 0-byte file included, is refused
  the same way. When the log holds none of the range, the message says the file is the only copy of that range the log
  has, and to keep it. When the log holds events of the range, the message says not to truncate on this result, to
  move the file aside and keep it, because it can hold events the log no longer has, and to run `ArchiveSegment`
  again. The call syncs the folder entry also when it returns an existing archive, so a run again after a failed
  folder sync succeeds.
- **`ArchiveSegment` stages its export under a name of its own.** It wrote to `<archive>.partial`, a name every call
  for that range shared, opened in a mode that truncates a file already there. The export now goes to
  `<archive>.<8 characters>.<3 characters>.partial`, whose middle is the random name `Path.GetRandomFileName` makes
  (lowercase letters and digits), created only if no file is at that name, so two calls never share a staging file and
  the export never writes into a file it did not create. A staging file that cannot be created throws `IOException`
  naming it, and nothing is published. The staging file is deleted before the call returns or throws, and before the
  final directory sync when the call returns; a delete the operating system refuses leaves it, a plaintext copy of an
  export. Delete such a leftover with the archive, only while no `ArchiveSegment` of that range runs, and only when its
  name has exactly that form: a file of any other form, such as an archive moved aside after a refusal, is not a
  staging file.
- **`Reclaim` refuses when a truncating checkpoint reports the write-ahead log busy.** It ran
  `VACUUM; PRAGMA wal_checkpoint(TRUNCATE);` as one command and never read the checkpoint's result. While another
  connection read the database, the checkpoint could not truncate the `-wal`, and `Reclaim` still returned normally: the
  erasure step after `ShredStreamKey` was reported done while the `-wal` could still hold the shredded wrapped key and
  its ciphertext. `Reclaim` now runs a TRUNCATE checkpoint, `VACUUM`, then a second TRUNCATE checkpoint, each as its
  own command, and reads each checkpoint's busy column. When either reports busy, because another connection was
  reading the database or running its own checkpoint, it throws `StoreBusyException`, which wraps a `SqliteException`
  with code 5 (`SQLITE_BUSY`). The message says to close the other connections and run `Reclaim` again.
  `SqliteDatabaseOptions.BusyTimeoutMs` sets how long each checkpoint waits. In WAL mode, a normal return means the
  last checkpoint truncated the `-wal`. A store not in WAL mode has no `-wal`, and its checkpoints report busy 0.
- **`Reclaim` checkpoints only the store's own database.** Its checkpoint is `PRAGMA main.wal_checkpoint(TRUNCATE)`.
  Unqualified, the pragma checkpoints every database the connection has attached (for example through
  `SqliteDatabaseOptions.OnConnectionOpened`) and reports busy for any of them, so a reader on an attached database
  would make `Reclaim` refuse although the store's own `-wal` was truncated. The replication pump's rotation uses the
  same checkpoint: it no longer checkpoints attached databases, and a busy attached database no longer keeps the pump
  on its current generation.
- **`ArchiveResult.ToSequence` is the highest event the archive holds, or 0 when it holds none.** It reported the
  requested upper bound. Archiving 1..10 at head 5 returned `ToSequence` 10 for an archive that holds 1..5; after events
  6 to 10 were appended, a truncation by that value dropped events the archive never held. `FromSequence` stays the
  requested lower bound, and the archive's file name still carries the requested range.
- **`ArchiveSegment` with a lower bound at or below 1 starts at the log's first event.** Its paging cursor started
  at `fromSequence - 1`, which wraps to `long.MaxValue` when `fromSequence` is `long.MinValue`, so
  `ArchiveSegment(long.MinValue, head)` published an empty archive for a populated range and returned success. The
  cursor is now `Math.Max(fromSequence, 1) - 1`.
- **`Reclaim`'s busy refusal shows a `file:` URI data source only up to its query**, which it replaces with `?...`,
  because a query can carry a key (`key=`, `hexkey=`). Any other data source is shown whole. Other messages that name
  the data source are not changed by this release.
- **A failed no-clobber publish on POSIX no longer calls the file a key file.** `ArchiveSegment` now publishes through
  the same code, and its message names the file and says it is not published.
- **`SegmentArchive.Read`'s documentation is corrected:** a 0-byte file, or one that holds only zstd skippable frames,
  reads back as no events without `InvalidDataException`.
- **Upgrading:** `Reclaim` can throw `StoreBusyException` where it returned: when a checkpoint reports the write-ahead
  log busy. Close the other connections to the database, a backup reader such as Litestream included, and run it
  again; treat the erasure after a shred as done only when `Reclaim` returns. `ArchiveSegment` throws `IOException`
  when a file at the archive's name does not hold exactly this export, and it never changes that file. To archive a
  range again over a different file, move that file aside first, and keep it while it holds events the log does not.
  `ArchiveResult.ToSequence` can be lower than the requested `toSequence`, and is 0 for an archive that holds no
  events. Truncate by it: `var archive = ArchiveSegment(1, w)`, then `TruncateBelow(archive.ToSequence + 1, w)`, where
  every projection is snapshot-covered through `w`. When `ArchiveSegment` throws, do not truncate the range.
- **Versioning:** no public member is added, changed or removed, and the public API fixture is unchanged. `Reclaim`
  and `ArchiveSegment` now refuse where they reported a success that was not true, so this is a patch.

## [0.58.1]

### Fixed
- **A rebuild refuses events that a truncation removed while it read (ADR-0122).** `Rebuild`, `RebuildAll`,
  `RebuildTo`, `RebuildFromSnapshot` and `RebuildEphemeral` read the log in pages, each its own read, and checked
  retention only before the first page. A `TruncateBelow` that committed between two pages removed events the fold had
  not read, and the rebuild returned a state without them and no error. A rebuild to a target of 1 or more now reads
  the log's last sequence (`IEventLog.LastSequence`) before its guards; `RebuildAll` reads it once for every
  projection it folds. The fold applies events up to the target or that head, whichever is lower, and checks each page
  before it applies the page's events. A page that starts above the next owed sequence, or an empty page while owed
  events remain, gets one single-row read of the lowest retained sequence. If that sequence is above the
  fold's position, or the log holds no event, the rebuild throws `TruncatedHistoryException`; `FirstRetainedSequence`
  holds that sequence, 0 for a log with no event. The message names the owed range it did not receive, and a snapshot
  or a backup that can serve it. If the lowest retained sequence is at or below the fold's position, the missing
  sequences are a gap the log itself holds, and the fold goes on. A page that returns every owed sequence costs no
  extra read.
- **`RebuildTo` no longer returns an earlier snapshot's state as the state it was asked for.** After `TruncateBelow`
  removed every event, a rebuild with the snapshot store to a target between two snapshots restored the older one,
  read an empty log, and returned the older state. When the log's last sequence is 0 and a snapshot store is passed, a
  rebuild now also reads the watermark of the projection's newest snapshot. A rebuild to a target of 1 or more below
  that watermark throws `TruncatedHistoryException`, unless a snapshot sits at the target; the message names the
  watermark and says to rebuild to it or later, or to restore a backup. `RebuildFromSnapshot` and `RebuildEphemeral`
  refuse the same way. A target at or above the newest watermark restores the newest snapshot, as before. A plain
  `Rebuild` takes no snapshot store and still returns the empty state over such a log.
- **A rebuild reads past a short page.** `IEventLog.ReadFrom(afterSequence, limit)` promises at most `limit` events,
  but the fold ended at the first page shorter than it asked for. Over a log that caps its pages, `Rebuild` returned
  the state at the end of the first page as the requested state. A short page now ends the fold only when its last
  sequence reaches the target or the head the rebuild read first, whichever is lower; any other page is followed by
  the next read, and an empty page ends the fold.
- **A snapshot rebuild still loads one snapshot blob.** The watermark read above goes through
  `ISnapshotStore.ListInfo`, so it loads no blob, and the restore loads the one blob it resumes from (ADR-0047). An
  unreadable newer blob does not block the restore of an older snapshot. `SqliteSnapshotStore` and
  `InMemorySnapshotStore` read no blob in `ListInfo`.
- **A rebuild returns at a head the log had.** A rebuild that an append overtook folded the appended events past the
  head it read first, and could then end inside the appended batch, at a sequence that was never the log's head. A
  rebuild now stops at the target or at the head it read first; an event appended while it reads is left for the next
  rebuild or catch-up. `RebuildAll` folds every projection against the one head it read, so a truncation between two
  projections makes the later one refuse instead of returning at another position.
- **Upgrading:** a rebuild that returned a state missing events, or an earlier snapshot's state, now throws
  `TruncatedHistoryException`, which derives from `InvalidOperationException`, so an existing `catch` of either type
  catches it. A rebuild no longer folds events appended while it reads. A rebuild that throws after its fold began
  leaves the projection holding the restored snapshot's state, if any, and the events it applied before the refusal. A
  third-party `ISnapshotStore` that keeps the port's default `ListInfo` loads every blob through `List` on a rebuild
  with the store over a log that holds no event; override `ListInfo` to read metadata alone. The log, the snapshot table
  and their stored bytes do not change.
- **Versioning:** no public member changes; existing rebuilds gain refusals where they returned a wrong state, so this
  is a patch.

## [0.58.0]

### Fixed
- **`EventKindRegistry.Freeze(JsonSerializerContext)` accepts only a context with default options (ADR-0124).**
  Freezing from a source-generated context promised the bytes of `Freeze()`, but that held only for the root type:
  a nested type generated in metadata mode took the context's naming policy, key policy, number handling or reference
  handling, so a context built with Web defaults wrote other names, and on replay those members read back as their
  default values with no error. `Freeze` now compares every byte-relevant setting of the context's options with
  `Freeze()`'s, the naming policy included, and throws `ArgumentException` (`ParamName` `context`) naming the setting
  and the context. It still refuses `UseStringEnumConverter`, converters, and a type generated in
  `JsonSourceGenerationMode.Serialization`, which the context cannot read back. A test fails the build when a new
  `JsonSerializerOptions` property is neither compared nor exempt.
- **`Freeze(JsonSerializerOptions)` and `new EventSerializer(registry, options)` refuse options whose resolver chain
  holds a serialization-only context** at any depth, including inside a resolver that
  `JsonTypeInfoResolver.Combine` built (`ArgumentException`, `ParamName` `options`), because the serializer could
  write events through them and never read them back. Both keep a copy of the options they checked, so a later change
  to the caller's object cannot reach the serializer. Converters on this road are the consumer's choice and are not
  refused: this road never promised the bytes of `Freeze()`.
- **`RegisterUpcaster` refuses a second upcaster from the same source type** (`ArgumentException`), whatever its target.
  It used to replace the first one silently, although the upcasting spec said it was refused. A refused call leaves the
  registry unchanged. A null upcaster throws `ArgumentNullException`.
- **Upgrading:** to keep camelCase bytes, drop the naming policy and put `[property: JsonPropertyName("...")]` on every
  payload property, nested types included, with the name the policy wrote; the README shows it. A consumer whose context is now refused fails when it calls `Freeze`, with the change it needs in the
  message. Events it appended before that call, for example raw `EventData`, stay written. A log written through such a context keeps its stored bytes; to keep reading
  string-valued enums, put a `JsonStringEnumConverter<T>` on the enum type, or a converter for the whole collection
  type on a property whose element enum you cannot annotate.
- **Versioning:** no public member changes; existing calls gain refusals, a context with a naming policy among them,
  so this is a breaking change and a minor bump on `0.x`.

## [0.57.0]

### Fixed
- **A store with a chain key no longer anchors a log it never checked.** At open, migration #8's hook and the
  constructor's fallback seeded a head anchor over whatever head the log had. Someone without the key could delete the
  newest rows, undo migrations #8 to #13 and set `user_version` below 8, and the next keyed open anchored the shorter
  head, so `VerifyHead`, `VerifyIntegrity` and every append passed. A store with a chain key now writes no anchor at
  open. A keyed log with events and no anchor reports `NoAnchor` from `VerifyHead`, fails a whole-log
  `VerifyIntegrity`, and refuses an append, a payload rewrite or a truncation that removes events with
  `StoreChainMismatchException`, until `Maintenance.RechainLog` anchors it as it stands. A re-key refuses such a source
  with `SourceIntegrityFailed` and leaves it at this release's schema version. A keyed log written by 0.14 to 0.21 and
  not opened by 0.22 or later since needs that one `RechainLog` after the upgrade. A store opened without a chain key
  still anchors such a log at open, and now reads the head and writes the anchor in one transaction. The
  missing-anchor sentence names both causes, a log older than the anchor or an anchor deleted outside the store, and
  names `RechainLog`.
- **`metatron verify` fails a chained log with no anchor table.** A log whose newest row carries a chain hash and that
  has no `chain_head` table, written by 0.14 to 0.21 or rewound, exited 0, or 9 for a keyed chain checked without its
  key. It now fails with the missing-anchor sentence and exit 3, with or without a key.
- **A payload rewrite or a truncation no longer signs rows changed outside the store.** `RewritePayload`,
  `TruncateBelow` and each `RewritePayloads` window recomputed stored chain hashes without checking the ones they
  replaced, so a row edited outside the store was signed under the store's key and verified from then on. Before its
  first write, `RewritePayload(n)` now checks every stored link from row n, or from a pending re-chain break below it,
  to the head; `TruncateBelow` checks the rows it keeps; and a window checks each row before it signs it. A link that
  does not verify throws `StoreChainMismatchException`, a subclass of `InvalidOperationException`, whose message names
  the row and `RechainLog`. The window that finds it writes nothing, so `VerifyIntegrity` and `metatron verify` still
  report the change; in a bounded rewrite, earlier windows have already committed, as the exception's progress says. A
  window's re-chain marker refusals now throw the same type. `TruncateBelow` never checks the rows it erases, and with
  no event below the first kept sequence it still removes nothing and returns 0. `RechainLog` checks no link: it is
  the way to accept a log as it stands. Each row signed again costs one more chain hash.
- **On a keyed log, a row with no chain hash fails verification.** After `TruncateBelow` freed the lowest sequences, a
  row inserted below the chained rows with no chain hash counted as a pre-chain row, and `VerifyIntegrity` and
  `metatron verify` with the key reported the log valid. On a keyed log such a row is now a divergence at that row,
  wherever it sits, and its sentence names `RechainLog`, which signs every row. `metatron verify` with the key exits 3
  for it, with or without `--allow-legacy`; a schema with no chain column still exits 7. A keyed log that holds rows
  written before Metatron 0.14 now fails `VerifyIntegrity` at the first of them, and a re-key refuses it, until one
  `RechainLog`. An unkeyed log keeps its rule: rows with no chain hash are legal only as a prefix before the first
  chained row.
- **A writable open refuses a schema newer than this release's.** A read-only open already refused one, but a
  writable open switched the file to its own journal mode, fetched its keys and accepted writes under a schema it did
  not know. The event store now reads `PRAGMA user_version` before it sets the journal mode and checks it before it
  fetches a key, and the migrator checks every version it reads again under its write lock. A newer version throws
  `StoreSchemaVersionException` (`StorePath`, `FoundVersion`, `SupportedVersion`); the opener stops when it finds that
  version and writes no event, and a newer version seen at open is refused before any migration. A refusal during the connection factory's open closes the connection rather than pooling it, so the file
  is released, also in `Exclusive` locking mode. A re-key of a newer source aborts with
  `RekeyAbortReason.SourceUnopenable` and the refusal as its inner exception. The public
  `SqliteConnectionFactory.Open()` and `SqliteMigrator.Migrate` still refuse no version.

## [0.56.0]
### Added
- **`EventData.ValidateStreamId(streamId, paramName)`**: the rule for what can name a stream. It throws
  `ArgumentNullException` for null, and `ArgumentException` for an empty id, an id that holds U+0000, or an id that
  holds a UTF-16 surrogate that is not half of a well-formed pair. Every other string passes, whitespace-only, U+FFFD,
  U+FFFF and well-formed pairs included. The compiler fills `paramName` with the caller's argument expression. The
  message names the offending code unit and its index in UTF-16 code units. `ArgumentException.Message` also ends
  with `ParamName`, so a literal id passed directly appears in the message as its source spelling.

### Fixed
- **An append refuses a stream id that holds U+0000 or an unpaired surrogate.** `Encoding.UTF8` writes the bytes of
  U+FFFD for an unpaired surrogate, so `"s-" + U+D83D` and `"s-" + U+D83E` shared one data key, and a shred of one
  destroyed the other's. The Linux and macOS key stores read a key name only up to its first U+0000. An append that
  reaches validation, through any overload of `SqliteEventStore` and `InMemoryEventLog`, sync and async, single and
  batch, now throws `ArgumentException` (`ParamName` `data`) through `EventData.ValidateForAppend`, before any key is minted or any row
  is written. The message reads "EventData.StreamId must not hold U+0000 or an unpaired UTF-16 surrogate; it holds
  U+XXXX at index N." A batch with one such id is refused whole. A blank or whitespace-only id keeps its old message. A read-only store's `StoreReadOnlyException` and an
  already-cancelled token still come first.
- **`ShredStreamKey`, `RevokeScopeKey`, `ShredKeyScope` and `RevokeKeyScope` refuse the same ids.** Each calls
  `EventData.ValidateStreamId` after the read-only check and before it writes a tombstone or revokes a key, so a refused
  id changes nothing. On Linux and macOS, `RevokeScopeKey("tenantA" + U+0000 + "x")` named the external key of stream
  `"tenantA"`. Each call keeps its old rule for a whitespace-only id: `ShredStreamKey` and `RevokeScopeKey` accept it,
  the two pair calls refuse it.
- **Upgrading:** a log an older build wrote under such ids still reads and takes `RewritePayload`, and one whose NUL
  ids are short, as in the test fixture, still verifies. SQLite may have stored a NUL id followed by a long tail cut
  at the NUL, and `VerifyIntegrity` then reports a chain mismatch for that row. and a
  stream written under a lone surrogate reads back, and takes appends, under the U+FFFD spelling. No erasure call can
  name a stream stored under a NUL id. A retry, after the upgrade, of a keyed append that an older build committed under
  such an id is refused with `ArgumentException`; the event stays stored, and the caller reads the stream to see it.

## [0.55.10]
### Fixed
- **An append on another store no longer succeeds on a stream that was shredded.** With two `SqliteEventStore`
  objects open on one file, store B kept a stream's data key in its cache after store A's `ShredStreamKey` or
  `ShredKeyScope`. B's `Append` and `AppendAsync`, for one event or a list, to that stream or label then committed
  events encrypted under the destroyed key: each append was acknowledged, yet every store opened later read those
  events as `{"metatron.shredded":true}`. A new label on the shredded stream minted its key under B's cached stream
  key, and a `RewritePayload` on B re-encrypted under the destroyed key. An append, `RewritePayload` and
  `RewritePayloads` now read the scope's key row inside their write transaction before they use a cached key. An
  append to a shredded stream or label throws `InvalidOperationException` ("was crypto-shredded") and writes nothing,
  and a list of events that holds one is refused whole. A rewrite of an event under a shredded key stores the new
  payload unencrypted, as on the store that shredded. An append that repeats a committed event's idempotency key
  still returns that event. Each write transaction reads the key row of each scope it writes under once (a labelled
  event also reads its stream's row), and again after the cache evicts that key. Reads through another store's cached
  key are unchanged (ADR-0044).
- **A shred that races another store's first key mint no longer leaves the key-encryption key unrevoked.**
  `ShredStreamKey` and `ShredKeyScope` read the scope's key row and wrote its tombstone as two separate statements.
  Under a revocable provider, another store on the same file could commit the scope's first key between them; the
  shred read no row, tombstoned the new row and revoked nothing, so the row's key-encryption key stayed at the
  provider and a copy of the file made in between stayed readable. The read, the tombstone and the commit now run in
  one `BEGIN IMMEDIATE` transaction, and the revoke follows the commit, decided by the `wrap_codec` that transaction
  read. The other store's mint either commits first, and the shred revokes its key-encryption key, or waits for the
  shred and is refused. A revoke that fails still throws after the tombstone is durable, and repeating the call
  finishes it.

## [0.55.9]
### Fixed
- **Replication through a symbolic link ships the write-ahead log.** On Linux and macOS, a store whose `DataSource` is
  a link to the database file wrote its `-wal` beside the real file, while the pump read the `-wal` beside the link. It
  found no tail, wrote no manifest, and still reported every event durable, so a copy of the sink restored to the base
  alone. The store now takes the file name from SQLite's open writer connection (`sqlite3_db_filename`), and the base
  snapshot, both `-wal` reads and `StorageStats.WalFileBytes` use it. `WalFileBytes` through such a link was 0.
- **An in-place `RekeyAsync` through a symbolic link re-keys the file the link leads to.** On Linux and macOS the
  rename replaced the link with the re-keyed file and left the real file under the old password. On Windows
  `File.Replace` onto a file link threw and the re-key aborted. The re-key now builds its partial and lock beside the
  real file, renames onto it, and keeps the link a link. Leftovers are swept beside the real file and beside the link.
  A link to no file, a loop of links, a folder this account may not search, a working-file name that is a link, or a
  link that leads elsewhere just before the swap is refused with `InvalidOperationException`, and nothing is changed.
  On Linux and macOS a source that was a link to a missing file used to make an empty ledger and report success. A
  real folder on a network filesystem is refused with `StoreOpenException` before any working file is made.
- **A re-key reports success only after the swap is synced.** After the rename, the re-key syncs the real file's
  folder (a no-op on Windows). When that sync fails, it throws `IOException`: the ledger is in place, but the swap is
  not proven to survive a power loss. It never reports this as `LedgerRekeyAbortedException`. A run that finds the
  ledger already re-keyed syncs the folder before it returns `Performed = false`.
- **On Windows, a re-key or raw-key migration refuses writes its source open would miss.** A store that did not close
  cleanly leaves its writes in a `-wal` or rollback `-journal` named after the spelling it opened, a link or the real
  path. A re-key or `MigrateToRawKeyAsync` through the other spelling did not read them: the re-key could report
  success with fewer events and delete that `-wal`. Both now refuse a non-empty `-wal` or `-journal` named after the
  real file (and, for an in-place re-key, after the target's spelling) that their source open does not read. The
  refusal names it and says to open the ledger once through that spelling and dispose the store first.
- **The `file:` URI refusal no longer shows the URI's query.** The `ArgumentException` echoed the whole URI, so a
  `key=` or `hexkey=` value reached the exception text. It now shows the URI up to `?` or `#`, followed by `?...`.

## [0.55.8]
### Fixed
- **On Linux and macOS, a file key is handed back only after its folder entry is durable.**
  `UnprotectedFileKeyProvider` opens the key folder before writing, syncs it after the publish on both outcomes, and
  removes the new file again when the sync fails, so the error says no key was handed back. A key folder it creates is
  synced into its parent, and removed again when that sync fails. On Windows the folder sync is a no-op for both file
  providers, as everywhere in the library. A key file that already exists is still read without a sync.
- **The libsecret first-mint lock no longer depends on the environment.** It lives in one of 256 striped lock files
  under `<home>/.cache/metatron`, where `<home>` comes from the user database for the process's user id, and the mint
  also takes the old lock best-effort while older builds may run. A lock folder or file that cannot be made refuses
  the mint with a `CryptographicException` naming the path.
- **A revoke returns only after the delete, or after proof that the key was never stored.** The DPAPI revoke no longer
  trusts `File.Exists`, and a key folder it finds present after a not-found delete makes it throw and ask for a retry.
  The libsecret revoke searches again after the clear and throws while an item it can see still holds the key.

## [0.55.7]
### Fixed
- **A write no longer re-anchors a log whose newest events were deleted.** An append wrote the head anchor for the
  shorter head without comparing it with the anchor it replaced, so after the newest rows were deleted outside the
  store, the next append erased the evidence and `VerifyIntegrity`, `VerifyHead` and `metatron verify` passed from then
  on. An append, a payload rewrite or a truncation that removes events now compares the anchor with the committed head
  first, as `VerifyHead` does, and when they differ throws `StoreChainMismatchException` with `VerifyHead`'s sentence
  ("recorded head sequence N, found M"). Its transaction rolls back, so no event is written and the anchor is
  unchanged. A rolled-back, overwritten or damaged anchor is refused the same way, and so is a non-empty log whose
  anchor row was deleted, with or without its newest events. Keyed and unkeyed stores are covered, and a store's memory
  of the last head it verified does not skip the comparison. Another writer's append moves the head and the anchor
  together, so it is never refused. An empty log is still anchored by its first write, a log older than the head
  anchor is still anchored when a store opens it, and `Maintenance.RechainLog` is not refused: it is the deliberate way
  to accept the log as it stands. The refusal says to copy the file aside and to compare it with a backup restored to
  a new path, never over the file. Each write also reads the anchor row.
- **The documents no longer say the head anchor catches a commit lost to power loss.** A commit stores its events
  and its anchor in one transaction, so a commit that a power loss or a torn WAL write takes away takes its anchor
  with it, and verification passes. The `ChainHash.ComputeHeadAnchor` documentation and the README now say what the
  anchor catches: a tail deleted without a new anchor. The default `synchronous=FULL` keeps every acknowledged append
  through a power loss.

## [0.55.6]
### Fixed
- **On Linux arm64, arm and ppc64le, the directory sync after a file create or rename works.** `Metatron.Sqlite` opened
  the directory with `O_DIRECTORY`'s generic Linux value, `0x10000`. These architectures define `O_DIRECTORY` as
  `0x4000`, and there `0x10000` is `O_DIRECT` (arm64, arm) or `O_LARGEFILE` (ppc64le). On Linux arm64 the kernel refused
  the open with `EINVAL` (errno 22), so a replication snapshot, a replica restore and a segment archive threw
  `IOException` at the directory sync. The flag values now follow the process's OS and architecture, and an OS with no
  values here (such as FreeBSD or the browser) gets `PlatformNotSupportedException` naming it.

## [0.55.5]
### Fixed
- **An idempotent retry on a payload-encrypted store returns the stored event when its data key is not cached.** A
  single-event `Append` that repeats an idempotency key decodes the stored duplicate inside its write transaction. When
  the duplicate's data key was not cached, as in a freshly opened store or after the key cache evicted it, `Append`
  threw "Execute requires the command to have a transaction object". The retry now returns the stored event, as it
  does on an unencrypted store. This covers keys of a whole stream and of a labelled key scope.

## [0.55.4]
### Changed
- **The assemblies no longer carry a repository address.** The packages turn off the SDK's `RepositoryUrl` assembly
  attribute, so the repository address appears only in each package's nuspec and readme. No code changes.

## [0.55.3]
### Changed
- **The package readmes carry no em dash.** The readmes of `Metatron`, `Metatron.Testing` and `Metatron.Tool` use a
  colon or comma where they had one. No code changes.

## [0.55.2]
### Changed
- **Messages carry no em dash.** Every exception, warning and diagnostic message in the four packages, and the
  `metatron` inspector's output and help, uses a colon, comma or full stop where it had an em dash, so a consumer that
  prints one shows it as plain punctuation. Some asides now read as their own sentences or use other words ("e.g."
  became "such as"), and a few messages were corrected (below). Code that matches a message's exact text must follow.

### Fixed
- **Per-stream payload sizes count UTF-8 bytes.** `Maintenance.GetStreamSizes()` and `metatron stats` counted a verbatim
  payload's characters, so a non-ASCII payload was under-counted (12 for the 13 bytes of `{"text":"é"}`). They now
  count stored bytes.
- **A re-key that refuses an existing target no longer advises removing it.** The target may hold events the source
  lacks; the message now says so and points to a fresh target path.
- **`verify --head` no longer implies it checks event contents.** Its unkeyed-pass note says a chain key detects a
  rewritten head, and that a full `verify` checks the events.

## [0.55.1]
### Fixed
- **On Windows, concurrent first `GetOrCreateKey` calls of one name return the key on disk.** `UnprotectedFileKeyProvider`
  and `DpapiKeyProvider` read a key file sharing read and delete, never write, in `GetOrCreateKey` and `TryGetKey`.
  Such a read opens a key file that another handle holds with delete access (not write access) while sharing read, where one of the racing calls threw
  "The process cannot access the file" before. A `DpapiKeyProvider.RevokeKey` that runs while one of these providers'
  own reads holds the key file deletes it, and that read returns the bytes it opened.

## [0.55.0]
### Changed
- **A store refuses to write over a log whose newest links do not verify under its chain configuration.** When the
  newest links of the committed log do not recompute under the store's chain key or mode, a write that changes the
  chain, such as an append, throws the new `StoreChainMismatchException` (an `InvalidOperationException`), and its
  transaction rolls back. The message names the store, the newest sequence and `VerifyIntegrity`, and names
  `Maintenance.RechainLog` only for a deliberate change of key or mode; `RechainLog` is not refused. A store
  remembers the last head it verified or wrote, so its next append recomputes no link while no other writer moves the
  head.
- **The first append to a new encrypted stream mints the stream's data key inside the append transaction.** A refused
  or rolled-back append stores no `stream_keys` row, so a store opened with the wrong keys cannot leave a key that the
  stream's own writers fail to unwrap.
- **`VerifyHead` and a whole-log `VerifyIntegrity` give each head-anchor fault its own sentence.** A head above the
  recorded sequence reads as a rolled-back anchor; equal sequences with an anchor that does not match read as a
  rewritten head row or anchor, or a log anchored under a different chain key or mode. A head below the recorded
  sequence keeps its sentence.

## [0.54.5]
### Fixed
- **`metatron` says how to open a database keyed with `RawKey`.** Such a database cannot be told apart from a wrong
  or missing password, and the message for exit 5 said only that the password was wrong or missing. It now also says
  that a database keyed with `RawKey` or migrated with `MigrateToRawKeyAsync` opens with `--password-env VAR` holding
  `raw:` followed by the key's 64 hex digits, in upper or lower case.
- **`metatron verify` checks the pages of every table and index.** It read only the pages its queries reached, so a
  damaged index page passed with "verify: OK." while `stats` on the same file exited 8. A full verify now also runs
  SQLite's `PRAGMA quick_check(1)` and exits 3 with SQLite's first finding when it is not "ok". `verify --head` is
  unchanged.

## [0.54.4]
### Changed
- **The packages no longer carry the commit or a Source Link map.** Each PDB in the `.snupkg` embeds every source file it
  was compiled from, so a debugger steps into Metatron without fetching source from a repository. The assemblies'
  informational version is the bare package version (`0.54.4`, no `+<commit>`), and the nuspec's `<repository>` element
  holds the type and URL only. Two packs of one source tree, from different clones or commits, hold the same entries byte
  for byte; the `.nupkg` files themselves differ, because the zip records each entry's time.

## [0.54.3]
### Fixed
- **`metatron --help` names the right exit code for a binary file that is not SQLite.** It said such a file exits 6
  ("not a Metatron database"). The inspector cannot tell it from an encrypted database, so it exits 5. The help now says
  that exit 6 covers a folder, an empty file, a file under 100 bytes, an unencrypted SQLite file that will not open, a
  UTF-8 text file, and a SQLite database without a Metatron events table, and that 5 is the fallback for any other
  file SQLite cannot read.
- The `Metatron.Testing` package description no longer says it has a double for every port. It names the eight it has.

## [0.54.2]
### Fixed
- **`MigrateToRawKeyAsync` keeps its crash promise at the end of the re-key (ADR-0104).** A process killed after the new page 1
  reached the file and before the journal was deleted left a store neither key opened, because the re-key replaced the file's
  key-derivation salt. The re-key now keeps the salt, so a crash rolls back under the old key.
- **Re-running the migration repairs a store an interrupted migration under 0.53.0 to 0.54.1 left under neither key.** With the
  same arguments, it proves a copy without the journal under the new key, then deletes the journal, and reports
  `Performed = false`. A failed proof changes nothing and says not to delete the journal.
- A busy file during the migration's new-key check now throws `StoreBusyException` instead of being reported as a wrong key.

## [0.54.1]
### Fixed
- **A payload rewrite over an encrypted event is refused on a store with no `payloadKeyProvider`.** `RewritePayload` and
  `RewritePayloads` stored the new content unencrypted, so a later shred reported success while that content stayed readable.
  Both now throw an `InvalidOperationException` that says to reopen the store with its provider. The refused transaction rolls back; a bounded rewrite keeps the
  transactions it already committed. Plaintext
  rows still rewrite as before. 0.54.0 already refused this for events with a key scope.

## [0.54.0]
One class of records can be erased from a stream without forgetting the rest of it (ADR-0103).
### Added
- **`EventData.KeyScope`**: an optional key-scope label. Events under a label are encrypted under a data key for the pair
  (stream, label). A label is 1 to 128 visible ASCII characters (`EventData.ValidateKeyScope`, `EventData.MaxKeyScopeLength`).
  An event without a label behaves exactly as before.
- **`ICompactionMaintenance.ShredKeyScope(streamId, keyScope)`**: destroys one pair's key. Those events read as the shredded
  marker; the rest of the stream, every other label, the chain and replay-to-sequence are unchanged. A pair that holds no events
  is sealed, confined to that pair, and a repeated shred is safe.
- **`ICompactionMaintenance.RevokeKeyScope(streamId, keyScope)`**: the fail-loud, propagating form for a revocable provider. It makes
  the pair unrecoverable in every copy of the data, or refuses and shreds nothing.

### Changed
- `ShredStreamKey` also forgets every label of the stream: a label's key is wrapped under the stream's key. A new label on a
  shredded stream is refused.
- A store with no `payloadKeyProvider` refuses a labelled append before anything is written. A file key (`Password` or `RawKey`)
  is not a data key that could be destroyed.
- `RewritePayload`, `RewritePayloads` and `RekeyAsync` keep a labelled event under its own pair. The `metatron` inspector shows the
  new payload codecs `256` and `257` as the encrypted placeholder.
- `ICompactionMaintenance` gains two members; the library is its only implementer. Any other implementer must add them
  (a minor bump, on the `0.x` line).

### Notes
- No schema migration. A log written by an earlier release reads, verifies and opens read-only unchanged; only labelled rows are
  new, and a release that predates them fails loud on one (unknown codec).
- The label is plaintext in the stored value, as `stream_id` is plaintext in its column. Keep secrets out of it.

## [0.53.0]
A store can take its file key as raw bytes, and an existing log can move to one without losing anything (ADR-0102).
### Added
- **`SqliteDatabaseOptions.RawKey`**: a 32-byte key used directly as the file key, with no PBKDF2 on each open. It goes to SQLite
  only through the native keying call. Any other length, or a raw key with a `Password`, throws `ArgumentException` before any
  file is touched. A raw-key store never pools connections, whatever `Pooling` says.
- **`SqliteEventStore.MigrateToRawKeyAsync(source, rawKey, cancellationToken)`**: re-encrypts a log in place under SQLite's
  exclusive lock and verifies it under the new key. Events, chain and replay stay byte-identical. A killed process leaves a
  complete log under one of the two keys. A log that is still open elsewhere throws `StoreBusyException` and changes nothing;
  a second run reports `Performed = false`.
- **`SqliteConnectionFactory.ZeroRawKey()`**: zeroes the key of a factory used without a store. A store zeroes it itself.

### Changed
- A store creating a brand-new log applies every schema migration in one transaction: about 11 ms less on this PC, with the same
  durability. An existing log and the public `SqliteMigrator` behave as before.
- `SqliteEventStore.RekeyAsync` refuses a `RawKey` on either side, with an `ArgumentException` naming `MigrateToRawKeyAsync`.

### Notes
- On one Windows PC, an open, one append and a close of an existing log went from 23 ms (password) to 5.5 ms (raw key), and a new
  log from 40.5 ms to 12 ms. The numbers, the levers rejected and why are in ADR-0102.
- The `metatron` inspector has no raw-key flag yet.

## [0.52.0]
A store can be opened to read a log and change nothing (ADR-0101).
### Added
- **`SqliteDatabaseOptions.ReadOnly`**: opens every connection read-only (`SQLITE_OPEN_READONLY`), skips the schema
  migrations and head-anchor adoption, never checkpoints, and implies `NeverMintKeys`. A path that does not exist fails
  instead of being created. It cannot be combined with an in-memory database, `LockingMode.Exclusive` or a `ReplicationSink`.
- **`StoreReadOnlyException`** (an `InvalidOperationException`): thrown first by every write path of a read-only store:
  `Append`, `AppendAsync`, the `Maintenance` door (with `ArchiveSegment`, because it writes a file), snapshot and checkpoint
  writes, and `SqliteTransactionalProjectionPump.RunToHead`. `RekeyAsync` and `RestoreFromArchiveAsync` refuse read-only options
  before anything is read or written. Carries `StorePath`.
- **`StoreSchemaVersionException`** (an `InvalidOperationException`): a read-only open found a schema older or newer than the
  one this release reads. It names the store path and the found and supported versions, and leaves the files byte-identical.
  Carries `StorePath`, `FoundVersion`, `SupportedVersion`.
- **`StoreOpenFailure.RecoveryRequired`**: a read-only open found a log that needs crash recovery, which only a writable open
  can perform.

### Changed
- The writable connection setup (`SqliteConnectionFactory.Open`) sets `fullfsync` before `memory_security` rather than after.
  Neither depends on the other.

### Notes
- On a write-ahead-log store SQLite updates the `-shm` for any reader, and when no `-wal` exists it also creates an empty
  `-wal` and a `-shm` and leaves them. The database file and any `-wal` with content stay byte-identical.

## [0.51.0]
A key can be read without creating it, and a store can be opened so that it never creates one (ADR-0100).
### Added
- **`IKeyLookup`** (`Metatron`): an `IKeyProvider` that can also report whether a key exists, with `CanLookUp` and
  `TryGetKey(name, sizeInBytes, out key)`. `TryGetKey` returns false only when the keystore reports the key is absent, and
  creates nothing. A locked or unreachable keystore, denied access and a damaged key throw, so "absent" is never confused
  with "could not ask". `DpapiKeyProvider`, `UnprotectedFileKeyProvider`, `MacKeychainKeyProvider`, `LibsecretKeyProvider`,
  `CachingKeyProvider`, `ScopedKeyProvider` and `InMemoryKeyProvider` implement it. The two decorators report what they
  wrap, and the cache caches only validated hits.
- **`DelegateKeyProvider(resolve, destroy, lookup)`**: an optional lookup delegate that returns the stored bytes, or null
  when the key is absent. Without it the provider does not offer lookup.
- **`SqliteDatabaseOptions.NeverMintKeys`**: a store opened with it reads every key it needs (the chain key, the payload
  master key, each per-scope key-encryption key, at the open and at every later read or write) and never creates one. A
  missing key throws **`StoreKeyMissingException`** (a `CryptographicException`), naming the key and the store. A provider
  that cannot look up a key is refused at the open.
- **`SqliteDatabaseKey.GetExistingPassword`**: derives a database password from an existing key with the established
  `Convert.ToHexString` encoding, for a reader that must not mint it; an absent key is `StoreKeyMissingException`.

### Fixed
- **`LibsecretKeyProvider` on a machine without the native libraries** threw a raw `DllNotFoundException`. Creating, looking
  up and revoking a key now throw `CryptographicException`, naming the library to install.
- **`LibsecretKeyProvider.GetOrCreateKey` on a locked keyring** treated a dismissed unlock prompt as a missing key and could
  store a new key over the existing one. It now throws `CryptographicException` when an item with that name exists.

## [0.50.1]
### Fixed
- **`metatron export` refuses a sidecar named through a link on Linux and macOS too.** The check that stops an
  `--output` from landing on the database or one of its sidecars (`-wal`, `-shm`, `-journal`) followed each link on
  the path but took the link's target as final, so a target that itself ran through a link kept a spelling the
  database's path did not share. On macOS every temporary path is such a spelling (`/var` is a link to
  `/private/var`), so `export events.db --output <linked folder>/events.db-journal` wrote NDJSON where SQLite
  expects a rollback journal, which it would try to roll back into the database. The check no longer follows links
  itself: it asks the operating system where a path leads (`realpath(3)` on Linux and macOS; on Windows the final path
  of an open handle, `GetFinalPathNameByHandleW`), for the deepest folder that exists, and appends the rest. Only a
  link whose target does not exist yet is followed by hand, because a write through it creates that target.
- **`metatron export` refuses a sidecar named through a folder where a volume is mounted (Windows).** A junction to a
  volume GUID path (`\\?\Volume{...}\`, which is how Windows mounts a disk in a folder) was read as a relative path,
  so `--output <mounted folder>\...\events.db-journal` was not refused. 0.50.0 refused it; the first 0.50.1 build did
  not. Asking Windows for the final path resolves junctions, mounted folders, subst drives and 8.3 short names alike.
  A link to a sidecar spelled with a volume GUID path is refused too: the check reads the link's reparse point,
  because .NET's `LinkTarget` misreports that target.
- **`metatron export` refuses a sidecar beside a database path that is a symbolic link.** SQLite on Windows keeps the
  sidecars beside the path it was given, not beside the file the link points to, so `export links\link.db --output
  links\link.db-journal` wrote NDJSON where SQLite looks for that database's rollback journal (also in 0.50.0). SQLite
  on Linux and macOS follows the link and keeps them beside the real file. The export now refuses both places on
  every system.
- **On Linux and macOS a database file name too long for the file system is reported as such.** The inspector's own
  read now reports `ENAMETOOLONG` as .NET does (`PathTooLongException`), not as a generic I/O error.
- **On macOS the `metatron` inspector no longer mistakes a writer's lock for a refused read, or blocks that writer.**
  Before it reports a database as damaged, encrypted or unreadable, the inspector reads the file's bytes itself. It
  opened them with a .NET `FileStream`, which on Linux and macOS takes a `flock`, and on macOS a `flock` and SQLite's
  locks conflict. So with another program writing to a rollback-journal database, the inspector said the file was
  "being used by another process" instead of giving SQLite's verdict, and while it read, that program's commit could
  fail with "database is locked". The read now opens the file with `open(2)` and takes no lock; a missing file, a
  denied one and any other failure are reported as before. Linux and Windows behaved correctly and are unchanged, and
  so is the store, which reads its own file only on Windows. WAL databases were not affected.

## [0.50.0]
`Metatron.Sqlite` reports the cause of a refused file access as a value a consumer can branch on (ADR-0098).
### Added
- **`StoreFileAccessCause`** (`NotDetermined`, `Locked`, `PermissionDenied`): what made the operating system refuse
  access to the store's files, as far as the store has evidence of it. The store names a cause only from the error its
  own open or read of the file got, which it attempts on Windows alone, so `Locked` and `PermissionDenied` occur on
  Windows only; on Linux and macOS, and for a `file:` URI or in-memory store, the cause is always `NotDetermined`.
  `Locked` is the one cause worth a retry. New members may be added later, so keep a default arm in a `switch` over it.
- **`StoreFileAccessException`**, derived from `IOException`, with `Cause`. A read or an append (and the maintenance
  door, the snapshot and checkpoint stores) that the operating system refused now throws this type where 0.49 threw a
  plain `IOException`, with the same message and the same inner `SqliteException`. Every `catch (IOException)` still
  catches it.
- **`StoreOpenException.FileAccessCause`**, and a constructor that takes it. `Failure` is still `CannotOpen` for every
  refused access, so existing matches on `Failure` behave as before; the new property tells a lock from a missing
  permission. The existing constructor gives `NotDetermined`.
### Changed
- **The runtime type of a refused read or append is now `StoreFileAccessException`**, not `IOException` itself. A
  `catch (IOException)` still catches it; only code that compares the exact type (`GetType() == typeof(IOException)`,
  or a test that asserts exactly `IOException`) sees the difference.
- **On Windows, a store that cannot be opened because another program holds the file without sharing, or because this
  process may not read it, now says so.** SQLite reports both as "unable to open database file"; the store now opens
  the file itself before the general "the path could not be opened" message stands, and names the lock or the
  permission, with `FileAccessCause` set. `Failure` is still `CannotOpen`.

## [0.49.1]
A data-integrity fix in `Metatron.Sqlite`'s durable replication on Linux and macOS (ADR-0097).
### Fixed
- **Shipping a replication base no longer releases the store's locks on Linux and macOS.** The pump read each
  generation's base through a file handle of its own and closed it afterwards; on POSIX that close released every lock
  the process held on the database file. Another process could then checkpoint and delete the write-ahead log the store
  was still writing, and acknowledged appends could be lost. The base is now read through SQLite's own file layer,
  which keeps its handle open until the last lock clears. It is still the file's raw bytes, so an encrypted replica
  keeps its salt and restores. Windows was not affected.
- **A `file:` URI data source is refused for replication, restore and re-key.** These operations reach the database's
  files by name, and a URI read as a path names another file. With the new base reader, a replicating store whose
  `DataSource` was a `file:` URI shipped its base, found no write-ahead log, and reported every event durable while the
  replica held only the base. `SqliteConnectionFactory` (with a `ReplicationSink`), `RestoreFromArchiveAsync` and
  `RekeyAsync` now throw an `ArgumentException` that says to give the plain path. Replication with a URI did not
  work before either: 0.49.0 faulted the pump on it. A store without a sink still opens a URI.
- **The 0.49.0 upgrade note for encrypted-store paths, completed.** 0.48.x wrote an encrypted store whose path holds a
  backslash (Linux and macOS) or a C1 control character (U+0080 to U+009F) under a different name: each backslash became
  a folder separator (`data\x.db` was written as `x.db` inside a folder `data`), and a C1 character was written as a
  different character in the file name. Before you upgrade, open the store once with 0.48.x and dispose it cleanly,
  which copies the write-ahead log into the database file. Then move the database file from where 0.48.x wrote it to
  the path you give, together with any `-wal` or `-shm` file still beside it. Moving the database file alone can lose
  committed events that were still only in the write-ahead log.

## [0.49.0]
A data-integrity fix in `Metatron.Sqlite` (ADR-0096) that changes which exceptions a refused file access raises, path
fixes for encrypted stores and Windows paths, and fixes to the `metatron` inspector.
### Changed (breaking, on the 0.x line)
- **A refused file access is an `IOException` that names its cause, not a raw `SqliteException`.** A read or an append
  that hits `SQLITE_IOERR` (any I/O error: a read, a write, a flush, the shared-memory index) now throws `IOException`,
  with the `SqliteException` as its inner exception; its message names the file and what to do, worded by what
  failed. On Windows, a `SQLITE_CORRUPT` or `SQLITE_NOTADB` that comes from a file another program has locked is the
  same `IOException`. Opening the store throws `StoreOpenException` with `CannotOpen` for these cases, where it threw a
  raw `SqliteException`, or `NotADatabaseOrWrongKey` for a locked page 1. A `catch (SqliteException)` that matched
  result code 10 no longer matches: catch `IOException`, or read the inner exception.
- **An unencrypted store's connections run without SQLite3MultipleCiphers' file layer**, so they cannot key a database
  they `ATTACH`, and `PRAGMA key` on them fails with "Setting key failed. Encryption is not supported by the VFS." (an
  `OnConnectionOpened` hook that does either now throws). Name the cipher layer on the attached file's URI
  (`vfs=multipleciphers-win32`, or `-unix`), or encrypt the store itself.
- **A Windows verbatim path that SQLite would open as another file is refused** with an `ArgumentException` that names
  that file. Through `\\?\` a folder or file name can end in a dot or a space, or be `.` or `..`; SQLite normalises the
  path anyway and opened the neighbouring file.
- **An encrypted store's path is now encoded exactly.** A path with a C1 control character (U+0080 to U+009F), or on
  Linux and macOS a backslash, used to name a different file, so an existing store at such a path was written there.
  After the upgrade the store opens the path you give, which is a new, empty file. Move the old file to the intended
  path before upgrading.
### Fixed
- **A read the operating system refuses is an error, never data.** SQLite3MultipleCiphers' file layer, which the
  bundle makes the default, reports a failed read as a success, so SQLite used a page it never read. On Windows, where
  another program (a backup, sync or antivirus tool) can lock part of a file, an unencrypted store reported the file as
  corrupt, or could return rows the file does not hold; on Linux and macOS the same happened on a disk or network read
  error. An unencrypted file-backed store now opens through SQLite's own file layer (`win32` on Windows, `unix`
  elsewhere), which reports the refused read. It shares locks and the write-ahead log with connections that use the
  other layer, such as a process on an older Metatron.
- **What an encrypted store guarantees.** It must keep the cipher's layer to decrypt. A page the read never filled
  fails the cipher's authentication, so it is reported as corrupt, not returned as data. On Windows the store then
  reads the file itself, and a read still refused is reported as locked; a lock released before that check still reads
  as corrupt, so retry before you restore from a backup. On Linux and macOS the store does not read the file itself,
  because closing its own handle would release the locks its connections hold: there a disk error on an encrypted
  store reads as corrupt until the bundle carries the upstream SQLite3MultipleCiphers fix (commit `b4a88cf`). A store
  named by a `file:` URI is not checked.
- **The encryption check no longer releases the store's file locks on Linux and macOS.** Closing any handle on a file releases every
  POSIX lock the process holds on it. The check that encryption engaged read the database's first bytes with its own
  handle while the store's connection was open; it now reads page 1 through SQLite's own file layer, which keeps the
  locks. Without its lock, a store's write-ahead log could be checkpointed and deleted by another process while the
  store still wrote to it. One site still opens the file itself: a store with a `ReplicationSink` reads each
  generation's base snapshot through its own handle, which releases the same locks on Linux and macOS (a fix is
  planned for the next release).
- **Encrypted-store paths.** An encrypted store at a UNC path (`\\server\share\...`) or a Windows device path
  (`\\?\...`, `\\.\...`) opens: its cipher-pinned `file:` URI put the server name (or the `?`) where SQLite accepts only
  an empty authority. A file name with a C1 control character (U+0080 to U+009F), or on Linux and macOS a backslash,
  now names that file: the URI escaped the character's code point instead of its UTF-8 bytes, and turned every
  backslash into a separator.
- **The WAL network guard knows a local device path.** `\\?\C:\...` and `\\.\C:\...` are judged by their drive, so a
  store there runs the write-ahead log with the default options; `\\server\...` and `\\?\UNC\...` are still a network
  share, and WAL there still needs `AllowWalOnNetworkFilesystem`.
- **The inspector:** a database locked by another process is reported as locked (exit `2`) instead of corrupt (exit `8`).
  SQLite3MultipleCiphers' file layer passes a failed read on as if it had succeeded, on every operating system, so
  SQLite judged a page it never read: it reported the file as damaged, or printed rows the file does not hold. The
  failed read is a byte range another program has locked on Windows, or an I/O error anywhere. A database opened
  without a key now goes through SQLite's own file layer (`win32` on Windows, `unix` elsewhere), which
  reports the failed read as an error, so its rows are never made up. A verbatim Windows path (`\\?\C:\...`,
  `\\?\UNC\...`) takes the same route under its ordinary spelling, and one whose ordinary spelling names a different
  file (a folder or file name that ends in a dot or a space) is refused (exit `2`): SQLite would have opened that other
  file. A device path (`\\.\...`), or a verbatim path of 260 characters or more, still opens through the default
  layer. When SQLite reports a database as corrupt, encrypted or unreadable, or a row as damaged, the inspector first
  reads the file itself, and a read the system refuses is reported as a locked or unreadable file. For an encrypted database, and for a path on the default
  layer, that after-the-fact check is the only guard: an encrypted database needs SQLite3MultipleCiphers' layer to
  decrypt, and a page it was refused fails authentication, which SQLite reports as corruption. A lock released between
  SQLite's read and the check can then still read as corrupt, so run the command again before you restore from a
  backup.
- `verify --chain-key-env` of a keyed log whose chain hashes were all removed, while its head anchor remains, exits `3`
  and names both causes (the log was changed, or the key is not the writer's). It exited `7` ("no hash chain") and
  advised `--allow-legacy`, which passes the altered log. Without a key, and for a log with no head anchor, it is still
  `7`.

## [0.48.0]
A guard made consistent, honest exit codes from the inspector, and the public documentation rewritten.
### Changed (breaking, on the 0.x line)
- **`ArchiveSegment` now also refuses a store whose file is encrypted with a `Password`** unless you pass
  `allowPlaintextExport: true`. Before, only a store with payload encryption was guarded, so a password-only store
  wrote its decoded events to a readable archive beside the encrypted database without being asked. The `metatron
  export` command already refused this case; the two now agree. The fix is to pass `allowPlaintextExport: true`
  where you archive a password-only store on purpose, and protect the archive yourself.
- **`metatron` exit codes (ADR-0095).** `verify` of a keyed chain without a chain key exits `9` ("the chain appears
  keyed and no chain key was given") instead of `3`, which reported tampering. With `--chain-key-env` given, every
  chain or anchor mismatch is still `3`, including a chain that does not recompute under the key at all: the log was
  changed, or the key is not the writer's, and the message names both. A wrong key is therefore `3`, not `9`, because
  someone without the key can make a changed log look like a wrong key; a check with the writer's key that fails
  means the log was changed. A text file and a folder exit `6` ("not a Metatron database") instead of `5` ("looks
  encrypted") and `4` ("not found").
### Added
- `metatron --version` (and `-v`).
### Fixed
- `metatron`: the database path may stand anywhere among a verb's options; an unknown verb is named first; `inspect
  --stream` of a stream with no events says so; `verify --head` says what differs instead of "recorded 4, found 4".
### Documentation
- The library's XML documentation no longer names other projects, and the inspector's help and messages no longer
  cite internal decision numbers.

## [0.47.0]
The rest of the pre-release fixes to the library, and how the `metatron` inspector handles damaged files.
### Changed (breaking, on the 0.x line)
- **`HeadVerification.IsIntact` is computed from `Status`** and can no longer be set. It is true exactly when
  `Status` is `Intact` or `Empty`. Before, a value could say intact while its status said the tail was truncated.
  Code that only reads `IsIntact` is unaffected; an object initializer that sets it no longer compiles.
- **`Replayer` and `CatchUpPump` refuse a page from `IEventLog.ReadFrom` that is null or not strictly ascending
  above its cursor.** They throw an `InvalidOperationException` that names the read port. `IEventLog` has always
  required ascending order. A log that broke it used to be folded in the order it returned, which applied events
  twice past the first page; a null page ended in a `NullReferenceException`.
- **`Replayer.Rebuild`, `RebuildAll` and `RebuildFromSnapshot` refuse a negative `throughSequence`** with
  `ArgumentOutOfRangeException`, as `RebuildTo` always has. They used to fold nothing and return an empty state.
- **The three open failures a consumer acts on now throw `StoreOpenException`** (an `InvalidOperationException`),
  with the reason in `Failure`: `NotADatabaseOrWrongKey`, `CannotOpen` or `NetworkFilesystem`. The store's
  constructor throws it, and so does `SqliteConnectionFactory.Open`, which also opens every pooled read; so a read
  that runs out of file handles later reports `CannotOpen`. The wrong-key and network-share cases were already
  `InvalidOperationException`, so existing `catch` blocks still work. A path that cannot be opened (a missing
  directory, a directory where the file should be, no permission) used to surface as a raw `SqliteException`.
  Other SQLite errors at open (a busy lock, a read-only file, a corrupt page) keep their existing types.
- **`metatron` refuses an option its verb does not read** (exit 1) instead of ignoring it. Before, `export --stream
  X` exported every stream, and `stats --stream` or `--limit` printed whole-log statistics. Also refused: an option
  given twice, an empty or whitespace-only option value, `--password` together with `--password-env`, `inspect
  --last` with `--from` or `--limit`, and `verify --head` with `--allow-legacy`. `inspect --last N --stream ID` now
  lists the newest N events of that stream.
- **`metatron` opens databases read-only, always (ADR-0093).** The read-write retry is gone: it could roll back a
  hot journal or recover a write-ahead log, and both write to the database being inspected. Such a database is now
  refused (exit 2) with instructions for recovering a copy of it, never the original.
- **`metatron` exit codes that changed:**
  - A file that is not a Metatron database (empty, no `events` table, or an `events` table without Metatron's
    columns) exits 6. It used to exit 2 with raw SQLite text, or crash.
  - A damaged row (a NULL or out-of-range value, a timestamp that does not parse, an unknown codec, a payload that
    does not decode) is reported at its sequence: `verify` exits 3, and `inspect`, `stats` and `export` exit 8.
    They used to exit 2 or crash.
  - `export --output ""` exits 1 (was 2). An `--output` that names a directory exits 1 with "is a directory" (was
    2, "permission denied").
  - A file another process has locked exits 2 and says so (was 5, "looks encrypted", or 8).
### Changed
- **`UnprotectedFileKeyProvider` stores a key whose name is not a legal file name** under the same hashed file name
  the DPAPI provider uses (`mtkek-` plus SHA-256), instead of refusing it with `ArgumentException`. On Windows every
  per-scope key name contains a `:`, so per-scope encryption with this provider failed there. A name that was
  already legal keeps its file, so no existing key moves.
- **`InMemoryKeyProvider` refuses a key requested at a different size than it was created with,** with
  `CryptographicException`, as every real provider does. It used to return the key at its original size, so a
  consumer's test could pass against this double and fail against DPAPI, the Keychain or libsecret.
- **The DPAPI provider's unprotect error names both likely causes:** a damaged key file, or a different Windows
  user or machine. It used to name only the second, which sent the reader of a damaged file to the wrong fix.
- **Samples (Ink & Echo):** `inspect <db> <line>` on a damaged book exits 0 when the line comes before the damage,
  and 3 only for a partial answer. Snapshot blobs are bound to their row, so a save from an earlier build folds
  once from the log. A key-store fault while opening a snapshot is reported, instead of silently folding from zero.
  A boot never resumes from a snapshot past the log's head.
- **`ArchiveSegment`'s documentation says what a failed directory sync after the rename leaves:** the archive is
  complete under its final name, but the rename may not survive a power loss, and the call throws. Run it again.
- **The strict build profile applies to every project by default,** with the trim test harness as the one named
  exception, so a new project cannot fall outside it. Every existing project except that one was already strict.
- **`metatron export --output FILE` streams rows,** so a large log no longer has to fit in memory. A new or
  ordinary `FILE` is written to `FILE.partial`, flushed to disk and renamed onto `FILE`, keeping its permissions
  (Unix mode bits; attributes and access control list on Windows), so a failed export leaves `FILE` as it was. A
  symbolic link, a device (`/dev/null`, `/dev/stdout`, `NUL`) or a pipe is written directly, and the summary then
  goes to stderr: the link stays a link, and pipes and devices work.
- **`metatron verify` reports a damaged row wherever it is:** in a row from before the chain, or in any row of a
  log with no chain (also under `--allow-legacy`), it is a problem at its sequence (exit 3), as `inspect` and
  `export` report it (exit 8).
- **`metatron` help:** `-h` or `--help` given as an option's value is that value (`--stream -h` names the stream
  "-h").
- **`metatron verify` text:**
  - A chain or anchor failure prints `verify: first divergence at sequence N`, the store's
    `IntegrityReport.FirstDivergenceSequence`.
  - A failed walk counts "N row(s) verified before the first mismatch". It used to say "N chained row(s)", which
    read as "no chain" for a keyed log checked without its key.
  - `verify --head` on a log older than 0.22 says the log predates tail-truncation protection, instead of "anchor
    removed out of band".
- **`metatron <verb> --help` prints the usage.** It used to be read as a database path (exit 4).
### Added
- **`CatchUpPump.DefaultPageSize`** (512) names the default page size, which `SqliteTransactionalProjectionPump`
  also uses; the value is unchanged.
- **`EventNotifier.QuiesceAsync`,** the asynchronous form of `Quiesce`. `SqliteEventStore.DisposeAsync` now awaits
  it, so an async host no longer blocks a thread-pool thread while a slow notifier subscriber finishes.
- **`SqliteEventStore.ChainKeyName`** (`"metatron-chain"`), the name under which the store fetches its chain key,
  for consumers that verify the chain outside the store.
- **`ZstdPayloadCodec.MaxPayloadLength` and `SegmentArchive.MaxSegmentLength`** (both 1,000,000,000 bytes); see
  Fixed.
### Fixed
- **A few kilobytes of damaged or hostile compressed row could exhaust memory.** A zstd frame declares its decoded
  size, and decoding allocated that size up front: a 36 KB row declaring 1.2 GB ended the process out of memory,
  in the store's reads and in `metatron inspect` and `verify` alike. Now a frame that declares up to 16 MiB is
  decoded into a buffer of that size, and a larger one is decoded by streaming while counting the bytes it really
  produces; so a frame that claims a gigabyte but holds a few bytes costs a few bytes. Nothing longer than
  `MaxPayloadLength` (SQLite's own maximum value length) is produced; the failure is `InvalidDataException`, and
  encoding refuses a payload that long. `SegmentArchive.Read` counts real output the same way against
  `MaxSegmentLength`, the same measure the archive writer counts, so every archive that `ArchiveSegment` finishes
  reads back, and a longer one is refused with no file left behind. A payload or segment that really decompresses
  to hundreds of megabytes still needs that much memory.
- **A row value the store never writes made `VerifyIntegrity` throw.** SQLite does not enforce a column's type, so
  an edit outside the store can leave a NULL, or an integer too large for its field. `VerifyIntegrity` now reports
  such a row as a divergence at its sequence, and reads fail with an `InvalidDataException` that names the row,
  instead of an `OverflowException` or `InvalidOperationException` with no sequence in it.
- **Replication queued one ship pass per append during a burst.** The pump's wake signal now holds at most one
  pending pass. One pass ships everything committed, so the extra passes only competed for the write lock.
- **Wording that overclaimed the hash chain.** The `VerifyIntegrity` XML documentation said an unkeyed chain
  detects only accidental corruption, and that a log without a head anchor skips the tail check; `metatron verify`
  said a keyed chain gives "tamper-proofing". In fact an unkeyed chain catches corruption and any edit made without
  recomputing it; a keyed chain catches edits by anyone without the key; and a non-empty log without its anchor
  fails the check.
- **`VerifyIntegrity` and `VerifyHead` report a NULL in the head-anchor or re-chain-marker row** as a failed check
  that names the row; they used to throw on the reader's NULL check. Both tables declare every column NOT NULL, so
  such a row takes a rebuilt table. Opening the store treats such an anchor row as present, so it is neither
  re-seeded nor fatal.
- **`metatron` ended in a stack trace** on a `schema_version` above the 32-bit range, on a foreign `events` table,
  and on a NULL in the head-anchor or re-chain-marker row. Each now has its documented exit code, and a last-resort
  handler turns anything unclassified into exit 2, "internal error … please report", with no stack trace.
- **`metatron export` refuses an `--output` that names one of the database's sidecar files** (such as its `-wal`)
  through a `\\?\` or `\\.\` prefix or a linked directory, even before SQLite has created that file. It also
  refuses an `--output` whose `.partial` name is the database.

## [0.46.0]
The pre-release quality sweep of the library. Behaviour is unchanged except where a fix below says
otherwise; the public API is unchanged.
### Changed (breaking, on the 0.x line)
- **"In-memory" now means exactly what SQLite opens as memory (ADR-0092).** Only `:memory:` and `file::memory:` with an
  optional `?query` are exempt from the encryption-at-rest guard. SQLite opens `:memory:?cache=shared`, `:MEMORY:`,
  `FILE::memory:`, `file::MEMORY:` and `file::memory:extra` as **files on disk**; they used to skip the guard and write
  a plaintext database, and they are now refused without a password like any other file. Spell a shared in-memory
  cache `file::memory:?cache=shared`.
### Changed
- **`InMemoryEventLog.AppendAsync` reports an append failure as a faulted task,** not a synchronous throw, as
  `SqliteEventStore` does: a `ConcurrencyException`, a blank `StreamId` or `Kind`, or a batch idempotency conflict.
  Code that awaits the call sees no difference; code that asserts a throw from the call itself must await it. A null
  argument or a negative expected version still throws at the call.
- **`UpcastingFixture.AssertAll` reports a case that throws in its aggregated `InvalidOperationException`** and goes on
  to the next case. Such a case (a `JsonException` or `NotSupportedException` for a payload that no longer fits its
  type, or the `InvalidOperationException` of an upcaster that returned null) used to end the run by throwing that
  exception itself.
- **`ChannelEventSink` and `DurableChannelWriter`: a second `DisposeAsync` returns quietly;** it used to throw a
  `ChannelClosedException`. An `Append` on a disposed `ChannelEventSink` reports "event sink is disposed; dropped a
  '…' event …" through `DegradationOccurred.Reason`, where it used to report "event sink queue is full".
- **`metatron` exit codes that moved:** a `--chain-key-env` variable that does not hold hex is a usage error, exit 2
  → 1, and the message names the variable. An `ArgumentException` the tool does not classify itself is an unexpected
  failure, exit 1 → 2, printed with a `metatron:` prefix; an empty `--output ""` is one of these (exit 1 → 2). An
  `--output` file that cannot be opened for writing (a read-only file, or a directory on Windows) exits 2 with
  "cannot write to '…': permission denied", where it used to end in an unhandled exception.
- **`metatron verify --head` on a log older than the hash chain (pre-0.14)** reports the missing head anchor
  (exit 3), where it used to fail on a SQLite "no such column: chain_hash" error (exit 2).
- **`metatron` text:** usage-error messages no longer end in "(Parameter 'args')" or "(Parameter 'options')", and
  the help legend describes exit 2 as "an unexpected error, or a refused plaintext export" (the codes are the same).
### Fixed
- **Disposing a store could hang forever** if the notifier's degradation callback threw: the notifier never finished
  its delivery pass, so `Quiesce` and `Dispose`/`DisposeAsync` waited on it before closing the connection or zeroing
  keys. The callback is now isolated.
- **A subscriber could be called after the notifier's disposal completed**, against the `IEventNotifier` contract.
- **A `file::memory:` store failed every read** with "no such table": the store and its connection factory disagreed
  about what counts as in-memory. They now share one definition.
- **A damaged stored chain hash was reported as a caller error.** A head or predecessor hash of the wrong length made
  `VerifyHead`, a ranged `VerifyIntegrity`, `metatron verify` and `verify --head` throw an `ArgumentException` (or exit
  as a usage error) instead of reporting tampering. They now report it as a failed check, naming the row; an append
  or payload rewrite onto a damaged hash refuses with an `InvalidOperationException` that names the row.
- **`metatron export --output` pointed at the database overwrote it** with the NDJSON export. The inspector now refuses
  (exit 1) an output path that is the database or one of its sidecar files: by spelling, and, when the output already
  exists, by the file's identity, so a hard link, a `\\?\` or UNC path, or a path through a junction or a linked
  directory is refused too.
- **`metatron verify` on a log older than the hash chain (pre-0.14) failed with exit 2** on a SQLite "no such column:
  chain_hash" error. It again reports the missing chain (exit 7, or 0 with `--allow-legacy`, and 0 for an empty log),
  as 0.45.0 did.
- **Clearer errors:** a corrupted libsecret key surfaces as a `CryptographicException` rather than a `FormatException`;
  a DPAPI unprotect failure names the key file and the scope at fault; a key of the wrong length read back by the
  DPAPI or the unprotected-file provider is refused with one shared message naming the source and both lengths.
- **`ZstdPayloadCodec`'s documentation states what an out-of-range compression level does:** zstd clamps it to the
  nearest supported level, so any value constructs a working codec, as before.
- **`ArchiveSegment` publishes atomically:** it writes a `.partial` file, flushes it to disk, renames it into place and
  syncs the directory entry. A failed export or rename leaves nothing under the final name and deletes the `.partial`;
  a power loss can leave a stale `.partial`, never a truncated archive under the final name.
- **`Metatron.Tool` builds under warnings-as-errors,** like the other three packages (it had been left off the strict
  profile).
### Internal
- `SqliteEventStore` is split into partial files by job, with the re-key pipeline and the restore path in their own
  internal types; the inspector's `Program.cs` is split into one type per verb. Repeated code in the adapter and the
  core is consolidated, and every code comment states its reason in the present tense.

## [0.45.0]
### Added
- **A cancellable integrity walk (ADR-0088).** `SqliteEventStore.VerifyIntegrity(long fromSequence, long toSequence,
  CancellationToken cancellationToken)` is the same walk, report and single pinned snapshot, with the token checked
  before every row and before the head-anchor check. Cancellation throws `OperationCanceledException` and returns no
  partial report. The existing `VerifyIntegrity(long, long)` is unchanged. The re-key pipeline forwards its token into
  its verification walks.
### Fixed
- **Disposing a store during an integrity walk could report tampering on an intact log (ADR-0088).** `Dispose` did
  not wait for reads in progress: it zeroed the chain and payload keys in place while a walk on another thread kept
  hashing rows, so a keyed file-backed store returned `IsValid = false` ("Chain hash mismatch", or "Log head was
  truncated or altered") with no exception. Decrypting reads were exposed to the same zeroed keys. `Dispose` now waits
  for in-flight reads before zeroing keys, and the walk stops at its next row with `ObjectDisposedException` once the
  store is disposed.
- **`CrossProcessChainTests` hung forever on macOS** inside its worker build (redirected pipes with unbounded waits).
  The build no longer leaves build servers behind, both pipes are read concurrently, and every wait is bounded.

## [0.44.0]
### Added
- **List snapshot metadata without the blobs (ADR-0087).** `ISnapshotStore.ListInfo(string projectionName)` returns the
  same snapshots as `List`, in the same ascending-watermark order, as `SnapshotInfo` records (`ProjectionName`,
  `ThroughSequence`, `CreatedAt`, `StateVersion`, `StateLength` in bytes) without loading any state blob. It is the
  read for retention and size reporting. It is a default interface method, so a third-party `ISnapshotStore` keeps
  compiling; `SqliteSnapshotStore` and `InMemorySnapshotStore` override it to skip the blobs. New public surface:
  `SnapshotInfo` and the interface member.
### Fixed
- **The `Metatron.Sqlite`, `Metatron.Testing` and `Metatron.Tool` packages shipped no XML API docs (ADR-0087).** Only
  the core `Metatron` project generated documentation, so consumers saw no docs for the SQLite adapter, and a missing
  doc comment on a public member of those three packages never failed the build. All four packages now ship their
  `.xml`, and CS1591 is enforced for all of them (a warning for the tool, which is outside the strict profile).

## [0.43.0]
### Added
- **Bounded batched payload rewrite (ADR-0086).** `ICompactionMaintenance.RewritePayloads(IEnumerable<PayloadRewrite>,
  PayloadRewriteOptions?, IProgress<PayloadRewriteProgress>?, CancellationToken)` rewrites many stored payloads with the
  `RewritePayload` guarantees (re-encoded under each row's stream key and codec; only payload bytes change - id,
  sequence, occurred-at, kind, schema version are preserved; head anchor re-committed). `RewritePayload` re-chains the
  whole suffix in one transaction per call, so rewriting many rows repeats that walk once per row. This walks the suffix
  ONCE for the whole call, in short transactions bounded by `MaxRowsPerTransaction` (default 10,000) and a target hold
  `MaxTransactionDuration` (default 200 ms, commit included), so concurrent appenders are never stalled for a whole
  suffix. MEASURED at [internal project]'s shape: see ADR-0086. The log verifies after every commit, the call is
  resumable after a crash and cancellable between transactions, and progress reports after each commit. New public
  surface: `PayloadRewrite`, `PayloadRewriteOptions`, `PayloadRewriteProgress`, `Diagnostics.PayloadsRewritten`,
  `ChainHash.ComputeRechainMarker` (core); the interface member (implemented in Sqlite).
- **The re-chain marker (ADR-0086, migration #13).** Between those transactions the chain carries one deliberate,
  MAC-authenticated break (table `chain_rechain`). `VerifyIntegrity` and `metatron verify` step across it only when it
  authenticates and matches the stored prefix; a forged, moved, orphan, or deleted marker is a divergence.
  `RewritePayload`, `RechainLog`, and `TruncateBelow` finish a pending break in their own transaction.
### Fixed
- **A failed payload rewrite could leave events unreadable after a restart.** A rewrite mints a missing per-stream key
  inside its transaction; when that transaction rolled back, the key stayed in the in-memory cache although its row was
  gone, so the next append to that stream encrypted under a key that was never saved ("has encrypted payloads but no
  key row"). Reachable through `RewritePayload` on a stream whose rows predate payload encryption. Both rewrite paths
  now evict the touched keys on failure.
- **The bash test gate reported a failing suite as green** (`scripts/test-full.sh`, used by the pre-push hook on boxes
  without pwsh and by the cross-platform runner). `dotnet test … | tee "$transcript" || true` followed by
  `${PIPESTATUS[0]}` read the status of `true`, so every red run exited 0. The exit code is now captured in the same
  list, and both verifier twins EXECUTE the gate against a fake `dotnet` to prove a red run exits non-zero and an
  honest green run exits 0.
### Compatibility
- A Metatron ≤ 0.42 reading a database while a bounded re-chain is in progress reports a chain mismatch at the break,
  and a ≤ 0.42 WRITER running `RewritePayload` / `RechainLog` / `TruncateBelow` then leaves a stale marker that 0.43
  reports as a divergence. Finish the walk (an empty `RewritePayloads`) before an older version touches the file.

## [0.42.0]
### Added
- **Runtime library version (ADR-0084).** `Metatron.MetatronVersion.Current` - a public static read-only
  `string` reporting the running core library's version as a clean semantic-version string (e.g. `"0.42.0"`),
  identical to the published package version and stripped of any build-metadata suffix a deterministic /
  SourceLink build appends. The foundation previously recorded its own version **nowhere** a consumer could
  recover later, so a consumer investigating an old log-integrity scar could not tell an ancient straggler from
  a fresh defect. The version is deliberately **not** stamped onto every event - that would bloat the permanent
  record for a value that barely changes within a run; Metatron exposes it and the consumer writes it down once,
  in its own stream. The event wire shape is untouched and the tamper-evident chain does not grow. New public
  surface: `MetatronVersion` (core).
- **Public `CachingKeyProvider` decorator (ADR-0085).** `Metatron.Sqlite.CachingKeyProvider(IKeyProvider inner)`
  memoizes `GetOrCreateKey` per key name so an OS keystore (DPAPI / Keychain / Secret Service) is unlocked
  **once** rather than on every store open - which on some machines also means one prompt instead of many. It
  implements `IRevocableKeyProvider, IDisposable` and is held to the same key-handling standard as the rest of
  the kernel: it hands out a **private copy** of each key (wiping the caller's copy cannot harm the cache, and
  vice versa), zeroes its own copies on `Dispose` (ADR-0038), **never caches a failed unlock** (a
  temporarily-locked keystore is retried, not permanently broken), and forwards revocation faithfully - a
  revoked key is evicted, so a destroyed key can never be handed back out. Completes the ADR-0083 consolidation:
  this was the last hand-rolled copy left in consumers. New public surface: `CachingKeyProvider` (Sqlite).
### Security
- Two real defects in `CachingKeyProvider` were caught by the pre-ship adversarial review and fixed **before**
  the packages went out: a **revoked-key resurrection race** (revocation was forwarded to the inner provider
  outside the cache gate, so a concurrent get could re-populate the entry with the key just revoked), and a
  **cache-hit path that bypassed the fail-closed wrong-length guard** (a cached key of unexpected length was
  returned without the validation a cache miss applies).
### Tests / tooling
- The publish scripts now emit a `release.published` record, so sibling projects hear a Metatron release through
  the cross-project channel instead of being told by hand. The cross-process suite is excluded from the fast
  pre-commit gate (it stays in the full pre-push gate).

## [0.41.0]
### Added
- **Public cross-platform key-provider selector (ADR-0083).** `Metatron.Sqlite.KeyProviderSelector.Select(
  KeyProviderSelectorOptions)` returns the right `IKeyProvider` for the host operating system - DPAPI on
  Windows, Keychain on macOS, Secret Service on Linux - fronting the ADR-0014 providers with a **fail-closed**
  OS switch: on a platform with no OS keystore it refuses rather than silently downgrading to unprotected
  storage, and only an explicit `"unprotected"` posture opts into the plain-file provider (for containers and
  CI). `KeyProviderSelector.Describe(KeyProviderSelectorOptions)` renders the same decision as a string for
  diagnostics. `KeyProviderSelectorOptions` carries a required `KeyDirectory`, plus optional `Posture`,
  `MacKeychainService`, `LinuxSecretSchema` (per-consumer namespacing so two products sharing one keystore do
  not collide), and `LogSink` (the ADR-0040 warning when the insecure provider is selected). This same
  fail-closed security switch had been hand-rolled **identically in three places** - [internal project], [internal project] (whose own
  XML doc flagged its copy as interim, awaiting exactly this), and a Metatron sample - where a fix to one copy
  could never reach the other two. The foundation stays domain-agnostic: it never learns a consumer's
  environment-variable name; the consumer reads its own and passes the value in. Covered by Metatron's tests
  including the invariant that on Windows the selector derives the **byte-identical** key a direct DPAPI
  provider would, so an existing encrypted store stays decryptable. New public surface: `KeyProviderSelector`
  and `KeyProviderSelectorOptions` (Sqlite).

## [0.40.0]
### Added
- **Asynchronous store close (ADR-0082).** `SqliteEventStore` now implements `IAsyncDisposable` alongside
  `IDisposable`, so a host can `await using` it. When a store is replicating its ledger, closing runs a final
  flush that ships the last bytes; the synchronous close performed that flush by **blocking** the calling
  thread, while `DisposeAsync()` **awaits** it - the identical teardown order and the identical "the backup is
  complete when close returns" durability guarantee, with the caller's thread freed while the flush is in
  flight. Blocking on async work is the sync-over-async pattern, and against a remote replication sink (where
  the final flush is a real network round-trip) enough concurrent closes can starve the shared thread pool -
  the same failure class as the flaky test fixed just below, except lurking in shipped library code. Bounding
  the synchronous wait with a timeout was deliberately **rejected**: it would let close return before the tail
  replicated, trading away the durability guarantee this foundation exists to keep. The synchronous close is
  unchanged; both paths are mutually idempotent (calling both, or either twice, is a safe no-op). Nothing about
  the log, the stored bytes, or any golden changes - this is purely how the close is scheduled. New public
  surface: `IAsyncDisposable` / `DisposeAsync` on `SqliteEventStore`.
### Fixed
- The long-standing intermittent hang in the WAL replication tests was diagnosed as **ThreadPool
  starvation in the test harness, not a product defect** - the finding that directly motivated ADR-0082 above.
### Changed
- **GitHub Actions CI removed** (owner decision). Metatron is going open-source and carries no Actions budget:
  the committed `scripts/*` gate run locally is the only gate. A fork wanting CI runs that same gate.
### Samples (not packaged)
- **Ink & Echo + MetatronGameKit (ADR-0080).** A second flagship sample - a turn-based terminal chase-puzzle
  whose antagonist *is* the library: the thing hunting you is your own event stream replayed twelve turns
  behind you. Crypto-shredding a finished chapter really blinds it, tripping your past self is an
  optimistic-concurrency conflict rendered as a "paradox", a doctored save is caught by the hash chain and
  refused at the door, and a mid-game "Rebinding" evolves the event shape while old chapters keep folding.
  Ships with a shared `MetatronGameKit` (terminal, composition, selfcheck, record→replay debugger) so the next
  sample inherits it. Samples are never packaged, so no package surface changes.

## [0.39.2]
### Changed
- **Project-isolation key scopes are ASCII-only (ADR-0081 - supersedes the scope-normalization decision of
  ADR-0076).** A non-ASCII scope is now refused with a clear, actionable error instead of being run through
  Unicode NFC normalization. The normalization depended on ICU, which **trimmed and Native-AOT builds routinely
  drop** - and without ICU the normalization silently does nothing, so a non-ASCII scope resolved to a
  *different* key on a trimmed build than on a full one and would silently lock a consumer out of their own
  data (verified on a real run, not reasoned about). Requiring ASCII is universally safe because an ASCII scope
  is already canonical and byte-identical on every OS and build profile. **This breaks nothing that worked:**
  normalizing an ASCII scope was always a no-op, so every existing ASCII scope resolves to the exact same key
  and the known-answer golden is unchanged; only a non-ASCII scope - which could never have opened reliably
  across builds anyway - now fails loudly. The logical key *name* is untouched and may still be non-ASCII. A
  project needing a non-ASCII identity encodes it itself (punycode, hex, base32url), a boundary the error
  message spells out.

## [0.39.1]
### Fixed
- **The Linux Secret Service (libsecret) provider mints its first key atomically across processes (ADR-0079
  §2).** The sibling half of the 0.39.0 fix below. The Secret Service store is replace-only and offers no
  atomic create-if-absent, so the first mint is serialized with an advisory `flock(2)` `LOCK_EX` on a per-key
  lock file (named by `sha256(schema ‖ NUL ‖ name)`, in `XDG_RUNTIME_DIR/metatron` when available and a
  cache/temp directory otherwise - a lock file is ephemeral coordination state, never key material), re-reading
  the secret under the lock. The guarantee now holds on both the file and Linux-keystore backends; the macOS Keychain and
  Windows DPAPI providers were never subject to this replace-only race.
### Tests / tooling
- This was the libsecret provider's **first-ever exercise against a real keyring** (the primary dev box is
  Windows, which cannot run it) - verified on real hardware under a headless gnome-keyring. The run surfaced and
  fixed several latent harness defects it had been hiding: parallel keystore tests colliding on one Secret
  Service instance, and a fail-closed test whose environment override never reached the native library.

## [0.39.0]
### Added
- **Atomic cross-process first-key mint for the file key provider (ADR-0079).** When two processes reach for a
  key that does not exist yet, they must both end up with the *same* key - otherwise whatever the loser already
  encrypted is sealed forever under a key nobody will ask for again. The provider published its new key with a
  plain rename, and on Unix a rename **silently replaces** an existing file, so the second writer could quietly
  clobber the first writer's already-in-use key. The publish is now create-only-if-absent - `link(2)` on Unix
  (which fails loudly when the name exists) and the fail-if-exists form of the OS move on Windows - so the loser
  of the race finds the winner's key and **adopts** it. This supersedes an earlier audit round's conclusion that
  the plain move was the correct pattern to copy; the underlying non-atomicity of a two-argument Unix move had
  never been examined. Consumers routinely fan many processes onto one store, so first-creation concurrency is
  not a corner case.
- `SqliteRekeyRequest.AllowUnkeyedChain` - an explicit opt-in required before a re-key may downgrade a keyed
  chain to unkeyed, mirroring the sibling at-rest / payload opt-ins. Additive public surface.
### Fixed
- **`EventNotifier.Quiesce` could return mid-delivery.** It read the `_delivering` flag *before* the interlocked
  `_delivered` counter, so it could observe a stale `false` from before a pass began together with a
  freshly-advanced count, and return while a subscriber callback was still in flight - letting a quiesced caller
  dispose a resource a subscriber was still touching. Reading the interlocked counter first makes the drainer's
  `_delivering = true` visible (acquire), so an in-flight pass is always seen.
- **`verify` read a totally-truncated log as intact.** Both verify verbs returned OK for an *emptied* events
  table before consulting the ADR-0025 head anchor - so the worst possible loss, every row deleted while the
  anchor still records `head_sequence = N`, read as a clean empty log. Both paths now consult the anchor on an
  empty table and report `TailTruncated` (fail closed), while a genuinely fresh log still passes.
- **Re-key decided in-place vs distinct-target by a case-blind path compare,** folding `…/Log.db` and
  `…/log.db` onto one file. On a case-sensitive filesystem a distinct-target re-key was therefore misclassified
  as in-place, skipping the anti-clobber guard and destroying an unrelated target - during what is typically a
  *breach-response* re-key. The decision now asks the OS for real file identity (volume serial + file index on
  Windows, device + inode on POSIX), so it respects each filesystem's actual case rule; an unmapped ABI falls
  back to the conservative "distinct".
- **Schema migration was not cross-process safe.** The migrator read `PRAGMA user_version` once, unlocked,
  before its loop, so two processes opening the same fresh database both saw version 0 and both replayed every
  migration - the second's `CREATE TABLE` then threw "table already exists" and the head-anchor seed hook
  double-fired. Migration now applies one step per `IMMEDIATE` (write-locked) transaction, re-reading
  `user_version` **after** the lock is held, with `busy_timeout` making a contender wait rather than fail.
- A batch of re-key and per-scope key hardening: re-key fails closed on a nonexistent source (it previously
  created an empty ledger and reported success); no `.rekey.bak` copy is left behind under the retired
  password; the distinct-target "already re-keyed" no-op now requires the target to carry the source's identity
  digest rather than merely opening under the new keys (a mistyped target could be blessed as done); the
  per-scope KEK filename is sanitized inside the DPAPI provider so the propagating crypto-shred works on
  Windows instead of throwing on the first scoped append (the logical name every layer sees is unchanged); and
  a consumer `IPayloadCodec` whose `CodecId` collides with a reserved marker is rejected at construction
  rather than writing a permanently-ambiguous on-disk marker.
- The inspector CLI no longer leaks vendor errors: a corrupt compressed payload surfaces as the `Corrupt` exit
  code instead of a raw `ZstdException`, `SQLITE_NOTADB` / `SQLITE_CANTOPEN` become an actionable "wrong key or
  not a database" message instead of a raw `SqliteException`, an anchor mismatch on a keyed chain hints at
  `--chain-key-env`, and console output is forced to UTF-8 so the summary glyphs render everywhere.
### Docs
- **The Litestream external-backup claim was corrected by a real run (ADR-0078 - corrects ADR-0020).** The docs
  claimed Litestream works on Metatron databases with "encryption no obstacle". It does not: Litestream opens
  the database as ordinary SQLite, and an encrypted Metatron database is unreadable to it ("file is not a
  database"). The claim had never been executed, because the primary dev box is Windows, which Litestream does
  not support. The backup page now states plainly that an **encrypted** database (the default) is backed up
  off-box by Metatron's **own** replication - which holds the key and ships the encrypted bytes - and that
  Litestream is for **unencrypted** databases only, with its recipe and test scoped accordingly and proven on
  Linux and macOS against a pinned version.
### Tests / tooling
- The remaining flaky replication waits were de-flaked onto a shared non-spinning helper, including the
  WAL-shrink realign test.

## [0.38.0]
### Added
- **Bounded stream-scoped tail read + by-sequence point lookup (ADR-0077).** Two additive read ports on
  `IEventLog`. `ReadStreamLatest(string streamId, int count)` returns up to the newest `count` events of ONE
  stream - ascending (oldest-first), O(`count`), served by the existing `ix_events_stream(stream_id, sequence)`
  index as a backward index-range scan - closing the gap where `ReadLatest` is global and `ReadStream` is
  unbounded (so a consumer's `.Reverse().Take(n)` materialized the whole stream, an O(N) memory/time hazard on
  an ever-growing stream). `ReadBySequence(long sequence)` fetches a single event by its global position in O(1)
  on the `sequence` primary key - the by-position twin of `ReadById`. Both ship as **default interface methods**
  (a delegating fallback so external `IEventLog` implementors compile unchanged) and are overridden with the
  efficient queries in both shipped stores; both are **sync-only**, matching `ReadLatest`/`ReadById`. The
  contract is consistent with the rest of the read port: ascending order, `count <= 0` → empty (no throw).
  **No schema change** - both queries are served by indexes that already exist. New public surface:
  `ReadStreamLatest` and `ReadBySequence` on `IEventLog`, `SqliteEventStore`, and `InMemoryEventLog`.
### Tests / tooling
- Unit + cross-implementation contract tests (SQLite ⟷ in-memory parity, including the load-bearing
  cross-stream isolation case that global `ReadLatest` gets wrong); CsCheck property tests anchoring
  `ReadStreamLatest(s, k)` to the stream's k-length tail and `ReadBySequence(seq)` to the point lookup; and a
  new `EXPLAIN QUERY PLAN` assertion (new `SqliteRaw.ExplainQueryPlan` test helper) PROVING both queries are
  index-served - no full table scan, no temp-b-tree sort.

## [0.37.0]
### Added
- **Project-isolation key-name scoping (ADR-0076).** A new additive, opt-in key-provider decorator,
  `Metatron.Sqlite.ScopedKeyProvider(IKeyProvider inner, string scope)`, namespaces every key name by a
  caller-supplied scope before delegating, so Books under different scopes land on disjoint OS-keystore
  entries (closing a cross-project key-name overlap on macOS/Linux). The frozen mapping is the pure core
  helper `Metatron.Security.KeyNameScope.Resolve(scope, name)` = `"mtks1-" + lowerhex(SHA256(domain-tag ‖
  NFC(scope) ‖ name))` with 4-byte big-endian length framing (mirroring `ChainHash`): deterministic and
  byte-identical across processes/OSes/architectures, collision-proof, and a valid keystore identifier on
  every platform (a 70-char `[a-z0-9-]` string - valid Windows filename / Keychain account / libsecret
  attribute). The decorator forwards the full `IRevocableKeyProvider` surface and scopes revocation too (a
  revoke under one scope can never touch another). New public surface: `KeyNameScope` (core),
  `ScopedKeyProvider` (Sqlite).
### Security
- Scoping is OPT-IN and never a default: an unscoped provider is byte-for-byte unchanged, so no existing
  Book's keystore mapping moves. An empty/whitespace scope is refused fail-fast (never a silent identity
  decorator), and there is no path by which an unscoped name reaches the inner provider - the silent unscoped
  key is exactly the cross-project leak this closes. Footgun documented in ADR-0076: wrapping a LIVE
  unscoped Book's provider in a scope makes it unopenable (fail-closed) - migrate via `RekeyAsync` (ADR-0075)
  or start a fresh scoped Book.
### Tests / tooling
- A max-coverage battery: a known-answer golden pinning the `(scope, name) → name` mapping (incl. the
  NFC/NFD collapse and the byte-exact name), CsCheck property tests (determinism, injective/collision-safety,
  always-valid-keystore-id over adversarial inputs, non-commutative nesting), decorator forwarding/fail-loud
  unit tests, an L3 project-isolation acceptance over a real encrypted store with a SHARED backing keystore
  (a Book under scope A does not open under scope B or unscoped; an unscoped Book is unaffected; revocation is
  scope-isolated), and a cross-platform determinism golden (`keyname-scope-mapping.txt`).

## [0.36.0]
### Added
- **Faithful, identity-preserving ledger re-key (ADR-0075).** A new fail-closed, build-then-swap primitive
  `SqliteEventStore.RekeyAsync(SqliteRekeyRequest, IClock, IIdGenerator, CancellationToken)` rotates all three
  of a ledger's key layers at once - the whole-DB at-rest password (e_sqlite3mc `PRAGMA rekey`, ChaCha20 pin
  preserved), the crypto-shredding payload master (each per-stream wrapped data key is re-wrapped, its value
  preserved so payload ciphertext is untouched), and the tamper-evident chain HMAC key (`RechainLog`) - and
  produces a ledger that opens under the new keys, passes full `VerifyIntegrity`, and replays IDENTICALLY (same
  id/sequence/timestamp/stream/correlation/causation/schema-version/payload). New public surface:
  `SqliteRekeyRequest`, `SqliteRekeyResult`, `LedgerRekeyAbortedException` + `RekeyAbortReason`. The source is
  verified (and fully decoded) first; the target is re-verified with a mandatory full decode under the new keys
  before an atomic swap; on any failure the source is intact. In-place re-runs are an idempotent no-op;
  crypto-shredded streams stay shredded; a re-keyed file restores/replicates under the new password.
### Security
- Re-key is fail-closed and single-flight (an exclusive `.rekey.lock`), refuses a replication-configured or
  currently-unencrypted source, and translates every vendor (e_sqlite3mc/SQLite) error into an actionable typed
  abort - no raw "file is not a database"/CANTOPEN ever leaks.
### Tests / tooling
- An L3 re-key battery (replay-identical multi-stream incl. compressed-then-encrypted + KEK-double-wrap;
  tampered-payload / broken-chain / removed-anchor / wrong-password / shredded-survival / idempotent-rerun /
  replicate-restore / source-intact / missing-target-dir / asymmetric-providers / concurrent-lock aborts) and an
  L1 `RewrapDataKey` round-trip across wrap-codec transitions; hardened against a 4-lens cross-model review.

## [0.35.2]
### Added
- **SourceLink + symbol packages** for all four packages (`PublishRepositoryUrl`, `EmbedUntrackedSources`,
  `IncludeSymbols`, `SymbolPackageFormat=snupkg`, portable PDBs) so adopters can step into Metatron source
  while debugging. SourceLink is auto-included since the .NET 8 SDK; each `.nupkg` now stamps its repository
  URL + commit and ships a companion `.snupkg`.
- **Per-package README** (`PackageReadmeFile`): a concise `PACKAGE.md` renders on each package's page and
  clears the "package contains no readme" pack warning.
### Security
- **git secret scan** (gitleaks 8.30.1) across the full history + working tree ahead of public release -
  zero real secrets (every hit a verified false positive). A committed `.gitleaks.toml` allowlist keeps the
  scan clean and CI-ready.

## [0.35.1]
### Fixed
- **CLI: classify `SQLITE_CORRUPT` into an actionable error.** A valid-but-damaged database (a malformed storage
  page) opened cleanly and then leaked the raw `"SQLite Error 11: database disk image is malformed"` with the
  generic failure exit code. It now returns a dedicated `Corrupt` exit code (8) and an actionable message
  ("restore from a backup or a replica"), never the raw vendor string - the `SQLITE_CORRUPT` twin of the
  existing wrong-key/foreign-file (`NotADatabase`, 6) handling.
- **Crash-atomic one-time head-anchor adoption** (found by the third cross-model review round). The pre-0.22 head-anchor adoption
  that runs once on first open now creates the anchor table and seeds its row in a single transaction, so a
  power loss mid-upgrade can no longer leave an intact log reporting as tamper-evidence-broken. The B-03
  anti-laundering defense is preserved (a deleted anchor row on an already-adopted log still fails closed).
### Tests / tooling
- The catch-up pump's crash-resume property now also runs against a real `SqliteEventStore` +
  `SqliteCheckpointStore`, not only the in-memory double (the durable checkpoint round-trip).
- A Litestream interop test that silently reported green when its binary was absent now skips honestly
  (`[SkippableFact]`). Stale mutation-floor comment corrected. NuGet `Copyright` + `PackageTags` added.

## [0.35.0]
### Added
- **Race-safe per-stream key mint** (ADR-0074): first-touch key mint via `INSERT ... ON CONFLICT(scope) DO
  NOTHING` + read-back, closing a cross-process UNIQUE-constraint leak.

## [0.34.0]
### Added
- **Async durable per-op append** (ADR-0073): `IAsyncEventWriter` on `SqliteEventStore` and `InMemoryEventLog`.

## [0.32.0] – [0.33.x]
### Added
- The round-2 **MUST-FIX-NEXT** design backlog: queryable correlation/causation read ports (ADR-0057);
  consumer idempotency + transactional checkpoint + exactly-once expression (ADR-0065/0066); snapshot state
  versioning + snapshot-verified truncation guard (ADR-0064/0070); cross-process busy handling /
  `busy_timeout` typing (ADR-0062); streamed raw-`.db` replication base snapshot + WAL-tail single-open +
  interface-driven replication notifier (ADR-0068/0071/0072).

## [0.31.0]
### Added
- **Atomic batch append** (ADR-0056): a whole list under one transaction / one chain walk / one fsync (~85×
  on a burst, NVMe). **Async durable writer + async streaming reads** (ADR-0058): `DurableChannelWriter` /
  `IAsyncEventWriter` (awaitable, faults, never drops) and bounded `ReadFromAsync` / `ReadStreamAsync`.
  **Bounded internal read paging** (ADR-0060).

## [0.30.0]
### Added
- **Dual crypto-shred erasure modes** (ADR-0061): a revocable KEK that double-wraps the data key so
  destroying the off-site key kills every copy, alongside the portable local-shred default. **AAD
  scope-binding for wrapped keys** (ADR-0069). **Bounded data-key cache** with clone-on-handout (ADR-0067).

## [0.29.0]
### Changed
- **Encryption-provider migration + explicit cipher pin** (ADR-0063): moved off the unmaintained
  `bundle_e_sqlite3mc` 2.1.11 to the maintained MIT `SQLite3MC.PCLRaw.bundle` 2.3.3, with `?cipher=chacha20`
  pinned explicitly. **First-class source-generated serializer** (`EventSerializer.SourceGenerated`, ADR-0055).
  **net10-only reaffirmed** (ADR-0054).

## [0.28.0]
### Fixed
- Round-2 cross-model audit fix batch (8 fixes, regression-first): POSIX parent-directory fsync after rename;
  per-generation restore head watermark / fail-closed (ADR-0053); CLI `verify` snapshot-pinned +
  laundered-anchor fail-closed; macOS/Linux keystore key-length validation; `ChannelEventSink` degradation-hook
  crash + `Append(null)` guard; snapshot-resume truncation-gap guard; plus a tunable `busy_timeout` + typed
  lock-contention translation.

## [0.1.0] – [0.27.0] - Foundation
### Added
- The foundation, decided in ADRs 0001–0053 and chronicled in `docs/chronicles.md`: the append-only event log
  + fold/replay with replay-to-sequence; stable-`kind` serialization with lossless `RawUnknownEvent`; the
  encrypted WAL SQLite substrate; the tamper-evident hash chain + O(1) head anchor + incremental verification;
  crypto-shredding; durable physical WAL-frame replication + restore-on-boot; cross-platform key providers;
  cross-process-safe append; the read-only `metatron` inspector CLI; and the replay/golden oracle.
