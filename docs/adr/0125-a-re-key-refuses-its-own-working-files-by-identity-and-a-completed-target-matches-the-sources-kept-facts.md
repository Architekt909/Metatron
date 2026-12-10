# ADR-0125: a re-key refuses its own working files by identity, and a completed target matches the source's kept facts

**Status:** Accepted
**Date:** 2026-12-10
**Supersedes in part:** [ADR-0120](0120-retention-keeps-each-stream-version.md), its open item at lines 91-92: "the
re-key's check of an existing distinct target compares a digest of the decoded events only
(`SqliteLedgerRekey.cs:194-203`). A target that lacks the source's floor rows passes it as a completed re-key." The
check now compares every stream's version, floors included, and refuses such a target. The rest of ADR-0120 stands.
**Refines:** [ADR-0117](0117-replication-reads-the-files-sqlite-names-and-a-re-key-replaces-the-file-a-link-leads-to.md),
decision 4, line 69: before any working file is made, the re-key refused "a working-file name that is a symbolic link or
one of the request's own spellings". It now refuses a source or a target that is the same file as any of its working
names, by file identity, and still refuses a partial or a lock that is a symbolic link. Decision 7: the check for writes
the source open does not read now refuses a `-wal` or `-journal` whose file entry it cannot read.
[ADR-0075](0075-faithful-ledger-rekey.md), step 6 (lines 51-54): the re-verify compares one list of kept facts, and the
no-op for an existing distinct target, which 0.39.0 added beside the in-place no-op of lines 60-61, reads the same list.
The rest of ADR-0075 and ADR-0117 stands.

## Context

`SqliteEventStore.RekeyAsync` builds the re-keyed ledger in working files beside the target, then swaps it in. Up to
0.59.1, two faults lost data or reported a false success, and one check could take a sidecar that holds writes for an
absent one.

- **A source at one of the re-key's own names (R5-013).** The re-key deletes or creates files beside the target: a
  `.rekey.partial` with its `-wal`, `-shm` and `-journal`, a stale `.rekey.bak` it sweeps at start, the `.rekey.lock`,
  and, after the swap, the target's own `-wal`, `-shm` and `-journal`. It refused a source only when the source's full
  path matched the partial's or the lock's name as text. A source at `<target>.rekey.bak` was swept, the source open
  then made an empty ledger at that name, and the call returned `Performed = true` with 0 events. A source whose name
  was the lock's in another case, on a filesystem that folds case, was truncated by the lock's create. A source at the
  target's `-wal` or `-shm` was deleted after the swap.
- **An existing target that holds less than the source (R5-012).** Since 0.39.0 a distinct target that already existed
  counted as a completed re-key when it opened, verified and decoded under the new keys, and its replay digest equalled
  the source's. The digest covers only the events the log still holds. After `Maintenance.TruncateBelow` removed every
  event of the source, an empty store at the target path had the same digest, and the call returned
  `Performed = false`. An operator who then retires the source loses its snapshots and its sequence high-water, and the
  target issues sequence 1 again. A target that lacked the source's stream floors (ADR-0120) passed the same way, so
  after the cut-over the target accepted an append that the source refused.
- **Two tests for one question.** The build's re-verify compared the replay digest and four facts: schema version,
  sequence high-water, head sequence and event count. The existing-target check compared the digest alone. R5-012 is
  the gap between the two.
- **A sidecar entry that cannot be read.** `DatabaseFileLocation.RefuseUnreadWrites`, which `RekeyAsync` and
  `MigrateToRawKeyAsync` run before they write, read a sidecar's presence with `FileInfo.Exists`. That returns false
  when the entry's metadata cannot be read, so a `-wal` that holds writes the source open does not read was taken for
  an absent one.

## Decision

1. **One list of the re-key's working names.** `RekeyPaths.Leftovers` lists, beside each leftover base, the partial,
   its `-wal`, `-shm` and `-journal`, then the stale backup: 5 names per base. The leftover bases are the real target
   file and the target as spelled, when that is another string. `RekeyPaths.WorkingFiles` adds the target's own
   `-wal`, `-shm` and `-journal`, named after the spelling SQLite opens it by, then the lock. That is 14 names, or 9
   when the target as spelled is its real file (`SqliteLedgerRekey.cs:56-66`). The start sweep deletes `Leftovers`
   (`:266-267`). The sidecars that `CompleteSwap` clears after the swap (`:739-741`) are in `WorkingFiles`. One member,
   `DatabaseFiles`, lists a database file and its three sidecars (`:964-966`).
