# Spec - Metatron adoption surface (README, Quickstart, `metatron` CLI)

> The public front door. The *why* lives in [ADR-0016](../adr/0016-adoption-surface-readme-cli.md); this is the
> *what* and *how*. None of it changes how the library packages behave at runtime.

## Deliverables

1. **`README.md`**: one positioning sentence, a short quickstart (append, replay, time-travel), a map of the four
   packages, the capability list, and links into `/docs`. The docs stay the source of truth: the README links to
   them and does not copy them.
2. **`samples/Quickstart`**: one runnable program against a real encrypted SQLite file. It covers append (including
   an expected-version append), a projection fold, ephemeral time-travel, snapshot save and restore, a projection
   that keeps itself current through the notifier and the catch-up pump, and an NDJSON trace round-trip. It also
   shows the consumer's side of the contract: wiring an `IClock` and an `IIdGenerator` where the application is
   composed. It is in `Metatron.slnx`, on the strict build profile and not packable, so every build compiles it.
   `scripts/run-samples.*` runs it with the numbered samples.
3. **`Metatron.Tool`**: the fourth package, a .NET tool whose command is `metatron` (`ToolCommandName`).

## The CLI

`metatron` is a read-only inspector with four verbs. Run `metatron --help` for the full usage text.

| Verb | Does | Exit codes |
| --- | --- | --- |
| `inspect <db>` | Lists events, with a payload preview and the causality ids when present. Options: `--last N`, `--from SEQ`, `--limit N` (default 50), `--stream ID`. `--last` counts back from the newest event (of one stream, with `--stream`) and is refused beside `--from` or `--limit`. | the open codes below; `8` for a damaged row, named by sequence |
| `stats <db>` | The database's page footprint (`page_count × page_size`), the event count, the retained sequence range, and each stream's stored payload size. | the open codes; `8` for a NULL `stream_id` |
| `export <db>` | The full NDJSON trace (the ADR-0002 line format, through `NdjsonEventFormat`), streamed one row at a time to stdout or to `--output FILE`. See [Export](#export) below. | `1` an output that is a folder, the database or one of its sidecar files, or a staged output whose `.partial` name is already taken; `2` a refused plaintext export, or an output that cannot be written; `8` a damaged row; and the open codes |
| `verify <db>` | Structural integrity. See [Verify](#verify) below. | `0` pass; `3` problems; `7` no hash chain; `9` the chain appears keyed and no chain key was given; and the open codes |

**Options are per verb.** Each verb accepts only the options it reads. These are usage errors (exit 1): an option
that belongs to another verb (`Option '--stream' does not apply to 'export'`), an option given twice, an empty or
whitespace-only value, and a pair where one option would override or ignore the other (`--password` with
`--password-env`; `--last` with `--from` or `--limit`; `verify --head` with `--allow-legacy`).

**Exit codes** ([ADR-0039](../adr/0039-cli-error-taxonomy.md)). Each failure has its own code, so a script can
branch on why a run failed:

| Code | Meaning |
| --- | --- |
| `0` | ok |
| `1` | usage error: a bad verb or option, an export `--output` that is a folder, the database or one of its sidecar files, or an `--output` the tool cannot tell from the database |
| `2` | failure: a file that is locked or cannot be read or written, a refused plaintext export, or an unexpected error |
| `3` | `verify` found integrity problems. With `--chain-key-env`, this includes a chain or anchor that does not recompute under the key: the log was changed, or the key is not the writer's (ADR-0095) |
| `4` | database file not found |
| `5` | cannot open: the database is encrypted and the key is missing or wrong (pass `--password-env` or `--password`) |
| `6` | not a Metatron database: a folder, a text file, an empty file, not SQLite, or without an `events` table that has Metatron's columns. The tool checks this once, at open, so no verb prints anything first. |
| `7` | `verify` cannot run: the database has no tamper-evident hash chain (pass `--allow-legacy` to inspect it anyway). With a chain key given, a log whose events table has a chain column but whose rows carry no chain hash is `3` instead; a schema with no chain column stays `7` |
| `8` | the database is corrupt: a stored page or an event row is damaged (restore from a backup or a replica) |
| `9` | `verify` cannot run: the chain appears keyed and no chain key was given (pass the writer's key with `--chain-key-env`; ADR-0095) |

How the tool tells the open failures apart:

- It never shows SQLite's raw "file is not a database" text. It decides between `5` and `6` from the file's own
  bytes: a cleartext SQLite header means a corrupt real database; a file smaller than the 100-byte SQLite header is
  foreign; a file whose first 4 KB are text (strict UTF-8, no NUL, no control characters but tab, line feed,
  vertical tab, form feed, carriage return and escape) is foreign; anything else is most likely encrypted. A folder
  is `6`, named as a folder.
- The database path may stand anywhere among a verb's options. `metatron --version` (or `-v`) prints the version.
- A file whose bytes cannot be read (locked by another process, or permission denied) is exit `2`, which says so. It
  is never guessed to be encrypted.
- A database opened without a key is read through SQLite's own operating-system layer (`win32`, or `unix` on every
  other system), which reports a failed read as an I/O error; SQLite3MultipleCiphers' layer would pass it on as a page
  SQLite never read. A verbatim Windows path (`\\?\C:\...`, `\\?\UNC\...`) takes its ordinary spelling; one whose
  ordinary spelling names a different file (a name that ends in a dot or a space) is refused with `2`, because SQLite
  would open that other file. The layer's name, the URI encoding and this path rule are the library's own
  ([ADR-0096](../adr/0096-an-unencrypted-store-reads-through-sqlites-own-file-layer.md)), so the tool and the store
  agree. The tool reads the file itself only after its own connection is closed, so on Linux and macOS it releases no
  lock of its own. On Linux and macOS it reads through a descriptor from `open(2)`, without the `flock` .NET takes for a
  file it opens by path: on macOS that `flock` conflicts with SQLite's locks, so another program's writer holding a
  rollback-journal lock made the read fail as "being used by another process", and a writer could not commit while
  the read was open. A keyed database needs SQLite3MultipleCiphers' layer to decrypt, and a device path
  (`\\.\...`) or a verbatim path of `MAX_PATH` or more stays on it. There, before a corrupt, wrong-key or damaged-row verdict, the
  tool reads the file itself and reports a refused read as `2`; a lock released between SQLite's read and that check
  can still read as corrupt (`8`) or as a wrong key (`5`), and running the command again tells them apart.
- Other SQLite failures (a lock that a writer holds, an I/O error, a hot journal or a write-ahead log that needs
  recovery) are exit `2`, with a plain description and what to do.
- When `verify` finds both a concrete defect (`3`) and no chain (`7`), `3` wins.
- A last-resort handler turns anything unclassified into exit `2` ("internal error … please report"), with no stack
  trace.

### Export

- **Staging.** A new file, or an existing regular file (not a link), is written to `FILE.partial`, flushed to disk
  (`Flush(flushToDisk: true)`), and renamed onto `FILE` only when complete.
- **Permissions.** A replaced file keeps its permissions. On Unix its mode bits are copied to the partial file before
  any event is written; on Windows `File.Replace` carries its attributes and ACL over.
- **Direct writes.** Anything else is written directly, with no staging: a symbolic link or junction (written
  through, so the link survives), a device (`/dev/null`, `/dev/stdout`, `NUL`), a pipe or FIFO (such as `/dev/fd/N`
  from process substitution). The `Exported N event(s)` summary then goes to stderr, because the output may be stdout
  itself. The tool reads the entry's type from the operating system (`statx(2)`, else `stat(2)`, on Linux; `stat(2)`
  on macOS; `GetFileType` on Windows), because .NET 10 reports no file type beyond directory and link. The one
  exception is a Windows named pipe (`\\.\pipe\NAME`), which is taken as a pipe from its spelling rather than opened
  for its type; any other Windows device path, such as `\\.\NUL`, is asked.
- **Encrypted stores.** Exporting an encrypted store writes decoded plaintext. So it needs
  `--allow-plaintext-export`, and also `--force` to write the plaintext to stdout. This mirrors the library's
  `ArchiveSegment(allowPlaintextExport:)` guard. A plaintext store exports without either flag.
- **Refused outputs** (before any event is read):
  - a folder;
  - an output whose final name, or (when staged) `.partial` name, is the database or one of its sidecar files
    (`-wal`, `-shm`, `-journal`). The tool compares the path the operating system reaches: `realpath(3)` on Linux
    and macOS, and on Windows the final path of an open handle (`GetFinalPathNameByHandleW`, a local volume named by
    its volume GUID path). Both need the path to exist, so the deepest existing folder is resolved and the rest
    appended; a last name that is a link whose target does not exist yet is followed by hand (its reparse point on
    Windows), because a write through it creates the target. So a sidecar that does not exist yet is refused through
    any symbolic link, junction, mounted folder, subst drive, 8.3 short name or device prefix (macOS's temporary folder,
    `/var/folders/...`, is itself reached through the link `/var` → `/private/var`). The protected names are the
    database and each sidecar both beside the database path as given, where SQLite on Windows keeps them when that
    path is a link, and beside the file it resolves to, where SQLite on Linux and macOS keeps them; both are refused on
    every system. Names compare case-blind except on Linux, so on a case-sensitive APFS volume a name that differs
    from a sidecar only in case is refused too. When the output already exists, it also compares file identity
    (volume serial number and 128-bit file id on Windows, device and inode on Linux and macOS), which catches a hard
    link;
  - an output, or its `.partial` file, that the tool cannot tell from the database or its sidecar files, because a
    file identity or a file type cannot be read (a FAT or exFAT volume, a share that reports no file id, a folder this
    account cannot search). It refuses rather than risk overwriting the database;
  - an existing output this process cannot write. A direct output is opened before the first event is read;
  - a staged output whose `FILE.partial` name is already taken by a file, a folder or a link, dangling or not (exit 1).
    The export creates `FILE.partial` only where nothing is at that name, so the entry there is left as it is. An
    existing output this process cannot write is refused before this check, with exit 2.

### Verify

`verify` checks:

- that the retained range is contiguous. A gap is reported **only when the hash chain is absent**: a valid chain
  proves no row is missing, so it does not fail the benign gap an `AUTOINCREMENT` rollback leaves;
- that ids are unique. Every count, row, chain link and anchor `verify` compares is read in one read snapshot of the
  log, so a writer that appends or truncates while `verify` runs cannot make two of its reads disagree;
- that every payload the tool can decode decodes through the real codec path (an encrypted payload and a consumer's
  own codec show as their placeholders);
- the ADR-0017 chain walk and the ADR-0025 head anchor.

A damaged row (a value the store never writes) is a problem at its sequence, as the store's `VerifyIntegrity`
reports it. Every row goes through the same row reader `inspect` and `export` use, so the tool also reports a damaged
row that predates the chain, and any row of a log with no chain (with or without `--allow-legacy`).

A failed chain walk counts the rows it verified before the first mismatch. A failed chain or anchor check prints
`verify: first divergence at sequence N`, which is the store's `IntegrityReport.FirstDivergenceSequence`.

A mismatch that depends on the chain key is weighed against the rest of the chain: every link of a keyed chain is a
MAC, so a link or anchor that recomputes under a key proves it is the writer's. Without a key, a mismatch is damage
(`3`) when anything recomputes unkeyed; when nothing does, the chain appears keyed and verify cannot run (`9`). With
`--chain-key-env`, every chain or anchor mismatch is `3`. When nothing recomputes under the given key, the message
says the log was changed or the key is not the writer's, and that a check with the writer's key that fails means the
log was changed. It never calls the chain unkeyed or suggests a check without the key: `ChainHash` is public, so
someone without the key can recompute the chain unkeyed or garble it, and a key holder's check must not be steered
away from its key. The cost: a wrong key also reads as `3`. `--head` checks the anchor and the two newest links, so
it stays constant-time, weighs them the same way, and reports an anchor mismatch at an unmoved head as a MAC mismatch
at that sequence, not a sequence mismatch. A pass without a key, full or `--head`, says the chain is unkeyed.

A log with **no** tamper-evident chain (every row unchained) is exit `7`, "cannot verify", never a false `0`.
`--allow-legacy` turns that into a printed caveat. With a chain key given, a row with no chain hash fails the walk,
because a keyed store signs every row it writes, so the check fails with `3` and never advises `--allow-legacy`; a
schema with no chain column keeps `7`. A non-empty log with no head anchor over a chained head fails with `3`, in a
full verify and with `--head`, whether or not the anchor table exists, because a cut tail cannot be ruled out.

### Read-only by construction

- **The tool never constructs `SqliteEventStore`.** The store's constructor applies migrations, which would write to
  a database the user asked to inspect. The tool opens its own connection with `Mode=ReadOnly` and never retries
  read-write: a read-write open can recover a write-ahead log or roll back a hot journal, and both write to the
  evidence the inspector exists to examine. A database that needs either is refused (exit 2), with how to recover
  it. On a read-only open SQLite may still create a WAL database's `-wal` and `-shm` files beside it (the `-shm`
  holds the WAL index); the database file itself is untouched.
