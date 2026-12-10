using InkAndEcho.Bookbinder;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using Metatron;
using Metatron.Serialization;

namespace InkAndEcho.Engine;

/*
  TurnEngine — the one write authority, and the load-bearing choreography of the whole game. Read it against
  `docs/plans/ink-and-echo/IMPLEMENTATION.md` §4; the invariant it exists to protect is:

      the player is the only batch-append user; the Echo is the only expected-version user.

  Each turn runs in this exact order (order is the contract, not a preference):
    1. Pre-read, no writes. Compute the Echo's intent from the lagged fold (what the player did `Lag` turns
       ago). If the Echo will touch an object stream, capture that stream's version now, fresh at turn start,
       before the player's batch. (The lagged fold says what the Echo does; the fresh read supplies the
       concurrency token. A lagged token would conflict on every recent append and paradoxes would fire
       constantly.)
    2. Player batch — one atomic Append of the scribe action plus its object effects. The scribe event is the
       turn marker: its presence proves the whole batch landed. Apply the returned envelopes live.
    3. Echo phase — single appends only. An object interaction goes in with the captured expected version; if
       the player already moved that stream this turn, the append throws ConcurrencyException — the snare — and
       we render it as a paradox (never as an error). Otherwise a single close event marks the Echo's turn.
    4. Catch check — either pursuer's tile == player tile (same chapter) ends the run, once.

  Nothing here blind-retries a batch; crash recovery (Resume) is fold-phase detection, never a re-append.
*/
internal sealed class TurnEngine
{
    private readonly IEventWriter _writer;
    private readonly IEventLog _log;
    private readonly IEventSerializer _preSerializer;
    private readonly IEventSerializer _postSerializer;
    private readonly CampaignState _state;
    private readonly PageCache _pages;
    private readonly ulong _seed;
    private readonly string _runId;
    private readonly Action<string>? _shredStream;
    private readonly Action<string>? _revokeScope;

    // Fired by a shred and by the Rite, beside the key destroy: erasure outranks the snapshot cache.
    private readonly Action? _purgeSnapshots;

    internal TurnEngine(IEventWriter writer, IEventLog log, IEventSerializer writeSerializer, CampaignState state, ulong seed, string runId, Action<string>? shredStream = null, Action<string>? revokeScope = null, Action? purgeSnapshots = null)
    {
        _writer = writer;
        _log = log;
        _preSerializer = writeSerializer; // the write edition before the Rebinding (scribe.moved v1)
        _postSerializer = EventRegistry.PostRebinding(); // after the Rebinding (scribe.moved.v2)
        _state = state;
        _seed = seed;
        _runId = runId;
        _pages = new PageCache(seed);
        // On a real store this is store.Maintenance.ShredStreamKey — it destroys a stream's payload key so its
        // events read as tombstones. On the in-memory log it is null; blinding rides the fold aggregate alone.
        _shredStream = shredStream;
        // On a real store this is store.Maintenance.RevokeScopeKey — the Rite of Revocation. Null (or a
        // non-revocable provider) makes the Rite honestly unavailable → the ending adapts (fail-loud).
        _revokeScope = revokeScope;
        _purgeSnapshots = purgeSnapshots;
    }

    // The active write edition, chosen from the fold: post-Rebinding once edition.rebound has been folded.
    private IEventSerializer WriteSerializer => _state.ReboundActive ? _postSerializer : _preSerializer;

    internal CampaignState State => _state;

    internal bool IsOver => _state.RunEnded;

    internal Page CurrentPage => PageFor(_state.Scribe.Chapter);

    // Begin a fresh run: record the seed/name and enter chapter 1 in one atomic batch.
    internal void Start(string scribeName)
    {
        var page = PageFor(1);
        ApplyAll(_writer.Append(
        [
            EventFor(Streams.Run, new RunStarted(_seed, scribeName)),
            EventFor(Streams.Chapter(1), new ChapterBound(1, page.ManifestHash)),
            EventFor(Streams.Run, new ChapterEntered(1, _state.Turn)),
        ]));
    }

