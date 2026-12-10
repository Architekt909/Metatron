using System.Globalization;
using DragonSlime.Cli;
using DragonSlime.Composition;
using DragonSlime.Engine;
using DragonSlime.Events;
using DragonSlime.Projection;
using DragonSlime.Rendering;
using DragonSlime.Verification;
using FluentAssertions.Execution;
using Metatron;
using Metatron.Serialization;
using Metatron.Testing;
using static System.FormattableString;

namespace DragonSlime.Tests;

/*
  The screens between fights (#37155, #39877, #37492, #37480's dead face), round 1. These facts drive the CLI's play
  and replay verbs through DragonSlimeCli.Run, with Console.SetIn giving play its keys, over saves on the encrypted
  store in a temp folder. Each expected number is read from the stored log (its fold, a payload or ReplayPlayer's
  state before a turn) or from GameRules. The facts that only read a piped game played to its death share one, PipedGame.

  In the console collection: these facts swap Console.In, Console.Out and Console.Error.
*/
[Collection("console")]
public sealed class ScreensBetweenFightsTests(ScreensBetweenFightsTests.PipedGame piped) : IClassFixture<ScreensBetweenFightsTests.PipedGame>
{
    private const string SaveName = "save.db";

    // The save's file and its -wal and -shm files.
    private static readonly string[] SaveFiles = [SaveName, SaveName + "-wal", SaveName + "-shm"];
    private const string HeroName = "Hero";
    private const string SessionId = "ds-screens-between-fights";
    private const ulong Seed = 5;

    // The seeds the round 2 games take, in the order play asks for them: seeds whose game of attacks falls among the
    // soonest, so the facts that play to a death play few turns.
    private const ulong FirstSeed = 522;
    private const ulong SecondSeed = 869;
    private const ulong ThirdSeed = 1448;

    // The longest file name, in chars, of the file systems the suite runs on.
    private const int FileNameLimit = 255;

    // The most 'a' moves a piped game is given before its input ends.
    private const int MostAttacks = 5000;

    // FramesByTitle starts a frame at each row that holds this title.
    private const string TitleRow = "== Slime & Sequence ==";

    // These facts read a frame that holds this text as a frame of the fallen hero.
    private const string FallenHeroHp = "HP: 0/";

    // The attack key these facts look for in a fatal frame.
    private const string AttackKey = "[A]ttack";

    // Play prints GameOverScreen.RecapLine this far in.
    private const string RecapIndent = "  ";

    // The eye row of a killed slime's art on the kill screen, per difficulty.
    private static readonly Dictionary<SlimeDifficulty, string> DeadEyes = new()
    {
        [SlimeDifficulty.Easy] = "( x x )",
        [SlimeDifficulty.Normal] = "( x  x )",
        [SlimeDifficulty.Hard] = "(  x    x  )",
    };

    // The eye row of a slime's art with the Normal face, per difficulty.
    private static readonly Dictionary<SlimeDifficulty, string> RestingEyes = new()
    {
        [SlimeDifficulty.Easy] = "( . . )",
        [SlimeDifficulty.Normal] = "( .  . )",
        [SlimeDifficulty.Hard] = "(  .    .  )",
    };

    [Fact]
    public void A_piped_game_draws_the_first_kill_screen_with_the_killed_slimes_dead_eyes_before_the_frame_that_shows_the_next_slime()
    {
        var game = piped.Game;
        game.Exit.Should().Be(ExitCodes.Ok, "play ends cleanly ({0})", game.Error);

        var events = piped.Events;
        var turns = Turns(events);
        var firstKill = turns.FindIndex(IsKill);
        firstKill.Should().BePositive("a piped game of attacks kills a slime");

        var replay = new ReplayPlayer(events);
        var killed = replay.StateAt(firstKill - 1);
        var next = replay.StateAt(firstKill);
        var frames = FramesByTitle(Rows(game.Out));

        // Frames 0 to firstKill - 1 are the opening and the turns before the first kill; frame firstKill is its kill screen.
        frames.Count.Should().BeGreaterThan(firstKill + 1, "play draws the opening, a frame per turn and the kill screen");
        frames.Take(firstKill).Should().OnlyContain(f => !f.Any(IsDeadEyesRow), "no slime is dead before the first kill");
        frames[firstKill].Should().Contain(
            r => r.Trim() == DeadEyes[killed.SlimeDifficulty],
            "the frame after the opening and the {0} turn(s) before the first kill is its kill screen, with the dead eyes of a {1} slime",
            firstKill - 1,
            killed.SlimeDifficulty);
        frames[firstKill].Should().Contain(r => r.Trim() == Nameplate(killed), "the kill screen names the killed slime");
        frames[firstKill + 1].Should().Contain(r => r.Trim() == Nameplate(next), "the kill turn's own frame shows the next slime")
            .And.NotContain(r => IsDeadEyesRow(r), "the kill turn's own frame shows the next slime alive");
    }

    [Fact]
    public void The_first_kill_screen_of_a_piped_game_states_the_killed_slimes_level_the_score_the_kill_gave_and_its_KillXp()
    {
        var game = piped.Game;
        game.Exit.Should().Be(ExitCodes.Ok, "play ends cleanly ({0})", game.Error);

        var events = piped.Events;
        var turns = Turns(events);
        var firstKill = turns.FindIndex(IsKill);
        firstKill.Should().BePositive("a piped game of attacks kills a slime");

        var killed = new ReplayPlayer(events).StateAt(firstKill - 1);
        var delta = GamePayloads.Read<ScoreChangedPayload>(turns[firstKill].First(e => e.Kind == GameEventKind.ScoreChanged)).Delta;
        var xp = GameRules.KillXp(killed.SlimeLevel, killed.SlimeDifficulty);

        Rows(game.Out).Should().Contain(
            r => r.Contains(Invariant($"{Nameplate(killed)} defeated"), StringComparison.Ordinal)
                && r.Contains(Invariant($"+{delta} score"), StringComparison.Ordinal)
                && r.Contains(Invariant($"+{xp} XP"), StringComparison.Ordinal),
            "the first kill screen's defeat row names the {0}, the kill's score +{1} and its XP +{2}",
            Nameplate(killed),
            delta,
            xp);
    }

    [Fact]
    public void A_kill_screens_flavour_is_a_SlimeDefeated_line_and_on_a_plain_kill_it_is_the_kill_frames_own_line()
    {
        var game = piped.Game;
        game.Exit.Should().Be(ExitCodes.Ok, "play ends cleanly ({0})", game.Error);

        var turns = Turns(piped.Events);
        var kills = turns.Where(IsKill).ToList();
        var firstPlainKill = kills.FindIndex(t => !t.Any(e => e.Kind == GameEventKind.HeroLeveled));
        firstPlainKill.Should().BeGreaterThanOrEqualTo(0, "a piped game of attacks has a kill that levels nobody up");

        var frames = FramesByTitle(Rows(game.Out));
        var killScreens = Enumerable.Range(0, frames.Count).Where(i => frames[i].Any(IsDeadEyesRow)).ToList();
        killScreens.Should().HaveCount(kills.Count, "play draws one kill screen per stored kill");

        var killScreen = frames[killScreens[firstPlainKill]];
        var flavours = FlavorBank.LinesOf(FlavorCategory.SlimeDefeated)
            .Where(line => killScreen.Any(r => r.Contains(line, StringComparison.Ordinal)))
            .ToList();
        flavours.Should().ContainSingle("the kill screen shows one SlimeDefeated line");
        frames[killScreens[firstPlainKill] + 1].Should().Contain(
            r => r.Trim() == Invariant($"> {flavours[0]}"),
            "the plain kill's own frame shows the same SlimeDefeated line");
    }

