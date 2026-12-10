using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using static Metatron.Tests.Fakes.ReplicationFixture;

namespace Metatron.Tests;

/// <summary>
/// The replication pump keeps the replica whole under the conditions that stress it (Metatron ADR-0029): repeated
/// checkpoint rotations across generations, sustained concurrent appends, a transient sink fault it must retry rather
/// than die on, and an external checkpoint that shrinks the WAL under its offset, which it must detect and realign on
/// (ADR-0042) instead of silently dropping frames. Each case restores the replica after a wiped disk and proves every
/// event came back unchanged on a verifying chain.
/// </summary>
public sealed class ReplicationPumpResilienceTests
{
    // Max time the async pump may make NO progress before we treat it as stalled (see ReplicationWait.UntilAsync).
    // It is an IDLE timeout, not a total wall clock, so a slow-but-live pump under a saturated parallel suite
    // cannot race it: a wall-clock wait (or a busy-spin, which starves the pump of the core it needs) would turn
    // scheduling delay into a false failure.
    private static readonly TimeSpan CatchUpTimeout = TimeSpan.FromSeconds(15);

    // A checkpoint threshold small enough that a couple of hundred appends force the pump to rotate generations.
    private const long ForcedRotationThresholdBytes = 256 * 1024;

    // A threshold large enough that the pump never checkpoints on its own during a test.
    private const long NoPumpCheckpointThresholdBytes = 64L * 1024 * 1024;

    [Fact]
    [Trait("Category", "Release")] // 25 s on the Mac, suite of 2026-11-09
    public async Task Replication_round_trips_across_forced_checkpoint_rotations()
    {
        using var db = new TempDbPath();
        using var replica = new TempDirectory("metatron-replica-");
        var sink = new FileSystemReplicationSink(replica.Path);
        var keys = new InMemoryKeyProvider();

        // A small checkpoint threshold forces the pump to checkpoint + rotate generations repeatedly while
        // appending, so restore must stitch the LATEST generation's checkpointed base together with its
        // post-checkpoint frames — the multi-generation path, not just one base + one WAL.
        var options = Options(db.DbFile, sink, checkpointThresholdBytes: ForcedRotationThresholdBytes);

        IReadOnlyList<EventEnvelope> source;
        await using (var notifier = new EventNotifier())
        {
            using var store = Open(options, keys, notifier);
            for (var i = 0; i < 200; i++)
                store.Append(Event($$"""{"i":{{i}}}"""));
            source = store.ReadFrom(0);
        }

        (await sink.ListGenerationsAsync()).Count.Should().BeGreaterThan(1, "the small threshold forced at least one rotation");

        WipeLocalDatabase(db.DbFile);
        (await SqliteEventStore.RestoreFromArchiveAsync(Options(db.DbFile, sink))).Should().BeTrue();

        using var reopened = Reopen(db.DbFile, keys);
        reopened.VerifyIntegrity().IsValid.Should().BeTrue("the restored ledger verifies across generation rotations");
        source.Should().HaveCount(200);
        reopened.ReadFrom(0).Should().Equal(source, "every event restores, unchanged, across the checkpoint rotations");
    }

    [Trait("Category", "Stress")]
    [Fact]
    public async Task Replication_keeps_up_under_sustained_concurrent_append_then_restores_whole()
    {
        using var db = new TempDbPath();
        using var replica = new TempDirectory("metatron-replica-");
        var sink = new FileSystemReplicationSink(replica.Path);
        var keys = new InMemoryKeyProvider();
        const int writers = 8;
        const int perWriter = 500;

        var options = Options(db.DbFile, sink, checkpointThresholdBytes: ForcedRotationThresholdBytes);

        IReadOnlyList<EventEnvelope> source;
        await using (var notifier = new EventNotifier())
        {
            using var store = Open(options, keys, notifier);

            var threads = Enumerable.Range(0, writers).Select(w => new Thread(() =>
            {
                for (var i = 0; i < perWriter; i++)
                    store.Append(Event($$"""{"w":{{w}},"i":{{i}}}"""));
            })).ToList();

            foreach (var thread in threads)
                thread.Start();
            foreach (var thread in threads)
                thread.Join(); // every append completes before dispose final-flushes the pump
            source = store.ReadFrom(0);
        }

        WipeLocalDatabase(db.DbFile);
        (await SqliteEventStore.RestoreFromArchiveAsync(Options(db.DbFile, sink))).Should().BeTrue();

        using var reopened = Reopen(db.DbFile, keys);
        reopened.VerifyIntegrity().IsValid.Should().BeTrue("the restored ledger verifies after a concurrent-append soak");
        source.Should().HaveCount(writers * perWriter);
        reopened.ReadFrom(0).Should().Equal(source, "every event from every writer is replicated and restored unchanged");
    }