2. **The working names are compared by file identity, not by spelling.** `RefuseWorkingFileClash` (`:499-551`) runs
   after the network-filesystem check and the unread-writes check, and before the first write (`:212`). It compares
   each name of `WorkingFiles` with the source's real file and with the target's real file through
   `FileIdentity.Compare`, which answers same, different or cannot tell:
   - Same: `InvalidOperationException`, "RekeyAsync cannot use the {source or target} '{spelling}': it is the same file
     as '{working name}', a file the re-key of '{target}' deletes or creates. Nothing was changed."
   - Cannot tell: `InvalidOperationException`, "RekeyAsync cannot tell whether '{working name}' is the same file as the
     {source or target} '{spelling}' ... Nothing was changed." The run cannot prove the name is not the ledger, so it
     refuses. For a working file of the re-key, the message says to move it out of the folder or let this account read
     it. For the target's own `-wal`, `-shm` or `-journal`, which can hold the ledger's committed writes (in place, the
     source's), it says not to move or delete it, but to open that ledger once under its current keys and dispose the
     store, so SQLite folds those writes into the database and removes the file, then to run `RekeyAsync` again.
   - No identity at all: where the source's own file shows no identity (its entry cannot be read, or the volume
     reports no file id), no entry has one to compare, and a refusal would stop every re-key there. The names are then
     compared by full path, case folded, with the source's and the target's real file and spelling (`SameSpelling`, `:553-558`),
     and an in-place re-key spelled as the source runs, as it did in 0.59.1.
   - Different: the check goes on. A name with no entry is different, so only a name that exists can refuse.
   A case variant, a link, a hard link, or macOS's `/var` for `/private/var` is caught wherever the filesystem makes
   the two names one file. The partial and the lock are still refused when they are symbolic links, now in the words
   "it is a symbolic link". The check writes nothing. It runs after the missing-source guard (`:153-157`), so a
   missing source is still reported as missing.
3. **A sidecar entry that cannot be read is refused, never read as absent.** `RefuseUnreadWrites` reads each `-wal` and
   `-journal` entry with the same `readEntry` as the identity compare (`DatabaseFileLocation.cs:64`). A missing entry
   goes on. An unreadable one throws `InvalidOperationException`: "{operation} cannot read the file entry of
   '{sidecar}', so it cannot tell whether it holds writes '{data source}' does not read. Nothing was changed." A
   present sidecar whose length cannot then be read is refused in the same words, with the I/O error as the inner
   exception (`:91-103`). Where the database's own entry cannot be read either, no entry can be, and the sidecar's
   presence is read by its name (`File.Exists`), as before. A sidecar of length 0 goes on; any other goes to the identity compare, as before.
   `MigrateToRawKeyAsync` runs the same member (`SqliteRawKeyMigration.cs:100`), so it refuses the same way.
4. **One list of kept facts.** `LedgerContents` is what one store holds, read under its own keys: the replay digest,
   the count of events it decoded, a digest of its stream versions, and the fidelity facts (`SqliteLedgerRekey.cs:978-1001`).
   `DifferencesFrom` walks one table, `KeptFacts`, in this order: events (the replay digest), stream versions, schema
   version, sequence high-water, head sequence and event count. It returns the names of the facts that differ. The two
   digests are compared in fixed time.
   - The stream-versions digest is a SHA-256 over every stream id that has an event or a floor row, in stream-id order,
     each followed by its version (`:869-890`). The ids come from `SELECT stream_id FROM events UNION SELECT stream_id
     FROM stream_floors ORDER BY stream_id`. The version comes from `SqliteEventStore.ReadStreamVersion`, now
     `internal`, so the re-key and the append path read a version by one rule: the larger of the stream's last sequence
     and its floor (ADR-0120, decision 1).
5. **The existing-target check and the build's re-verify read that one list.** An existing distinct target is probed
   under the new keys first, then the source under the current keys, as before (`:223-253`). Both probes open their
   store writable, so they can bring its schema up to this release's, and a zero-byte file at the target path becomes
   an empty store.
   - When the target cannot be opened, verified or decoded in every row under the new keys, the old words stay: "its
     contents differ from the source. Refusing to overwrite it: it may hold events the source lacks, or the new keys may
     not open it."
   - When the target opens and the source cannot be opened, verified or decoded under the current keys, the refusal
     names the source: "... but the source '{source}' could not be opened, verified or fully read under the supplied
     current keys, so the two cannot be compared. Neither file was replaced." It says which keys to check.
   - When both open and `DifferencesFrom` finds nothing, the call returns `Performed = false`.
   - Otherwise it throws `InvalidOperationException`: "RekeyAsync target '{target}' already exists and is not a
     completed re-key of THIS source under the new keys: it differs from the source in {names}. Refusing to overwrite
     it. Choose a fresh target path."
   The re-verify of the built copy throws `LedgerRekeyAbortedException` (`TargetVerificationFailed`) with the same
   names, and adds "decoded event count" when the copy did not decode every row (`:408-415`). A
   `StoreSchemaVersionException` still leaves a probe (`:816`), so a source at a newer schema is named as such.
6. **The `Performed` doc names the six facts and what they leave out.** False for a distinct target that "verifies
   under the new keys, and matches the source in six facts: the replayed events, stream versions, schema version,
   sequence high-water, head sequence and event count", and it says that snapshots, checkpoints, the tombstones of
   shredded streams and idempotency keys are not compared (`SqliteRekeyResult.cs:14-19`). `Performed = false` proves
   that the target holds the kept facts. It does not prove that the target holds anything else the source holds, so
   it is not by itself a reason to retire the source.

