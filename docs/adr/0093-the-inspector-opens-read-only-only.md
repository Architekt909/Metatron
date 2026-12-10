# ADR-0093 - The inspector opens read-only only, and every input ends in a documented exit code

**Status:** Accepted
**Date:** 2026-09-28
**Supersedes (in part):** ADR-0039 decision 5, its last sentence only (the read-only to read-write open fallback,
narrowed to a live-WAL database). The rest of ADR-0039 (the exit-code taxonomy, the chain-absent and plaintext-export
guards) stands in full. ADR-0039 receives a dated pointer to this record instead of an edit.
**Builds on:** ADR-0016 (the `metatron` inspector: inspection only, forever), ADR-0039 (CLI error taxonomy).

## Context

ADR-0039 kept one path by which the read-only inspector could open a database read-write: when the read-only open
failed with anything but "not a database" or "corrupt", it retried read-write, on the theory that a live-WAL database
whose `-shm` sidecar is missing cannot be opened read-only.

The pre-release audit (phase 2) measured both halves of that theory:

- The case it was for does not need it. A read-only open of a WAL database with its `-wal` present and its `-shm`
  missing succeeds with the pinned SQLite build, creates the `-shm`, and leaves the database bytes unchanged.
- The retry is not harmless. A read-write open recovers a hot rollback journal and replays a WAL, which **writes the
  database being inspected**. A test that leaves a hot journal beside a database showed the old inspector rolling it
  back and changing the file's bytes: the one tool whose whole job is to look at a damaged file without touching it
  repaired it first, and then reported on the repaired copy.

The same audit found inputs that ended in a stack trace (an out-of-range `schema_version`, a foreign `events` table, a
compressed row declaring 1.2 GB, NULL anchor or marker rows) or in exit 2 with raw SQLite text (an empty file, a file
with no `events` table, a locked file reported as "looks encrypted").

## Decision

1. **The inspector opens read-only, and only read-only.** A database that SQLite cannot open read-only (a hot journal
   or a WAL that needs recovery) is refused with exit 2 and a message saying so and how to proceed: recover a copy
   (copy the database with its `-journal`, or its `-wal` and `-shm`, open the copy once with a writer, and inspect the
   copy), because opening the original with a writer changes it. The file is left byte-identical.
2. **Every input ends in a documented exit code with a plain message, and no input ends in a stack trace.** A file that
   is not a Metatron database is 6; a damaged row is 3 from `verify` and 8 from the reading verbs, naming the sequence;
   a locked file is 2 and says it is locked; a last-resort catch maps anything unforeseen to 2, "internal error,
   please report".
3. **An option a verb does not read is a usage error (exit 1)**, as are duplicates, empty or whitespace-only values
   and conflicting pairs.
4. **The inspector's verifier and the store's verifier must agree,** proved by a parity test over the same tampered
   databases.

## Consequences

- An operator who inspects a database left mid-transaction by a crashed writer gets a refusal instead of a silent
  recovery. That is the point: the inspector reports; a writer recovers.
- Several exit codes moved (listed in CHANGELOG 0.47.0 under the inspector). Scripts that matched the old exit 2 for
  these inputs must match the new codes.
