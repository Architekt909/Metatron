using DragonSlime.Cli;
using DragonSlime.Composition;
using DragonSlime.Engine;
using DragonSlime.Events;
using DragonSlime.Projection;
using DragonSlime.Verification;
using Metatron;
using Metatron.Projections;
using Metatron.Testing;

namespace DragonSlime.Tests;

/*
  A turn is one engine call: Start() or PlayTurn(action). These facts drive the engine through RecordingWriter, which
  records every append it passes on to the log and refuses the append its test names with SimulatedCrashException,
  before the log sees it. Each crash fact finds its turn by a probe run of the same seed, then reopens the log into a
  new GameProjection with Replayer.Rebuild.
*/
public sealed class TurnBatchTests
{
    // The seeds a fact searches, from 1 upward, for a turn of the shape it needs.
    private const ulong SeedSearchLimit = 200;

    [Theory]
    [InlineData(1UL)]
    [InlineData(7UL)]
    [InlineData(42UL)]
    public void Every_engine_call_makes_one_batch_append_that_stores_exactly_its_LastTurnEvents(ulong seed)
    {
        var writer = new RecordingWriter(NewLog());
        var session = new AutoSession(seed, writer);

        while (!session.Engine.IsOver)
        {
            var callsBefore = writer.Calls.Count;
            session.Step();

            var calls = writer.Calls.Skip(callsBefore).ToList();
            calls.Should().ContainSingle("seed {0}, engine call {1} writes its whole turn in one append", seed, session.Steps);
            calls[0].Overload.Should().Be(AppendOverload.Batch, "seed {0}, engine call {1} appends through the batch overload", seed, session.Steps);
            calls[0].Stored.Should().Equal(
                session.Engine.LastTurnEvents,
                "seed {0}, engine call {1} reports exactly the envelopes its append stored",
                seed,
                session.Steps);
        }
    }

    [Theory]
    [InlineData(1UL)]
    [InlineData(7UL)]
    [InlineData(42UL)]
    public void The_append_that_stores_the_lethal_hero_died_also_stores_that_turns_slime_acted(ulong seed)
    {
        var writer = new RecordingWriter(NewLog());
        var session = new AutoSession(seed, writer);
        session.PlayToTheEnd();

        var death = writer.Calls.Where(c => c.Kinds.Contains(GameEventKind.HeroDied)).ToList();
        death.Should().ContainSingle("seed {0} ends in one death", seed);
        death[0].Kinds.Should().Contain(GameEventKind.SlimeActed, "seed {0}: the slime's blow and the death it causes are one append", seed);
    }

    [Theory]
    [InlineData(TurnShape.Start)]
    [InlineData(TurnShape.Attack)]
    [InlineData(TurnShape.Potion)]
    [InlineData(TurnShape.Kill)]
    [InlineData(TurnShape.KillAndLevelUp)]
    [InlineData(TurnShape.Lethal)]
    public void A_crash_on_the_last_append_of_a_turn_reopens_the_save_at_that_turns_start(string shape)
    {
        var (seed, target) = FirstCallOfShape(shape);
        var log = NewLog();
        var writer = new RecordingWriter(log);
        var session = new AutoSession(seed, writer);
        session.StepUntil(target.Number);
        writer.Calls.Should().HaveCount(target.AppendsBefore, "the crash run follows its probe run up to the chosen call");

        var atTurnStart = session.State.StateSnapshot();
        writer.RefuseAppend(target.AppendsBefore + target.Appends);
        session.Invoking(s => s.Step()).Should().Throw<SimulatedCrashException>();

        var reopened = ReopenAsPlayDoes(log);
        reopened.StateSnapshot().Should().Be(atTurnStart, "a crash inside the {0} turn on seed {1} leaves the save at that turn's start", shape, seed);
        if (shape == TurnShape.Lethal)
        {
            reopened.Alive.Should().BeTrue("seed {0}: the lethal turn is not in the save", seed);
            reopened.CurrentHp.Should().BePositive("seed {0}: the hero reopens with the HP it had before the lethal turn", seed);
        }
    }

