using System.Globalization;
using Metatron.Snapshots;

namespace Metatron.Projections;

/// <summary>
/// Rebuilds projections by folding the event log from empty. <b>Replay-to-sequence</b> reconstructs a
/// projection's exact state as of any past point (Metatron ADR-0001) — consumers' versioning and
/// drift-signal features ride this. Each rebuild is deterministic: <see cref="IProjection.Reset"/> then
/// <see cref="IProjection.Apply"/> in ascending sequence order.
/// </summary>
/// <remarks>
/// A rebuild that throws <see cref="TruncatedHistoryException"/> after its fold began leaves the projection holding
/// the restored snapshot's state, if any, and the events it applied before the refusal.
/// </remarks>
public sealed class Replayer(IEventLog log)
{
    private readonly IEventLog _log = log ?? throw new ArgumentNullException(nameof(log));

    // Fold/replay pages through the bounded ReadFrom(after, limit) primitive (ADR-0005) in fixed-size
    // windows rather than materializing the whole log at once: memory stays O(pageSize), not O(N), so a
    // from-scratch rebuild or a long snapshot tail over a multi-million-event log never pins the entire
    // range in RAM. 1000 is a deliberate middle ground — large enough that per-page query overhead is
    // negligible against the fold, small enough that the working set is a few hundred KB regardless of N.
    internal const int PageSize = 1000;

    /// <summary>
    /// Rebuilds <paramref name="projection"/> from empty, folding every event whose sequence is less than or
    /// equal to <paramref name="throughSequence"/> and to the log's last sequence as the rebuild reads it before its
    /// fold, in ascending order. The default rebuilds to that last sequence.
    /// </summary>
    /// <remarks>
    /// Carries the same retention guard as <see cref="RebuildTo"/> (ADR-0048): a from-scratch fold needs
    /// sequence 1 intact, so if maintenance truncation has scavenged the prefix this refuses rather than
    /// silently folding from the lowest surviving event and returning prefix-missing state. To rebuild over a
    /// truncated log, resume from a covering snapshot via <see cref="RebuildFromSnapshot"/>. Folding to the
    /// empty state (<paramref name="throughSequence"/> 0) needs no events and is always allowed.
    /// </remarks>
    /// <exception cref="TruncatedHistoryException">Events the fold owes are not in the log: the lowest retained
    /// sequence is above 1 before the fold begins, or, on a page that falls short of owed events, it is past the
    /// fold's position or the log holds no event. The same dedicated type <see cref="RebuildTo"/> throws, so a
    /// consumer can catch "beyond retained history" precisely.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="throughSequence"/> is negative.</exception>
    public void Rebuild(IProjection projection, long throughSequence = long.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(projection);
        ArgumentOutOfRangeException.ThrowIfNegative(throughSequence);
        RebuildFromEmpty(projection, throughSequence, ReadHead(projection.Name, throughSequence, snapshots: null));
    }

    /// <summary>Rebuilds every projection in <paramref name="projections"/> to the same point.</summary>
    /// <remarks>
    /// The log's last sequence is read once, before the first projection, and every projection is folded against it,
    /// as <see cref="Rebuild"/> folds one.
    /// </remarks>
    /// <exception cref="TruncatedHistoryException">The fold of one projection refused, as <see cref="Rebuild"/>
    /// refuses; the projections before it are rebuilt, and the ones after it are untouched.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="projections"/> is null, or holds a null entry; the
    /// projections before that entry are rebuilt.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="throughSequence"/> is negative; checked before any
    /// projection is reset.</exception>
    public void RebuildAll(IEnumerable<IProjection> projections, long throughSequence = long.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(projections);
        ArgumentOutOfRangeException.ThrowIfNegative(throughSequence);

        // One head for the whole set: a truncation between two projections makes the later one refuse instead of
        // returning at another position.
        var head = ReadLogHead(throughSequence);
        foreach (var projection in projections)
        {
            if (projection is null)
                throw new ArgumentNullException(nameof(projections), "The set of projections holds a null entry.");
            RebuildFromEmpty(projection, throughSequence, head);
        }
    }

