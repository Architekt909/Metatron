using System.Runtime.ExceptionServices;
using Metatron.Maintenance;

namespace Metatron.Sqlite;

/// <summary>
/// The streamed input of a batched payload rewrite (ADR-0086). The caller's sequence is enumerated only in
/// <see cref="Fill"/>, which the orchestrator calls between transactions — never under the write lock — so a slow or
/// lazy enumerable (one that computes each replacement payload) cannot stretch the bounded hold, and an enumerator that
/// touches the store cannot collide with the pending write transaction. Inside a transaction the window reads only the
/// prefetched buffer; when the buffer runs dry before the input is exhausted, the window ends at that row and the next
/// fill happens off-lock.
/// </summary>
/// <remarks>
/// Each entry is validated as it is fetched — never null, never a null payload, sequences strictly ascending. A fetch that
/// fails (invalid entry, or the caller's enumerator throwing) is not thrown immediately: it is parked behind the entries
/// already buffered and rethrown when the cursor reaches it, so every valid rewrite before it is still applied, exactly
/// as if the failure had been discovered in the transaction that reached it. Memory stays bounded by one buffer.
/// </remarks>
internal sealed class PayloadRewriteSource(IEnumerable<PayloadRewrite> rewrites, Func<string> committedSummary) : IDisposable
{
    private readonly IEnumerator<PayloadRewrite> _entries = rewrites.GetEnumerator();
    private readonly Queue<PayloadRewrite> _buffer = new();
    private ExceptionDispatchInfo? _parkedFailure;
    // A parked validation failure keeps only its reason: the "what already committed" summary is composed when it is
    // thrown, because more transactions may commit between the fetch and the moment the cursor reaches it.
    private string? _parkedInvalidEntry;
    private bool _exhausted;
    private long _previousSequence = long.MinValue;

    /// <summary>True when the buffer is empty but more input may follow: the window must stop before the next row.</summary>
    public bool NeedsFill => _buffer.Count == 0 && !_exhausted && _parkedFailure is null && _parkedInvalidEntry is null;

    /// <summary>
    /// Tops the buffer up to <paramref name="capacity"/> entries from the caller's sequence. Call outside the write lock.
    /// Stops early at the end of the input or at the first failing fetch, which is parked (see remarks).
    /// </summary>
    public void Fill(int capacity)
    {
        while (_buffer.Count < capacity && !_exhausted && _parkedFailure is null && _parkedInvalidEntry is null)
        {
            try
            {
                if (!_entries.MoveNext())
                {
                    _exhausted = true;
                    return;
                }
            }
            catch (Exception failure)
            {
                // Park the caller's own enumerator failure behind the valid entries already buffered. Nothing is handled
                // here: it is rethrown, with its original stack, when the cursor reaches it.
                _parkedFailure = ExceptionDispatchInfo.Capture(failure);
                return;
            }

            _parkedInvalidEntry = InvalidReason(_entries.Current);
            if (_parkedInvalidEntry is null)
                _buffer.Enqueue(_entries.Current);
        }
    }

    /// <summary>
    /// The next unapplied rewrite, or <see langword="null"/> when the input is exhausted. Rethrows a parked failure once the
    /// entries before it are consumed. Never enumerates the caller's sequence; check <see cref="NeedsFill"/> first.
    /// </summary>
    public PayloadRewrite? Peek()
    {
        if (_buffer.TryPeek(out var next))
            return next;

        _parkedFailure?.Throw();
        if (_parkedInvalidEntry is not null)
            throw new ArgumentException(_parkedInvalidEntry + committedSummary(), "rewrites");
        return null;
    }

    /// <summary>Consumes the entry <see cref="Peek"/> returned.</summary>
    public void Advance() => _buffer.Dequeue();

    public void Dispose() => _entries.Dispose();

    // Why an entry is invalid (without the committed summary, added when thrown), or null when it is valid. A valid entry
    // advances the ascending-order watermark.
    private string? InvalidReason(PayloadRewrite? entry)
    {
        if (entry is null)
            return _previousSequence == long.MinValue
                ? "Cannot rewrite payloads: the first entry is null. "
                : $"Cannot rewrite payloads: a null entry follows sequence {_previousSequence}. ";
        if (entry.NewPayload is null)
            return $"Cannot rewrite payloads: the entry for sequence {entry.Sequence} has a null payload. ";

        // Strictly ascending: it rules out duplicates (a row rewritten twice would be silently last-wins), it is what lets
        // a single upward walk meet every rewrite, and it makes LastRewrittenSequence a correct resume point.
        if (entry.Sequence <= _previousSequence)
            return $"Cannot rewrite payloads: sequences must be strictly ascending, but {entry.Sequence} follows {_previousSequence}. "
                + "Sort the rewrites by sequence and remove duplicates. ";

        _previousSequence = entry.Sequence;
        return null;
    }
}
