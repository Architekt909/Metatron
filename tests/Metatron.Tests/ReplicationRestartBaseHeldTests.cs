using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using static Metatron.Tests.Fakes.ReplicationFixture;

namespace Metatron.Tests;

/// <summary>
/// A second proof that no replication base predates a write the pump shipped (ADR-0029, ADR-0053, ADR-0127), on two
/// roads other than a fault restart over a shred: the first generation a store opens over an archive, and a restart
/// over a partial truncation. Each fact copies the archive right after a base put and restores that copy.
/// </summary>
public sealed class ReplicationRestartBaseHeldTests
{
    // How long the pump may make no durable progress before a wait fails (ReplicationWait.UntilAsync): an idle timeout,
    // not a total wall clock.
    private static readonly TimeSpan CatchUpTimeout = TimeSpan.FromSeconds(30);

    // A deadline that only stops a test that hangs on a signal it waits for.
    private static readonly TimeSpan HangDeadline = TimeSpan.FromSeconds(60);

    // A checkpoint threshold no fact here reaches, so the pump never rotates on its own.
    private const long NoRotationThresholdBytes = 64L * 1024 * 1024;

    private const string StreamId = "s";

    [Fact]
    public async Task H1_The_first_generation_a_store_opens_holds_a_shred_an_earlier_store_shipped()
    {
        using var db = new TempDbPath();
        using var restored = new TempDbPath();
        var inner = new InMemoryReplicationSink();
        var keys = new InMemoryKeyProvider();
        const int events = 4;
        using (var seed = Open(Options(db.DbFile), keys, notifier: null))
        {
            for (var i = 0; i < events; i++)
                seed.Append(Event($$"""{"seed":{{i}}}"""));
        }

        var earlier = new CloseRefusingSink(inner);
        var later = new BaseCopyingSink(inner);
        Task<InMemoryReplicationSink> copyAtOpen;
        SqliteEventStore reopened;
        using (var reader = new SqliteConnectionFactory(Options(db.DbFile)).Open())
        using (var read = reader.BeginTransaction(deferred: true))
        {
            var notifier = new WakeOnDemandNotifier();
            // A busy timeout of 0, so the close's checkpoint reports the reader at once instead of waiting for it to end.
            using (var store = Open(Options(db.DbFile, earlier, NoRotationThresholdBytes, busyTimeoutMs: 0), keys, notifier))
            {
                await ReplicationWait.UntilAsync(store, s => s.DurableSequence == events, CatchUpTimeout, "the first generation reaches the seeded head");

                using (var select = reader.CreateCommand())
                {
                    select.Transaction = read;
                    // A deferred transaction takes its snapshot at its first read: this one, before the shred, which returns the head.
                    select.CommandText = "SELECT MAX(sequence) FROM events;";
                    select.ExecuteScalar();
                }

                store.Maintenance.ShredStreamKey(StreamId);
                var shredShipped = earlier.NextManifestPut();
                notifier.Wake();
                await shredShipped.WaitAsync(HangDeadline);

                // The reader keeps the close's checkpoint from folding the shred into the .db, and the sink takes nothing the
                // close offers: the shred is in the archive's frames and in the -wal, not in the .db.
                earlier.RefuseEveryPut();
            }

            copyAtOpen = later.RefuseNextFrameAppendAndCopyAfterNextBasePut();
            reopened = Open(Options(db.DbFile, later, NoRotationThresholdBytes), keys, new WakeOnDemandNotifier());
        }

        InMemoryReplicationSink copy;
        using (reopened)
            copy = await copyAtOpen.WaitAsync(HangDeadline);

        (await SqliteEventStore.RestoreFromArchiveAsync(Options(restored.DbFile, copy))).Should().BeTrue("the copy holds the open's base");
        using var restoredStore = Reopen(restored.DbFile, keys);
        restoredStore.ReadStream(StreamId).Select(e => e.Payload).Should().HaveCount(events).And.OnlyContain(
            p => p == ShreddedPayload.Json, "the first base the reopened store puts holds the shred the earlier store shipped");
    }