    /// <summary>
    /// Rebuilds <paramref name="projection"/> by resuming from the newest snapshot in <paramref name="snapshots"/>
    /// that does not overshoot <paramref name="throughSequence"/>, then folding only the events after that
    /// snapshot's watermark (Metatron ADR-0007). This is what lets replay — and startup — skip the truncated
    /// prefix of a very large log. Falls back to a full <see cref="Rebuild"/> when the projection cannot restore
    /// state (does not implement <see cref="ISnapshotable"/>) or no usable snapshot exists.
    /// </summary>
    /// <remarks>
    /// The result is identical to a full rebuild: restoring a snapshot taken at sequence <c>w</c> and folding
    /// events <c>w+1..throughSequence</c> yields the same deterministic state as folding <c>1..throughSequence</c>
    /// from empty. After a truncation that removed the prefix, the snapshot is the only way to reach that state.
    /// </remarks>
    /// <exception cref="SnapshotStateVersionMismatchException">The newest usable snapshot's
    /// <see cref="Snapshot.StateVersion"/> does not match the projection's current
    /// <see cref="ISnapshotable.StateVersion"/> (ADR-0064): the snapshot is stale-format and refused loudly rather
    /// than restored into changed code. Recover with a full <see cref="Rebuild"/> (and re-snapshot).</exception>
    /// <exception cref="TruncatedHistoryException">Events the rebuild owes are not in the log and no usable snapshot
    /// covers them, before the fold begins or while it reads; the same conditions as
    /// <see cref="RebuildTo"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="throughSequence"/> is negative.</exception>
    public void RebuildFromSnapshot(IProjection projection, ISnapshotStore snapshots, long throughSequence = long.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(projection);
        ArgumentNullException.ThrowIfNull(snapshots);
        ArgumentOutOfRangeException.ThrowIfNegative(throughSequence);

        // A projection can only resume from a snapshot if it can restore its own opaque state. Without that, or
        // without a usable snapshot, degrade to a fold from empty: not accelerated, and refused when the log no
        // longer holds the events that fold owes. Both roads check their pages against the one head read here.
        var head = ReadHead(projection.Name, throughSequence, snapshots);
        if (!TryRebuildFromSnapshot(projection, snapshots, throughSequence, head))
            RebuildFromEmpty(projection, throughSequence, head);
    }

    /// <summary>
    /// Time-travel (Metatron ADR-0009): rebuilds <paramref name="projection"/> to its exact state as of
    /// <paramref name="throughSequence"/>, picking the fastest correct path automatically — resuming from
    /// the newest usable snapshot in <paramref name="snapshots"/> when one exists, otherwise folding from
    /// scratch — and refusing loudly when truncation has scavenged events below the target with no covering
    /// snapshot, rather than silently producing a state that is missing its prefix.
    /// </summary>
    /// <remarks>
    /// Before any read of events, the rebuild reads the log's last sequence, and, when the log holds no event and
    /// <paramref name="snapshots"/> is passed, the watermark of the projection's newest snapshot. Every page the fold
    /// reads is checked against those values and the target, so events that leave the log while the rebuild reads
    /// are refused, not skipped. Sequences past the head are an upper bound, not a requirement: rebuilding "to" a
    /// sequence beyond the newest event yields the head state, mirroring <see cref="Rebuild"/>.
    /// </remarks>
    /// <exception cref="TruncatedHistoryException">Events at or below <paramref name="throughSequence"/> that the
    /// rebuild owes are not in the log and no snapshot at or below the target covers them: before the fold begins,
    /// the lowest retained sequence leaves a gap after the start it chose; or, on a page that falls short of owed
    /// events, it is past the fold's position or the log holds no event. Owed events reach as far as the log's last
    /// sequence, or, over a log that held no event when the rebuild began, the newest snapshot's watermark. A
    /// dedicated type (derived from <see cref="InvalidOperationException"/>) so consumers can map "beyond retained
    /// history" to a structured response by catching precisely.</exception>
    /// <exception cref="SnapshotStateVersionMismatchException">The newest usable snapshot's stored state version
    /// does not match the projection's current <see cref="ISnapshotable.StateVersion"/> (ADR-0064) — stale-format,
    /// refused loudly; recover with a full <see cref="Rebuild"/> (and re-snapshot).</exception>
    public void RebuildTo(IProjection projection, long throughSequence, ISnapshotStore? snapshots = null)
    {
        ArgumentNullException.ThrowIfNull(projection);
        ArgumentOutOfRangeException.ThrowIfNegative(throughSequence);

        // No usable snapshot: fold from empty, through the same from-scratch retention guard as Rebuild (a
        // truncated prefix is unreachable from empty; one shared helper, so the two paths cannot drift; ADR-0048).
        // Both roads check their pages against the one head read here.
        var head = ReadHead(projection.Name, throughSequence, snapshots);
        if (snapshots is null || !TryRebuildFromSnapshot(projection, snapshots, throughSequence, head))
            RebuildFromEmpty(projection, throughSequence, head);
    }