    [Fact]
    public void A_crash_on_the_append_after_the_lethal_slime_acted_reopens_a_dead_hero_never_one_alive_at_0_HP()
    {
        var (seed, lethal) = FirstCallOfShape(TurnShape.Lethal);
        var log = NewLog();
        var writer = new RecordingWriter(log);
        var session = new AutoSession(seed, writer);
        session.StepUntil(lethal.Number);

        writer.RefuseTheAppendAfterOneCarrying(GameEventKind.SlimeActed);
        try
        {
            session.Step();
        }
        catch (SimulatedCrashException)
        {
            // The simulated kill: the session ends at the refused append.
        }

        var reopened = ReopenAsPlayDoes(log);
        reopened.Alive.Should().BeFalse(
            "seed {0}: the save that holds the lethal slime.acted holds the death too, so the hero never reopens alive at {1} HP",
            seed,
            reopened.CurrentHp);
    }

    [Fact]
    public void A_save_reopened_after_a_lethal_crash_resumes_and_plays_its_next_turn_from_HP_above_0()
    {
        var (seed, lethal) = FirstCallOfShape(TurnShape.Lethal);
        var log = NewLog();
        var writer = new RecordingWriter(log);
        var session = new AutoSession(seed, writer);
        session.StepUntil(lethal.Number);
        writer.RefuseAppend(lethal.AppendsBefore + lethal.Appends);
        session.Invoking(s => s.Step()).Should().Throw<SimulatedCrashException>();

        var reopened = ReopenAsPlayDoes(log);
        reopened.Alive.Should().BeTrue("seed {0}: play resumes a save whose hero is alive", seed);
        var engine = ResumeAsPlayDoes(log, reopened);
        engine.PlayTurn(HeroAction.Attack);

        engine.LastTurnEvents.Should().NotBeEmpty("seed {0}: the resumed engine plays a turn", seed);
        var atResumedTurnStart = new Replayer(log).RebuildEphemeral(() => new GameProjection(), engine.LastTurnEvents[0].Sequence - 1);
        atResumedTurnStart.CurrentHp.Should().BePositive(
            "seed {0}: the save holds the resumed turn's hero.acted after a state with HP left ({1})",
            seed,
            atResumedTurnStart.StateSnapshot());
    }

    [Theory]
    [InlineData(1UL)]
    [InlineData(7UL)]
    [InlineData(42UL)]
    public void Each_turns_events_name_the_previous_turns_last_event_as_cause_and_the_opening_names_none(ulong seed)
    {
        var log = NewLog();
        var session = new AutoSession(seed, log);
        string? previousTurnLastId = null;

        while (!session.Engine.IsOver)
        {
            var sequenceBefore = log.LastSequence;
            session.Step();

            var stored = log.ReadFrom(sequenceBefore);
            stored.Should().NotBeEmpty();
            stored.Select(e => e.CausationId).Should().OnlyContain(
                cause => cause == previousTurnLastId,
                "seed {0}, engine call {1}: every event of a turn names {2} as its cause",
                seed,
                session.Steps,
                previousTurnLastId ?? "no event");
            previousTurnLastId = stored[^1].Id;
        }
    }

    [Fact]
    public void After_ResumeFrom_every_event_of_the_next_turn_names_the_given_id_as_cause()
    {
        const ulong seed = 7;
        var probe = Probe(seed);
        var log = NewLog();
        var session = new AutoSession(seed, log);
        session.StepUntil(probe.Count / 2);

        var reopened = ReopenAsPlayDoes(log);
        var engine = ResumeAsPlayDoes(log, reopened);
        var resumedFrom = log.ReadLatest(1)[0].Id;
        var sequenceBefore = log.LastSequence;
        engine.PlayTurn(HeroAction.Attack);

        var stored = log.ReadFrom(sequenceBefore);
        stored.Should().NotBeEmpty();
        stored.Select(e => e.CausationId).Should().OnlyContain(
            cause => cause == resumedFrom,
            "every event of the first turn after ResumeFrom({0}) names {0} as its cause",
            resumedFrom);
    }

