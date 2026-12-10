# ADR-0012 - Metatron: thread-safe read story for the SQLite store

**Status:** Accepted
**Date:** 2026-06-11
**Builds on:** ADR-0006 (SynchronizedEventWriter - solved *writes* only; single-resource scope),
ADR-0007 (maintenance operations on the same connection). Roadmap Tier 1 #5.

## Context
ADR-0006 completed the writer trio, but `SqliteEventStore` as a whole is still documented
not-thread-safe: reads are not safe alongside writes on the shared long-lived connection (the
known hazard is connection-scoped state, e.g. `last_insert_rowid()` on the append path, plus
`Microsoft.Data.Sqlite`'s non-thread-safe connection object). Consequence - two consumers
independently wrap the *entire store* in their own locks:
- **One consumer**: a facade that serializes every read, append, and maintenance call behind one
  `Lock`, which explicitly wishes Metatron did this natively.
- **Another consumer**: lock-wraps the store plus its own sidecar resource.
- **A third consumer** avoids it only by enforcing single-writer at the architecture level.

Two independent reinventions of the same wrapper is the API telling us it's missing. WAL mode
already permits concurrent readers with one writer at the SQLite level; the limitation is our
single-connection design, not the storage engine.

## Decision
Two candidate shapes; the spec for the slice picks one after measurement (hot paths: append and
replay - measurement-first rule applies):
1. **Make `SqliteEventStore` safely concurrent**: per-operation or pooled read connections (WAL
   readers don't block the writer), append serialized internally, `RETURNING`/explicit-sequence
   instead of `last_insert_rowid()` if needed. Strongest result: the documented caveat disappears.
2. **Ship the facade**: a synchronized store wrapper (reads + writes + maintenance behind one lock)
   in `Metatron.Sqlite`, superseding consumers' hand-rolled copies. Cheaper, proven by a consumer,
   but serializes readers needlessly.

RECOMMENDATION recorded now: prefer (1) if measurements show parity on the append path, because it
removes the footgun rather than wrapping it; (2) is the fallback. Either way the thread-safety
contract gets stated explicitly in XML docs and covered by a concurrency test (no lost/torn
appends, consistent reads during writes), extending the ADR-0006 test pattern.

**Versioning:** behavior-strengthening, additive or internal → minor bump on landing.

## Consequences
- (+) One consumer deletes its lock-everything facade; another consumer's wrapper shrinks to its
  own concerns; future consumers stop discovering the caveat the hard way.
- (+) Concurrent readers during appends (option 1) directly benefit MCP-server consumers that
  serve reads while capturing events.
- (−) Option 1 touches the adapter's connection lifecycle - the riskiest core change proposed in
  this batch; it lands only with the concurrency test green and append-path measurements proving
  parity or better.
- (−) Multi-resource atomicity (e.g. store + consumer-owned index) stays out of scope, exactly as
  ADR-0006 drew the line - consumers keep their own combined gates for that.
