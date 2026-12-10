using System.Globalization;
using System.Text.Json;
using Metatron.Projections;

namespace Metatron.Samples.MainThreadUpdates;

// The game's view: the total score, folded from "score.gained.v1" events. It is not thread-safe, and it does not
// need to be: only the main thread folds into it and reads it. To prove that, it counts every Apply that runs on any
// thread other than the one that created it.
internal sealed class ScoreBoard(int mainThreadId) : IProjection
{
    public string Name => "demo.score-board";

    public long Position { get; private set; }

    public long Score { get; private set; }

    public int AppliesOffMainThread { get; private set; }

    public void Reset()
    {
        Position = 0;
        Score = 0;
    }

    public void Apply(EventEnvelope @event)
    {
        if (Environment.CurrentManagedThreadId != mainThreadId)
            AppliesOffMainThread++;

        if (string.Equals(@event.Kind, ScoreKinds.Gained, StringComparison.Ordinal))
        {
            using var payload = JsonDocument.Parse(@event.Payload);
            Score += payload.RootElement.GetProperty("points").GetInt64();
        }

        Position = @event.Sequence;
    }
}

// The one event kind this sample appends, versioned by its suffix like every published kind.
internal static class ScoreKinds
{
    public const string Gained = "score.gained.v1";

    public static string Payload(long points) => string.Create(CultureInfo.InvariantCulture, $$"""{"points":{{points}}}""");
}
