# React to new events as they are appended

You want something to happen when an event lands in the log: a score panel updates, a minimap redraws, a cache
refreshes. You do not want to poll the log in a loop. This page shows how to hook in safely, including from a game
loop or a UI thread.

## The short answer

Give the store an <xref:Metatron.EventNotifier> and subscribe a callback to it. After each successful append, the
notifier calls your callback with one number: the log's new head sequence (the sequence of the newest event). The
callback does not receive the events. You read them yourself, from your own position in the log up to that head.

Keep the callback short. It runs in the notifier's background loop, on a thread-pool thread, so it must not touch
state that your main thread owns.

## How delivery works

These are the rules your callback lives by. Each one is true of the shipped `EventNotifier`.

- **One background loop delivers.** The notifier has one background loop, called the drainer. Every callback runs
  in that loop, never inside an append. Callbacks never run at the same time: they run one after another, in the
  order you subscribed. Each delivery may run on a different thread-pool thread, so never rely on a thread id or a
  thread-static value in a callback.
- **An append never waits for a callback.** The append only raises a number and wakes the drainer. A slow, blocked or
  failing callback cannot slow or fail an append, unless the callback itself writes to the store (see the table
  below).
- **Bursts merge into one delivery.** If ten events land before the drainer wakes, your callback runs once, with the
  head of the tenth. You never see the heads in between. Treat the number as a watermark: "the log has reached at
  least here". Read from your own position up to it, and you miss nothing.
- **The head only rises.** Under concurrent appends, notifications can arrive out of order. The notifier keeps the
  highest head and never delivers a lower one after a higher one. If you write your own
  <xref:Metatron.IEventNotifier>, its contract allows out-of-order heads, so code that keeps the maximum is safe with
  either.
- **A throwing callback is reported, and delivery goes on.** The notifier catches the exception and passes a
  <xref:Metatron.Diagnostics.DegradationOccurred> to the `onDegradation` handler you gave its constructor. Its
  `Component` is `EventNotifier` and its `Reason` is the exception's message. The other subscribers still get the
  delivery, and the next delivery still comes. With no handler, the failure is lost without a trace.
- **A blocked callback stalls delivery, not appends.** The drainer is one loop. A callback that never returns stops
  every later delivery to every subscriber, including the wake-up of the durable replication pump if you use one.
  Appends keep working.
- **Subscribing does not deliver the current head.** A new callback first runs at the next delivery, which may not
  come until the next append. Load your state yourself after you subscribe.
- **A batch append notifies once,** with the head of its last event. A failed append notifies nothing.

## Step 1: wire the notifier into the store

Create the notifier first, because the store takes it in its constructor. Pass a degradation handler so that a
failing callback is never silent.