    [Fact]
    public void A_crash_on_a_kill_turns_last_append_leaves_State_at_the_turn_start_and_LastTurnEvents_empty()
    {
        var (seed, kill) = FirstCallOfShape(TurnShape.Kill);
        var writer = new RecordingWriter(NewLog());
        var session = new AutoSession(seed, writer);
        session.StepUntil(kill.Number);

        var atTurnStart = session.State.StateSnapshot();
        writer.RefuseAppend(kill.AppendsBefore + kill.Appends);
        session.Invoking(s => s.Step()).Should().Throw<SimulatedCrashException>();

        session.Engine.State.StateSnapshot().Should().Be(atTurnStart, "seed {0}: a refused kill turn leaves none of its events in State", seed);
        session.Engine.LastTurnEvents.Should().BeEmpty("seed {0}: a refused kill turn reports no stored events", seed);
    }

    [Theory]
    [InlineData(1UL)]
    [InlineData(7UL)]
    [InlineData(42UL)]
    public void After_every_engine_call_State_is_the_logs_fold_and_LastTurnEvents_the_logs_new_tail(ulong seed)
    {
        var log = NewLog();
        var session = new AutoSession(seed, log);

        while (!session.Engine.IsOver)
        {
            var sequenceBefore = log.LastSequence;
            session.Step();

            var all = log.ReadFrom(0);
            ReplayOracle.Fold(all, () => new GameProjection()).StateSnapshot().Should().Be(
                session.Engine.State.StateSnapshot(),
                "seed {0}, engine call {1}: State is the fold of the log",
                seed,
                session.Steps);
            session.Engine.LastTurnEvents.Should().Equal(
                log.ReadFrom(sequenceBefore),
                "seed {0}, engine call {1}: LastTurnEvents are the events this call stored",
                seed,
                session.Steps);
        }
    }

    [Fact]
    public void An_old_save_with_a_per_event_cause_chain_folds_replays_and_resumes_as_the_same_session()
    {
        const ulong seed = 7;
        var canonical = ReplayParity.CanonicalSession(seed, "Auto").Events;
        var oldSave = Reappend(canonical, keepStoredCauses: false);

        ReopenAsPlayDoes(oldSave).StateSnapshot().Should().Be(
            ReplayOracle.Fold(canonical, () => new GameProjection()).StateSnapshot(),
            "an old save folds to the state of the same session");

        var oldReplay = new ReplayPlayer(oldSave.ReadFrom(0));
        var replay = new ReplayPlayer(canonical);
        oldReplay.TurnCount.Should().Be(replay.TurnCount, "an old save replays as the same turns");
        for (var turn = 0; turn < replay.TurnCount; turn++)
        {
            oldReplay.StateAt(turn).StateSnapshot().Should().Be(replay.StateAt(turn).StateSnapshot(), "replay turn {0} shows the same state", turn);
            oldReplay.NarrationAt(turn).Should().Equal(replay.NarrationAt(turn), "replay turn {0} tells the same story", turn);
        }

        var turnStarts = canonical.Select((e, index) => (e, index)).Where(p => p.e.Kind == GameEventKind.HeroActed).Select(p => p.index).ToList();
        var midGame = canonical.Take(turnStarts[turnStarts.Count / 2]).ToList();
        var resumedOld = PlayResumedToTheEnd(Reappend(midGame, keepStoredCauses: false), seed);
        var resumedAsStored = PlayResumedToTheEnd(Reappend(midGame, keepStoredCauses: true), seed);
        resumedOld.Snapshot.Should().Be(resumedAsStored.Snapshot, "an old save resumes to the same end");
        resumedOld.Tail.Should().Equal(resumedAsStored.Tail, "an old save resumes into the same events");
    }

