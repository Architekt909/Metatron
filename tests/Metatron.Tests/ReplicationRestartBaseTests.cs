using System.Collections.Concurrent;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Microsoft.Data.Sqlite;
using static Metatron.Tests.Fakes.ReplicationFixture;

namespace Metatron.Tests;

/// <summary>
/// The base a restarted replication generation starts from, and the pump's attempt budget (ADR-0029, ADR-0053,
/// ADR-0127). A restart's base holds every write the pump shipped before it, writes that add no event included, and the
/// failed attempts that fault the pump add up across passes until a pass ships its frames and their manifest. Every
/// fact drives a replicating store woken only by the test, and reads the archive through a copy of its sink.
/// </summary>
public sealed class ReplicationRestartBaseTests
{
    // How long the pump may make no durable progress before a wait fails (ReplicationWait.UntilAsync): an idle timeout,
    // not a total wall clock.
    private static readonly TimeSpan CatchUpTimeout = TimeSpan.FromSeconds(30);

    // A deadline that only stops a test that hangs on a copy it waits for.
    private static readonly TimeSpan HangDeadline = TimeSpan.FromSeconds(60);

    // A checkpoint threshold no fact here reaches, so the pump never rotates on its own.
    private const long NoRotationThresholdBytes = 64L * 1024 * 1024;

    // An outside checkpoint may find the -wal busy. This waits out a base snapshot that is closing, not one the pump keeps
    // open.
    private const int OutsideCheckpointBusyTimeoutMs = 2000;

    private const int Seeded = 6;
    private const string StreamId = "s";
    private const string OtherStreamId = "other";

    [Fact]
    public async Task R01_A_restart_base_holds_a_stream_key_shred_the_pump_was_shipping()
    {
        using var db = new TempDbPath();
        using var restored = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        var sink = new RestartCopyingSink(new InMemoryReplicationSink());
        var notifier = new ManualWakeNotifier();
        SeedEvents(db.DbFile, keys, Seeded);

        InMemoryReplicationSink copy;
        using (var store = await OpenReplicatingAsync(db.DbFile, sink, keys, notifier))
        {
            store.Maintenance.ShredStreamKey(StreamId);
            copy = await CopyAtTheRestartBaseAsync(sink, notifier);
        }

        (await SqliteEventStore.RestoreFromArchiveAsync(Options(restored.DbFile, copy))).Should().BeTrue("the copy holds the restart's base");
        using var reopened = Reopen(restored.DbFile, keys);
        reopened.ReadStream(StreamId).Select(e => e.Payload).Should().HaveCount(Seeded).And.OnlyContain(
            p => p == ShreddedPayload.Json, "the restart's base holds the shred whose frames the pump was shipping");
    }

    [Fact]
    public async Task R02_A_restart_base_holds_a_payload_rewrite_the_pump_was_shipping()
    {
        using var db = new TempDbPath();
        using var restored = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        var sink = new RestartCopyingSink(new InMemoryReplicationSink());
        var notifier = new ManualWakeNotifier();
        const long rewritten = 3;
        const string redaction = """{"redacted":true}""";
        SeedEvents(db.DbFile, keys, Seeded);

        InMemoryReplicationSink copy;
        using (var store = await OpenReplicatingAsync(db.DbFile, sink, keys, notifier))
        {
            store.Maintenance.RewritePayload(rewritten, redaction);
            copy = await CopyAtTheRestartBaseAsync(sink, notifier);
        }

        (await SqliteEventStore.RestoreFromArchiveAsync(Options(restored.DbFile, copy))).Should().BeTrue("the copy holds the restart's base");
        using var reopened = Reopen(restored.DbFile, keys);
        reopened.ReadBySequence(rewritten)!.Payload.Should().Be(
            redaction, "the restart's base holds the rewrite whose frames the pump was shipping");
    }