- **Reads only.** It issues only `SELECT` and `PRAGMA` reads and maps columns by name, so a database of any schema
  age opens. A file older than ADR-0011 reads back null causality fields. A missing file is an error, never a
  silently created empty database.
- **Payload decode mirrors the store.** The tool reads the store's own list of codec markers (`PayloadCodecMarker`).
  Codec `0` is verbatim text. Codec `1` is zstd, through `ZstdPayloadCodec`, which never produces more than
  `MaxPayloadLength` bytes and counts the real output of a large frame. Codecs `2`–`5` and the key-scoped `256` and
  `257` (ADR-0103) are encrypted and show as the placeholder `{"metatron.encrypted":true}`. Codecs `6`–`255` are a
  consumer's own `IPayloadCodec`, which the tool does not have; they show as the placeholder
  `{"metatron.custom-codec":N}`, where `N` is the codec, and are not damage. Anything else is a damaged row named by
  its sequence: a codec below `0` or above `257`, a payload that does not decode, a NULL or out-of-range column, or a
  timestamp that does not parse. `verify` reports it as a problem (3); the reading verbs exit with 8. `export --output`
  ends its summary line with the number of rows it wrote with a placeholder payload, when there are any.
- **Keys.** `--password-env VAR` is preferred, because it keeps the secret out of shell history; `--password` is a
  development convenience. How a consumer derives its SQLite password from `IKeyProvider` key bytes is the
  consumer's policy. The tool takes the result and holds it only for the connection string, like every other
  Metatron connection.
