using InkAndEcho.Bookbinder;
using InkAndEcho.Events;
using Metatron;
using Metatron.Projections;
using Metatron.Security;
using Metatron.Serialization;

namespace InkAndEcho.Projection;

/*
  Margin Lenses — retroactive projections. This is the demo that lands: your ink crosses a lens's threshold, the
  lens lights, and it rebuilds a brand-new view over your whole existing log in one Replayer.Rebuild call ("the
  lens drinks three chapters in a blink"). Nothing about the log changed; you just asked a new question of history you already wrote — which
  is the superpower an append-only log quietly hands a game dev.

  The Cartographer's Lens re-mines your movement events into an atlas of everywhere you walked, per chapter. A
  shredded chapter renders as a blot-page, not a map — because the tombstone law (the first line of Apply)
  skips its erased events, so the lens simply has nothing to draw there. Erasure outranks the map.

  The Habit Lens (below) is the other half: where the Cartographer looks backward (everywhere you walked),
  the Habit Lens looks forward (everywhere the Echo is about to walk) — and both are the same fold, read in
  different directions.
*/

/*
  HabitLens — the snare-planning view: the Echo's upcoming path through your current chapter, drawn as a faint
  trail so you can position yourself to contest an object it is about to touch (see the paradox/snare). It is a
  render-time VIEW over the existing fold, not its own stored projection — because the Echo's future is, quite
  literally, the player's past: the tiles it will step to are the player's own logged positions, replayed from
  the Echo's current cursor.

  (Metatron teaching: this asks a new question of a log you already wrote — no new events, no snapshot, just a
  forward read of history. It starts at EchoProjection.NextReplayTurn — the held replay cursor — so a snare
  that pushed the Echo back in time is respected for free; and it stops at the first blind turn, because a
  shredded chapter sends the Echo on a lost spell, a seed-derived wander that is not an honest replay. That an
  append-only log lets you predict the antagonist by re-reading your own trail is the whole "your future is your
  past" conceit.)
*/
internal static class HabitLens
{
    // The Echo's next up-to-`horizon` tiles in the player's current chapter, in the order it will visit them.
    internal static IReadOnlyList<Point> Forecast(CampaignState state, int horizon)
    {
        ArgumentNullException.ThrowIfNull(state);

        var tiles = new List<Point>();
        var chapter = state.Scribe.Chapter;
        var start = state.Echo.NextReplayTurn; // the held cursor: after a snare this is further back than turn - Lag
        for (var turn = start; turn < start + horizon; turn++)
        {
            if (state.Echo.Lookup(turn) is not { } replay)
                break; // blind from here (a shredded turn) — the Echo goes lost, so there is nothing honest to draw
            if (replay.Chapter != chapter)
                continue; // the Echo is still in an earlier chapter this turn — nothing to draw on this page
            if (state.Scribe.PositionAt(turn) is { } tile)
                tiles.Add(tile);
        }

        return tiles;
    }
}

internal sealed class CartographerLens(IEventSerializer serializer) : IProjection
{
    private readonly IEventSerializer _serializer = serializer;
    private readonly Dictionary<int, HashSet<Point>> _atlas = [];
    private readonly HashSet<int> _blotted = [];

    // Every chapter's map, regrown from the seed run.started records; null until then.
    private PageCache? _pages;
    private int _chapter;
    private Point _position;

    public string Name => "ink-and-echo.lens.cartographer";

    public long Position { get; private set; }

    // The tiles walked in a chapter — empty for a chapter that was shredded (a blot-page).
    internal IReadOnlyCollection<Point> VisitedTiles(int chapter) =>
        _atlas.TryGetValue(chapter, out var tiles) ? tiles : [];

    internal bool IsBlotted(int chapter) => _blotted.Contains(chapter);

    public void Reset()
    {
        Position = 0;
        _atlas.Clear();
        _blotted.Clear();
        _pages = null;
        _chapter = 0;
        _position = default;
    }

    public void Apply(EventEnvelope @event)
    {
        ArgumentNullException.ThrowIfNull(@event);
        Position = @event.Sequence;

        // The tombstone law — a lens is still a projection; guard before any typed read.
        if (ShreddedPayload.IsShredded(@event.Payload))
            return;

        switch (_serializer.DeserializePayload(@event.Kind, @event.Payload))
        {
            case RunStarted rs:
                _pages = new PageCache(rs.Seed);
                break;
            case ChapterEntered ce:
                _chapter = ce.Chapter;
                _position = PageFor(ce.Chapter).Entry;
                Visit(_position);
                break;
            case ScribeMovedV2 mv:
                _position = new Point(_position.X + mv.Dx, _position.Y + mv.Dy);
                Visit(_position);
                break;
            case ChapterShredded sh:
                // The chapter's walk un-happens: its atlas is a blot now.
                _blotted.Add(sh.Chapter);
                _atlas.Remove(sh.Chapter);
                break;
            default:
                break;
        }
    }

    private void Visit(Point tile)
    {
        if (_blotted.Contains(_chapter))
            return;
        if (!_atlas.TryGetValue(_chapter, out var tiles))
        {
            tiles = [];
            _atlas[_chapter] = tiles;
        }

        tiles.Add(tile);
    }

    private Page PageFor(int chapter) =>
        (_pages ?? throw new InvalidOperationException("A chapter was entered before run.started set the seed."))
            .For(chapter);
}
