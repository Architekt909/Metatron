# ADR-0119: a keyed store vouches only for what its chain key signed, maintenance checks a link before it signs it again, and a writable open refuses a newer schema

**Status:** Accepted
**Date:** 2026-12-09
**Supersedes in part:**
- [ADR-0116](0116-a-write-refuses-a-log-whose-head-anchor-does-not-name-its-head.md), decision 2: "A log older than
  the anchor is anchored when a store opens it, before any write (migration #8 seeding and adoption, unchanged)." It
  now holds only for a store opened without a chain key. The rest of ADR-0116 stands.
- [ADR-0025](0025-tamper-evident-head-anchor.md), its "Adoption" section: "A non-empty log opened for the first time
  under this feature (or after a re-chain that predated the anchor) seeds the anchor from its actual head at
  construction", which now holds only for a store opened without a chain key; "A database with no anchor row (...)
  skips the anchor check", which now also loses for `metatron verify` on a log whose newest row carries a chain hash
  (ADR-0116 took it away for writes); and "This keeps legacy databases valid rather than failing them." Also "A
  pre-feature database verifies exactly as before until it is reopened and adopts an anchor" (What this detects) and
  "Pre-feature rows/databases are unaffected (they verify as before, then adopt an anchor on reopen)" (Versioning).
  The rest of ADR-0025 stands.
- [ADR-0017](0017-tamper-evident-hash-chain.md), its Versioning line: "pre-existing rows predate the chain (anchored
  at adoption)". It now holds only for an unkeyed log. The rest of ADR-0017 stands.
- [ADR-0039](0039-cli-error-taxonomy.md), decision 4: "When the hash chain is entirely absent, `verify` exits `7`",
  for a check given a chain key on a schema that has a chain column. The rest of ADR-0039 stands.
- [ADR-0086](0086-batched-payload-rewrite.md), its guarantee "Every commit verifies", for a keyed log that holds a
  row with no chain hash: such a log fails verification before the call and after each commit. The rest of ADR-0086
  stands.

## Context

Four faults sat in the chain and the open up to 0.55.7. The first three let someone without the chain key make a
changed log verify.

1. **A keyed store anchored a log it had never checked.** Migration #8's hook and the constructor's fallback seeded
   a head anchor over whatever head a log had, under the opening store's chain key. Someone could delete the newest
   rows, undo migrations #8 to #13 and set `user_version` below 8. The next keyed open then re-ran migration #8 and
   anchored the shorter head, and `VerifyHead` reported Intact, `VerifyIntegrity` reported valid, and appends went on.
   `metatron verify` also passed a log with chain hashes and no `chain_head` table: exit 0, or 9 for a keyed chain
   checked without its key.
2. **Maintenance signed rows again that it had not checked.** `RewritePayload` and `TruncateBelow` recomputed every
   stored chain hash from the changed row, or from genesis, without first checking the hashes they replaced, and a
   `RewritePayloads` window did the same for each row it signed again. A row edited outside the store was signed
   under the store's key, and every check passed from then on.
3. **A row with no chain hash counted as a pre-chain row on a keyed log.** After `TruncateBelow` freed the lowest
   sequences, a row inserted below the chained rows with a NULL chain hash was counted in `PreChainCount`, and
   `VerifyIntegrity` and `metatron verify` with the key reported the log valid. A keyed log whose every chain hash
   was set to NULL could not be told from a log written before the chain existed.
4. **A writable open accepted a schema newer than its own.** A read-only open refused it (ADR-0101). A writable open
   switched the file to its own journal mode, fetched its keys, minting any that were missing, and then accepted
   writes under a schema it did not know.

## Decision

