# Folding state with projections

Metatron stores events, never state. Your state, such as a balance or a list of open orders, is computed by a
projection that folds the events in sequence order. Write the fold so that the same events always give the same
state, and you can rebuild that state at any time, as it is now or as it was at any earlier point.

## A projection

A projection is a class that implements <xref:Metatron.Projections.IProjection>. This is the one from
[Getting started](../getting-started.md):

[!code-csharp[](../../../../samples/00-getting-started/BalanceProjection.cs#projection)]

The rules every projection keeps:

- **`Apply` is deterministic.** It uses no clock, no random numbers, no network and no AI model call. If it needs a
  time, it reads the event's `OccurredAt`. Metatron cannot check this inside your code, and exact replay depends on
  it.
- **`Position` follows the fold.** `Apply` sets it to the sequence of the event it just folded. `Reset` sets it
  to 0.
- **Unknown kinds change nothing.** A projection sees every event in the log, not only the kinds it knows. Check
  the kind before you read the payload, and still set `Position` for an event you ignore.
- **`Name` is stable.** Checkpoints and snapshots are saved under it.

A projection sees the events of every stream, because the replayer folds the whole log. To build state for one
stream, check `StreamId` in `Apply`, or fold the result of `ReadStream` yourself, as
[sample 16](https://github.com/Architekt909/Metatron/blob/main/samples/16-agent-run/Program.cs) does.

## Replay: rebuild the state

A <xref:Metatron.Projections.Replayer> folds the log through a projection:

[!code-csharp[](../../../../samples/00-getting-started/Program.cs#fold)]

| Call | What it does |
| --- | --- |
| `Rebuild(projection)` | Empties the projection, then folds every event in the log. |
| `RebuildTo(projection, throughSequence)` | Rebuilds the projection to its exact state at that sequence. Pass a snapshot store too, and it starts from the newest snapshot that fits. |
| `RebuildEphemeral(factory, throughSequence)` | Makes a new projection, rebuilds it as `RebuildTo` does, and returns it. |
| `RebuildFromSnapshot(projection, snapshots)` | Starts from the newest usable snapshot, then folds only the events after it. With no usable snapshot, it folds everything. |

`RebuildTo` and `RebuildEphemeral` are time travel: the exact state as it was after any event. None of these calls
changes the log.

## Keep a projection current without folding everything again

Folding the whole log on every start costs more as the log grows. A <xref:Metatron.Projections.CatchUpPump> folds
only what is new. It reads forward from a stored **checkpoint** (the sequence the projection has folded up to),
folds a page of events at a time, and saves the checkpoint after each page. A
<xref:Metatron.Sqlite.SqliteCheckpointStore> keeps the checkpoint in the same database.

The pump never empties a projection. A projection that keeps its state in memory is empty after a restart, so
restore it to the checkpoint first, then pump:

[!code-csharp[](../../../../samples/06-catch-up-pump/Program.cs#resume)]

If you forget, the pump finds the checkpoint ahead of the projection and throws `InvalidOperationException` rather
than skip the events in between.

To run the pump every time an event is appended, subscribe it to an <xref:Metatron.EventNotifier>.
[Opening and closing a store](open-and-close.md) shows the wiring and the shutdown order.

## Snapshots: start from a saved state

A **snapshot** is a saved copy of a projection's state at one sequence. A rebuild can start from it and fold only
the events after it. To support snapshots, a projection also implements
<xref:Metatron.Snapshots.ISnapshotable>: `CaptureState` returns its state as bytes, and `RestoreState` loads them.
You choose the byte format.

[!code-csharp[](../../../../samples/07-snapshots/Program.cs#snapshot)]

A snapshot only saves time. The state it gives is the same as a full fold, and the events stay the source of
truth.

When you change the shape of a projection's state or its fold logic, old snapshots no longer fit. Raise the
projection's `StateVersion` and store it in each snapshot. A rebuild then refuses an old snapshot with
<xref:Metatron.Snapshots.SnapshotStateVersionMismatchException> instead of loading wrong state, and you rebuild from
the events.

## A read model in the same database: exactly once

The pump saves its checkpoint after it applies a page: two separate writes. If your projection writes to a table and
the process stops between the two, the next run can apply the last page again. For a read model that lives in the same SQLite
database, <xref:Metatron.Sqlite.SqliteTransactionalProjectionPump> commits your writes and the checkpoint in one
transaction, so each event is applied exactly once.
[Sample 21](https://github.com/Architekt909/Metatron/blob/main/samples/21-transactional-checkpoint/Program.cs)
shows it, with a simulated crash.

## After old events are removed

Maintenance can remove old events from the log once a snapshot covers them (see
[sample 15](https://github.com/Architekt909/Metatron/blob/main/samples/15-maintenance/Program.cs)). After that, a
rebuild that needs the removed events throws <xref:Metatron.Projections.TruncatedHistoryException> rather than
return a partial state. Pass the snapshot store to `RebuildTo` or `RebuildEphemeral`, or use
`RebuildFromSnapshot`, so the rebuild can start from the snapshot.

The deeper reasons are in
[ADR-0008](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0008-catch-up-pump-and-checkpoints.md) (the
pump and checkpoints) and
[ADR-0009](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0009-replay-to-sequence-time-travel.md) (time
travel).