    [Fact]
    public void Each_slime_hit_is_dodged_exactly_when_its_draw_is_under_the_dodge_at_the_level_and_turns_since_level_up_the_turn_reads()
    {
        var mismatches = new List<string>();
        var decidedApartByTheTurnCount = 0;

        for (ulong seed = 1; seed <= SeedSearchLimit; seed++)
        {
            var draws = new DeterministicRng(seed);
            var folded = new GameProjection();
            var turnStartLevel = 0;
            var turnStartTurnsSinceLevelUp = 0;
            var turnStartTurnsAtNextAttack = 0;

            foreach (var e in ReplayParity.CanonicalSession(seed, "Auto").Events)
            {
                switch (e.Kind)
                {
                    case GameEventKind.SlimeSpawnedV2:
                        // The spawn's difficulty draw.
                        var drawn = GameRules.DrawDifficulty(draws);
                        var stored = GamePayloads.Read<SlimeSpawnedPayload>(e).Difficulty;
                        if (drawn != stored)
                            mismatches.Add($"seed {seed}, sequence {e.Sequence}: the rebuilt difficulty draw {drawn} disagrees with the stored {stored}");
                        break;

                    case GameEventKind.HeroActed:
                        turnStartLevel = folded.Level;
                        turnStartTurnsSinceLevelUp = folded.TurnsSinceLevelUp;
                        turnStartTurnsAtNextAttack = folded.TurnsSinceLevelUpAtNextAttack;
                        DrawHeroAction(draws, GamePayloads.Read<HeroActedPayload>(e));
                        break;

                    case GameEventKind.SlimeActed:
                        var slime = GamePayloads.Read<SlimeActedPayload>(e);
                        var hitDraw = draws.NextUnit();
                        if ((hitDraw < GameRules.SlimeHitChance(folded.SlimeLevel)) != slime.Hit)
                        {
                            mismatches.Add($"seed {seed}, sequence {e.Sequence}: the rebuilt hit draw {hitDraw} disagrees with hit={slime.Hit}");
                            break;
                        }

                        if (!slime.Hit)
                            break;

                        var dodgeDraw = draws.NextUnit();
                        var dodge = GameRules.EffectiveDodge(turnStartLevel, turnStartTurnsAtNextAttack);
                        if ((dodgeDraw < dodge) != slime.DodgedByHero)
                            mismatches.Add($"seed {seed}, sequence {e.Sequence}: dodge draw {dodgeDraw} against {dodge} disagrees with dodged={slime.DodgedByHero}");

                        if ((dodgeDraw < GameRules.EffectiveDodge(turnStartLevel, turnStartTurnsSinceLevelUp)) != (dodgeDraw < dodge))
                            decidedApartByTheTurnCount++;

                        if (!slime.DodgedByHero)
                            draws.NextUnit(); // the mitigation draw
                        break;
                }

                folded.Apply(e);
            }
        }

        mismatches.Should().BeEmpty("each spawn's difficulty is its rebuilt draw, and each dodge is decided by its draw against the dodge chance at the turn's level and turns since level-up plus one");
        decidedApartByTheTurnCount.Should().BePositive("some hit after a level-up has a draw that the turn count with and without the turn's own hero.acted decide apart");
    }

    [Fact]
    public void A_maxTurns_cap_kills_a_living_hero_on_turn_m_and_not_on_turn_m_minus_1()
    {
        var (seed, lethal) = FirstCallOfShape(TurnShape.Lethal);
        var cap = lethal.Number / 2;
        cap.Should().BeGreaterThan(1, "seed {0}: the cap leaves a turn before it", seed);
        var session = new AutoSession(seed, NewLog(), cap);
        session.Step();

        for (var turn = 1; turn < cap; turn++)
        {
            session.Step();
            session.Engine.LastTurnEvents.Should().NotContain(
                e => e.Kind == GameEventKind.HeroDied,
                "seed {0}, maxTurns {1}: turn {2} is before the cap",
                seed,
                cap,
                turn);
        }

        session.Step();
        session.Engine.LastTurnEvents.Count(e => e.Kind == GameEventKind.HeroDied).Should().Be(1, "seed {0}: turn {1} is the cap turn", seed, cap);
        session.Engine.IsOver.Should().BeTrue("seed {0}: the hero dies on the cap turn", seed);
    }

