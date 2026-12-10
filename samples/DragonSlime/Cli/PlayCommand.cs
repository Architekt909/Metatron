using System.Globalization;
using System.Security.Cryptography;
using DragonSlime.Composition;
using DragonSlime.Engine;
using DragonSlime.Events;
using DragonSlime.Projection;
using DragonSlime.Rendering;
using Metatron;
using Metatron.Projections;
using Metatron.Sqlite;

namespace DragonSlime.Cli;

/*
  `play [db]` — the interactive battle, and the state-machine + save-system lessons in motion. Every turn
  appends events to a real encrypted SQLite log. There is no separate save file: relaunching folds the log
  back to the exact prior state (Replayer.Rebuild), and the death recap time-travels to the turn before the
  end (RebuildEphemeral). Quitting loses nothing — the log already holds it.

  Moves and waits read one key source (IKeySource): the console at a terminal, or Console.In one char at a time when
  stdin is redirected (so the loop is scriptable for tests). After a kill, the turn's beat (KillScreen) comes before
  the turn's frame, and waits for a key when the source can wait. A death draws the fatal turn once, then the recap;
  when the source can wait, N plays a new game in the next free save beside the launched one (SaveNames). Unknown keys
  are ignored.
*/
internal static class PlayCommand
{
    private const string DefaultHeroName = "Hero";
    private const string DefaultSavePath = "dragonslime.db";

    internal static int Run(CommandLine cmd) => Run(cmd, KeySources.ForConsole(), NewSeed);

    // Plays the launched save, then, for as long as a fallen hero's recap gets N, a new game in the next free save
    // beside it. keys gives every move and wait; newSeed gives each new game's seed.
    internal static int Run(CommandLine cmd, IKeySource keys, Func<ulong> newSeed)
    {
        ArgumentNullException.ThrowIfNull(cmd);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(newSeed);

        var rootPath = Path.GetFullPath(cmd.Positionals.Count > 0 ? cmd.Positionals[0] : DefaultSavePath);
        var askedName = cmd.Value("--name");
        var quiet = cmd.HasSwitch("--quiet");
        var settings = new PlaySettings(keys, newSeed, quiet, Color: !quiet && DragonSlimeCli.UseColor(cmd));

        var end = PlayOneGame(rootPath, GameStart.Launch, HeroNameFor(askedName), settings);
        while (end.FallenHeroName is { } fallen && !quiet && keys.CanWait)
        {
            Console.WriteLine(GameOverScreen.Prompt);
            keys.DropTypedAhead();
            if (GameOverScreen.ReadChoice(keys) == RecapChoice.Quit)
                break;

            end = PlayOneGame(SaveNames.ClaimNext(rootPath), GameStart.MustBeNew, HeroNameFor(askedName ?? fallen), settings);
        }

        return end.ExitCode;
    }

    // One game on the save at path, its store open only while it plays.
    private static GameEnd PlayOneGame(string path, GameStart start, string heroName, PlaySettings settings)
    {
        #region scenario-load-save
        using var store = StoreComposition.Open(path, new SystemClock(), new GuidIdGenerator());

        // Fold whatever is already in the log. Empty for a new game; the full prior state for a resume.
        var state = new GameProjection();
        new Replayer(store).Rebuild(state);
        #endregion

        GameEngine engine;
        FlavorBank flavor;

        // The turn the first frame's face reads: the engine's own turn for a new game, the save's last turn on a resume.
        IReadOnlyList<EventEnvelope>? resumedTurn = null;

        if (store.LastSequence == 0)
        {
            // New session: pick a one-off seed (interactive play isn't required to be seed-reproducible),
            // record it via game.started, and spawn the first slime.
            var seed = settings.NewSeed();
            engine = new GameEngine(store, state, new DeterministicRng(seed), Guid.NewGuid().ToString("N"), seed, heroName);
            flavor = new FlavorBank(new DeterministicRng(seed ^ GameConstants.FlavorSeedSalt));
            engine.Start();
        }
        else
        {
            if (start == GameStart.MustBeNew)
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"'{path}' already holds a game."));

