using Metatron.Projections;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests.Scenarios;

/// <summary>
/// The malevolent lens: consumer-supplied implementations behind the ports that throw,
/// return garbage, or violate their contract. The kernel's job is to fail LOUD through the same public seam
/// the consumer drives — never swallow the failure, never corrupt the append-only log, never silently produce
/// a half-folded projection that looks complete. Reuses the throwing/non-thread-safe/corruption fakes where
/// they exist, and focused hostile doubles for the rest. Synthetic domain only (ADR-0001).
/// </summary>
public sealed class AdversarialPortTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(string stream = "s", string payload = "{\"n\":1}") =>
        new() { StreamId = stream, Kind = "k", Payload = payload, SchemaVersion = 1 };

    private static EventEnvelope Env(long seq) => new()
    {
        Id = $"evt-{seq}",
        Sequence = seq,
        OccurredAt = Origin,
        StreamId = "s",
        Kind = "k",
        Payload = $$"""{"n":{{seq}}}""",
        SchemaVersion = 1,
    };

    // ── A throwing consumer fold blows up LOUD, not silently ─────────────────────────────────────────────

    [Fact]
    public void A_projection_that_throws_during_replay_propagates_through_the_replayer_never_swallowed()
    {
        var log = new InMemoryEventLog(new ManualClock(Origin), new MonotonicIdGenerator());
        for (var i = 0; i < 3; i++)
            log.Append(Data());

        var hostile = new ThrowingProjection(throwOnApplyNumber: 2);
        var rebuild = () => new Replayer(log).Rebuild(hostile);

        rebuild.Should().Throw<InvalidOperationException>().WithMessage("*refuses to apply event #2*");
        // The first event was applied before the throw; the projection is left mid-fold (NOT silently
        // "complete"). The consumer sees the exception and must rebuild — the kernel never hides it.
        hostile.AppliedCount.Should().Be(1);
    }

    [Fact]
    public void A_throwing_projection_in_the_catch_up_pump_leaves_the_checkpoint_at_the_last_good_page()
    {
        var log = new InMemoryEventLog(new ManualClock(Origin), new MonotonicIdGenerator());
        for (var i = 0; i < 5; i++)
            log.Append(Data());

        var checkpoints = new InMemoryCheckpointStore();
        // Page size 2: the first page (events 1,2) applies and checkpoints at 2; the hostile projection
        // throws on the 3rd Apply overall — i.e. the first event of page two — so the checkpoint must NOT
        // advance past the last fully-applied page.
        var pump = new CatchUpPump(log, checkpoints, pageSize: 2);
        var hostile = new ThrowingProjection(throwOnApplyNumber: 3);

        var run = () => pump.RunToHead(hostile);

        run.Should().Throw<InvalidOperationException>().WithMessage("*refuses to apply event #3*");
        checkpoints.GetPosition(hostile.Name).Should().Be(2, "the checkpoint never points past folded state");
    }

    // ── A hostile read-port that violates its contract fails loud ────────────────────────────────────────

    [Fact]
    public void A_log_that_returns_a_null_page_fails_loud_with_an_error_naming_the_read_port()
    {
        var hostile = new HostileEventLog([Env(1), Env(2)], HostileEventLog.Mode.NullPage);

        var rebuild = () => new Replayer(hostile).Rebuild(new SummingProjection());
        var catchUp = () => new CatchUpPump(hostile, new InMemoryCheckpointStore()).RunToHead(new SummingProjection());

        // A null page must surface as an error that names the contract it broke, never a quiet "0 events folded" a
        // consumer would mistake for an empty log, and never a bare NullReferenceException from inside the pager.
        rebuild.Should().Throw<InvalidOperationException>().WithMessage("*returned null from ReadFrom*");
        catchUp.Should().Throw<InvalidOperationException>().WithMessage("*returned null from ReadFrom*");
    }

    [Fact]
    public void A_log_that_returns_events_out_of_order_is_refused_before_any_event_is_folded_twice()
    {
        // The read-port CONTRACT is ascending order (ADR-0005). The pager takes its next cursor from a page's last event,
        // so a descending page moves the cursor backwards: past one page the pages overlap and events are applied
        // twice, a silently wrong projection. Both folds check each page and refuse instead, naming the read port.
        var descending = new HostileEventLog([Env(1), Env(2), Env(3)], HostileEventLog.Mode.Descending);

        var rebuild = () => new Replayer(descending).Rebuild(new SummingProjection());
        var catchUp = () => new CatchUpPump(descending, new InMemoryCheckpointStore()).RunToHead(new SummingProjection());

        rebuild.Should().Throw<InvalidOperationException>().WithMessage("*sequence 2 after 3*ascending order*");
        catchUp.Should().Throw<InvalidOperationException>().WithMessage("*sequence 2 after 3*ascending order*");
    }

    // ── A hostile consumer codec ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_codec_that_throws_on_encode_surfaces_loud_and_leaves_no_partial_row()
    {
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
        using var store = new SqliteEventStore(
            factory, new ManualClock(Origin), new MonotonicIdGenerator(),
            new ExplodingCodec(), compressionMinBytes: 4);

        // Payload is above the compression threshold, so the store routes it through the hostile codec.
        var append = () => store.Append(Data(payload: "{\"big\":\"aaaaaaaaaaaaaaaaaaaa\"}"));

        append.Should().Throw<InvalidOperationException>().WithMessage("*refuses to encode*");
        // The encode happens before any row write — the log is still empty, no torn row landed.
        store.LastSequence.Should().Be(0);
        store.ReadFrom(0).Should().BeEmpty();
    }

    [Fact]
    public void Reopening_a_compressed_store_without_the_codec_fails_loud_naming_the_codec_never_returns_garbage()
    {
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true };
        var big = "{\"v\":\"" + new string('z', 200) + "\"}";

        using (var withCodec = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            new ZstdPayloadCodec(), compressionMinBytes: 16))
        {
            withCodec.Append(Data(payload: big)); // stored as a zstd BLOB (codec id 1)
        }

        // A consumer reopens the SAME database but forgets to wire the codec. The compressed row cannot be
        // decoded — this must be a loud, actionable error naming the codec, NOT silent garbage bytes.
        using var noCodec = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator());

        var read = () => noCodec.ReadFrom(0);

        read.Should().Throw<InvalidOperationException>().WithMessage("*codec*no matching IPayloadCodec*");
    }

    // ── A consumer projection that mis-decodes its own snapshot blob ─────────────────────────────────────

    [Fact]
    public void A_snapshot_blob_the_projection_cannot_decode_surfaces_the_consumers_error_not_a_silent_wrong_state()
    {
        var log = new InMemoryEventLog(new ManualClock(Origin), new MonotonicIdGenerator());
        for (var i = 0; i < 3; i++)
            log.Append(Data());

        var snapshots = new InMemorySnapshotStore();
        // A corrupt/wrong-sized snapshot blob (SnapshotableSum expects 16 bytes; give it 3).
        snapshots.Save(new Metatron.Snapshots.Snapshot
        {
            ProjectionName = new SnapshotableSum().Name,
            ThroughSequence = 2,
            State = [1, 2, 3],
            CreatedAt = Origin,
        });

        var restore = () => new Replayer(log).RebuildFromSnapshot(new SnapshotableSum(), snapshots);

        // RestoreState is the consumer's opaque decode; a bad blob throws THE CONSUMER's exception, and Metatron
        // neither swallows it nor masks it as success. Asserting the exact type BinaryPrimitives raises for a
        // too-short span also proves it arrives unwrapped: a Metatron wrapper would be a different type.
        restore.Should().ThrowExactly<ArgumentOutOfRangeException>();
    }
}