    [Fact]
    public void A_piped_game_draws_its_fatal_turn_once_with_no_action_keys_then_a_GAME_OVER_recap_of_the_stored_score_felled_level_and_turns()
    {
        var game = piped.Game;
        game.Exit.Should().Be(ExitCodes.Ok, "play ends cleanly ({0})", game.Error);

        var events = piped.Events;
        events.Should().Contain(e => e.Kind == GameEventKind.HeroDied, "a piped game of attacks ends in a death");
        var final = ReplayOracle.Fold(events, () => new GameProjection());
        var turnsTaken = events.Count(e => e.Kind == GameEventKind.HeroActed);
        var rows = Rows(game.Out);
        var fatalFrames = FramesByTitle(rows).Where(f => f.Any(r => r.Contains(FallenHeroHp, StringComparison.Ordinal))).ToList();

        using (new AssertionScope())
        {
            fatalFrames.Should().ContainSingle("play draws the fatal turn once");
            fatalFrames.SelectMany(f => f).Should().NotContain(
                r => r.Contains(AttackKey, StringComparison.Ordinal), "the fatal frame offers no action keys");
            rows.Should().Contain(
                r => r.Contains("GAME OVER", StringComparison.Ordinal)
                    && HoldsNumber(r, "score", final.Score)
                    && HoldsNumber(r, "slimes felled", final.SlimesDefeated)
                    && HoldsNumber(r, "level", final.Level)
                    && HoldsNumber(r, "turns", turnsTaken),
                "the recap row holds the fold's score {0}, slimes felled {1}, level {2} and the {3} turns stored",
                final.Score,
                final.SlimesDefeated,
                final.Level,
                turnsTaken);
        }
    }

    [Fact]
    public void Piped_keys_aaq_store_one_hero_acted_per_a_and_exit_0()
    {
        const string Keys = "aaq";
        WithTempFolder(dir =>
        {
            var db = Path.Combine(dir, SaveName);
            var output = new StringWriter(CultureInfo.InvariantCulture);
            var (exit, error) = Run(output, new StringReader(Keys), "play", db, "--no-color");

            exit.Should().Be(ExitCodes.Ok, "play quits cleanly on q ({0})", error);
            StoredEvents(db).Count(e => e.Kind == GameEventKind.HeroActed).Should().Be(
                Keys.Count(c => c == 'a'), "each 'a' of the pipe is a move, the first one's kill included");
        });
    }

    [Fact]
    public void A_piped_death_followed_by_n_exits_0_and_leaves_only_the_one_save()
    {
        var game = piped.Game;

        game.Exit.Should().Be(ExitCodes.Ok, "a piped death ends play cleanly ({0})", game.Error);
        piped.Events.Should().Contain(e => e.Kind == GameEventKind.HeroDied, "the game ends in a death");
        Directory.GetFiles(piped.Folder).Select(Path.GetFileName).Should().OnlyContain(
            name => SaveFiles.Contains(name),
            "a pipe's 'n' after the death starts no new save beside '{0}'",
            SaveName);
    }

    [Fact]
    public void Piped_replay_of_a_plain_kill_and_a_level_up_kill_draws_each_kill_screen_before_its_turn_frame_at_its_height_with_one_footer_per_turn()
    {
        var save = PlainKillThenLevelUpKillSave();
        WithTempFolder(dir =>
        {
            var db = Path.Combine(dir, SaveName);
            WriteSave(db, save);
            var events = StoredEvents(db);
            var replay = new ReplayPlayer(events);
            replay.TurnCount.Should().Be(save.Count, "the crafted save is the opening and one batch per turn");

            var output = new StringWriter(CultureInfo.InvariantCulture);
            var (exit, error) = Run(output, new StringReader(string.Empty), "replay", db, "--no-color");
            exit.Should().Be(ExitCodes.Ok, "replay of the crafted save ends cleanly ({0})", error);

            var rows = Rows(output.ToString());
            var footers = Enumerable.Range(0, replay.TurnCount)
                .Select(turn => ReplayCommand.Footer(turn, replay.TurnCount, paused: false, ReplayController.DefaultIntervalMs))
                .ToList();
            rows.Count(r => footers.Contains(r.Trim())).Should().Be(replay.TurnCount, "replay prints one footer per turn");

            var chunks = ChunksByFooter(rows, footers);
            FramesByTitle(chunks[0]).Should().ContainSingle("the opening is one frame");
            for (var turn = 1; turn < replay.TurnCount; turn++)
            {
                var killed = replay.StateAt(turn - 1);
                var next = replay.StateAt(turn);
                var frames = FramesByTitle(chunks[turn]);
                frames.Should().HaveCount(2, "turn {0}'s kill is drawn as its kill screen, then its turn frame", turn);
                frames[0].Should().Contain(
                    r => r.Trim() == DeadEyes[killed.SlimeDifficulty], "turn {0}'s kill screen has a {1} slime's dead eyes", turn, killed.SlimeDifficulty);
                frames[0].Should().Contain(r => r.Trim() == Nameplate(killed), "turn {0}'s kill screen names the killed slime", turn);
                frames[1].Should().Contain(
                    r => r.Trim() == RestingEyes[next.SlimeDifficulty], "turn {0}'s frame shows the next {1} slime resting", turn, next.SlimeDifficulty);
                frames[1].Should().Contain(r => r.Trim() == Nameplate(next), "turn {0}'s frame names the next slime", turn)
                    .And.NotContain(r => IsDeadEyesRow(r), "turn {0}'s frame shows no dead slime", turn);
                frames[0].Should().HaveSameCount(frames[1], "turn {0}'s kill screen has the turn frame's rows", turn);
            }
        });
    }

    [Fact]
    public void Piped_replay_of_a_save_that_ends_on_a_kill_draws_that_kills_screen_before_the_last_turn_frame()
    {
        var save = SaveEndingOnAKill();
        WithTempFolder(dir =>
        {
            var db = Path.Combine(dir, SaveName);
            WriteSave(db, save);
            var events = StoredEvents(db);
            var replay = new ReplayPlayer(events);
            var last = replay.TurnCount - 1;
            Turns(events)[last].Should().Contain(e => e.Kind == GameEventKind.ScoreChanged, "the crafted save's last turn is a kill");

            var output = new StringWriter(CultureInfo.InvariantCulture);
            var (exit, error) = Run(output, new StringReader(string.Empty), "replay", db, "--no-color");
            exit.Should().Be(ExitCodes.Ok, "replay of the crafted save ends cleanly ({0})", error);

            var footers = Enumerable.Range(0, replay.TurnCount)
                .Select(turn => ReplayCommand.Footer(turn, replay.TurnCount, paused: false, ReplayController.DefaultIntervalMs))
                .ToList();
            var chunks = ChunksByFooter(Rows(output.ToString()), footers);
            chunks.Take(last).Should().OnlyContain(c => !c.Any(IsDeadEyesRow), "no slime dies before the last turn");

            var killed = replay.StateAt(last - 1);
            var frames = FramesByTitle(chunks[last]);
            frames.Should().HaveCount(2, "the last turn's kill is drawn as its kill screen, then its turn frame");
            frames[0].Should().Contain(r => r.Trim() == DeadEyes[killed.SlimeDifficulty], "the kill screen has a {0} slime's dead eyes", killed.SlimeDifficulty);
            frames[1].Should().NotContain(r => IsDeadEyesRow(r), "the last turn's frame shows the next slime");
        });
    }

