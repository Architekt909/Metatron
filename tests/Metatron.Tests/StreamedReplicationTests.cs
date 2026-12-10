using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using static Metatron.Tests.Fakes.ReplicationFixture;

namespace Metatron.Tests;

/// <summary>
/// The streamed raw-<c>.db</c> base snapshot (Metatron ADR-0072, superseding ADR-0059) and the WAL-tail
/// single-open (ADR-0071). These are the guarding tests for the mechanism:
/// <list type="bullet">
/// <item><description>a base snapshot taken while appends flow concurrently restores the encrypted ledger, and its
/// contents match the source: the raw-byte base must carry the cipher's salt, and the base-to-frame seam must have
/// no gap and no overlap;</description></item>
/// <item><description>the read transaction (held for the full base read) keeps the base consistent under a
/// concurrent external checkpoint, which it refuses;</description></item>
/// <item><description>appends are NOT frozen while the base ship is in flight (liveness);</description></item>
/// <item><description>the base is delivered as a STREAM read in bounded chunks (no whole-file array / LOH);</description></item>
/// <item><description>the WAL-tail read from a frame boundary returns whole committed frames from a single open.</description></item>
/// </list>
/// </summary>
public sealed class StreamedReplicationTests
{
    private static readonly TimeSpan Timeout = Waits.HangCeiling;

    // The size of each read the chunk-recording sink makes from the base stream.
    private const int ChunkBytes = 16 * 1024;

    [Fact]
    [Trait("Category", "Release")] // 19 s on the Mac, suite of 2026-11-09
    public async Task Base_snapshot_under_concurrent_appends_restores_decrypts_and_matches_the_source()
    {
        // The first generation's base is captured while a second batch of appends flows concurrently; restoring the
        // encrypted ledger from that base and its frames must decrypt and reproduce every event exactly (count,
        // sequences, payloads). That proves the raw-byte base kept the cipher's salt, without which no page of the
        // restored file decrypts, and that the base-to-frame seam has no gap and no overlap.
        using var db = new TempDbPath();
        var inner = new InMemoryReplicationSink();
        using var sink = new GatedBaseSink(inner);
        var keys = new InMemoryKeyProvider();
        var options = Options(db.DbFile, sink);

        const int batch1 = 20;
        const int batch2 = 20;
        InMemoryReplicationSink frozen;

        await using (var notifier = new EventNotifier())
        {
            using var store = Open(options, keys, notifier);

            for (var i = 0; i < batch1; i++)
                store.Append(EventAt(i));

            // The base is released in finally: while it is parked, disposing the store waits on the pump forever, so a
            // failed assertion here must not leave it parked. Once released, the pump ships the -wal (batch1 + batch2)
            // as frames.
            try
            {
                // Wait until the pump's first base ship is in flight: it now holds the read-transaction pin and the
                // open .db handle. A base read taken under the write gate would freeze appends for this whole window.
                sink.WaitUntilBaseInFlight(Timeout).Should().BeTrue("the pump should start its base ship");

                // Append batch2 CONCURRENTLY with the in-flight base snapshot; it must COMPLETE (not freeze) — the base
                // read runs off the write gate, so these appends flow to the -wal while the base ships.
                var concurrentAppends = Task.Run(() =>
                {
                    for (var i = batch1; i < batch1 + batch2; i++)
                        store.Append(EventAt(i));
                });
                (await Task.WhenAny(concurrentAppends, Task.Delay(Timeout))).Should().BeSameAs(concurrentAppends,
                    "appends during the in-flight base snapshot must not freeze (the base reads off the write gate)");
                await concurrentAppends; // surface any append fault
            }
            finally
            {
                sink.ReleaseBase();
            }

            // Wait until every event is durably shipped to the FIRST generation, then freeze the sink image BEFORE
            // dispose's clean-checkpoint flush folds them into a fresh base (which would mask the concurrent path —
            // the same isolation the ADR-0042 realign test uses).
            await ReplicationWait.UntilAsync(
                store, s => s is { DurableSequence: batch1 + batch2, IsFaulted: false }, Timeout,
                "the pump ships every event to the first generation after the base completes");
            frozen = await SnapshotSinkAsync(inner);
        }

        // Restore from the FROZEN mid-flight image: the concurrent-append base + its frames, nothing else.
        WipeLocalDatabase(db.DbFile);
        (await SqliteEventStore.RestoreFromArchiveAsync(Options(db.DbFile, frozen))).Should().BeTrue();

        using var reopened = Reopen(db.DbFile, keys);
        reopened.VerifyIntegrity().IsValid.Should().BeTrue("the restored encrypted ledger's chain verifies");
        var restored = reopened.ReadFrom(0);
        restored.Should().HaveCount(batch1 + batch2, "no event was skipped or duplicated across the base<->frame seam");
        for (var i = 0; i < batch1 + batch2; i++)
        {
            restored[i].Sequence.Should().Be(i + 1, "sequences are exact and contiguous");
            restored[i].Payload.Should().Be(PayloadAt(i), $"event {i + 1}'s payload decrypts to exactly the source's");
        }
    }

