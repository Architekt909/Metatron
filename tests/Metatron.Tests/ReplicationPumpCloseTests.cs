using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Metatron.Maintenance;
using Metatron.Snapshots;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Microsoft.Data.Sqlite;
using static Metatron.Tests.Fakes.ReplicationFixture;

namespace Metatron.Tests;

/// <summary>
/// The replication pump and the close of a replicating store (ADR-0029, ADR-0030, ADR-0043): the replication status a
/// closed store reports, which writes a closing store refuses and which it still commits, and the durable position
/// against what a restore of the sink brings back. Every fact drives the public store and restores a copy of its sink.
/// </summary>
public sealed class ReplicationPumpCloseTests
{
    // How long the pump may make no durable progress before a wait fails (ReplicationWait.UntilAsync): an idle timeout,
    // not a total wall clock.
    private static readonly TimeSpan CatchUpTimeout = TimeSpan.FromSeconds(30);

    // A deadline that only stops a test that hangs on a signal it waits for.
    private static readonly TimeSpan HangDeadline = TimeSpan.FromSeconds(60);

    // A checkpoint threshold no fact here reaches, so the pump never rotates on its own.
    private const long NoRotationThresholdBytes = 64L * 1024 * 1024;

    // A checkpoint threshold a few small appends cross, so the pump rotates within the fact.
    private const long SmallThresholdBytes = 64 * 1024;

    // An upper bound on the appends a loop makes to reach a -wal length, so a fact that never reaches it fails on its
    // precondition instead of looping on.
    private const int MaxAppendsToGrowTheWal = 1000;

    // SQLITE_IOERR, the primary result code of a failed disk read (sqlite.org/rescode.html).
    private const int SqliteIoError = 10;

    private const string StreamId = "s";
    private const string Label = "pii";
    private const string Projection = "balance";

    // The words of the replication status that say the close could not read the head (contract token R-alone).
    private const string HeadReadFailed = "could not be read when the store closed";
    private const string LastHeadThePumpRead = "last head the replication pump read";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R01_A_close_whose_final_flush_fails_reports_the_fault_and_a_durable_position_below_the_last_event(
        bool viaDisposeAsync)
    {
        using var db = new TempDbPath();
        var sink = new ShipRefusingSink(new InMemoryReplicationSink());
        var keys = new InMemoryKeyProvider();
        const int seeded = 8;
        const int unshipped = 5;

        await using var notifier = new EventNotifier();
        var store = await OpenWithUnshippedEventsAsync(db.DbFile, sink, keys, notifier, seeded, unshipped);
        sink.Refuse();
        if (viaDisposeAsync)
            await store.DisposeAsync();
        else
            store.Dispose();

        var status = store.Invoking(s => s.GetReplicationStatus())
            .Should().NotThrow("the replication status keeps answering once the store is closed").Which;
        status.Should().NotBeNull();
        status!.IsFaulted.Should().BeTrue("the sink refused the final flush's frames and the base of every retry");
        status.LastSequence.Should().Be(seeded + unshipped, "the store's head is its last appended event");
        status.DurableSequence.Should().BeLessThan(
            status.LastSequence, "the events only the failed final flush offered to the sink are not durable");
    }

