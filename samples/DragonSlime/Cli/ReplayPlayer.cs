using DragonSlime.Engine;
using DragonSlime.Events;
using DragonSlime.Projection;
using DragonSlime.Rendering;
using Metatron;

namespace DragonSlime.Cli;

/*
  ReplayPlayer — splits a session's events into turns and serves "state + narration" for any turn. Pure and
  Console-free, so tests can drive it directly.

    * Turn boundaries: turn 0 is the intro (everything before the first hero.acted); each later turn begins
      at a hero.acted.
    * StateAt(i): fold the events up to the END of turn i. Re-folding a prefix IS Metatron time-travel — and
      it's cheap because the events are already in memory, which is what makes scrubbing instant.
    * Narration is precomputed once, forward, with a single FlavorBank, so the lines are stable while you
      scrub back and forth (and no-immediate-repeat still holds).
    * Each turn's slime face is precomputed in the same pass, from the same slice and the state folded to the end
      of that turn.
    * BeatAt(i) is turn i's kill beat, also built in that pass: KillScreen.BeatOf over the state before the turn, the
      turn's slice and the turn's own narration. It is null for a turn with no kill.
*/
internal sealed class ReplayPlayer
{
    private readonly IReadOnlyList<EventEnvelope> _events;
    private readonly List<int> _turnStart = [];
    private readonly List<IReadOnlyList<BattleLogLine>> _narration = [];
    private readonly List<SlimeFace> _faces = [];
    private readonly List<KillBeat?> _beats = [];

    internal ReplayPlayer(IReadOnlyList<EventEnvelope> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0)
            throw new ArgumentException("A replay needs at least one event.", nameof(events));

        _events = events;
        var started = GamePayloads.Read<GameStartedPayload>(events[0]);

        _turnStart.Add(0);
        for (var i = 1; i < events.Count; i++)
        {
            if (StartsATurn(events[i]))
                _turnStart.Add(i);
        }

        // One forward fold: after each turn's slice is applied, the state is StateAt(turn).
        var flavor = new FlavorBank(new DeterministicRng(started.Seed ^ GameConstants.FlavorSeedSalt));
        var state = new GameProjection();
        for (var turn = 0; turn < _turnStart.Count; turn++)
        {
            var slice = SliceForTurn(turn);
            var story = TurnNarration.Tell(slice, flavor);
            _narration.Add(story.Lines);
            _beats.Add(KillScreen.BeatOf(state, slice, story));
            foreach (var e in slice)
                state.Apply(e);
            _faces.Add(SlimeFaces.For(slice, state));
        }
    }

    internal int TurnCount => _turnStart.Count;

    // The events of the log's last turn: from its last hero.acted to the end, or the whole log when no hero has acted.
    internal static IReadOnlyList<EventEnvelope> LastTurn(IReadOnlyList<EventEnvelope> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var start = 0;
        for (var i = events.Count - 1; i > 0; i--)
        {
            if (StartsATurn(events[i]))
            {
                start = i;
                break;
            }
        }

        return [.. events.Skip(start)];
    }

    // The turns the hero took in events: the events that start a turn.
    internal static int TurnsTaken(IReadOnlyList<EventEnvelope> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        return events.Count(StartsATurn);
    }

    // A turn after the intro begins at a hero.acted.
    private static bool StartsATurn(EventEnvelope e) => e.Kind == GameEventKind.HeroActed;

    internal IReadOnlyList<BattleLogLine> NarrationAt(int turn) => _narration[turn];

    internal SlimeFace FaceAt(int turn) => _faces[turn];

    internal KillBeat? BeatAt(int turn) => _beats[turn];

    internal GameProjection StateAt(int turn)
    {
        var end = EndOfTurn(turn);
        var state = new GameProjection();
        for (var i = 0; i < end; i++)
            state.Apply(_events[i]);
        return state;
    }

    private int EndOfTurn(int turn) => turn + 1 < _turnStart.Count ? _turnStart[turn + 1] : _events.Count;

    private List<EventEnvelope> SliceForTurn(int turn)
    {
        var start = _turnStart[turn];
        var end = EndOfTurn(turn);
        var slice = new List<EventEnvelope>(end - start);
        for (var i = start; i < end; i++)
            slice.Add(_events[i]);
        return slice;
    }
}