[!code-csharp[](../../../../samples/22-main-thread-updates/Program.cs#scenario-wire-notifier)]

Wire one notifier per store. Other write paths take one too (<xref:Metatron.SynchronizedEventWriter>,
<xref:Metatron.DurableChannelWriter>, <xref:Metatron.ChannelEventSink> and the test double
<xref:Metatron.Testing.InMemoryEventLog>). If you wrap a store in a writer and give both the notifier, each append
is announced twice. The watermark makes that harmless, but it is wasted work.

## Step 2: choose the thread that folds

Folding means applying events to your view, one at a time, in order. Fold each view from one thread only. Pick the
thread by who else reads the view.

### On your main thread: a game loop or a UI

A game engine or a UI toolkit lets you change its state only on its main thread. So the callback must not fold. It
only records the head, and your main thread does the work.

The callback raises a watermark with one atomic write and returns:

[!code-csharp[](../../../../samples/22-main-thread-updates/Program.cs#scenario-subscribe-watermark)]

`HeadWatermark` is a small class in the sample. It holds a `long` and raises it with a lock-free compare-and-swap,
so a lower head never moves it back:

[!code-csharp[](../../../../samples/22-main-thread-updates/HeadWatermark.cs)]

Then, once per frame, your main thread compares the watermark with the view's position. When the log has moved on,
it reads one bounded page of events from the view's own position and folds them:

[!code-csharp[](../../../../samples/22-main-thread-updates/Program.cs#scenario-frame)]

This design has four properties a game needs:

- The view is touched by one thread only, so it needs no lock.
- The bound (`MaxEventsPerFrame`) caps the work in one frame. A burst of appends is spread over the next frames
  instead of causing one long frame.
- The frame reads a page from the log, not from the signal. A merged or repeated signal costs nothing.
- The frame only reads. It writes no checkpoint to disk, so it adds no disk write to your frame time. The view is
  rebuilt from the log at load, so it needs no checkpoint.

Put the frame check where your engine runs per-frame code: `Update` in Unity, `_Process` in Godot, `Update` in
MonoGame.

A UI app has no frame loop, so nothing would come back for the rest of a large batch. Instead, the callback posts a
"catch up" request to the UI thread with `SynchronizationContext.Post` (or your toolkit's dispatcher). The request
folds one page, and posts itself again while the view is below the watermark:

[!code-csharp[](../../../../samples/22-main-thread-updates/Program.cs#scenario-dispatcher)]

Post a request to catch up, not the events: the UI thread always reads from its own position. One append of a batch
can produce one notification, so without the repost the view would stop after the first page until the next
append.

The whole program is [sample 22](https://github.com/Architekt909/Metatron/tree/main/samples/22-main-thread-updates).
It appends from another thread and folds on the main thread. Then it appends one batch of 40 events, more than two
pages, and folds it with the posted request alone. It checks that both views reached the head and that no fold ran on
any other thread.

### In the callback: a background view

When only the callback touches the view, or every reader takes the same lock as the fold, the callback can fold
directly. A <xref:Metatron.Projections.CatchUpPump> reads from the view's position
to the head in bounded pages and saves a checkpoint after each page:

[!code-csharp[](../../../../samples/08-notifier/Program.cs#subscribe)]

The pump is safe with merged signals: when there is nothing new, it reads one empty page and writes nothing. See
[sample 08](https://github.com/Architekt909/Metatron/tree/main/samples/08-notifier) for the whole program.

Do not also call `RunToHead` for the same view from another thread. Two threads folding one view is a data race.

### After a restart: resume from a checkpoint

The pump saves its position (the checkpoint) through the `ICheckpointStore` you give it.
<xref:Metatron.Sqlite.SqliteCheckpointStore> keeps it in the database, so a view does not refold the whole log on
every start. But an
in-memory view starts empty. Restore it to the checkpoint first:

[!code-csharp[](../../../../samples/06-catch-up-pump/Program.cs#scenario-restore)]

Then the pump folds only the events after it:

[!code-csharp[](../../../../samples/06-catch-up-pump/Program.cs#scenario-resume)]

If you skip the restore, `RunToHead` throws an `InvalidOperationException` that names the gap. It refuses rather than
skip events. See [sample 06](https://github.com/Architekt909/Metatron/tree/main/samples/06-catch-up-pump).

### Exactly once, for a read model in the same database

The catch-up pump applies a page, then saves the checkpoint. A crash between the two applies that page again on the
next run. That is fine for a view you can rebuild, but wrong for a read model that adds to a total.

When your read model is a table in the same SQLite file as the log,
<xref:Metatron.Sqlite.SqliteTransactionalProjectionPump> commits your writes and the checkpoint in one transaction.
Either both land or neither does. Write only through the `SqliteProjectionContext` it passes you:

[!code-csharp[](../../../../samples/21-transactional-checkpoint/Program.cs#scenario-transactional-pump)]

To keep such a table current, subscribe a callback that calls `RunToHead`, as with the catch-up pump. While it
applies a page, it holds the store's write lock, so appends wait for it: keep the apply fast.
[Sample 21](https://github.com/Architekt909/Metatron/tree/main/samples/21-transactional-checkpoint) crashes the
pump in the middle of a page and shows that nothing was applied twice.

## Step 3: tear down in a safe order

A callback can still be running when you shut down. If it reads the store after the store closed, it fails. First
stop your own appends and wait for any that are running on other threads. Then stop things newest first:

[!code-csharp[](../../../../samples/22-main-thread-updates/Program.cs#scenario-teardown)]

What each step guarantees:

- **Disposing a subscription** removes it. If its callback is running on the drainer, `Dispose` waits for it to
  return. After `Dispose` returns, the callback never runs again.
- **Disposing the store** first bars new appends. Then it drains the notifier: it waits until every announced head
  has been delivered and no callback is running. Only then does it close its connection. An append announces its
  head just after it commits, so an append still running on another thread can announce after the drain. Once no
  append is running, a callback never reads a closed store, whichever order you dispose in. `DisposeAsync` on the store waits the same way without holding a thread.
  The store drains only the shipped `EventNotifier`; it cannot wait for a notifier of your own.
- **Disposing the notifier** delivers any pending head, then stops the drainer. The store never disposes the
  notifier: you created it, you dispose it.

To wait for delivery without shutting down, call <xref:Metatron.EventNotifier.Quiesce> or
<xref:Metatron.EventNotifier.QuiesceAsync(System.Threading.CancellationToken)>. They wait until every head
announced before the call has been delivered and no callback is running. They do not stop new appends, so they
are not a barrier against appends that run at the same time. Sample 22 calls `QuiesceAsync` before it checks its
results.

## What a callback may and may not do

| Do | Do not |
| --- | --- |
| Return quickly. Record the head, set a flag or post a message. | Block, sleep or wait for user input. It stalls every later delivery. |
| Read the store, or run a pump, when no other thread folds the same view. | Change state that your main thread or UI owns. |
| Expect any head, with gaps between deliveries. Read from your own position. | Expect one call per event, or a call for every head. |
| Catch and log exceptions yourself if you need the stack trace. The handler gets only the message. | Rely on throwing to stop delivery. It is reported and delivery goes on. |
| Dispose its own subscription. That returns at once, and the callback is not called again. | Dispose a subscription while you hold a lock its callback takes. `Dispose` waits for the callback, so the two wait for each other forever. |
| Run a pump that writes to the store, if the write is short. It holds the store's write lock, so appends wait. | Dispose the store or call `Quiesce` from a callback. Both wait for the running callback, which is the caller, so they never return. |

If a callback appends, that append announces a new head, which causes another delivery. Make sure such a loop ends.

## Pitfalls

- **No degradation handler.** A callback that throws on every delivery fails without a trace, and your view stops
  updating with no error. Always pass `onDegradation`.
- **Folding one view from two threads.** For example, a load on the main thread while the callback runs a pump. Pick
  one thread per view.
- **Loading before subscribing.** An append that lands between the load and the subscription may never be announced
  to you, and you will not see it until the next append. Subscribe first, then load.
- **Disposing the notifier while the store still appends.** After disposal, notifications are dropped without an
  error. Appends still succeed, but no callback runs.
- **Expecting cross-process delivery.** The notifier is in-process only. It does not signal another process, it does
  not cross a network, and it keeps no subscription across a restart. That is by design: see
  [ADR-0015](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0015-in-process-event-notification.md).

## Read next

- [Save a game](save-a-game.md): loading a save by folding the log.
- [Test code that uses Metatron](test-your-code.md): the in-memory log also takes a notifier.
- The API reference for <xref:Metatron.EventNotifier> and <xref:Metatron.Projections.CatchUpPump>.
- Why the store drains the notifier on dispose:
  [ADR-0049](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0049-store-drains-notifier-on-dispose.md).
