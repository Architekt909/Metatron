using System.Globalization;
using InkAndEcho.Bookbinder;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using Metatron.Serialization;

namespace InkAndEcho.Projection;

// What the player did on a given turn, distilled to what the Echo needs to replay it 12 turns later.
internal enum EchoActionKind
{
    Move,     // stepped by (Dx,Dy)
    Interact, // touched an object stream (Target = Streams.DoorSuffix(id) / Streams.PlateSuffix(id))
    Idle,     // took an item / waited — no step, no object contested
    Descend,  // took the stairs; the Echo follows to the next chapter
}

internal readonly record struct EchoAction(EchoActionKind Kind, int Dx, int Dy, string Target);

// What the Echo should replay for a turn: the chapter it happened in (for the object stream id) + the action.
internal readonly record struct EchoReplay(int Chapter, EchoAction Action);

/*
  EchoProjection — everything about the antagonist that is a fold, in two halves:

    1. The Echo view: a table of turn -> (chapter, the player's action that turn), built purely from the
       player's own logged scribe.* events. The engine reads turn (N-12) from this to know what the Echo does
       now. Applying the shred aggregate here is what makes the Echo go blind: Lookup returns nothing for a
       turn whose chapter has been shredded (or a turn that was never written, because it was tombstoned) — and
       "nothing to replay" is exactly what starts a lost spell. Same live/cold convergence as ScribeProjection.

    2. The Echo's live state: its position and its stall and lost counters, folded from the Echo's close events
       — echo.acted, echo.stalled, echo.lost and paradox.bloomed, plus echo.drifted, a legacy kind that older
       saves still carry and that is read, never written. Because these are logged, replay/resume never
       re-simulate the Echo — they just read where it already went.
*/
internal sealed class EchoProjection
{
    private readonly Dictionary<int, (int Chapter, EchoAction Action)> _echoView = [];
    private readonly HashSet<int> _shreddedChapters = [];
    private int _currentChapter;

    // The replay cursor: the highest player-turn the Echo has actually replayed (0 before it appears). The next
    // turn it will replay is ReplayCursor + 1. Normally it advances by one every Echo turn, so it stays exactly
    // Lag behind — but a snare holds it (see EchoStalled/ParadoxBloomed): the cursor does not advance while the
    // Echo is blotted, so the snared line is re-read after the stall. It is internal state, deliberately not in
    // the Snapshot() string (like ScribeProjection's position history): a run with no snare keeps it at
    // turn - Lag, so the string adds nothing the goldens do not already pin.
    private int _replayCursor;

    internal int NextReplayTurn => _replayCursor + 1;

    internal Point EchoPosition { get; private set; }

    // The chapter the Echo is currently in (it can be a previous chapter than the player, 12 turns behind).
    // The catch only fires when the Echo and the player share a chapter AND a tile.
    internal int EchoChapter { get; private set; }

    internal int LastReplayOfTurn { get; private set; }

    internal int StallTurnsRemaining { get; private set; }

    // The last snare's numbers, folded so a renderer can show them: the expected and actual stream versions of the
    // collision (ParadoxBloomed), which `--debug` prints, so the README's claim that being snared is an
    // optimistic-concurrency conflict can be seen.
    //
    // Deliberately not in the Snapshot() string: it is what the state goldens and the parity oracle compare
    // byte for byte, and a render-only field has no place there.
    internal string LastParadoxStream { get; private set; } = string.Empty;

    internal long LastParadoxExpectedVersion { get; private set; }

    internal long LastParadoxActualVersion { get; private set; }

    // How many more turns the Echo is lost (you shredded the chapter it was replaying): it wanders your current
    // floor, blind, and its replay cursor is frozen — so when it re-locks it resumes far behind. 0 = not lost.
    internal int LostTurnsRemaining { get; private set; }

    internal bool IsLost => LostTurnsRemaining > 0;

    // True while the Echo wanders blind: through a lost spell, or after a legacy echo.drifted. The renderer draws
    // a lowercase 'e' for it, and the Snapshot() string names it "drift", which the goldens pin.
    internal bool IsDrifting { get; private set; }

    internal bool HasAppeared { get; private set; }

