// Sample 22: React to new events on your own thread (a game loop or a UI thread).
//
// EventNotifier (sample 08) calls its subscribers from its own background loop, on thread-pool threads. A game engine
// or a UI toolkit lets you change game or screen state only on its main thread. This sample shows the safe bridge
// between the two:
//   - the subscriber callback only records the newest head in a HeadWatermark and returns at once;
//   - the game loop reads the watermark once per frame and, when the log has moved past its view, folds at most one
//     bounded page of new events on the main thread. All folding happens on one thread, so the view needs no lock,
//     and a burst of appends is spread over several frames instead of stalling one;
//   - a UI app with no frame loop posts a request to catch up to its UI thread instead, and that request posts
//     itself again until the view reaches the head, so one large batch is folded to its end.
// It also shows two safety nets: a subscriber that throws is reported to the notifier's degradation handler while
// delivery to the other subscribers goes on, and the teardown order that keeps a late callback away from a closed
// store (ADR-0015, ADR-0049).
//
//   run:  dotnet run
using System.Collections.Concurrent;
using System.Diagnostics;
using Metatron;
using Metatron.Diagnostics;
using Metatron.Projections;
using Metatron.Samples.MainThreadUpdates;
using Metatron.Sqlite;

// Another thread appends this many events while the main thread runs its frames.
const int EventCount = 40;
const long PointsPerEvent = 5;

// The most events one frame folds. A larger backlog is caught up over the next frames.
const int MaxEventsPerFrame = 16;

// About 60 frames a second. A real engine paces its own frames; the sample sleeps instead.
var frameTime = TimeSpan.FromMilliseconds(16);

// The sample fails, rather than hangs, if the view never catches up.
var catchUpBudget = TimeSpan.FromSeconds(30);

