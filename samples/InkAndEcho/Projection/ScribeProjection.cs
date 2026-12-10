using System.Globalization;
using InkAndEcho.Bookbinder;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using Metatron.Serialization;

namespace InkAndEcho.Projection;

/*
  ScribeProjection — the player's own state: where they are, what they hold, how much ink they have. The
  interesting part is per-chapter provenance, which is what makes shredding honest.

  The shred-equivalence trick (read this — it's the whole reason shredding works with an append-only log):
  every gain is recorded under the chapter that granted it, and the exposed inventory/ink is the aggregate over
  chapters that have not been shredded. So shredding chapter 2 does not rewrite history — it just adds 2 to the
  shredded set, and 2's gains drop out of the aggregate. This makes two folds converge byte-for-byte:
    * Live (fold up to the shred): chapter 2's gains were recorded, then chapter.shredded(2) excludes them.
    * Cold (fresh fold of the post-shred log): chapter 2's events are tombstones, skipped before they record —
      so they were never counted, and the same exclusion applies to nothing.
  Same aggregate either way. (chapter.shredded lives on the never-shredded `run` stream, so both folds see it.)

  Position is different: it is only ever the current chapter's (reset on chapter.entered), and you can only
  shred a finished chapter — so position needs no aggregation.
*/
internal sealed class ScribeProjection
{
    private readonly Dictionary<int, ChapterGrants> _grantsByChapter = [];
    private readonly HashSet<int> _shreddedChapters = [];
    private readonly HashSet<string> _lensesPurchased = new(StringComparer.Ordinal);

    // The player's position at the end of each turn. The Echo reads PositionAt(turn - Lag) to know where to be
    // — it retraces the player's own trail 12 turns behind. Internal (never in the snapshot string); a shred
    // evicts the torn-out chapter's turns, so a live and a cold fold hold the same history.
    private readonly Dictionary<int, Point> _positionHistory = [];

    // Which turns belong to which chapter, kept only so a shred can forget that chapter's positions: the history is
    // keyed by turn, and a turn carries no chapter. Open-ended until the chapter completes, so nothing of a chapter's
    // tail could survive a shred by accident.
    private readonly Dictionary<int, (int From, int To)> _chapterSpans = [];

    // The tiles whose ink cache has already been taken this chapter, so a step back over a cache never re-banks
    // it (each cache is worth its ink exactly once). Current-chapter only — you never revisit a past chapter's
    // tiles — so it resets on chapter.entered; internal, never in the snapshot string.
    private readonly HashSet<Point> _inkTaken = [];

    // Every chapter's map, regrown from the seed run.started records; null until then.
    private PageCache? _pages;
    private int _inkSpent;

    // The turn the current chapter was entered on. The fading trail is drawn from the last Lag turns of
    // position history, and that history is keyed by turn alone — it carries no chapter. Without this, the
    // turns you spent on the previous floor get painted onto the new one wherever their coordinates happen to
    // be floor tiles: a ghost trail of somewhere you have never been. Internal and never in the snapshot string,
    // so it cannot affect replay parity — same rule as _inkTaken above.
    internal int ChapterEnteredTurn { get; private set; }

    internal int Chapter { get; private set; }

    internal Point Position { get; private set; }

    // Where the player stood at the end of `turn`, or null if that turn was never folded (e.g. it was shredded).
    internal Point? PositionAt(int turn) => _positionHistory.TryGetValue(turn, out var p) ? p : null;

    // The second Echo — a shadow, not a second recorder (ADR-0089). It is derived and stores nothing: where it
    // stands at turn N is where the player stood at turn N minus the chapter's offset. It has no cursor, so no
    // snare can hold it and nothing about it needs crash recovery. The Echo replays your history turn for turn;
    // the shadow stands where you stood, and when the offset tightens on a descent it skips the turns the
    // tightening passes over.
    //
    // Null means "not a threat": the book is not that old yet; the turn belongs to an earlier page (the catch
    // needs the same chapter); that page was torn out; or that turn wrote no position (a shred or a lens unlock).
    //
    // The entry turn is excluded (`<=`, not `<`). Its history entry is where ScribeDescended left the scribe: the
    // old floor's stairs tile, a coordinate from the previous maze (PageRenderer bounds the trail with
    // ChapterEnteredTurn + 1 for the same reason). And its events live on the previous chapter's stream, which the
    // player may shred, so admitting it would let a live fold and a cold, tombstoned fold disagree about where the
    // shadow stands. Strictly after the entry turn, every turn read belongs to the current chapter's stream, and
    // only a finished chapter can be torn out.
    internal Point? ShadowAt(int turn)
    {
        var reading = turn - GameRules.FarLag(Chapter);
        return reading <= ChapterEnteredTurn ? null : PositionAt(reading);
    }

