# ADR-0074 - Metatron: race-safe per-stream key mint

**Status:** Accepted; its mint timing (the key committed before the append) is superseded by [ADR-0108](0108-a-store-refuses-to-write-under-a-foreign-chain-configuration.md)
**Date:** 2026-06-19
**Builds on:** ADR-0018 (crypto-shredding / per-stream keys), ADR-0032 (cross-process-safe append).

## Context
First-touch of a new encrypted stream-scope mints that scope's per-stream key with an INSERT
that runs in autocommit - outside the BEGIN IMMEDIATE transaction that serializes the append
path. When two processes first-touch the same new scope concurrently, both attempt the INSERT;
the UNIQUE constraint on stream_keys.scope fires and the loser gets a raw SQLITE_CONSTRAINT
("UNIQUE constraint failed: stream_keys.scope") instead of using the key the winner just minted.

Pre-existing in sync Append; not introduced by async work. First-use only (once the scope's key
exists, all later appends read it). Non-corrupting: no fork, no torn write, no bad key - purely
an error-surface/robustness defect.

## Decision
Make the key-mint idempotent. The mint INSERT uses `INSERT ... ON CONFLICT(scope) DO NOTHING`,
then reads the row back and uses whatever key is present. The loser of the race reads the
winner's key instead of throwing. Any genuinely unexpected failure surfaces as a typed error,
not a raw vendor exception.

## Consequences
- (+) Concurrent first-use of a new encrypted scope across processes no longer leaks a raw
  UNIQUE failure; both writers converge on the same key.
- (=) No change to the chain, the append transaction, or key semantics; the minted key is
  identical either way.
- (=) Single-process and post-first-use paths are unaffected.

**Versioning:** internal correctness → minor bump.