    // Play one turn. No-op once the run is over or the action is illegal (an illegal action simply costs
    // nothing — the caller/UI decides whether to re-prompt).
    internal void PlayTurn(PlayerAction action)
    {
        if (IsOver)
            return;

        // The ending is not a normal turn (no Echo phase): the Archivist offers it only at the final page.
        if (action.Verb is PlayerVerb.WalkAway or PlayerVerb.Rite)
        {
            PerformEnding(_state.Turn + 1, action.Verb);
            return;
        }

        var turn = _state.Turn + 1;
        var chapter = _state.Scribe.Chapter;

        // 1. Pre-read the Echo's intent (Dormant until a full Lag of turns exists to trail) and, if it touches an
        // object, its fresh expected version.
        var intent = EchoMind.Compute(_state, turn, PageFor, _seed);
        string? echoStream = null;
        long echoExpected = 0;
        if (intent.Kind == EchoIntentKind.Interact)
        {
            echoStream = Streams.Object(intent.Chapter, intent.ObjectSuffix);
            echoExpected = _log.StreamVersion(echoStream);
        }

        // 2. Player batch — one atomic append; the scribe event is the turn marker.
        var batch = BuildPlayerBatch(turn, chapter, action);
        if (batch.Count == 0)
            return; // nothing legal to do — not a turn
        ApplyAll(_writer.Append(batch));

        // The shred is a real key-destroy on the store, done after chapter.shredded is recorded, so the
        // forgetting is itself on the (never-shredded) run stream before the bytes become unreadable.
        if (action.Verb == PlayerVerb.Shred)
            PerformShred(action.Dx);

        // Ink is a collectible score, and crossing a lens's threshold lights that lens automatically: the game is
        // move-only, so there is no key to buy one with. The Habit Lens turning on is what makes ink felt: your
        // margin clears and you start seeing the Echo's coming line. Recorded as lens.purchased so it is logged
        // and replayed like everything else (a pure function of how much ink the fold has granted).
        MaybeUnlockLenses(turn);

        // Shred mid-lag-window: if the player just shredded the chapter the Echo was about to replay, its
        // lagged turn is now blind. Recompute, so a tombstoned turn's intent never produces an object append.
        // (The expected version for the snare was already captured pre-batch, so the snare path is unaffected.)
        if (intent.Kind is EchoIntentKind.Replay or EchoIntentKind.Interact)
        {
            var afterBatch = EchoMind.Compute(_state, turn, PageFor, _seed);

            // Accept the recomputed Lost intent. Keeping the stale Interact would append to an object stream whose
            // keys this batch just destroyed; the store refuses that append and the turn fails.
            if (afterBatch.Kind == EchoIntentKind.Lost)
                intent = afterBatch;
        }

        // 3. Echo phase — singles only.
        if (intent.Kind != EchoIntentKind.Dormant)
            RunEchoPhase(turn, intent, echoStream, echoExpected);

        // 4. Catch check.
        CheckCatch(turn);
    }

    /*
      Crash recovery = fold-phase detection, never a blind batch retry. On boot the state is already rebuilt
      from the log; here we detect and finish an interrupted turn:
        * clean (the Echo's close for the last player turn is present) -> nothing to do, play resumes at P+1;
        * the player's batch landed but the Echo phase is missing -> complete it from pure log functions.
      The key move is that recovery decides paradox-vs-append with a predicate ("did the player touch this
      object stream on turn P?") instead of re-throwing a live ConcurrencyException — no version arithmetic.
      The result is byte-identical to a run that never crashed (CrashRecoveryTests).
    */
    internal void Resume()
    {
        var p = _state.MaxPlayerTurn;

        // Recover a lens the interrupted turn's batch earned: if the process died between the player batch and
        // the lens check, a threshold the batch crossed would otherwise be lost. Idempotent (an owned lens is a
        // no-op), and before the echo close so the log order matches a live turn — keeping resume byte-identical.
        if (p >= 1)
            MaybeUnlockLenses(p);

        if (p > GameRules.Lag && _state.MaxEchoTurn < p)
            CompleteEchoPhase(p);
        CheckCatch(_state.Turn);
    }

