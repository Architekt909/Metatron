using Metatron.Projections;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The controlled payload-rewrite / compaction primitive (Metatron ADR-0007): replacing a stored payload in
/// place preserves the event's identity (id, sequence, occurred-at, kind, schema version), is reflected by
/// replay, round-trips under compression, and refuses an unknown sequence.
/// </summary>
public sealed class PayloadRewriteTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(string payload) => new()
    {
        StreamId = "s",
        Kind = "k",
        Payload = payload,
        SchemaVersion = 7,
    };

    [Fact]
    public void Rewrite_replaces_payload_but_preserves_identity()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        var original = fixture.Store.Append(Data("""{"n":1}"""));

        fixture.Store.Maintenance.RewritePayload(original.Sequence, """{"n":99}""");

        var read = fixture.Store.ReadFrom(0).Single();
        read.Payload.Should().Be("""{"n":99}""");
        read.Id.Should().Be(original.Id);
        read.Sequence.Should().Be(original.Sequence);
        read.OccurredAt.Should().Be(original.OccurredAt);
        read.Kind.Should().Be(original.Kind);
        read.SchemaVersion.Should().Be(original.SchemaVersion);
    }

    [Fact]
    public void Rewrite_is_reflected_by_replay()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        var first = fixture.Store.Append(Data("""{"n":1}"""));
        fixture.Store.Append(Data("""{"n":2}"""));

        fixture.Store.Maintenance.RewritePayload(first.Sequence, """{"n":40}""");

        var projection = new SummingProjection();
        new Replayer(fixture.Store).Rebuild(projection);
        projection.Sum.Should().Be(42);
    }

    [Fact]
    public void Rewrite_round_trips_under_compression()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator(), codec: new ZstdPayloadCodec());
        var big = $$"""{"text":"{{new string('a', 5000)}}"}""";
        var bigger = $$"""{"text":"{{new string('b', 6000)}}"}""";
        var original = fixture.Store.Append(Data(big));

        fixture.Store.Maintenance.RewritePayload(original.Sequence, bigger);

        fixture.Store.ReadFrom(0).Single().Payload.Should().Be(bigger);
    }

    [Fact]
    public void Rewrite_of_an_unknown_sequence_throws()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        fixture.Store.Append(Data("""{"n":1}"""));

        var head = fixture.Store.ChainHashAt(1);

        var act = () => fixture.Store.Maintenance.RewritePayload(999, """{"n":2}""");

        act.Should().Throw<InvalidOperationException>().WithMessage("Cannot rewrite payload: no event at sequence 999.");
        fixture.Store.ReadFrom(0).Select(e => e.Payload).Should().Equal(["""{"n":1}"""], "a refused rewrite changes nothing");
        fixture.Store.ChainHashAt(1).Should().Equal(head, "a refused rewrite re-chains nothing");
    }
}
