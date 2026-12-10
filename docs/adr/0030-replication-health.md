# ADR-0030 - Metatron: replication health (durable position vs local head)

**Status:** Accepted · **Superseded in part by [ADR-0127](0127-the-pump-ships-committed-frames-a-close-fences-writes-and-restore-passes-over-a-stale-base.md)** (the status answers after a close from the head the store recorded; on a store whose reads share the writer connection, reading it waits for the write gate)
**Date:** 2026-06-16
**Builds on:** ADR-0029 (durable physical replication). Third of the cloud/ephemeral-durability set
(ADR-0028 journaling, ADR-0029 replication, **0030 this**, ADR-0031 delegate keys).

## Context
Replication (ADR-0029) is **asynchronous** - the local append path stays synchronously durable, while the pump
ships the encrypted WAL bytes in the background. So the durable copy lags the local store by the unshipped tail.
A host running Metatron on ephemeral compute needs to *see* that lag: a **readiness probe** must answer "is the
ledger durable enough right now?" (e.g. before declaring the instance healthy, or before a planned shutdown),
and an operator must be able to tell if replication has silently **faulted** (a fault never disturbs appends, so
nothing else surfaces it).

## Decision
Expose a small read-only **`ReplicationStatus`** via **`SqliteEventStore.GetReplicationStatus()`** (returns
`null` when no `ReplicationSink` is configured - there is nothing to report):
- **`DurableSequence`** - the highest event sequence whose WAL frames have been durably shipped to the sink.
- **`LastSequence`** - the local head (the highest appended sequence).
- **`Lag`** = `LastSequence - DurableSequence` - events appended locally but not yet durable; **`IsCaughtUp`** is
  `Lag == 0`.
- **`IsFaulted`** + **`FaultMessage`** - whether the background pump has faulted, and why.

The pump records `DurableSequence` as the head sequence **captured under the write gate at the moment it reads
the `-wal` tail it ships** - so the tail provably covers every event up to that sequence, and the surface can
**never overstate durability** (a sequence is reported durable only once its frames are actually shipped).

## Invariants / consequences kept by the tests
- **`DurableSequence ≤ LastSequence`** always; **after a quiescent flush, `DurableSequence == LastSequence`**
  (`Lag == 0`, `IsCaughtUp`) - a readiness probe is `Lag <= threshold && !IsFaulted`.
- The **local append path is unaffected** - the status is read-only and advisory; reading it never blocks or
  perturbs appends, and a replication fault is reported here but never thrown from `Append`.
- `GetReplicationStatus()` returns `null` exactly when replication is off, so a consumer can't mistake "not
  replicating" for "caught up".