    [Fact]
    [Trait("Category", "Release")] // 17 s on the Mac, suite of 2026-11-09
    public async Task A_concurrent_checkpoint_during_the_base_snapshot_cannot_corrupt_it()
    {
        // The read transaction IS the safety mechanism: it pins a WAL snapshot for the FULL base read, so a
        // checkpoint cannot truncate/advance the -wal under the copy. Force an external checkpoint(TRUNCATE) WHILE
        // the base ship is in flight and prove the generation still restores whole — not a comment, a guard.
        using var db = new TempDbPath();
        var inner = new InMemoryReplicationSink();
        using var sink = new GatedBaseSink(inner);
        var keys = new InMemoryKeyProvider();
        var options = Options(db.DbFile, sink);

        const int count = 40;
        InMemoryReplicationSink frozen;
        IReadOnlyList<EventEnvelope> source;

        await using (var notifier = new EventNotifier())
        {
            using var store = Open(options, keys, notifier);
            sink.WaitUntilBaseInFlight(Timeout).Should().BeTrue("the pump should start its base ship");

            // Appended while the base is in flight, so the -wal holds frames: a TRUNCATE of an empty -wal waits for no reader.
            for (var i = 0; i < count; i++)
                store.Append(EventAt(i));
            source = store.ReadFrom(0);

            // An out-of-band TRUNCATE checkpoint on a separate connection while the base read holds its
            // read-transaction pin. The pin keeps a reader on the WAL, so the truncation is refused (busy) and the
            // -wal the pump tracks is not cut out from under its offset: the base stays consistent.
            // The base is released in finally: while it is parked, disposing the store waits on the pump forever, so a
            // failed assertion here must not leave it parked.
            try
            {
                ExternalTruncateCheckpoint(db.DbFile, busyTimeoutMs: 0).Should().BeTrue(
                    "the base read's pinned read transaction must make SQLite refuse the TRUNCATE checkpoint as busy");
            }
            finally
            {
                sink.ReleaseBase();
            }

            await ReplicationWait.UntilAsync(
                store, s => s is { DurableSequence: count, IsFaulted: false }, Timeout,
                "the pump ships every event despite the concurrent checkpoint");
            frozen = await SnapshotSinkAsync(inner);
        }

        WipeLocalDatabase(db.DbFile);
        (await SqliteEventStore.RestoreFromArchiveAsync(Options(db.DbFile, frozen))).Should().BeTrue();

        using var reopened = Reopen(db.DbFile, keys);
        reopened.VerifyIntegrity().IsValid.Should().BeTrue("the base captured under a concurrent checkpoint restores to a valid chain");
        reopened.ReadFrom(0).Should().Equal(source, "every event survives, unchanged, a checkpoint that raced the base snapshot");
    }

    [Fact]
    [Trait("Category", "Release")] // 23 s on the Mac, suite of 2026-11-09
    public async Task The_base_is_streamed_in_bounded_chunks_never_one_whole_file_array()
    {
        // No ~2 GB / Large-Object-Heap ceiling (ADR-0072): the base arrives as a stream over the database file, never
        // as one buffer holding the whole file. ADR-0072 has no other black-box observable, so the recording sink
        // pins the mechanism: no base it receives is a MemoryStream (a whole-file buffer), and the base spans more
        // than one chunk, so it is large enough that buffering it whole would matter. The ledger still restores.
        using var db = new TempDbPath();
        var inner = new InMemoryReplicationSink();
        var sink = new ChunkRecordingSink(inner, ChunkBytes);
        var keys = new InMemoryKeyProvider();
        var options = Options(db.DbFile, sink);

        // Enough rows that the checkpointed base .db spans several chunks. They go in through the batch append, which
        // writes the same rows (so the same base) as single appends, in one commit per batch instead of one fsync'd
        // commit per event: this test is about how the base is delivered, not about per-append commits.
        const int count = 1500;
        const int appendBatchSize = 100;
        IReadOnlyList<EventEnvelope> source;
        await using (var notifier = new EventNotifier())
        {
            using var store = Open(options, keys, notifier);
            for (var start = 0; start < count; start += appendBatchSize)
                store.Append([.. Enumerable.Range(start, appendBatchSize).Select(EventAt)]);
            source = store.ReadFrom(0);
        }

        sink.BaseStreamTypes.Should().NotBeEmpty("the pump ships at least one generation base")
            .And.OnlyContain(t => !typeof(MemoryStream).IsAssignableFrom(t), "a base handed over as a whole-file buffer defeats ADR-0072");
        sink.MaxBaseChunkCount.Should().BeGreaterThan(1, "the base is larger than one chunk, so buffering it whole would matter");

        WipeLocalDatabase(db.DbFile);
        (await SqliteEventStore.RestoreFromArchiveAsync(Options(db.DbFile, inner))).Should().BeTrue();

        using var reopened = Reopen(db.DbFile, keys);
        reopened.VerifyIntegrity().IsValid.Should().BeTrue("the chunk-streamed base restores to a valid chain");
        source.Should().HaveCount(count);
        reopened.ReadFrom(0).Should().Equal(source, "every event restores, unchanged, through the streamed base");
    }