    /// <summary>
    /// Ephemeral time-travel (Metatron ADR-0009): creates a throwaway projection via
    /// <paramref name="projectionFactory"/>, rebuilds it to <paramref name="throughSequence"/> with
    /// <see cref="RebuildTo"/> (same fastest-correct-path choice and retention guard), and returns it —
    /// the "fresh instance, fold to N, read, discard" pattern without keeping a long-lived projection.
    /// </summary>
    /// <exception cref="InvalidOperationException"><paramref name="projectionFactory"/> returned
    /// <see langword="null"/>.</exception>
    /// <exception cref="TruncatedHistoryException"><see cref="RebuildTo"/> refused the rebuild.</exception>
    public TProjection RebuildEphemeral<TProjection>(
        Func<TProjection> projectionFactory,
        long throughSequence,
        ISnapshotStore? snapshots = null)
        where TProjection : class, IProjection
    {
        ArgumentNullException.ThrowIfNull(projectionFactory);

        var projection = projectionFactory()
            ?? throw new InvalidOperationException("The projection factory returned null.");
        RebuildTo(projection, throughSequence, snapshots);
        return projection;
    }

    // The snapshot-resume path shared by RebuildFromSnapshot and RebuildTo, so their semantics cannot drift.
    // Returns false, having touched nothing, when the projection cannot restore state or no snapshot qualifies.
    private bool TryRebuildFromSnapshot(
        IProjection projection, ISnapshotStore snapshots, long throughSequence, ReplayHead head)
    {
        if (projection is not ISnapshotable snapshotable)
            return false;

        // The newest snapshot for this projection that does not fold past throughSequence: ThroughSequence <=
        // throughSequence guarantees we never restore state that already includes events beyond the requested
        // point. TryLoadLatestBefore reads only that one snapshot's blob (ADR-0047): on the SQLite store it is an
        // index range seek returning a single row, so a cold replay does not deserialize every snapshot blob just
        // to discard all but the newest qualifying one — O(1) blobs materialized, not O(N).
        var snapshot = snapshots.TryLoadLatestBefore(projection.Name, throughSequence);
        if (snapshot is null)
            return false;

        // The snapshot needs the tail (watermark, target]. Refuse if truncation opened a gap between the watermark
        // and the lowest retained event — folding across it would silently skip history.
        GuardAgainstSnapshotGap(projection.Name, throughSequence, snapshot);
        RestoreAndFoldTail(projection, snapshotable, snapshot, throughSequence, head);
        return true;
    }

