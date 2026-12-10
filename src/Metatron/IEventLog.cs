namespace Metatron;

/// <summary>
/// The read (replay) port of the log. Events are returned in ascending <see cref="EventEnvelope.Sequence"/>
/// order. Fold/replay and replay-to-sequence build on this. Metatron ADR-0001; stream + bounded
/// reads added in ADR-0005.
/// </summary>
public interface IEventLog
{
    /// <summary>The highest assigned sequence, or 0 when the log is empty.</summary>
    long LastSequence { get; }

    /// <summary>Reads every event whose sequence is strictly greater than <paramref name="afterSequence"/>, in order.</summary>
    IReadOnlyList<EventEnvelope> ReadFrom(long afterSequence = 0);

    /// <summary>
    /// Reads at most <paramref name="limit"/> events whose sequence is strictly greater than
    /// <paramref name="afterSequence"/>, in ascending order — a <b>bounded</b> forward page from a cursor.
    /// A <paramref name="limit"/> of 0 or less returns an empty list. Metatron ADR-0005.
    /// </summary>
    IReadOnlyList<EventEnvelope> ReadFrom(long afterSequence, int limit);

    /// <summary>
    /// Reads every event in stream <paramref name="streamId"/> whose sequence is strictly greater than
    /// <paramref name="afterSequence"/>, in ascending sequence order. <paramref name="streamId"/> is matched
    /// exactly (ordinal) and is opaque to Metatron. Metatron ADR-0005.
    /// </summary>
    /// <exception cref="System.ArgumentNullException"><paramref name="streamId"/> is null.</exception>
    IReadOnlyList<EventEnvelope> ReadStream(string streamId, long afterSequence = 0);

    /// <summary>
    /// Reads the most recent <paramref name="count"/> events by sequence — a <b>bounded</b> tail read (never a
    /// full scan) — returned in ascending sequence order (oldest-first). Returns at most
    /// <c>min(count, total)</c> events; a <paramref name="count"/> of 0 or less returns an empty list.
    /// Metatron ADR-0005.
    /// </summary>
    IReadOnlyList<EventEnvelope> ReadLatest(int count);

    /// <summary>
    /// Reads up to the newest <paramref name="count"/> events in stream <paramref name="streamId"/> — a
    /// <b>bounded, stream-scoped tail read</b> (never a full-stream scan) — returned in ascending
    /// <see cref="EventEnvelope.Sequence"/> order (oldest-first), the order every other read promises. This is
    /// <see cref="ReadLatest"/> narrowed to one stream: cost is O(<paramref name="count"/>), not O(stream
    /// length), so it does NOT materialize the whole stream — the gap <see cref="ReadLatest"/> (global) and
    /// <see cref="ReadStream"/> (unbounded) left open. Returns at most <c>min(count, stream length)</c> events;
    /// a <paramref name="count"/> of 0 or less, or an unknown/empty stream, returns an empty list.
    /// <paramref name="streamId"/> is matched exactly (ordinal) and is opaque to Metatron. Metatron ADR-0077.
    /// </summary>
    /// <exception cref="System.ArgumentNullException"><paramref name="streamId"/> is null.</exception>
    IReadOnlyList<EventEnvelope> ReadStreamLatest(string streamId, int count)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        if (count <= 0)
            return [];
        // Default for external IEventLog implementors: read the stream, keep its last min(count, total) events
        // (already ascending). The in-tree stores (SqliteEventStore, InMemoryEventLog) override this with a
        // bounded, index-served read; this fallback exists only so adding the member stays non-breaking.
        var stream = ReadStream(streamId);
        return [.. stream.Skip(Math.Max(0, stream.Count - count))];
    }

    /// <summary>
    /// Reads every event carrying correlation id <paramref name="correlationId"/> — the events of one
    /// originating request/run/session (Metatron ADR-0011) — in ascending <see cref="EventEnvelope.Sequence"/>
    /// order, across all streams. <paramref name="correlationId"/> is matched exactly (ordinal) and is opaque to
    /// Metatron; events whose correlation id is null are never returned. Index-served — a direct lookup, not a
    /// full scan (Metatron ADR-0057). A read port in the same category as <see cref="ReadStream"/>, deliberately
    /// NOT a query language: it answers exactly "the events of this correlation", nothing richer.
    /// </summary>
    /// <exception cref="System.ArgumentNullException"><paramref name="correlationId"/> is null.</exception>
    IReadOnlyList<EventEnvelope> ReadByCorrelation(string correlationId);

    /// <summary>
    /// Reads the single event whose opaque <see cref="EventEnvelope.Id"/> equals <paramref name="id"/>, or
    /// <see langword="null"/> when no such event exists — an O(1) point lookup on the unique id index. The
    /// primitive for following an <see cref="EventEnvelope.CausationId"/> pointer back to the event that caused
    /// it (Metatron ADR-0057). <paramref name="id"/> is matched exactly (ordinal).
    /// </summary>
    /// <exception cref="System.ArgumentNullException"><paramref name="id"/> is null.</exception>
    EventEnvelope? ReadById(string id);

    /// <summary>
    /// Reads the single event whose <see cref="EventEnvelope.Sequence"/> equals <paramref name="sequence"/>, or
    /// <see langword="null"/> when no such event exists — an O(1) point lookup on the sequence primary key. The
    /// by-sequence companion to <see cref="ReadById"/> (which keys on the opaque <see cref="EventEnvelope.Id"/>):
    /// the primitive for fetching one known event by position without materializing its stream. Sequences are
    /// 1-based, so a <paramref name="sequence"/> of 0 or less can never exist and returns <see langword="null"/>;
    /// a sequence past the head, or one removed by maintenance truncation, likewise returns <see langword="null"/>
    /// (never throws). Metatron ADR-0077.
    /// </summary>
    EventEnvelope? ReadBySequence(long sequence)
    {
        if (sequence <= 0)
            return null;
        // Default for external IEventLog implementors: a bounded one-row forward read at the cursor just below
        // `sequence`. ReadFrom(sequence-1, 1) yields the first event with Sequence > sequence-1; it is the target
        // only when that Sequence is exactly `sequence` (a missing/truncated row yields the next event, which we
        // reject). The in-tree stores override this with a direct primary-key lookup.
        var page = ReadFrom(sequence - 1, 1);
        return page.Count == 1 && page[0].Sequence == sequence ? page[0] : null;
    }

    /// <summary>
    /// The stream's current version, the cheap read backing optimistic-concurrency appends (Metatron ADR-0013, as
    /// amended by ADR-0033 for the last event's sequence and by ADR-0120 for the floor): the larger of the global <see cref="EventEnvelope.Sequence"/> of the stream's last event
    /// and the floor that <see cref="Maintenance.ICompactionMaintenance.TruncateBelow(long, long)"/> records when it
    /// removes the stream's last event; 0 when the stream has neither. The value is a position, not a count: it does
    /// not increase by exactly one per stream, because the global sequence interleaves other streams' appends.
    /// </summary>
    /// <exception cref="System.ArgumentNullException"><paramref name="streamId"/> is null.</exception>
    long StreamVersion(string streamId);
}
