using InkAndEcho.Bookbinder;
using InkAndEcho.Cli;
using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Rendering;
using InkAndEcho.Verification;
using Metatron;
using Metatron.Testing;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Tests;

/*
  THE SECOND ECHO (ADR-0089).

  A shadow of the player from far further back, whose offset TIGHTENS as the book gets deeper: 24 turns on the first
  page, two fewer each descent, never below 14. It kills exactly like the Echo - one death rule, no new rules.

  WHAT THESE TESTS ARE REALLY GUARDING: that it stores NOTHING. The shadow is derived from the fold - where it stands
  at turn N is where the player stood at turn N minus the offset - so it has no cursor to hold, no events to write,
  nothing to recover after a crash and nothing to add to the compared snapshot. Several tests below exist to keep it
  that way, because the obvious design (a second recorder with its own stream) is the one a later change would drift
  towards, and it would drag the whole crash-recovery sweep and an object-stream collision with it.
*/
public sealed class SecondEchoTests
{
    [Fact]
    public void The_far_lag_tightens_by_two_a_chapter_and_floors_at_fourteen()
    {
        // The schedule, pinned exactly: 24, 22, 20, 18, 16, 14 across the six chapters, reaching the floor
        // on the last one. The clamps matter as much as the slope - a chapter number outside 1..6 cannot occur, and
        // silently producing a negative or a shrinking offset there would be a bug nobody would see.
        var schedule = Enumerable.Range(1, GameRules.Chapters).Select(GameRules.FarLag).ToList();

        schedule.Should().Equal([24, 22, 20, 18, 16, 14]);
        GameRules.FarLag(GameRules.Chapters).Should().Be(GameRules.FarLagFloor, "the floor is reached, not passed");
        GameRules.FarLag(99).Should().Be(GameRules.FarLagFloor, "and never crossed");
        GameRules.FarLag(0).Should().Be(GameRules.FarLagStart, "a chapter below one cannot occur and must not widen it");
        GameRules.FarLagStart.Should().Be(GameRules.Lag * 2,
            "it starts at twice the Echo's lag so the two pursuers are never the same threat");
    }

    [Fact]
    public void The_shadow_stands_where_the_player_stood()
    {
        // The whole mechanic, over a real recorded campaign: at every turn the shadow is either absent or standing
        // exactly on the tile the player occupied that many turns earlier. Nothing is stored, so this is the only
        // thing that could be wrong.
        //
        // Where the player stood is taken from the test's OWN record of the live position after every turn, not from
        // the position history the shadow itself reads: a history lookup on both sides would copy a wrong reading into
        // the expectation. The offset is the schedule the first test pins.
        var (state, engine, _) = Campaign(seed: 8);
        var stoodAt = new Dictionary<int, Point> { [state.Turn] = state.Scribe.Position };
        var seen = 0;
        var guard = 0;
        while (!engine.IsOver && guard++ < TestCampaign.TurnCeiling)
        {
            if (state.Shadow is { } shadow)
            {
                var reading = state.Turn - GameRules.FarLag(state.Scribe.Chapter);
                stoodAt.Should().ContainKey(reading, "turn {0} was played, so the player's tile then was recorded", reading);
                shadow.Should().Be(stoodAt[reading],
                    "at turn {0} the shadow must stand where the player stood at turn {1}", state.Turn, reading);
                seen++;
            }

            engine.PlayTurn(AutoScribe.Decide(state, engine.CurrentPage));
            stoodAt[state.Turn] = state.Scribe.Position;
        }

        seen.Should().BeGreaterThan(0, "this campaign runs well past the 24 turns the shadow needs to appear");
    }

    [Fact]
    public void A_shadow_older_than_the_book_is_not_a_threat()
    {
        // Before the book is 24 turns old there is nobody to be a shadow OF, and the honest answer is absence
        // rather than a tile at the entrance.
        var (state, engine, _) = Campaign(seed: 8);
        var guard = 0;
        while (state.Turn < GameRules.FarLag(1) && !engine.IsOver && guard++ < TestCampaign.TurnCeiling)
        {
            state.Shadow.Should().BeNull("at turn {0} the book is younger than the offset", state.Turn);
            engine.PlayTurn(AutoScribe.Decide(state, engine.CurrentPage));
        }

        state.Turn.Should().BeGreaterThanOrEqualTo(GameRules.FarLag(1));
    }