    [Fact]
    public void With_maxTurns_1_the_first_attack_of_seed_7_writes_its_kill_and_the_cap_death_in_one_batch_and_its_crash_reopens_at_the_start()
    {
        const ulong seed = 7;
        const int maxTurns = 1;
        var writer = new RecordingWriter(NewLog());
        var engine = new GameEngine(writer, new GameProjection(), new DeterministicRng(seed), DeterministicProfile.SessionId(seed), seed, "Auto", maxTurns);
        engine.Start();
        var appendsBefore = writer.Calls.Count;
        engine.PlayTurn(HeroAction.Attack);

        var turnAppends = writer.Calls.Skip(appendsBefore).ToList();
        turnAppends.Should().ContainSingle("the cap turn is one append");
        turnAppends[0].Kinds.Should().Contain(
            new[] { GameEventKind.HeroActed, GameEventKind.ScoreChanged, GameEventKind.SlimeSpawnedV2, GameEventKind.HeroDied },
            "the first attack kills the slime and the cap ends the game in the same batch");
        engine.IsOver.Should().BeTrue();

        var log = NewLog();
        var crashing = new RecordingWriter(log);
        var crashed = new GameEngine(crashing, new GameProjection(), new DeterministicRng(seed), DeterministicProfile.SessionId(seed), seed, "Auto", maxTurns);
        crashed.Start();
        var atTurnStart = crashed.State.StateSnapshot();
        crashing.RefuseAppend(appendsBefore + turnAppends.Count);
        crashed.Invoking(e => e.PlayTurn(HeroAction.Attack)).Should().Throw<SimulatedCrashException>();

        ReopenAsPlayDoes(log).StateSnapshot().Should().Be(atTurnStart, "a crash in the cap turn leaves the save at that turn's start");
    }