    [Fact]
    public void A_piped_game_and_the_piped_replay_of_its_save_print_the_same_battle_log_rows()
    {
        var game = piped.Game;
        game.Exit.Should().Be(ExitCodes.Ok, "play ends cleanly ({0})", game.Error);
        piped.Events.Should().Contain(e => e.Kind == GameEventKind.HeroDied, "a piped game of attacks ends in a death");

        var output = new StringWriter(CultureInfo.InvariantCulture);
        var (exit, error) = Run(output, new StringReader(string.Empty), "replay", piped.Db, "--no-color");
        exit.Should().Be(ExitCodes.Ok, "replay of the played save ends cleanly ({0})", error);

        Rows(output.ToString()).Where(IsBattleLogRow).Should().Equal(
            Rows(game.Out).Where(IsBattleLogRow), "replay of a save prints the battle log rows its game printed, in order");
    }

    [Theory]
    [InlineData(1UL)]
    [InlineData(7UL)]
    [InlineData(42UL)]
    public void Each_old_v1_save_replays_piped_with_one_kill_screen_in_each_kill_turn_and_none_in_other_turns(ulong seed)
    {
        var events = ReplayOracle.FromTrace(GoldenFile.Read(Invariant($"v1-saves/dragonslime-seed-{seed}.ndjson")));
        WithTempFolder(dir =>
        {
            var db = Path.Combine(dir, SaveName);
            using (var store = StoreComposition.Open(db, DeterministicProfile.NewClock(), DeterministicProfile.NewIds()))
                store.Append(events.Select(AsAppended).ToList());

            var turns = Turns(events);
            var output = new StringWriter(CultureInfo.InvariantCulture);
            var (exit, error) = Run(output, new StringReader(string.Empty), "replay", db, "--no-color");
            exit.Should().Be(ExitCodes.Ok, "seed {0}: replay of the old save ends cleanly ({1})", seed, error);

            var footers = Enumerable.Range(0, turns.Count)
                .Select(turn => ReplayCommand.Footer(turn, turns.Count, paused: false, ReplayController.DefaultIntervalMs))
                .ToList();
            ChunksByFooter(Rows(output.ToString()), footers).Select(c => c.Count(IsDeadEyesRow)).Should().Equal(
                turns.Select(t => IsKill(t) ? 1 : 0),
                "seed {0}: each kill turn of the old save draws one kill screen, and no other turn draws one",
                seed);
        });
    }

    // ---- Round 2: the members the change adds. ----

    [Fact]
    public void A_waiting_source_is_told_to_drop_typed_ahead_keys_then_asked_for_one_key_between_the_first_kill_screen_and_the_next_slimes_frame()
    {
        WithTempFolder(dir =>
        {
            var root = Path.Combine(dir, SaveName);
            var output = new StringWriter(CultureInfo.InvariantCulture);
            var player = new ScriptedPlayer(output, canWait: true, [[Key('a'), Key(' '), null]]);
            var (exit, error) = PlayWith(output, player, SeedsFrom(FirstSeed), root);
            exit.Should().Be(ExitCodes.Ok, "play ends cleanly on end of input ({0})", error);

            var text = output.ToString();
            var titles = TitleOffsets(text);
            var rows = Rows(text);
            var frames = FramesByTitle(rows);
            var killScreen = frames.FindIndex(f => f.Any(IsDeadEyesRow));
            killScreen.Should().BePositive("the first move kills the first slime, and play draws its kill screen");
            frames.Count.Should().BeGreaterThan(killScreen + 1, "the kill turn's frame follows its kill screen");
            frames[killScreen].Should().Contain(r => r.Trim() == KillScreen.WaitFooter, "a kill screen that waits says so in its footer");

            player.Calls.Where(c => c.At > titles[killScreen] && c.At <= titles[killScreen + 1]).Select(c => c.Name).Should().Equal(
                [nameof(IKeySource.DropTypedAhead), nameof(IKeySource.Next)],
                "between drawing the kill screen and the next slime's frame, play drops typed-ahead keys once and reads one key");
        });
    }

    [Fact]
    public void N_at_the_recap_starts_a_game_with_the_next_seed_in_the_first_numbered_save_leaves_the_old_save_unchanged_and_Q_then_prints_its_full_path()
    {
        WithTempFolder(dir =>
        {
            var root = Path.Combine(dir, SaveName);
            var next = SaveNames.NameFor(root, SaveNames.FirstNumber);
            byte[]? oldSave = null;
            var output = new StringWriter(CultureInfo.InvariantCulture);
            var player = new ScriptedPlayer(output, canWait: true, [[], [Key('n'), Key('q')]])
            {
                OnPrompt = _ => oldSave = File.ReadAllBytes(root),
            };
            var (exit, error) = PlayWith(output, player, SeedsFrom(FirstSeed, SecondSeed), root);

            exit.Should().Be(ExitCodes.Ok, "Q in the new game ends play cleanly ({0})", error);
            oldSave.Should().NotBeNull("the first game ends in a death and its recap");
            File.Exists(next).Should().BeTrue("N plays the new game in '{0}', beside the old save", next);
            GamePayloads.Read<GameStartedPayload>(StoredEvents(next)[0]).Seed.Should().Be(SecondSeed, "the new game takes the second seed");
            GamePayloads.Read<GameStartedPayload>(StoredEvents(root)[0]).Seed.Should().Be(FirstSeed, "the old save keeps its own game");
            File.ReadAllBytes(root).Should().Equal(oldSave, "the new game writes nothing to the old save");
            Rows(output.ToString()).Should().Contain(
                r => r.Contains("Saved to", StringComparison.Ordinal) && r.Contains(Invariant($"'{next}'"), StringComparison.Ordinal),
                "Q in the new game names the new save by its full path");
        });
    }

    [Theory]
    [InlineData("q")]
    [InlineData("Escape")]
    [InlineData("x, a, then q")]
    [InlineData("no key")]
    public void A_recap_answered_with_a_quit_or_no_key_exits_0_with_no_new_save_and_ignores_other_keys_before_it(string answer)
    {
        List<KeyPress?> keys = answer switch
        {
            "q" => [Key('q')],
            "Escape" => [new KeyPress('\u001b', ConsoleKey.Escape)],
            "x, a, then q" => [Key('x'), Key('a'), Key('q')],
            _ => [],
        };
        WithTempFolder(dir =>
        {
            var root = Path.Combine(dir, SaveName);
            var output = new StringWriter(CultureInfo.InvariantCulture);
            var player = new ScriptedPlayer(output, canWait: true, keys.Count == 0 ? [[]] : [[], keys]);
            var (exit, error) = PlayWith(output, player, SeedsFrom(FirstSeed), root);

            exit.Should().Be(ExitCodes.Ok, "{0} at the recap ends play cleanly ({1})", answer, error);
            Directory.GetFileSystemEntries(dir).Select(Path.GetFileName).Where(n => !SaveFiles.Contains(n)).Should().ContainSingle(
                "{0} at the recap starts no new save: beside the save's files is only its key folder", answer);
            var prompt = output.ToString().IndexOf(GameOverScreen.Prompt, StringComparison.Ordinal);
            prompt.Should().BeGreaterThanOrEqualTo(0, "the game ends in a death, and a waiting source sees the recap's prompt");
            player.Calls.Count(c => c.Name == nameof(IKeySource.Next) && c.At > prompt).Should().Be(
                Math.Max(1, keys.Count), "the recap reads each key up to the quit, or the one read that finds no key");
        });
    }