    // The fold from empty that Rebuild, and the fallback of RebuildTo and RebuildFromSnapshot, share.
    private void RebuildFromEmpty(IProjection projection, long throughSequence, ReplayHead head)
    {
        GuardAgainstTruncatedPrefix(projection.Name, throughSequence);
        projection.Reset();
        FoldFrom(projection, afterSequence: 0, throughSequence, head);
    }

    // What the replay knows of the log's extent before its first floor probe, so a page read later can be checked
    // against it: the log's last sequence, and, only when that is 0 and a snapshot store is passed, the watermark of
    // the projection's newest snapshot (taken as evidence that the log once held events through it). Read before
    // the guards, so a truncation that lands between this read and the fold's pages is seen as missing events. A
    // target below 1 owes no event, so nothing is read. A failed read throws; it never reads as 0.
    // The watermark comes from ListInfo, the metadata listing, so no snapshot blob is loaded here: the restore loads
    // the one blob it resumes from, and an unreadable newer blob cannot block an older one. The stores Metatron
    // ships read no blob in ListInfo; the port's default implementation loads every blob.
    private ReplayHead ReadHead(string projectionName, long throughSequence, ISnapshotStore? snapshots)
    {
        var head = ReadLogHead(throughSequence);
        if (throughSequence < 1 || head.Log > 0 || snapshots is null)
            return head;

        // ListInfo is ascending by watermark, so the newest is the last entry.
        var newest = snapshots.ListInfo(projectionName) is [.., var last] ? last.ThroughSequence : 0;
        return head with { Snapshot = newest };
    }

    // The log's part of ReadHead, which RebuildAll reads once for every projection it folds.
    private ReplayHead ReadLogHead(long throughSequence) =>
        throughSequence < 1 ? default : new ReplayHead(_log.LastSequence, Snapshot: 0);

    // The from-scratch retention guard, shared by Rebuild and RebuildTo (ADR-0048). A fold from empty needs
    // sequence 1 intact; a lowest-retained sequence above 1 means maintenance truncation scavenged the prefix, so
    // any target >= 1 would silently miss it — refuse loudly with the dedicated type. The empty state (target 0)
    // needs no events and is always reachable. A log that holds no event (lowest retained 0) passes here; the
    // fold's page check compares it with the head the replay read first.
    private void GuardAgainstTruncatedPrefix(string projectionName, long throughSequence)
    {
        if (throughSequence < 1)
            return; // the empty state needs no events

        var firstAvailable = LowestRetainedSequence();
        if (firstAvailable > 1)
        {
            throw new TruncatedHistoryException(
                projectionName, throughSequence, firstAvailable,
                $"Cannot rebuild '{projectionName}' to sequence {throughSequence} from scratch: events " +
                $"1..{firstAvailable - 1} were truncated. Provide a snapshot store holding a snapshot at or " +
                $"below the target.");
        }
    }

    // The inter-watermark truncation guard, shared by RebuildTo and RebuildFromSnapshot (ADR-0009). When a
    // snapshot resumes the fold, the tail it still needs is (watermark, target]; if truncation removed events
    // between the watermark and the lowest retained event, that tail has a hole — folding it would silently skip
    // history, so refuse loudly with the dedicated type.
    private void GuardAgainstSnapshotGap(string projectionName, long throughSequence, Snapshot snapshot)
    {
        var firstAvailable = LowestRetainedSequence();
        if (snapshot.ThroughSequence < throughSequence && firstAvailable > snapshot.ThroughSequence + 1)
        {
            throw new TruncatedHistoryException(
                projectionName, throughSequence, firstAvailable,
                $"Cannot rebuild '{projectionName}' to sequence {throughSequence}: events " +
                $"{snapshot.ThroughSequence + 1}..{firstAvailable - 1} were truncated and the newest " +
                $"usable snapshot only covers through {snapshot.ThroughSequence}.");
        }
    }