    [Fact]
    public void A_shadow_on_an_earlier_page_cannot_catch_you()
    {
        // The catch needs the same chapter, and the fold has no per-turn chapter map - so "is it on this page" is
        // answered by the turn this chapter was entered. Just after a descent the shadow is necessarily reading a
        // turn from the page above, and must report absence rather than a tile on THIS page's grid, which would be
        // a coordinate from another maze entirely.
        // Seed 7 descends; seed 8 is caught in chapter 1 and can never exercise this.
        var (state, engine, _) = Campaign(seed: 7);
        var guard = 0;
        while (state.Scribe.Chapter < 2 && !engine.IsOver && guard++ < TestCampaign.TurnCeiling)
            engine.PlayTurn(AutoScribe.Decide(state, engine.CurrentPage));

        state.Scribe.Chapter.Should().Be(2, "this seed descends");
        var justEntered = state.Scribe.ChapterEnteredTurn;
        (state.Turn - GameRules.FarLag(2)).Should().BeLessThan(justEntered,
            "the offset reaches back past the descent, which is the case under test");
        state.Shadow.Should().BeNull("a tile from the page above is not a threat on this one");
    }

    [Fact]
    public void A_shred_cannot_desynchronise_the_shadow()
    {
        // NOT "does a shred blind the shadow", by analogy with the Echo: that cannot arise. The shadow only ever reads
        // turns after the turn THIS chapter was entered, and only a FINISHED chapter can be shredded - so the shadow
        // never reads a torn-out page at all.
        //
        // That matters for a reason bigger than the shadow. A live fold keeps the position history it already
        // folded, while a COLD refold of a shredded log never folds those events at all - so anything reading a
        // shredded chapter's history would give two different answers on the two paths, and P1 fold parity (the
        // oracle this whole sample exists to demonstrate) would break. The shadow is safe from that by construction,
        // and this test is what keeps it so.
        var (state, engine, log) = Campaign(seed: 7);
        var guard = 0;
        while (state.Scribe.Chapter < 2 && !engine.IsOver && guard++ < TestCampaign.TurnCeiling)
            engine.PlayTurn(AutoScribe.Decide(state, engine.CurrentPage));

        engine.PlayTurn(PlayerAction.Shred(1));
        state.Scribe.ShreddedChapters.Should().Contain(1, "chapter 1 is now torn out");

        var checked_ = 0;
        while (!engine.IsOver && guard++ < TestCampaign.TurnCeiling)
        {
            var reading = state.Turn - GameRules.FarLag(state.Scribe.Chapter);
            if (state.Shadow is not null)
            {
                reading.Should().BeGreaterThan(state.Scribe.ChapterEnteredTurn,
                    "a present shadow never reads a turn from an earlier - and possibly torn out - page");
                checked_++;
            }

            engine.PlayTurn(AutoScribe.Decide(state, engine.CurrentPage));
        }

        checked_.Should().BeGreaterThan(0, "the run must have shown a shadow after the shred for this to mean anything");

        // AND THE PROPERTY A LIVE-VERSUS-COLD DISAGREEMENT WOULD BREAK. A refold of the SAME in-memory log still
        // carries chapter 1's payloads (PerformShred is a no-op without a real key store), so it would fold identical
        // history and could not see the defect. So this tombstones the shredded chapter's streams the way a real store
        // would, and compares the SHADOW turn by turn, because StateSnapshot() deliberately excludes it.
        var raw = log.ReadFrom(0).ToList();
        var tombstoned = ReplayParity.TombstoneTransform(raw);
        var cold = new CampaignState(EventRegistry.PostRebinding());
        var liveReplay = new CampaignState(EventRegistry.PostRebinding());
        var disagreements = new List<string>();
        for (var i = 0; i < raw.Count; i++)
        {
            liveReplay.Apply(raw[i]);
            cold.Apply(tombstoned[i]);
            // ISOLATE THE SHADOW'S DIVERGENCE FROM THE PLAYER'S OWN. Inside a torn-out chapter the cold fold does
            // not know where the PLAYER was either, so everything downstream differs and that is the erasure working
            // rather than a parity break. What must never differ is the shadow on a turn where the two folds agree
            // about the player, because that is a turn the catch can decide, and it is exactly what admitting the
            // entry turn would break.
            if (cold.Scribe.Chapter != liveReplay.Scribe.Chapter || cold.Scribe.Position != liveReplay.Scribe.Position)
                continue;
            if (cold.Shadow != liveReplay.Shadow)
                disagreements.Add(FormattableString.Invariant($"turn {liveReplay.Turn}"));
        }

        disagreements.Should().BeEmpty(
            "a live fold and a tombstoned cold fold must agree about the shadow on every turn of the page the player"
            + " is standing on - disagree on even one and the catch decides life differently on the two paths, which"
            + " is P1 fold parity broken");
    }