    // A crash-simulation seam (tests only): run the player's batch for the next turn and then stop — as if the
    // process were killed between the player's commit and the Echo's reply. Resume() must recover from exactly
    // this state, byte-identically. Phase 1 (pre-read) writes nothing, so it needs no simulation.
    internal void PlayerBatchOnly(PlayerAction action)
    {
        if (IsOver)
            return;
        var turn = _state.Turn + 1;
        var batch = BuildPlayerBatch(turn, _state.Scribe.Chapter, action);
        if (batch.Count == 0)
            return;
        ApplyAll(_writer.Append(batch));
    }

    // Finish the Echo phase a crash interrupted. Every close is a pure function of the fold and the seed, so the
    // recomputed intent is the one the live turn would have acted on; only the object touch needs the predicate.
    private void CompleteEchoPhase(int turn)
    {
        var intent = EchoMind.Compute(_state, turn, PageFor, _seed);
        if (intent.Kind == EchoIntentKind.Dormant)
            return;
        if (intent.Kind != EchoIntentKind.Interact)
        {
            AppendEchoClose(turn, intent);
            return;
        }

        var stream = Streams.Object(intent.Chapter, intent.ObjectSuffix);
        if (PlayerTouchedThisTurn(stream, turn))
        {
            // The recovery paradox predicate fired: the player contested this stream on turn P. Log the
            // paradox with the same numbers the live exception would have carried (reconstructed from the log).
            var (expected, actual) = ReconstructVersions(stream);
            ApplyAll(_writer.Append(EventFor(Streams.Echo, new ParadoxBloomed(turn, stream, expected, actual), CloseKey(turn))));
            return;
        }

        // No conflict: the stream's version is unchanged since turn start (the player didn't touch it), so
        // re-issuing the object append with the same key is dedup-safe — it lands once, no double.
        _state.Apply(_writer.Append(EchoObjectData(turn, intent, stream), _log.StreamVersion(stream)));
        AppendEchoClose(turn, intent);
    }

    // The recovery paradox predicate: did a player (not the Echo) event with this turn land on the object
    // stream? Pure log inspection — no version arithmetic. Equivalent to the live ConcurrencyException.
    internal bool PlayerTouchedThisTurn(string stream, int turn)
    {
        foreach (var e in _log.ReadFrom(0))
        {
            if (!string.Equals(e.StreamId, stream, StringComparison.Ordinal))
                continue;
            switch (_postSerializer.DeserializePayload(e.Kind, e.Payload))
            {
                case DoorOpened { ByEcho: false } d when d.Turn == turn:
                case PlatePressed { ByEcho: false } p when p.Turn == turn:
                case GateMoved { ByEcho: false } g when g.Turn == turn:
                    return true;
                default:
                    break;
            }
        }

        return false;
    }

    // Reconstruct the expected/actual versions the live snare would have logged: actual = the stream's current
    // last-event sequence (after the player's turn-P event); expected = the sequence just before it (turn start).
    private (long Expected, long Actual) ReconstructVersions(string stream)
    {
        var onStream = new List<long>();
        foreach (var e in _log.ReadFrom(0))
        {
            if (string.Equals(e.StreamId, stream, StringComparison.Ordinal))
                onStream.Add(e.Sequence);
        }

        var actual = onStream.Count > 0 ? onStream[^1] : 0;
        var expected = onStream.Count > 1 ? onStream[^2] : 0;
        return (expected, actual);
    }