- **Arguments.** A small hand-written parser with a per-verb allow-list. Four read-only verbs do not justify a
  parser dependency.

## Packaging and wiring

- `Metatron.slnx` carries the tool, the Quickstart and every other project, so every build compiles them.
- The maintainer's publish scripts (a PowerShell and a bash version, which are not part of the public repository) pack
  and push all four packages. They pass `-p:Version`, taken from `src/Metatron/Metatron.csproj` unless a version is
  given, so the four versions stay in lockstep.
- `Metatron.Tool` packs as a tool (`PackAsTool`). The samples set `IsPackable=false`.
- The root `Directory.Build.props` puts every project on the `MetatronStrict` profile unless it opts out by name;
  the one opt-out is `Metatron.TrimConsumer`. `samples/Directory.Build.props` sets the profile for the whole samples
  folder before it imports the root props, so no sample restates the strict settings.

## Trim / AOT safety

A consumer can ship Metatron inside a **trimmed, single-file** binary: the trimmer drops code it believes is unused
to shrink the executable. The hazard with any JSON library is reflection the trimmer cannot see. Metatron keeps its
own surface visible to the trimmer:

- **The core.** `Metatron` sets `IsTrimmable` and builds clean under the trim analyzer; on the strict profile any
  unannotated reflection is a build error. Its only JSON type of its own is `EventEnvelope` (the NDJSON trace and
  replay-oracle line), serialized through a **source-generated** `JsonSerializerContext` (`MetatronJsonContext`), so
  it uses no reflection.
