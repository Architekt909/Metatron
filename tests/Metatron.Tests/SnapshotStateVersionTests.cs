using System.Buffers.Binary;
using System.Text.Json;
using Metatron.Projections;
using Metatron.Snapshots;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// ADR-0064 — snapshot state versioning. A stored snapshot carries the consumer-declared
/// <see cref="Snapshot.StateVersion"/>; on restore the replayer REFUSES one whose version does not match the
/// projection's current <see cref="ISnapshotable.StateVersion"/> (a stale-format blob restored into changed
/// code would seed wrong-but-plausible state), forcing a full rebuild — the same fail-closed philosophy as
/// ADR-0048. Version 0 is the legacy/unversioned default, so pre-versioning snapshots keep working.
/// </summary>
public sealed class SnapshotStateVersionTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int n) => new()
    {
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
    };

    // A snapshottable summing projection whose declared StateVersion is set per instance — so a test can
    // capture at one version and restore under another, exactly as a consumer's projection shape drifting would.
    private sealed class VersionedSum(int stateVersion) : IProjection, ISnapshotable
    {
        public string Name => "test.versioned-sum";
        public long Position { get; private set; }
        public long Sum { get; private set; }
        public int StateVersion => stateVersion;

        public void Reset()
        {
            Position = 0;
            Sum = 0;
        }

        public void Apply(EventEnvelope @event)
        {
            using var doc = JsonDocument.Parse(@event.Payload);
            Sum += doc.RootElement.GetProperty("n").GetInt64();
            Position = @event.Sequence;
        }

        public byte[] CaptureState()
        {
            var buffer = new byte[16];
            BinaryPrimitives.WriteInt64LittleEndian(buffer, Sum);
            BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(8), Position);
            return buffer;
        }

        public void RestoreState(byte[] state)
        {
            Sum = BinaryPrimitives.ReadInt64LittleEndian(state);
            Position = BinaryPrimitives.ReadInt64LittleEndian(state.AsSpan(8));
        }
    }

    private static InMemoryEventLog NewLog(int count)
    {
        var log = new InMemoryEventLog(new ManualClock(Origin), new MonotonicIdGenerator());
        for (var n = 1; n <= count; n++)
            log.Append(Data(n));
        return log;
    }

    // Capture a snapshot of `projection` at `throughSequence` over `log`, stamping its StateVersion.
    private static Snapshot CaptureAt(InMemoryEventLog log, VersionedSum projection, long throughSequence) =>
        FoldedSnapshot.Of(projection, log, throughSequence, Origin);

    [Fact]
    public void Restore_succeeds_and_equals_full_replay_when_the_state_version_matches()
    {
        var log = NewLog(5);
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(CaptureAt(log, new VersionedSum(1), throughSequence: 3));

        var resumed = new VersionedSum(1);
        new Replayer(log).RebuildFromSnapshot(resumed, snapshots);

        resumed.Sum.Should().Be(15);       // 1+2+3 from the snapshot, then +4+5 folded — same as a full rebuild
        resumed.Position.Should().Be(5);
    }

    [Fact]
    public void Restore_is_refused_when_the_state_version_changed()
    {
        var log = NewLog(5);
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(CaptureAt(log, new VersionedSum(1), throughSequence: 3)); // captured at version 1

        // The projection's code moved to version 2: restoring the v1 blob would seed wrong state, so refuse.
        var resumed = new VersionedSum(2);
        var act = () => new Replayer(log).RebuildFromSnapshot(resumed, snapshots);

        act.Should().Throw<SnapshotStateVersionMismatchException>()
            .Where(e => e.ProjectionName == resumed.Name && e.StoredStateVersion == 1 && e.CurrentStateVersion == 2);
    }

    [Fact]
    public void Unversioned_snapshots_restore_unchanged_the_legacy_policy()
    {
        // A consumer that never opts in keeps StateVersion 0 on both the snapshot and the projection → matches,
        // so behavior is identical to before ADR-0064 (no protection, no surprise).
        var log = NewLog(5);
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(CaptureAt(log, new VersionedSum(0), throughSequence: 3)); // default version 0

        var resumed = new VersionedSum(0);
        new Replayer(log).RebuildFromSnapshot(resumed, snapshots);

        resumed.Sum.Should().Be(15);
    }

    [Fact]
    public void A_versioned_projection_refuses_a_legacy_unversioned_snapshot()
    {
        // Fail-safe: a projection that opted into version 1 must NOT silently restore a legacy version-0 blob.
        var log = NewLog(5);
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(CaptureAt(log, new VersionedSum(0), throughSequence: 3)); // legacy stamp 0

        var resumed = new VersionedSum(1);
        var act = () => new Replayer(log).RebuildFromSnapshot(resumed, snapshots);

        act.Should().Throw<SnapshotStateVersionMismatchException>()
            .Where(e => e.StoredStateVersion == 0 && e.CurrentStateVersion == 1);
    }

    [Fact]
    public void RebuildTo_also_enforces_the_state_version()
    {
        // The version guard lives in the shared restore path, so the time-travel entry point enforces it too.
        var log = NewLog(5);
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(CaptureAt(log, new VersionedSum(3), throughSequence: 3));

        var resumed = new VersionedSum(4);
        var act = () => new Replayer(log).RebuildTo(resumed, throughSequence: 5, snapshots);
        act.Should().Throw<SnapshotStateVersionMismatchException>()
            .Where(e => e.StoredStateVersion == 3 && e.CurrentStateVersion == 4);
    }

    [Fact]
    public void Sqlite_snapshot_store_persists_and_returns_the_state_version()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        var snapshots = new SqliteSnapshotStore(fixture.Store);

        snapshots.Save(new Snapshot { ProjectionName = "p", ThroughSequence = 2, State = [1, 2, 3], CreatedAt = Origin, StateVersion = 7 });
        snapshots.TryLoadLatest("p")!.StateVersion.Should().Be(7);

        // A snapshot saved WITHOUT a version (a consumer that never versions its state) reads back as the legacy 0.
        snapshots.Save(new Snapshot { ProjectionName = "q", ThroughSequence = 1, State = [9], CreatedAt = Origin });
        snapshots.TryLoadLatest("q")!.StateVersion.Should().Be(0);
    }

    [Fact]
    public void Version_mismatch_after_truncation_is_a_dead_end_that_throws_both_ways()
    {
        // The inherent dead-end (ADR-0064): the snapshot is stale-format (refused) AND the events it would let us
        // rebuild from were truncated away — so neither resume nor rebuild can produce correct state, and BOTH
        // throw (never a silent guess). A real SQLite store, because only it can truncate.
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        foreach (var n in new[] { 1, 2, 3, 4, 5 })
            fixture.Store.Append(Data(n));

        var snapshots = new SqliteSnapshotStore(fixture.Store);
        var atTwo = new VersionedSum(1);
        new Replayer(fixture.Store).Rebuild(atTwo, throughSequence: 2);
        snapshots.Save(new Snapshot
        {
            ProjectionName = atTwo.Name,
            ThroughSequence = 2,
            State = atTwo.CaptureState(),
            CreatedAt = Origin,
            StateVersion = 1,
        });

        // Drop 1..2 (the snapshot covers through 2); 3..5 survive.
        fixture.Store.Maintenance.TruncateBelow(keepFromSequence: 3, coveredThroughSequence: 2).Should().Be(2);

        // The projection moved to version 2 → the snapshot is refused.
        var resumed = new VersionedSum(2);
        ((Action)(() => new Replayer(fixture.Store).RebuildFromSnapshot(resumed, snapshots)))
            .Should().Throw<SnapshotStateVersionMismatchException>();

        // The recovery — a full rebuild — cannot help either: the prefix is gone, so it fails loud too.
        ((Action)(() => new Replayer(fixture.Store).Rebuild(new VersionedSum(2))))
            .Should().Throw<TruncatedHistoryException>();
    }
}