    private List<EventData> BuildPlayerBatch(int turn, int chapter, PlayerAction action)
    {
        var ch = Streams.Chapter(chapter);
        switch (action.Verb)
        {
            case PlayerVerb.Move:
                return [EventFor(ch, MovePayload(turn, action.Dx, action.Dy))];
            case PlayerVerb.Step:
                return BuildStep(turn, chapter, ch, action.Dx, action.Dy);
            case PlayerVerb.Wait:
                return [EventFor(ch, MovePayload(turn, 0, 0))]; // a wait is a zero-delta move — a real choice vs the lag

            case PlayerVerb.Press:
                // Pressing a plate latches its gate open (so a solo player can finish; see ADR-0080 rulings).
                return
                [
                    EventFor(ch, new ScribePressed(turn, action.Target)),
                    EventFor(Streams.Object(chapter, Streams.PlateSuffix(action.Target)), new PlatePressed(turn, action.Target, ByEcho: false)),
                    EventFor(Streams.Object(chapter, Streams.GateSuffix(action.Target)), new GateMoved(turn, action.Target, Open: true, ByEcho: false)),
                ];

            case PlayerVerb.Shred:
                // Only a finished chapter can be shredded — never the current page (still being written) or a
                // future one. An illegal shred is simply a no-op (the UI re-prompts); it never corrupts the log.
                if (action.Dx <= 0 || action.Dx >= chapter)
                    return [];

                // A chapter already torn out cannot be torn again: a repeat would append a duplicate
                // chapter.shredded, spend a turn, and change nothing a player could see.
                if (_state.Scribe.ShreddedChapters.Contains(action.Dx))
                    return [];

                // On the in-memory log there is no real key to destroy; the fold blinds the Echo from the
                // shredded-set alone. On a real store PerformShred additionally tombstones the bytes (§ PlayTurn).
                return [EventFor(Streams.Run, new ChapterShredded(action.Dx, turn, InkForfeitedBy(action.Dx)))];

            case PlayerVerb.UnlockLens:
                // Lenses are free threshold unlocks (ink is a score, never spent), so InkSpent is 0. Play unlocks
                // through MaybeUnlockLenses; this verb is the explicit-unlock seam the lens tests drive.
                return [EventFor(Streams.Run, new LensPurchased(action.Target, turn, InkSpent: 0))];

            default:
                return [];
        }
    }

    /*
      A step is a Move that reacts to the tile it lands on — the whole "no verbs, just walk" model. The scribe
      never types take/unlock/press/descend; the world does them the instant they step onto the tile, all inside
      this one turn's batch. Exactly one reaction is possible (the generator places every object on its own
      tile), so the checks below are mutually exclusive. (PlayerVerb.Move stays a pure primitive — no reaction —
      because the snare/lens tests submit raw moves to construct scenarios by hand; see PlayerAction.)

      The move-delta leads the batch, so the fold sets position = dest before the reaction folds (a ScribeTook
      records ink under the tile it was just taken from). The last scribe.* event wins the Echo's replay tag,
      which is correct: an unlock/press is an Interact (the Echo re-touches it, the snare source), a take is
      Idle (no object contested), a descend makes the Echo follow — and every case still drives off PositionAt.
    */
    private List<EventData> BuildStep(int turn, int chapter, string ch, int dx, int dy)
    {
        var page = PageFor(chapter);
        var dest = new Point(_state.Scribe.Position.X + dx, _state.Scribe.Position.Y + dy);
        var batch = new List<EventData> { EventFor(ch, MovePayload(turn, dx, dy)) };

        // Stairs: stepping onto them descends (and enters the next chapter, or reaches the final page).
        if (dest == page.Stairs)
        {
            AppendDescend(batch, turn, chapter);
            return batch;
        }

        // A locked door: stepping onto it with the held key unlocks and opens it (IsWalkable already proved the
        // key is held — the input/bot layers never route a keyless scribe onto a shut door).
        if (dest == page.Lock.DoorTile && !_state.Board.IsDoorOpen(page.Lock.Id))
        {
            batch.Add(EventFor(ch, new ScribeUnlocked(turn, page.Lock.Id)));
            batch.Add(EventFor(Streams.Object(chapter, Streams.DoorSuffix(page.Lock.Id)), new DoorOpened(turn, page.Lock.Id, ByEcho: false)));
            return batch;
        }

        // A pressure plate: stepping onto it presses it and latches its gate open (so a solo player can pass).
        foreach (var gate in page.Gates)
        {
            if (dest == gate.PlateTile && !_state.Board.IsPlatePressed(gate.Id))
            {
                batch.Add(EventFor(ch, new ScribePressed(turn, gate.Id)));
                batch.Add(EventFor(Streams.Object(chapter, Streams.PlateSuffix(gate.Id)), new PlatePressed(turn, gate.Id, ByEcho: false)));
                batch.Add(EventFor(Streams.Object(chapter, Streams.GateSuffix(gate.Id)), new GateMoved(turn, gate.Id, Open: true, ByEcho: false)));
                return batch;
            }
        }

        // The key, or an uncollected ink cache: stepping onto it takes it. Ink is collected at most once per
        // tile per chapter (InkTakenAt) — otherwise pacing back and forth over a cache would farm ink forever.
        if (dest == page.Lock.KeyTile && !_state.Scribe.HoldsKey(page.Lock.Id))
            batch.Add(EventFor(ch, new ScribeTook(turn, ItemKind.Key, page.Lock.Id, 0)));
        else if (page.Ink.Contains(dest) && !_state.Scribe.InkTakenAt(dest))
            batch.Add(EventFor(ch, new ScribeTook(turn, ItemKind.Ink, string.Empty, GameRules.InkPerCache)));

        return batch;
    }

