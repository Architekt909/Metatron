using CsCheck;
using Metatron.Projections;
using Metatron.Snapshots;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Metatron.Tests.Golden;
using Metatron.Trace;

namespace Metatron.Tests;

/// <summary>
/// Time-travel / replay-to-sequence (Metatron ADR-0009): <c>RebuildTo</c> reconstructs the exact state as
/// of any past sequence, accelerates from the newest covering snapshot when one is supplied, and refuses
/// loudly to fold across truncated history — and the ephemeral helper does the same for throwaway
/// projections. The state at N must always equal the plain fold of 1..N.
/// </summary>
public sealed class ReplayToSequenceTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static InMemoryEventLog NewLog(params int[] ns)
    {
        var log = new InMemoryEventLog(new ManualClock(Origin), new MonotonicIdGenerator());
        foreach (var n in ns)
            log.Append(new EventData { StreamId = "s", Kind = "test.n.v1", Payload = $$"""{"n":{{n}}}""", SchemaVersion = 1 });
        return log;
    }

    private static Snapshot SnapshotAt(IEventLog log, long watermark) =>
        FoldedSnapshot.Of(new SnapshotableSum(), log, watermark, Origin);

    [Fact]
    public void Rebuilds_to_an_exact_past_sequence_over_intact_history()
    {
        var log = NewLog(1, 2, 4, 8, 16);
        var projection = new SummingProjection();

        new Replayer(log).RebuildTo(projection, 3);

        projection.Sum.Should().Be(7); // 1 + 2 + 4 — the state as of sequence 3, not the head
        projection.Position.Should().Be(3);
    }

    [Fact]
    public void Accelerates_from_the_newest_covering_snapshot_across_a_truncated_prefix()
    {
        var full = NewLog(1, 2, 4, 8, 16);
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(SnapshotAt(full, 3));
        // The truncated log: only sequences 4..5 survive, with their original sequence numbers.
        var truncated = new ListEventLog([.. full.ReadFrom(3)]);
        var projection = new SnapshotableSum();

        new Replayer(truncated).RebuildTo(projection, 5, snapshots);

        projection.Sum.Should().Be(31); // identical to folding 1..5 — the snapshot carries the dropped prefix
        projection.Position.Should().Be(5);
    }

    [Fact]
    public void Refuses_a_scratch_rebuild_when_the_prefix_was_truncated()
    {
        var full = NewLog(1, 2, 4, 8, 16);
        var truncated = new ListEventLog([.. full.ReadFrom(3)]);
        var projection = new SnapshotableSum();

        var rebuild = () => new Replayer(truncated).RebuildTo(projection, 5);

        // The dedicated type: consumers map "beyond retained history" to a structured response
        // by catching precisely — and it carries everything that response needs.
        var ex = rebuild.Should().Throw<TruncatedHistoryException>()
            .WithMessage("*truncated*").WithMessage("*1..3*").Which; // the message names the exact dropped range
        ex.ProjectionName.Should().Be(projection.Name);
        ex.RequestedSequence.Should().Be(5);
        ex.FirstRetainedSequence.Should().Be(4);
        ex.Should().BeAssignableTo<InvalidOperationException>("a caller that catches InvalidOperationException still catches it");
    }

    [Fact]
    public void Refuses_when_the_newest_snapshot_does_not_cover_the_truncation_gap()
    {
        var full = NewLog(1, 2, 4, 8, 16);
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(SnapshotAt(full, 2)); // covers through 2 …
        var truncated = new ListEventLog([.. full.ReadFrom(4)]); // … but events 3..4 are gone
        var projection = new SnapshotableSum();

        var rebuild = () => new Replayer(truncated).RebuildTo(projection, 5, snapshots);

        rebuild.Should().Throw<TruncatedHistoryException>().WithMessage("*3..4*")
            .Which.FirstRetainedSequence.Should().Be(5);
    }

    [Fact]
    public void A_snapshot_exactly_at_the_target_needs_no_tail_even_when_everything_after_was_kept_only_partially()
    {
        var full = NewLog(1, 2, 4, 8, 16);
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(SnapshotAt(full, 4));
        var truncated = new ListEventLog([.. full.ReadFrom(4)]); // first retained sequence is 5
        var projection = new SnapshotableSum();

        new Replayer(truncated).RebuildTo(projection, 4, snapshots);

        projection.Sum.Should().Be(15); // 1+2+4+8: pure restore, no fold needed, no gap to refuse over
        projection.Position.Should().Be(4);
    }

    [Fact]
    public void Target_zero_is_the_empty_state_even_over_truncated_history()
    {
        var full = NewLog(1, 2, 4);
        var truncated = new ListEventLog([.. full.ReadFrom(2)]);
        var projection = new SummingProjection();
        projection.Apply(full.ReadFrom(0)[0]); // dirty it first

        new Replayer(truncated).RebuildTo(projection, 0);

        projection.Sum.Should().Be(0);
        projection.Position.Should().Be(0);
    }

    [Fact]
    public void A_non_snapshotable_projection_cannot_cross_truncated_history_even_with_snapshots_supplied()
    {
        var full = NewLog(1, 2, 4, 8);
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(SnapshotAt(full, 2));
        var truncated = new ListEventLog([.. full.ReadFrom(2)]);
        var projection = new SummingProjection(); // not ISnapshotable — cannot restore state

        var rebuild = () => new Replayer(truncated).RebuildTo(projection, 4, snapshots);

        rebuild.Should().Throw<TruncatedHistoryException>().WithMessage("*truncated*");
    }

    [Fact]
    public void Ephemeral_rebuild_returns_an_independent_fresh_projection_per_call()
    {
        var log = NewLog(1, 2, 4, 8);
        var replayer = new Replayer(log);

        var at2 = replayer.RebuildEphemeral(() => new SummingProjection(), 2);
        var at4 = replayer.RebuildEphemeral(() => new SummingProjection(), 4);

        at2.Sum.Should().Be(3);
        at4.Sum.Should().Be(15);
        at2.Should().NotBeSameAs(at4);
    }

    [Fact]
    public void Golden_time_travel_state_at_the_committed_target_matches_the_committed_expectation()
    {
        // The committed replay golden, folded only through sequence 4 — drift in replay-to-sequence
        // behavior (ordering, bounds, off-by-one) fails against the committed constant.
        var events = ReplayOracle.FromTrace(GoldenFile.Read("event-log.ndjson"));
        var log = new ListEventLog(events);

        var projection = new Replayer(log).RebuildEphemeral(() => new SummingProjection(), 4);

        projection.Sum.Should().Be(OracleScenario.ExpectedSumThroughSequence4);
        projection.Position.Should().Be(4);
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Property_state_at_n_via_time_travel_equals_the_plain_fold_of_one_through_n()
    {
        // Invariant (ADR-0009 over ADR-0001): for ANY event list, target, and snapshot watermark, RebuildTo
        // — scratch or snapshot-accelerated — yields exactly the state of folding sequences 1..min(n, head).
        var gen =
            from ns in Gen.Int[0, 50].List[0, 30]
            from target in Gen.Int[0, 35]
            from watermark in Gen.Int[0, 30]
            select (ns, target, watermark);

        gen.Sample(t =>
        {
            var (ns, target, watermark) = t;
            var log = NewLog([.. ns]);

            var expectedThrough = Math.Min(target, ns.Count);
            var expectedSum = ns.Take(expectedThrough).Sum(x => (long)x);

            var scratch = new SnapshotableSum();
            new Replayer(log).RebuildTo(scratch, target);

            var snapshots = new InMemorySnapshotStore();
            snapshots.Save(SnapshotAt(log, Math.Min(watermark, ns.Count)));
            var accelerated = new SnapshotableSum();
            new Replayer(log).RebuildTo(accelerated, target, snapshots);

            return scratch.Sum == expectedSum
                && scratch.Position == expectedThrough
                && accelerated.Sum == expectedSum
                && accelerated.Position == expectedThrough;
        });
    }

    [Fact]
    public void RebuildFromSnapshot_equals_a_full_rebuild_to_the_head()
    {
        var log = NewLog(1, 2, 4, 8, 16);
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(SnapshotAt(log, 3));

        var fromSnapshot = new SnapshotableSum();
        new Replayer(log).RebuildFromSnapshot(fromSnapshot, snapshots);

        var full = new SnapshotableSum();
        new Replayer(log).Rebuild(full);

        fromSnapshot.Sum.Should().Be(full.Sum).And.Be(31);
        fromSnapshot.Position.Should().Be(5);
    }

    [Fact]
    public void RebuildFromSnapshot_uses_the_newest_snapshot_so_it_never_folds_across_a_truncated_gap()
    {
        var full = NewLog(1, 2, 4, 8, 16);
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(SnapshotAt(full, 2)); // older: sum 3 — folding from here needs the now-missing 3..4
        snapshots.Save(SnapshotAt(full, 4)); // newest usable: sum 15
        var truncated = new ListEventLog([.. full.ReadFrom(4)]); // only seq 5 survives

        var projection = new SnapshotableSum();
        new Replayer(truncated).RebuildFromSnapshot(projection, snapshots);

        // Must pick the seq-4 snapshot: 15 + event 5 (16) = 31. Picking seq-2 would silently miss 3..4 (=> 19),
        // which is exactly what the BestSnapshot "newest wins" comparison guards (the only observable kill).
        projection.Sum.Should().Be(31);
        projection.Position.Should().Be(5);
    }

    [Fact]
    public void RebuildFromSnapshot_falls_back_to_a_full_rebuild_when_the_projection_is_not_snapshotable()
    {
        var log = NewLog(1, 2, 4, 8);
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(SnapshotAt(log, 2));
        var projection = new SummingProjection(); // not ISnapshotable — cannot restore, must fold from empty

        new Replayer(log).RebuildFromSnapshot(projection, snapshots);

        projection.Sum.Should().Be(15);
        projection.Position.Should().Be(4);
    }

    [Fact]
    public void RebuildFromSnapshot_falls_back_to_a_full_rebuild_when_no_snapshot_is_usable()
    {
        var log = NewLog(1, 2, 4, 8);
        var projection = new SnapshotableSum();

        new Replayer(log).RebuildFromSnapshot(projection, new InMemorySnapshotStore()); // empty store

        projection.Sum.Should().Be(15);
        projection.Position.Should().Be(4);
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Property_rebuild_from_snapshot_equals_a_full_rebuild_for_any_snapshot_set()
    {
        var gen =
            from ns in Gen.Int[0, 50].List[0, 30]
            from watermark in Gen.Int[0, 30]
            select (ns, watermark);

        gen.Sample(t =>
        {
            var (ns, watermark) = t;
            var log = NewLog([.. ns]);
            var snapshots = new InMemorySnapshotStore();
            snapshots.Save(SnapshotAt(log, Math.Min(watermark, ns.Count)));

            var fromSnapshot = new SnapshotableSum();
            new Replayer(log).RebuildFromSnapshot(fromSnapshot, snapshots);

            var full = new SnapshotableSum();
            new Replayer(log).Rebuild(full);

            return fromSnapshot.Sum == full.Sum && fromSnapshot.Position == full.Position;
        });
    }
}