- **The open seam.** `EventSerializer`'s payload path resolves consumer event types at runtime from the open
  `EventKindRegistry` (ADR-0001 keeps payloads opaque), so Metatron cannot source-generate them. Those members carry
  `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]`. **The consumer makes its own payload path safe**: it
  passes `JsonSerializerOptions` whose `TypeInfoResolver` is a source-generated context that covers every kind it
  registers, then suppresses the now-justified IL2026 at its own call site.
- **The adapter.** `Metatron.Sqlite` and its native SQLite stack (`Microsoft.Data.Sqlite`, `SQLite3MC.PCLRaw.bundle`,
  `ZstdSharp`) are trim-clean and AOT-clean, proven **by execution**, not only by static analysis (ADR-0027). One
  caveat: the opt-in `VerifyReferenceTrimCompatibility` flag emits `IL2125` for those third-party assemblies, because
  they do not carry the `IsTrimmable` metadata. That is a missing attestation in code Metatron does not own, not a
  trim defect; the running trimmed and AOT binaries prove the surface Metatron uses is safe. The check walks every
  transitive reference, so turning it on would force a consumer to add `NoWarn IL2125`. It therefore stays off (its
  default), and the executed proof is the real check.

`tests/Metatron.TrimConsumer` is that proof: a real consumer that follows this pattern on an encrypted store.
`scripts/verify-trim.*` publishes it **trimmed and single-file**, and `scripts/verify-aot.*` publishes it as
**NativeAOT**. Each then runs it: append, replay, `VerifyIntegrity`, decrypt after a restart, an unknown-kind
round-trip and a crypto-shred. The run must show no `IL2xxx` or `IL3xxx` warning and no missing type or library at
runtime. Both shapes are verified on win-x64, linux-x64 and osx-arm64, and the native SQLite3MultipleCiphers library
loads under NativeAOT on each. The project is in `Metatron.slnx`, so every build compiles it; the trimmed and AOT
publishes are slow, deliberate runs, not steps of the commit or push gate. NativeAOT publishing needs a C/C++
toolchain on the machine that builds (Visual Studio C++ tools on Windows; `clang` and `zlib1g-dev` on Linux; the Xcode
command-line tools on macOS). That is a build prerequisite for the consumer, not a runtime dependency of Metatron.

