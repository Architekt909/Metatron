# Backing up a Metatron database with Litestream (external backup; ADR-0020)

> **Two replication stories, and they're complementary - pick by need:**
> - **Built-in durable replication (ADR-0029).** Metatron *does* ship continuous physical replication +
>   restore-on-boot: a background pump ships the encrypted `-wal` bytes to an `IDurableReplicationSink`, and
>   `RestoreFromArchive` rebuilds the store on a fresh machine and fail-closed-verifies the chain. It is
>   built for **ephemeral cloud compute** (wiped local disk → durable share). The WHAT/HOW is
>   [metatron-replication.md](specs/metatron-replication.md); the WHY is
>   [ADR-0029](adr/0029-durable-physical-replication.md).
> - **External backup with Litestream (this page) - UNENCRYPTED databases only.** For continuous backup to
>   S3/GCS/Azure/file with **point-in-time recovery** of an *unencrypted* Metatron database, its WAL-mode
>   SQLite file is a standard SQLite database, so [Litestream](https://litestream.io) (LTX point-in-time
>   format since v0.5) operates on it like any other - **no Metatron code involved.** It **cannot** back up an
>   *encrypted* database - see the boundary below. This is the ADR-0020 "document, don't build" answer for
>   off-box backup; it stands alongside the built-in path rather than replacing it.

## ⚠️ Encryption boundary - read this first

**Litestream cannot back up an *encrypted* Metatron database.** Litestream is an external tool that opens the
database file as plain SQLite to track its WAL; Metatron's encrypted file (SQLite3MultipleCiphers page-level,
ChaCha20-Poly1305 - see [security-quantum-posture.md](security-quantum-posture.md)) is unreadable to it, and it
fails with `file is not a database` (`SQLITE_NOTADB`). **Verified on real Litestream v0.5.12, Linux + macOS
(2026-06-23).**

| Your database | Off-box backup to use |
| --- | --- |
| **Encrypted at rest** (the default - a `Password` is set) | **Built-in durable replication** (ADR-0029, above) - Metatron ships the encrypted bytes itself. **Not Litestream.** |
| **Unencrypted** (`AllowUnencryptedAtRest`) | **Litestream** (this page) or the built-in path - either works. |

The built-in path (ADR-0029) replicates the encrypted file fine because it is Metatron's own code holding the
key; Litestream has no cipher support, so it is for unencrypted databases only. The WHY of this page is
[ADR-0020](adr/0020-backup-document-dont-build.md), with its encryption boundary corrected in
[ADR-0078](adr/0078-litestream-is-unencrypted-only.md).

## The recipe (unencrypted database)

```sh
# continuous replication of an UNENCRYPTED Metatron database (local disk target shown; s3://bucket/path
# etc. work the same). An ENCRYPTED database is unreadable to Litestream - see the boundary above.
litestream replicate /path/to/metatron.db file:///backups/metatron-replica

# disaster recovery: restore the newest generation to a fresh file
litestream restore -o /path/to/restored.db file:///backups/metatron-replica
```

The restored file is a complete Metatron database: open it with the same key providers, run
`VerifyIntegrity()` (the ADR-0017 keyed chain survives replication byte-for-byte - it hashes stored
bytes), and replay to head. In production use a `litestream.yml` config + the service/daemon mode per
Litestream's docs.

## The one genuine subtlety: checkpointing (`Reclaim`)

Litestream works by holding **a long-running read transaction over the WAL specifically to prevent
any other process from checkpointing and restarting the WAL file**; it copies new WAL pages to its
shadow staging area and **performs the checkpoints itself** (this is its documented design - see
litestream.io "How it works"). Consequences for Metatron:

- Normal operation needs nothing from you: appends, reads, snapshots, checkpoint-store writes all
  ride WAL as usual; Litestream checkpoints on its own schedule.
- **`Maintenance.Reclaim()`** runs `PRAGMA main.wal_checkpoint(TRUNCATE)`, `VACUUM`, then
  `PRAGMA main.wal_checkpoint(TRUNCATE)` again, and returns only when the last checkpoint reset the WAL.
  While Litestream's reader holds the WAL, a TRUNCATE checkpoint cannot reset it (standard SQLite
  semantics: a checkpoint can't truncate past an open reader), so `Reclaim` throws
  `StoreBusyException`; `SqliteDatabaseOptions.BusyTimeoutMs` sets how long each checkpoint waits.
  **Run `Reclaim` with Litestream stopped**, then restart replication (Litestream will snapshot the
  new generation).

## Boundary statement (the recorded answers)

| Need | Answer |
| --- | --- |
| Durable replication + restore-on-boot for ephemeral compute (wiped local disk) | **Built-in** - `IDurableReplicationSink` + `RestoreFromArchive` (ADR-0029 - Metatron ships this) |
| Continuous off-box backup / point-in-time restore of an **unencrypted** DB | **Litestream** (this page - external tool, no Metatron code; **cannot read an encrypted DB**) |
| Continuous off-box backup of an **encrypted** DB | **Built-in durable replication** (ADR-0029) - Litestream can't; see the encryption boundary above |
| Semantic cold export of a sequence range | **`ArchiveSegment`** (ADR-0007 - Metatron's own primitive) |
| Multi-writer / multi-machine *sync* | **Out of scope** (ADR-0001 stands; this doc is the reasoned "not Metatron's job") |

## Verification - what was verified (honest record)

- **Scripted verification (the ADR's loop)**: `scripts/verify-litestream.ps1` / `.sh` drives an
  env-gated integration test (`LitestreamInteropTests`) end to end: append under load →
  `litestream replicate` to a local file replica → poll → `litestream restore` → `VerifyIntegrity()`
  passes and replay-to-head reproduces the exact state, on an **unencrypted** database with a
  **keyed chain**. Entirely local (file replica - no cloud account needed).
- **Executed on real Litestream (2026-06-23)**: run on Linux/x64 and macOS/arm64 with Litestream
  **v0.5.12** - both green (see the results table). This run is also what established the encryption
  boundary above: the original attempt on an *encrypted* database failed with `SQLITE_NOTADB`, which
  is why this page and the test now scope Litestream to unencrypted databases (ADR-0078).
- **Windows**: not an officially supported Litestream platform (binaries exist, explicitly
  at-your-own-risk; Linux and macOS are the supported targets).
- **Pinned target**: the Litestream **v0.5.x** line (v0.5 is the LTX/point-in-time generation -
  older v0.3 docs describe a different restore model).

| Date | OS | Litestream version | Result |
| --- | --- | --- | --- |
| 2026-06-23 | Linux/x64 (Debian 13) | v0.5.12 | ✅ PASS (unencrypted) - replicate → restore → VerifyIntegrity + replay-to-head |
| 2026-06-23 | macOS/arm64 (M4 Max) | v0.5.12 | ✅ PASS (unencrypted) - replicate → restore → VerifyIntegrity + replay-to-head |
