using System.Text.Json;
using Metatron.Projections;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Fold/replay contract (Metatron ADR-0001) over the SQLite store: rebuild equivalence, replay-to-sequence
/// reconstructs exact historical state, rebuild resets prior state, and RebuildAll folds every projection to one
/// shared target. The replay-to-sequence property over any target, with and without snapshots, lives in
/// <see cref="ReplayToSequenceTests"/>; argument guards in <see cref="Scenarios.MisusePathTests"/>.
/// </summary>
public sealed class ReplayTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Ev(int n) => new()
    {
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
    };

    [Fact]
    public void Rebuild_reconstructs_the_same_state_as_incremental_application()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        foreach (var n in new[] { 3, 5, 7, 11 })
            fixture.Store.Append(Ev(n));

        var incremental = new SummingProjection();
        foreach (var e in fixture.Store.ReadFrom(0))
            incremental.Apply(e);

        var rebuilt = new SummingProjection();
        new Replayer(fixture.Store).Rebuild(rebuilt);

        rebuilt.Sum.Should().Be(incremental.Sum).And.Be(26);
        rebuilt.Position.Should().Be(4);
    }

    [Fact]
    public void Replay_to_sequence_reconstructs_exact_historical_state()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        foreach (var n in new[] { 3, 5, 7, 11 }) // cumulative: seq1=3, seq2=8, seq3=15, seq4=26
            fixture.Store.Append(Ev(n));

        var projection = new SummingProjection();
        var replayer = new Replayer(fixture.Store);

        replayer.Rebuild(projection, throughSequence: 2);
        projection.Sum.Should().Be(8);
        projection.Position.Should().Be(2);
        projection.AppliedSequences.Should().Equal(1L, 2L);

        replayer.Rebuild(projection, throughSequence: 4);
        projection.Sum.Should().Be(26);
        projection.Position.Should().Be(4);
    }

    [Fact]
    public void Rebuild_resets_prior_state_so_replays_do_not_accumulate()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        foreach (var n in new[] { 1, 2, 3 })
            fixture.Store.Append(Ev(n));

        var projection = new SummingProjection();
        var replayer = new Replayer(fixture.Store);

        replayer.Rebuild(projection);
        replayer.Rebuild(projection);

        projection.Sum.Should().Be(6);
        projection.AppliedSequences.Should().Equal(1L, 2L, 3L);
    }

    [Fact]
    public void Fold_replay_matches_a_manual_fold()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        foreach (var n in new[] { 2, 4, 6 })
            fixture.Store.Append(Ev(n));

        var sum = Fold.Replay(0L, fixture.Store.ReadFrom(0), (acc, e) =>
        {
            using var doc = JsonDocument.Parse(e.Payload);
            return acc + doc.RootElement.GetProperty("n").GetInt64();
        });

        sum.Should().Be(12);
    }

    [Fact]
    public void Fold_replay_rejects_null_events_or_apply()
    {
        Action nullEvents = () => Fold.Replay(0L, null!, (acc, _) => acc);
        nullEvents.Should().Throw<ArgumentNullException>();

        Action nullApply = () => Fold.Replay<long>(0L, [], null!);
        nullApply.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void RebuildAll_rebuilds_every_projection_to_the_same_point()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        foreach (var n in new[] { 1, 2, 3, 4 })
            fixture.Store.Append(Ev(n));

        var first = new SummingProjection();
        var second = new SummingProjection();
        new Replayer(fixture.Store).RebuildAll([first, second], throughSequence: 2);

        // BOTH must be folded (kills "skip the rest of the loop") and to the shared target, not the head
        // (1+2 = 3, not 1+2+3+4 = 10).
        first.Sum.Should().Be(3);
        second.Sum.Should().Be(3);
        first.Position.Should().Be(2);
        second.Position.Should().Be(2);
    }
}
