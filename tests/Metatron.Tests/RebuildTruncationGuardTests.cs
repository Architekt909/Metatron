using Metatron.Projections;
using Metatron.Snapshots;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The plain <see cref="Replayer.Rebuild"/> — the most-copied replay method — must FAIL LOUD when the log's
/// prefix was truncated, not silently fold from the lowest surviving event and return prefix-missing state
/// (ADR-0048). It gets the same bounded retention probe <see cref="Replayer.RebuildTo"/> already
/// carries: a from-scratch fold needs sequence 1 intact, so a lowest-retained sequence above 1 means the
/// prefix was scavenged and ANY fold from empty would silently miss it. An intact log is unaffected, and the
/// empty-state rebuild (throughSequence 0) is always reachable.
/// </summary>
public sealed class RebuildTruncationGuardTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int n) => new()
    {
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
    };

    private static TempEventStore SeededStore(out SnapshotableSum fullState)
    {
        var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        foreach (var n in new[] { 1, 2, 3, 4, 5, 6 })
            fixture.Store.Append(Data(n));

        fullState = new SnapshotableSum();
        new Replayer(fixture.Store).Rebuild(fullState); // reference state over the still-intact log
        return fixture;
    }

    [Fact]
    public void Plain_Rebuild_over_a_truncated_prefix_fails_loud_instead_of_returning_partial_state()
    {
        using var fixture = SeededStore(out var full);
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(new Snapshot
        {
            ProjectionName = full.Name,
            ThroughSequence = 2,
            State = SnapshotState(fixture.Store, 2),
            CreatedAt = Origin,
        });

        // Physically remove sequences 1..2 (a snapshot covers through 2).
        var removed = fixture.Store.Maintenance.TruncateBelow(keepFromSequence: 3, coveredThroughSequence: 2);
        removed.Should().Be(2);
        fixture.Store.ReadFrom(0).Should().HaveCount(4); // sequences 3..6 survive

        // Without the guard this would fold 3..6 from empty and return Sum=18 (missing 1+2=3) with no signal.
        // Instead: the from-scratch fold refuses because the prefix it needs is gone.
        var partial = new SnapshotableSum();
        var rebuild = () => new Replayer(fixture.Store).Rebuild(partial);

        var ex = rebuild.Should().Throw<TruncatedHistoryException>(
            "a from-scratch Rebuild cannot reach the full state once the prefix is truncated — it must refuse, not silently return partial state")
            .Which;
        ex.FirstRetainedSequence.Should().Be(3, "the lowest surviving sequence is reported");
        ex.ProjectionName.Should().Be(partial.Name);

        // The escape hatch still works: resume from the covering snapshot reaches the exact full state.
        var resumed = new SnapshotableSum();
        new Replayer(fixture.Store).RebuildFromSnapshot(resumed, snapshots);
        resumed.Sum.Should().Be(full.Sum);
        resumed.Position.Should().Be(full.Position);
    }

    [Fact]
    public void RebuildAll_propagates_the_truncation_guard()
    {
        using var fixture = SeededStore(out _);
        fixture.Store.Maintenance.TruncateBelow(keepFromSequence: 3, coveredThroughSequence: 2);

        // RebuildAll is a thin loop over Rebuild, so it inherits the guard — a batch rebuild over a truncated
        // log fails loud rather than quietly handing back N partial projections.
        var first = new SnapshotableSum();
        var rebuildAll = () => new Replayer(fixture.Store).RebuildAll([first, new SummingProjection()]);
        rebuildAll.Should().Throw<TruncatedHistoryException>()
            .Where(e => e.FirstRetainedSequence == 3 && e.ProjectionName == first.Name, "the first projection's rebuild refuses");
    }

    [Fact]
    public void RebuildFromSnapshot_fallback_over_a_truncated_log_with_no_snapshot_fails_loud()
    {
        using var fixture = SeededStore(out _);
        fixture.Store.Maintenance.TruncateBelow(keepFromSequence: 3, coveredThroughSequence: 2);

        // No snapshot in the store → RebuildFromSnapshot falls back to a full Rebuild, which now refuses the
        // truncated prefix instead of silently returning partial state (the same footgun, one level up).
        var projection = new SnapshotableSum();
        var resume = () => new Replayer(fixture.Store).RebuildFromSnapshot(projection, new InMemorySnapshotStore());
        resume.Should().Throw<TruncatedHistoryException>()
            .Where(e => e.FirstRetainedSequence == 3 && e.ProjectionName == projection.Name);
    }

    [Fact]
    public void RebuildFromSnapshot_refuses_to_fold_across_a_truncated_gap_above_the_snapshot_watermark()
    {
        // When the newest snapshot at or below the target sits BELOW a truncated gap, folding only the tail would
        // silently skip the removed events and return state mislabeled as "through target". RebuildFromSnapshot must
        // refuse — exactly like RebuildTo, with which it shares GuardAgainstSnapshotGap.
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        foreach (var n in new[] { 1, 2, 3, 4, 5, 6 })
            fixture.Store.Append(Data(n));

        var name = new SnapshotableSum().Name;
        var snapshots = new InMemorySnapshotStore();
        // Two snapshots: an OLD one at watermark 2, and a covering one at 4 that permits truncating 1..4.
        snapshots.Save(new Snapshot { ProjectionName = name, ThroughSequence = 2, State = SnapshotState(fixture.Store, 2), CreatedAt = Origin });
        snapshots.Save(new Snapshot { ProjectionName = name, ThroughSequence = 4, State = SnapshotState(fixture.Store, 4), CreatedAt = Origin });

        fixture.Store.Maintenance.TruncateBelow(keepFromSequence: 5, coveredThroughSequence: 4);
        fixture.Store.ReadFrom(0).Should().HaveCount(2, "sequences 5..6 survive; 1..4 were truncated");

        // Rebuild TO sequence 3: the newest snapshot at or below 3 is the one at watermark 2, but events 3..4
        // were truncated, so the tail (2, 3] is unreachable. It must refuse, not return state-through-2 as if 3.
        var projection = new SnapshotableSum();
        var resume = () => new Replayer(fixture.Store).RebuildFromSnapshot(projection, snapshots, throughSequence: 3);

        var ex = resume.Should().Throw<TruncatedHistoryException>(
            "the only snapshot at or below the target sits below a truncated gap, so folding its tail would silently skip removed events")
            .Which;
        ex.FirstRetainedSequence.Should().Be(5, "the lowest surviving sequence is reported");
        ex.ProjectionName.Should().Be(name);
    }

    [Fact]
    public void Plain_Rebuild_over_an_intact_log_is_unaffected()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        foreach (var n in new[] { 1, 2, 3, 4 })
            fixture.Store.Append(Data(n));

        var projection = new SnapshotableSum();
        new Replayer(fixture.Store).Rebuild(projection); // no truncation → folds the whole log normally

        projection.Sum.Should().Be(10);
        projection.Position.Should().Be(4);
    }

    [Fact]
    public void Rebuild_to_the_empty_state_is_always_reachable_even_after_truncation()
    {
        using var fixture = SeededStore(out _);
        fixture.Store.Maintenance.TruncateBelow(keepFromSequence: 3, coveredThroughSequence: 2);

        // throughSequence 0 is the empty state — no events are needed, so the guard must NOT fire.
        var empty = new SnapshotableSum();
        new Replayer(fixture.Store).Rebuild(empty, throughSequence: 0);

        empty.Position.Should().Be(0);
        empty.Sum.Should().Be(0);
    }

    [Fact]
    public void Rebuild_over_an_empty_log_is_the_empty_state_not_a_truncation_error()
    {
        // An empty log (lowest retained sequence 0) is indistinguishable from a fully-truncated one at this
        // port, but folding to the empty state needs no events — so a plain Rebuild over an empty log yields
        // the empty state and never trips the guard.
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());

        var projection = new SnapshotableSum();
        new Replayer(fixture.Store).Rebuild(projection);

        projection.Position.Should().Be(0);
        projection.Sum.Should().Be(0);
    }

    // Captures the SnapshotableSum state as of a watermark by folding 1..watermark over the (still intact) log.
    private static byte[] SnapshotState(IEventLog log, long watermark) =>
        FoldedSnapshot.Of(new SnapshotableSum(), log, watermark, Origin).State;
}
