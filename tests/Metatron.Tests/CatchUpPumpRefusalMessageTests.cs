using System.Globalization;
using Metatron.Projections;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The catch-up pump's refusal for a projection behind its checkpoint (Metatron ADR-0008) is read by an operator at
/// startup, so it must state the whole situation: where the projection is, where the checkpoint is, exactly which
/// events would be skipped, and both ways out. The range is the load-bearing number — it is what tells the operator
/// how much history the view is missing.
/// </summary>
public sealed class CatchUpPumpRefusalMessageTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_projection_behind_its_checkpoint_is_refused_naming_positions_skipped_range_and_remedies()
    {
        var log = new InMemoryEventLog(new ManualClock(Origin), new MonotonicIdGenerator());
        for (var n = 1; n <= 6; n++)
            log.Append(new EventData { StreamId = "s", Kind = "test.n.v1", Payload = "{\"n\":" + n.ToString(CultureInfo.InvariantCulture) + "}", SchemaVersion = 1 });
        var checkpoints = new InMemoryCheckpointStore();
        checkpoints.SetPosition("test.sum", 5);
        var projection = new SummingProjection();
        new Replayer(log).Rebuild(projection, throughSequence: 2); // the projection holds 1..2; the checkpoint claims 5

        var act = () => new CatchUpPump(log, checkpoints).RunToHead(projection);

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Be(
            "Projection 'test.sum' is at position 2 but its persisted checkpoint is 5: the projection is behind its " +
            "checkpoint, so catching up would silently skip events 3..5. Rebuild or restore the projection to at least " +
            "the checkpoint (or reset the checkpoint) before pumping (ADR-0008).");
    }
}
