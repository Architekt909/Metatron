using System.Globalization;
using System.Text.Json;
using DragonSlime.Cli;
using DragonSlime.Composition;
using DragonSlime.Engine;
using DragonSlime.Events;
using DragonSlime.Projection;
using DragonSlime.Rendering;
using DragonSlime.Verification;
using Metatron;
using Metatron.Serialization;
using Metatron.Testing;
using static System.FormattableString;

namespace DragonSlime.Tests;

/*
  The slime itself (#39876, #37264, #37480). These facts drive the engine over an InMemoryEventLog, ReplayParity's
  canonical sessions, ReplayOracle and ReplayPlayer over the old-save fixture (Golden/_Fixtures/v1-saves: three v1 traces
  and their end states), and the CLI's replay verb over a save crafted on the encrypted store. They read payloads as
  JSON and name the spawn kinds by their published strings.

  In the console collection: the replay fact swaps Console.Out and Console.Error.
*/
[Collection("console")]
public sealed class SlimeItselfTests
{
    private const string SpawnKindV1 = "slime.spawned";
    private const string SpawnKindV2 = "slime.spawned.v2";
    private const string OldSaves = "v1-saves";
    private const ulong Seed = 5;
    private const string HeroName = "Hero";
    private const string SessionId = "ds-slime-itself";

    // The seeds the survey of new games walks, from 1.
    private const int SurveySeeds = 2000;

    // The seeds the survey of each kill's curves walks, from 1.
    private const int KillSurveySeeds = 200;

    // The max HP of the slime the face facts fold.
    private const int FaceSlimeMaxHp = 48;

    private const int ScreenColumns = 80;

    private static readonly string[] Difficulties = ["Easy", "Normal", "Hard"];

    // The seeds of the old-save fixture.
    private static readonly ulong[] OldSaveSeeds = [1, 7, 42];

