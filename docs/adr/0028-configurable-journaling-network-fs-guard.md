# ADR-0028 - Metatron: configurable journaling + a network-filesystem WAL guard

**Status:** Accepted
**Date:** 2026-06-15
**Builds on:** ADR-0007 (the SQLite substrate / WAL lifecycle), ADR-0012 (the thread-safe connection model -
single gated writer + per-operation read connections), and the durability work that pinned
`SqliteDatabaseOptions.Synchronous`/`FullFsync`. First of the cloud/ephemeral-durability feature set (with
ADR-0029 replication, ADR-0030 replication health, ADR-0031 delegate key provider).
**Amended by ADR-0045** (cross-model M-41): the "detection fails open" clause is refined - the probe is now
tri-state and an opt-in `FailClosedOnNetworkProbeError` lets WAL refuse the UNCERTAIN (probe-errored) case. The
default behavior described here (fail-open on uncertainty) is unchanged.

## Context
WAL (write-ahead logging) is force-enabled on every connection today, and it is the right default on a **local
disk**: concurrent readers don't block the single writer, and an acknowledged commit is durable at
`synchronous=FULL`. But WAL is **unsafe on a network filesystem** (SMB/CIFS/NFS) - SQLite coordinates readers
and the writer through a `-shm` shared-memory file the network layer doesn't provide, so WAL over a share can
silently corrupt the database (SQLite docs: "WAL does not work over a network filesystem"). The driving case is
[internal project] running Metatron on Azure Linux App Service, whose only persistent store is an **Azure Files SMB
share**. A consumer there must be able to (a) choose a journal mode that is safe on a share, and (b) be
protected from the WAL footgun rather than discovering corruption in production.

## Decision
1. **Expose the journaling/locking/mmap knobs on `SqliteDatabaseOptions`** (all additive; WAL stays the default
   so existing callers are unchanged):
   - `JournalMode` - `Wal` (default), `Delete`, `Truncate`, `Memory`.
   - `LockingMode` - `Normal` (default), `Exclusive`.
   - `MmapSize` - optional `PRAGMA mmap_size` (`null` leaves SQLite's default).
   The pragmas are applied per opened connection in `SqliteConnectionFactory.Open()`, each from a literal-string
   helper (no interpolation of a mode into `CommandText`, keeping the dynamic-SQL analyzers satisfied);
   `mmap_size` is the one numeric value, built once in the constructor from a `long` (no injection possible).
2. **A network-filesystem WAL guard.** When `JournalMode = Wal` and the resolved `DataSource` is detected to be
   on a network filesystem, opening is **refused** with a typed, actionable `InvalidOperationException` that
   cites the SQLite rule and names the fix (`Truncate` + `Exclusive`, or the explicit opt-out). The opt-out,
   `AllowWalOnNetworkFilesystem = true`, proceeds with a **hard warning** via the `ILogSink` port if one is set
   (`LogSink`). Detection is **managed-only** (`System.IO.DriveInfo` + `Path`: a UNC path or a
   `DriveType.Network` root on Windows; the containing mount's `DriveType.Network` or a known network filesystem
   format on Unix) - cross-platform and **trim/AOT-clean with no native interop** (ADR-0027), and it **fails
   open**: any error or unrecognized filesystem is treated as local, so it never blocks a legitimate local store
   and the conservative format list never misclassifies a local filesystem.
3. **Exclusive locking implies a single connection.** In `Exclusive` locking mode SQLite holds the database lock
   on its one connection for that connection's lifetime, so a SECOND connection - even a reader - cannot open
   the file. The event store therefore routes its reads through the **gated writer connection** (the same
   single-connection path it already uses for `:memory:`), surfaced by an internal
   `SqliteConnectionFactory.RequiresSingleConnection`. This makes the recommended **network-share profile -
   a single long-lived writer with `Truncate` + `Exclusive`** - actually work end to end.

## Invariants / consequences kept by the tests
- **WAL remains the default**, so every existing caller's behavior is unchanged (back-compat).
- **The tamper-evident chain is byte-identical across journal modes** - it hashes the STORED bytes (ADR-0017),
  which the journal mode does not change. Proven by execution: the same events under `Wal`/`Delete`/`Truncate`/
  `Memory` produce the identical head chain hash and all verify.
- **The guard only ever ADDS safety**: detection fails open, so a detection hiccup or an exotic filesystem
  degrades to today's behavior (open WAL), never a spurious refusal of a local store.

## Executable proof
`tests/Metatron.Tests/JournalModeAndGuardTests.cs`: the journal/locking/mmap pragmas flow through to the
connection; a `Truncate` + `Exclusive` store round-trips append → read → `VerifyIntegrity`; the chain is
byte-identical across all four journal modes; the WAL-on-network guard refuses by default, opts out with a
captured `ILogSink` warning, and does NOT fire for a non-WAL mode or a local path (the network branch is forced
deterministically and cross-platform through the internal `NetworkProbeForTests` seam); and the network-format
classifier accepts `nfs`/`cifs`/`smb*`/`afpfs` while rejecting `ext4`/`xfs`/`apfs`/`ntfs`/`tmpfs`.
`samples/18-network-filesystem/` demonstrates the network-share profile round-tripping and (on Windows, via an
offline UNC path) the guard firing with its actionable message - self-verifying, clean exit.

## Consequences
- (+) Metatron can run on a **network-share substrate** (Azure Files SMB) via the `Truncate` + `Exclusive`
  profile, and the WAL footgun is now a loud, actionable refusal instead of silent corruption.
- (+) `MmapSize` gives read-heavy local consumers a throughput knob.
- (−) `Exclusive` locking serializes reads on the writer (single connection) - inherent to exclusive locking,
  and the right model for the single-long-lived-writer share profile, but not for high-concurrency local reads
  (use the default `Wal` + `Normal` there).
- (−) Network detection is a heuristic (managed `DriveInfo`); it fails open, so a consumer on an unrecognized
  network filesystem should set the profile explicitly rather than rely on the guard.

**Versioning:** additive public surface - three new `SqliteDatabaseOptions` properties + `LogSink` + two new
enums (`SqliteJournalMode`, `SqliteLockingMode`); no existing signature changes and WAL stays the default, so no
caller breaks. Ships in the **0.24.0** cloud-durability minor bump (with ADR-0029/0030/0031).
