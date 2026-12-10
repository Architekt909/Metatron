namespace Metatron.Projections;

/// <summary>
/// The generic catch-up loop every projection needs (Metatron ADR-0008): page forward from the stored
/// checkpoint via bounded reads (<see cref="IEventLog.ReadFrom(long, int)"/>), fold each page into the
/// projection, persist the checkpoint after each fully-applied page, and stop at the head. Memory is
/// bounded by the page size; a crash never costs more than the page in flight. The pump never calls
/// <see cref="IProjection.Reset"/> — restoring projection state (from empty, from a snapshot) before
/// pumping is consumer policy, not pump mechanism.
/// </summary>
/// <remarks>
/// Crash contract: the checkpoint advances only after a page is fully applied, so it never points past
/// events the projection has not folded. The resume cursor is the projection's own
/// <see cref="IProjection.Position"/>, which is never behind the checkpoint: when a crash lands between "page
/// applied" and "checkpoint persisted", a projection with durable state reports the higher position and the
/// gap is not applied twice. The inverse — a checkpoint ahead of the projection's actual state (a volatile
/// projection restarted empty, or restored before its checkpoint) — is detected: <see cref="RunToHead"/>
/// throws rather than silently skip events; rebuild or restore such a projection (to at least its checkpoint)
/// before pumping.
/// <para>
/// The pump folds forward from its resume cursor and does not probe for a truncated prefix (unlike
/// <c>Replayer.Rebuild</c> / <c>RebuildTo</c>, which refuse one): pumping a volatile projection from position 0
/// over a log whose prefix was scavenged (ADR-0007 truncation) would fold from the lowest surviving event into
/// prefix-missing state. That is a caller error the restore-before-pump contract above prevents — restore from
/// a covering snapshot (<c>Replayer.RebuildFromSnapshot</c>) first.
/// </para>
/// </remarks>
public sealed class CatchUpPump
{
    private readonly IEventLog _log;
    private readonly ICheckpointStore _checkpoints;
    private readonly int _pageSize;

    /// <summary>
    /// The default page size: events read and applied per page, and so the most a crash can make the pump re-apply.
    /// 512 trades read round-trips against the memory one page holds.
    /// </summary>
    public const int DefaultPageSize = 512;

    /// <summary>
    /// Creates a pump over <paramref name="log"/> persisting progress to <paramref name="checkpoints"/>.
    /// <paramref name="pageSize"/> bounds both memory (events materialized at once) and the worst-case
    /// re-apply window after a crash; see <see cref="DefaultPageSize"/>.
    /// </summary>
    public CatchUpPump(IEventLog log, ICheckpointStore checkpoints, int pageSize = DefaultPageSize)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(checkpoints);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);

        _log = log;
        _checkpoints = checkpoints;
        _pageSize = pageSize;
    }

    /// <summary>
    /// Pumps <paramref name="projection"/> from its resume cursor (see remarks on the class) to the
    /// current head of the log, persisting the checkpoint after each fully-applied page, and returns the
    /// final position. Catching up an already-current projection reads one empty page and writes nothing.
    /// If <see cref="IProjection.Apply"/> throws, the exception propagates and the checkpoint stays at the
    /// last fully-applied page — resuming later re-reads only from there.
    /// </summary>
    /// <exception cref="InvalidOperationException">The persisted checkpoint is ahead of
    /// <paramref name="projection"/>'s <see cref="IProjection.Position"/>: catching up would silently skip
    /// events. Rebuild or restore the projection to at least the checkpoint first.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled; it is
    /// checked before each page, and the checkpoint stays at the last fully-applied page.</exception>
    public long RunToHead(IProjection projection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(projection);

        var stored = _checkpoints.GetPosition(projection.Name);

        // Fail loud when the checkpoint is ahead of the projection: the checkpoint advances only after a page is
        // applied, so a projection the pump has driven has Position == checkpoint — a checkpoint strictly past
        // Position means the projection fell behind it (a volatile in-memory projection restarted empty, or was
        // restored before its checkpoint). Resuming would silently skip events and serve a wrong view, so refuse.
        if (stored > projection.Position)
        {
            throw new InvalidOperationException(
                $"Projection '{projection.Name}' is at position {projection.Position} but its persisted checkpoint " +
                $"is {stored}: the projection is behind its checkpoint, so catching up would silently skip events " +
                $"{projection.Position + 1}..{stored}. Rebuild or restore the projection to at least the checkpoint " +
                "(or reset the checkpoint) before pumping (ADR-0008).");
        }

        // The guard above leaves the projection at or past the checkpoint, so its own position is the resume
        // cursor — which heals the applied-but-not-checkpointed crash window for projections with durable state.
        var position = projection.Position;
        var persisted = stored;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var page = CheckedPage.Read(_log, position, _pageSize);
            if (page.Count == 0)
                break;

            foreach (var @event in page)
                projection.Apply(@event);

            // Checkpoint strictly after the whole page applied — never ahead of folded state.
            position = page[^1].Sequence;
            _checkpoints.SetPosition(projection.Name, position);
            persisted = position;
        }

        // Heal a stale checkpoint (projection was ahead of the store and no new pages arrived) exactly
        // once, so the next run starts from the true cursor without re-reading.
        if (position > persisted)
            _checkpoints.SetPosition(projection.Name, position);

        return position;
    }
}