`tests/Metatron.ForkRepro` is the separate worker process that `CrossProcessChainTests` builds by path and launches
three times against one encrypted WAL file: only separate OS processes race SQLite's write lock (ADR-0017). It is in
`Metatron.slnx` and on the `MetatronStrict` profile, so every build compiles it to the same bar as the test that
drives it.

## Tests

`MetatronToolTests` (integration tier) drives the tool in-process, through `Program.Run`, against a real encrypted
database. It covers every verb; zstd payload decode on `export` and `inspect`; `verify` passing, then failing with
exit 3 after a raw-SQL delete punches a hole mid-log; and the distinct open failures (ADR-0039): a missing file
exits 4, a missing or wrong key exits 5, a foreign, text or too-small file, or a folder, exits 6 without the raw
"file is not a database" text, and an unknown verb exits 1 before any I/O.

The damaged-input tests build each input inside the test from a temporary copy of a committed legacy fixture, run it
through `Program.Run`, and assert the exit code and that stderr carries no stack trace:

- `ToolDamagedInputTests`: every damaged-row shape against every verb; empty, table-less and foreign-table files;
  NULLs in the anchor and re-chain marker rows.
- `ToolOpenTests`: a hot journal is refused and left byte-for-byte alone; a locked file is reported as locked, not
  as encrypted or corrupt.
- `ToolOsLayerTests`: a keyless open runs on SQLite's own layer, where a refused read is an I/O error and never rows;
  every path shape (URI-significant characters, relative, drive-relative, UNC, verbatim, device) opens and reads the
  file it names. The readability check's reader is the library's, and `FileReadCheckTests` proves it steps over
  SQLite's lock bytes.
- `InspectorReadLockTests`: with a writer holding a rollback-journal lock, the tool, run as its own process, gives
  SQLite's verdict on a damaged or an encrypted database, and the writer then commits. `LockFreeReadTests`: a writer
  commits while the file is open for that read, and a failed open is missing, denied or an I/O error, as a
  `FileStream`'s would be.
- `ToolCommandLineTests`: per-verb options, conflicts, empty values, the last-resort handler.
- `ToolExportTests`: the output refusals and the partial-file behavior.
- `ToolVerifyTests`.
- `ToolVerifierParityTests`: the inspector's verifier and the store's `VerifyIntegrity` agree on the verdict and the
  first bad row, over the same tampered logs, keyed and unkeyed.