    // The descend events (no leading move): seal the chapter, and either enter the next one or flip
    // FinalPageReached. For the final chapter the run is not over — the Archivist offers the ending (walk away,
    // or the Rite), which the next action commits. Called by a Step onto the stairs.
    private void AppendDescend(List<EventData> batch, int turn, int chapter)
    {
        var ch = Streams.Chapter(chapter);
        batch.Add(EventFor(ch, new ScribeDescended(turn, chapter)));
        batch.Add(EventFor(Streams.Run, new ChapterCompleted(chapter, turn)));

        if (chapter < GameRules.Chapters)
        {
            var next = chapter + 1;
            batch.Add(EventFor(Streams.Chapter(next), new ChapterBound(next, PageFor(next).ManifestHash)));
            batch.Add(EventFor(Streams.Run, new ChapterEntered(next, turn)));

            // The Rebinding beat: entering this chapter modernizes the written move shape to v2. Recorded here
            // so the fold flips ReboundActive; from the next move on, WriteSerializer/MovePayload use v2.
            if (next == GameRules.RebindingChapter)
                batch.Add(EventFor(Streams.Run, new EditionRebound(turn)));
        }
    }

    private void RunEchoPhase(int turn, EchoIntent intent, string? echoStream, long echoExpected)
    {
        if (intent.Kind == EchoIntentKind.Interact)
            RunEchoInteract(turn, intent, echoStream!, echoExpected);
        else
            AppendEchoClose(turn, intent);
    }

    private void RunEchoInteract(int turn, EchoIntent intent, string echoStream, long echoExpected)
    {
        var objectData = EchoObjectData(turn, intent, echoStream);
        try
        {
            // The only expected-version append in the game. If the player already moved this object stream this
            // turn, it throws — the snare.
            _state.Apply(_writer.Append(objectData, echoExpected));
        }
        catch (ConcurrencyException ex)
        {
            // The paradox: log the exception's own numbers (teach by logging), render as an ink-blot stall. The
            // cursor holds — the stall is folded from paradox.bloomed; the action replays after SnareStallTurns.
            ApplyAll(_writer.Append(EventFor(Streams.Echo, new ParadoxBloomed(turn, echoStream, echoExpected, ex.ActualStreamVersion), CloseKey(turn))));
            return;
        }

        AppendEchoClose(turn, intent);
    }

    // The Echo's close for a turn, shared by the live turn and crash recovery. Every close carries the turn's one
    // close key, so a turn holds exactly one close, structurally.
    private void AppendEchoClose(int turn, EchoIntent intent)
    {
        IEvent close = intent.Kind switch
        {
            // The paradox cursor is held: one frozen turn in the ink-blot. A distinct close event, because the
            // cursor does not advance (see EchoStalled/EchoProjection).
            EchoIntentKind.Stalled => new EchoStalled(turn),
            // You shredded the chapter it was replaying: one blind wander over your current floor. The cursor is
            // frozen (EchoLost does not advance it), so the Echo re-locks far behind when the spell ends.
            EchoIntentKind.Lost => new EchoLost(turn, intent.Chapter, intent.Target.X, intent.Target.Y),
            // A replayed move, an idle turn, or the close after a landed object touch.
            _ => new EchoActed(turn, intent.ReplayOfTurn, intent.Target.X, intent.Target.Y),
        };
        ApplyAll(_writer.Append(EventFor(Streams.Echo, close, CloseKey(turn))));
    }

    // One close key per turn ⇒ exactly one Echo close per turn, even across a crash and a resume.
    private static string CloseKey(int turn) => "t" + turn + ":echo";

