using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using static Metatron.Tests.Fakes.ReplicationFixture;

namespace Metatron.Tests;

/// <summary>
/// How a replicating store's lifecycle treats its replica (Metatron ADR-0029, ADR-0082): the async close gives the same
/// "durable up to close" guarantee as the synchronous one, a second close on either path is a no-op that never ships a
/// second final flush, and the space-reclaim maintenance door refuses to run while a pump is live, because it would
/// reset the WAL the pump tracks by offset.
/// </summary>
public sealed class ReplicationLifecycleTests
{
    // Max time the async pump may make NO progress before we treat it as stalled (see ReplicationWait.UntilAsync).
    private static readonly TimeSpan CatchUpTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task DisposeAsync_final_flushes_replication_durably_up_to_close()
    {
        // ADR-0082: the async close path (SqliteEventStore : IAsyncDisposable) must give the SAME "durable up to
        // dispose" guarantee as the synchronous Dispose. Awaiting the store's DisposeAsync completes the pump's
        // final WAL flush, so every event appended before close survives a wiped disk — Dispose BLOCKS a thread on
        // that flush, DisposeAsync AWAITS it (same durability, without parking a pool thread on the async work).
        using var db = new TempDbPath();
        using var replica = new TempDirectory("metatron-replica-");
        var sink = new FileSystemReplicationSink(replica.Path);
        var keys = new InMemoryKeyProvider();

        IReadOnlyList<EventEnvelope> source;
        await using (var notifier = new EventNotifier())
        {
            // `await using` the store selects SqliteEventStore.DisposeAsync (the async close), NOT Dispose.
            await using (var store = Open(Options(db.DbFile, sink), keys, notifier))
            {
                for (var i = 0; i < 75; i++)
                    store.Append(Event($$"""{"i":{{i}}}"""));
                source = store.ReadFrom(0);
            } // store.DisposeAsync() runs here: it AWAITED the pump's final flush before the connection closed.
        }

        WipeLocalDatabase(db.DbFile);
        (await SqliteEventStore.RestoreFromArchiveAsync(Options(db.DbFile, sink)))
            .Should().BeTrue("DisposeAsync's awaited final flush shipped a complete generation to the sink");

        using var reopened = Reopen(db.DbFile, keys);
        reopened.VerifyIntegrity().IsValid.Should().BeTrue("the async-closed store's replicated chain verifies after a wiped disk");
        source.Should().HaveCount(75);
        reopened.ReadFrom(0).Should().Equal(source, "every event appended before DisposeAsync is durably replicated and restored");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Closing_twice_across_the_sync_and_async_paths_final_flushes_exactly_once(bool asyncFirst)
    {
        // A store implementing BOTH IDisposable and IAsyncDisposable must tolerate either — or both — being called,
        // in either order (a defensive host or a framework may do so). The second close is a guarded no-op
        // (ADR-0082): it never throws and never runs a second final flush, which would ship a second base.
        using var db = new TempDbPath();
        var sink = new BasePutCountingSink(new InMemoryReplicationSink());
        var keys = new InMemoryKeyProvider();

        await using var notifier = new EventNotifier();
        var store = Open(Options(db.DbFile, sink), keys, notifier);
        store.Append(Event("""{"i":0}"""));
        // Let the pump settle (its first base and the frame shipped), so the only base put a close can cause is the
        // final flush.
        await ReplicationWait.UntilAsync(store, s => s.DurableSequence == 1, CatchUpTimeout, "the pump ships the one event");
        var basePutsBeforeClose = sink.BasePuts;

        await CloseAsync(store, asyncFirst);
        var basePutsAfterFirstClose = sink.BasePuts;
        var secondClose = async () => await CloseAsync(store, !asyncFirst);

        await secondClose.Should().NotThrowAsync("a second close, on either path, is an idempotent no-op");
        (basePutsAfterFirstClose - basePutsBeforeClose).Should().Be(1, "the first close final-flushes one checkpointed base");
        sink.BasePuts.Should().Be(basePutsAfterFirstClose, "the second close must not run a second final flush");
    }

    [Fact]
    public async Task Reclaim_refuses_to_run_while_replication_is_active_so_it_cannot_corrupt_the_replica()
    {
        using var db = new TempDbPath();
        using var replica = new TempDirectory("metatron-replica-");
        var sink = new FileSystemReplicationSink(replica.Path);
        var keys = new InMemoryKeyProvider();

        await using var notifier = new EventNotifier();
        using var store = Open(Options(db.DbFile, sink), keys, notifier);
        store.Append(Event("""{"v":1}"""));

        // VACUUM + WAL truncation would reset the WAL the pump tracks by offset -> replica corruption (ADR-0029):
        // the maintenance door must refuse while a pump is live, with an actionable message.
        var reclaim = store.Maintenance.Reclaim;
        reclaim.Should().Throw<InvalidOperationException>("space reclaim must refuse to run under an active replication pump")
            .WithMessage("*replication*");
    }

    private static async Task CloseAsync(SqliteEventStore store, bool viaDisposeAsync)
    {
        if (viaDisposeAsync)
            await store.DisposeAsync();
        else
            store.Dispose();
    }

    // A sink that counts the base snapshots it is handed and forwards every call, manifests included, to a real inner
    // sink.
    private sealed class BasePutCountingSink(IDurableReplicationSink inner) : DelegatingReplicationSink(inner)
    {
        private int _basePuts;

        public int BasePuts => Volatile.Read(ref _basePuts);

        public override Task PutBaseAsync(string generation, Stream snapshot, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _basePuts);
            return base.PutBaseAsync(generation, snapshot, cancellationToken);
        }
    }
}
