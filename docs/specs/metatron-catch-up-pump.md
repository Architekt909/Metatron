# Spec - Metatron catch-up pump and checkpoint store

> The paged catch-up loop and its persistent cursor. The *why* lives in
> [ADR-0008](../adr/0008-catch-up-pump-and-checkpoints.md) (pump and checkpoints) and
> [ADR-0065](../adr/0065-transactional-checkpoint.md) (transactional checkpoint); this is the *what* and *how*. The read
> port the pump pages on is in [metatron-event-log.md](./metatron-event-log.md); the snapshots that pair with it are
> in [metatron-substrate-lifecycle.md](./metatron-substrate-lifecycle.md).

## Model

A projection that stays current needs one loop: read the events past its last durable position, fold them,
remember how far it got, and resume from there after a restart. Metatron owns that loop as **mechanism**. The
consumer keeps the **policy**: when to pump, how to restore projection state, and what page size fits its memory.

| Type (package) | Role |
| --- | --- |
| `ICheckpointStore` (`Metatron`) | The port: `long GetPosition(string projectionName)` (0 when nothing was stored) and `void SetPosition(string projectionName, long position)` (an upsert). The cursor is replaceable state, not history. |
| `CatchUpPump` (`Metatron`) | `new CatchUpPump(IEventLog log, ICheckpointStore checkpoints, int pageSize = 512)` and `long RunToHead(IProjection projection, CancellationToken cancellationToken = default)`. |
| `SqliteCheckpointStore` (`Metatron.Sqlite`) | Stores the cursor in the `checkpoints` table of the **same encrypted database** as the log. It is built from a `SqliteEventStore` and shares its connection, like `SqliteSnapshotStore`. |
| `InMemoryCheckpointStore` (`Metatron.Testing`) | A thread-safe dictionary double with the same semantics. |
| `SqliteTransactionalProjectionPump` (`Metatron.Sqlite`) | The **exactly-once** pump for a read model that lives in Metatron's SQLite database ([ADR-0065](../adr/0065-transactional-checkpoint.md)). `RunToHead(string projectionName, Action<EventEnvelope, SqliteProjectionContext> apply, CancellationToken = default)` commits the apply's read-model writes **and** the checkpoint advance in **one** transaction. See [Transactional checkpoint](#transactional-checkpoint-exactly-once-for-a-co-located-read-model). |
| `SqliteProjectionContext` (`Metatron.Sqlite`) | The write context handed to a transactional apply. `Command()` returns a `SqliteCommand` already enlisted in the pump's transaction. The apply writes only through it, and must not commit or dispose the transaction. |

## Pump contract

- **Paged.** The pump reads only bounded pages (`ReadFrom(after, pageSize)`), so memory is bounded by `pageSize`.
  The default of 512 trades read round-trips against the memory one page holds; the page size must be positive. The
  loop chases the head and stops on the first empty page.
- **Checked pages.** A page that is null, or whose sequences do not rise strictly above the cursor, is refused with
  an `InvalidOperationException` that names the read port, before any of it is applied. `IEventLog` requires
  ascending pages: a descending one would move the cursor backwards and apply events twice. The replayer runs the
  same check.
- **Checkpoint per page, after apply.** `SetPosition` runs only after a page is fully applied, so the checkpoint
  never points past events the projection has not folded. If `Apply` throws, the exception propagates and the
  checkpoint stays at the last full page.
- **The resume cursor is the projection's own `Position`.** This closes the crash window between "page applied" and
  "checkpoint written": a projection with durable state reports the higher `Position`, and nothing is folded twice.
  The opposite case, a checkpoint **ahead** of the projection (a volatile projection restarted empty), is refused:
  `RunToHead` throws rather than silently skip the gap. Rebuild such a projection, or restore it with
  `Replayer.RebuildFromSnapshot`, to at least its checkpoint before pumping. When the projection ends ahead of the
  stored checkpoint and no new page arrives, the pump writes the higher cursor once.
- **No reset, no churn.** The pump never resets the projection. An already-current projection costs one empty page
  read and no checkpoint write.
- **Restore before pumping over a truncated prefix.** This is a caller contract the pump relies on. The pump folds
  forward from its resume cursor and does **not** check whether the log's prefix was truncated; `Replayer.Rebuild`
  and `RebuildTo` do, and refuse. A volatile projection pumped from position 0 over a log whose prefix was removed
  would silently fold from the lowest surviving event and reach a state that is missing the prefix. So restore such
  a projection from a covering snapshot (`RebuildFromSnapshot`) **before** pumping. Restoring projection state is
  the consumer's policy (see Model); the pump owns only the loop.
- **Cancellation.** The token is checked before each page. Cancelling never loses a fully applied page.

## Crash-safety invariant (property-tested)

For any event list, page size and crash point: pump, crash, resume folds **each event exactly once, in ascending
order**; ends with `checkpoint == projection.Position == LastSequence`; and the final state equals a plain full
fold (`CatchUpPumpTests.Property_crash_anywhere_then_resume_folds_each_event_exactly_once`).

## Transactional checkpoint: exactly-once for a co-located read model

`CatchUpPump` applies a page, then writes the checkpoint as a **separate** step. A crash between the two re-applies
the last page (**at-least-once** delivery), which corrupts a read model that is not idempotent. Exactly-once
*delivery* is impossible in general, but exactly-once *processing* is possible **when the read model and the
checkpoint share one transactional store** ([ADR-0065](../adr/0065-transactional-checkpoint.md)).

`SqliteTransactionalProjectionPump` covers that case: a read model kept in Metatron's own SQLite database. For each
page, the read-model writes **and** the checkpoint advance commit in **one** SQLite transaction (`BEGIN IMMEDIATE`).
A crash mid-page rolls back **both**, so a resume re-reads from the durable checkpoint and applies nothing twice. The
apply writes only through the `SqliteProjectionContext` it is handed (a command enlisted in that transaction); a
write on any other connection is not part of the atomic unit. Because apply and checkpoint are atomic, the
checkpoint can never run ahead of the read model, so this pump needs none of `CatchUpPump`'s resume-cursor
reconciliation: the durable checkpoint alone is the cursor.

The other two projection shapes need **no new code**; existing mechanisms cover them:

- **A read model in another database or service.** Apply and checkpoint cannot share a transaction, so delivery is
  at-least-once. Make the apply **idempotent**, keyed on the consumer idempotency key
  ([ADR-0066](../adr/0066-consumer-idempotency-key.md)): a re-applied event is a no-op, which gives
  **effectively-once** processing.
- **A projection with side effects** (it sends email, calls an API). Strict exactly-once is **impossible**. Remove
  duplicates **at the receiver**, through the downstream service's own idempotency.

`samples/21-transactional-checkpoint` is a worked example that crashes mid-run and resumes.

## Schema (migration #4, tracked with `PRAGMA user_version`)

```sql
-- migration #4: catch-up checkpoint cursor (ADR-0008). One row per projection name; upserted in place.
CREATE TABLE checkpoints (
    name     TEXT    NOT NULL PRIMARY KEY,
    position INTEGER NOT NULL
);
```

The migration list is frozen: new migrations are appended, never reordered.

## Design decisions (within ADR-0008)

- `ICheckpointStore` is the smallest possible port: two members. To reset a projection, call
  `SetPosition(name, 0)`.
- Positions must be non-negative and names non-empty. An unknown name reads as 0, so a new projection needs no
  registration step.
- `RunToHead` returns the final position, which a consumer can use for logging or its snapshot policy.