    // What the Echo should replay for `turn`, or null if that turn is blind (its chapter shredded, or the turn
    // was never written). Null is EchoMind's signal to start a lost spell instead of a replay.
    internal EchoReplay? Lookup(int turn)
    {
        if (!_echoView.TryGetValue(turn, out var entry))
            return null;
        return _shreddedChapters.Contains(entry.Chapter) ? null : new EchoReplay(entry.Chapter, entry.Action);
    }

    // The first still-readable turn after `afterTurn` — the far side of the torn-out pages, where a lost Echo
    // re-locks onto your trail. It is the turn just past the shredded gap the frozen cursor is stuck in. Null if
    // none. The skip can pull the Echo closer as well as push it back; EchoMind.Reacquire explains the net effect.
    internal int? NextReadableTurnAfter(int afterTurn)
    {
        var best = (int?)null;
        foreach (var (t, entry) in _echoView)
        {
            if (t <= afterTurn || _shreddedChapters.Contains(entry.Chapter))
                continue;
            if (best is null || t < best)
                best = t;
        }

        return best;
    }

    // Snapshot capture (ADR-0090). The replay cursor, the three paradox fields and the Echo view are absent from the
    // Snapshot() string, not from the blob: without the cursor a restored Echo replays the wrong turn forever;
    // without the view it has nothing to replay at all; without the paradox triple the --debug mechanism line prints
    // empty strings after a reboot.
    internal void Write(SnapshotWriter w)
    {
        ArgumentNullException.ThrowIfNull(w);
        w.Int(_currentChapter);
        w.Int(_replayCursor);
        w.Tile(EchoPosition);
        w.Int(EchoChapter);
        w.Int(LastReplayOfTurn);
        w.Int(StallTurnsRemaining);
        w.Int(LostTurnsRemaining);
        w.Bool(IsDrifting);
        w.Bool(HasAppeared);
        w.Text(LastParadoxStream);
        w.Long(LastParadoxExpectedVersion);
        w.Long(LastParadoxActualVersion);

        w.Count(_shreddedChapters.Count);
        foreach (var chapter in _shreddedChapters.Order())
            w.Int(chapter);

        w.Count(_echoView.Count);
        foreach (var (turn, entry) in _echoView.OrderBy(kv => kv.Key))
        {
            w.Int(turn);
            w.Int(entry.Chapter);
            w.Int((int)entry.Action.Kind);
            w.Int(entry.Action.Dx);
            w.Int(entry.Action.Dy);
            w.Text(entry.Action.Target);
        }
    }

    internal void Read(SnapshotReader r)
    {
        ArgumentNullException.ThrowIfNull(r);
        _currentChapter = r.Int();
        _replayCursor = r.Int();
        EchoPosition = r.Tile();
        EchoChapter = r.Int();
        LastReplayOfTurn = r.Int();
        StallTurnsRemaining = r.Int();
        LostTurnsRemaining = r.Int();
        IsDrifting = r.Bool();
        HasAppeared = r.Bool();
        LastParadoxStream = r.Text();
        LastParadoxExpectedVersion = r.Long();
        LastParadoxActualVersion = r.Long();

        _shreddedChapters.Clear();
        for (var i = r.Count(); i > 0; i--)
            _shreddedChapters.Add(r.Int());

        _echoView.Clear();
        for (var i = r.Count(); i > 0; i--)
        {
            var turn = r.Int();
            var chapter = r.Int();
            // The enum is written as its number, so reordering EchoActionKind is a blob-format change and must bump
            // CampaignState.StateVersion. Guarded here as well, because a corrupt blob must be refused rather than
            // restored as a plausible-but-wrong action.
            var kind = r.Int();
            // Bounded by the enum type, not by a member named here, so a member added later is not refused as corrupt.
            if (!Enum.IsDefined((EchoActionKind)kind))
                throw new InvalidOperationException("A snapshot blob carried an unknown Echo action kind.");
            _echoView[turn] = (chapter, new EchoAction((EchoActionKind)kind, r.Int(), r.Int(), r.Text()));
        }
    }