    // One bounded single-row read finds the lowest retained sequence (0 when the log holds no events).
    private long LowestRetainedSequence()
    {
        var probe = CheckedPage.Read(_log, afterSequence: 0, limit: 1);
        return probe.Count == 0 ? 0L : probe[0].Sequence;
    }

    // Shared snapshot-resume fold: restore the blob, then apply strictly after the watermark (ReadFrom is
    // exclusive of its cursor), up to and including the target — exactly the events the snapshot has not
    // yet folded.
    private void RestoreAndFoldTail(
        IProjection projection, ISnapshotable snapshotable, Snapshot snapshot, long throughSequence, ReplayHead head)
    {
        // Refuse a stale-format snapshot before touching it (ADR-0064): if the stored state version does not match
        // the projection's current ISnapshotable.StateVersion, the blob predates a shape/logic change and restoring
        // it would seed wrong-but-plausible state. Fail closed with a dedicated typed exception — the consumer's
        // recovery is a full Rebuild from events (which itself throws TruncatedHistoryException if the prefix was
        // truncated: the inherent mismatch-after-truncation dead-end). Both versions default to 0 (the unversioned
        // policy), so this is a no-op until a consumer opts in by overriding StateVersion. Mirrors ADR-0048.
        if (snapshot.StateVersion != snapshotable.StateVersion)
            throw new SnapshotStateVersionMismatchException(projection.Name, snapshot.StateVersion, snapshotable.StateVersion);

        projection.Reset();
        snapshotable.RestoreState(snapshot.State);
        FoldFrom(projection, afterSequence: snapshot.ThroughSequence, throughSequence, head);
    }

    // Folds events with afterSequence < sequence <= head.Bound(throughSequence) in ascending order, paging through
    // the bounded ReadFrom(after, PageSize) primitive so RAM stays O(PageSize) regardless of the range size. The one
    // bound decides both which events are applied and when the fold is complete, so a fold that returns stops at the
    // target or at the head read before it, a head the log had: an append that commits while the fold reads is not
    // applied. Each page advances the cursor to its last sequence. ReadFrom returns at most PageSize events, so a
    // short page ends the fold only when its last sequence reaches the bound; a log that serves smaller pages is read
    // on, and an empty page ends it. Each page is its own read, so a truncation can commit between two of them: every
    // page is checked against the bound before its first event is applied. Caller owns Reset()/RestoreState() before
    // the first fold.
    private void FoldFrom(IProjection projection, long afterSequence, long throughSequence, ReplayHead head)
    {
        var bound = head.Bound(throughSequence);
        var cursor = afterSequence;
        while (true)
        {
            var page = CheckedPage.Read(_log, cursor, PageSize);
            ThrowIfOwedEventsMissing(projection.Name, page, cursor, throughSequence, head);
            if (page.Count == 0)
                return;

            foreach (var @event in page)
            {
                if (@event.Sequence > bound)
                    return;
                projection.Apply(@event);
            }

            // The last row of a page is the next cursor. A short page that reached the bound ends the fold with no
            // further read; any other page is followed by the next.
            cursor = page[^1].Sequence;
            if (page.Count < PageSize && cursor >= bound)
                return;
        }
    }

    // Refuses a page that shows owed events are gone. The fold owes every event in (cursor, head.Bound(target)]. A
    // page that starts above cursor + 1 did not return the events below its first one; an empty page returned none
    // of them. This is optimistic validation against a bound
    // read first, as keyset paging does: each page stays its own short read, and no read snapshot is pinned across
    // pages. Cost: no read on the normal road; one single-row probe only on a page that falls short.
    private void ThrowIfOwedEventsMissing(
        string projectionName, IReadOnlyList<EventEnvelope> page, long cursor, long throughSequence, ReplayHead head)
    {
        // page[0] - 1 cannot underflow (CheckedPage guarantees page[0] > cursor >= 0), and the message forms
        // cursor + 1 only past the bound below, where cursor < owedEnd <= long.MaxValue, so it cannot overflow.
        var bound = head.Bound(throughSequence);
        var owedEnd = page.Count == 0 ? bound : Math.Min(bound, page[0].Sequence - 1);
        if (owedEnd <= cursor)
            return;

        // Missing events are a removal only when the log's prefix moved past them, since truncation removes a
        // prefix: a lowest retained sequence above the cursor, or no event left at all, proves it. A lowest retained
        // sequence at or below the cursor means a gap the log itself holds, which the fold passes over as before.
        var floor = LowestRetainedSequence();
        if (floor != 0 && floor <= cursor)
            return;

        throw new TruncatedHistoryException(
            projectionName, throughSequence, floor,
            OwedEventsMissingMessage(projectionName, page, cursor, owedEnd, throughSequence, floor, head));
    }