    [Fact]
    public void The_shadow_kills_the_same_way()
    {
        // ONE death rule: the ending never names which pursuer caught you, so a second one needs no new kind, no new
        // outcome string and no new rule.
        //
        // HOW THIS IS DRIVEN. The player must END a turn on the shadow's tile, so the test steps onto the tile the
        // shadow will occupy NEXT turn, and only when that tile is adjacent - a step is one tile, and chasing a shadow
        // across a maze means walking backward along your own trail, where the ECHO (12 turns back, against the
        // shadow's 14 to 24) always meets you first. Driving one seed finds the Echo's catch instead, and asserting
        // "one of the possible outcomes" would stay green with the shadow deleted from the catch, so this counts
        // shadow kills across many seeds.
        var killed = 0;
        foreach (var seed in Sweep.Seeds(1, 40))
        {
            var (state, engine, log) = Campaign(seed);
            var guard = 0;
            var shadowHadThem = false;
            while (!engine.IsOver && guard++ < TestCampaign.TurnCeiling)
            {
                var page = engine.CurrentPage;
                var next = state.Scribe.ShadowAt(state.Turn + 1);
                var step = next is { } target ? OneStepOnto(state.Scribe.Position, target, page) : null;
                engine.PlayTurn(step is { } d ? PlayerAction.Step(d.Dx, d.Dy) : AutoScribe.Decide(state, page));
                if (engine.IsOver)
                    shadowHadThem = state.Scribe.ShadowAt(state.Turn) == state.Scribe.Position;
            }

            log.ReadFrom(0)
                .Count(e => string.Equals(e.Kind, GameEventKind.RunEnded, StringComparison.Ordinal))
                .Should().Be(1, "seed {0}: an append-only log records the run ending exactly once", seed);
            if (!shadowHadThem)
                continue;

            state.Outcome.Should().Be(RunOutcome.Caught,
                "seed {0}: the shadow stood on the player, and that is a death by the SAME ending the Echo uses", seed);
            killed++;
        }

        killed.Should().BeGreaterThan(0,
            "at least one seed must have ended with the SHADOW on the player - otherwise this test never exercised"
            + " the second pursuer's half of the catch, and would pass with that half deleted");
    }

    // A one-tile step onto `target`, or null when it is not adjacent. Deliberately NOT a path: a step is one tile, and
    // pretending otherwise is how a test walks through a wall.
    private static (int Dx, int Dy)? OneStepOnto(Point from, Point target, Page page)
    {
        var dx = target.X - from.X;
        var dy = target.Y - from.Y;
        if (Math.Abs(dx) + Math.Abs(dy) != 1)
            return null;
        return page.Grid.IsFloor(target) ? (dx, dy) : null;
    }

