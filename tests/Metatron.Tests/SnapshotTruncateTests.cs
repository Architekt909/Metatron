using Metatron.Projections;
using Metatron.Snapshots;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Snapshot + log-truncation / scavenge (Metatron ADR-0007): after snapshotting a projection and physically
/// removing the prefix below a watermark, replay-from-snapshot reproduces the exact full-replay state — and the
/// consumer-asserted (numeric) truncation refuses when the coverage it is given falls short of the removed range. It
/// reads no snapshot; the overload that verifies coverage against the stored snapshots is
/// <see cref="SnapshotVerifiedTruncationTests"/>.
/// </summary>
public sealed class SnapshotTruncateTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int n) => new()
    {
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
    };

    [Fact]
    public void Replay_from_snapshot_equals_full_replay_after_truncation()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        var store = fixture.Store;
        var snapshots = new SqliteSnapshotStore(store);
        foreach (var n in new[] { 3, 5, 7, 11, 13, 17 })
            store.Append(Data(n));

        // Reference state from a full replay over the intact log.
        var full = new SnapshotableSum();
        new Replayer(store).Rebuild(full);

        // Snapshot at sequence 4, then physically drop everything below 5.
        var atFour = new SnapshotableSum();
        new Replayer(store).Rebuild(atFour, throughSequence: 4);
        snapshots.Save(new Snapshot
        {
            ProjectionName = atFour.Name,
            ThroughSequence = atFour.Position,
            State = atFour.CaptureState(),
            CreatedAt = Origin,
        });

        var removed = store.Maintenance.TruncateBelow(keepFromSequence: 5, coveredThroughSequence: 4);

        removed.Should().Be(4);
        store.ReadFrom(0).Select(e => e.Sequence).Should().Equal([5L, 6L], "the prefix is gone");

        // A plain rebuild can no longer reach the full state; replay-from-snapshot can.
        var resumed = new SnapshotableSum();
        new Replayer(store).RebuildFromSnapshot(resumed, snapshots);

        resumed.Sum.Should().Be(full.Sum);
        resumed.Position.Should().Be(full.Position);
    }

    [Fact]
    public void Truncation_with_a_short_asserted_coverage_is_refused()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        foreach (var n in new[] { 1, 2, 3, 4, 5, 6 })
            fixture.Store.Append(Data(n));

        // The caller asserts coverage only through 2, but asks to drop everything below 5 (i.e. up to 4) — must refuse.
        var act = () => fixture.Store.Maintenance.TruncateBelow(keepFromSequence: 5, coveredThroughSequence: 2);

        act.Should().Throw<InvalidOperationException>().WithMessage(
            "Refusing to truncate below 5: snapshots only cover through 2. Snapshot every projection to at least sequence 4 first.");
        fixture.Store.ReadFrom(0).Select(e => e.Sequence).Should().Equal([1L, 2L, 3L, 4L, 5L, 6L], "nothing was removed");
    }

    [Fact]
    public void Rebuild_from_snapshot_falls_back_to_full_when_no_snapshot_exists()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        foreach (var n in new[] { 3, 5, 7 })
            fixture.Store.Append(Data(n));

        var resumed = new SnapshotableSum();
        new Replayer(fixture.Store).RebuildFromSnapshot(resumed, new InMemorySnapshotStore());

        resumed.Sum.Should().Be(15);
        resumed.Position.Should().Be(3);
    }

    [Fact]
    public void Rebuild_from_snapshot_falls_back_for_a_non_snapshotable_projection()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        foreach (var n in new[] { 3, 5, 7 })
            fixture.Store.Append(Data(n));

        // SummingProjection does not implement ISnapshotable, so this must fold the whole log.
        var projection = new SummingProjection();
        new Replayer(fixture.Store).RebuildFromSnapshot(projection, new InMemorySnapshotStore());

        projection.Sum.Should().Be(15);
    }

    [Fact]
    public void Sqlite_and_in_memory_snapshot_stores_agree()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        var sqlite = new SqliteSnapshotStore(fixture.Store);
        var memory = new InMemorySnapshotStore();

        Snapshot Make(long seq) => new()
        {
            ProjectionName = "p",
            ThroughSequence = seq,
            State = [(byte)seq],
            CreatedAt = Origin,
        };

        foreach (var seq in new long[] { 4, 9, 2 })
        {
            sqlite.Save(Make(seq));
            memory.Save(Make(seq));
        }

        sqlite.TryLoadLatest("p")!.ThroughSequence.Should().Be(memory.TryLoadLatest("p")!.ThroughSequence);
        sqlite.List("p").Select(s => s.ThroughSequence).Should().Equal(memory.List("p").Select(s => s.ThroughSequence));

        sqlite.Delete("p", 9);
        memory.Delete("p", 9);
        sqlite.TryLoadLatest("p")!.ThroughSequence.Should().Be(memory.TryLoadLatest("p")!.ThroughSequence);
    }
}