    private EventData EchoObjectData(int turn, EchoIntent intent, string echoStream)
    {
        var objKey = "t" + turn + ":echo-obj";
        if (intent.ObjectSuffix.StartsWith(Streams.DoorPrefix, StringComparison.Ordinal))
            return EventFor(echoStream, new DoorOpened(turn, intent.ObjectSuffix[Streams.DoorPrefix.Length..], ByEcho: true), objKey);
        return EventFor(echoStream, new PlatePressed(turn, intent.ObjectSuffix[Streams.PlatePrefix.Length..], ByEcho: true), objKey);
    }

    // Either pursuer ends the run, the same way. One disjunction, one append: the two pursuers are tested in a
    // single condition feeding a single Append, so a turn where both stand on the player still records the run
    // ending exactly once, and the event names no pursuer, so the trace cannot depend on which one it was.
    private void CheckCatch(int turn)
    {
        if (IsOver)
            return;
        if (Caught(_state))
            ApplyAll(_writer.Append(EventFor(Streams.Run, new RunEnded(turn, RunOutcome.Caught))));
    }

    // Who has the player, as a pure function of the fold - a named seam rather than an inline condition, because
    // the rule is the behaviour and a test should be able to state it in three lines.
    //
    // The shadow's kill is rare. Both pursuers walk the player's own trail - the Echo 12 turns back, the shadow 14
    // to 24 - so a player moving toward either, or standing still, meets the Echo first. The shadow kills when the
    // Echo is held or lost: the second pursuer punishes neutralising the first. On every other turn it takes
    // tiles away, which the bot's avoidance ladder has to route around.
    internal static bool Caught(CampaignState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var here = state.Scribe.Position;
        return (state.Echo.HasAppeared && state.Echo.EchoChapter == state.Scribe.Chapter && state.Echo.EchoPosition == here)
            || state.Shadow == here;
    }

    // Destroy the payload keys of every stream a shredded chapter owns (its actions + its objects). On a real
    // store this makes those events read as tombstones forever; the ids come from the seed-derived map, never
    // from the about-to-be-erased payloads.
    private void PerformShred(int chapter)
    {
        // Purge every snapshot before destroying keys. A snapshot embeds the per-chapter history the shred erases
        // (the fold keeps it so the shred can subtract it), and the library stores a snapshot verbatim, outside the
        // key envelope, so the cleanup is the consumer's (ADR-0090). All of them, not only those past a watermark:
        // a shred is rare, and "delete them all" cannot be got subtly wrong. The callback also destroys the
        // snapshots' own key, which reaches a vault replica the purge cannot.
        _purgeSnapshots?.Invoke();

        if (_shredStream is null)
            return; // in-memory: the fold aggregate blinds the Echo without a real key-destroy

        foreach (var stream in ChapterStreamsOf(chapter))
            _shredStream(stream);
    }

    // The ending. Walk-away (or the Rite on a store that cannot revoke) leaves the book readable; the Rite on
    // a revocable store makes every copy — vault included — go dark. Fail-loud: a non-revocable store throws
    // and the ending adapts to walk-away, never a silent downgrade (the library rule, made diegetic).
    private void PerformEnding(int turn, PlayerVerb verb)
    {
        if (IsOver || !_state.FinalPageReached)
            return; // the Archivist offers the ending only at the final page

        if (verb == PlayerVerb.WalkAway || _revokeScope is null)
        {
            ApplyAll(_writer.Append(EventFor(Streams.Run, new RunEnded(turn, RunOutcome.WalkedAway))));
            return;
        }

        try
        {
            RevokeCampaign();
        }
        catch (RevocationNotSupportedException)
        {
            ApplyAll(_writer.Append(EventFor(Streams.Run, new RunEnded(turn, RunOutcome.WalkedAway))));
            return;
        }

        ApplyAll(_writer.Append(EventFor(Streams.Run, new RunEnded(turn, RunOutcome.Revoked))));
    }