    [Fact]
    [Trait("Category", "Release")] // 23 s on the Mac, suite of 2026-11-09
    public async Task A_transient_sink_fault_is_retried_not_terminal_so_replication_still_completes()
    {
        using var db = new TempDbPath();
        var inner = new InMemoryReplicationSink();
        // Fail the first 3 frame-ship calls, then behave: a pump that treated a transient fault as terminal would
        // catch the first throw and return for good, so the final flush never runs and events are lost.
        const int failFirstAppends = 3;
        var sink = new TransientlyFailingSink(inner, failFirstAppends);
        var keys = new InMemoryKeyProvider();

        IReadOnlyList<EventEnvelope> source;
        var notifier = new ManualWakeNotifier();
        using (var store = await OpenAfterFirstBaseAsync(Options(db.DbFile, sink), keys, notifier))
        {
            // One refused frame append per pass, then the rest of the 50 events for the close to ship.
            for (var pass = 0; pass < failFirstAppends; pass++)
                await AppendAndShipOnePassAsync(store, notifier, CatchUpTimeout);
            for (var i = failFirstAppends; i < 50; i++)
                store.Append(Event($$"""{"i":{{i}}}"""));
            source = store.ReadFrom(0);
        }

        sink.AppendAttempts.Should().BeGreaterThan(3, "the pump retried past the transient failures instead of dying on the first");

        // Restore from the inner sink (where the surviving pump eventually shipped every frame): all 50 events.
        WipeLocalDatabase(db.DbFile);
        (await SqliteEventStore.RestoreFromArchiveAsync(Options(db.DbFile, inner)))
            .Should().BeTrue("a transient fault is survived, so a usable generation is durable");

        using var reopened = Reopen(db.DbFile, keys);
        reopened.VerifyIntegrity().IsValid.Should().BeTrue("the restored chain verifies");
        source.Should().HaveCount(50);
        reopened.ReadFrom(0).Should().Equal(source, "every event is still durably replicated despite the transient sink fault");
    }

    [Fact]
    [Trait("Category", "Release")] // 14 s on the Mac, suite of 2026-11-09
    public async Task An_external_checkpoint_that_shrinks_the_wal_makes_the_pump_realign_instead_of_losing_frames()
    {
        using var db = new TempDbPath();
        var sink = new InMemoryReplicationSink();
        var keys = new InMemoryKeyProvider();

        // The PUMP never checkpoints on its own here — the only checkpoint is the external one we force below,
        // isolating the ADR-0042 realign path (the pump's own rotation is exercised above).
        var options = Options(db.DbFile, sink, checkpointThresholdBytes: NoPumpCheckpointThresholdBytes);

        const int firstBatch = 40;
        const int secondBatch = 40;
        InMemoryReplicationSink frozen;
        IReadOnlyList<EventEnvelope> source;

        await using (var notifier = new EventNotifier())
        {
            using var store = Open(options, keys, notifier);

            for (var i = 0; i < firstBatch; i++)
                store.Append(Event($$"""{"i":{{i}}}"""));

            // Let the pump ship the first batch's frames (so its _shippedWalOffset is well past zero).
            await ReplicationWait.UntilAsync(
                store, s => s.DurableSequence >= firstBatch, CatchUpTimeout, "the pump should ship the first batch before the external checkpoint");

            // FORCE an external checkpoint(TRUNCATE) on a SEPARATE connection (e.g. an out-of-band operator, a
            // mis-wired second handle — Reclaim itself is already barred by ADR-0029). This shrinks the -wal back to
            // ~empty, so the pump's byte offset now points past the end of the truncated file. A pump that trusted
            // its offset would read an empty tail and SKIP every post-checkpoint frame; this one detects the shrink
            // and restarts the generation from a fresh base + full -wal.
            _ = ExternalTruncateCheckpoint(db.DbFile);

            for (var i = firstBatch; i < firstBatch + secondBatch; i++)
                store.Append(Event($$"""{"i":{{i}}}"""));

            // The pump must reach the full count durably (it realigned rather than dropping the post-shrink frames).
            await ReplicationWait.UntilAsync(
                store, s => s is { DurableSequence: firstBatch + secondBatch, IsFaulted: false }, CatchUpTimeout,
                "after a WAL shrink the pump realigns and still ships every event");

            // Freeze the durable image AT THIS MOMENT — after the post-checkpoint frames shipped but BEFORE the
            // store disposes. Dispose runs a clean CHECKPOINT-base flush that folds EVERY committed frame into the
            // base via SQLite's own accounting, which would MASK an in-flight frame loss; restoring from the frozen
            // mid-flight image is what exposes the ADR-0042 gap (a frame the pump SKIPPED is simply absent from the replica,
            // even though DurableSequence claimed it was shipped), so a skipping pump restores SHORT here.
            frozen = await SnapshotSinkAsync(sink);
            source = store.ReadFrom(0);
        }

        // Restore from the FROZEN mid-flight image and prove EVERY event was durable at that instant — no silent
        // replica loss across the external checkpoint.
        WipeLocalDatabase(db.DbFile);
        (await SqliteEventStore.RestoreFromArchiveAsync(Options(db.DbFile, frozen))).Should().BeTrue();

        using var reopened = Reopen(db.DbFile, keys);
        reopened.VerifyIntegrity().IsValid.Should().BeTrue("the realigned generation restores to a valid chain");
        source.Should().HaveCount(firstBatch + secondBatch);
        reopened.ReadFrom(0).Should().Equal(source,
            "every event before AND after the external checkpoint was durable mid-flight — the shrink triggered a realign, not a silent drop");
    }

    // A sink that throws a transient IOException on its first `failFirstAppends` frame-ship calls, then forwards
    // to a real inner sink — proving the pump RETRIES a transient fault instead of dying on the first. Every other
    // member, the manifests included, forwards unchanged, so the inner sink carries the completeness watermark the
    // restore checks (ADR-0053).
    private sealed class TransientlyFailingSink(IDurableReplicationSink inner, int failFirstAppends) : DelegatingReplicationSink(inner)
    {
        private int _appendAttempts;

        public int AppendAttempts => Volatile.Read(ref _appendAttempts);

        // Async, so the fault surfaces as a faulted task the way a real sink's I/O failure does, not as a synchronous throw.
        public override async Task AppendFramesAsync(string generation, ReadOnlyMemory<byte> frames, CancellationToken cancellationToken = default)
        {
            var attempt = Interlocked.Increment(ref _appendAttempts);
            if (attempt <= failFirstAppends)
                throw new IOException($"transient sink failure (attempt {attempt})");
            await base.AppendFramesAsync(generation, frames, cancellationToken).ConfigureAwait(false);
        }
    }
}
