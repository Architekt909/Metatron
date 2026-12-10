using Metatron.Projections;
using Metatron.Snapshots;

namespace Metatron.Tests.Fakes;

/// <summary>
/// Builds the expected snapshot for the snapshot and replay-to-sequence tests: a projection's state as of a watermark,
/// made by the plain fold of events 1..watermark. It never goes through the <see cref="Replayer"/>, so a test that
/// compares the replayer's output against it is not checking the replayer against itself.
/// </summary>
internal static class FoldedSnapshot
{
    /// <summary>
    /// Reset <paramref name="projection"/>, fold every event of <paramref name="log"/> up to and including
    /// <paramref name="throughSequence"/>, and return the captured state as a <see cref="Snapshot"/> stamped with the
    /// projection's name and <see cref="ISnapshotable.StateVersion"/>.
    /// </summary>
    internal static Snapshot Of<TProjection>(TProjection projection, IEventLog log, long throughSequence, DateTimeOffset createdAt)
        where TProjection : IProjection, ISnapshotable
    {
        ArgumentNullException.ThrowIfNull(projection);
        ArgumentNullException.ThrowIfNull(log);
        projection.Reset();
        // ReadFrom yields in ascending sequence order, so the first event past the watermark ends the fold.
        foreach (var @event in log.ReadFrom(0))
        {
            if (@event.Sequence > throughSequence)
                break;
            projection.Apply(@event);
        }

        return new Snapshot
        {
            ProjectionName = projection.Name,
            ThroughSequence = throughSequence,
            State = projection.CaptureState(),
            CreatedAt = createdAt,
            StateVersion = projection.StateVersion,
        };
    }
}