## Consequences

- Each new refusal replaces a data loss or a false success. A source at a working name keeps its events and the call
  throws. A target that lacks the source's high-water or floors is refused instead of reported done. A sidecar entry
  that cannot be read stops the call instead of being skipped. Every new refusal is an `InvalidOperationException`.
  The refusals of the path checks (a working name, an unreadable entry) come before the re-key writes anything. The
  refusal of an existing target comes after the two probes, which open both stores writable (decision 5). No
  `RekeyAbortReason` is added, no public member changes and the stored format does not change, so this ships as a
  patch.
- A completed re-key run again is still a no-op, in place and to a distinct target, and so is the completed re-key of
  a never-appended source: the build keeps every fact of the list equal.
- A second re-key while one runs still gets "A re-key is already in progress". A held lock reads as present with a
  file id (measured on Windows for 0.59.1), so the clash check passes it, and the lock's create refuses (`:956-961`).
- Where the source shows a file identity but a working file's cannot be read, that working file now stops the
  re-key: a leftover of a crashed run until it is moved, and a sidecar of the target until a clean close of that
  ledger removes it. Before, a leftover was swept unchecked. Where no entry shows an identity, the re-key compares
  spellings and runs (decision 2).
- Every existing-target probe and every build read the stream versions, with one statement per stream. The result
  review timed one re-run over 2,000 streams on Windows 11: 377 ms, against 302 ms at the base, one run each. This
  change is not about speed.
- Other ADRs whose sentences this changes:
  - [ADR-0120](0120-retention-keeps-each-stream-version.md) lines 91-92: the open item is closed by decisions 4 and 5.
  - [ADR-0117](0117-replication-reads-the-files-sqlite-names-and-a-re-key-replaces-the-file-a-link-leads-to.md)
    decision 4, line 69: the refusal of a working name is decision 2 here. Decision 7: an unreadable entry is refused,
    decision 3 here.
  - [ADR-0075](0075-faithful-ledger-rekey.md) step 6, lines 51-54: the re-verify compares the list of decision 4 and
    names what differs.
- Rejected: comparing spellings, even resolved ones. A case variant, a hard link or a link reaches the same file under
  another string, and the macOS temp folder `/var` is a link to `/private/var`.
- Rejected: comparing the head-anchor row. The build re-chains the copy (ADR-0075, step 5), which writes the row under
  the new chain key, while an empty log holds no row until a write makes one. The completed re-key of a never-appended
  source would then be refused. The sequence high-water already separates every state the row would.
- Rejected: comparing snapshots and checkpoints. A consumer that moved to the target saves both there, so a re-run of a
  completed re-key would be refused. And a source truncated through the numeric `TruncateBelow` overload may hold no
  snapshot at all.
- Rejected: rebuilding an existing target that differs, in place of refusing it. It may hold events the source lacks,
  and the re-key does not overwrite a database it did not prove it made.
- Rejected: one set-based query for the stream versions. It would restate `ReadStreamVersion`'s rule in a second place.
- Open: the kept facts leave out the tombstones of shredded streams, the rows of `stream_keys` with no wrapped key. The
  build keeps them (the re-wrap skips such rows, ADR-0075 step 4), but `DifferencesFrom` does not compare them. Two
  sequences reach it. After a completed distinct re-key, a shred on the source of a stream that holds no payload, then
  the same re-key again, returns `Performed = false`. And on a first attempt, a source whose only change is a shred of
  a stream never written (`ShredStreamKey` writes the tombstone all the same) matches an empty store that already sits
  at the target under the new keys. In both, the target then accepts an append to that stream, which the source
  refuses. This is below the bar for a fix: it needs a stream sealed before it was ever written, or a shred after the
  re-key, and no erased payload becomes readable, because the stream held none and the source keeps its tombstone.
- Open: the kept facts leave out the idempotency key. The replay digest does not hash `idempotency_key`
  (`:853-862`), so a target whose events equal the source's in every hashed field but carry other idempotency keys
  reads as completed. A keyed retry on that target is then not known as a duplicate. This is below the bar: only a
  ledger built outside the re-key, with the same event ids, instants and payloads, can be such a target.
- Open: snapshots and checkpoints are not compared, so another ledger, emptied by truncation at the same high-water
  with the same stream versions and placed at the target under the new keys, reads as completed. No normal use builds
  such a ledger.
- Open: a stale `.rekey.bak` survives a no-op re-run, because the no-op returns (`:248`) before the sweep (`:266`).
  Only a build before 0.39.0 wrote one.
- Open: the probe opens an existing target writable, so a zero-byte file at the target path becomes an empty store,
  and beside a never-appended source it reads as completed. The source holds no event, so nothing is lost.