    // The members of a slime.spawned.v2 payload.
    private static readonly string[] SpawnMembers = ["slimeLevel", "hp", "difficulty"];

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(7)]
    public void A_hero_at_level_N_who_kills_a_slime_spawns_the_next_slime_at_level_N(int heroLevel)
    {
        var (log, state) = HeroFacingAOneHpSlime(heroLevel, slimeLevel: heroLevel);
        state.Level.Should().Be(heroLevel, "the setup folds a hero at level {0}", heroLevel);

        var engine = new GameEngine(log, state, new DeterministicRng(Seed), SessionId, Seed, HeroName);
        engine.PlayTurn(HeroAction.Attack);

        var spawns = Spawns(engine.LastTurnEvents);
        spawns.Should().ContainSingle("a blow on a slime with 1 HP kills it, and the kill spawns the next slime");
        SlimeLevelOf(spawns[0]).Should().Be(heroLevel, "the slime spawned after a level {0} hero's kill is level {0}", heroLevel);
        engine.State.Level.Should().Be(heroLevel, "the setup's kill does not level the hero up");
    }

    [Fact]
    public void A_kill_that_levels_the_hero_up_spawns_the_next_slime_at_the_level_the_hero_reaches()
    {
        const int StartLevel = 3;
        const int SlimeLevel = 20;
        var (log, state) = HeroFacingAOneHpSlime(StartLevel, SlimeLevel);

        var engine = new GameEngine(log, state, new DeterministicRng(Seed), SessionId, Seed, HeroName);
        engine.PlayTurn(HeroAction.Attack);

        var spawns = Spawns(engine.LastTurnEvents);
        spawns.Should().ContainSingle("a blow on a slime with 1 HP kills it, and the kill spawns the next slime");
        SlimeLevelOf(spawns[0]).Should().Be(engine.State.Level, "the next slime takes the level the hero ends the kill turn at");
        engine.State.Level.Should().BeGreaterThan(StartLevel, "the setup's kill of a level {0} slime levels the hero up", SlimeLevel);
    }

    [Theory]
    [InlineData(1UL)]
    [InlineData(7UL)]
    [InlineData(42UL)]
    public void A_new_games_spawns_are_slime_spawned_v2_with_a_difficulty_name_and_no_variant(ulong seed)
    {
        var (events, _) = ReplayParity.CanonicalSession(seed, HeroName);
        var spawns = Spawns(events);
        spawns.Should().NotBeEmpty("seed {0} spawns slimes", seed);

        foreach (var spawn in spawns)
        {
            spawn.Kind.Should().Be(SpawnKindV2, "seed {0}: sequence {1} is a spawn a new game writes", seed, spawn.Sequence);
            using var payload = JsonDocument.Parse(spawn.Payload);
            var root = payload.RootElement;
            root.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
                SpawnMembers,
                "seed {0}: sequence {1}'s payload {2} holds the slime's level, HP and difficulty and nothing else",
                seed,
                spawn.Sequence,
                spawn.Payload);
            root.GetProperty("difficulty").ValueKind.Should().Be(JsonValueKind.String, "seed {0}: the difficulty is stored by its name", seed);
            root.GetProperty("difficulty").GetString().Should().BeOneOf(Difficulties, "seed {0}: the difficulty is one the game knows", seed);
        }
    }

    [Fact]
    public void Over_seeds_1_to_2000_all_three_difficulties_spawn_and_at_one_level_HP_rises_from_Easy_to_Normal_to_Hard()
    {
        // hp[level][difficulty] holds every HP a spawn of that level and difficulty carried.
        var hp = new Dictionary<int, Dictionary<string, List<int>>>();
        string? withoutDifficulty = null;
        for (ulong seed = 1; seed <= SurveySeeds; seed++)
        {
            foreach (var spawn in Spawns(ReplayParity.CanonicalSession(seed, HeroName).Events))
            {
                using var payload = JsonDocument.Parse(spawn.Payload);
                var root = payload.RootElement;
                if (!root.TryGetProperty("difficulty", out var difficulty) || difficulty.ValueKind != JsonValueKind.String)
                {
                    withoutDifficulty ??= Invariant($"seed {seed}, sequence {spawn.Sequence}: {spawn.Payload}");
                    continue;
                }

                var level = root.GetProperty("slimeLevel").GetInt32();
                if (!hp.TryGetValue(level, out var byDifficulty))
                    hp[level] = byDifficulty = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                if (!byDifficulty.TryGetValue(difficulty.GetString()!, out var values))
                    byDifficulty[difficulty.GetString()!] = values = [];
                values.Add(root.GetProperty("hp").GetInt32());
            }
        }

        withoutDifficulty.Should().BeNull("every spawn of a new game carries a difficulty");
        hp.Values.SelectMany(d => d.Keys).Distinct().Should().BeEquivalentTo(Difficulties, "the survey meets all three difficulties");
        hp.Values.Should().Contain(d => d.Count == Difficulties.Length, "the survey meets all three difficulties at one level");

        foreach (var (level, byDifficulty) in hp)
        {
            for (var harder = 1; harder < Difficulties.Length; harder++)
            {
                for (var easier = 0; easier < harder; easier++)
                {
                    if (byDifficulty.TryGetValue(Difficulties[easier], out var low) && byDifficulty.TryGetValue(Difficulties[harder], out var high))
                    {
                        low.Max().Should().BeLessThan(high.Min(), "a level {0} {1} slime has less HP than a level {0} {2} one", level, Difficulties[easier], Difficulties[harder]);
                    }
                }
            }
        }
    }

    [Theory]
    [InlineData(1UL)]
    [InlineData(7UL)]
    [InlineData(42UL)]
    public void An_old_save_folds_and_replays_to_the_numbers_of_its_recorded_end_state(ulong seed)
    {
        var events = ReplayOracle.FromTrace(GoldenFile.Read(Invariant($"{OldSaves}/dragonslime-seed-{seed}.ndjson")));
        var recorded = StateFields(GoldenFile.Read(Invariant($"{OldSaves}/dragonslime-seed-{seed}-state.txt")));

        StateFields(ReplayOracle.Fold(events, () => new GameProjection()).StateSnapshot()).Should().Equal(
            recorded, "seed {0}'s old save folds to its recorded numbers", seed);

        var replay = new ReplayPlayer(events);
        replay.TurnCount.Should().Be(
            1 + events.Count(e => e.Kind == GameEventKind.HeroActed),
            "seed {0}'s old save replays its opening and one turn per hero.acted",
            seed);
        StateFields(replay.StateAt(replay.TurnCount - 1).StateSnapshot()).Should().Equal(
            recorded, "seed {0}'s old save replays to its recorded numbers", seed);
    }

    [Fact]
    public void A_replayed_save_draws_each_turns_face_on_the_normal_slime()
    {
        var turns = FacesSave();
        var dir = Directory.CreateTempSubdirectory("dragonslime-faces-").FullName;
        try
        {
            var db = Path.Combine(dir, "faces.db");
            using (var store = StoreComposition.Open(db, DeterministicProfile.NewClock(), DeterministicProfile.NewIds()))
            {
                foreach (var turn in turns)
                    store.Append(turn);
            }

            var (exit, output, errors) = Run("replay", db, "--no-color");
            exit.Should().Be(ExitCodes.Ok, "replay of the crafted save ends cleanly ({0})", errors);

            var frames = Frames(output, turns.Count);
            frames[1].Should().Contain(r => r.Trim() == "( @  @ )", "turn 1's won crit draws the dizzy eyes");
            frames[2].Should().Contain(r => r.Trim() == "( o  o )", "turn 2's plain hit draws the surprised eyes");
            frames[3].Should().Contain(r => r.Trim() == "( -  - )", "turn 3's weak hit draws the flat stare");
            frames[4].Should().Contain(r => r.Trim() == "( \\  / )", "turn 4's slime hit on the hero draws the angry brows");
            frames[5].Should().Contain(r => r.Trim() == "( .  . )", "turn 5's kill draws the new slime's resting eyes");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- Round 2: the members the change adds. ----

    [Fact]
    public void Each_draw_below_SpawnOddsTotal_lands_on_the_difficulty_whose_weight_holds_it_and_a_draw_outside_is_refused()
    {
        GameRules.SpawnOdds.Select(odds => odds.Difficulty).Should().Equal(
            [SlimeDifficulty.Easy, SlimeDifficulty.Normal, SlimeDifficulty.Hard], "the odds are laid end to end Easy, Normal, Hard");

        var start = 0;
        foreach (var (difficulty, weight) in GameRules.SpawnOdds)
        {
            GameRules.DifficultyForDraw(start).Should().Be(difficulty, "draw {0} is the first of {1}'s weight", start, difficulty);
            GameRules.DifficultyForDraw(start + weight - 1).Should().Be(difficulty, "draw {0} is the last of {1}'s weight", start + weight - 1, difficulty);
            Enumerable.Range(start, weight).Select(GameRules.DifficultyForDraw).Should().AllBeEquivalentTo(difficulty, "every draw of {0}'s weight lands on it", difficulty);
            start += weight;
        }

        start.Should().Be(GameRules.SpawnOddsTotal, "SpawnOddsTotal is the weights' sum");
        Action belowZero = () => GameRules.DifficultyForDraw(-1);
        Action atTotal = () => GameRules.DifficultyForDraw(GameRules.SpawnOddsTotal);
        belowZero.Should().Throw<ArgumentOutOfRangeException>("a draw below 0 lands on no difficulty");
        atTotal.Should().Throw<ArgumentOutOfRangeException>("a draw at SpawnOddsTotal lands on no difficulty");
    }

    [Fact]
    public void DrawDifficulty_takes_one_draw_below_SpawnOddsTotal_and_lands_where_DifficultyForDraw_says()
    {
        for (ulong seed = 1; seed <= SurveySeeds; seed++)
        {
            var drawn = new DeterministicRng(seed);
            var probe = new DeterministicRng(seed);

            var difficulty = GameRules.DrawDifficulty(drawn);

            difficulty.Should().Be(GameRules.DifficultyForDraw(probe.NextInt(GameRules.SpawnOddsTotal)), "seed {0}: the draw lands where DifficultyForDraw says", seed);
            drawn.NextUInt64().Should().Be(probe.NextUInt64(), "seed {0}: DrawDifficulty took exactly one draw", seed);
        }
    }

    [Theory]
    [InlineData(1, "Easy", 5, 6)]
    [InlineData(1, "Normal", 6, 8)]
    [InlineData(1, "Hard", 8, 10)]
    [InlineData(3, "Easy", 23, 15)]
    [InlineData(3, "Normal", 31, 18)]
    [InlineData(3, "Hard", 41, 23)]
    [InlineData(8, "Easy", 102, 48)]
    [InlineData(8, "Normal", 136, 59)]
    [InlineData(8, "Hard", 176, 74)]
    public void A_slimes_max_HP_and_damage_are_its_level_curve_times_its_difficultys_factor_rounded_once(int level, string difficulty, int maxHp, int damage)
    {
        var d = Enum.Parse<SlimeDifficulty>(difficulty);

        GameRules.SlimeMaxHp(level, d).Should().Be(maxHp, "a level {0} {1} slime's max HP", level, difficulty);
        GameRules.SlimeDamage(level, d).Should().Be(damage, "a level {0} {1} slime's damage", level, difficulty);
    }

    [Theory]
    [InlineData(1, "Easy", 4)]
    [InlineData(1, "Normal", 5)]
    [InlineData(1, "Hard", 8)]
    [InlineData(8, "Easy", 30)]
    [InlineData(8, "Normal", 40)]
    [InlineData(8, "Hard", 60)]
    public void A_kills_XP_is_its_level_curve_times_its_difficultys_reward_factor_rounded_once(int level, string difficulty, long xp)
    {
        GameRules.KillXp(level, Enum.Parse<SlimeDifficulty>(difficulty)).Should().Be(xp, "a level {0} {1} kill's XP", level, difficulty);
    }

    [Theory]
    [InlineData("Easy", 8)]
    [InlineData("Normal", 10)]
    [InlineData("Hard", 15)]
    public void A_level_1_kill_with_no_streak_scores_its_curve_times_its_difficultys_reward_factor(string difficulty, long score)
    {
        GameRules.KillScore(1, streak: 0, Enum.Parse<SlimeDifficulty>(difficulty)).Should().Be(score, "a level 1 {0} kill with no streak", difficulty);
    }

    [Fact]
    public void Each_level_1_slime_dies_to_the_least_level_1_plain_blow()
    {
        var leastBlow = GameRules.RoundToInt(GameRules.HeroAttackBase(1) * GameRules.AttackRollMin);

        foreach (var difficulty in Enum.GetValues<SlimeDifficulty>())
            GameRules.SlimeMaxHp(1, difficulty).Should().BeLessThanOrEqualTo(leastBlow, "a level 1 {0} slime dies to a blow of {1}", difficulty, leastBlow);
    }

    [Fact]
    public void In_new_games_each_spawn_hit_score_and_XP_reads_the_level_and_difficulty_of_the_slime_on_screen()
    {
        var mismatches = new List<string>();
        for (ulong seed = 1; seed <= KillSurveySeeds; seed++)
        {
            var state = new GameProjection();
            foreach (var e in ReplayParity.CanonicalSession(seed, HeroName).Events)
            {
                var (level, difficulty, xpBefore) = (state.SlimeLevel, state.SlimeDifficulty, state.TotalXp);
                switch (GamePayloads.Read(e))
                {
                    case SlimeSpawnedPayload spawn when spawn.Hp != GameRules.SlimeMaxHp(spawn.SlimeLevel, spawn.Difficulty):
                        mismatches.Add(Invariant($"seed {seed}, sequence {e.Sequence}: spawn HP {spawn.Hp}"));
                        break;
                    case SlimeActedPayload { Hit: true, DodgedByHero: false } hit:
                        var blow = GameRules.SlimeDamage(level, difficulty);
                        var landed = hit.Mitigated ? GameRules.RoundToInt(blow * GameRules.GlanceMultiplier) : blow;
                        if (hit.Damage != landed)
                            mismatches.Add(Invariant($"seed {seed}, sequence {e.Sequence}: a level {level} {difficulty} hit for {hit.Damage}, not {landed}"));
                        break;
                    case ScoreChangedPayload score when score.Delta != GameRules.KillScore(level, score.Streak, difficulty):
                        mismatches.Add(Invariant($"seed {seed}, sequence {e.Sequence}: a level {level} {difficulty} kill scored {score.Delta}"));
                        break;
                    default:
                        break;
                }

                state.Apply(e);
                if (state.TotalXp != xpBefore && state.TotalXp - xpBefore != GameRules.KillXp(level, difficulty))
                    mismatches.Add(Invariant($"seed {seed}, sequence {e.Sequence}: a level {level} {difficulty} kill paid {state.TotalXp - xpBefore} XP"));
            }
        }

        mismatches.Should().BeEmpty("each spawn's HP, each landed hit, each kill's score and each kill's XP are the curves of the slime's own level and difficulty");
    }

    [Theory]
    [InlineData(1, 5, true)]
    [InlineData(2, 5, false)]
    [InlineData(1, 6, true)]
    [InlineData(2, 6, false)]
    [InlineData(1, 8, true)]
    [InlineData(2, 8, false)]
    [InlineData(11, 48, true)]
    [InlineData(12, 48, false)]
    public void Below_a_quarter_is_strict(int hp, int maxHp, bool below)
    {
        SlimeFaces.IsBelowAQuarter(hp, maxHp).Should().Be(below, "{0} of {1} HP", hp, maxHp);
    }

    [Theory]
    [InlineData("Crit", true, "hits", false, 40, "Crit")]
    [InlineData("Crit", true, "misses", false, 11, "Crit")]
    [InlineData("Attack", false, "hits", false, 11, "LowHp")]
    [InlineData("Attack", false, "misses", false, 11, "LowHp")]
    [InlineData("Crit", false, "misses", false, 11, "LowHp")]
    [InlineData("Attack", false, "hits", false, 40, "HitsYou")]
    [InlineData("Crit", false, "hits", false, 40, "HitsYou")]
    [InlineData("Potion", false, "hits", false, 40, "HitsYou")]
    [InlineData("Attack", false, "mitigated", false, 40, "HitsYou")]
    [InlineData("Attack", false, "dodged", false, 40, "Hit")]
    [InlineData("Attack", false, "misses", false, 12, "Hit")]
    [InlineData("Crit", false, "misses", false, 40, "WeakHit")]
    [InlineData("AttackForNothing", false, "misses", false, 40, "Normal")]
    [InlineData("Potion", false, "misses", false, 40, "Normal")]
    [InlineData("Attack", false, "", true, 48, "Normal")]
    [InlineData("Crit", true, "", true, 48, "Normal")]
    [InlineData("", false, "", false, 40, "Normal")]
    [InlineData("", false, "", false, 11, "LowHp")]
    public void The_face_is_the_first_rule_that_applies_to_the_turn(string hero, bool crit, string slime, bool spawn, int slimeHp, string face)
    {
        var turn = new List<IEvent>();
        if (HeroMove(hero, crit) is { } acted)
            turn.Add(acted);
        if (SlimeMove(slime) is { } swing)
            turn.Add(swing);
        if (spawn)
        {
            turn.Add(new ScoreChangedPayload(10, 10, 0));
            turn.Add(new SlimeSpawnedPayload(4, FaceSlimeMaxHp, SlimeDifficulty.Normal));
        }

        var state = FacingASlime(SlimeDifficulty.Normal, level: 4, maxHp: FaceSlimeMaxHp, hp: slimeHp);

        SlimeFaces.For(Envelopes([.. turn]), state).Should().Be(
            Enum.Parse<SlimeFace>(face), "hero {0} (crit {1}), slime {2}, spawn {3}, slime HP {4} of {5}", hero, crit, slime, spawn, slimeHp, FaceSlimeMaxHp);
    }

    [Theory]
    [InlineData("Easy")]
    [InlineData("Normal")]
    [InlineData("Hard")]
    public void A_spawn_is_written_as_slime_spawned_v2_with_its_difficulty_by_name_and_reads_back_the_same(string difficulty)
    {
        var payload = new SlimeSpawnedPayload(3, 41, Enum.Parse<SlimeDifficulty>(difficulty));

        var (kind, json) = GamePayloads.Write(payload);

        kind.Should().Be(GameEventKind.SlimeSpawnedV2);
        kind.Should().Be(SpawnKindV2, "the published kind string");
        json.Should().Be(Invariant($$"""{"slimeLevel":3,"hp":41,"difficulty":"{{difficulty}}"}"""));
        GamePayloads.Read(Envelope(1, kind, json)).Should().Be(payload, "the written spawn reads back the same");
    }

    [Fact]
    public void The_retired_spawn_shape_cannot_be_written()
    {
        Action write = () => GamePayloads.Write(new SlimeSpawnedV1Payload(1, 6));

        write.Should().Throw<InvalidOperationException>("slime.spawned is read-only");
    }

    [Fact]
    public void Every_v1_spawn_of_the_old_saves_upcasts_to_a_Normal_slime_of_its_level_and_HP()
    {
        var corpus = new List<UpcastExpectation>();
        foreach (var seed in OldSaveSeeds)
        {
            foreach (var spawn in ReplayOracle.FromTrace(GoldenFile.Read(Invariant($"{OldSaves}/dragonslime-seed-{seed}.ndjson"))).Where(e => e.Kind == SpawnKindV1))
            {
                using var payload = JsonDocument.Parse(spawn.Payload);
                var root = payload.RootElement;
                corpus.Add(new UpcastExpectation
                {
                    Kind = spawn.Kind,
                    PayloadJson = spawn.Payload,
                    Expected = new SlimeSpawnedPayload(root.GetProperty("slimeLevel").GetInt32(), root.GetProperty("hp").GetInt32(), SlimeDifficulty.Normal),
                });
            }
        }

        corpus.Should().NotBeEmpty("the old saves hold v1 spawns");
        Action assertAll = () => UpcastingFixture.AssertAll(GameEventRegistry.Serializer, corpus);
        assertAll.Should().NotThrow("each v1 spawn reads as the Normal slime of its recorded level and HP");
    }

    [Theory]
    [InlineData(1UL)]
    [InlineData(7UL)]
    [InlineData(42UL)]
    public void An_old_saves_inspect_line_is_its_recorded_line_with_the_look_read_as_Normal(ulong seed)
    {
        var events = ReplayOracle.FromTrace(GoldenFile.Read(Invariant($"{OldSaves}/dragonslime-seed-{seed}.ndjson")));
        var recorded = GoldenFile.Read(Invariant($"{OldSaves}/dragonslime-seed-{seed}-state.txt")).Trim();
        var expected = recorded[..(recorded.LastIndexOf(':') + 1)] + nameof(SlimeDifficulty.Normal);

        WithTempDatabase(db =>
        {
            using (var store = StoreComposition.Open(db, DeterministicProfile.NewClock(), DeterministicProfile.NewIds()))
                store.Append(events.Select(AsAppended).ToList());

            var (exit, output, errors) = Run("inspect", db, events.Count.ToString(CultureInfo.InvariantCulture));

            exit.Should().Be(ExitCodes.Ok, "seed {0}: inspect reads the old save ({1})", seed, errors);
            Rows(output).Last(r => r.Trim().Length > 0).Trim().Should().Be(expected, "seed {0}: the old save's line, its look read as Normal", seed);
        });
    }

    [Theory]
    [InlineData("""{"slimeLevel":1,"hp":6,"difficulty":7}""", "7")]
    [InlineData("""{"slimeLevel":1,"hp":6}""", "")]
    [InlineData("""{"slimeLevel":1,"hp":6,"difficulty":"Brutal"}""", "")]
    [InlineData("null", "")]
    public void A_v2_spawn_the_game_cannot_read_is_refused_with_a_FormatException_naming_its_kind(string payload, string value)
    {
        Action read = () => GamePayloads.Read(Envelope(2, SpawnKindV2, payload));

        var refused = read.Should().Throw<FormatException>("{0} is not a spawn the game can read", payload).Which;
        refused.Message.Should().Contain(SpawnKindV2, "the refusal names the kind");
        if (value.Length > 0)
            refused.Message.Should().Contain(value, "the refusal names the difficulty it read");
    }

    [Fact]
    public void Inspect_of_a_save_holding_an_unknown_difficulty_fails_with_a_message_naming_the_kind()
    {
        WithTempDatabase(db =>
        {
            using (var store = StoreComposition.Open(db, DeterministicProfile.NewClock(), DeterministicProfile.NewIds()))
            {
                store.Append(
                [
                    Event(GameEventKind.GameStarted, Invariant($$"""{"seed":{{Seed}},"heroName":"{{HeroName}}"}""")),
                    Event(SpawnKindV2, """{"slimeLevel":1,"hp":6,"difficulty":7}"""),
                ]);
            }

            var (exit, _, errors) = Run("inspect", db, "2");

            exit.Should().Be(ExitCodes.Failure, "a save the game cannot read is a runtime failure");
            errors.Should().Contain(SpawnKindV2, "the message names the kind").And.NotContain("   at ", "the player gets a message, never a stack trace");
        });
    }

    [Fact]
    public void A_new_game_has_no_slime_and_a_spawn_sets_its_difficulty()
    {
        var fresh = Folded(new GameStartedPayload(Seed, HeroName));
        var hard = Folded(new GameStartedPayload(Seed, HeroName), new SlimeSpawnedPayload(2, 20, SlimeDifficulty.Hard));
        var restarted = Folded(new GameStartedPayload(Seed, HeroName), new SlimeSpawnedPayload(2, 20, SlimeDifficulty.Hard), new GameStartedPayload(Seed, HeroName));

        fresh.HasSlime.Should().BeFalse("game.started spawns no slime");
        fresh.StateSnapshot().Should().EndWith(":none", "a state with no slime names no difficulty");
        hard.HasSlime.Should().BeTrue();
        hard.SlimeDifficulty.Should().Be(SlimeDifficulty.Hard);
        hard.StateSnapshot().Should().EndWith("slime=L2:20/20:Hard", "the snapshot names the slime's difficulty");
        restarted.HasSlime.Should().BeFalse("game.started resets the slime");
        restarted.SlimeDifficulty.Should().Be(SlimeDifficulty.Normal, "game.started resets the difficulty");
    }

    [Theory]
    [InlineData("Normal", "( .  . )", "(  -   )")]
    [InlineData("Hit", "( o  o )", "(  O   )")]
    [InlineData("Crit", "( @  @ )", "(  ~   )")]
    [InlineData("WeakHit", "( -  - )", "(  _   )")]
    [InlineData("HitsYou", "( \\  / )", "(  v   )")]
    [InlineData("LowHp", "( ;  ; )", "(  ~   )")]
    public void Each_face_draws_its_eyes_and_mouth_on_the_Normal_slime(string face, string eyes, string mouth)
    {
        var lines = SlimeArt.Render(SlimeDifficulty.Normal, Enum.Parse<SlimeFace>(face)).Lines;

        lines.Should().Contain(eyes, "the {0} face's eyes", face).And.Contain(mouth, "the {0} face's mouth", face);
    }

    [Theory]
    [InlineData("Easy")]
    [InlineData("Normal")]
    [InlineData("Hard")]
    public void Each_face_looks_different_on_each_difficulty_and_every_row_sits_centred_within_MaxRows(string difficulty)
    {
        var d = Enum.Parse<SlimeDifficulty>(difficulty);
        var arts = Enum.GetValues<SlimeFace>().Select(face => SlimeArt.Render(d, face).Lines).ToList();

        arts.Select(lines => string.Join('\n', lines)).Should().OnlyHaveUniqueItems("each face is told apart on a {0} slime", difficulty);
        foreach (var lines in arts)
        {
            lines.Count.Should().BeLessThanOrEqualTo(SlimeArt.MaxRows, "MaxRows is the most rows of any art");
            var width = lines.Max(line => line.Length);
            foreach (var line in lines)
            {
                var pad = line.Length - line.TrimStart(' ').Length;
                pad.Should().Be((width - (line.Length - pad)) / 2, "the {0} row \"{1}\" sits centred in the widest row", difficulty, line);
            }
        }
    }

    [Fact]
    public void MaxRows_is_the_row_count_of_the_tallest_art()
    {
        Enum.GetValues<SlimeDifficulty>().Max(d => SlimeArt.Render(d, SlimeFace.Normal).Lines.Count).Should().Be(SlimeArt.MaxRows);
    }

    [Theory]
    [InlineData("Easy", "Dribble", "Green")]
    [InlineData("Normal", "Slime", "BrightBlue")]
    [InlineData("Hard", "Brute", "Red")]
    public void A_frame_draws_each_difficultys_slime_with_its_name_art_and_colour(string difficulty, string name, string colour)
    {
        var d = Enum.Parse<SlimeDifficulty>(difficulty);
        var color = Enum.Parse<AnsiColor>(colour);
        var state = FacingASlime(d, level: 3, maxHp: GameRules.SlimeMaxHp(3, d), hp: GameRules.SlimeMaxHp(3, d));
        var nameLine = Invariant($"{name} Lv 3");

        SlimeArt.NameOf(d).Should().Be(name);
        SlimeArt.ColorOf(d).Should().Be(color);
        var rows = Rows(Frame(state, SlimeFace.Hit, color: false));
        rows.Should().Contain(r => r.Contains(nameLine, StringComparison.Ordinal), "a {0} slime's name line", difficulty);
        foreach (var artLine in SlimeArt.Render(d, SlimeFace.Hit).Lines)
            rows.Should().Contain(r => r.Contains(artLine.Trim(), StringComparison.Ordinal), "a {0} slime's art row \"{1}\"", difficulty, artLine);
        Frame(state, SlimeFace.Hit, color: true).Should().Contain(Ansi.Paint(nameLine, color, enabled: true), "the name is drawn in the {0} slime's colour", difficulty);
    }

    [Fact]
    public void A_level_10_Dribble_reads_its_whole_name_centred_under_its_art_left_of_the_end_of_its_bar_within_80_columns()
    {
        var state = FacingASlime(SlimeDifficulty.Easy, level: 10, maxHp: GameRules.SlimeMaxHp(10, SlimeDifficulty.Easy), hp: 1);
        var art = SlimeArt.Render(SlimeDifficulty.Easy, SlimeFace.LowHp).Lines;
        const string Name = "Dribble Lv 10";

        var rows = Rows(Frame(state, SlimeFace.LowHp, color: false));

        rows.Should().OnlyContain(r => r.Length <= ScreenColumns, "every row fits {0} columns", ScreenColumns);
        var nameRow = Array.FindIndex(rows, r => r.Contains(Name, StringComparison.Ordinal));
        nameRow.Should().BeGreaterThan(0, "the name line is drawn whole");
        var barRow = Array.FindIndex(rows, r => r.Contains(" HP", StringComparison.Ordinal) && r.Contains(Invariant($"1/{state.SlimeMaxHp} ["), StringComparison.Ordinal));
        barRow.Should().BeGreaterThanOrEqualTo(0, "the slime's bar is drawn");
        var nameStart = rows[nameRow].IndexOf(Name, StringComparison.Ordinal);
        var barEnd = rows[barRow].IndexOf(']', rows[barRow].IndexOf(Invariant($"1/{state.SlimeMaxHp} ["), StringComparison.Ordinal)) + 1;
        (nameStart + Name.Length).Should().BeLessThanOrEqualTo(barEnd, "the name ends left of the end of the slime's bar");
        var artBottom = rows[nameRow - 1];
        var nameCentre = nameStart + (Name.Length / 2.0);
        var artCentre = artBottom.IndexOf(art[^1].Trim(), StringComparison.Ordinal) + (art[^1].Trim().Length / 2.0);
        nameCentre.Should().BeApproximately(artCentre, 1.0, "the name is centred under the art");
    }

    // A log holding game.started, a Normal slime.spawned.v2 of the given level with 1 HP, and one hero.leveled for each
    // level from 2 to heroLevel; and the state folded from it.
    private static (InMemoryEventLog Log, GameProjection State) HeroFacingAOneHpSlime(int heroLevel, int slimeLevel)
    {
        var log = new InMemoryEventLog(DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        List<EventData> opening =
        [
            Event(GameEventKind.GameStarted, Invariant($$"""{"seed":{{Seed}},"heroName":"{{HeroName}}"}""")),
            Event(SpawnKindV2, SpawnV2(slimeLevel, hp: 1)),
        ];
        for (var level = 2; level <= heroLevel; level++)
            opening.Add(Event(GameEventKind.HeroLeveled, Invariant($$"""{"newLevel":{{level}},"newMaxHp":{{GameRules.HeroMaxHp(level)}}}""")));

        log.Append(opening);
        return (log, ReplayOracle.Fold(log.ReadFrom(0), () => new GameProjection()));
    }

    // Six turns, one batch each, on one Normal slime with 100 HP: the opening; a won crit for 20; a plain hit for 10; a
    // weak hit for 5; a potion while the slime hits the hero for 10; a kill for 65 that spawns the next slime.
    private static List<List<EventData>> FacesSave() =>
    [
        [Event(GameEventKind.GameStarted, Invariant($$"""{"seed":{{Seed}},"heroName":"{{HeroName}}"}""")), Event(SpawnKindV2, SpawnV2(1, hp: 100))],
        [HeroActed("Crit", damage: 20, crit: true), SlimeMisses()],
        [HeroActed("Attack", damage: 10, crit: false), SlimeMisses()],
        [HeroActed("Crit", damage: 5, crit: false), SlimeMisses()],
        [HeroActed("Potion", damage: 0, crit: false), Event(GameEventKind.SlimeActed, """{"hit":true,"damage":10,"dodgedByHero":false,"mitigated":false}""")],
        [
            HeroActed("Attack", damage: 65, crit: false),
            Event(GameEventKind.ScoreChanged, """{"delta":10,"total":10,"streak":0}"""),
            Event(SpawnKindV2, SpawnV2(1, hp: 100)),
        ],
    ];

    private static string SpawnV2(int slimeLevel, int hp) =>
        Invariant($$"""{"slimeLevel":{{slimeLevel}},"hp":{{hp}},"difficulty":"Normal"}""");

    private static EventData HeroActed(string action, int damage, bool crit)
    {
        var roll = action == "Potion" ? "0" : "0.9";
        var critText = crit ? "true" : "false";
        return Event(
            GameEventKind.HeroActed,
            Invariant($$"""{"action":"{{action}}","roll":{{roll}},"damage":{{damage}},"crit":{{critText}},"dodged":false,"mitigated":false}"""));
    }

    private static EventData SlimeMisses() =>
        Event(GameEventKind.SlimeActed, """{"hit":false,"damage":0,"dodgedByHero":false,"mitigated":false}""");

    private static EventData Event(string kind, string payload) => new()
    {
        StreamId = SessionId,
        Kind = kind,
        Payload = payload,
        SchemaVersion = GameEventKind.SchemaVersion,
        CorrelationId = SessionId,
    };

    private static List<EventEnvelope> Spawns(IEnumerable<EventEnvelope> events) =>
        [.. events.Where(e => e.Kind is SpawnKindV1 or SpawnKindV2)];

    private static int SlimeLevelOf(EventEnvelope spawn)
    {
        using var payload = JsonDocument.Parse(spawn.Payload);
        return payload.RootElement.GetProperty("slimeLevel").GetInt32();
    }

    // The snapshot's fields in order, with the slime field cut after its level and HP ("slime=L8:68/136").
    private static List<string> StateFields(string snapshot) =>
    [
        .. snapshot.Trim().Split(' ').Select(field =>
            field.StartsWith("slime=", StringComparison.Ordinal) ? string.Join(':', field.Split(':').Take(2)) : field),
    ];

    // The rows of each replay frame, in order: frame N ends at the row that holds ReplayCommand.Footer for turn N.
    private static List<string[]> Frames(string output, int turnCount)
    {
        var rows = Rows(output);
        var frames = new List<string[]>(turnCount);
        var start = 0;
        for (var turn = 0; turn < turnCount; turn++)
        {
            var footer = ReplayCommand.Footer(turn, turnCount, paused: false, ReplayController.DefaultIntervalMs);
            var end = Array.FindIndex(rows, start, r => r.Trim() == footer);
            end.Should().BeGreaterThanOrEqualTo(0, "replay prints frame {0} of {1}", turn + 1, turnCount);
            frames.Add(rows[start..(end + 1)]);
            start = end + 1;
        }

        return frames;
    }

    // The hero.acted a face fact names: a plain attack for 10 or for nothing, a crit gamble for 10, a potion; null for none.
    private static HeroActedPayload? HeroMove(string hero, bool crit) => hero switch
    {
        "Attack" => new HeroActedPayload(HeroAction.Attack, 0.9, 10, false, false, false),
        "AttackForNothing" => new HeroActedPayload(HeroAction.Attack, 0.9, 0, false, false, false),
        "Crit" => new HeroActedPayload(HeroAction.Crit, 0.9, 10, crit, false, false),
        "Potion" => new HeroActedPayload(HeroAction.Potion, 0.0, 0, false, false, false),
        _ => null,
    };

    // The slime.acted a face fact names: a hit for 10, a mitigated hit for 5, a dodged hit, a miss; null for none.
    private static SlimeActedPayload? SlimeMove(string slime) => slime switch
    {
        "hits" => new SlimeActedPayload(true, 10, false, false),
        "mitigated" => new SlimeActedPayload(true, 5, false, true),
        "dodged" => new SlimeActedPayload(true, 0, true, false),
        "misses" => new SlimeActedPayload(false, 0, false, false),
        _ => null,
    };

    // The state after game.started, a spawn of the given difficulty, level and max HP, and an attack that leaves it hp.
    private static GameProjection FacingASlime(SlimeDifficulty difficulty, int level, int maxHp, int hp)
    {
        var payloads = new List<IEvent> { new GameStartedPayload(Seed, HeroName), new SlimeSpawnedPayload(level, maxHp, difficulty) };
        if (hp < maxHp)
            payloads.Add(new HeroActedPayload(HeroAction.Attack, 0.9, maxHp - hp, false, false, false));
        return Folded([.. payloads]);
    }

    private static GameProjection Folded(params IEvent[] payloads) => ReplayOracle.Fold(Envelopes(payloads), () => new GameProjection());

    // Each payload written through GamePayloads.Write into an envelope, at sequences from 1.
    private static List<EventEnvelope> Envelopes(params IEvent[] payloads) =>
    [
        .. payloads.Select((payload, index) =>
        {
            var (kind, json) = GamePayloads.Write(payload);
            return Envelope(index + 1, kind, json);
        }),
    ];

    private static EventEnvelope Envelope(long sequence, string kind, string payload) => new()
    {
        Id = Invariant($"evt-{sequence}"),
        Sequence = sequence,
        OccurredAt = DateTimeOffset.UnixEpoch,
        StreamId = SessionId,
        Kind = kind,
        Payload = payload,
        SchemaVersion = GameEventKind.SchemaVersion,
        CorrelationId = SessionId,
    };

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

    private static string Frame(GameProjection state, SlimeFace face, bool color)
    {
        var writer = new StringWriter(CultureInfo.InvariantCulture);
        TurnView.Render(writer, state, [], face, "footer", new RenderOptions(Color: color, ClearScreen: false));
        return writer.ToString();
    }

    private static void WithTempDatabase(Action<string> test)
    {
        var dir = Directory.CreateTempSubdirectory("dragonslime-slime-itself-").FullName;
        try
        {
            test(Path.Combine(dir, "save.db"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static string[] Rows(string text) => [.. text.Split('\n').Select(r => r.TrimEnd('\r'))];

    private static (int Exit, string Out, string Error) Run(params string[] args)
    {
        var output = new StringWriter(CultureInfo.InvariantCulture);
        var errors = new StringWriter(CultureInfo.InvariantCulture);
        var outWas = Console.Out;
        var errWas = Console.Error;
        Console.SetOut(output);
        Console.SetError(errors);
        try
        {
            var exit = DragonSlimeCli.Run(args);
            return (exit, output.ToString(), errors.ToString());
        }
        finally
        {
            Console.SetOut(outWas);
            Console.SetError(errWas);
        }
    }
}
