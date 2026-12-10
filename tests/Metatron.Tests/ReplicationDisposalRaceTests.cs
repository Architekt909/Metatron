using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using static Metatron.Tests.Fakes.ReplicationFixture;

namespace Metatron.Tests;

/// <summary>
/// Disposal-race regression for durable replication (Metatron ADR-0029). On
/// <see cref="SqliteEventStore.Dispose"/> the replication pump runs a FINAL FLUSH (a clean checkpoint + base
/// snapshot) while the writer connection is still open, so replication is durable up to close. The hazard: an
/// append on another thread could pass the pre-gate disposed check, win the write gate AFTER that final flush
/// shipped, and commit a row the replica never receives — local-durable but not replica-durable. The store sets a
/// <c>_closing</c> flag UNDER the write gate BEFORE the flush and re-checks it inside both append gates, so any
/// append that arrives once closing has begun fails closed (<see cref="ObjectDisposedException"/>) instead of
/// committing past the flush.
/// </summary>
public sealed class ReplicationDisposalRaceTests
{
    [Fact]
    public async Task An_append_that_races_pump_shutdown_is_rejected_so_nothing_commits_past_the_final_flush()
    {
        using var db = new TempDbPath();
        var inner = new InMemoryReplicationSink();
        // The sink BLOCKS inside the dispose-time final flush (its PutBaseAsync), holding the pump mid-shutdown
        // with the writer connection still OPEN and the write gate FREE — exactly the disposal-race window. While it is
        // parked there, _closing is already set but _disposed is not, so a racing append can win the gate.
        using var sink = new BlockingFinalFlushSink(inner);
        var keys = new InMemoryKeyProvider();

        const int appended = 20;

        await using var notifier = new EventNotifier();
        var store = Open(Options(db.DbFile, sink), keys, notifier);

        for (var i = 0; i < appended; i++)
            store.Append(Event($$"""{"i":{{i}}}"""));

        // Let the pump ship every appended event BEFORE we arm/dispose, so the run's frames are durable and the
        // ONLY thing the race could lose is the late append (the point of the test). Generous deadline: the pump's
        // loop runs on the thread pool, which a saturated parallel suite can starve (same reason as the
        // final-flush wait below) — a healthy run returns the instant the tail is durable.
        await ReplicationWait.UntilAsync(
            store, s => s.DurableSequence == appended, TimeSpan.FromSeconds(60), "the pump should ship the appended events before dispose");
        var source = store.ReadFrom(0);

        // Arm the sink so the NEXT base put — the dispose-time final flush — parks the pump mid-shutdown.
        sink.ArmBlockOnNextBasePut();

        // Dispose on a DEDICATED thread (not the thread pool, which a parallel suite can saturate) so the dispose
        // call itself is never starved; it parks inside the pump's final flush on the blocking sink.
        var disposeThread = new Thread(store.Dispose) { IsBackground = true };
        disposeThread.Start();

        // Generous timeout: the pump's loop runs on the thread pool, which a loaded parallel suite can starve, so
        // reaching the final-flush base put can lag well past a few seconds.
        sink.WaitUntilInFinalFlush(TimeSpan.FromSeconds(60))
            .Should().BeTrue("the pump's final flush should reach the blocking sink so the dispose race window is open");

        // THE RACE: the store is closing (final flush in progress) but not yet disposed. An append here must fail
        // CLOSED — committing now would land a row past the pump's already-shipped final tail, never
        // replicated. Without the closing flag this append would win the free write gate, see _disposed == false,
        // and commit past the final flush.
        var lateAppend = () => store.Append(Event("""{"late":true}"""));
        lateAppend.Should().Throw<ObjectDisposedException>(
            "an append that races pump shutdown must be rejected, never commit past the final flush");

        // Let the final flush complete and the dispose finish.
        sink.Release();
        disposeThread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue("dispose completes once the final flush is released");

        // Restore from the replica and prove it holds EXACTLY the events appended before dispose — the rejected
        // late append left no orphan row that the replica is missing.
        WipeLocalDatabase(db.DbFile);
        (await SqliteEventStore.RestoreFromArchiveAsync(Options(db.DbFile, inner))).Should().BeTrue();

        using var reopened = Reopen(db.DbFile, keys);
        reopened.VerifyIntegrity().IsValid.Should().BeTrue("the restored chain verifies");
        source.Should().HaveCount(appended);
        reopened.ReadFrom(0).Should().Equal(source,
            "the replica holds exactly the pre-dispose events — no row committed past the final flush");
    }

    // A sink that delegates to a real inner sink but BLOCKS a base put ONCE ARMED — holding the pump mid-shutdown
    // so a test can drive an append into the disposal-race window. The test arms the block right before disposing, so
    // the dispose-time final-flush base put is the one that parks (independent of how many base puts the pump did
    // during the run — a realign could add some). Frame appends and manifests pass straight through, so replication
    // progresses and the inner sink carries the completeness watermark the restore checks (ADR-0053).
    private sealed class BlockingFinalFlushSink(IDurableReplicationSink inner) : DelegatingReplicationSink(inner), IDisposable
    {
        private readonly ManualResetEventSlim _inFinalFlush = new(false);
        private readonly ManualResetEventSlim _release = new(false);
        private volatile bool _armed;

        // Arm AFTER the run's appends are shipped, immediately before Dispose, so only the final-flush base put
        // blocks (the pump's startup base put must pass through, or the store never finishes appending).
        public void ArmBlockOnNextBasePut() => _armed = true;

        public bool WaitUntilInFinalFlush(TimeSpan timeout) => _inFinalFlush.Wait(timeout);

        public void Release() => _release.Set();

        public override Task PutBaseAsync(string generation, Stream snapshot, CancellationToken cancellationToken = default)
        {
            if (_armed)
            {
                _armed = false; // park exactly one base put — the dispose-time final flush
                _inFinalFlush.Set();
                _release.Wait(CancellationToken.None); // the test, not the pump's token, controls release
            }

            return base.PutBaseAsync(generation, snapshot, cancellationToken);
        }

        public void Dispose()
        {
            _inFinalFlush.Dispose();
            _release.Dispose();
        }
    }
}
