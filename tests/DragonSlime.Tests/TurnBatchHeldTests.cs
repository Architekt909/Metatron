using DragonSlime.Cli;
using DragonSlime.Composition;
using DragonSlime.Engine;
using DragonSlime.Events;
using DragonSlime.Projection;
using Metatron;
using Metatron.Projections;
using Metatron.Sqlite;
using Metatron.Testing;

namespace DragonSlime.Tests;

/*
  A game played on the encrypted SQLite store over a temp file, through CrashingWriter, which lets one chosen append
  reach the store and then throws SimulatedCrashException, as if the process died the moment that append returned. The
  session ends there; the store is closed; a fresh store over the same file is folded into a new GameProjection with
  Replayer.Rebuild. A probe run of the same seed on an in-memory log finds the turn to crash in and the log's last
  sequence before and after every engine call (the turn edges). A game that wrote a turn in several appends dies after
  the turn's first event and leaves half a turn; one that writes a turn in one append leaves the whole turn.
*/
public sealed class TurnBatchHeldTests
{
    // The seeds the probe searches, from 1 upward, for a turn of the kind a fact needs.
    private const ulong SeedSearchLimit = 200;

    [Fact]
    public void A_crash_inside_a_kill_turn_on_the_encrypted_store_reopens_a_save_with_no_half_turn()
    {
        var (seed, kill, turnEdges) = FirstCall(call => call.Has(GameEventKind.ScoreChanged));

        WithTempDatabase(db =>
        {
            PlayUntilTheCrash(db, seed, kill.Number).Should().BeTrue("seed {0}: the session dies in the kill turn", seed);

            using var store = StoreComposition.Open(db, new SystemClock(), new GuidIdGenerator());
            var reopened = new GameProjection();
            new Replayer(store).Rebuild(reopened);
            var stored = store.ReadFrom(0);

            stored.Count(e => e.Kind == GameEventKind.ScoreChanged).Should().Be(
                reopened.SlimesDefeated,
                "seed {0}: every slime the save holds as defeated has its score ({1})",
                seed,
                reopened.StateSnapshot());
            reopened.SlimeHp.Should().BePositive(
                "seed {0}: a slime hit to 0 HP in the save has its successor ({1})",
                seed,
                reopened.StateSnapshot());
            store.LastSequence.Should().Be(turnEdges[kill.Number + 1], "seed {0}: the save ends at the kill turn's end", seed);
        });
    }

    [Fact]
    public void A_crash_inside_a_lethal_turn_on_the_encrypted_store_reopens_and_replays_with_no_hero_alive_at_0_HP()
    {
        var (seed, lethal, turnEdges) = FirstCall(call => call.Has(GameEventKind.HeroDied));

        WithTempDatabase(db =>
        {
            PlayUntilTheCrash(db, seed, lethal.Number).Should().BeTrue("seed {0}: the session dies in the lethal turn", seed);

            using (var store = StoreComposition.Open(db, new SystemClock(), new GuidIdGenerator()))
            {
                store.LastSequence.Should().Be(turnEdges[lethal.Number + 1], "seed {0}: the save ends at the lethal turn's end", seed);

                var reopened = new GameProjection();
                new Replayer(store).Rebuild(reopened);
                var deathStored = store.ReadFrom(0).Any(e => e.Kind == GameEventKind.HeroDied);

                (reopened.Alive ? reopened.CurrentHp > 0 : deathStored).Should().BeTrue(
                    "seed {0}: the reopened hero is alive with HP left or dead with hero.died stored ({1})",
                    seed,
                    reopened.StateSnapshot());
            }

            IReadOnlyList<EventEnvelope> events;
            using (var store = StoreComposition.Open(db, new SystemClock(), new GuidIdGenerator()))
                events = store.ReadFrom(0);

            events.Should().NotBeEmpty();
            events[0].Kind.Should().Be(GameEventKind.GameStarted);
            var replay = new ReplayPlayer(events);
            for (var turn = 0; turn < replay.TurnCount; turn++)
            {
                var state = replay.StateAt(turn);
                (state.Alive && state.CurrentHp <= 0).Should().BeFalse(
                    "seed {0}: replay turn {1} shows no hero alive at 0 HP ({2})",
                    seed,
                    turn,
                    state.StateSnapshot());
                turnEdges.Should().Contain(state.Position, "seed {0}: replay turn {1} ends at a turn edge", seed, turn);
                replay.NarrationAt(turn).Should().NotBeEmpty("seed {0}: replay turn {1} has its battle log", seed, turn);
            }
        });
    }