    [Fact]
    public void A_lethal_turn_that_is_also_the_cap_turn_writes_one_hero_died()
    {
        var (seed, lethal) = FirstCallOfShape(TurnShape.Lethal);
        var log = NewLog();
        var session = new AutoSession(seed, log, maxTurns: lethal.Number);
        session.PlayToTheEnd();

        session.Steps.Should().Be(lethal.Number + 1, "seed {0}: the game ends on its lethal turn", seed);
        session.Engine.LastTurnEvents.Select(e => e.Kind).Should().Contain(GameEventKind.SlimeActed, "seed {0}: the last turn is the lethal one", seed);
        log.ReadFrom(0).Count(e => e.Kind == GameEventKind.HeroDied).Should().Be(1, "seed {0}: the slime's blow and the cap on one turn make one death", seed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_maxTurns_below_1_is_refused(int maxTurns)
    {
        var log = NewLog();

        FluentActions.Invoking(() => new GameEngine(log, new GameProjection(), new DeterministicRng(7), DeterministicProfile.SessionId(7), 7, "Auto", maxTurns))
            .Should().ThrowExactly<ArgumentOutOfRangeException>()
            .WithParameterName(nameof(maxTurns));
        log.LastSequence.Should().Be(0);
    }

    [Theory]
    [InlineData(1UL)]
    [InlineData(7UL)]
    [InlineData(42UL)]
    public void Copy_equals_the_state_after_every_engine_call_and_a_fold_into_the_copy_leaves_the_state_unchanged(ulong seed)
    {
        var canonical = ReplayParity.CanonicalSession(seed, "Auto").Events;
        var session = new AutoSession(seed, NewLog());

        while (!session.Engine.IsOver)
        {
            session.Step();
            var state = session.Engine.State;
            var before = state.StateSnapshot();
            var copy = state.Copy();

            copy.Should().NotBeSameAs(state);
            copy.StateSnapshot().Should().Be(before, "seed {0}, engine call {1}: the copy equals the state", seed, session.Steps);

            if (state.Position < canonical.Count)
            {
                var next = canonical[(int)state.Position];
                copy.Apply(next);
                copy.StateSnapshot().Should().NotBe(before, "seed {0}, engine call {1}: the fold of {2} changes the copy", seed, session.Steps, next.Kind);
            }
            else
            {
                copy.Apply(canonical[^1]);
            }

            state.StateSnapshot().Should().Be(before, "seed {0}, engine call {1}: a fold into the copy leaves the state unchanged", seed, session.Steps);
        }
    }

    // The draws one hero.acted takes: the attack roll; for a crit, the gamble and, on success, the multiplier.
    private static void DrawHeroAction(DeterministicRng draws, HeroActedPayload acted)
    {
        if (acted.Action == HeroAction.Potion)
            return;

        draws.NextUnit();
        if (acted.Action != HeroAction.Crit)
            return;

        draws.NextUnit();
        if (acted.Crit)
            draws.NextUnit();
    }

    private static InMemoryEventLog NewLog() => new(DeterministicProfile.NewClock(), DeterministicProfile.NewIds());

    // A new projection, rebuilt from the whole log.
    private static GameProjection ReopenAsPlayDoes(IEventLog log)
    {
        var reopened = new GameProjection();
        new Replayer(log).Rebuild(reopened);
        return reopened;
    }

    // A new engine with the seed, stream and hero name of the log's game.started, resumed from the log's last event.
    private static GameEngine ResumeAsPlayDoes(InMemoryEventLog log, GameProjection reopened)
    {
        var first = log.ReadFrom(0, 1)[0];
        var started = GamePayloads.Read<GameStartedPayload>(first);
        var engine = new GameEngine(log, reopened, new DeterministicRng(started.Seed), first.StreamId, started.Seed, started.HeroName);
        engine.ResumeFrom(log.ReadLatest(1)[0].Id);
        return engine;
    }

    private static (string Snapshot, IReadOnlyList<(string Kind, string Payload)> Tail) PlayResumedToTheEnd(InMemoryEventLog log, ulong seed)
    {
        var sequenceBefore = log.LastSequence;
        var reopened = ReopenAsPlayDoes(log);
        var engine = ResumeAsPlayDoes(log, reopened);
        var autoPlayer = new AutoPlayer(new DeterministicRng(seed ^ GameConstants.PolicySeedSalt));
        while (!engine.IsOver)
            engine.PlayTurn(autoPlayer.Decide(reopened));

        return (reopened.StateSnapshot(), log.ReadFrom(sequenceBefore).Select(e => (e.Kind, e.Payload)).ToList());
    }

    // A new log holding the given events, appended one at a time. Each event keeps its stored cause, or, as in an old
    // save, names the event appended just before it.
    private static InMemoryEventLog Reappend(IEnumerable<EventEnvelope> events, bool keepStoredCauses)
    {
        var log = NewLog();
        EventEnvelope? previous = null;
        foreach (var e in events)
        {
            previous = log.Append(new EventData
            {
                StreamId = e.StreamId,
                Kind = e.Kind,
                Payload = e.Payload,
                SchemaVersion = e.SchemaVersion,
                CorrelationId = e.CorrelationId,
                CausationId = keepStoredCauses ? e.CausationId : previous?.Id,
            });
        }

        return log;
    }

    // The first engine call of the given shape in an auto-played session, searching seeds from 1 upward.
    private static (ulong Seed, EngineCall Call) FirstCallOfShape(string shape)
    {
        for (ulong seed = 1; seed <= SeedSearchLimit; seed++)
        {
            var match = Probe(seed).FirstOrDefault(call => call.IsShape(shape));
            if (match is not null)
                return (seed, match);
        }

        throw new InvalidOperationException($"no auto-played session of seeds 1 to {SeedSearchLimit} has a {shape} turn");
    }

    // A whole auto-played session, recording for each engine call its appends and the events it reported.
    private static IReadOnlyList<EngineCall> Probe(ulong seed)
    {
        var writer = new RecordingWriter(NewLog());
        var session = new AutoSession(seed, writer);
        var calls = new List<EngineCall>();
        while (!session.Engine.IsOver)
        {
            var appendsBefore = writer.Calls.Count;
            session.Step();
            calls.Add(new EngineCall(calls.Count, appendsBefore, writer.Calls.Count - appendsBefore, [.. session.Engine.LastTurnEvents]));
        }

        return calls;
    }

    // The turn shapes a crash fact can name.
    private static class TurnShape
    {
        internal const string Start = "start";
        internal const string Attack = "attack";
        internal const string Potion = "potion";
        internal const string Kill = "kill";
        internal const string KillAndLevelUp = "kill and level-up";
        internal const string Lethal = "lethal";
    }

    // One engine call of a probe run: its 0-based number (Start is 0), the appends made before it and by it, and its
    // LastTurnEvents.
    private sealed record EngineCall(int Number, int AppendsBefore, int Appends, IReadOnlyList<EventEnvelope> Reported)
    {
        internal bool IsShape(string shape) => shape switch
        {
            TurnShape.Start => Number == 0,
            TurnShape.Attack => Number > 0 && !Has(GameEventKind.ScoreChanged) && !Has(GameEventKind.HeroDied) && Action != HeroAction.Potion,
            TurnShape.Potion => Action == HeroAction.Potion && !Has(GameEventKind.HeroDied),
            TurnShape.Kill => Has(GameEventKind.ScoreChanged) && !Has(GameEventKind.HeroLeveled),
            TurnShape.KillAndLevelUp => Has(GameEventKind.HeroLeveled),
            TurnShape.Lethal => Has(GameEventKind.HeroDied),
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "not a turn shape"),
        };

        private HeroAction? Action =>
            Reported.FirstOrDefault(e => e.Kind == GameEventKind.HeroActed) is { } acted
                ? GamePayloads.Read<HeroActedPayload>(acted).Action
                : null;

        private bool Has(string kind) => Reported.Any(e => e.Kind == kind);
    }

    // An auto-played session on its own GameProjection, one engine call per Step.
    private sealed class AutoSession
    {
        private readonly AutoPlayer _autoPlayer;

        internal AutoSession(ulong seed, IEventWriter writer, int maxTurns = GameRules.MaxTurns)
        {
            State = new GameProjection();
            Engine = new GameEngine(writer, State, new DeterministicRng(seed), DeterministicProfile.SessionId(seed), seed, "Auto", maxTurns);
            _autoPlayer = new AutoPlayer(new DeterministicRng(seed ^ GameConstants.PolicySeedSalt));
        }

        internal GameProjection State { get; }

        internal GameEngine Engine { get; }

        // The engine calls begun so far.
        internal int Steps { get; private set; }

        // Start() on the first step, then PlayTurn with the auto-player's decision.
        internal void Step()
        {
            Steps++;
            if (Steps == 1)
                Engine.Start();
            else
                Engine.PlayTurn(_autoPlayer.Decide(State));
        }

        internal void StepUntil(int steps)
        {
            while (Steps < steps)
                Step();
        }

        internal void PlayToTheEnd()
        {
            while (!Engine.IsOver)
                Step();
        }
    }

    private enum AppendOverload
    {
        Single,
        SingleWithExpectedVersion,
        Batch,
    }

    // One append the writer passed on: its overload, the kinds it carried and the envelopes the log returned.
    private sealed record WriterCall(AppendOverload Overload, IReadOnlyList<string> Kinds, IReadOnlyList<EventEnvelope> Stored);

    // Passes every append on to the inner writer and records it, except the one append it is told to refuse: that one
    // throws SimulatedCrashException before the inner writer sees it.
    private sealed class RecordingWriter(IEventWriter inner) : IEventWriter
    {
        private readonly List<WriterCall> _calls = [];
        private int _attempts;
        private int _refusedAttempt;
        private string? _refuseAfterKind;

        internal IReadOnlyList<WriterCall> Calls => _calls;

        // Refuses the append whose 1-based number, counting every append tried on this writer, is the one given.
        internal void RefuseAppend(int attempt) => _refusedAttempt = attempt;

        // Refuses the append tried next after the first append that carries the given kind.
        internal void RefuseTheAppendAfterOneCarrying(string kind) => _refuseAfterKind = kind;

        public EventEnvelope Append(EventData data) => Record(AppendOverload.Single, [data], () => [inner.Append(data)])[0];

        public EventEnvelope Append(EventData data, long expectedStreamVersion) =>
            Record(AppendOverload.SingleWithExpectedVersion, [data], () => [inner.Append(data, expectedStreamVersion)])[0];

        public IReadOnlyList<EventEnvelope> Append(IReadOnlyList<EventData> batch) => Record(AppendOverload.Batch, batch, () => inner.Append(batch));

        private IReadOnlyList<EventEnvelope> Record(AppendOverload overload, IReadOnlyList<EventData> batch, Func<IReadOnlyList<EventEnvelope>> append)
        {
            _attempts++;
            if (_attempts == _refusedAttempt)
                throw new SimulatedCrashException();

            var stored = append();
            var kinds = batch.Select(d => d.Kind).ToList();
            _calls.Add(new WriterCall(overload, kinds, stored));
            if (_refuseAfterKind is not null && kinds.Contains(_refuseAfterKind))
            {
                _refusedAttempt = _attempts + 1;
                _refuseAfterKind = null;
            }

            return stored;
        }
    }

    private sealed class SimulatedCrashException : Exception
    {
        public SimulatedCrashException()
            : base("simulated crash at a refused append")
        {
        }

        public SimulatedCrashException(string message)
            : base(message)
        {
        }

        public SimulatedCrashException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }
}