    [Fact]
    public async Task R03_A_reader_on_an_older_snapshot_stalls_a_restart_without_a_base_or_a_fault_until_it_ends()
    {
        using var db = new TempDbPath();
        var inner = new InMemoryReplicationSink();
        var sink = new RestartCopyingSink(inner);
        var keys = new InMemoryKeyProvider();
        var notifier = new ManualWakeNotifier();
        SeedEvents(db.DbFile, keys, Seeded);

        using var store = await OpenReplicatingAsync(db.DbFile, sink, keys, notifier);
        var basesBefore = await GenerationsWithABaseAsync(inner);
        var checkpoints = new RestartCheckpoints(store);

        long appended;
        using (var reader = BeginRead(db.DbFile))
        {
            appended = store.Append(Event("""{"after":"the reader's snapshot"}""")).Sequence;
            sink.RefuseNextFramePut();
            notifier.Wake();
            await ReplicationWait.UntilAsync(
                store, _ => checkpoints.Busy >= WalReplicationPump.MaxShipAttempts, HangDeadline,
                "a reader keeps the restart's checkpoint busy for more retries than the attempt budget without a fault");

            (await GenerationsWithABaseAsync(inner)).Should().Equal(basesBefore, "a restart puts no base while a reader keeps its checkpoint busy");
            store.GetReplicationStatus()!.IsFaulted.Should().BeFalse("a reader stalls replication and does not fault it");
        }

        var status = await ReplicationWait.UntilAsync(
            store, s => s.IsFaulted || s.DurableSequence == appended, CatchUpTimeout, "the pump catches up once the reader ends");
        status.IsFaulted.Should().BeFalse("the pump catches up once the reader ends, with no fault");
    }

    [Fact]
    public async Task R04_A_sink_that_refuses_every_frame_faults_the_pump_on_the_pass_that_spends_the_attempt_budget()
    {
        using var db = new TempDbPath();
        var sink = new FramesRefusingSink(new InMemoryReplicationSink());
        var keys = new InMemoryKeyProvider();
        var notifier = new ManualWakeNotifier();
        SeedEvents(db.DbFile, keys, Seeded);

        using var store = await OpenReplicatingAsync(db.DbFile, sink, keys, notifier);
        sink.RefuseFrames();
        for (var pass = 1; pass < WalReplicationPump.MaxShipAttempts; pass++)
        {
            (await AppendAndShipOnePassAsync(store, notifier, CatchUpTimeout)).IsFaulted.Should().BeFalse(
                $"refused pass {pass} of {WalReplicationPump.MaxShipAttempts} leaves attempts in the budget");
        }

        (await AppendAndShipOnePassAsync(store, notifier, CatchUpTimeout)).IsFaulted.Should().BeTrue(
            $"refused pass {WalReplicationPump.MaxShipAttempts} spends the attempt budget");
    }

    [Fact]
    public async Task R05_A_pass_whose_frames_and_manifest_are_accepted_starts_the_attempt_budget_again()
    {
        using var db = new TempDbPath();
        var sink = new FramesRefusingSink(new InMemoryReplicationSink());
        var keys = new InMemoryKeyProvider();
        var notifier = new ManualWakeNotifier();
        SeedEvents(db.DbFile, keys, Seeded);

        using var store = await OpenReplicatingAsync(db.DbFile, sink, keys, notifier);
        sink.RefuseFrames();
        (await AppendAndShipOnePassAsync(store, notifier, CatchUpTimeout)).IsFaulted.Should().BeFalse("one refused pass leaves attempts in the budget");

        sink.AcceptFrames();
        (await AppendAndShipOnePassAsync(store, notifier, CatchUpTimeout)).IsFaulted.Should().BeFalse("the sink accepts this pass's frames and manifest");

        sink.RefuseFrames();
        for (var pass = 1; pass < WalReplicationPump.MaxShipAttempts; pass++)
        {
            (await AppendAndShipOnePassAsync(store, notifier, CatchUpTimeout)).IsFaulted.Should().BeFalse(
                $"refused pass {pass} after the accepted one counts from an empty budget");
        }
    }