var root = Directory.CreateTempSubdirectory("metatron-sample-22-").FullName;
var dbPath = Path.Combine(root, "arena.db");
try
{
    var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbPath, Pooling = false, AllowUnencryptedAtRest = true });
    var mainThreadId = Environment.CurrentManagedThreadId;
    var board = new ScoreBoard(mainThreadId);
    var watermark = new HeadWatermark();
    var degradations = new ConcurrentQueue<DegradationOccurred>();
    var frames = 0;

    #region scenario-wire-notifier
    // The degradation handler runs in the notifier's background loop too. Without one, a callback that throws fails
    // silently.
    await using var notifier = new EventNotifier(onDegradation: degradations.Enqueue);
    using var store = new SqliteEventStore(factory, new SystemClock(), new GuidIdGenerator(), notifier: notifier);
    #endregion

    // A subscriber with a bug: it throws on every delivery. It subscribes first, so the watermark below is delivered
    // after it on every pass, and still reaches the head.
    using var brokenPanel = notifier.Subscribe(_ => throw new InvalidOperationException("the achievements panel is not ready"));

    #region scenario-subscribe-watermark
    // This callback runs in the notifier's background loop. It does one atomic write and returns: it never blocks,
    // never touches the view, and never throws.
    using var subscription = notifier.Subscribe(watermark.Raise);

    // Load after subscribing. An append that lands between the two raises the watermark, so the first frames
    // catch it up; nothing is missed.
    new Replayer(store).Rebuild(board);
    #endregion

    // Another thread appends, as a network thread or an AI planner in a game would.
    var producer = Task.Run(() =>
    {
        for (var i = 0; i < EventCount; i++)
        {
            store.Append(new EventData
            {
                StreamId = "arena",
                Kind = ScoreKinds.Gained,
                Payload = ScoreKinds.Payload(PointsPerEvent),
                SchemaVersion = 1,
            });
        }
    });

    #region scenario-frame
    // One frame of the game loop, on the main thread. It reads the watermark and, if the log has moved past the
    // view, folds one bounded page read from the view's own position. A merged or repeated signal costs nothing:
    // the page is read from the view's position, not from the signal.
    void Frame()
    {
        if (watermark.Latest > board.Position)
        {
            foreach (var @event in store.ReadFrom(board.Position, MaxEventsPerFrame))
                board.Apply(@event);
        }

        // Draw the frame from the board here: only this thread changes it.
    }
    #endregion

    var elapsed = Stopwatch.StartNew();
    while (board.Position < EventCount && elapsed.Elapsed < catchUpBudget)
    {
        Frame();
        frames++;
        Thread.Sleep(frameTime);
    }

    await producer;

    // The loop can finish before the last head reaches the subscribers, because the frames read the log, not the
    // signal. Wait until every head announced so far has been delivered, so the checks below see the final delivery.
    await notifier.QuiesceAsync();
    Console.WriteLine($"The view reached seq {board.Position} (score {board.Score}) in {frames} frames, folding on the main thread only.");
    var frameLoopHead = watermark.Latest;

    // A UI app has no frame loop: work runs on its UI thread only when something posts it there. MainThreadQueue
    // stands in for the toolkit's dispatcher, and this thread plays the UI thread from here to the teardown.
    using var uiThread = new MainThreadQueue();
    var uiWatermark = new HeadWatermark();
    var uiBoard = new ScoreBoard(Environment.CurrentManagedThreadId);

    #region scenario-dispatcher
    // Runs on the UI thread. It folds one bounded page read from the view's own position. While the view is still
    // below the newest head, it posts itself again, so a batch larger than one page is folded to the end with no
    // frame loop, and the UI thread handles its other work between the pages.
    void CatchUp(object? state)
    {
        if (uiWatermark.Latest <= uiBoard.Position)
            return; // a merged or repeated request: nothing new

        var page = store.ReadFrom(uiBoard.Position, MaxEventsPerFrame);
        foreach (var @event in page)
            uiBoard.Apply(@event);

        if (page.Count > 0 && uiWatermark.Latest > uiBoard.Position)
            uiThread.Post(CatchUp, null);
    }

    // The callback runs in the notifier's background loop. It raises the watermark and posts a request to catch up,
    // never the events, and returns at once.
    using var uiSubscription = notifier.Subscribe(head =>
    {
        uiWatermark.Raise(head);
        uiThread.Post(CatchUp, null);
    });
    new Replayer(store).Rebuild(uiBoard);
    #endregion

    // One append of a batch larger than a page: the notifier announces its head once, so one request is posted.
    var batch = Enumerable.Range(0, EventCount)
        .Select(_ => new EventData { StreamId = "arena", Kind = ScoreKinds.Gained, Payload = ScoreKinds.Payload(PointsPerEvent), SchemaVersion = 1 })
        .ToArray();
    store.Append(batch);
    var uiCaughtUp = uiThread.RunUntil(() => uiBoard.Position == 2 * EventCount, catchUpBudget);
    uiSubscription.Dispose();
    Console.WriteLine($"The UI view reached seq {uiBoard.Position} (score {uiBoard.Score}) from one batch of {EventCount}, with no frame loop.");

    #region scenario-teardown
    // Teardown on the happy path, after the producer's appends have finished, in this order; the using declarations
    // above repeat it on every other path, and a second Dispose does nothing. Disposing a subscription waits for its
    // callback if it is running, and no callback runs after. Disposing the store bars new appends, then drains the
    // notifier before it closes its connection, so no callback reads a closed store. The notifier goes last: the store
    // drains it but does not own it.
    subscription.Dispose();
    brokenPanel.Dispose();
    store.Dispose();
    await notifier.DisposeAsync();
    #endregion

    var reported = degradations.ToArray();
    Console.WriteLine($"The broken subscriber was reported {reported.Length} time(s), for example: {(reported.Length > 0 ? reported[0] : "(none)")}.");

    // Self-verify: the view caught up to every append with the right score; every fold ran on the main thread; the
    // watermark reached the head even though another subscriber threw on every delivery; each of those throws was
    // reported as a degradation of the notifier; and the UI view folded a batch larger than one page to its end on
    // the UI thread, with no frame loop.
    var ok = board.Position == EventCount
        && board.Score == EventCount * PointsPerEvent
        && board.AppliesOffMainThread == 0
        && frameLoopHead == EventCount
        && reported.Length >= 1
        && reported.All(d => d.Component == nameof(EventNotifier) && d.Reason.Contains("achievements", StringComparison.Ordinal))
        && uiCaughtUp
        && uiBoard.Position == 2 * EventCount
        && uiBoard.Score == 2 * EventCount * PointsPerEvent
        && uiBoard.AppliesOffMainThread == 0;
    if (!ok)
    {
        Console.Error.WriteLine(
            $"SAMPLE 22 FAILED: expected the view at seq {EventCount} with score {EventCount * PointsPerEvent}, no folds off the " +
            $"main thread, the watermark at {EventCount}, at least one EventNotifier degradation, and the UI view at seq " +
            $"{2 * EventCount} with no folds off the UI thread; got position={board.Position}, score={board.Score}, " +
            $"offMainThread={board.AppliesOffMainThread}, watermark={frameLoopHead}, degradations={reported.Length}, " +
            $"uiPosition={uiBoard.Position}, uiScore={uiBoard.Score}, uiOffThread={uiBoard.AppliesOffMainThread}.");
        return 1;
    }

    Console.WriteLine("OK: the notifier's callback only raised a watermark, and the main thread folded every new event itself.");
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}