    [Fact]
    [Trait("Category", "Release")] // 11 s on the Mac, suite of 2026-11-09
    public async Task A_custom_event_notifier_drives_replication_end_to_end()
    {
        // ADR-0068: replication is driven by the IEventNotifier PORT, not the concrete EventNotifier. A consumer's
        // own notifier (its own Subscribe, NO Quiesce) must wire up without throwing, drive the pump, and dispose
        // cleanly (the store's teardown-quiesce is an optional concrete capability, skipped for a custom notifier).
        using var db = new TempDbPath();
        var sink = new InMemoryReplicationSink();
        var keys = new InMemoryKeyProvider();
        var notifier = new CustomNotifier();

        const int count = 50;
        IReadOnlyList<EventEnvelope> source = [];
        var construct = () =>
        {
            using var store = Open(Options(db.DbFile, sink), keys, notifier);
            for (var i = 0; i < count; i++)
                store.Append(EventAt(i));
            source = store.ReadFrom(0);
        };
        construct.Should().NotThrow("a custom IEventNotifier whose Subscribe honors the contract is substitutable (ADR-0068)");

        WipeLocalDatabase(db.DbFile);
        (await SqliteEventStore.RestoreFromArchiveAsync(Options(db.DbFile, sink)))
            .Should().BeTrue("the custom notifier drove the pump to a durable generation");

        using var reopened = Reopen(db.DbFile, keys);
        reopened.VerifyIntegrity().IsValid.Should().BeTrue("the replica driven by a custom notifier restores to a valid chain");
        source.Should().HaveCount(count);
        reopened.ReadFrom(0).Should().Equal(source, "every event replicated, unchanged, under a custom IEventNotifier");
        notifier.SubscriberCount.Should().Be(0, "the pump unsubscribed from the custom notifier on dispose");
    }

    [Fact]
    public void Replication_refuses_a_null_notifier_with_an_actionable_message()
    {
        // A sink configured WITHOUT any notifier is fatal (the pump's Subscribe is its wake-up): fail loud and
        // actionable, not a silent never-replicate. (ADR-0068 relaxed the check from "must be EventNotifier" to
        // "must be a non-null IEventNotifier".)
        using var db = new TempDbPath();
        var options = Options(db.DbFile, new InMemoryReplicationSink());
        var keys = new InMemoryKeyProvider();

        var act = () => Open(options, keys, notifier: null);

        act.Should().Throw<InvalidOperationException>("durable replication needs a notifier to drive the pump")
            .WithMessage("*IEventNotifier*");
    }

    [Fact]
    public void Wal_tail_read_from_a_frame_boundary_returns_whole_committed_frames_from_one_open()
    {
        // ADR-0071: the -wal's length and its bytes come from one open handle, so a tail always ends where its bytes end.
        // A read starts at a frame boundary (the start, or where an earlier read ended) and ends after the last commit
        // frame, so it holds whole committed frames only.
        using var db = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        // No sink, so no pump, and WAL is the default journal mode: the -wal holds exactly what the appends wrote.
        using var store = Open(Options(db.DbFile), keys, notifier: null);
        for (var i = 0; i < 15; i++)
            store.Append(EventAt(i)); // well under the automatic checkpoint, so the frames accumulate

        var first = store.ReadWalTailUnderGate(WalCursor.Start).Tail;
        first.Broken.Should().BeFalse("a cursor at the start indexes every -wal");
        first.Bytes.Length.Should().Be(
            (int)WalLength(db.DbFile), "every append committed and none spilled, so the header and every frame are the whole -wal");

        for (var i = 15; i < 30; i++)
            store.Append(EventAt(i));

        // Where the first read ended is a frame boundary: the end of its last commit frame.
        var boundary = new WalCursor(first.Bytes.Length, first.Salts);
        var suffix = store.ReadWalTailUnderGate(boundary).Tail;
        var walLength = WalLength(db.DbFile);
        suffix.Broken.Should().BeFalse("the log kept the salts and the bytes the first read was read under");
        suffix.Bytes.Length.Should().Be(
            (int)(walLength - first.Bytes.Length), "the tail runs from the boundary to the end of the -wal it was read from");

        var whole = store.ReadWalTailUnderGate(WalCursor.Start).Tail;
        whole.Bytes.Should().Equal(
            [.. first.Bytes, .. suffix.Bytes], "the read from the boundary returns exactly the frames written after it");
    }

