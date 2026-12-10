# Metatron.Tool

**A read-only command-line inspector (the `metatron` CLI) for Metatron databases (.NET 10).**

Inspect any Metatron event-log database you hold the key for, encrypted ones included:
`inspect` (list events, filter by stream/sequence), `stats` (size, counts, per-stream bytes),
`export` (NDJSON dump), and `verify` (structural integrity plus the tamper-evident hash-chain and
head-anchor checks). It issues only `SELECT`/`PRAGMA` reads, never a write or migration, so it is
safe to point at a live or precious database.

Install as a global tool, or run it from source. One of four packages versioned in lockstep.

- Repository, design docs, and usage: https://github.com/Architekt909/Metatron
- MIT License.

_Pre-1.0 (`0.x`): the public API may shift between versions as it settles. See the repository for how to reference it._
