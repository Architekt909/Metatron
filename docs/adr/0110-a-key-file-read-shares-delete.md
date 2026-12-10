# ADR-0110: A key-file read shares delete, so a racing first mint on Windows returns the published key

**Status:** Accepted
**Date:** 2026-12-08
**Builds on:** [ADR-0079](0079-atomic-cross-process-key-first-mint.md) (the no-clobber publish and the loser that
converges by reading the winner's key), [ADR-0100](0100-a-key-lookup-that-never-mints.md) (the lookup's refusals).

## Context

ADR-0079 lets racing first mints of one key name converge: one process publishes its key file, and every other reads
the published file. On Windows the read could fail instead. `File.ReadAllBytes` opens a file sharing read only, so it
fails with a sharing violation while any other handle on the file holds delete access.

The lead measured this with a load program: 8 racers of `GetOrCreateKey("k")` per round, six processes of 1,500 rounds
each. Reading with read sharing only, 14 and 17 rounds of 9,000 failed, each with an `IOException` at
`UnprotectedFileKeyProvider.cs:125`. Adding delete to the share mode gave 0. Adding write without delete gave 10. So the
handle the losing reader meets holds delete access. That it is the winner's rename (`File.Move`) is inferred, not
measured.

The DPAPI provider and the read-only lookup read key files the same way.

## Decision

- Every read of a key file goes through one member, `KeyMaterial.ReadKeyFile`. It opens the file with
  `KeyMaterial.KeyFileShare`, which shares read and delete and never write.
- The read is unbuffered and fills an array of the file's length with `Stream.ReadExactly`, so it returns every byte or
  throws. No stream buffer holds a second copy of the key.
- The callers keep their error handling: `GetOrCreateKey` sees the same exception types as before, and the lookup keeps
  its refusals (ADR-0100).

## Consequences

- On Windows, racing first mints of one name on the unprotected-file and DPAPI providers all return the key on disk.
  The load program gives 0 failed rounds of 9,000.
- A delete or rename of a key file now succeeds while one of these reads has it open; the read returns the bytes it
  opened. So `DpapiKeyProvider.RevokeKey` succeeds beside a read of these providers' own.
- On Windows a key is never read beside a handle that can write it: write is not shared, so that read fails as before.
- Linux and macOS: the open still takes .NET's shared advisory lock, as `File.ReadAllBytes` did.
- Released as Metatron 0.55.1.