    // Plays the seed's auto-played session on a store over the file and dies right after the first append of the given
    // engine call reaches the store. Closes the store and answers whether the session died there (false: it ended
    // first).
    private static bool PlayUntilTheCrash(string db, ulong seed, int crashCall)
    {
        using var store = StoreComposition.Open(db, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        var writer = new CrashingWriter(store);
        var session = new AutoSession(seed, writer);
        session.StepUntil(crashCall);
        writer.CrashAfterAppend(writer.Attempts + 1);

        try
        {
            while (!session.Engine.IsOver)
                session.Step();
        }
        catch (SimulatedCrashException)
        {
            // The simulated kill: the session ends right after the chosen append.
            return true;
        }

        return false;
    }

    private static void WithTempDatabase(Action<string> test)
    {
        var dir = Path.Combine(Path.GetTempPath(), "dragonslime-turnbatch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            test(Path.Combine(dir, "save.db"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // The first engine call that matches, in the auto-played sessions of seeds from 1 upward, with that session's turn
    // edges: at index 0 the empty log's 0, at index n + 1 the log's last sequence after engine call n.
    private static (ulong Seed, EngineCall Call, IReadOnlyList<long> TurnEdges) FirstCall(Func<EngineCall, bool> matches)
    {
        for (ulong seed = 1; seed <= SeedSearchLimit; seed++)
        {
            var log = new InMemoryEventLog(DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
            var session = new AutoSession(seed, log);
            var turnEdges = new List<long> { 0 };
            EngineCall? match = null;
            while (!session.Engine.IsOver)
            {
                session.Step();
                turnEdges.Add(log.LastSequence);
                var call = new EngineCall(session.Steps - 1, [.. session.Engine.LastTurnEvents]);
                if (match is null && matches(call))
                    match = call;
            }

            if (match is not null)
                return (seed, match, turnEdges);
        }

        throw new InvalidOperationException($"no auto-played session of seeds 1 to {SeedSearchLimit} has the turn");
    }

    // One engine call of a probe run: its 0-based number (Start is 0) and its LastTurnEvents.
    private sealed record EngineCall(int Number, IReadOnlyList<EventEnvelope> Reported)
    {
        internal bool Has(string kind) => Reported.Any(e => e.Kind == kind);
    }

    // An auto-played session on its own GameProjection, one engine call per Step.
    private sealed class AutoSession
    {
        private readonly AutoPlayer _autoPlayer;

        internal AutoSession(ulong seed, IEventWriter writer)
        {
            State = new GameProjection();
            Engine = new GameEngine(writer, State, new DeterministicRng(seed), DeterministicProfile.SessionId(seed), seed, "Auto");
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
    }

    // Passes every append on to the inner writer. After the chosen one returns from the inner writer, it throws
    // SimulatedCrashException, so the caller never sees that append's envelopes.
    private sealed class CrashingWriter(IEventWriter inner) : IEventWriter
    {
        private int _crashAttempt;

        // The appends tried on this writer so far.
        internal int Attempts { get; private set; }

        // Crashes after the append whose 1-based number, counting every append tried on this writer, is the one given.
        internal void CrashAfterAppend(int attempt) => _crashAttempt = attempt;

        public EventEnvelope Append(EventData data) => Attempt(() => inner.Append(data));

        public EventEnvelope Append(EventData data, long expectedStreamVersion) => Attempt(() => inner.Append(data, expectedStreamVersion));

        public IReadOnlyList<EventEnvelope> Append(IReadOnlyList<EventData> batch) => Attempt(() => inner.Append(batch));

        private T Attempt<T>(Func<T> append)
        {
            Attempts++;
            var stored = append();
            return Attempts == _crashAttempt ? throw new SimulatedCrashException() : stored;
        }
    }

    private sealed class SimulatedCrashException : Exception
    {
        public SimulatedCrashException()
            : base("simulated crash right after an append")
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