    [Fact]
    public void No_key_at_a_kill_screen_ends_play_with_exit_0_after_the_one_move()
    {
        List<KeyPress?> keys = [Key('a'), null];
        WithTempFolder(dir =>
        {
            var root = Path.Combine(dir, SaveName);
            var output = new StringWriter(CultureInfo.InvariantCulture);
            var player = new ScriptedPlayer(output, canWait: true, [keys]);
            var (exit, error) = PlayWith(output, player, SeedsFrom(FirstSeed), root);

            exit.Should().Be(ExitCodes.Ok, "no key at the kill screen ends play cleanly ({0})", error);
            StoredEvents(root).Count(e => e.Kind == GameEventKind.HeroActed).Should().Be(
                keys.Count(k => k is not null), "the one move is stored and no other");
            player.Calls.Count(c => c.Name == nameof(IKeySource.Next)).Should().Be(keys.Count, "play reads no key after the one that finds none");
        });
    }

    [Fact]
    public void Quiet_play_with_a_waiting_source_reads_a_key_only_for_each_move_and_never_drops_typed_ahead_keys()
    {
        WithTempFolder(dir =>
        {
            var root = Path.Combine(dir, SaveName);
            var output = new StringWriter(CultureInfo.InvariantCulture);
            var player = new ScriptedPlayer(output, canWait: true, [[]]);
            var (exit, error) = PlayWith(output, player, SeedsFrom(FirstSeed), root, "--quiet");

            exit.Should().Be(ExitCodes.Ok, "quiet play ends cleanly at the death ({0})", error);
            var events = StoredEvents(root);
            events.Should().Contain(e => e.Kind == GameEventKind.HeroDied, "the game ends in a death");
            player.Calls.Should().OnlyContain(c => c.Name == nameof(IKeySource.Next), "--quiet never waits");
            player.Calls.Should().HaveCount(events.Count(e => e.Kind == GameEventKind.HeroActed), "each key read is a stored move");
        });
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("-wal", false)]
    [InlineData("-shm", false)]
    [InlineData("", true)]
    public void ClaimNext_skips_a_first_name_whose_save_wal_shm_or_folder_exists_claims_two_names_in_two_calls_and_Newest_gives_the_highest(
        string suffix, bool folder)
    {
        WithTempFolder(dir =>
        {
            var root = Path.Combine(dir, SaveName);
            var taken = SaveNames.NameFor(root, SaveNames.FirstNumber) + suffix;
            if (folder)
                Directory.CreateDirectory(taken);
            else
                File.WriteAllBytes(taken, []);

            var first = SaveNames.ClaimNext(root);
            var second = SaveNames.ClaimNext(root);

            first.Should().Be(SaveNames.NameFor(root, SaveNames.FirstNumber + 1), "'{0}' takes the first name", taken);
            second.Should().Be(SaveNames.NameFor(root, SaveNames.FirstNumber + 2), "the second call claims the name after the first call's");
            new FileInfo(first).Length.Should().Be(0, "a claim is an empty file");
            new FileInfo(second).Length.Should().Be(0, "a claim is an empty file");
            SaveNames.Newest(root).Should().Be(second, "the second claim has the highest number");
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_relaunched_fallen_save_names_the_highest_numbered_save_beside_it(bool quiet)
    {
        WithTempFolder(dir =>
        {
            var root = Path.Combine(dir, SaveName);
            WriteSave(root, FallenSave());
            SaveNames.ClaimNext(root);
            var highest = SaveNames.ClaimNext(root);

            var relaunch = new StringWriter(CultureInfo.InvariantCulture);
            string[] flags = quiet ? ["--quiet"] : [];
            var (relaunchExit, relaunchError) = PlayWith(relaunch, new ScriptedPlayer(relaunch, canWait: true, [[null]]), SeedsFrom(), root, flags);

            relaunchExit.Should().Be(ExitCodes.Ok, "a relaunch of a fallen save ends cleanly ({0})", relaunchError);
            Rows(relaunch.ToString()).Should().Contain(
                r => r.Contains("highest-numbered", StringComparison.Ordinal) && r.Contains(Invariant($"'{highest}'"), StringComparison.Ordinal),
                "the relaunch names '{0}', the highest-numbered save beside the fallen one", highest);
        });
    }

    [Fact]
    public void The_Dead_face_draws_x_eyes_on_each_difficulty_no_mouth_on_a_Dribble_and_a_doubled_mouth_on_a_Brute()
    {
        foreach (var difficulty in DeadEyes.Keys)
        {
            SlimeArt.Render(difficulty, SlimeFace.Dead).Lines.Select(l => l.Trim()).Should().Contain(
                DeadEyes[difficulty], "a dead {0} slime has x eyes", difficulty);
        }

        SlimeArt.Render(SlimeDifficulty.Easy, SlimeFace.Dead).Lines.Should().NotContain(
            l => l.Contains('_', StringComparison.Ordinal), "a Dribble has no mouth");
        SlimeArt.Render(SlimeDifficulty.Normal, SlimeFace.Dead).Lines.Select(l => l.Trim()).Should().Contain("(  _   )", "a dead Slime's mouth is _");
        SlimeArt.Render(SlimeDifficulty.Hard, SlimeFace.Dead).Lines.Select(l => l.Trim()).Should().Contain("(    __    )", "a dead Brute's mouth is __");
    }

    [Theory]
    [InlineData(1UL)]
    [InlineData(7UL)]
    [InlineData(42UL)]
    public void Tell_gives_Builds_lines_and_keeps_the_SlimeDefeated_line_a_level_up_kill_drew(ulong seed)
    {
        var turns = Turns(ReplayParity.CanonicalSession(seed, HeroName).Events);
        var told = new FlavorBank(new DeterministicRng(seed ^ GameConstants.FlavorSeedSalt));
        var built = new FlavorBank(new DeterministicRng(seed ^ GameConstants.FlavorSeedSalt));
        var levelUpKills = 0;

        foreach (var turn in turns)
        {
            var story = TurnNarration.Tell(turn, told);
            story.Lines.Should().Equal(TurnNarration.Build(turn, built), "seed {0}: Tell's lines are Build's, draw for draw", seed);
            if (!IsKill(turn))
            {
                story.DefeatFlavor.Should().BeNull("seed {0}: a turn with no kill draws no SlimeDefeated line", seed);
                continue;
            }

            story.DefeatFlavor.Should().BeOneOf(FlavorBank.LinesOf(FlavorCategory.SlimeDefeated), "seed {0}: a kill draws a SlimeDefeated line", seed);
            if (turn.Any(e => e.Kind == GameEventKind.HeroLeveled))
            {
                levelUpKills++;
                story.Lines.Should().NotContain(
                    l => l.Outcome == story.DefeatFlavor, "seed {0}: a level-up kill's lines show the level-up in the SlimeDefeated line's place", seed);
            }
        }

        levelUpKills.Should().BePositive("seed {0}'s session has a kill that levels the hero up", seed);
    }

    [Fact]
    public void BeatOf_a_level_up_kill_holds_the_new_level_and_score_the_killed_slime_at_0_HP_with_its_level_and_difficulty_and_none_without_a_kill()
    {
        var log = new InMemoryEventLog(DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        foreach (var turn in PlainKillThenLevelUpKillSave())
            log.Append(turn.Select(AsData).ToList());
        var events = log.ReadFrom(0);
        var turns = Turns(events);
        var levelUp = turns[^1];
        var before = ReplayOracle.Fold(turns.Take(turns.Count - 1).SelectMany(t => t), () => new GameProjection());
        var after = ReplayOracle.Fold(events, () => new GameProjection());
        var story = TurnNarration.Tell(levelUp, new FlavorBank(new DeterministicRng(Seed)));

        var beat = KillScreen.BeatOf(before, levelUp, story);

        beat.Should().NotBeNull("the turn kills a slime");
        beat!.DeadState.Level.Should().Be(after.Level, "the beat's hero has the level the kill reached");
        beat.DeadState.Level.Should().BeGreaterThan(before.Level, "the setup's kill levels the hero up");
        beat.DeadState.Score.Should().Be(after.Score, "the beat's score holds the kill's");
        beat.DeadState.SlimeHp.Should().Be(0, "the killed slime is at 0 HP");
        beat.DeadState.SlimeLevel.Should().Be(before.SlimeLevel, "the beat's slime is the killed one, not the spawn");
        beat.DeadState.SlimeDifficulty.Should().Be(before.SlimeDifficulty, "the beat's slime is the killed one, not the spawn");
        beat.ScoreGained.Should().Be(GamePayloads.Read<ScoreChangedPayload>(levelUp.First(e => e.Kind == GameEventKind.ScoreChanged)).Delta);
        beat.XpGained.Should().Be(GameRules.KillXp(before.SlimeLevel, before.SlimeDifficulty));
        beat.DefeatFlavor.Should().Be(story.DefeatFlavor, "the beat shows the SlimeDefeated line the turn drew");

        KillScreen.BeatOf(before, [], story).Should().BeNull("a turn with no events has no beat");
        KillScreen.BeatOf(new GameProjection(), turns[0], story).Should().BeNull("a turn with no kill has no beat");
    }

    [Fact]
    public void Two_deaths_each_answered_with_N_play_their_games_in_the_first_and_second_numbered_saves()
    {
        WithTempFolder(dir =>
        {
            var root = Path.Combine(dir, SaveName);
            var output = new StringWriter(CultureInfo.InvariantCulture);
            var player = new ScriptedPlayer(output, canWait: true, [[], [Key('n')], [Key('n')], [Key('q')]]);
            var (exit, error) = PlayWith(output, player, SeedsFrom(FirstSeed, SecondSeed, ThirdSeed), root);

            exit.Should().Be(ExitCodes.Ok, "Q at the third recap ends play cleanly ({0})", error);
            foreach (var n in new[] { SaveNames.FirstNumber, SaveNames.FirstNumber + 1 })
            {
                var save = SaveNames.NameFor(root, n);
                File.Exists(save).Should().BeTrue("N plays a game in '{0}'", save);
                StoredEvents(save).Should().Contain(e => e.Kind == GameEventKind.HeroDied, "the game in '{0}' ends in a death", save);
            }

            File.Exists(SaveNames.NameFor(root, SaveNames.FirstNumber + 2)).Should().BeFalse("Q at the third recap starts no game");
        });
    }

    [Theory]
    [InlineData("Aria")]
    [InlineData("Ar\u001b[31mia")]
    public void N_without_a_name_starts_the_new_game_with_the_fallen_heros_name_cleaned(string savedName)
    {
        var cleaned = Ansi.Sanitize(savedName, GameConstants.MaxHeroNameLength);
        WithTempFolder(dir =>
        {
            var root = Path.Combine(dir, SaveName);
            // The save's slime is at DeadlyLevel, so one landed blow fells the starting hero and the resumed game ends soon.
            var deadly = DeadlyLevel();
            WriteSave(root, [[new GameStartedPayload(Seed, savedName), new SlimeSpawnedPayload(deadly, GameRules.SlimeMaxHp(deadly, SlimeDifficulty.Hard), SlimeDifficulty.Hard)]]);
            var output = new StringWriter(CultureInfo.InvariantCulture);
            var player = new ScriptedPlayer(output, canWait: true, [[], [Key('n'), Key('q')]]);
            var (exit, error) = PlayWith(output, player, SeedsFrom(SecondSeed), root);

            exit.Should().Be(ExitCodes.Ok, "Q in the new game ends play cleanly ({0})", error);
            var next = SaveNames.NameFor(root, SaveNames.FirstNumber);
            File.Exists(next).Should().BeTrue("the resumed game ends in a death, and N at its recap plays the new game in '{0}'", next);
            GamePayloads.Read<GameStartedPayload>(StoredEvents(next)[0]).HeroName.Should().Be(
                cleaned, "the new game takes the fallen hero's name '{0}' as Ansi.Sanitize cleans it", savedName);
        });
    }

    [Fact]
    public void Every_kill_screen_and_recap_row_fits_the_screens_columns_at_the_widest_numbers_a_hero_reaches_and_in_a_played_game()
    {
        var name = new string('W', GameConstants.MaxHeroNameLength);
        var top = DeadlyLevel();
        var xpCap = GameRules.TotalXpToReach(top + 1) - 1;
        var capStreak = CapStreak();

        // Each kill gives at least the filler's XP, and at most MostScorePerXp score per XP it gives. So a hero at level top
        // holds at most xpCap XP, scoreCap score and xpCap / fillerXp kills.
        var scoreCap = xpCap * MostScorePerXp(top, capStreak);
        var filler = Enum.GetValues<SlimeDifficulty>().MinBy(d => GameRules.KillXp(GameConstants.StartingLevel, d));
        var fillerXp = GameRules.KillXp(GameConstants.StartingLevel, filler);

        // Play draws a seed from all 64 bits, so the summary row can hold the widest ulong.
        var opening = new GameProjection();
        opening.Apply(Envelope(new GameStartedPayload(ulong.MaxValue, name)));

        // Per difficulty of the killed slime, two filler counts. Fresh: the beat's kill brings the XP to the level's start
        // plus less than one filler kill, so the HUD reads the widest share still to earn. Veteran: the most filler kills
        // the XP cap leaves room for beside the beat's kill, so slimes felled is at its widest.
        var counts = Enum.GetValues<SlimeDifficulty>().ToDictionary(
            d => d,
            d => (Fresh: (int)CeilingOf(GameRules.TotalXpToReach(top) - GameRules.KillXp(top, d), fillerXp),
                Veteran: (int)((xpCap - GameRules.KillXp(top, d)) / fillerXp)));
        var filled = WithFillerKills(opening, filler, counts.Values.SelectMany(c => new[] { c.Fresh, c.Veteran }));

        var rows = new List<string> { GameOverScreen.Prompt };
        using (new AssertionScope())
        {
            foreach (var (difficulty, count) in counts)
            {
                foreach (var kills in new[] { count.Fresh, count.Veteran })
                {
                    for (var streak = 0; streak <= capStreak; streak++)
                    {
                        foreach (var flavour in FlavorBank.LinesOf(FlavorCategory.SlimeDefeated))
                        {
                            var beat = WidestBeat(filled[kills], top, difficulty, streak, scoreCap, flavour);
                            var frame = new StringWriter(CultureInfo.InvariantCulture);
                            KillScreen.Render(frame, beat, KillScreen.WaitFooter, new RenderOptions(Color: false, ClearScreen: false));
                            rows.AddRange(Rows(frame.ToString()));
                            rows.Add(RecapIndent + GameOverScreen.RecapLine(beat.DeadState, GameRules.MaxTurns));
                        }
                    }
                }

                var fresh = WidestBeat(filled[count.Fresh], top, difficulty, capStreak, scoreCap, string.Empty).DeadState;
                fresh.XpIntoLevel.Should().BeGreaterThanOrEqualTo(0, "{0}: the fresh hero has earned his level", difficulty);
                (fresh.XpIntoLevel * 100).Should().BeLessThan(fresh.XpForThisLevel, "{0}: the fresh hero has earned less than 1% of his level", difficulty);
                var veteran = WidestBeat(filled[count.Veteran], top, difficulty, capStreak, scoreCap, string.Empty).DeadState;
                GameRules.LevelForTotalXp(veteran.TotalXp).Should().Be(top, "{0}: the veteran's XP is that of a hero at level {1}", difficulty, top);
            }

            rows.Should().Contain(r => r.Contains("(surge!)", StringComparison.Ordinal), "the beat's hero row shows the level-up surge");
            foreach (var row in rows.Distinct())
                row.Length.Should().BeLessThanOrEqualTo(TurnView.ScreenColumns, "row \"{0}\" fits the screen", row);
        }

        // A played game draws the rows only play prints, among them the state one turn before the end.
        WithTempFolder(dir =>
        {
            var output = new StringWriter(CultureInfo.InvariantCulture);
            var player = new ScriptedPlayer(output, canWait: true, [[]]);
            var (exit, error) = PlayWith(output, player, SeedsFrom(FirstSeed), Path.Combine(dir, SaveName), "--name", name);
            exit.Should().Be(ExitCodes.Ok, "play ends cleanly ({0})", error);

            var played = Rows(output.ToString().Replace(Ansi.ClearScreen, string.Empty, StringComparison.Ordinal));
            var killScreens = FramesByTitle(played).Where(f => f.Any(IsDeadEyesRow)).ToList();
            killScreens.Should().NotBeEmpty("the game has a kill");
            var recap = played.Where(r => r.Contains("GAME OVER", StringComparison.Ordinal)
                || r.Contains("one turn before the end", StringComparison.Ordinal)
                || r.Contains(GameOverScreen.Prompt, StringComparison.Ordinal)).ToList();
            recap.Should().HaveCountGreaterThanOrEqualTo(3, "the game ends in its recap: the turn before, the numbers and the prompt");

            using var scope = new AssertionScope();
            foreach (var row in killScreens.SelectMany(f => f).Concat(recap))
                row.Length.Should().BeLessThanOrEqualTo(TurnView.ScreenColumns, "played row \"{0}\" fits the screen", row);
        });
    }

    [Fact]
    public void ClaimNext_on_a_root_whose_numbered_name_passes_the_file_name_limit_throws_an_IOException_and_creates_nothing()
    {
        WithTempFolder(dir =>
        {
            var extension = Path.GetExtension(SaveName);
            var root = Path.Combine(dir, new string('s', FileNameLimit - extension.Length) + extension);
            Path.GetFileName(SaveNames.NameFor(root, SaveNames.FirstNumber)).Length.Should().BeGreaterThan(
                FileNameLimit, "the setup's first numbered name passes the limit");

            Action claim = () => SaveNames.ClaimNext(root);

            claim.Should().Throw<IOException>("a name the file system refuses is not a taken name");
            Directory.GetFileSystemEntries(dir).Should().BeEmpty("the refused claim creates nothing");
        });
    }

    [Fact]
    public void BeatMs_gives_a_kill_screen_half_of_each_replay_interval_and_leaves_the_frame_the_rest()
    {
        foreach (var interval in new[] { ReplayController.MinIntervalMs, ReplayController.DefaultIntervalMs, ReplayController.MaxIntervalMs })
        {
            var beat = ReplayCommand.BeatMs(interval);
            beat.Should().Be(interval / 2, "the beat takes half of a {0} ms interval", interval);
            beat.Should().BePositive("the beat shows within a {0} ms interval", interval);
            (interval - beat).Should().BePositive("the turn's frame shows for the rest of a {0} ms interval", interval);
        }
    }

    // The first level at which a slime of each difficulty takes the hero's whole max HP with one landed, unmitigated
    // blow. From it on every landed blow fells the hero, so the width fact takes it as the highest level a hero reaches.
    private static int DeadlyLevel() =>
        Enumerable.Range(GameConstants.StartingLevel, GameRules.MaxTurns).First(level =>
            Enum.GetValues<SlimeDifficulty>().All(d => GameRules.SlimeDamage(level, d) >= GameRules.HeroMaxHp(level)));

    // The lowest streak whose multiplier is the cap.
    private static int CapStreak() =>
        Enumerable.Range(0, int.MaxValue).First(streak => GameRules.StreakMultiplier(streak) >= GameRules.StreakMultCap);

    // The most score per XP, rounded up, that a kill of any difficulty at a level up to top gives at the capped streak.
    private static long MostScorePerXp(int top, int capStreak) =>
        Enumerable.Range(GameConstants.StartingLevel, top - GameConstants.StartingLevel + 1)
            .SelectMany(level => Enum.GetValues<SlimeDifficulty>()
                .Select(d => CeilingOf(GameRules.KillScore(level, capStreak, d), GameRules.KillXp(level, d))))
            .Max();

    private static long CeilingOf(long dividend, long divisor) => (dividend + divisor - 1) / divisor;

    // The state with each count of filler kills folded on top of opening: a starting-level slime of the filler's
    // difficulty spawned, then killed with one blow. The counts fold once, in rising order, and each is a copy.
    private static Dictionary<int, GameProjection> WithFillerKills(GameProjection opening, SlimeDifficulty filler, IEnumerable<int> counts)
    {
        var hp = GameRules.SlimeMaxHp(GameConstants.StartingLevel, filler);
        var spawn = Envelope(new SlimeSpawnedPayload(GameConstants.StartingLevel, hp, filler));
        var kill = Envelope(new HeroActedPayload(HeroAction.Attack, 1.0, hp, false, false, false));
        var state = opening.Copy();
        var folded = 0;
        var states = new Dictionary<int, GameProjection>();
        foreach (var count in counts.Distinct().Order())
        {
            for (; folded < count; folded++)
            {
                state.Apply(spawn);
                state.Apply(kill);
            }

            states[count] = state.Copy();
        }

        return states;
    }

    // The beat of a kill at level top on top of filled. Before the kill the hero reaches top, drinks a potion to fill his
    // HP to top's max and reaches top again, so the kill falls in the surge; a slime of difficulty at top spawns. The
    // kill's score.changed gives the kill score at streak and sets the total to scoreTotal.
    private static KillBeat WidestBeat(GameProjection filled, int top, SlimeDifficulty difficulty, int streak, long scoreTotal, string flavour)
    {
        var before = filled.Copy();
        var slimeHp = GameRules.SlimeMaxHp(top, difficulty);
        IEvent[] setup =
        [
            new HeroLeveledPayload(top, GameRules.HeroMaxHp(top)),
            new HeroActedPayload(HeroAction.Potion, 0, 0, false, false, false),
            new HeroLeveledPayload(top, GameRules.HeroMaxHp(top)),
            new SlimeSpawnedPayload(top, slimeHp, difficulty),
        ];
        foreach (var e in setup)
            before.Apply(Envelope(e));

        IReadOnlyList<EventEnvelope> turn =
        [
            Envelope(new HeroActedPayload(HeroAction.Attack, 1.0, slimeHp, false, false, false)),
            Envelope(new ScoreChangedPayload(GameRules.KillScore(top, streak, difficulty), scoreTotal, streak)),
        ];
        var beat = KillScreen.BeatOf(before, turn, new TurnStory([], flavour));
        beat.Should().NotBeNull("the turn kills the slime");
        return beat!;
    }

    // An envelope of payload, for a fold that reads only its kind and payload.
    private static EventEnvelope Envelope(IEvent payload)
    {
        var (kind, json) = GamePayloads.Write(payload);
        return new EventEnvelope
        {
            Id = SessionId,
            Sequence = 1,
            OccurredAt = DateTimeOffset.UnixEpoch,
            StreamId = SessionId,
            Kind = kind,
            Payload = json,
            SchemaVersion = GameEventKind.SchemaVersion,
        };
    }

    // Plays db through the CLI with a pipe that gives 'a' until the output shows a fallen hero, then keysAfterDeath, then
    // end of input. The pipe ends after MostAttacks 'a's.
    private static (int Exit, string Out, string Error) PlayToDeath(string db, string keysAfterDeath)
    {
        var output = new StringWriter(CultureInfo.InvariantCulture);
        var (exit, error) = Run(output, new AttackUntilDeathReader(output, keysAfterDeath), "play", db, "--no-color");
        return (exit, output.ToString(), error);
    }

    // Plays db with PlayCommand.Run's key and seed seam, output as Console.Out; returns the exit code and what play wrote
    // to Console.Error.
    private static (int Exit, string Error) PlayWith(StringWriter output, IKeySource keys, Func<ulong> seeds, string db, params string[] flags)
    {
        var errors = new StringWriter(CultureInfo.InvariantCulture);
        var outWas = Console.Out;
        var errWas = Console.Error;
        Console.SetOut(output);
        Console.SetError(errors);
        try
        {
            return (PlayCommand.Run(new CommandLine(["play", db, "--no-color", .. flags]), keys, seeds), errors.ToString());
        }
        finally
        {
            Console.SetOut(outWas);
            Console.SetError(errWas);
        }
    }

    // The seeds in order, one per call; a call past the last throws.
    private static Func<ulong> SeedsFrom(params ulong[] seeds) => new Queue<ulong>(seeds).Dequeue;

    private static KeyPress Key(char c) => new(c, null);

    // The offset in text of each occurrence of TitleRow, in order.
    private static List<int> TitleOffsets(string text)
    {
        var offsets = new List<int>();
        for (var at = text.IndexOf(TitleRow, StringComparison.Ordinal); at >= 0; at = text.IndexOf(TitleRow, at + 1, StringComparison.Ordinal))
            offsets.Add(at);
        return offsets;
    }

    private static int CountOf(string text, string part)
    {
        var count = 0;
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    // Runs the CLI with input as Console.In and output as Console.Out; returns the exit code and what it wrote to Console.Error.
    private static (int Exit, string Error) Run(StringWriter output, TextReader input, params string[] args)
    {
        var errors = new StringWriter(CultureInfo.InvariantCulture);
        var inWas = Console.In;
        var outWas = Console.Out;
        var errWas = Console.Error;
        Console.SetIn(input);
        Console.SetOut(output);
        Console.SetError(errors);
        try
        {
            return (DragonSlimeCli.Run(args), errors.ToString());
        }
        finally
        {
            Console.SetIn(inWas);
            Console.SetOut(outWas);
            Console.SetError(errWas);
        }
    }

    private static IReadOnlyList<EventEnvelope> StoredEvents(string db)
    {
        using var store = StoreComposition.Open(db, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        return store.ReadFrom(0);
    }

    // Writes each turn of save to a new store at db as one batch.
    private static void WriteSave(string db, List<List<IEvent>> save)
    {
        using var store = StoreComposition.Open(db, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        foreach (var turn in save)
            store.Append(turn.Select(AsData).ToList());
    }

    // The opening with a Normal slime at the starting level; a plain kill of it that spawns a Hard slime at the starting
    // level; a kill of that one whose XP levels the hero up, spawning an Easy slime at the level reached.
    private static List<List<IEvent>> PlainKillThenLevelUpKillSave()
    {
        const int Start = GameConstants.StartingLevel;
        var normalHp = GameRules.SlimeMaxHp(Start, SlimeDifficulty.Normal);
        var hardHp = GameRules.SlimeMaxHp(Start, SlimeDifficulty.Hard);
        var firstScore = GameRules.KillScore(Start, 1, SlimeDifficulty.Normal);
        var secondScore = GameRules.KillScore(Start, 2, SlimeDifficulty.Hard);
        var firstXp = GameRules.KillXp(Start, SlimeDifficulty.Normal);
        var reached = GameRules.LevelForTotalXp(firstXp + GameRules.KillXp(Start, SlimeDifficulty.Hard));
        GameRules.LevelForTotalXp(firstXp).Should().Be(Start, "the setup's first kill levels nobody up");
        reached.Should().BeGreaterThan(Start, "the setup's second kill levels the hero up");

        List<IEvent> levelUpKill =
        [
            new HeroActedPayload(HeroAction.Attack, 0.9, hardHp, false, false, false),
            new ScoreChangedPayload(secondScore, firstScore + secondScore, 2),
        ];
        for (var level = Start + 1; level <= reached; level++)
            levelUpKill.Add(new HeroLeveledPayload(level, GameRules.HeroMaxHp(level)));
        levelUpKill.Add(new SlimeSpawnedPayload(reached, GameRules.SlimeMaxHp(reached, SlimeDifficulty.Easy), SlimeDifficulty.Easy));

        return
        [
            [new GameStartedPayload(Seed, HeroName), new SlimeSpawnedPayload(Start, normalHp, SlimeDifficulty.Normal)],
            [
                new HeroActedPayload(HeroAction.Attack, 0.9, normalHp, false, false, false),
                new ScoreChangedPayload(firstScore, firstScore, 1),
                new SlimeSpawnedPayload(Start, hardHp, SlimeDifficulty.Hard),
            ],
            levelUpKill,
        ];
    }

    // The opening with an Easy slime at the starting level; a hit for 1 that it survives while it misses; a kill of it
    // that spawns a Normal slime at the starting level.
    private static List<List<IEvent>> SaveEndingOnAKill()
    {
        const int Start = GameConstants.StartingLevel;
        var easyHp = GameRules.SlimeMaxHp(Start, SlimeDifficulty.Easy);
        var score = GameRules.KillScore(Start, 1, SlimeDifficulty.Easy);
        easyHp.Should().BeGreaterThan(1, "the setup's first hit leaves the slime alive");

        return
        [
            [new GameStartedPayload(Seed, HeroName), new SlimeSpawnedPayload(Start, easyHp, SlimeDifficulty.Easy)],
            [new HeroActedPayload(HeroAction.Attack, 0.9, 1, false, false, false), new SlimeActedPayload(false, 0, false, false)],
            [
                new HeroActedPayload(HeroAction.Attack, 0.9, easyHp - 1, false, false, false),
                new ScoreChangedPayload(score, score, 1),
                new SlimeSpawnedPayload(Start, GameRules.SlimeMaxHp(Start, SlimeDifficulty.Normal), SlimeDifficulty.Normal),
            ],
        ];
    }

    // The opening with a Normal slime at the starting level, then a turn whose slime blow takes the hero's whole max HP.
    private static List<List<IEvent>> FallenSave()
    {
        const int Start = GameConstants.StartingLevel;
        var normalHp = GameRules.SlimeMaxHp(Start, SlimeDifficulty.Normal);
        normalHp.Should().BeGreaterThan(1, "the setup's hit leaves the slime alive");

        return
        [
            [new GameStartedPayload(Seed, HeroName), new SlimeSpawnedPayload(Start, normalHp, SlimeDifficulty.Normal)],
            [
                new HeroActedPayload(HeroAction.Attack, 0.9, 1, false, false, false),
                new SlimeActedPayload(true, GameRules.HeroMaxHp(Start), false, false),
                new HeroDiedPayload(Start, 0, 0),
            ],
        ];
    }

    private static EventData AsData(IEvent payload)
    {
        var (kind, json) = GamePayloads.Write(payload);
        return new EventData
        {
            StreamId = SessionId,
            Kind = kind,
            Payload = json,
            SchemaVersion = GameEventKind.SchemaVersion,
            CorrelationId = SessionId,
        };
    }

    // An EventData with the envelope's stream, kind, payload, version, correlation and cause.
    private static EventData AsAppended(EventEnvelope e) => new()
    {
        StreamId = e.StreamId,
        Kind = e.Kind,
        Payload = e.Payload,
        SchemaVersion = e.SchemaVersion,
        CorrelationId = e.CorrelationId,
        CausationId = e.CausationId,
    };

    // The log's turns: turn 0 is the events before the first hero.acted, and each later turn starts at a hero.acted.
    private static List<List<EventEnvelope>> Turns(IReadOnlyList<EventEnvelope> events)
    {
        var turns = new List<List<EventEnvelope>> { new() };
        foreach (var e in events)
        {
            if (e.Kind == GameEventKind.HeroActed)
                turns.Add([]);
            turns[^1].Add(e);
        }

        return turns;
    }

    private static bool IsKill(List<EventEnvelope> turn) => turn.Any(e => e.Kind == GameEventKind.ScoreChanged);

    // The slime's nameplate under its art: its difficulty's name and its level.
    private static string Nameplate(GameProjection state) =>
        Invariant($"{SlimeArt.NameOf(state.SlimeDifficulty)} Lv {state.SlimeLevel}");

    private static bool IsDeadEyesRow(string row) => DeadEyes.ContainsValue(row.Trim());

    private static bool IsBattleLogRow(string row) => row.TrimStart().StartsWith("> ", StringComparison.Ordinal);

    // True when row holds label, a space and value, with no digit after value: "score 15" is in "score 15   x", not in "score 150".
    private static bool HoldsNumber(string row, string label, long value)
    {
        var token = Invariant($"{label} {value}");
        for (var at = row.IndexOf(token, StringComparison.Ordinal); at >= 0; at = row.IndexOf(token, at + 1, StringComparison.Ordinal))
        {
            var end = at + token.Length;
            if (end == row.Length || !char.IsAsciiDigit(row[end]))
                return true;
        }

        return false;
    }

    // The rows split into frames, each from a row holding TitleRow up to the row before the next one.
    private static List<string[]> FramesByTitle(string[] rows)
    {
        var starts = Enumerable.Range(0, rows.Length).Where(i => rows[i].Contains(TitleRow, StringComparison.Ordinal)).ToList();
        return [.. starts.Select((start, n) => rows[start..(n + 1 < starts.Count ? starts[n + 1] : rows.Length)])];
    }

    // The rows of each replay turn, in order: turn N's rows end at the row that is footers[N].
    private static List<string[]> ChunksByFooter(string[] rows, List<string> footers)
    {
        var chunks = new List<string[]>(footers.Count);
        var start = 0;
        foreach (var footer in footers)
        {
            var end = Array.FindIndex(rows, start, r => r.Trim() == footer);
            end.Should().BeGreaterThanOrEqualTo(0, "replay prints the footer '{0}'", footer);
            chunks.Add(rows[start..(end + 1)]);
            start = end + 1;
        }

        return chunks;
    }

    private static string[] Rows(string text) => [.. text.Split('\n').Select(r => r.TrimEnd('\r'))];

    private static void WithTempFolder(Action<string> test)
    {
        var dir = Directory.CreateTempSubdirectory("dragonslime-screens-").FullName;
        try
        {
            test(dir);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // One piped game of 'a' played to its death through the CLI, then 'n', in a folder of its own. The facts that only
    // read a piped game share it, so the class plays it once. Its folder goes when the class's facts are done.
    public sealed class PipedGame : IDisposable
    {
        public PipedGame()
        {
            Folder = Directory.CreateTempSubdirectory("dragonslime-screens-").FullName;
            try
            {
                Db = Path.Combine(Folder, SaveName);
                Game = PlayToDeath(Db, keysAfterDeath: "n");
                Events = StoredEvents(Db);
            }
            catch
            {
                // xUnit disposes no fixture whose constructor threw, so the folder goes here.
                Directory.Delete(Folder, recursive: true);
                throw;
            }
        }

        internal string Folder { get; }

        internal string Db { get; }

        internal (int Exit, string Out, string Error) Game { get; }

        internal IReadOnlyList<EventEnvelope> Events { get; }

        public void Dispose() => Directory.Delete(Folder, recursive: true);
    }

    // A pipe that gives 'a' until output holds FallenHeroHp, then the chars of keysAfterDeath, then end of input. It gives
    // at most MostAttacks 'a's.
    private sealed class AttackUntilDeathReader(StringWriter output, string keysAfterDeath) : TextReader
    {
        private int _attacks;
        private int _afterDeath;

        public override int Read()
        {
            if (output.ToString().Contains(FallenHeroHp, StringComparison.Ordinal))
                return _afterDeath < keysAfterDeath.Length ? keysAfterDeath[_afterDeath++] : -1;
            if (_attacks >= MostAttacks)
                return -1;
            _attacks++;
            return 'a';
        }
    }

    // A key source for play that can wait or not, as canWait says. keys[i] are the keys it gives once the output has
    // shown GameOverScreen.Prompt i times (keys[0] before any prompt), null among them being "no key". When keys[i] runs
    // out it gives 'a', at most MostAttacks in all; once the prompts outnumber the lists it gives no key. Calls holds each
    // call, with the output's length at that moment; OnPrompt runs when the output shows one more prompt than before.
    private sealed class ScriptedPlayer(StringWriter output, bool canWait, IReadOnlyList<IReadOnlyList<KeyPress?>> keys) : IKeySource
    {
        private int _prompts;
        private int _given;
        private int _attacks;

        internal List<(string Name, int At)> Calls { get; } = [];

        internal Action<int>? OnPrompt { get; init; }

        public bool CanWait => canWait;

        public KeyPress? Next()
        {
            var text = output.ToString();
            Calls.Add((nameof(Next), text.Length));
            var prompts = CountOf(text, GameOverScreen.Prompt);
            if (prompts != _prompts)
            {
                _prompts = prompts;
                _given = 0;
                OnPrompt?.Invoke(prompts);
            }

            if (_prompts >= keys.Count)
                return null;
            if (_given < keys[_prompts].Count)
                return keys[_prompts][_given++];
            if (_attacks >= MostAttacks)
                return null;
            _attacks++;
            return Key('a');
        }

        public void DropTypedAhead() => Calls.Add((nameof(DropTypedAhead), output.GetStringBuilder().Length));
    }
}
