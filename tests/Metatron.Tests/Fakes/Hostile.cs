using Metatron;
using Metatron.Projections;

namespace Metatron.Tests.Fakes;

/// <summary>
/// A malevolent <see cref="IPayloadCodec"/> whose <see cref="Encode"/> throws once the payload is large
/// enough to be compressed — modelling a consumer-supplied codec that blows up mid-append. The store's append
/// must surface this loudly through the public seam, never half-write a row. <see cref="CodecId"/> is a normal
/// published id so the store actually routes through this codec.
/// </summary>
internal sealed class ExplodingCodec : IPayloadCodec
{
    public byte CodecId => 99;

    public byte[] Encode(ReadOnlySpan<byte> plaintext) =>
        throw new InvalidOperationException("hostile codec refuses to encode");

    public byte[] Decode(ReadOnlySpan<byte> encoded) =>
        throw new InvalidOperationException("hostile codec refuses to decode");
}

/// <summary>
/// A malevolent/buggy <see cref="IProjection"/>: <see cref="Apply"/> throws on the Nth event it sees. Proves
/// that a consumer fold blowing up propagates LOUDLY out of <c>Replayer</c>/<c>CatchUpPump</c> through the
/// public seam — never swallowed, never leaving a half-folded state masquerading as complete.
/// </summary>
internal sealed class ThrowingProjection(int throwOnApplyNumber = 1) : IProjection
{
    private int _seen;

    public string Name => "hostile.throwing";
    public long Position { get; private set; }
    public int AppliedCount { get; private set; }

    public void Reset()
    {
        Position = 0;
        AppliedCount = 0;
        _seen = 0;
    }

    public void Apply(EventEnvelope @event)
    {
        if (++_seen == throwOnApplyNumber)
            throw new InvalidOperationException($"hostile projection refuses to apply event #{_seen}");
        Position = @event.Sequence;
        AppliedCount++;
    }
}

/// <summary>
/// A hostile <see cref="IEventLog"/> that violates the read-port contract on demand: it can hand back a
/// <see langword="null"/> page, events in DESCENDING order, or events whose sequences jump around — to prove
/// the kernel never silently produces a corrupt projection from a misbehaving log, and that a null page is a
/// loud failure rather than a swallowed NullReferenceException deep in the pager.
/// </summary>
internal sealed class HostileEventLog(IReadOnlyList<EventEnvelope> events, HostileEventLog.Mode mode) : IEventLog
{
    internal enum Mode
    {
        /// <summary>ReadFrom(after, limit) returns null — a contract violation a consumer could ship by accident.</summary>
        NullPage,

        /// <summary>Events come back newest-first instead of the required ascending order.</summary>
        Descending,
    }

    public long LastSequence => events.Count == 0 ? 0 : events.Max(e => e.Sequence);

    public IReadOnlyList<EventEnvelope> ReadFrom(long afterSequence = 0)
    {
        var page = events.Where(e => e.Sequence > afterSequence).ToList();
        if (mode == Mode.Descending)
            page.Reverse();
        return page;
    }

    public IReadOnlyList<EventEnvelope> ReadFrom(long afterSequence, int limit)
    {
        if (mode == Mode.NullPage)
            return null!; // deliberately breaks the never-null contract

        var page = events.Where(e => e.Sequence > afterSequence).Take(limit).ToList();
        if (mode == Mode.Descending)
            page.Reverse();
        return page;
    }

    public IReadOnlyList<EventEnvelope> ReadStream(string streamId, long afterSequence = 0)
        => [.. events.Where(e => string.Equals(e.StreamId, streamId, StringComparison.Ordinal) && e.Sequence > afterSequence)];

    public IReadOnlyList<EventEnvelope> ReadLatest(int count)
        => count <= 0 ? [] : [.. events.TakeLast(count)];

    public IReadOnlyList<EventEnvelope> ReadByCorrelation(string correlationId)
        => [.. events.Where(e => string.Equals(e.CorrelationId, correlationId, StringComparison.Ordinal))];

    public EventEnvelope? ReadById(string id)
        => events.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal));

    // Version = the sequence of the stream's last event, or 0 (ADR-0033) — kept faithful to the real
    // store even though this hostile double exists to break the READ contract, not the version one.
    public long StreamVersion(string streamId)
        => events.Where(e => string.Equals(e.StreamId, streamId, StringComparison.Ordinal))
                 .Select(e => e.Sequence)
                 .DefaultIfEmpty(0)
                 .Max();
}