    // Revoke every still-written chapter scope. Only escrowed (non-empty) streams have a key-encryption key to
    // destroy; the first revoke throws RevocationNotSupportedException if the provider can't, which the caller
    // turns into the adapted ending.
    private void RevokeCampaign()
    {
        // The Rite takes the snapshot cache with it. It destroys every chapter scope's key, and the snapshot blobs
        // are keyed separately, so without this a revoked campaign would leave a readable snapshot of itself in the
        // database and in the vault while the game said every copy had gone dark.
        _purgeSnapshots?.Invoke();

        for (var chapter = 1; chapter <= GameRules.Chapters; chapter++)
        {
            foreach (var stream in ChapterStreamsOf(chapter))
            {
                if (_log.StreamVersion(stream) <= 0)
                    continue;
                try
                {
                    _revokeScope!(stream);
                }
                catch (RevocationNotSupportedException e) when (e.Reason == RevocationUnavailableReason.ScopeNotEscrowed)
                {
                    // Already shredded (its key-encryption key is gone) — nothing left to revoke here. A
                    // ProviderNotRevocable failure is not swallowed: it propagates to become the adapted ending.
                }
            }
        }
    }

    // The streams a chapter owns: its own action stream + its door/plate/gate object streams. Ids come from the
    // seed-derived map, never from payloads that may be about to be erased.
    private IEnumerable<string> ChapterStreamsOf(int chapter)
    {
        var page = PageFor(chapter);
        yield return Streams.Chapter(chapter);
        yield return Streams.Object(chapter, Streams.DoorSuffix(page.Lock.Id));
        foreach (var g in page.Gates)
        {
            yield return Streams.Object(chapter, Streams.PlateSuffix(g.Id));
            yield return Streams.Object(chapter, Streams.GateSuffix(g.Id));
        }
    }

    // The move shape written this turn: v1 before the Rebinding, v2 (with facing derived from the delta) after
    // edition.rebound is folded. Old v1 chapters keep reading fine — the serializer upcasts them.
    private IEvent MovePayload(int turn, int dx, int dy) =>
        _state.ReboundActive ? new ScribeMovedV2(turn, dx, dy, Facing.FromDelta(dx, dy)) : new ScribeMovedV1(turn, dx, dy);

    // The lenses and the ink score each auto-unlocks at. Lowest threshold first, so the Habit Lens (the one with
    // a visible in-play effect — the Echo's forecast) lights early and teaches ink's purpose; the Cartographer's
    // retrospective atlas follows. Thresholds read the fold's aggregate ink, so a shred that forfeits ink can
    // never re-lock a lens (lens.purchased lives on the never-shredded run stream) — it only costs the score.
    private static readonly (string Lens, int Threshold)[] LensLadder =
    [
        (LensName.Habit, GameRules.HabitLensThreshold),
        (LensName.Cartographer, GameRules.CartographerLensThreshold),
    ];

    // Light any lens whose ink threshold the fold has now reached. Idempotent: an already-owned lens is skipped,
    // so this fires at most once per lens across the whole run (and never re-fires on replay — the events are
    // already in the log; a cold fold just re-reads them).
    private void MaybeUnlockLenses(int turn)
    {
        var ink = _state.Scribe.Ink;
        foreach (var (lens, threshold) in LensLadder)
        {
            if (ink >= threshold && !_state.Scribe.LensesPurchased.Contains(lens, StringComparer.Ordinal))
                ApplyAll(_writer.Append(EventFor(Streams.Run, new LensPurchased(lens, turn, InkSpent: 0))));
        }
    }

    // The ink a chapter's still-standing gains are worth (what shredding it forfeits). Recomputed from the fold.
    private int InkForfeitedBy(int chapter) => _state.Scribe.InkGrantedBy(chapter);

    private Page PageFor(int chapter) => _pages.For(chapter);

    private void ApplyAll(IReadOnlyList<EventEnvelope> envelopes)
    {
        foreach (var e in envelopes)
            _state.Apply(e);
    }

    private void ApplyAll(EventEnvelope envelope) => _state.Apply(envelope);

    // The envelope for one payload, written in the active edition and stamped with the run's correlation id.
    private EventData EventFor(string stream, IEvent payload, string? idempotencyKey = null) =>
        new()
        {
            StreamId = stream,
            Kind = WriteSerializer.KindOf(payload),
            Payload = WriteSerializer.SerializePayload(payload),
            // Stored with every event: 2 marks the Rebinding's move shape (scribe.moved.v2), 1 every other kind.
            // These numbers are on disk in every save, so they never change.
            SchemaVersion = payload is ScribeMovedV2 ? 2 : 1,
            CorrelationId = _runId,
            IdempotencyKey = idempotencyKey,
        };
}