    // Whether the ink cache on `tile` has already been taken this chapter (so a Step never re-banks it).
    internal bool InkTakenAt(Point tile) => _inkTaken.Contains(tile);

    // Ink available to spend: everything granted by still-standing chapters, minus what's been spent on lenses.
    internal int Ink => AggregateInk() - _inkSpent;

    internal IReadOnlyCollection<int> ShreddedChapters => _shreddedChapters;

    // The ink a still-standing chapter granted (what shredding it would forfeit). Zero if already shredded.
    internal int InkGrantedBy(int chapter) =>
        !_shreddedChapters.Contains(chapter) && _grantsByChapter.TryGetValue(chapter, out var g) ? g.Ink : 0;

    internal IReadOnlyCollection<string> LensesPurchased => _lensesPurchased;

    // Whether the player currently holds the key with the given id (its granting chapter is not shredded).
    internal bool HoldsKey(string keyId)
    {
        foreach (var (chapter, grants) in _grantsByChapter)
        {
            if (!_shreddedChapters.Contains(chapter) && grants.Keys.Contains(keyId))
                return true;
        }

        return false;
    }

    internal void Apply(IEvent evt)
    {
        switch (evt)
        {
            case RunStarted rs:
                _pages = new PageCache(rs.Seed);
                break;
            case ChapterCompleted cc when _chapterSpans.TryGetValue(cc.Chapter, out var open):
                _chapterSpans[cc.Chapter] = (open.From, cc.Turn);
                break;
            case ChapterEntered ce:
                Chapter = ce.Chapter;
                Position = PageFor(ce.Chapter).Entry; // reset to the new floor's entry
                _inkTaken.Clear(); // a fresh floor's caches are all untaken again
                ChapterEnteredTurn = ce.Turn; // the trail must not reach back past this turn (see the field)
                _chapterSpans[ce.Chapter] = (ce.Turn, int.MaxValue);
                break;
            case ScribeMovedV2 mv:
                // Delta-based: the resolved outcome is the step; the position is folded. (Reads scribe.moved v1
                // too — the serializer upcasts it to v2 before we ever see it, so the fold sees one shape.)
                Position = new Point(Position.X + mv.Dx, Position.Y + mv.Dy);
                _positionHistory[mv.Turn] = Position;
                break;
            case ScribeTook tk:
                RecordGrant(tk);
                if (string.Equals(tk.ItemKind, ItemKind.Ink, StringComparison.Ordinal))
                    _inkTaken.Add(Position); // this tile's cache is spent for the rest of the chapter
                _positionHistory[tk.Turn] = Position;
                break;
            case ScribeUnlocked un:
                _positionHistory[un.Turn] = Position; // an interaction — the player didn't move this turn
                break;
            case ScribePressed pr:
                _positionHistory[pr.Turn] = Position;
                break;
            case ScribeDescended de:
                _positionHistory[de.Turn] = Position;
                break;
            case LensPurchased lp:
                _inkSpent += lp.InkSpent;
                _lensesPurchased.Add(lp.Lens);
                break;
            case ChapterShredded sh:
                // Evict, do not merely remember. Adding the chapter to a set makes its gains un-happen for every
                // reader, but a snapshot blob is written from these fields, so without the eviction a snapshot taken
                // after this shred would carry the torn-out floor's turn-by-turn history under a live key into the
                // vault. Evicting also makes this live fold identical to a cold fold of the same log, which never saw
                // those events at all.
                EvictChapter(sh.Chapter);
                _shreddedChapters.Add(sh.Chapter); // the gains of `sh.Chapter` drop out of every aggregate above
                break;
            default:
                break; // echo events, spine — not a scribe-economy change
        }
    }

    // A deterministic, canonical fragment for the state snapshot. Collections are sorted so the golden is stable.
    internal string Snapshot()
    {
        var keys = new List<string>();
        foreach (var (chapter, grants) in _grantsByChapter)
        {
            if (_shreddedChapters.Contains(chapter))
                continue;
            keys.AddRange(grants.Keys);
        }

        keys.Sort(StringComparer.Ordinal);

        var lenses = new List<string>(_lensesPurchased);
        lenses.Sort(StringComparer.Ordinal);

        var shredded = new List<int>(_shreddedChapters);
        shredded.Sort();

        return string.Create(CultureInfo.InvariantCulture,
            $"ch={Chapter} pos={Position.X},{Position.Y} ink={Ink} keys=[{string.Join(",", keys)}] lenses=[{string.Join(",", lenses)}] shredded=[{string.Join(",", shredded)}]");
    }

