namespace Metatron.Tests.Fakes;

/// <summary>
/// A read-only <see cref="IEventLog"/> over a fixed list of envelopes, preserving their original sequences.
/// Unlike <c>InMemoryEventLog</c> (which re-stamps on append), this lets a test model a log whose prefix has
/// been truncated — events 5..6 with their real sequences, nothing below — to prove replay-from-snapshot.
/// </summary>
internal sealed class ListEventLog(IReadOnlyList<EventEnvelope> events) : IEventLog
{
    private readonly List<EventEnvelope> _events = [.. events.OrderBy(e => e.Sequence)];

    public long LastSequence => _events.Count == 0 ? 0 : _events[^1].Sequence;

    public IReadOnlyList<EventEnvelope> ReadFrom(long afterSequence = 0)
        => [.. _events.Where(e => e.Sequence > afterSequence)];

    public IReadOnlyList<EventEnvelope> ReadFrom(long afterSequence, int limit)
        => limit <= 0 ? [] : [.. _events.Where(e => e.Sequence > afterSequence).Take(limit)];

    public IReadOnlyList<EventEnvelope> ReadStream(string streamId, long afterSequence = 0)
        => [.. _events.Where(e => string.Equals(e.StreamId, streamId, StringComparison.Ordinal) && e.Sequence > afterSequence)];

    public IReadOnlyList<EventEnvelope> ReadLatest(int count)
        => count <= 0 ? [] : [.. _events.TakeLast(count)];

    public IReadOnlyList<EventEnvelope> ReadByCorrelation(string correlationId)
        => [.. _events.Where(e => string.Equals(e.CorrelationId, correlationId, StringComparison.Ordinal))];

    public EventEnvelope? ReadById(string id)
        => _events.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal));

    // Stream version = the sequence of the stream's LAST retained event (ADR-0033), or 0 — the same
    // monotonic, truncation-stable value the real store reports, so this truncation double does not silently
    // diverge by counting retained rows.
    public long StreamVersion(string streamId)
    {
        for (var i = _events.Count - 1; i >= 0; i--)
            if (string.Equals(_events[i].StreamId, streamId, StringComparison.Ordinal))
                return _events[i].Sequence;
        return 0;
    }
}