    [Fact]
    public async Task R02_A_close_whose_final_frames_the_sink_refuses_still_reports_every_event_durable_and_no_fault()
    {
        using var db = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        const int seeded = 8;
        const int unshipped = 5;

        // The replicating store below opens over these events and its first generation ships them: a durable position
        // to wait for before anything else happens.
        SeedEvents(db.DbFile, keys, seeded);

        var sink = new FramesRefusingSink(new InMemoryReplicationSink());
        // The pump runs a catch-up pass only when the notifier wakes it, and this notifier never does, so the appends
        // below stay unshipped until the close's final flush offers them to the sink.
        var store = Open(Options(db.DbFile, sink), keys, new SilentNotifier());
        await ReplicationWait.UntilAsync(
            store, s => s.DurableSequence == seeded, CatchUpTimeout, "the first generation ships the seeded events");
        for (var i = seeded; i < seeded + unshipped; i++)
            store.Append(Event($$"""{"i":{{i}}}"""));

        sink.RefuseFrames();
        store.Dispose();

        sink.RefusedFrames.Should().BeTrue("the final flush offered the unshipped frames, and the sink refused them");
        var status = store.Invoking(s => s.GetReplicationStatus())
            .Should().NotThrow("the replication status keeps answering once the store is closed").Which;
        status.Should().NotBeNull();
        status!.IsFaulted.Should().BeFalse("the sink accepts bases, so the close's retry ships a base that holds every event");
        status.LastSequence.Should().Be(seeded + unshipped);
        status.DurableSequence.Should().Be(seeded + unshipped, "the base the retry shipped holds the last appended event");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R03_A_healthy_close_reports_every_event_durable_and_no_fault_after_the_store_is_closed(bool viaDisposeAsync)
    {
        using var db = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        const int appended = 12;

        await using var notifier = new EventNotifier();
        var store = Open(Options(db.DbFile, new InMemoryReplicationSink()), keys, notifier);
        for (var i = 0; i < appended; i++)
            store.Append(Event($$"""{"i":{{i}}}"""));

        if (viaDisposeAsync)
            await store.DisposeAsync();
        else
            store.Dispose();

        var status = store.Invoking(s => s.GetReplicationStatus())
            .Should().NotThrow("the replication status keeps answering once the store is closed").Which;
        status.Should().NotBeNull();
        status!.IsFaulted.Should().BeFalse("a healthy sink took the close's final flush");
        status.LastSequence.Should().Be(appended);
        status.DurableSequence.Should().Be(appended, "the final flush shipped every event appended before the close");
    }

    [Fact]
    public void R04_A_closed_store_without_a_sink_reports_no_replication_status()
    {
        using var db = new TempDbPath();
        var store = Open(Options(db.DbFile), new InMemoryKeyProvider(), notifier: null);
        store.Append(Event("""{"i":0}"""));

        store.Dispose();

        store.GetReplicationStatus().Should().BeNull("a store without a sink reports replication as off, closed or not");
    }

    [Fact]
    public async Task R05_An_event_written_over_a_reset_wal_restores_up_to_the_durable_position()
    {
        using var db = new TempDbPath();
        using var restored = new TempDbPath();
        using var scratch = new TempDirectory("wal-reset-", create: true);
        var inner = new InMemoryReplicationSink();
        using var sink = new ParkingSink(inner);
        using var passes = new ShipPassGate();
        var keys = new InMemoryKeyProvider();

        var (store, _, _) = await OpenWithResetWalAsync(db.DbFile, scratch.Path, sink, passes, keys);
        try
        {
            // The pass parked before it read the log now reads the reset log, and goes on to put a base.
            sink.ParkNextBasePut();
            passes.ReleaseAll();
            sink.WaitUntilParked(HangDeadline).Should().BeTrue("the pass that reads the reset log puts a base");

            // The pump is parked in that base put, so the durable position cannot move while the copy is taken.
            var durable = store.GetReplicationStatus()!.DurableSequence;
            using var reopened = await RestoreCopyAsync(inner, restored.DbFile, keys);
            reopened.LastSequence.Should().BeGreaterThanOrEqualTo(
                durable, "a restore of the sink reaches every event the status reported durable");
        }
        finally
        {
            ReleaseAndClose(store, sink, passes);
        }
    }

    [Fact]
    public async Task R06_Events_written_past_the_length_of_a_reset_wal_restore_completely()
    {
        using var db = new TempDbPath();
        using var restoredWhileParked = new TempDbPath();
        using var restored = new TempDbPath();
        using var scratch = new TempDirectory("wal-reset-", create: true);
        var inner = new InMemoryReplicationSink();
        using var sink = new ParkingSink(inner);
        using var passes = new ShipPassGate();
        var keys = new InMemoryKeyProvider();

        var (store, lastAppended, walLengthAtReset) = await OpenWithResetWalAsync(db.DbFile, scratch.Path, sink, passes, keys);
        try
        {
            // The new run of the log grows past the old run's length while the pass that will read it is still parked.
            for (var i = 0; i < MaxAppendsToGrowTheWal && WalLength(db.DbFile) <= walLengthAtReset; i++)
                lastAppended = store.Append(Event($$"""{"past":{{i}}}""")).Sequence;
            WalLength(db.DbFile).Should().BeGreaterThan(
                walLengthAtReset, "precondition: the new run of the log reaches past the old run's length");

            sink.ParkNextBasePut();
            passes.ReleaseAll();
            sink.WaitUntilParked(HangDeadline).Should().BeTrue("the pass that reads the reset log puts a base");
            // The pump is parked in that base put, so the durable position cannot move while the copy is taken.
            var durable = store.GetReplicationStatus()!.DurableSequence;
            using (var whileParked = await RestoreCopyAsync(inner, restoredWhileParked.DbFile, keys))
            {
                whileParked.LastSequence.Should().BeGreaterThanOrEqualTo(
                    durable, "a restore of the sink reaches every event the status reported durable");
            }

            sink.Release();
            await ReplicationWait.UntilAsync(
                store, s => s.DurableSequence == lastAppended, CatchUpTimeout, "the events past the old length ship");
            using var reopened = await RestoreCopyAsync(inner, restored.DbFile, keys);
            reopened.LastSequence.Should().Be(lastAppended, "the restore brings back every event of the new run");
        }
        finally
        {
            ReleaseAndClose(store, sink, passes);
        }
    }

    [Fact]
    public async Task R07_Events_appended_over_a_rolled_back_rewrite_window_restore_up_to_the_durable_position()
    {
        using var db = new TempDbPath();
        using var restored = new TempDbPath();
        var sink = new InMemoryReplicationSink();
        var keys = new InMemoryKeyProvider();
        const int rows = 400;

        await using var notifier = new EventNotifier();
        using var store = Open(TenPageCacheOptions(db.DbFile, sink), keys, notifier);
        for (var i = 0; i < rows; i++)
            store.Append(Event(IncompressiblePayload()));
        await ReplicationWait.UntilAsync(store, s => s.DurableSequence == rows, CatchUpTimeout, "the pump ships the setup rows");
        var walBeforeRewrite = WalLength(db.DbFile);

        // Rewriting row 1 re-hashes every row above it, one page of rows at a time, in one transaction per window. The seam
        // fails the window after its first page, so the transaction rolls back after those rows outgrew the cache.
        store.AfterRewriteWindowPageForTests = () => throw new IOException("simulated failure after the first rewritten page");
        store.Invoking(s => s.Maintenance.RewritePayloads([new(1, IncompressiblePayload())]))
            .Should().Throw<IOException>("the seam fails the rewrite window");
        store.AfterRewriteWindowPageForTests = null;
        WalLength(db.DbFile).Should().BeGreaterThan(
            walBeforeRewrite, "precondition: the rolled-back window left its pages in the -wal past the last commit");

        var first = store.Append(Event("""{"after":"a"}""")).Sequence;
        await ReplicationWait.UntilAsync(store, s => s.DurableSequence == first, CatchUpTimeout, "the first append after the rollback ships");
        var second = store.Append(Event("""{"after":"b"}""")).Sequence;
        var acknowledged = (await ReplicationWait.UntilAsync(
            store, s => s.DurableSequence == second, CatchUpTimeout, "the second append after the rollback ships")).DurableSequence;

        var copy = await SnapshotSinkAsync(sink);
        var restore = () => SqliteEventStore.RestoreFromArchiveAsync(Options(restored.DbFile, copy));
        (await restore.Should().NotThrowAsync("the sink holds every frame the durable position covers")).Which.Should().BeTrue();

        using var reopened = Reopen(restored.DbFile, keys);
        reopened.LastSequence.Should().BeGreaterThanOrEqualTo(
            acknowledged, "a restore of the sink reaches every event the status reported durable");
    }

    [Fact]
    public async Task R08_The_first_append_after_a_full_rotation_ships_without_a_new_base()
    {
        using var db = new TempDbPath();
        var sink = new BasePutCountingSink(new InMemoryReplicationSink());
        using var passes = new ShipPassGate();
        var keys = new InMemoryKeyProvider();
        var notifier = new ManualWakeNotifier();
        const int maxAppendsToRotate = 100;

        var store = Open(Options(db.DbFile, sink, checkpointThresholdBytes: SmallThresholdBytes), keys, notifier);
        try
        {
            store.ReplicationPump!.BeforeShipPassForTests = passes.OnShipPass;
            var basePutsAtOpen = await ShipAndCountBasePutsAsync(store, sink, notifier, passes, store.Append(Event("""{"i":0}""")).Sequence);

            // A base put after the first generation's is a full rotation: the checkpoint emptied the -wal, so the pump
            // opened a new generation from a fresh base.
            var basePutsAfterRotation = basePutsAtOpen;
            for (var i = 1; i <= maxAppendsToRotate && basePutsAfterRotation == basePutsAtOpen; i++)
            {
                basePutsAfterRotation = await ShipAndCountBasePutsAsync(
                    store, sink, notifier, passes, store.Append(Event($$"""{"i":{{i}}}""")).Sequence);
            }

            basePutsAfterRotation.Should().BeGreaterThan(basePutsAtOpen, "precondition: the small threshold made the pump rotate");

            (await ShipAndCountBasePutsAsync(store, sink, notifier, passes, store.Append(Event("""{"after":"rotation"}""")).Sequence))
                .Should().Be(basePutsAfterRotation, "the first append after a full rotation ships as frames of the new generation, not as a new base");
        }
        finally
        {
            passes.ReleaseAll();
            store.Dispose();
        }
    }

    // Damage to the -wal header, at the byte offsets of SQLite's WAL format (sqlite.org/fileformat2.html, 4.1): the
    // 32-byte header ends at byte 32, the magic number is bytes 0-3, and the page size is bytes 8-11, big-endian.
    public static TheoryData<string> UnusableWalHeaders => new() { "cut to 31 bytes", "magic number changed", "page size 3000" };

    [Theory]
    [MemberData(nameof(UnusableWalHeaders))]
    public void R09_A_wal_header_SQLite_would_not_read_holds_no_frames_and_breaks_a_bound_cursor(string damage)
    {
        using var db = new TempDbPath();
        using var scratch = new TempDirectory("wal-header-", create: true);
        var intact = Path.Combine(scratch.Path, "intact.wal");
        var damaged = Path.Combine(scratch.Path, "damaged.wal");
        CopyWalOfAppendedEvents(db.DbFile, intact, events: 10);

        var bytes = File.ReadAllBytes(intact);
        switch (damage)
        {
            case "cut to 31 bytes":
                bytes = bytes[..31];
                break;
            case "magic number changed":
                bytes.AsSpan(0, 4).Clear();
                break;
            case "page size 3000":
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), 3000);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(damage), damage, "no damage of that name");
        }

        File.WriteAllBytes(damaged, bytes);

        var fromStart = FluentActions.Invoking(() => WalTail.Read(damaged, WalCursor.Start))
            .Should().NotThrow("an unusable header is a log with no frames yet, not a failure").Which;
        fromStart.Bytes.Should().BeEmpty("a log whose header SQLite would not read holds no frame to ship");
        fromStart.Salts.Should().BeNull("an unusable header has no salts");
        fromStart.Broken.Should().BeFalse("a generation that shipped no frames has nothing the header could contradict");

        var intactTail = WalTail.Read(intact, WalCursor.Start);
        intactTail.Bytes.Should().NotBeEmpty("precondition: the intact copy holds committed frames");
        var bound = new WalCursor(intactTail.Bytes.Length, intactTail.Salts);
        WalTail.Read(damaged, bound).Broken.Should().BeTrue("the damaged copy no longer holds the frames the cursor was read from");
    }

    // Cuts of a -wal that holds one frame, at the sizes of SQLite's WAL format (sqlite.org/fileformat2.html, 4.1-4.2): a
    // 32-byte header, then frames of a 24-byte frame header and one page.
    public static TheoryData<string> CutsAroundTheFirstFrame => new() { "the header", "one byte short of the frame", "the whole frame" };

    [Theory]
    [MemberData(nameof(CutsAroundTheFirstFrame))]
    public void R10_A_wal_tail_read_holds_the_first_frame_only_once_all_of_it_is_written(string cut)
    {
        using var db = new TempDbPath();
        using var scratch = new TempDirectory("wal-frame-", create: true);
        var wal = OneCommitWal(db.DbFile, Path.Combine(scratch.Path, "one-commit.wal"));
        const int headerBytes = 32;
        var frameBytes = 24 + (int)BinaryPrimitives.ReadUInt32BigEndian(wal.AsSpan(8, 4));
        wal.Length.Should().Be(headerBytes + frameBytes, "precondition: the -wal holds one frame, the insert's commit");
        var headerSalts = new WalSalts(
            BinaryPrimitives.ReadUInt32BigEndian(wal.AsSpan(16, 4)), BinaryPrimitives.ReadUInt32BigEndian(wal.AsSpan(20, 4)));

        var length = cut switch
        {
            "the header" => headerBytes,
            "one byte short of the frame" => headerBytes + frameBytes - 1,
            "the whole frame" => headerBytes + frameBytes,
            _ => throw new ArgumentOutOfRangeException(nameof(cut), cut, "no cut of that name"),
        };
        var cutWal = Path.Combine(scratch.Path, "cut.wal");
        File.WriteAllBytes(cutWal, wal[..length]);

        var tail = WalTail.Read(cutWal, WalCursor.Start);

        tail.Broken.Should().BeFalse("a cursor at the start indexes every -wal");
        if (length < headerBytes + frameBytes)
        {
            tail.Bytes.Should().BeEmpty("a frame not yet written to its end is no committed frame");
            return;
        }

        tail.Bytes.Length.Should().Be(headerBytes + frameBytes, "from the start, the tail is the header and the committed frame");
        tail.Salts.Should().Be(headerSalts, "the tail carries the salts of the header it was read under");
    }

    public static TheoryData<string> WritesThatWouldCommitAfterTheFinalFlush => new()
    {
        nameof(ICompactionMaintenance.ShredStreamKey),
        nameof(ICompactionMaintenance.RevokeScopeKey),
        nameof(ICompactionMaintenance.RewritePayload),
        nameof(ICompactionMaintenance.RechainLog),
        nameof(ICompactionMaintenance.TruncateBelow),
        nameof(ICompactionMaintenance.ShredKeyScope),
        nameof(ICompactionMaintenance.RevokeKeyScope),
        nameof(SqliteSnapshotStore.Delete),
    };

    [Theory]
    [MemberData(nameof(WritesThatWouldCommitAfterTheFinalFlush))]
    public async Task R11_A_write_called_once_close_has_begun_throws_object_disposed(string write)
    {
        using var db = new TempDbPath();
        using var sink = new ParkingSink(new InMemoryReplicationSink());
        var keys = new TestKeyVault("closing-writes").Revocable();

        await using var notifier = new EventNotifier();
        var store = await OpenWithErasableRowsAsync(db.DbFile, sink, keys, notifier);

        InParkedClose(store, sink, () =>
            ClosingWrite(write, store).Should().Throw<ObjectDisposedException>(
                "a write that commits after the final flush is missing from the replica, so a closing store refuses it"));
    }

    [Theory]
    [InlineData(nameof(ICompactionMaintenance.RevokeScopeKey))]
    [InlineData(nameof(ICompactionMaintenance.ShredStreamKey))]
    public async Task R12_An_erasure_called_once_close_has_begun_leaves_the_restored_payloads_readable(string erasure)
    {
        using var db = new TempDbPath();
        using var restored = new TempDbPath();
        var inner = new InMemoryReplicationSink();
        using var sink = new ParkingSink(inner);
        var keys = new TestKeyVault("closing-erasure").Revocable();

        IReadOnlyList<string> payloads;
        await using (var notifier = new EventNotifier())
        {
            var store = await OpenWithErasableRowsAsync(db.DbFile, sink, keys, notifier);
            payloads = [.. store.ReadFrom(0).Select(e => e.Payload)];

            InParkedClose(store, sink, () =>
            {
                try
                {
                    ClosingWrite(erasure, store)();
                }
                catch (ObjectDisposedException)
                {
                    // A closing store may refuse the call. What this fact checks is the replica the close leaves behind.
                }
            });
        }

        (await SqliteEventStore.RestoreFromArchiveAsync(Options(restored.DbFile, inner))).Should().BeTrue();
        using var reopened = Reopen(restored.DbFile, keys);
        reopened.Invoking(s => s.ReadFrom(0))
            .Should().NotThrow("the replica's keys still unwrap under the provider").Which
            .Select(e => e.Payload).Should().Equal(payloads, "the replica holds no erasure, so its payloads read as appended");
    }

    [Fact]
    public async Task R13_Projection_writes_called_once_close_has_begun_still_commit_to_the_local_file()
    {
        using var db = new TempDbPath();
        using var sink = new ParkingSink(new InMemoryReplicationSink());
        var keys = new InMemoryKeyProvider();
        const string checkpoint = "drain-checkpoint";
        const string readModel = "read-model.seen";

        long head;
        long runToHead = 0;
        await using (var notifier = new EventNotifier())
        {
            var store = Open(Options(db.DbFile, sink), keys, notifier);
            CreateSeenTable(db.DbFile);
            for (var i = 0; i < 6; i++)
                store.Append(Event($$"""{"i":{{i}}}"""));
            head = store.LastSequence;
            await ReplicationWait.UntilAsync(store, s => s.DurableSequence == head, CatchUpTimeout, "the pump ships the setup events");

            var snapshots = new SqliteSnapshotStore(store);
            var checkpoints = new SqliteCheckpointStore(store);
            var transactional = new SqliteTransactionalProjectionPump(store, checkpoints);
            InParkedClose(store, sink, () =>
            {
                snapshots.Save(new Snapshot { ProjectionName = Projection, ThroughSequence = head, State = [7], CreatedAt = Origin });
                checkpoints.SetPosition(checkpoint, head);
                runToHead = transactional.RunToHead(readModel, RecordSeen);
            });
        }

        runToHead.Should().Be(head, "the transactional projection read every event in one page");
        using var reopened = Reopen(db.DbFile, keys);
        new SqliteSnapshotStore(reopened).TryLoadLatest(Projection)!.ThroughSequence.Should().Be(head, "the snapshot save committed");
        var positions = new SqliteCheckpointStore(reopened);
        positions.GetPosition(checkpoint).Should().Be(head, "the checkpoint write committed");
        positions.GetPosition(readModel).Should().Be(head, "the projection page's position committed");
        CountSeen(db.DbFile).Should().Be(head, "the projection page's own writes committed with its position");
    }

    [Fact]
    public async Task R14_An_event_another_store_appends_during_the_final_flush_is_the_closed_stores_last_sequence()
    {
        using var db = new TempDbPath();
        var keys = new InMemoryKeyProvider();

        await using var notifier = new EventNotifier();
        var store = Open(Options(db.DbFile, new InMemoryReplicationSink()), keys, notifier);
        var appended = 0L;
        for (var i = 0; i < 3; i++)
            appended = store.Append(Event($$"""{"i":{{i}}}""")).Sequence;
        await ReplicationWait.UntilAsync(store, s => s.DurableSequence == appended, CatchUpTimeout, "the pump ships the first events");

        // A second writer on the same file, with no sink and event ids of its own. Both stores keep the default Normal
        // locking mode, so each one's writes reach the other.
        using var other = new SqliteEventStore(
            new SqliteConnectionFactory(Options(db.DbFile)), new ManualClock(Origin), new MonotonicIdGenerator("other-"),
            chainKeyProvider: keys, payloadKeyProvider: keys);
        var otherAppended = 0L;
        store.ReplicationPump!.BeforeFinalFlushForTests =
            () => otherAppended = other.Append(Event("""{"from":"other"}""")).Sequence;

        store.Dispose();

        otherAppended.Should().Be(appended + 1, "precondition: the second store appended once the close had begun");
        var status = store.Invoking(s => s.GetReplicationStatus())
            .Should().NotThrow("the replication status keeps answering once the store is closed").Which;
        status.Should().NotBeNull();
        status!.IsFaulted.Should().BeFalse("the sink accepted the final flush ({0})", status.FaultMessage);
        status.LastSequence.Should().Be(otherAppended, "the final flush read the head the second store's append left in the file");
        status.DurableSequence.Should().BeLessThanOrEqualTo(status.LastSequence, "no event is durable before it is the head");
    }

    [Fact]
    public async Task R15_A_close_whose_head_read_fails_reports_the_failure_and_the_head_the_pump_read()
    {
        using var db = new TempDbPath();
        var keys = new InMemoryKeyProvider();

        await using var notifier = new EventNotifier();
        var store = Open(Options(db.DbFile, new InMemoryReplicationSink()), keys, notifier);
        var appended = 0L;
        for (var i = 0; i < 3; i++)
            appended = store.Append(Event($$"""{"i":{{i}}}""")).Sequence;
        await ReplicationWait.UntilAsync(store, s => s.DurableSequence == appended, CatchUpTimeout, "the pump ships the events");
        store.HeadReadAtCloseForTests = _ => throw new SqliteException("the head read at close fails", SqliteIoError);

        store.Invoking(s => s.Dispose()).Should().NotThrow("the close reports a failed head read through the status, not by throwing");

        var status = store.Invoking(s => s.GetReplicationStatus())
            .Should().NotThrow("the replication status keeps answering once the store is closed").Which;
        status.Should().NotBeNull();
        status!.IsFaulted.Should().BeTrue("the close could not read the head");
        status.FaultMessage.Should().Contain(HeadReadFailed).And.Contain(LastHeadThePumpRead);
        status.LastSequence.Should().Be(store.ReplicationPump!.LastCapturedHead, "the status falls back to the head the pump read last");
    }

    [Fact]
    public async Task R15_A_close_whose_head_read_and_final_flush_both_fail_reports_the_sink_failure_first()
    {
        using var db = new TempDbPath();
        var sink = new ShipRefusingSink(new InMemoryReplicationSink());
        var keys = new InMemoryKeyProvider();

        await using var notifier = new EventNotifier();
        var store = await OpenWithUnshippedEventsAsync(db.DbFile, sink, keys, notifier, seeded: 8, unshipped: 5);
        store.HeadReadAtCloseForTests = _ => throw new SqliteException("the head read at close fails", SqliteIoError);
        sink.Refuse();
        store.Dispose();

        var status = store.Invoking(s => s.GetReplicationStatus())
            .Should().NotThrow("the replication status keeps answering once the store is closed").Which;
        status.Should().NotBeNull();
        status!.IsFaulted.Should().BeTrue("the final flush failed and the close could not read the head");
        var message = status.FaultMessage;
        message.Should().Contain(ShipRefusingSink.Refusal).And.Contain(HeadReadFailed);
        message!.IndexOf(ShipRefusingSink.Refusal, StringComparison.Ordinal).Should().BeLessThan(
            message.IndexOf(HeadReadFailed, StringComparison.Ordinal), "the sink's own failure comes before the failed head read");
    }

    [Fact]
    public async Task R16_Events_appended_over_a_rolled_back_batch_restore_up_to_the_durable_position()
    {
        using var db = new TempDbPath();
        using var restored = new TempDbPath();
        var sink = new InMemoryReplicationSink();
        var keys = new InMemoryKeyProvider();
        const int spillingBatchEvents = 200;

        await using var notifier = new EventNotifier();
        using var store = Open(TenPageCacheOptions(db.DbFile, sink), keys, notifier);
        for (var i = 0; i < 5; i++)
            store.Append(Event($$"""{"i":{{i}}}"""));
        await ReplicationWait.UntilAsync(store, s => s.DurableSequence == 5, CatchUpTimeout, "the pump ships the first events");
        var walBeforeBatch = WalLength(db.DbFile);

        // The batch's last event repeats the first one's idempotency key, so the append refuses the whole batch and rolls
        // it back after its rows outgrew the cache.
        List<EventData> batch =
        [
            .. Enumerable.Range(0, spillingBatchEvents).Select(i => Event(IncompressiblePayload()) with { IdempotencyKey = $"key-{i}" }),
            Event("""{"repeat":true}""") with { IdempotencyKey = "key-0" },
        ];
        store.Invoking(s => s.Append(batch)).Should().Throw<InvalidOperationException>("a repeated idempotency key refuses the batch");
        WalLength(db.DbFile).Should().BeGreaterThan(
            walBeforeBatch, "precondition: the rolled-back batch left its pages in the -wal past the last commit");

        long acknowledged = 0;
        for (var i = 0; i < 4; i++)
        {
            var appended = store.Append(Event($$"""{"after":{{i}}}""")).Sequence;
            acknowledged = (await ReplicationWait.UntilAsync(
                store, s => s.DurableSequence == appended, CatchUpTimeout, "each append after the rollback ships")).DurableSequence;
        }

        var copy = await SnapshotSinkAsync(sink);
        var restore = () => SqliteEventStore.RestoreFromArchiveAsync(Options(restored.DbFile, copy));
        (await restore.Should().NotThrowAsync("the sink holds every frame the durable position covers")).Which.Should().BeTrue();

        using var reopened = Reopen(restored.DbFile, keys);
        reopened.LastSequence.Should().Be(acknowledged, "a restore of the sink reaches the last event the status reported durable");
    }

    [Fact]
    public async Task R17_Base_only_generations_left_by_refused_frames_never_restore_below_the_durable_position()
    {
        using var db = new TempDbPath();
        using var restored = new TempDbPath();
        var inner = new InMemoryReplicationSink();
        var sink = new FramesRefusingSink(inner);
        var keys = new InMemoryKeyProvider();
        const int shipped = 20;

        long acknowledged;
        var notifier = new ManualWakeNotifier();
        using (var store = await OpenAfterFirstBaseAsync(
            Options(db.DbFile, sink, checkpointThresholdBytes: NoRotationThresholdBytes), keys, notifier))
        {
            for (var i = 0; i < shipped; i++)
                store.Append(Event($$"""{"i":{{i}}}"""));
            notifier.Wake();
            await ReplicationWait.UntilAsync(
                store, s => s.DurableSequence == shipped, CatchUpTimeout, "the pump ships the first events");

            sink.RefuseFrames();
            for (var pass = 1; pass <= WalReplicationPump.MaxShipAttempts; pass++)
                await AppendAndShipOnePassAsync(store, notifier, CatchUpTimeout);
            acknowledged = (await ReplicationWait.UntilAsync(
                store, s => s.IsFaulted, CatchUpTimeout, "the pump faults once its retries are spent")).DurableSequence;
        }

        var restore = () => SqliteEventStore.RestoreFromArchiveAsync(Options(restored.DbFile, inner));
        (await restore.Should().NotThrowAsync("the archive holds every acknowledged event")).Which.Should().BeTrue();
        using var reopened = Reopen(restored.DbFile, keys);
        reopened.LastSequence.Should().BeGreaterThanOrEqualTo(
            acknowledged, "a restore of the sink reaches every event the status reported durable");
    }

    [Fact]
    public async Task R18_A_close_that_ships_the_truncation_of_every_event_restores_an_empty_log_that_keeps_its_sequence()
    {
        using var db = new TempDbPath();
        using var restored = new TempDbPath();
        var inner = new InMemoryReplicationSink();
        var sink = new ManifestFailingSink(inner);
        var keys = new InMemoryKeyProvider();
        const int events = 6;

        await using (var notifier = new EventNotifier())
        {
            var store = Open(Options(db.DbFile, sink), keys, notifier);
            var head = 0L;
            for (var i = 0; i < events; i++)
                head = store.Append(Event($$"""{"i":{{i}}}""")).Sequence;
            await ReplicationWait.UntilAsync(store, s => s.DurableSequence == head, CatchUpTimeout, "the pump ships the events");
            new SqliteSnapshotStore(store).Save(
                new Snapshot { ProjectionName = Projection, ThroughSequence = head, State = [1], CreatedAt = Origin });

            // Held, the pump ships the truncation only in the close's final flush, which fully checkpoints it into the .db.
            // The failed manifest put after that flush's frames makes its retry start a generation from a base alone.
            store.ReplicationPump!.HoldCatchUpForTests = true;
            store.Maintenance.TruncateBelow(head + 1, head).Should().Be(events, "precondition: the truncation removes every event");
            sink.FailNextManifestPut();
            store.Dispose();
        }

        sink.FailedAManifestPut.Should().BeTrue("precondition: the final flush's manifest put failed");
        var restore = () => SqliteEventStore.RestoreFromArchiveAsync(Options(restored.DbFile, inner));
        (await restore.Should().NotThrowAsync("the newest base holds the truncated log")).Which.Should().BeTrue();

        using var reopened = Reopen(restored.DbFile, keys);
        reopened.ReadFrom(0).Should().BeEmpty("the truncation removed every event");
        reopened.LastSequence.Should().Be(0, "the restored log holds no event");
        reopened.Append(Event("""{"after":"truncation"}""")).Sequence.Should().Be(
            events + 1, "a sequence the truncated events used is never given out again");
    }

    [Fact]
    public async Task R19_A_failed_first_listing_at_open_leaves_the_archived_generations_and_every_durable_event_restorable()
    {
        using var db = new TempDbPath();
        using var restored = new TempDbPath();
        var inner = new InMemoryReplicationSink();
        var keys = new InMemoryKeyProvider();

        // A first store fills the archive, then closes.
        await using (var notifier = new EventNotifier())
        {
            using var first = Open(Options(db.DbFile, inner), keys, notifier);
            var head = 0L;
            for (var i = 0; i < 3; i++)
                head = first.Append(Event($$"""{"first":{{i}}}""")).Sequence;
            await ReplicationWait.UntilAsync(first, s => s.DurableSequence == head, CatchUpTimeout, "the first store ships its events");
        }

        var archived = await ReadGenerationsAsync(inner, await inner.ListGenerationsAsync());
        archived.Should().NotBeEmpty("precondition: the first store left generations in the archive");

        // The store opened next over the same file and archive sees its first listing fail once. Its event ids have a
        // prefix of their own, apart from the first store's.
        var sink = new ListFailingOnceSink(inner);
        await using (var notifier = new EventNotifier())
        {
            using var reopened = new SqliteEventStore(
                new SqliteConnectionFactory(Options(db.DbFile, sink)), new ManualClock(Origin), new MonotonicIdGenerator("reopened-"),
                notifier: notifier, chainKeyProvider: keys, payloadKeyProvider: keys);
            var head = 0L;
            for (var i = 0; i < 3; i++)
                head = reopened.Append(Event($$"""{"reopened":{{i}}}""")).Sequence;
            var durable = (await ReplicationWait.UntilAsync(
                reopened, s => s.DurableSequence == head, CatchUpTimeout, "the reopened store ships its events")).DurableSequence;
            sink.FailedAListing.Should().BeTrue("precondition: the open's first listing failed");

            // The copy is taken while the store is open, before its close ships anything more.
            using (var fromCopy = await RestoreCopyAsync(inner, restored.DbFile, keys))
            {
                fromCopy.LastSequence.Should().BeGreaterThanOrEqualTo(
                    durable, "a restore of the sink reaches every event the status reported durable");
            }

            // By members: a record's own equality would compare the byte arrays by reference.
            (await ReadGenerationsAsync(inner, [.. archived.Keys])).Should().BeEquivalentTo(
                archived, options => options.ComparingRecordsByMembers(), "a store never writes over a generation the archive already held");
        }
    }

    [Fact]
    public async Task R20_A_wal_truncated_inside_the_tail_read_never_moves_the_durable_position_past_the_archive()
    {
        using var db = new TempDbPath();
        using var restored = new TempDbPath();
        var inner = new InMemoryReplicationSink();
        var keys = new InMemoryKeyProvider();
        var notifier = new ManualWakeNotifier();
        const int shipped = 10;

        using var store = await OpenAfterFirstBaseAsync(
            Options(db.DbFile, inner, checkpointThresholdBytes: NoRotationThresholdBytes), keys, notifier);
        for (var i = 0; i < shipped; i++)
            store.Append(Event($$"""{"i":{{i}}}"""));
        notifier.Wake();
        await ReplicationWait.UntilAsync(store, s => s.DurableSequence == shipped, CatchUpTimeout, "the pump ships the first events");

        // The next pass reads the head and the -wal header, and then another connection checkpoints the -wal and truncates
        // it, before the pass reads the frame the new event wrote.
        var last = store.Append(Event("""{"after":"truncation"}""")).Sequence;
        bool? checkpointBusy = null;
        store.AfterWalHeaderReadForTests = () =>
        {
            store.AfterWalHeaderReadForTests = null;
            checkpointBusy = ExternalTruncateCheckpoint(db.DbFile, busyTimeoutMs: 0);
        };
        notifier.Wake();
        var durable = (await ReplicationWait.UntilAsync(
            store, s => s.DurableSequence == last, CatchUpTimeout, "the pump ships the last event")).DurableSequence;
        checkpointBusy.Should().BeFalse("precondition: the checkpoint truncated the -wal inside the tail read");

        // No wake reaches the pump after that pass, so the copy holds what the pass left.
        using var fromCopy = await RestoreCopyAsync(inner, restored.DbFile, keys);
        fromCopy.LastSequence.Should().BeGreaterThanOrEqualTo(
            durable, "a restore of the sink reaches every event the status reported durable");
    }

    [Fact]
    public async Task R21_A_truncation_another_store_commits_between_the_head_and_tail_reads_leaves_a_restorable_archive()
    {
        using var db = new TempDbPath();
        using var restored = new TempDbPath();
        var inner = new InMemoryReplicationSink();
        using var passes = new ShipPassGate();
        var keys = new InMemoryKeyProvider();
        var notifier = new ManualWakeNotifier();
        const int events = 6;

        var store = Open(Options(db.DbFile, inner, checkpointThresholdBytes: NoRotationThresholdBytes), keys, notifier);
        try
        {
            store.ReplicationPump!.BeforeShipPassForTests = passes.OnShipPass;
            for (var i = 0; i < events; i++)
                store.Append(Event($$"""{"i":{{i}}}"""));
            notifier.Wake();
            await ReplicationWait.UntilAsync(store, s => s.DurableSequence == events, CatchUpTimeout, "the pump ships the events");

            // A second writer on the same file, with no sink and event ids of its own, commits a covered truncation of
            // every event once the next pass has read the head and before it reads the -wal tail.
            using var other = new SqliteEventStore(
                new SqliteConnectionFactory(Options(db.DbFile)), new ManualClock(Origin), new MonotonicIdGenerator("other-"),
                chainKeyProvider: keys, payloadKeyProvider: keys);
            // The next pass parks at its start, so the seam is set before it reads anything.
            passes.ParkNextPass();
            notifier.Wake();
            passes.WaitUntilParked(HangDeadline).Should().BeTrue("the pump starts a catch-up pass when woken");
            var removed = 0L;
            store.BetweenHeadAndTailReadForTests = () =>
            {
                store.BetweenHeadAndTailReadForTests = null;
                removed = other.Maintenance.TruncateBelow(events + 1, events);
            };
            passes.ReleaseAll();
            // The pump runs one pass at a time, so the next pass parks only once the one that read the truncation returned.
            passes.ParkNextPass();
            notifier.Wake();
            passes.WaitUntilParked(HangDeadline).Should().BeTrue("the pass after the truncation starts once that one returned");
            removed.Should().Be(events, "precondition: the second store truncated every event between the pump's two reads");

            var copy = await SnapshotSinkAsync(inner);
            var restore = () => SqliteEventStore.RestoreFromArchiveAsync(Options(restored.DbFile, copy));
            (await restore.Should().NotThrowAsync("the archive holds the truncation the second store committed")).Which.Should().BeTrue();
            using var reopened = Reopen(restored.DbFile, keys);
            reopened.Append(Event("""{"after":"truncation"}""")).Sequence.Should().Be(
                events + 1, "a sequence the truncated events used is never given out again");
        }
        finally
        {
            passes.ReleaseAll();
            store.Dispose();
        }
    }

    [Fact]
    public async Task R22_A_restore_that_passes_over_a_generation_below_a_recorded_head_never_publishes_an_older_one()
    {
        using var db = new TempDbPath();
        using var newest = new TempDbPath();
        using var restored = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        const int oldestHead = 10;
        const int newestHead = 19;
        const int recordedHead = 20;

        // One store's archive at head 10, and a copy of its file at head 19.
        var inner = new InMemoryReplicationSink();
        InMemoryReplicationSink atOldestHead;
        await using (var notifier = new EventNotifier())
        {
            using var store = await OpenAfterFirstBaseAsync(Options(db.DbFile, inner, checkpointThresholdBytes: NoRotationThresholdBytes), keys, notifier);
            for (var i = 1; i <= oldestHead; i++)
                store.Append(Event($$"""{"i":{{i}}}"""));
            await ReplicationWait.UntilAsync(store, s => s.DurableSequence == oldestHead, CatchUpTimeout, "the pump ships head 10");
            atOldestHead = await SnapshotSinkAsync(inner);

            for (var i = oldestHead + 1; i <= newestHead; i++)
                store.Append(Event($$"""{"i":{{i}}}"""));
            await ReplicationWait.UntilAsync(store, s => s.DurableSequence == newestHead, CatchUpTimeout, "the pump ships head 19");
            var atNewestHead = await SnapshotSinkAsync(inner);
            (await SqliteEventStore.RestoreFromArchiveAsync(Options(newest.DbFile, atNewestHead))).Should().BeTrue();
        }

        var oldest = (await atOldestHead.ListGenerationsAsync()).Should().ContainSingle("precondition: one generation holds head 10").Which;
        (await atOldestHead.ReadManifestAsync(oldest))!.HeadSequence.Should().Be(oldestHead, "precondition: its manifest records head 10");

        // The archive, oldest first: that generation complete through 10; a generation whose manifest records head 20 and
        // whose base is lost; and the newest, a base with no manifest that reaches 19.
        var archive = new InMemoryReplicationSink();
        var generations = new[] { "00000000000000000001", "00000000000000000002", "00000000000000000003" };
        await using (var oldestBase = (await atOldestHead.OpenBaseAsync(oldest))!)
            await archive.PutBaseAsync(generations[0], oldestBase);
        await archive.AppendFramesAsync(generations[0], await atOldestHead.ReadFramesAsync(oldest));
        await archive.PutManifestAsync(generations[0], (await atOldestHead.ReadManifestAsync(oldest))!);
        await archive.PutManifestAsync(generations[1], new ReplicationManifest { HeadSequence = recordedHead, CommittedWalBytes = 0 });
        await using (var newestBase = File.OpenRead(newest.DbFile))
            await archive.PutBaseAsync(generations[2], newestBase);

        var restore = () => SqliteEventStore.RestoreFromArchiveAsync(Options(restored.DbFile, archive));
        await restore.Should().ThrowAsync<IncompleteRestoreException>(
            "the archive records head 20, which no base it holds reaches").WithMessage($"*head sequence {recordedHead}*");
        File.Exists(restored.DbFile).Should().BeFalse("a restore that refuses publishes no database, not the one at head 10");
    }

    [SkippableFact]
    [UnsupportedOSPlatform("windows")] // skips on Windows, so the Unix file-mode calls are never reached there
    public async Task R23_A_first_listing_that_cannot_inspect_the_archive_root_overwrites_no_generation()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix file modes do not exist on Windows.");
        Skip.If(Environment.IsPrivilegedProcess, "This process may search a folder it has no permission on (it runs as root).");
        using var folder = new TempDirectory("archive-root-", create: true);
        using var db = new TempDbPath();
        using var restored = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        var root = Path.Combine(folder.Path, "archive");
        var files = new FileSystemReplicationSink(root);

        // A first store fills the archive, then closes.
        await using (var notifier = new EventNotifier())
        {
            using var first = Open(Options(db.DbFile, files), keys, notifier);
            var head = 0L;
            for (var i = 0; i < 3; i++)
                head = first.Append(Event($$"""{"first":{{i}}}""")).Sequence;
            await ReplicationWait.UntilAsync(first, s => s.DurableSequence == head, CatchUpTimeout, "the first store ships its events");
        }

        var archived = await ReadGenerationsAsync(files, await files.ListGenerationsAsync());
        archived.Should().NotBeEmpty("precondition: the first store left generations in the archive");

        // The store opened next makes its first listing while the archive root cannot be inspected.
        var sink = new RootHiddenOnFirstListingSink(files, folder.Path, root);
        await using (var notifier = new EventNotifier())
        {
            using var reopened = new SqliteEventStore(
                new SqliteConnectionFactory(Options(db.DbFile, sink)), new ManualClock(Origin), new MonotonicIdGenerator("reopened-"),
                notifier: notifier, chainKeyProvider: keys, payloadKeyProvider: keys);
            var head = 0L;
            for (var i = 0; i < 3; i++)
                head = reopened.Append(Event($$"""{"reopened":{{i}}}""")).Sequence;
            var durable = (await ReplicationWait.UntilAsync(
                reopened, s => s.DurableSequence == head, CatchUpTimeout, "the reopened store ships its events")).DurableSequence;
            sink.ListedWhileHidden.Should().BeTrue("precondition: the first listing ran while the root's folder granted no search");

            (await ReadGenerationsAsync(files, [.. archived.Keys])).Should().BeEquivalentTo(
                archived, options => options.ComparingRecordsByMembers(), "a store never writes over a generation the archive already held");
            using var fromCopy = await RestoreCopyAsync(files, restored.DbFile, keys);
            fromCopy.LastSequence.Should().BeGreaterThanOrEqualTo(
                durable, "a restore of the sink reaches every event the status reported durable");
        }
    }

    // Writes `count` events through a store with no sink, closed on return, so a replicating store opened over the file
    // next ships them in its first generation. Its own id prefix keeps its event ids apart from those of a store opened
    // through ReplicationFixture.Open, whose generator starts again.
    private static void SeedEvents(string dbFile, IKeyProvider keys, int count)
    {
        using var seed = new SqliteEventStore(
            new SqliteConnectionFactory(Options(dbFile)), new ManualClock(Origin), new MonotonicIdGenerator("seed-"),
            chainKeyProvider: keys, payloadKeyProvider: keys);
        for (var i = 0; i < count; i++)
            seed.Append(Event($$"""{"i":{{i}}}"""));
    }

    // A replicating store over `seeded` events its first generation shipped, then `unshipped` events no catch-up pass
    // ships, so only the close's final flush offers them to the sink. The pump holds its catch-up passes from the open
    // on; the first generation ships at the open, not in a catch-up pass, so the hold leaves it alone.
    private static async Task<SqliteEventStore> OpenWithUnshippedEventsAsync(
        string dbFile, IDurableReplicationSink sink, IKeyProvider keys, IEventNotifier notifier, int seeded, int unshipped)
    {
        SeedEvents(dbFile, keys, seeded);
        var store = Open(Options(dbFile, sink), keys, notifier);
        try
        {
            store.ReplicationPump!.HoldCatchUpForTests = true;
            await ReplicationWait.UntilAsync(
                store, s => s.DurableSequence == seeded, CatchUpTimeout, "the first generation ships the seeded events");
            for (var i = seeded; i < seeded + unshipped; i++)
                store.Append(Event($$"""{"i":{{i}}}"""));
            return store;
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    // A replicating store whose -wal SQLite reset under a generation that had shipped frames from it: the log starts
    // again from its first frame, under new salts, at the old file length (MEASURED on the pinned stack by the plan
    // check). A read transaction opened after the last append lets the rotation's checkpoint copy every frame into the
    // .db, but keeps its TRUNCATE from emptying the -wal; once that reader ends, the next append resets the log. No append
    // wakes the pump (ManualWakeNotifier), and each wake the test gives runs one catch-up pass. Returns the store, that
    // append's sequence and the -wal's length at the reset, with the pump parked at the start of the pass that will read
    // the reset log: the caller releases it through `passes`.
    private static async Task<(SqliteEventStore Store, long LastAppended, long WalLengthAtReset)> OpenWithResetWalAsync(
        string dbFile, string scratchDirectory, IDurableReplicationSink sink, ShipPassGate passes, IKeyProvider keys)
    {
        var notifier = new ManualWakeNotifier();
        // A busy timeout of 0, so the rotation's TRUNCATE reports the reader at once instead of waiting for it to end.
        var store = Open(Options(dbFile, sink, checkpointThresholdBytes: SmallThresholdBytes, busyTimeoutMs: 0), keys, notifier);
        try
        {
            var pump = store.ReplicationPump!;
            pump.BeforeShipPassForTests = passes.OnShipPass;

            // Parked here, the pump has finished its first generation and runs nothing while the -wal outgrows the threshold.
            passes.ParkNextPass();
            notifier.Wake();
            passes.WaitUntilParked(HangDeadline).Should().BeTrue("the pump starts a catch-up pass when woken");
            // Ten events at least: the -wal the open's own writes left can already be past the threshold.
            for (var i = 0; i < MaxAppendsToGrowTheWal && (i < 10 || WalLength(dbFile) < SmallThresholdBytes); i++)
                store.Append(Event($$"""{"i":{{i}}}"""));
            WalLength(dbFile).Should().BeGreaterThanOrEqualTo(SmallThresholdBytes, "precondition: the -wal outgrew the threshold");

            using (var reader = new SqliteConnectionFactory(Options(dbFile, busyTimeoutMs: 0)).Open())
            using (var read = reader.BeginTransaction(deferred: true))
            {
                using (var select = reader.CreateCommand())
                {
                    select.Transaction = read;
                    // A deferred transaction takes its snapshot at its first read: this one, which returns the head.
                    select.CommandText = "SELECT MAX(sequence) FROM events;";
                    select.ExecuteScalar();
                }

                // Released, the parked pass ships the frames, finds the -wal past the threshold and rotates, and the reader
                // keeps that rotation's checkpoint from emptying the -wal. The pump runs one pass at a time, so the next
                // pass parks only once that rotation has returned: the reader then ends with no checkpoint in flight.
                passes.ReleaseAll();
                passes.ParkNextPass();
                notifier.Wake();
                passes.WaitUntilParked(HangDeadline).Should().BeTrue("the next catch-up pass starts once the rotation returned");
            }

            var before = ReadWalHeader(dbFile, Path.Combine(scratchDirectory, "before-reset.wal"));
            var lastAppended = store.Append(Event("""{"over":"reset"}""")).Sequence;
            var after = ReadWalHeader(dbFile, Path.Combine(scratchDirectory, "after-reset.wal"));
            after.Salts.Should().NotBe(before.Salts, "precondition: SQLite started the log again under new salts");
            after.Length.Should().Be(before.Length, "precondition: the log started again inside the old run's length");
            return (store, lastAppended, after.Length);
        }
        catch
        {
            passes.ReleaseAll();
            store.Dispose();
            throw;
        }
    }

    // Wakes the pump, waits until it ships `appended`, and returns the sink's base-put count once that pass has returned.
    // The count is read while the next pass is parked at its start: the pump runs one pass at a time, so a rotation the
    // shipping pass decided on after it moved the durable position has put its base by then.
    private static async Task<int> ShipAndCountBasePutsAsync(
        SqliteEventStore store, BasePutCountingSink sink, ManualWakeNotifier notifier, ShipPassGate passes, long appended)
    {
        notifier.Wake();
        await ReplicationWait.UntilAsync(store, s => s.DurableSequence == appended, CatchUpTimeout, "the pump ships the append");
        passes.ParkNextPass();
        notifier.Wake();
        passes.WaitUntilParked(HangDeadline).Should().BeTrue("the next pass starts once the one that shipped the append returned");
        var basePuts = sink.BasePuts;
        passes.ReleaseAll();
        return basePuts;
    }

    // Lets a parked pass and a parked base put go on, then closes the store, so a fact that fails while the pump is
    // parked still ends with the store closed.
    private static void ReleaseAndClose(SqliteEventStore store, ParkingSink sink, ShipPassGate passes)
    {
        passes.ReleaseAll();
        sink.Release();
        store.Dispose();
    }

    // The -wal's length and its header's salts, bytes 16-23 of SQLite's WAL header (sqlite.org/fileformat2.html, 4.1),
    // read from a copy so no lock SQLite holds on the -wal is touched.
    private static (long Length, ulong Salts) ReadWalHeader(string dbFile, string copyPath)
    {
        LockFreeCopy.Copy(dbFile + "-wal", copyPath);
        var wal = File.ReadAllBytes(copyPath);
        return (wal.Length, BinaryPrimitives.ReadUInt64BigEndian(wal.AsSpan(16, 8)));
    }

    // Restores a copy of what the sink holds now into restoredDbFile, then opens it there with no sink.
    private static async Task<SqliteEventStore> RestoreCopyAsync(IDurableReplicationSink sink, string restoredDbFile, IKeyProvider keys)
    {
        var copy = await SnapshotSinkAsync(sink);
        var restore = () => SqliteEventStore.RestoreFromArchiveAsync(Options(restoredDbFile, copy));
        (await restore.Should().NotThrowAsync("the sink holds a complete generation")).Which.Should().BeTrue();
        return Reopen(restoredDbFile, keys);
    }

    // The base and the frames of each named generation, as the sink holds them now; a generation with no base reads an
    // empty one.
    private static async Task<Dictionary<string, ArchivedGeneration>> ReadGenerationsAsync(
        IDurableReplicationSink sink, IReadOnlyList<string> generations)
    {
        var read = new Dictionary<string, ArchivedGeneration>(StringComparer.Ordinal);
        foreach (var generation in generations)
        {
            using var baseBytes = new MemoryStream();
            if (await sink.OpenBaseAsync(generation) is { } baseStream)
            {
                await using (baseStream.ConfigureAwait(false))
                    await baseStream.CopyToAsync(baseBytes);
            }

            read[generation] = new ArchivedGeneration(baseBytes.ToArray(), await sink.ReadFramesAsync(generation));
        }

        return read;
    }

    // Appends `events` events through a store with no sink, whose -wal then holds all of them (far below SQLite's
    // automatic checkpoint), and copies that -wal to copyPath while the store still holds it open.
    private static void CopyWalOfAppendedEvents(string dbFile, string copyPath, int events)
    {
        using var store = Open(Options(dbFile), new InMemoryKeyProvider(), notifier: null);
        for (var i = 0; i < events; i++)
            store.Append(Event($$"""{"i":{{i}}}"""));
        LockFreeCopy.Copy(dbFile + "-wal", copyPath);
    }

    // The bytes of a -wal that holds one commit frame. The table is created and checkpointed into the .db, and the
    // TRUNCATE empties the -wal, so the one-row insert starts the log again and writes only the table's one page.
    private static byte[] OneCommitWal(string dbFile, string copyPath)
    {
        using var connection = new SqliteConnectionFactory(Options(dbFile)).Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "CREATE TABLE one_row (x INTEGER);";
        cmd.ExecuteNonQuery();
        // Returns one row (busy, log frames, checkpointed frames), unread: with no other connection, nothing is busy.
        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        cmd.ExecuteNonQuery();
        cmd.CommandText = "INSERT INTO one_row (x) VALUES (1);";
        cmd.ExecuteNonQuery();
        LockFreeCopy.Copy(dbFile + "-wal", copyPath);
        return File.ReadAllBytes(copyPath);
    }

    // A replicating store whose payloads are encrypted under a revocable key provider, holding what each closing write
    // acts on: events on one stream, one of them under a key scope label, and a saved snapshot. Returns once the pump
    // shipped the events.
    private static async Task<SqliteEventStore> OpenWithErasableRowsAsync(
        string dbFile, ParkingSink sink, IKeyProvider keys, IEventNotifier notifier)
    {
        var store = Open(Options(dbFile, sink), keys, notifier);
        store.Append(Event("""{"i":1}"""));
        store.Append(Event("""{"i":2}""") with { KeyScope = Label });
        var head = store.Append(Event("""{"i":3}""")).Sequence;
        new SqliteSnapshotStore(store).Save(new Snapshot { ProjectionName = Projection, ThroughSequence = head, State = [1], CreatedAt = Origin });
        await ReplicationWait.UntilAsync(store, s => s.DurableSequence == head, CatchUpTimeout, "the pump ships the setup events");
        return store;
    }

    // Each write that commits through the store's writer connection outside the projection writes, as a call on the
    // rows OpenWithErasableRowsAsync left. TruncateBelow(2, 1) drops event 1, covered by the caller's own number.
    private static Action ClosingWrite(string write, SqliteEventStore store) => write switch
    {
        nameof(ICompactionMaintenance.ShredStreamKey) => () => store.Maintenance.ShredStreamKey(StreamId),
        nameof(ICompactionMaintenance.RevokeScopeKey) => () => store.Maintenance.RevokeScopeKey(StreamId),
        nameof(ICompactionMaintenance.RewritePayload) => () => store.Maintenance.RewritePayload(1, """{"rewritten":true}"""),
        nameof(ICompactionMaintenance.RechainLog) => store.Maintenance.RechainLog,
        nameof(ICompactionMaintenance.TruncateBelow) => () => store.Maintenance.TruncateBelow(2, 1),
        nameof(ICompactionMaintenance.ShredKeyScope) => () => store.Maintenance.ShredKeyScope(StreamId, Label),
        nameof(ICompactionMaintenance.RevokeKeyScope) => () => store.Maintenance.RevokeKeyScope(StreamId, Label),
        nameof(SqliteSnapshotStore.Delete) => () => new SqliteSnapshotStore(store).Delete(Projection, store.LastSequence),
        _ => throw new ArgumentOutOfRangeException(nameof(write), write, "no closing write of that name"),
    };

    // Closes the store on its own thread and runs inWindow while the close's final flush is parked in the sink's base
    // put: the store is closing and its writer connection is still open (ReplicationDisposalRaceTests). Then it releases
    // the flush and waits for the close to finish.
    private static void InParkedClose(SqliteEventStore store, ParkingSink sink, Action inWindow)
    {
        sink.ParkNextBasePut();
        // A dedicated thread, not the thread pool, which a parallel suite can saturate.
        var close = new Thread(store.Dispose) { IsBackground = true };
        close.Start();
        try
        {
            sink.WaitUntilParked(HangDeadline).Should().BeTrue("the close's final flush reaches the sink's base put, so the window is open");
            inWindow();
        }
        finally
        {
            sink.Release();
            close.Join(HangDeadline).Should().BeTrue("the close finishes once its final flush is released");
        }
    }

    // Options for a replicating store whose connections keep at most ten pages in their cache. SQLite writes a
    // transaction's pages to the -wal before it commits once they outgrow the cache (sqlite.org/pragma.html,
    // cache_spill), so a large transaction that rolls back leaves them in the -wal past the last commit. The threshold
    // keeps the pump from rotating, so that -wal is the one it ships.
    private static SqliteDatabaseOptions TenPageCacheOptions(string dbFile, IDurableReplicationSink sink) => new()
    {
        DataSource = dbFile,
        Password = Password,
        Pooling = false,
        ReplicationSink = sink,
        ReplicationCheckpointThresholdBytes = NoRotationThresholdBytes,
        OnConnectionOpened = connection =>
        {
            using var cmd = connection.CreateCommand();
            // A positive cache_size is this connection's page cache, in pages. The pragma returns no row.
            cmd.CommandText = "PRAGMA cache_size = 10;";
            cmd.ExecuteNonQuery();
        },
    };

    // A JSON payload around 1500 random bytes, which payload compression cannot shrink, so each row fills its page.
    private static string IncompressiblePayload() => $$"""{"blob":"{{Convert.ToBase64String(RandomNumberGenerator.GetBytes(1500))}}"}""";

    private static long WalLength(string dbFile) => new FileInfo(dbFile + "-wal").Length;

    // The transactional projection's read model: one row per event it applied, written in the page's transaction.
    private static void CreateSeenTable(string dbFile)
    {
        using var connection = new SqliteConnectionFactory(Options(dbFile)).Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "CREATE TABLE seen (sequence INTEGER PRIMARY KEY);";
        cmd.ExecuteNonQuery();
    }

    private static void RecordSeen(EventEnvelope @event, SqliteProjectionContext context)
    {
        using var cmd = context.Command();
        cmd.CommandText = "INSERT INTO seen (sequence) VALUES ($sequence);";
        cmd.Parameters.AddWithValue("$sequence", @event.Sequence);
        cmd.ExecuteNonQuery();
    }

    private static long CountSeen(string dbFile)
    {
        using var connection = new SqliteConnectionFactory(Options(dbFile)).Open();
        using var cmd = connection.CreateCommand();
        // One row: how many events the read model recorded.
        cmd.CommandText = "SELECT COUNT(*) FROM seen;";
        return (long)cmd.ExecuteScalar()!;
    }

    // Parks the next catch-up pass at its start (the pump's BeforeShipPassForTests) until the test releases it. The pump
    // runs one pass at a time, so once a pass is parked every earlier pass, and any rotation it ran, has returned.
    private sealed class ShipPassGate : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly List<ManualResetEventSlim> _events = [];
        private readonly List<ManualResetEventSlim> _releases = [];
        private ManualResetEventSlim? _parked;
        private ManualResetEventSlim? _next;

        // Arms the gate for the next pass. Call it after ReleaseAll, which would also release a pass armed before it.
        public void ParkNextPass()
        {
            lock (_gate)
            {
                _parked = new ManualResetEventSlim(false);
                _next = new ManualResetEventSlim(false);
                _events.AddRange([_parked, _next]);
                _releases.Add(_next);
            }
        }

        public bool WaitUntilParked(TimeSpan timeout)
        {
            ManualResetEventSlim? parked;
            lock (_gate)
                parked = _parked;
            return parked is not null && parked.Wait(timeout);
        }

        public void ReleaseAll()
        {
            lock (_gate)
            {
                foreach (var release in _releases)
                    release.Set();
            }
        }

        public void OnShipPass()
        {
            ManualResetEventSlim? parked;
            ManualResetEventSlim? release;
            lock (_gate)
                (parked, release, _next) = (_parked, _next, null);

            if (release is null)
                return; // not armed: this pass runs on
            parked!.Set();
            release.Wait(CancellationToken.None); // the test, not the pump, decides when the pass goes on
        }

        // Called once the store is closed, so no pass waits on an event any more.
        public void Dispose()
        {
            lock (_gate)
            {
                foreach (var waitable in _events)
                {
                    waitable.Set();
                    waitable.Dispose();
                }
            }
        }
    }

    // A notifier that never wakes its subscribers. The port lets a notifier coalesce heads (IEventNotifier, ADR-0068);
    // this one coalesces every head away, so a replication pump on it ships only at its first generation and its close.
    private sealed class SilentNotifier : IEventNotifier
    {
        public void NotifyAppended(long headSequence)
        {
            // Never delivered: the subscriber is not woken.
        }

        public IDisposable Subscribe(Action<long> onAdvanced) => NoopDisposable.Instance;
    }

    // A sink that accepts every base and, once armed, refuses every frame append (the sink of
    // ReplicationHealthTests.ThrowingReplicationSink, armed).
    private sealed class FramesRefusingSink(IDurableReplicationSink inner) : DelegatingReplicationSink(inner)
    {
        private volatile bool _refusing;
        private volatile bool _refused;

        public bool RefusedFrames => _refused;

        public void RefuseFrames() => _refusing = true;

        // A faulted task, the way a real sink's failed I/O surfaces, not a synchronous throw.
        public override Task AppendFramesAsync(string generation, ReadOnlyMemory<byte> frames, CancellationToken cancellationToken = default)
        {
            if (!_refusing)
                return base.AppendFramesAsync(generation, frames, cancellationToken);
            _refused = true;
            return Task.FromException(new IOException("the sink refuses frame appends"));
        }
    }

    // A sink that, once armed, refuses every base put and every frame append, so a final flush and each retry of it fail.
    private sealed class ShipRefusingSink(IDurableReplicationSink inner) : DelegatingReplicationSink(inner)
    {
        public const string Refusal = "the sink refuses every base and every frame";

        private volatile bool _refusing;

        public void Refuse() => _refusing = true;

        // Faulted tasks, the way a real sink's failed I/O surfaces, not synchronous throws.
        public override Task PutBaseAsync(string generation, Stream snapshot, CancellationToken cancellationToken = default) =>
            _refusing ? Task.FromException(new IOException(Refusal)) : base.PutBaseAsync(generation, snapshot, cancellationToken);

        public override Task AppendFramesAsync(string generation, ReadOnlyMemory<byte> frames, CancellationToken cancellationToken = default) =>
            _refusing ? Task.FromException(new IOException(Refusal)) : base.AppendFramesAsync(generation, frames, cancellationToken);
    }

    // A sink that, once armed, fails the next manifest put, then forwards every call again.
    private sealed class ManifestFailingSink(IDurableReplicationSink inner) : DelegatingReplicationSink(inner)
    {
        private int _armed;
        private volatile bool _failed;

        public bool FailedAManifestPut => _failed;

        public void FailNextManifestPut() => Volatile.Write(ref _armed, 1);

        public override Task PutManifestAsync(string generation, ReplicationManifest manifest, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 0)
                return base.PutManifestAsync(generation, manifest, cancellationToken);
            _failed = true;
            return Task.FromException(new IOException("the sink fails this manifest put"));
        }
    }

    // A sink whose first listing fails, the way a network sink's passing outage surfaces, then forwards every call.
    private sealed class ListFailingOnceSink(IDurableReplicationSink inner) : DelegatingReplicationSink(inner)
    {
        private int _listed;

        public bool FailedAListing => Volatile.Read(ref _listed) == 1;

        public override Task<IReadOnlyList<string>> ListGenerationsAsync(CancellationToken cancellationToken = default) =>
            Interlocked.Exchange(ref _listed, 1) == 0
                ? Task.FromException<IReadOnlyList<string>>(new IOException("the sink's first listing fails"))
                : base.ListGenerationsAsync(cancellationToken);
    }

    // A sink whose first listing runs while the folder that holds the archive root grants no permission, so the root
    // exists but its existence cannot be told: a network share in a passing outage. The mode comes back after that
    // listing, before any other call. Unix only.
    [UnsupportedOSPlatform("windows")]
    private sealed class RootHiddenOnFirstListingSink(IDurableReplicationSink inner, string rootFolder, string root)
        : DelegatingReplicationSink(inner)
    {
        private int _listed;
        private volatile bool _listedWhileHidden;

        public bool ListedWhileHidden => _listedWhileHidden;

        public override async Task<IReadOnlyList<string>> ListGenerationsAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _listed, 1) == 1)
                return await base.ListGenerationsAsync(cancellationToken);

            var mode = File.GetUnixFileMode(rootFolder);
            File.SetUnixFileMode(rootFolder, UnixFileMode.None);
            try
            {
                _listedWhileHidden = !Directory.Exists(root);
                return await base.ListGenerationsAsync(cancellationToken);
            }
            finally
            {
                File.SetUnixFileMode(rootFolder, mode);
            }
        }
    }

    // What one generation of an archive holds: its base and its frames, byte for byte.
    private sealed record ArchivedGeneration(byte[] Base, byte[] Frames);

    // A sink that counts the base snapshots it is handed and forwards every call to a real inner sink.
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

    // A sink that, once armed, parks the next base put until the test releases it (the BlockingFinalFlushSink of
    // ReplicationDisposalRaceTests). Armed right before a close, the base put it parks is the close's final flush.
    private sealed class ParkingSink(IDurableReplicationSink inner) : DelegatingReplicationSink(inner), IDisposable
    {
        private readonly ManualResetEventSlim _parked = new(false);
        private readonly ManualResetEventSlim _release = new(false);
        private volatile bool _armed;

        public void ParkNextBasePut() => _armed = true;

        public bool WaitUntilParked(TimeSpan timeout) => _parked.Wait(timeout);

        public void Release() => _release.Set();

        public override Task PutBaseAsync(string generation, Stream snapshot, CancellationToken cancellationToken = default)
        {
            if (_armed)
            {
                _armed = false;
                _parked.Set();
                _release.Wait(CancellationToken.None); // the test, not the pump's token, decides when the flush goes on
            }

            return base.PutBaseAsync(generation, snapshot, cancellationToken);
        }

        public void Dispose()
        {
            _parked.Dispose();
            _release.Dispose();
        }
    }
}