    [Fact]
    public void Two_catchers_in_one_turn_still_end_the_run_once()
    {
        // The regression the early return exists for: a turn where BOTH pursuers stand on the player would otherwise
        // append run.ended twice. Asserted over every auto campaign that ends caught, because a double catch is a
        // coincidence nobody can engineer on demand - what CAN be asserted everywhere is that the count is one.
        foreach (var seed in (ulong[])[1, 8, 11])
        {
            var (state, engine, log) = Campaign(seed);
            var guard = 0;
            while (!engine.IsOver && guard++ < TestCampaign.TurnCeiling)
                engine.PlayTurn(AutoScribe.Decide(state, engine.CurrentPage));

            log.ReadFrom(0)
                .Count(e => string.Equals(e.Kind, GameEventKind.RunEnded, StringComparison.Ordinal))
                .Should().Be(1, "seed {0} must end exactly once", seed);
        }
    }

    [Fact]
    public void The_shadow_writes_nothing()
    {
        // THE LOAD-BEARING TEST OF THE WHOLE DESIGN. A shadow that stores nothing writes nothing, which is why it
        // costs no event kind, no stream, no idempotency key and no crash-recovery change. So a run's streams and
        // kinds are held to a CLOSED set: a stream or kind added for the shadow - under any name - fails here, and
        // so does any other addition, which is the point: a published kind is forever, so a new one should cost a
        // deliberate edit to this list.
        var (state, engine, log) = Campaign(seed: 8);
        var guard = 0;
        var sawShadow = false;
        while (!engine.IsOver && guard++ < TestCampaign.TurnCeiling)
        {
            engine.PlayTurn(AutoScribe.Decide(state, engine.CurrentPage));
            sawShadow |= state.Shadow is not null;
        }

        sawShadow.Should().BeTrue("the run must meet the shadow, or a run without one would prove nothing");

        // Every stream a run can write: the spine, the Echo, a chapter, and a chapter's door, plate or gate.
        var knownStream = new System.Text.RegularExpressions.Regex(
            $"^({Escape(Streams.Run)}|{Escape(Streams.Echo)}|ch[0-9]{{2}}"
            + $"(\\.({Escape(Streams.DoorPrefix)}|{Escape(Streams.PlatePrefix)}|{Escape(Streams.GatePrefix)})[^.]+)?)$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
        log.ReadFrom(0).Select(e => e.StreamId).Distinct().Should()
            .OnlyContain(stream => knownStream.IsMatch(stream),
                "the shadow is derived from the fold; it has no stream of its own");

        // Every kind the engine writes. echo.drifted is absent on purpose: it is read from older saves only.
        string[] knownKinds =
        [
            GameEventKind.RunStarted, GameEventKind.ChapterEntered, GameEventKind.ChapterCompleted,
            GameEventKind.ChapterShredded, GameEventKind.LensPurchased, GameEventKind.EditionRebound,
            GameEventKind.VaultRestored, GameEventKind.RunEnded, GameEventKind.ChapterBound, GameEventKind.ScribeMoved,
            GameEventKind.ScribeMovedV2, GameEventKind.ScribeUnlocked, GameEventKind.ScribeTook,
            GameEventKind.ScribePressed, GameEventKind.ScribeDescended, GameEventKind.DoorOpened,
            GameEventKind.PlatePressed, GameEventKind.GateMoved, GameEventKind.EchoActed, GameEventKind.EchoStalled,
            GameEventKind.EchoLost, GameEventKind.ParadoxBloomed,
        ];
        log.ReadFrom(0).Select(e => e.Kind).Distinct().Should().BeSubsetOf(knownKinds,
            "and no kind of its own - a published kind is forever, so minting one for derived state is a cost"
            + " that can never be taken back");
        state.StateSnapshot().Should().NotContain("shadow",
            "nor any state to compare: what decides its behaviour is already in the fold, and the death it causes"
            + " is an event the oracle already compares");

        static string Escape(string literal) => System.Text.RegularExpressions.Regex.Escape(literal);
    }

    [Fact]
    public void The_shadow_needs_no_history_of_its_own()
    {
        // The consequence that matters for an OLD save: because nothing accumulates, a state folded cold from a log
        // written BEFORE the shadow existed computes the same shadow as a run that played with it. A second recorder
        // could not say this - its cursor would fold to zero and park it on the first page forever.
        //
        // The old save is real: the committed seed-8 trace predates ADR-0089 and has not changed since (git log),
        // and the engine still writes it byte for byte (DeterminismWitnessTests). So the live run below and the
        // committed trace are the same log, and the shadow is compared at every turn the live run drew.
        var (live, engine, _) = Campaign(seed: 8);
        var liveShadow = new Dictionary<long, Point?>();
        var guard = 0;
        while (!engine.IsOver && guard++ < TestCampaign.TurnCeiling)
        {
            engine.PlayTurn(AutoScribe.Decide(live, engine.CurrentPage));
            liveShadow[live.Position] = live.Shadow;
        }

        var cold = new CampaignState(EventRegistry.PostRebinding());
        var compared = 0;
        var threats = 0;
        foreach (var e in CommittedTrace("inkandecho-seed-8.ndjson"))
        {
            cold.Apply(e);
            if (!liveShadow.TryGetValue(cold.Position, out var expected))
                continue;

            cold.Shadow.Should().Be(expected, "a cold fold of the old save and the live run must agree about the shadow"
                + " after event {0}", cold.Position);
            compared++;
            if (expected is not null)
                threats++;
        }

        compared.Should().Be(liveShadow.Count, "every turn the live run drew has its place in the committed trace");
        threats.Should().BePositive("the shadow must appear, or agreeing that there is none proves nothing");
    }

    [Fact]
    public void The_shadow_is_painted_in_the_dim_twin_of_the_echos_colour()
    {
        // The shadow is painted in the dim twin of the Echo's colour, and a colour nobody can see on the page is not a
        // signal. Read AT THE SHADOW'S TILE: the legend's last row paints exactly the same red E ("E far") on every
        // coloured frame, so a search of the whole frame would pass with the shadow never drawn on the map. Which
        // pursuer is drawn on top where they overlap is not claimed here, so the tile is read on a turn where the
        // shadow stands alone.
        var (state, engine, _) = Campaign(seed: 8);
        var guard = 0;
        while (!(state.Shadow is { } s && s != state.Echo.EchoPosition && s != state.Scribe.Position)
               && !engine.IsOver && guard++ < TestCampaign.TurnCeiling)
        {
            engine.PlayTurn(AutoScribe.Decide(state, engine.CurrentPage));
        }

        var shadow = state.Shadow ?? throw new InvalidOperationException("seed 8 never showed the shadow on a tile of its own");
        var row = Render(state, engine.CurrentPage, color: true).Split('\n')[shadow.Y];
        PaintedCells(row)[shadow.X].Should().Be(Ansi.Paint("E", AnsiColor.Red, true),
            "the shadow's tile is drawn in Red - the dim twin of the Echo's BrightRed, and the only reading of 'dim' a"
            + " kit with no faint attribute allows");
    }

    // A coloured row, split into one string per visible character: the SGR codes before it, the character, and the
    // reset that closes it, exactly as Ansi.Paint writes a painted glyph. The map is one character per tile, so cell x
    // of a map row is the tile at column x.
    private static List<string> PaintedCells(string row)
    {
        const char esc = (char)27;
        var reset = Ansi.Paint("x", AnsiColor.Red, true).Split('x')[1];
        var cells = new List<string>();
        var prefix = new System.Text.StringBuilder();
        for (var i = 0; i < row.Length; i++)
        {
            if (row[i] == esc)
            {
                var end = row.IndexOf('m', i);
                prefix.Append(row, i, end - i + 1);
                i = end;
                continue;
            }

            var cell = prefix.Append(row[i]).ToString();
            prefix.Clear();
            if (string.CompareOrdinal(row, i + 1, reset, 0, reset.Length) == 0)
            {
                cell += reset;
                i += reset.Length;
            }

            cells.Add(cell);
        }

        return cells;
    }

    [Fact]
    public void The_panel_says_there_are_two_without_taking_a_row()
    {
        var (state, engine, _) = Campaign(seed: 8);
        var guard = 0;
        while (state.Shadow is null && !engine.IsOver && guard++ < TestCampaign.TurnCeiling)
            engine.PlayTurn(AutoScribe.Decide(state, engine.CurrentPage));

        var panel = string.Join('\n', Hud.Panel(state, engine.CurrentPage, engine.CurrentPage.Grid.Height, color: false));
        panel.Should().Contain("x2", "the map shows where; the panel only has to say there are two");
        panel.Should().NotContain("..", "the trail glyph stays unique to the trail");
    }

    [Fact]
    public void Every_move_the_bot_makes_is_a_legal_one()
    {
        // NOT "every seed terminates": that cannot fail for the ladder's sake - the Echo catches a dithering or
        // wait-only bot within twelve turns, so the run ends anyway. Termination is pinned by the goldens and by
        // EndingsTests. What the ladder actually owns is that every decision it returns is a LEGAL move: one adjacent
        // floor tile, or a deliberate wait.
        foreach (var seed in (ulong[])[1, 2, 3, 6, 8, 11, 17])
        {
            var (state, engine, _) = Campaign(seed);
            var guard = 0;
            while (!engine.IsOver && guard++ < TestCampaign.TurnCeiling)
            {
                var page = engine.CurrentPage;
                var from = state.Scribe.Position;
                var action = AutoScribe.Decide(state, page);
                // ONLY a movement verb carries a DELTA. PlayerAction.Shred puts the CHAPTER NUMBER in Dx, so reading
                // every action as a step would take the shred of chapter 1 that seed 6 makes for a one-tile step east:
                // a field named Dx does not have to mean a delta.
                if (action.Verb is PlayerVerb.Step or PlayerVerb.Move)
                {
                    (Math.Abs(action.Dx) + Math.Abs(action.Dy)).Should().Be(1,
                        "seed {0} turn {1}: a step is exactly one tile", seed, state.Turn);
                    var to = new Point(from.X + action.Dx, from.Y + action.Dy);
                    PlayerInput.IsWalkable(state, page, to).Should().BeTrue(
                        "seed {0} turn {1}: the bot must not step into a wall, a shut gate or a door it holds no key for",
                        seed, state.Turn);
                }

                engine.PlayTurn(action);
            }
        }
    }

    [Fact]
    public void The_bot_steps_onto_the_shadow_only_when_no_route_to_its_objective_avoids_both_pursuers()
    {
        // The ladder's contract (AutoScribe): route to the objective around BOTH pursuers' next tiles; failing that,
        // around the nearer one; failing that, straight on, and be caught - the loss a human would face. So when the
        // bot ends a turn on the shadow's tile, no route to its objective avoided both pursuers that turn. The ladder is
        // about ROUTES, not neighbours: a side tile that leads nowhere near the objective is not a choice it weighs.
        //
        // Many seeds, because the shadow walks the player's path fourteen or more turns back, so its next tile is a
        // step away only when the player doubles back - which some campaigns never do.
        var dodges = 0;
        var failures = Sweep.FailuresOf(Sweep.Seeds(1, 40), seed => Interlocked.Add(ref dodges, CheckTheLadder(seed)));

        failures.Should().BeEmpty();

        // AND THE TEST MUST HAVE HAD SOMETHING TO CHECK. The assertion only fires on a turn where the bot stepped onto
        // the shadow, and a bot that ignored the shadow would pass on any run where it never happened to step there.
        // So the runs must have offered the shadow's next tile as an open step on some turn.
        dodges.Should().BeGreaterThan(0,
            "the shadow's next tile must have been an open neighbour at least once, or the check never ran");
    }

    // One campaign under the ladder check; returns how many turns offered the shadow's next tile as an open step.
    private static int CheckTheLadder(ulong seed)
    {
        var (state, engine, _) = Campaign(seed);
        var dodges = 0;
        var guard = 0;
        while (!engine.IsOver && guard++ < TestCampaign.TurnCeiling)
        {
            var page = engine.CurrentPage;
            var before = state.Scribe.Position;
            var floor = state.Scribe.Chapter;
            // The tile the shadow will occupy on the turn this move creates - the one the bot must dodge and the one
            // the catch will test. (state.Shadow is the tile it stands on now, which the next turn leaves behind.)
            var shadow = state.Scribe.ShadowAt(state.Turn + 1);
            var echoNext = state.Echo.HasAppeared && state.Echo.EchoChapter == state.Scribe.Chapter
                ? state.Scribe.PositionAt(state.Echo.NextReplayTurn)
                : null;
            var objective = Objective(page, state);
            var routeAvoidingBoth = shadow is not null && page.Grid
                .Reachable(before, p => Closed(page, state, p) || p == shadow || p == echoNext)
                .Contains(objective);
            if (shadow is { } next && Neighbours(before).Contains(next) && page.Grid.IsFloor(next) && !Closed(page, state, next))
                dodges++; // the shadow's next tile was a step the bot could take, so this turn tested the ladder

            engine.PlayTurn(AutoScribe.Decide(state, page));
            // Same floor only: a step onto the stairs lands on the next page's entry, whose coordinates can coincide with
            // the shadow's tile on the page just left.
            if (shadow is null || state.Scribe.Chapter != floor || state.Scribe.Position != shadow)
                continue;

            routeAvoidingBoth.Should().BeFalse(
                "seed {0} turn {1}: the bot stepped onto the shadow at ({2},{3}) although a route to ({4},{5}) avoided both pursuers",
                seed, state.Turn, shadow.Value.X, shadow.Value.Y, objective.X, objective.Y);
        }

        return dodges;
    }

    // The objective the puzzle enforces, in its order: the key, then each unopened gate's plate, then the stairs.
    private static Point Objective(Page page, CampaignState state)
    {
        if (!state.Scribe.HoldsKey(page.Lock.Id))
            return page.Lock.KeyTile;
        foreach (var gate in page.Gates)
        {
            if (!state.Board.IsGateOpen(gate.Id))
                return gate.PlateTile;
        }

        return page.Stairs;
    }

    private static IEnumerable<Point> Neighbours(Point p) =>
        [new(p.X + 1, p.Y), new(p.X - 1, p.Y), new(p.X, p.Y + 1), new(p.X, p.Y - 1)];

    // A barrier the player cannot pass yet - a shut gate, or a locked door with no key. Mirrors what the bot treats
    // as closed, so a fall-through to the last rung is not mistaken for a cheap death.
    private static bool Closed(Page page, CampaignState state, Point tile)
    {
        foreach (var gate in page.Gates)
        {
            if (tile == gate.GateTile && !state.Board.IsGateOpen(gate.Id))
                return true;
        }

        return tile == page.Lock.DoorTile
            && !state.Board.IsDoorOpen(page.Lock.Id)
            && !state.Scribe.HoldsKey(page.Lock.Id);
    }

    private static string Render(CampaignState state, Page page, bool color)
    {
        var writer = new StringWriter();
        PageRenderer.Render(writer, page, state, TerminalProfile.Resolve(noColorFlag: !color, quietFlag: false, outputRedirected: false, noColorEnv: false));
        return writer.ToString();
    }

    // A committed golden trace, one envelope per line (the trailing newline is not an event).
    private static IEnumerable<EventEnvelope> CommittedTrace(string name, [System.Runtime.CompilerServices.CallerFilePath] string here = "")
    {
        var directory = Path.GetDirectoryName(here)
            ?? throw new InvalidOperationException("No caller source path for SecondEchoTests.");
        var fixtures = Path.Combine(directory, "Golden", "_Fixtures");
        return File.ReadLines(Path.Combine(fixtures, name))
            .Where(line => line.Length > 0)
            .Select(line => System.Text.Json.JsonSerializer.Deserialize<EventEnvelope>(line)
                ?? throw new InvalidOperationException("a committed trace line did not deserialize"));
    }

    private static (CampaignState State, TurnEngine Engine, IEventLog Log) Campaign(ulong seed)
    {
        var campaign = TestCampaign.Start(seed);
        return (campaign.State, campaign.Engine, campaign.Log);
    }
}