            // Resume: rebuild the engine from the logged seed/identity and chain onto the last event.
            var first = store.ReadFrom(0, 1)[0];
            if (first.Kind != GameEventKind.GameStarted)
            {
                Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture, $"'{path}' is not a DragonSlime save."));
                return new GameEnd(ExitCodes.Failure, FallenHeroName: null);
            }

            var started = GamePayloads.Read<GameStartedPayload>(first);
            var last = store.ReadLatest(1)[0];
            engine = new GameEngine(store, state, new DeterministicRng(started.Seed), first.StreamId, started.Seed, started.HeroName);
            engine.ResumeFrom(last.Id);
            resumedTurn = ReplayPlayer.LastTurn(store.ReadFrom(0));
            flavor = new FlavorBank(new DeterministicRng(started.Seed ^ GameConstants.FlavorSeedSalt ^ (ulong)store.LastSequence));

            if (!state.Alive)
            {
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"This hero has already fallen (Lv {state.Level}, score {state.Score}). Replay it, or start a new game with play '{SaveNames.NameFor(path, SaveNames.FirstFree(path))}'."));
                if (SaveNames.Newest(path) is { } newest)
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"The highest-numbered save beside it: '{newest}'."));
                return new GameEnd(ExitCodes.Ok, FallenHeroName: null);
            }
        }

        var quiet = settings.Quiet;
        var keys = settings.Keys;
        var options = new RenderOptions(settings.Color, ClearScreen: !quiet && !Console.IsOutputRedirected);

        if (!quiet)
            DrawTurn(engine, state, TurnNarration.Tell(engine.LastTurnEvents, flavor), options, resumedTurn);

        while (!engine.IsOver)
        {
            var action = ReadAction(keys, state.Potions);
            if (action is null)
                break; // quit: the log already holds every turn so far

            var before = state.Copy();
            engine.PlayTurn(action.Value);
            if (quiet)
                continue;

            // The turn's one narration, shared by its beat and its frame. A kill's beat comes first, and waits for a key
            // when the source can wait.
            var story = TurnNarration.Tell(engine.LastTurnEvents, flavor);
            var endOfInput = false;
            if (KillScreen.BeatOf(before, engine.LastTurnEvents, story) is { } beat)
            {
                KillScreen.Render(Console.Out, beat, keys.CanWait ? KillScreen.WaitFooter : string.Empty, options);
                if (keys.CanWait)
                {
                    keys.DropTypedAhead();
                    endOfInput = keys.Next() is null;
                }
            }

            DrawTurn(engine, state, story, options);
            if (endOfInput)
                break;
        }

        if (!engine.IsOver)
        {
            if (!quiet)
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Saved to '{path}'. Run replay or relaunch play on it to continue."));
            return new GameEnd(ExitCodes.Ok, FallenHeroName: null);
        }

        if (!quiet)
        {
            PrintRecap(store, engine, state, ReplayPlayer.TurnsTaken(store.ReadFrom(0)));
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Saved to '{path}'."));
        }

        return new GameEnd(ExitCodes.Ok, state.HeroName);
    }

    // The hero's name as play logs and draws it: asked, else DefaultHeroName, sanitized and capped; an empty result is
    // DefaultHeroName.
    private static string HeroNameFor(string? asked)
    {
        var name = Ansi.Sanitize(asked ?? DefaultHeroName, GameConstants.MaxHeroNameLength);
        return string.IsNullOrEmpty(name) ? DefaultHeroName : name;
    }

    // A one-off, non-reproducible seed for a fresh interactive game (crypto RNG, not System.Random).
    private static ulong NewSeed() => BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(sizeof(ulong)));

    // The turn's frame. The fatal turn's footer is empty: no action is left. faceTurn, when given, is the turn the face
    // reads in place of the engine's last turn (a resumed game's first frame).
    private static void DrawTurn(
        GameEngine engine, GameProjection state, TurnStory story, RenderOptions options, IReadOnlyList<EventEnvelope>? faceTurn = null) =>
        TurnView.Render(
            Console.Out,
            state,
            story.Lines,
            SlimeFaces.For(faceTurn ?? engine.LastTurnEvents, state),
            engine.IsOver ? string.Empty : ActionFooter(state),
            options);

    // The action footer: the crit chance at the hero's level and the potions left.
    internal static string ActionFooter(GameProjection state)
    {
        var critPercent = (int)Math.Round(GameRules.CritChance(state.Level) * 100, MidpointRounding.AwayFromZero);
        return string.Create(CultureInfo.InvariantCulture, $"[A]ttack  [C]ritical strike {critPercent}%  [P]otion ({state.Potions})  [Q]uit");
    }

    // The recap under the fatal frame: the state one turn before the end (time-travel), then the fallen hero's numbers.
    private static void PrintRecap(IEventLog log, GameEngine engine, GameProjection state, int turnsTaken)
    {
        // Death recap via time-travel: the state at the start of the fatal turn.
        #region scenario-death-recap
        if (engine.LastTurnEvents.Count > 0)
        {
            var fatalTurnStart = engine.LastTurnEvents[0].Sequence;
            if (fatalTurnStart > 1)
            {
                var before = new Replayer(log).RebuildEphemeral(() => new GameProjection(), fatalTurnStart - 1);
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  one turn before the end: Lv {before.Level}, HP {before.CurrentHp}/{before.MaxHp}, score {before.Score}, facing slime Lv {before.SlimeLevel}."));
            }
        }
        #endregion

        Console.WriteLine("  " + GameOverScreen.RecapLine(state, turnsTaken));
    }

    // Read one move: the first key PlayerInput.Playable accepts; null on "no key" or a quit key. Unknown keys are ignored.
    private static HeroAction? ReadAction(IKeySource keys, int potions)
    {
        while (true)
        {
            var key = keys.Next();
            if (key is null || key.Value.IsQuit)
                return null;
            var action = PlayerInput.Playable(key.Value.Char, potions);
            if (action is not null)
                return action;
        }
    }

    // Whether a game may continue a log already in its save (the launched save) or must start one (N's new save).
    private enum GameStart
    {
        Launch,
        MustBeNew,
    }

    // How play reads keys, seeds each new game, and draws.
    private sealed record PlaySettings(IKeySource Keys, Func<ulong> NewSeed, bool Quiet, bool Color);

    // How a game ended: its exit code, and the fallen hero's name when the hero fell in it.
    private sealed record GameEnd(int ExitCode, string? FallenHeroName);
}