    // The refusal's words. Its next step follows the evidence: when only the snapshot store showed the owed events
    // (an empty page, owed events above the log's head as first read), a retry reads the same log and refuses again,
    // so the step names the snapshot that is still reachable or a backup. Otherwise the log showed them, and a
    // snapshot from the lowest usable watermark to the target lets the rebuild resume past the removed range, as a
    // backup does.
    private static string OwedEventsMissingMessage(
        string projectionName, IReadOnlyList<EventEnvelope> page, long cursor, long owedEnd, long throughSequence,
        long floor, ReplayHead head)
    {
        var range = string.Create(CultureInfo.InvariantCulture, $"{cursor + 1}..{owedEnd}");
        var retained = floor == 0
            ? "it holds no events now"
            : string.Create(CultureInfo.InvariantCulture, $"its lowest retained sequence is now {floor}");
        if (page.Count == 0 && owedEnd > head.Log)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"Cannot rebuild '{projectionName}' to sequence {throughSequence}: the log returned no event after " +
                $"{cursor} and {retained}, but the snapshot store held '{projectionName}' through {head.Snapshot} " +
                $"when the rebuild began, so events {range} are not in the log. Rebuild to sequence " +
                $"{head.Snapshot} or later, or restore a backup that holds events {range}.");
        }

        var seen = page.Count == 0
            ? string.Create(CultureInfo.InvariantCulture,
                $"the log held events through {head.Log} when the rebuild began and returned none after {cursor}")
            : string.Create(CultureInfo.InvariantCulture,
                $"the log returned sequence {page[0].Sequence} after {cursor}");
        // The lowest snapshot a resume can use: the gap guard needs its watermark at or above floor - 1, and the
        // missing events end at owedEnd. Capped at the target, where a snapshot needs no tail.
        var lowest = Math.Min(throughSequence, floor == 0 ? owedEnd : Math.Max(owedEnd, floor - 1));
        var snapshotAt = lowest == throughSequence
            ? string.Create(CultureInfo.InvariantCulture, $"at sequence {throughSequence}")
            : throughSequence == long.MaxValue
                ? string.Create(CultureInfo.InvariantCulture, $"at sequence {lowest} or later")
                : string.Create(CultureInfo.InvariantCulture, $"at a sequence from {lowest} to {throughSequence}");
        return string.Create(CultureInfo.InvariantCulture,
            $"Cannot rebuild '{projectionName}' to sequence {throughSequence}: {seen}, so events {range} are not in " +
            $"it, and {retained}. Rebuild from a snapshot of '{projectionName}' taken {snapshotAt}, or restore a " +
            $"backup that holds events {range}.");
    }

    // The log's extent as the replay saw it before its first floor probe: Log from IEventLog.LastSequence, Snapshot
    // from the newest snapshot's watermark (read only when Log is 0). Keeping the two apart lets the refusal say
    // which one showed the owed events.
    private readonly record struct ReplayHead(long Log, long Snapshot)
    {
        public long Known => Math.Max(Log, Snapshot);

        // The highest sequence a fold to throughSequence applies, and the one it must reach to be complete.
        public long Bound(long throughSequence) => Math.Min(throughSequence, Known);
    }
}