    private void RecordGrant(ScribeTook took)
    {
        if (!_grantsByChapter.TryGetValue(Chapter, out var grants))
        {
            grants = new ChapterGrants();
            _grantsByChapter[Chapter] = grants;
        }

        grants.Ink += took.Ink;
        if (string.Equals(took.ItemKind, ItemKind.Key, StringComparison.Ordinal))
            grants.Keys.Add(took.ItemId);
    }

    private int AggregateInk()
    {
        var total = 0;
        foreach (var (chapter, grants) in _grantsByChapter)
        {
            if (!_shreddedChapters.Contains(chapter))
                total += grants.Ink;
        }

        return total;
    }

    // The chapter's map (for its entry tile), regrown from the seed.
    private Page PageFor(int chapter) =>
        (_pages ?? throw new InvalidOperationException("A chapter was entered before run.started set the seed: the log is malformed."))
            .For(chapter);

    // Snapshot capture (ADR-0090). Every field travels except the page cache. _positionHistory, _inkTaken and
    // ChapterEnteredTurn are absent from the Snapshot() string, not from the blob: drop any of them and a restored
    // campaign loses the Echo's target history, lets the player re-bank ink they already took, or draws a trail
    // reaching back past the floor they are standing on. The page cache is a pure function of (seed, chapter), so
    // it is rebuilt rather than stored.
    internal void Write(SnapshotWriter w)
    {
        ArgumentNullException.ThrowIfNull(w);
        w.Int(Chapter);
        w.Tile(Position);
        w.Int(ChapterEnteredTurn);
        w.Int(_inkSpent);

        w.Count(_grantsByChapter.Count);
        foreach (var (chapter, grants) in _grantsByChapter.OrderBy(kv => kv.Key))
        {
            w.Int(chapter);
            w.Int(grants.Ink);
            w.Count(grants.Keys.Count);
            foreach (var key in grants.Keys.Order(StringComparer.Ordinal))
                w.Text(key);
        }

        w.Count(_shreddedChapters.Count);
        foreach (var chapter in _shreddedChapters.Order())
            w.Int(chapter);

        w.Count(_lensesPurchased.Count);
        foreach (var lens in _lensesPurchased.Order(StringComparer.Ordinal))
            w.Text(lens);

        w.Count(_positionHistory.Count);
        foreach (var (turn, tile) in _positionHistory.OrderBy(kv => kv.Key))
        {
            w.Int(turn);
            w.Tile(tile);
        }

        w.Count(_inkTaken.Count);
        foreach (var tile in _inkTaken.Order(PointScanOrder.Instance))
            w.Tile(tile);
    }

    // The page cache is rebuilt from the seed, not stored: PageFor needs it the moment a restored game descends, and
    // a page depends only on the seed (see PageCache), so a fresh cache is identical to the one it replaces.
    internal void Read(SnapshotReader r, ulong seed)
    {
        ArgumentNullException.ThrowIfNull(r);
        _pages = new PageCache(seed);
        Chapter = r.Int();
        Position = r.Tile();
        ChapterEnteredTurn = r.Int();
        _inkSpent = r.Int();

        _grantsByChapter.Clear();
        for (var i = r.Count(); i > 0; i--)
        {
            var chapter = r.Int();
            var grants = new ChapterGrants { Ink = r.Int() };
            for (var k = r.Count(); k > 0; k--)
                grants.Keys.Add(r.Text());
            _grantsByChapter[chapter] = grants;
        }

        _shreddedChapters.Clear();
        for (var i = r.Count(); i > 0; i--)
            _shreddedChapters.Add(r.Int());

        _lensesPurchased.Clear();
        for (var i = r.Count(); i > 0; i--)
            _lensesPurchased.Add(r.Text());

        _positionHistory.Clear();
        for (var i = r.Count(); i > 0; i--)
        {
            var turn = r.Int();
            _positionHistory[turn] = r.Tile();
        }

        _inkTaken.Clear();
        for (var i = r.Count(); i > 0; i--)
            _inkTaken.Add(r.Tile());
    }

    // Forget everything a torn-out chapter left behind.
    private void EvictChapter(int chapter)
    {
        _grantsByChapter.Remove(chapter);
        if (!_chapterSpans.TryGetValue(chapter, out var span))
            return;
        // A chapter still open has the span end int.MaxValue. Only a finished chapter can be shredded, so no loop
        // here reaches it; the guard keeps an open span from running to the end of the int range and overflowing.
        for (var turn = span.From; turn <= span.To && turn != int.MaxValue; turn++)
            _positionHistory.Remove(turn);
    }

    // What a single chapter granted the player (so a shred can un-happen exactly those gains).
    private sealed class ChapterGrants
    {
        internal int Ink { get; set; }

        internal HashSet<string> Keys { get; } = new(StringComparer.Ordinal);
    }
}
