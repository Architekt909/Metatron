using System.Globalization;

namespace Metatron.Projections;

// The paged-read contract every fold in this namespace relies on: IEventLog.ReadFrom(after, limit) returns a
// non-null page whose sequences rise strictly and all lie above `after`. The fold takes its next cursor from the
// page's last event, so a consumer's log that breaks the contract would otherwise be folded wrongly without a word:
// a descending page moves the cursor backwards and later pages overlap, applying events twice; a null page ends in a
// bare NullReferenceException that names nothing. Checking each page costs one pass over events the fold is about to
// apply anyway, and turns both into an error that names the read port.
internal static class CheckedPage
{
    internal static IReadOnlyList<EventEnvelope> Read(IEventLog log, long afterSequence, int limit)
    {
        var page = log.ReadFrom(afterSequence, limit)
            ?? throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
                $"The event log returned null from ReadFrom({afterSequence}, {limit}); IEventLog.ReadFrom must return a page, empty at the end of the log."));

        var previous = afterSequence;
        foreach (var @event in page)
        {
            if (@event.Sequence <= previous)
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
                    $"The event log returned sequence {@event.Sequence} after {previous} from ReadFrom({afterSequence}, {limit}); ")
                    + "IEventLog.ReadFrom must return sequences above its cursor in ascending order, and folding out of order would apply events twice.");
            previous = @event.Sequence;
        }

        return page;
    }
}