    [Fact]
    public async Task R06_A_sink_that_accepts_frames_and_refuses_every_manifest_faults_the_pump_within_the_attempt_budget()
    {
        using var db = new TempDbPath();
        var sink = new ManifestsRefusingSink(new InMemoryReplicationSink());
        var keys = new InMemoryKeyProvider();
        var notifier = new ManualWakeNotifier();
        SeedEvents(db.DbFile, keys, Seeded);

        using var store = await OpenReplicatingAsync(db.DbFile, sink, keys, notifier);
        sink.RefuseManifests();
        var status = store.GetReplicationStatus()!;
        for (var pass = 1; pass <= WalReplicationPump.MaxShipAttempts; pass++)
            status = await AppendAndShipOnePassAsync(store, notifier, CatchUpTimeout);

        status.IsFaulted.Should().BeTrue(
            $"a pass whose manifest the sink refuses acknowledges nothing, so {WalReplicationPump.MaxShipAttempts} such passes spend the attempt budget");
    }

    [Fact]
    public async Task R07_A_restart_puts_no_base_while_a_reader_on_the_newest_snapshot_keeps_the_wal_from_being_truncated()
    {
        using var db = new TempDbPath();
        using var restored = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        var sink = new RestartCopyingSink(new InMemoryReplicationSink());
        var notifier = new ManualWakeNotifier();
        SeedEvents(db.DbFile, keys, Seeded);

        InMemoryReplicationSink copy;
        bool truncatedBeforeTheBase;
        using (var store = await OpenReplicatingAsync(db.DbFile, sink, keys, notifier))
        {
            store.Maintenance.ShredStreamKey(StreamId);
            var checkpoints = new RestartCheckpoints(store);
            var copyAtTheBase = sink.CopyAfterNextBasePut();
            // A reader on the newest snapshot lets the checkpoint copy every frame but not truncate the -wal.
            using (BeginRead(db.DbFile))
            {
                sink.RefuseNextFramePut();
                notifier.Wake();
                await checkpoints.FirstBusy.WaitAsync(HangDeadline);
            }

            copy = await copyAtTheBase.WaitAsync(HangDeadline);
            truncatedBeforeTheBase = checkpoints.LastTruncated;
        }

        truncatedBeforeTheBase.Should().BeTrue("the checkpoint before the restart's base truncated the -wal");
        (await SqliteEventStore.RestoreFromArchiveAsync(Options(restored.DbFile, copy))).Should().BeTrue("the copy holds the restart's base");
        using var reopened = Reopen(restored.DbFile, keys);
        reopened.ReadStream(StreamId).Select(e => e.Payload).Should().HaveCount(Seeded).And.OnlyContain(
            p => p == ShreddedPayload.Json, "the restart's base holds the shred");
    }

    [Fact]
    public async Task R08_Failed_attempts_at_open_do_not_count_against_the_first_refused_pass()
    {
        using var db = new TempDbPath();
        var sink = new FramesRefusingSink(new ListingsFailingSink(new InMemoryReplicationSink(), WalReplicationPump.MaxShipAttempts - 1));
        var keys = new InMemoryKeyProvider();
        var notifier = new ManualWakeNotifier();
        SeedEvents(db.DbFile, keys, Seeded);

        using var store = await OpenReplicatingAsync(db.DbFile, sink, keys, notifier);
        sink.RefuseFrames();

        (await AppendAndShipOnePassAsync(store, notifier, CatchUpTimeout)).IsFaulted.Should().BeFalse(
            "the attempts the start spent are not left in the budget of the first refused pass");
    }

    [Fact]
    public async Task R09_An_outside_checkpoint_that_empties_the_wal_before_the_first_capture_leaves_no_durable_event_unshipped()
    {
        using var db = new TempDbPath();
        using var restored = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        var sink = new InMemoryReplicationSink();
        var notifier = new ManualWakeNotifier();

        using var store = await OpenAfterFirstBaseAsync(Options(db.DbFile, sink, NoRotationThresholdBytes), keys, notifier);
        using var outsideCheckpointRan = new ManualResetEventSlim();
        // Holds the pump before its next capture, the startup pass's own included, until the -wal has been emptied.
        store.ReplicationPump!.BeforeShipPassForTests = () => outsideCheckpointRan.Wait(HangDeadline);
        try
        {
            store.Append(Event("""{"first":true}"""));
            ExternalTruncateCheckpoint(db.DbFile, OutsideCheckpointBusyTimeoutMs);
        }
        finally
        {
            outsideCheckpointRan.Set();
        }

        notifier.Wake();
        var durable = (await ReplicationWait.UntilAsync(
            store, s => s.DurableSequence >= 1, CatchUpTimeout, "the pump reports the event durable")).DurableSequence;

        var copy = await SnapshotSinkAsync(sink);
        (await SqliteEventStore.RestoreFromArchiveAsync(Options(restored.DbFile, copy))).Should().BeTrue("the copy holds a base");
        using var reopened = Reopen(restored.DbFile, keys);
        reopened.LastSequence.Should().BeGreaterThanOrEqualTo(durable, "a restore of the archive reaches every event the status reported durable");
    }