    [Fact]
    public async Task H2_A_restart_base_holds_a_partial_truncation_the_pump_was_shipping()
    {
        using var db = new TempDbPath();
        using var restored = new TempDbPath();
        var inner = new InMemoryReplicationSink();
        var keys = new InMemoryKeyProvider();
        const int events = 9;
        const long keepFrom = 4;

        await using (var notifier = new EventNotifier())
        {
            using var store = Open(Options(db.DbFile, inner, NoRotationThresholdBytes), keys, notifier);
            for (var i = 0; i < events; i++)
                store.Append(Event($$"""{"i":{{i}}}"""));
            await ReplicationWait.UntilAsync(store, s => s.DurableSequence == events, CatchUpTimeout, "the pump ships every event");
        }

        var sink = new BaseCopyingSink(inner);
        var wakes = new WakeOnDemandNotifier();
        InMemoryReplicationSink copy;
        using (var store = Open(Options(db.DbFile, sink, NoRotationThresholdBytes), keys, wakes))
        {
            await ReplicationWait.UntilAsync(store, s => s.DurableSequence == events, CatchUpTimeout, "the first generation reaches the head");
            store.Maintenance.TruncateBelow(keepFrom, keepFrom - 1);

            var copyAtRestart = sink.RefuseNextFrameAppendAndCopyAfterNextBasePut();
            wakes.Wake();
            copy = await copyAtRestart.WaitAsync(HangDeadline);
        }

        (await SqliteEventStore.RestoreFromArchiveAsync(Options(restored.DbFile, copy))).Should().BeTrue("the copy holds the restart's base");
        using var restoredStore = Reopen(restored.DbFile, keys);
        restoredStore.ReadFrom(0).Select(e => e.Sequence).Should().OnlyContain(
            sequence => sequence >= keepFrom, "the restart's base holds the truncation whose frames the pump was shipping");
    }

    // A notifier with one subscriber, the store's pump, which it wakes only when the test calls Wake.
    private sealed class WakeOnDemandNotifier : IEventNotifier
    {
        private Action<long>? _subscriber;
        private long _head;

        public void NotifyAppended(long headSequence) => Interlocked.Exchange(ref _head, headSequence);

        public void Wake() => Volatile.Read(ref _subscriber)?.Invoke(Interlocked.Read(ref _head));

        public IDisposable Subscribe(Action<long> onAdvanced)
        {
            Volatile.Write(ref _subscriber, onAdvanced);
            return new Unsubscribe(this);
        }

        private sealed class Unsubscribe(WakeOnDemandNotifier owner) : IDisposable
        {
            public void Dispose() => Volatile.Write(ref owner._subscriber, null);
        }
    }

    // A sink that signals the next manifest put once it is stored and, once armed, refuses every base, frame and manifest
    // put, so nothing a closing store offers reaches the archive.
    private sealed class CloseRefusingSink(IDurableReplicationSink inner) : DelegatingReplicationSink(inner)
    {
        private volatile bool _refusing;
        private TaskCompletionSource? _nextManifestPut;

        public void RefuseEveryPut() => _refusing = true;

        public Task NextManifestPut()
        {
            var put = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _nextManifestPut, put);
            return put.Task;
        }

        public override Task PutBaseAsync(string generation, Stream snapshot, CancellationToken cancellationToken = default) =>
            _refusing ? Refused() : base.PutBaseAsync(generation, snapshot, cancellationToken);

        public override Task AppendFramesAsync(string generation, ReadOnlyMemory<byte> frames, CancellationToken cancellationToken = default) =>
            _refusing ? Refused() : base.AppendFramesAsync(generation, frames, cancellationToken);

        public override async Task PutManifestAsync(string generation, ReplicationManifest manifest, CancellationToken cancellationToken = default)
        {
            if (_refusing)
            {
                await Refused();
                return;
            }

            await base.PutManifestAsync(generation, manifest, cancellationToken);
            Interlocked.Exchange(ref _nextManifestPut, null)?.SetResult();
        }

        // A faulted task, the way a real sink's failed I/O surfaces, not a synchronous throw.
        private static Task Refused() => Task.FromException(new IOException("the sink refuses every put of a closing store"));
    }

    // A sink that, once armed, refuses the next frame append and hands the test a copy of the archive taken as soon as
    // the next base put is stored, before the pump goes on.
    private sealed class BaseCopyingSink(IDurableReplicationSink inner) : DelegatingReplicationSink(inner)
    {
        private int _refuseNextFrameAppend;
        private TaskCompletionSource<InMemoryReplicationSink>? _copy;

        public Task<InMemoryReplicationSink> RefuseNextFrameAppendAndCopyAfterNextBasePut()
        {
            var copy = new TaskCompletionSource<InMemoryReplicationSink>(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _copy, copy);
            Volatile.Write(ref _refuseNextFrameAppend, 1);
            return copy.Task;
        }

        // A faulted task, the way a real sink's failed I/O surfaces, not a synchronous throw.
        public override Task AppendFramesAsync(string generation, ReadOnlyMemory<byte> frames, CancellationToken cancellationToken = default) =>
            Interlocked.Exchange(ref _refuseNextFrameAppend, 0) == 1
                ? Task.FromException(new IOException("the sink refuses this frame append"))
                : base.AppendFramesAsync(generation, frames, cancellationToken);

        public override async Task PutBaseAsync(string generation, Stream snapshot, CancellationToken cancellationToken = default)
        {
            await base.PutBaseAsync(generation, snapshot, cancellationToken);
            if (Interlocked.Exchange(ref _copy, null) is not { } copy)
                return;

            try
            {
                copy.SetResult(await SnapshotSinkAsync(this));
            }
            catch (Exception ex)
            {
                // The test that awaits the copy sees why it failed; the base put itself succeeded.
                copy.SetException(ex);
            }
        }
    }
}