    internal void Apply(IEvent evt)
    {
        switch (evt)
        {
            case ChapterEntered ce:
                _currentChapter = ce.Chapter;
                break;
            case ChapterShredded sh:
                // Evict the torn-out chapter's replay entries, not just remember the chapter. Every reader already goes
                // blind through the gap, so this changes nothing a player sees - but the snapshot blob is written from
                // `_echoView`, and a blob carrying the erased floor's moves is the erased floor, one key away.
                _shreddedChapters.Add(sh.Chapter);
                foreach (var turn in _echoView.Where(kv => kv.Value.Chapter == sh.Chapter).Select(kv => kv.Key).ToList())
                    _echoView.Remove(turn);
                break;

            // --- Build the Echo view from the player's actions (each tagged with its chapter for the shred aggregate). ---
            case ScribeMovedV2 mv:
                _echoView[mv.Turn] = (_currentChapter, new EchoAction(EchoActionKind.Move, mv.Dx, mv.Dy, string.Empty));
                break;
            case ScribeUnlocked un:
                _echoView[un.Turn] = (_currentChapter, new EchoAction(EchoActionKind.Interact, 0, 0, Streams.DoorSuffix(un.DoorKey)));
                break;
            case ScribePressed pr:
                _echoView[pr.Turn] = (_currentChapter, new EchoAction(EchoActionKind.Interact, 0, 0, Streams.PlateSuffix(pr.PlateKey)));
                break;
            case ScribeTook tk:
                _echoView[tk.Turn] = (_currentChapter, new EchoAction(EchoActionKind.Idle, 0, 0, string.Empty));
                break;
            case ScribeDescended de:
                _echoView[de.Turn] = (_currentChapter, new EchoAction(EchoActionKind.Descend, 0, 0, string.Empty));
                break;

            // --- Fold the Echo's own logged outcomes (never re-simulated on replay). ---
            case EchoActed ea:
                EchoPosition = new Point(ea.X, ea.Y);
                LastReplayOfTurn = ea.ReplayOfTurn;
                _replayCursor = ea.ReplayOfTurn; // a successful replay advances the cursor to the turn it replayed
                // The Echo is now in the chapter the replayed turn happened in.
                if (_echoView.TryGetValue(ea.ReplayOfTurn, out var replayed))
                    EchoChapter = replayed.Chapter;
                IsDrifting = false;
                LostTurnsRemaining = 0; // re-locked onto your trail — the lost spell (if any) is over
                HasAppeared = true;
                break;
            case EchoDrifted ed:
                // Legacy, read only (older saves carry it): a blind lagged turn wandered one step off-screen and
                // consumed its replay slot. Nothing writes it; a blind turn starts an echo.lost spell.
                EchoPosition = new Point(ed.X, ed.Y);
                _replayCursor++; // a drift consumed this replay slot too — advance so the cursor stays in step
                IsDrifting = true;
                HasAppeared = true;
                break;
            case EchoLost el:
                // You shredded the chapter it was replaying: the Echo stumbles onto your floor and wanders it,
                // blind, for a bounded spell. The cursor is frozen (not advanced), so it falls behind — the first
                // lost turn sets the counter, each later one winds it down, and an echo.acted ends it (re-lock).
                EchoPosition = new Point(el.X, el.Y);
                EchoChapter = el.Chapter;
                LostTurnsRemaining = LostTurnsRemaining == 0 ? GameRules.ShredLostTurns : LostTurnsRemaining - 1;
                IsDrifting = true;
                HasAppeared = true;
                break;
            case ParadoxBloomed pb:
                // A snare fired: the Echo stalls in an ink-blot. The cursor holds — _replayCursor is not advanced
                // here, so after the stall the Echo re-reads the very line it was snared on. Snares buy time;
                // they never delete history.
                LastParadoxStream = pb.StreamId;
                LastParadoxExpectedVersion = pb.ExpectedVersion;
                LastParadoxActualVersion = pb.ActualVersion;
                StallTurnsRemaining = GameRules.SnareStallTurns;
                break;
            case EchoStalled:
                // One frozen turn inside the ink-blot: the cursor stays put and the Echo does not move (position
                // unchanged). After SnareStallTurns of these the stall clears and NextReplayTurn re-reads the
                // held line. It is visible (HasAppeared) — a blot on the page is still the Echo.
                if (StallTurnsRemaining > 0)
                    StallTurnsRemaining--;
                IsDrifting = false;
                HasAppeared = true;
                break;
            default:
                break;
        }
    }

    internal string Snapshot() =>
        string.Create(CultureInfo.InvariantCulture,
            $"echo={EchoPosition.X},{EchoPosition.Y}@{EchoChapter} appeared={HasAppeared} drift={IsDrifting} stall={StallTurnsRemaining} replayOf={LastReplayOfTurn}");
}
