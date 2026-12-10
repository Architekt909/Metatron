using System.Globalization;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The default interface implementations <see cref="IEventLog"/> ships for EXTERNAL implementors (Metatron ADR-0077):
/// <see cref="IEventLog.ReadStreamLatest"/> and <see cref="IEventLog.ReadBySequence"/>. The in-tree stores override both,
/// so only an implementor that does not override them runs this code — modelled here by <see cref="ListEventLog"/>,
/// which implements only the abstract members. The defaults must honour the same documented contract the overrides do.
/// </summary>
public sealed class EventLogDefaultMethodTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    // Streams alternate: "a" holds 1, 3, 5 and "b" holds 2, 4, 6 (when every sequence is present).
    private static EventEnvelope Event(long sequence) => new()
    {
        Id = "evt-" + sequence.ToString(CultureInfo.InvariantCulture),
        Sequence = sequence,
        OccurredAt = Origin,
        StreamId = sequence % 2 == 1 ? "a" : "b",
        Kind = "test.n.v1",
        Payload = "{}",
        SchemaVersion = 1,
    };

    // Typed as the interface on purpose: a default interface member is reachable only through the interface.
    private static IEventLog Log(params long[] sequences) => new ListEventLog([.. sequences.Select(Event)]);

    [Fact]
    public void ReadStreamLatest_returns_the_newest_count_events_of_the_stream_oldest_first()
    {
        var log = Log(1, 2, 3, 4, 5, 6);

        log.ReadStreamLatest("a", 2).Select(e => e.Sequence).Should().Equal(3L, 5L);
        log.ReadStreamLatest("a", 1).Select(e => e.Sequence).Should().Equal(5L);
    }

    [Fact]
    public void ReadStreamLatest_returns_the_whole_stream_when_count_exceeds_it()
    {
        Log(1, 2, 3, 4, 5, 6).ReadStreamLatest("b", 10).Select(e => e.Sequence).Should().Equal(2L, 4L, 6L);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void ReadStreamLatest_with_a_non_positive_count_is_empty_and_never_touches_the_log(int count)
    {
        // The documented short-circuit: a zero or negative count is answered without a read, so it holds even over a
        // log whose reads fail (e.g. one mid-teardown).
        IEventLog unreadable = new UnreadableEventLog();
        unreadable.ReadStreamLatest("a", count).Should().BeEmpty();
        Log(1, 2, 3).ReadStreamLatest("a", count).Should().BeEmpty();
    }

    [Fact]
    public void ReadStreamLatest_refuses_a_null_stream_id_even_when_the_implementor_would_not()
    {
        // ListEventLog.ReadStream(null) quietly returns nothing; the default member must enforce its own contract.
        var act = () => Log(1, 2).ReadStreamLatest(null!, 1);

        act.Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("streamId");
    }

    [Fact]
    public void ReadBySequence_returns_the_event_at_exactly_that_sequence()
    {
        var log = Log(1, 2, 3, 4, 5, 6);

        log.ReadBySequence(4)!.Id.Should().Be("evt-4");
        log.ReadBySequence(1)!.Id.Should().Be("evt-1");
        log.ReadBySequence(6)!.Id.Should().Be("evt-6");
    }

    [Fact]
    public void ReadBySequence_past_the_head_is_null_not_an_error()
    {
        Log(1, 2, 3).ReadBySequence(4).Should().BeNull();
        Log(1, 2, 3).ReadBySequence(99).Should().BeNull();
    }

    [Fact]
    public void ReadBySequence_of_a_truncated_sequence_is_null_never_the_next_surviving_event()
    {
        // 3 and 4 were removed: the bounded forward read at cursor 2 yields event 5, which is NOT sequence 3.
        var log = Log(1, 2, 5, 6);

        log.ReadBySequence(3).Should().BeNull();
        log.ReadBySequence(4).Should().BeNull();
        log.ReadBySequence(5)!.Id.Should().Be("evt-5");
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(long.MinValue)]
    public void ReadBySequence_of_a_non_positive_sequence_is_null_and_never_touches_the_log(long sequence)
    {
        // Sequences are 1-based, so these can never exist: answered without a read, and never throws.
        IEventLog unreadable = new UnreadableEventLog();
        unreadable.ReadBySequence(sequence).Should().BeNull();
        Log(1, 2, 3).ReadBySequence(sequence).Should().BeNull();
    }

    // An external implementor whose every read fails, to prove a documented short-circuit never reaches the log.
    private sealed class UnreadableEventLog : IEventLog
    {
        public long LastSequence => throw Unreadable();

        public IReadOnlyList<EventEnvelope> ReadFrom(long afterSequence = 0) => throw Unreadable();

        public IReadOnlyList<EventEnvelope> ReadFrom(long afterSequence, int limit) => throw Unreadable();

        public IReadOnlyList<EventEnvelope> ReadStream(string streamId, long afterSequence = 0) => throw Unreadable();

        public IReadOnlyList<EventEnvelope> ReadLatest(int count) => throw Unreadable();

        public IReadOnlyList<EventEnvelope> ReadByCorrelation(string correlationId) => throw Unreadable();

        public EventEnvelope? ReadById(string id) => throw Unreadable();

        public long StreamVersion(string streamId) => throw Unreadable();

        private static InvalidOperationException Unreadable() => new("this log cannot be read");
    }
}
