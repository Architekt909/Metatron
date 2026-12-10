using Metatron.Projections;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Foundation gate (Metatron ADR-0001): a consumer can stand up a working event-sourced store from Metatron's
/// ports + in-memory doubles ALONE — no SQLite, no real adapters, no consumer types — and replay a projection.
/// </summary>
public sealed class FoundationStandupTests
{
    [Fact]
    public void An_event_sourced_store_stands_up_from_metatron_ports_alone()
    {
        IClock clock = new ManualClock(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        IIdGenerator ids = new MonotonicIdGenerator();
        var log = new InMemoryEventLog(clock, ids);

        IEventWriter writer = log;
        writer.Append(new EventData { StreamId = "s", Kind = "test.n.v1", Payload = """{"n":4}""", SchemaVersion = 1 });
        writer.Append(new EventData { StreamId = "s", Kind = "test.n.v1", Payload = """{"n":6}""", SchemaVersion = 1 });

        var projection = new SummingProjection();
        new Replayer(log).Rebuild(projection);

        projection.Sum.Should().Be(10);
        projection.Position.Should().Be(2);
        log.LastSequence.Should().Be(2);
    }
}