    // --- helpers ---

    private static EventData EventAt(int i) => Event(PayloadAt(i));

    private static long WalLength(string dbFile) => new FileInfo(dbFile + "-wal").Length;

    private static string PayloadAt(int i) => $$"""{"n":{{i}}}""";

    // A sink that parks the FIRST base ship (the first-generation snapshot) so the test can drive concurrency
    // WHILE the base is in flight; every other call (later base puts, frames, reads) passes straight through.
    private sealed class GatedBaseSink(IDurableReplicationSink inner) : DelegatingReplicationSink(inner), IDisposable
    {
        private readonly ManualResetEventSlim _baseInFlight = new(false);
        private readonly ManualResetEventSlim _release = new(false);
        private int _basePuts;

        public bool WaitUntilBaseInFlight(TimeSpan timeout) => _baseInFlight.Wait(timeout);

        public void ReleaseBase() => _release.Set();

        public void Dispose()
        {
            _baseInFlight.Dispose();
            _release.Dispose();
        }

        public override Task PutBaseAsync(string generation, Stream snapshot, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _basePuts) == 1)
            {
                _baseInFlight.Set();
                _release.Wait(CancellationToken.None); // hold the base ship in flight until the test releases it
            }

            return base.PutBaseAsync(generation, snapshot, cancellationToken);
        }
    }

    // A sink that records the type of each base stream it is handed and reads it in fixed-size chunks, recording the
    // largest chunk count, then replays the bytes to the inner sink.
    private sealed class ChunkRecordingSink(IDurableReplicationSink inner, int chunkSize) : DelegatingReplicationSink(inner)
    {
        private readonly List<Type> _baseStreamTypes = [];

        public int MaxBaseChunkCount { get; private set; }

        public IReadOnlyList<Type> BaseStreamTypes
        {
            get { lock (_baseStreamTypes) return [.. _baseStreamTypes]; }
        }

        public override async Task PutBaseAsync(string generation, Stream snapshot, CancellationToken cancellationToken = default)
        {
            lock (_baseStreamTypes)
                _baseStreamTypes.Add(snapshot.GetType());
            using var buffer = new MemoryStream();
            var chunk = new byte[chunkSize];
            var count = 0;
            int read;
            while ((read = await snapshot.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                count++;
                buffer.Write(chunk, 0, read);
            }

            MaxBaseChunkCount = Math.Max(MaxBaseChunkCount, count);
            buffer.Position = 0;
            await base.PutBaseAsync(generation, buffer, cancellationToken).ConfigureAwait(false);
        }
    }

    // A consumer-style IEventNotifier: its own synchronous Subscribe/coalescing-free delivery, NO Quiesce. Proves
    // the pump drives off the PORT (ADR-0068). NotifyAppended just wakes subscribers (the pump's callback only
    // releases a semaphore), so synchronous delivery on the append thread is safe.
    private sealed class CustomNotifier : IEventNotifier
    {
        private readonly Lock _gate = new();
        private readonly List<Action<long>> _subscribers = [];

        public int SubscriberCount
        {
            get { lock (_gate) return _subscribers.Count; }
        }

        public void NotifyAppended(long headSequence)
        {
            Action<long>[] snapshot;
            lock (_gate)
                snapshot = [.. _subscribers];
            foreach (var subscriber in snapshot)
                subscriber(headSequence);
        }

        public IDisposable Subscribe(Action<long> onAdvanced)
        {
            lock (_gate)
                _subscribers.Add(onAdvanced);
            return new Subscription(this, onAdvanced);
        }

        private sealed class Subscription(CustomNotifier owner, Action<long> subscriber) : IDisposable
        {
            public void Dispose()
            {
                lock (owner._gate)
                    owner._subscribers.Remove(subscriber);
            }
        }
    }
}
