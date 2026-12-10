# ADR-0020 - Metatron: backup/replication - document, don't build (Litestream interop)

**Status:** Accepted · Amended by ADR-0078 (its "encryption is no obstacle" claim is corrected - Litestream is unencrypted-only; encrypted off-box backup is the built-in durable replication, ADR-0029)
**Date:** 2026-06-11
**Builds on:** ADR-0001 (cross-machine sync explicitly deferred), ADR-0007 (`ArchiveSegment` -
Metatron's own cold-export primitive, which this complements rather than extends). Roadmap
Tier 3 #13.

## Context
"What about backup?" is a first-hour question for any embedded database, and the local-first
audience expects an answer. The SQLite ecosystem already has excellent, focused tools -
**Litestream** (streaming WAL replication to S3/GCS/Azure/file targets; v0.5.0's LTX format added
point-in-time recovery) being the standard. Building replication into Metatron would violate the
scope litmus (replication is a substrate-operations concern, not events/log/replay), duplicate a
proven tool, and walk straight into the roadmap NOTs (no server, no sync). The open-core survey's
lesson is the same: SQLite itself stays lean precisely because ops tooling (backup, replication)
lives beside it, not inside it.

> **Corrected 2026-09-27 - see ADR-0091.** "The open-core survey" names a strategy this project does not have and
> does not claim anywhere public. What the sentence ARGUES is unchanged: ops tooling lives beside the engine, not
> inside it.

## Decision
- **Build nothing.** Metatron's WAL-mode SQLite file is the interop surface; Litestream (and
  peers) operate on it as on any SQLite database. Encryption is no obstacle - the file is
  encrypted at rest, so replicas are too.
- **Prove it, don't just claim it**: one L3 integration test (or a scripted, documented
  verification if Litestream-on-Windows-CI proves impractical - decided at spec time) exercising
  the loop: append under load → Litestream replicates → restore → `VerifyIntegrity` (ADR-0017,
  once landed) and replay-to-head succeed on the restored file. Pin and record the verified
  Litestream version.
- **Document it**: a docs page with the verified recipe - WAL/checkpoint settings that matter
  (Metatron's `Reclaim` runs `wal_checkpoint`; interaction with Litestream's WAL reads is the
  one genuine subtlety, investigated and written down), restore procedure, and the boundary
  statement: continuous backup/point-in-time restore = Litestream; semantic cold export =
  `ArchiveSegment`; multi-writer sync = still out of scope (ADR-0001 stands).

**Versioning:** docs + tests only → no package change, no version bump (unless the checkpoint
investigation reveals a code-level incompatibility, which would become its own slice).

## Consequences
- (+) The local-first story gets a credible, *tested* backup/disaster-recovery answer for the cost
  of a docs page and a test - and the kernel stays lean.
- (+) Positions Metatron inside the thriving SQLite ops ecosystem instead of competing with it.
- (−) A third-party dependency in the verification loop: the recipe is pinned to tested Litestream
  versions and can rot; the doc states what was verified and when.
- (−) Anyone wanting true multi-machine sync still gets "not Metatron's job" - this ADR is the
  recorded, reasoned version of that answer.