    [Fact]
    public async Task R10_An_outside_checkpoint_that_empties_the_wal_of_a_shred_before_the_first_capture_leaves_the_shred_in_the_archive()
    {
        using var db = new TempDbPath();
        using var restored = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        var sink = new InMemoryReplicationSink();
        var notifier = new ManualWakeNotifier();
        SeedEvents(db.DbFile, keys, Seeded);
        // An event on a stream that already has its key, so the append below writes no key of its own.
        SeedEvents(db.DbFile, keys, 1, OtherStreamId);

        using var store = await OpenReplicatingAsync(db.DbFile, sink, keys, notifier, Seeded + 1);
        store.Maintenance.ShredStreamKey(StreamId);
        ExternalTruncateCheckpoint(db.DbFile, OutsideCheckpointBusyTimeoutMs);
        var appended = store.Append(Event("""{"after":"the shred"}""") with { StreamId = OtherStreamId }).Sequence;
        notifier.Wake();
        await ReplicationWait.UntilAsync(
            store, s => s.DurableSequence >= appended, CatchUpTimeout, "the pump reports the event after the shred durable");

        var copy = await SnapshotSinkAsync(sink);
        (await SqliteEventStore.RestoreFromArchiveAsync(Options(restored.DbFile, copy))).Should().BeTrue("the copy holds a base");
        using var reopened = Reopen(restored.DbFile, keys);
        reopened.ReadStream(StreamId).Select(e => e.Payload).Should().HaveCount(Seeded).And.OnlyContain(
            p => p == ShreddedPayload.Json, "an archive that covers an event after the shred holds the shred");
    }

    // Appends `count` events through a store with no sink, so the replicating store opened next finds them on disk. Its
    // ids carry their own prefix, so they never collide with the ids the replicating store's generator starts again from.
    private static void SeedEvents(string dbFile, IKeyProvider keys, int count, string stream = StreamId)
    {
        using var seed = new SqliteEventStore(
            new SqliteConnectionFactory(Options(dbFile)), new ManualClock(Origin), new MonotonicIdGenerator($"seed-{stream}-"),
            chainKeyProvider: keys, payloadKeyProvider: keys);
        for (var i = 0; i < count; i++)
            seed.Append(Event($$"""{"i":{{i}}}""") with { StreamId = stream });
    }

