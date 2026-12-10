# ADR-0128: a `file:` URI's query stays out of messages, and export refuses a taken staging name

**Status:** Accepted
**Date:** 2026-12-10
**Refines:** [ADR-0117](0117-replication-reads-the-files-sqlite-names-and-a-re-key-replaces-the-file-a-link-leads-to.md),
decision 8: "The URI refusal shows the URI only up to its query or fragment". The same cut now applies to the factory's
refusals, the schema check, the network-filesystem guard and its log-sink lines, the file-access refusals, and the
`StorePath` of four exception types. The rest of ADR-0117 stands.
**Builds on:** [ADR-0097](0097-the-replication-base-reads-through-sqlites-own-file-layer.md) (a `file:` URI is refused
where Metatron names files from the data source), [ADR-0039](0039-cli-error-taxonomy.md) and
[ADR-0093](0093-the-inspector-opens-read-only-only.md) (each CLI outcome has a documented exit code). Ships in
Metatron 0.62.0.

## Context

A SQLite `file:` URI data source can carry a key in its query (`key=`, `hexkey=`, SQLite3MultipleCiphers URI
parameters). Up to 0.61.0, two faults followed from it, and one more sat in the inspector's export.

- **The query reached messages, log lines and `StorePath` (#67377).** ADR-0117 cut the URI only in the URI refusal.
  The factory's open refusals, the schema check, the network-filesystem guard's refusals and its two `ILogSink`
  warnings, the file-access refusals, and the four exceptions with a `StorePath` printed the data source whole. The
  proving class showed the marker in each of them at the base (R08 to R18, R22).
- **SQLite's own text repeated the query.** SQLite reads a `file://` authority up to the next `/` and refuses any
  authority but an empty one or `localhost` with "invalid uri authority: ...". Written before a Windows backslash path
  or a bare file name, `file://` puts the query in the authority. The factory rethrew that `SqliteException`
  unchanged. The result review measured it at the base and at the fix's first head alike: `file://log-a.db?note=<marker>`
  gave `SQLite Error 1: 'invalid uri authority: log-a.db?note=<marker>'`. On the Mac the R24 proof, run without the
  cure, failed with the same `SqliteException`.
- **`ArchiveSegment` built the archive's name from the URI.** `SegmentArchive.PathFor` takes the data source as it is
  (`SqliteMaintenance.cs:389`), so the query could reach the archive's file name, `ArchiveResult.Path` and the messages
  that name the file. At the base, R19 got `IOException` with the marker.
- **Export deleted a file it did not create (#64309).** A staged `metatron export --output FILE` ran
  `File.Delete(FILE.partial)` before it created its staging file (base `ExportVerb.cs:249`). Exporting to
  `report.ndjson` destroyed a saved `report.ndjson.partial`, and two exports to one output on Linux or macOS could
  unlink each other's staging file. The result review measured, at the base: a file, a dangling link, a hard link and
  an other-case name at `FILE.partial` were deleted and the export exited 0; a folder and a read-only file gave exit 2.
- **A refusal advised removing a file that may be the database.** When the tool could not read the file identity of
  `FILE.partial`, its refusal said "If ... is left from an interrupted export, remove it" (base `ExportVerb.cs:166`).

## Decision

1. **One shown form.** `FileNamedDataSource.ForMessage` (`FileNamedDataSource.cs:42-55`) returns a data source that
   starts with `file:`, in any letter case, up to its first `?` or `#`, followed by `?...`. It returns any other data
   source whole, and null as null. Its output is its own shown form.
2. **Metatron.Sqlite names a URI store's data source through it.** The factory computes `DataSourceForMessage` once
   (`SqliteConnectionFactory.cs:51-52`, `:140`), and its refusals read it (`:164`, `:187`, `:380`, `:391`, `:414`,
   `:473`, `:476`, `:780`), as does the schema check (`SqliteEventStore.Schema.cs:207`). The network-filesystem guard
   cuts once (`NetworkFilesystem.cs:77`) for its two refusals and its two log-sink warnings (`:96`, `:107`, `:118`,
   `:133`). `FileAccessFailure` cuts inside its two message builders (`FileAccessFailure.cs:53`, `:85`).
   `StoreReadOnlyException`, `StoreSchemaVersionException`, `StoreKeyMissingException` and
   `StoreChainMismatchException` cut inside their constructors, for the message and for `StorePath`
   (`StoreReadOnlyException.cs:19`, `:23`; `StoreSchemaVersionException.cs:25`, `:27`; `StoreKeyMissingException.cs:21`,
   `:27`; `StoreChainMismatchException.cs:21-41`). `StoreKeyPolicy.ExistingOnly` stores the cut form
   (`StoreKeyPolicy.cs:21`). `SqliteConnectionFactory.DataSource` still returns the data source as the options give it
   (`:46-49`).
3. **`StorePath` holds the shown form.** Telemetry and structured exception loggers capture public properties, so key
   material must not sit in one. The property's name says path, and a query is not part of a path. A plain path is
   unchanged. No public signature changes.
4. **A `file://` authority SQLite refuses is refused first.** The factory's constructor calls
   `RefuseAFileUriAuthority` (`SqliteConnectionFactory.cs:196`, `:761-789`). A data source that starts with the
   lower-case `file://` and whose authority, up to the next `/`, is neither empty nor exactly `localhost` throws
   `ArgumentException` with `ParamName` `options`. The text shows the data source through `DataSourceForMessage` and
   says to write `file:/var/lib/app/ledger.db`, `file:///C:/data/ledger.db`, or the plain path. Microsoft.Data.Sqlite
   hands SQLite a URI only when the data source starts with the lower-case scheme, so only that spelling is checked.
5. **`ArchiveSegment` refuses a URI.** After `ThrowIfReadOnly` (`SqliteMaintenance.cs:371`), it calls the shared
   `FileNamedDataSource.RefuseUri` (`:375-376`) before it builds any path. On a writable store whose data source is a
   `file:` URI, other than an in-memory one (`FileNamedDataSource.cs:29`), it throws `ArgumentException` with
   `ParamName` `DataSource`. A read-only store throws `StoreReadOnlyException` first.
6. **Export creates `FILE.partial` only where nothing is.** The staging name stays `<output>.partial`
   (`ExportVerb.cs:20`, `StagingPath` `:257`). The database guard checks the output and that name first (`:99-122`).
   `CreateStagingFile` (`:264-289`) refuses a link or a folder at the name (`:268-269`), so a link is not followed,
   dangling or not. It then opens the name with `FileMode.CreateNew` and `FileShare.None` (`:270`). That call decides:
   the operating system refuses to create a name that exists, which `DurableFileSystem.IsNameTaken` reads
   (`DurableFileSystem.cs:239-242`: HResult 0x80070050 or 0x800700B7 on Windows, errno `EEXIST` elsewhere). A taken
   name throws `StagingNameTaken` (`ExportVerb.cs:294-299`), exit 1 (`ExitCode.UsageError`), the code the CLI already
   gives an output it will not touch. The create sits before the `try` (`:206`), so a refused create deletes nothing.
   A failure inside the `try` runs `RemoveStagingFile` (`:231`, `:239`), which deletes the staging name with
   `FileCleanup.TryDelete` and leaves `FILE` as it was. When that delete fails, because another program has the file
   open, `FILE.partial` stays, and a line on stderr names it, says it holds decoded plaintext when the store is
   encrypted, and says to delete it (`:246-254`). The failure is then reported as before. A link, device or pipe output is written directly and does not read the staging name (`:104-106`).
7. **The refusals keep the user's file first.** `StagingNameTaken` names the file, says nothing was written, and says:
   if the file is yours, keep it, move it aside or choose another `--output`; if an interrupted export left it and no
   other export to that output is running, remove it and run the export again. The staged `CannotTell` refusal
   (`:163-165`) says the file is as it was and to choose another `--output` name, with no advice to remove it.

## Consequences

- New refusals. The `SqliteConnectionFactory` constructor throws `ArgumentException` for a `file://` authority that is
  neither empty nor `localhost`; up to 0.61.0 the open threw SQLite's `SqliteException`. `ArchiveSegment` throws
  `ArgumentException` on a writable `file:` URI store, other than an in-memory one. `metatron export` exits 1 when
  anything is at `FILE.partial` for a new or ordinary `FILE`; up to 0.61.0 it deleted a file or link there and exited
  0, or exited 2 for a folder and, on Windows, for a read-only file or one another process held open.
- Message texts and the four `StorePath` values change for a `file:` URI data source that holds `?` or `#`. Code that
  compared `StorePath` with its own data source compares with the shown form instead.
- A killed export leaves `FILE.partial`. When the store is encrypted, it holds decoded plaintext. The README
  (`README.md:690-695`), the help (`Program.cs:45-48`) and the adoption spec say so. The next export to that output
  refuses and names it, so at most one leftover exists per output.
- `StorePath`'s value and the new refusals change public behaviour, so this ships as a minor, 0.62.0. No public
  signature changes, and the public API fixtures do not move.
- Rejected: a fresh random staging name per export, as `ArchiveSegment` uses. A killed run would leave a plaintext copy
  under a name the documentation cannot give, one per run, and the database guard reads the fixed name. The fixed name
  keeps the guard live, keeps the documented name, and the second of two exports to one output refuses.
- Rejected: deleting a leftover first, the 0.61.0 behaviour. It deleted the user's own file.
- Rejected: catching SQLite's "invalid uri authority" at the open and translating it. The raw text stays in the inner
  exception, so `ToString` and loggers still show the query.
- Rejected: wrapping `ArchiveSegment`'s `IOException`. Its message and inner exception carry the full path.
- Rejected: the cut on roads that refuse a `file:` URI before any message (re-key, restore, raw-key migration,
  `DatabaseFileLocation`). It would guard nothing that can happen.
- Rejected: deleting or publishing the staging file by handle. No portable .NET API does it; Windows'
  `FileDispositionInfo` and Linux's `O_TMPFILE` are each one platform.
- Open: on Linux and macOS, .NET's `FileStream` creates the entry (`O_CREAT|O_EXCL`) and then takes `flock`. If another
  process locks the new `FILE.partial` in between, the constructor throws after the entry exists, and the export exits
  2 and leaves an empty `FILE.partial` (`ExportVerb.cs:257`). The next export exits 1 and names it. No program on the
  owner's machines is known to do this. The same shape sits at `SqliteMaintenance.cs:471`, `ReplicaRestore.cs:152` and
  `FileSystemReplicationSink.cs:56`.
- Open: the cleanup and the publish go by name (`FileCleanup.cs:15-16`, `ExportVerb.cs:223-225`). An entry that
  replaces the staging file during an export is deleted when the export then fails, and two concurrent exports to `X`
  and `X.partial` can publish or delete each other's bytes. Both need two live exports on one name.
- Open: the network probe's detail copies a .NET exception message (`NetworkFilesystem.cs:253`). On Windows, a data
  source over 32,767 characters makes that message hold the path, query included, in the log-sink line or the strict
  refusal.
- Open: `RefuseUri` exempts an in-memory URI, so `ArchiveSegment` still names the archive from a `file::memory:` data
  source and its query (`SqliteMaintenance.cs:389`). It needs a key in the query of an in-memory data source.
- Open: the network guard runs `Path.GetFullPath` on the URI's spelling (`NetworkFilesystem.cs:157`). On Linux and
  macOS that spelling is a relative path, so a `file:` URI to a database on a network mount is probed on the working
  folder's filesystem.
- Open: Metatron does not rewrite SQLite's own error texts. Decision 4 removes the one case the review measured to
  repeat the query.