1. **At open, a store with a chain key writes no head anchor.** Both adoption roads (the migration #8 hook and the
   constructor's fallback) write only through one member, which returns when the store holds a chain key. A store
   opened without a chain key still anchors a non-empty log written before the anchor existed: inside migration #8's
   transaction, as before, or in the fallback, which now reads the head and writes the anchor in one `IMMEDIATE`
   transaction. A keyed, non-empty log with no anchor row opens; `VerifyHead` reports `NoAnchor`, a whole-log
   `VerifyIntegrity` fails, and an append, a payload rewrite or a truncation that removes events throws
   `StoreChainMismatchException`. A new keyed log is empty, so its first append anchors it, as before.
2. **One sentence reports a missing anchor everywhere.** `VerifyHead`, `VerifyIntegrity`, the write refusal and the
   inspector report a non-empty log with no anchor with the same sentence, which begins "Head anchor missing on a
   non-empty log (head sequence N)". It names both causes, a log older than the anchor or an anchor deleted outside
   the store, says a cut tail cannot be ruled out, and names `Maintenance.RechainLog`, which anchors the log as it
   stands. It names no release, and no refusal says that events are missing.
3. **On a keyed log, every row carries a chain hash.** A row with no chain hash is a divergence at that row,
   wherever it sits, in `VerifyIntegrity` and in `metatron verify` given the chain key; its sentence names
   `RechainLog`, which signs every row from genesis. The inspector reads the store's own rule
   (`SqliteEventStore.IsLegalUnchainedRow`) and sentences. An unkeyed log keeps its rule: rows with no chain hash are
   legal only as a contiguous prefix before the first chained row. Given a chain key, `metatron verify` exits 3 for
   such a row, `--allow-legacy` does not change that, and a schema with no chain column still exits 7. Without a key
   the inspector applies the unkeyed rule and answers as before.
4. **`metatron verify` fails a chained head with no anchor table.** A non-empty log with no `chain_head` table whose
   newest row carries a chain hash fails a full verify with the missing-anchor sentence, exit 3, with or without a
   key. A problem it finds already takes exit 3 ahead of 9, which says only that the check needs the writer's key.
   A log with no anchor table whose newest row carries no chain hash is left to the chain-absent verdict, as before.
5. **Maintenance checks each stored link before it signs it again.** Inside its `IMMEDIATE` transaction and before
   its first write, after a rewrite's own encoder refusals:
   - `RewritePayload(n)` checks every link from row n, or from the break of a bounded re-chain in progress below n,
     up to the head.
   - `TruncateBelow(keep, ...)` checks the rows it keeps: from the stored hash of the row below `keep` to the head.
     It never checks the rows it erases. When no event lies below `keep`, it removes nothing, checks nothing and
     returns 0, as before.
   - A `RewritePayloads` window compares each row's stored hash with its recompute from the old hash it chains from
     (at a break, the marker's recorded predecessor) before it signs that row.

   For `RewritePayload` and `TruncateBelow` the refusals come in this order: a damaged hash on the row below the
   range, then the configuration and head-anchor test (ADR-0108, ADR-0116), then a link that does not verify. A link
   that does not verify throws `StoreChainMismatchException`; its message names the row, `VerifyIntegrity` and
   `RechainLog`. `NewestSequence` stays the head. The transaction writes nothing, so `VerifyIntegrity` and `metatron
   verify` still report the change. A window's two re-chain marker refusals now throw the same type, which derives
   from `InvalidOperationException` as before. `ReChainFrom`, the one routine that recomputes stored hashes, takes a
   range that only this check can build; `RechainLog` gets the whole-log range by name. `RechainLog` checks no link
   and reads no verdict: it is the one deliberate way to accept a log as it stands.
6. **The event store refuses a schema newer than this release's.** The connection factory reads `PRAGMA user_version`
   as the connection's first page read: on a writable open after the locking mode and before the journal mode, on a
   read-only open as before. It hands the value to the store, which checks it before it fetches any key. On a
   writable open the migrator checks every version it reads again, unlocked and under its write lock, before it acts
   on it, and a refusal under the lock rolls its transaction back. A version above this release's migrations throws
   `StoreSchemaVersionException` (`StorePath`, `FoundVersion`, `SupportedVersion`) in both modes: the opener stops
   when it finds that version and writes no event. A migration this opener committed before a newer release raised
   the version stays committed. A read-only open still also refuses an older version (ADR-0101). A refusal inside
   the factory's open closes the connection instead of returning it to the pool, so a file opened in `Exclusive`
   locking mode is released when the exception reaches the caller. A re-key whose source is newer aborts with
   `RekeyAbortReason.SourceUnopenable` and the refusal as its inner exception. The version is checked at open only.
   The public `SqliteConnectionFactory.Open()` and `SqliteMigrator.Migrate` refuse no version; `Migrate` returns
   without a change on a database newer than its scripts.

## Why

A keyed chain is worth having because someone without the key cannot make a changed log verify. Each of the first
three faults let them do it anyway, because the store itself, holding the key, did the work for them: it anchored a
cut tail at open, signed an edited row during maintenance, or counted an unsigned row as history. A store with the
key must never vouch for rows its key did not sign, and checking before signing is the only order that keeps that
promise.

A keyed log whose rows all lack a chain hash cannot be told from one whose chain was stripped. So on a keyed log a
row with no chain hash is never legal, and `RechainLog` is the named way to accept such a log. A record of the
chain's lower end, seeded by a migration, was rejected: a rewind of `user_version` seeds it again. A new adoption
member was rejected too: `RechainLog` already is the explicit accept, and the refusals already name it.

An unkeyed log keeps its seed, because an unkeyed anchor protects nothing a writer cannot recompute (ADR-0025), and
refusing it would break the upgrade of every unkeyed log for no protection.

A release cannot know what a newer migration changed, so it must not write under it. Reading the version before the
journal-mode pragma keeps the store's own check ahead of the first change this open makes to the file.

## Accepted residual

An unkeyed log keeps the auto-seed. An unkeyed log written before the anchor, or one rewound below migration #8 after
its tail was cut, is anchored at its current head at the next open. On an unkeyed log, a row with no chain hash below
every chained row counts as pre-chain, even one inserted after a truncation.

`RechainLog` is the deliberate accept and the chain checks never refuse it. A key holder who runs it vouches for the
log as it stands, including any change made outside the store.

A change below the range a re-sign keeps is not checked. `RewritePayload` leaves the rows below it as stored, so
`VerifyIntegrity` still reports such a change; `TruncateBelow` erases them, and the change with them.

SQLite rolls back a hot journal as part of the first page read of any writable open, which is the read that returns
the version. A refused open of a newer file kept in a rollback-journal mode may still complete that rollback. It is
SQLite's own crash recovery, and no store line can stop it.

The anchor does not prove that a log is the newest copy (ADR-0116): a whole older copy of the file verifies. A file
whose every row and its anchor were removed looks like a new file. Only a head recorded outside the file catches
either.

Metatron releases older than this one still open a newer file writable. A release older than 0.55.7 also re-anchors,
at its next append, a keyed log this release left unanchored, and every older release signs a rewrite or a
truncation again without checking the stored links. So a future migration must be safe for an older writer, or be
announced as a breaking change.

## Consequences

- (+) A keyed log that `VerifyIntegrity` reports valid has a chain hash on every row that recomputes under the key, and
  an anchor that names its head.
- (+) Without the chain key, a cut tail, an edited row or an inserted unsigned row is no longer anchored or signed
  by this release's open or maintenance: the checks keep reporting it.
- (+) This release's store refuses a newer file and writes no event; a version newer at open is refused before any
  migration.
- (-) A keyed log written by 0.14 to 0.21 and not opened by 0.22 or later since has no anchor: its writes and a re-key
  are refused, and its whole-log checks fail, until one `RechainLog`. A keyed log that holds rows written before the
  chain existed fails `VerifyIntegrity` at its first such row and refuses a re-key until the same call.
- (-) A refused re-key of an older source leaves the source at this release's schema version, because the source
  open migrates it before the integrity check runs. No target is produced.
- (-) A version raised by another process between the factory's read and the migrator's lock is refused under the
  lock, after the store fetched its keys and set the journal mode. A re-key asks its payload key providers for their
  keys before it opens the source, so the new provider may mint its master key before a newer source is refused.
- (-) `metatron verify` exit codes change for two inputs: a chained log with no anchor table, from 0 (or 9 for a keyed
  chain checked without its key) to 3; and a keyed log with a row with no chain hash, checked with the key, from 0 or
  7 to 3. Scripts that read these codes see the change.
- (-) Each row a rewrite, a truncation or a window signs again costs one more chain hash inside the write
  transaction, and a truncation one more probe of the sequence key. Not measured.
- **Versioning:** no public type or member is added, changed or removed, and the public API fixtures do not move. No
  stored-format change and no migration: `user_version` stays 13. Existing calls gain refusals and the inspector's
  exit codes change, which is breaking on the 0.x line: a minor bump, all four packages in lockstep.