    // A replicating store over the seeded file that only the notifier wakes, returned once its first generation reached
    // the seeded head, so every later write is shipped by a pass the test starts.
    private static async Task<SqliteEventStore> OpenReplicatingAsync(
        string dbFile, IDurableReplicationSink sink, IKeyProvider keys, ManualWakeNotifier notifier, long seededHead = Seeded)
    {
        var store = Open(Options(dbFile, sink, NoRotationThresholdBytes), keys, notifier);
        try
        {
            await ReplicationWait.UntilAsync(
                store, s => s.DurableSequence == seededHead, CatchUpTimeout, "the first generation reaches the seeded head");
            return store;
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    // Wakes the pump with the sink armed to refuse the pass's frames, so the pump restarts the generation, and returns the
    // archive as it stands right after that restart's base put.
    private static async Task<InMemoryReplicationSink> CopyAtTheRestartBaseAsync(RestartCopyingSink sink, ManualWakeNotifier notifier)
    {
        var copy = sink.CopyAfterNextBasePut();
        sink.RefuseNextFramePut();
        notifier.Wake();
        return await copy.WaitAsync(HangDeadline);
    }

    // A read transaction on its own connection to `dbFile`, holding the snapshot of its first read until it is disposed.
    private static ReaderOnASnapshot BeginRead(string dbFile)
    {
        var connection = new SqliteConnectionFactory(Options(dbFile)).Open();
        var read = connection.BeginTransaction(deferred: true);
        using var select = connection.CreateCommand();
        select.Transaction = read;
        // A deferred transaction takes its snapshot at its first read: this one, which returns the head.
        select.CommandText = "SELECT MAX(sequence) FROM events;";
        select.ExecuteScalar();
        return new ReaderOnASnapshot(connection, read);
    }

    // The generations of the archive that hold a base, oldest first.
    private static async Task<List<string>> GenerationsWithABaseAsync(IDurableReplicationSink sink)
    {
        var withABase = new List<string>();
        foreach (var generation in await sink.ListGenerationsAsync())
        {
            if (await sink.OpenBaseAsync(generation) is not { } baseStream)
                continue;
            await baseStream.DisposeAsync();
            withABase.Add(generation);
        }

        return withABase;
    }

    // A sink that refuses every frame append while armed, and forwards them again once disarmed.
    private sealed class FramesRefusingSink(IDurableReplicationSink inner) : DelegatingReplicationSink(inner)
    {
        private volatile bool _refusing;

        public void RefuseFrames() => _refusing = true;

        public void AcceptFrames() => _refusing = false;

        // A faulted task, the way a real sink's failed I/O surfaces, not a synchronous throw.
        public override Task AppendFramesAsync(string generation, ReadOnlyMemory<byte> frames, CancellationToken cancellationToken = default) =>
            _refusing
                ? Task.FromException(new IOException("the sink refuses frame appends"))
                : base.AppendFramesAsync(generation, frames, cancellationToken);
    }

    // A sink that accepts every base and frame append and, once armed, refuses every manifest put.
    private sealed class ManifestsRefusingSink(IDurableReplicationSink inner) : DelegatingReplicationSink(inner)
    {
        private volatile bool _refusing;

        public void RefuseManifests() => _refusing = true;

        // A faulted task, the way a real sink's failed I/O surfaces, not a synchronous throw.
        public override Task PutManifestAsync(string generation, ReplicationManifest manifest, CancellationToken cancellationToken = default) =>
            _refusing
                ? Task.FromException(new IOException("the sink refuses manifest puts"))
                : base.PutManifestAsync(generation, manifest, cancellationToken);
    }

    // Whether each restart's checkpoint emptied the -wal, as the pump reports it from its own loop.
    private sealed class RestartCheckpoints
    {
        private readonly ConcurrentQueue<bool> _truncated = new();
        private readonly TaskCompletionSource _firstBusy = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _busy;

        public RestartCheckpoints(SqliteEventStore store) => store.ReplicationPump!.AfterRestartCheckpointForTests = Record;

        public Task FirstBusy => _firstBusy.Task;

        public int Busy => Volatile.Read(ref _busy);

        public bool LastTruncated => _truncated.Last();

        private void Record(bool truncated)
        {
            _truncated.Enqueue(truncated);
            if (truncated)
                return;
            Interlocked.Increment(ref _busy);
            _firstBusy.TrySetResult();
        }
    }

    private sealed class ReaderOnASnapshot(SqliteConnection connection, SqliteTransaction read) : IDisposable
    {
        public void Dispose()
        {
            read.Dispose();
            connection.Dispose();
        }
    }

    // A sink whose first `failures` listings fail, the way a network sink's passing outage surfaces.
    private sealed class ListingsFailingSink(IDurableReplicationSink inner, int failures) : DelegatingReplicationSink(inner)
    {
        private int _listings;

        public override Task<IReadOnlyList<string>> ListGenerationsAsync(CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref _listings) <= failures
                ? Task.FromException<IReadOnlyList<string>>(new IOException("the sink's listing fails"))
                : base.ListGenerationsAsync(cancellationToken);
    }
}
