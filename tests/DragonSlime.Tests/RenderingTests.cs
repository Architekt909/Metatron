using System.Text.RegularExpressions;
using DragonSlime.Cli;
using DragonSlime.Engine;
using DragonSlime.Events;
using DragonSlime.Projection;
using DragonSlime.Rendering;
using DragonSlime.Verification;
using FluentAssertions.Execution;
using Metatron;
using Metatron.Testing;
using static System.FormattableString;

namespace DragonSlime.Tests;

/*
  The view renders to an injected TextWriter, so we can assert on its output without a terminal. We check the
  HUD shows the state's own values and — importantly — that rendering EVERY step of a real session never throws (a slime at 0
  HP, a hero at 0 HP, empty potions, every difficulty, etc.).
*/
public sealed partial class RenderingTests
{
    private const int ScreenColumns = 80;

    [Fact]
    public void A_frame_contains_the_expected_hud_elements()
    {
        var (_, state) = ReplayParity.CanonicalSession(seed: 7, heroName: "Aria");
        var writer = new StringWriter();

        TurnView.Render(writer, state, [new BattleLogLine("a wild slime draws near.", AnsiColor.Gray, string.Empty)], SlimeFace.Normal, "the-menu", RenderOptions.Plain);

        var frame = writer.ToString();
        frame.Should().Contain("Slime & Sequence");
        frame.Should().Contain("the-menu");
        frame.Should().Contain("a wild slime draws near.");

        // The HUD's VALUES, read from the state rather than echoed from the arguments: the hero's hit points and level.
        Rows(frame).Should().Contain(r => r.TrimStart().StartsWith(Invariant($"You: HP: {state.CurrentHp}/{state.MaxHp}   Lv {state.Level} ("), StringComparison.Ordinal),
            "the hero's row opens with the hit points and the level the state holds");
    }

    [Fact]
    public void Rendering_every_step_of_a_session_never_throws()
    {
        var (events, _) = ReplayParity.CanonicalSession(seed: 42, heroName: "Aria");

        for (var step = 1; step <= events.Count; step++)
        {
            var state = ReplayOracle.Fold(events.Take(step), () => new GameProjection());
            var writer = new StringWriter();
            var render = () => TurnView.Render(writer, state, [], SlimeFace.Normal, "f", RenderOptions.Plain);
            render.Should().NotThrow();
        }
    }

    [Fact]
    public void The_slime_reads_value_bar_hp_above_its_art_and_its_name_centred_below_it_in_its_colour()
    {
        var (events, _) = ReplayParity.CanonicalSession(seed: 7, heroName: "Aria");
        var state = FirstState(events, s => s.HasSlime && s.SlimeHp > 0);
        var (art, color) = SlimeArt.Render(state.SlimeDifficulty, SlimeFace.Normal);
        var rows = Rows(Frame(state, color: false));
        var painted = Rows(Frame(state, color: true));
        var colourCode = Ansi.Paint("x", color, enabled: true)[..^(1 + Ansi.Reset.Length)];
        var hp = Invariant($"{state.SlimeHp}/{state.SlimeMaxHp}");
        var name = Invariant($"{SlimeArt.NameOf(state.SlimeDifficulty)} Lv {state.SlimeLevel}");

        var artTop = Array.FindIndex(rows, r => r.Contains(art[0], StringComparison.Ordinal));
        var artBottom = Array.FindIndex(rows, artTop + 1, r => r.Contains(art[^1], StringComparison.Ordinal));
        artTop.Should().BeGreaterThan(0, "the slime's art is drawn");

        using (new AssertionScope())
        {
            rows[artTop - 1].TrimStart().Should().MatchRegex(Invariant($@"^{Regex.Escape(hp)} \[[#-]+\] HP(\s|$)"),
                "the row above the slime's head reads its HP value, then its bar, then the word HP");
            painted[artTop - 1].Should().Contain(colourCode + "[", "the slime's bar is drawn in the slime's own colour");

            var nameRow = Array.FindIndex(rows, r => r.Contains(name, StringComparison.Ordinal));
            nameRow.Should().Be(artBottom + 1, "the slime's name and level sit right below its art");
            if (nameRow == artBottom + 1)
            {
                var nameCentre = rows[nameRow].IndexOf(name, StringComparison.Ordinal) + (name.Length / 2.0);
                var artCentre = rows[artBottom].IndexOf(art[^1], StringComparison.Ordinal) + (art[^1].Length / 2.0);
                nameCentre.Should().BeApproximately(artCentre, 1.0, "the name is centred under the art");
                painted[nameRow].Should().Contain(colourCode + name, "the name is drawn in the slime's own colour");
            }
        }
    }

    [Theory]
    [InlineData(1000, "[##########]")]
    [InlineData(990, "[#########-]")]
    [InlineData(600, "[######----]")]
    [InlineData(599, "[#####-----]")]
    [InlineData(200, "[##--------]")]
    [InlineData(199, "[#---------]")]
    [InlineData(1, "[#---------]")]
    public void The_slime_hp_bar_lights_one_cell_per_full_tenth(int slimeHp, string bar)
    {
        const int maxHp = 1000;
        var state = HeroFacingASlime(slimeLevel: 3, damage: maxHp - slimeHp, slimeMaxHp: maxHp);

        Rows(Frame(state, color: false)).Should().Contain(r => r.Contains(Invariant($"{slimeHp}/{maxHp} {bar} HP"), StringComparison.Ordinal),
            "{0} of {1} HP draws {2}", slimeHp, maxHp, bar);
    }

    [Fact]
    public void A_slime_at_0_hp_draws_no_hp_row()
    {
        var maxHp = GameRules.SlimeMaxHp(3, SlimeDifficulty.Normal);
        var state = HeroFacingASlime(slimeLevel: 3, damage: maxHp);

        Rows(Frame(state, color: false)).Should().NotContain(r => r.Contains("] HP", StringComparison.Ordinal), "a felled slime leaves the arena");
    }

    [Fact]
    public void The_stats_row_shows_the_potions_as_a_count_and_the_dodge_as_a_chance()
    {
        var (events, _) = ReplayParity.CanonicalSession(seed: 7, heroName: "Aria");
        var state = FirstState(events, s => s.Potions > 0 && s.Potions < GameConstants.StartingPotions);
        var stats = HeroRow(Frame(state, color: false));
        // The slime's next attack rolls one turn later on the surge clock than the state shows: the hero acts first.
        var dodge = (int)Math.Round(GameRules.EffectiveDodge(state.Level, state.TurnsSinceLevelUp + 1) * 100, MidpointRounding.AwayFromZero);

        using (new AssertionScope())
        {
            stats.Should().Contain(Invariant($"Potions {state.Potions} "), "the potions left read as a number");
            stats.Should().Contain(Invariant($"Dodge chance {dodge}%"), "dodge is a passive chance, not a key, at the odds of the next roll");
        }
    }

    [Theory]
    [InlineData(0, 1, 100)] // no XP yet: all of level 1's 8 XP is still to earn
    [InlineData(1, 1, 38)] // 5 of 8: 37.5% left, rounded up
    [InlineData(2, 2, 90)] // 10 XP: 2 into level 2's span of 19 (8 to 27)
    [InlineData(5, 2, 11)] // 25 XP: 17 of 19, so 2 left, 10.5% rounded up
    [InlineData(43, 5, 2)] // 215 XP: 1 short of level 6 (216), out of a span of 91, 1.1% rounded up
    [InlineData(3, 1, 0)] // 15 XP still at level 1: a save that stops between a kill and its level-up reads 0%
    public void The_hero_row_reads_hp_then_level_with_the_share_of_its_xp_still_to_earn_rounded_up(int killedSlimeLevel, int heroLevel, int awayPercent)
    {
        var state = HeroAfterOneKill(killedSlimeLevel, heroLevel);
        state.Level.Should().Be(heroLevel, "the kill's XP puts the hero at this level");

        HeroRow(Frame(state, color: false)).Should().StartWith(
            Invariant($"   You: HP: {state.CurrentHp}/{state.MaxHp}   Lv {heroLevel} ({awayPercent}% away)   Potions "),
            "the row reads as the owner drew it: HP, then the level and how much of it is left to earn");
    }

    [Fact]
    public void The_streak_sits_beside_the_score_and_not_on_the_hero_row()
    {
        var (events, _) = ReplayParity.CanonicalSession(seed: 7, heroName: "Aria");
        var state = FirstState(events, s => s.Streak > 0);
        var rows = Rows(Frame(state, color: false));
        var streak = Invariant($"streak x{GameRules.StreakMultiplier(state.Streak):0.#}");

        using (new AssertionScope())
        {
            rows.Should().Contain(r => r.StartsWith("seed ", StringComparison.Ordinal) && r.EndsWith("   " + streak, StringComparison.Ordinal),
                "the streak sits on the summary row, after the score");
            HeroRow(Frame(state, color: false)).Should().NotContain("streak");
        }
    }

    [Fact]
    public void The_frame_draws_no_hero_bars()
    {
        var state = HeroFacingASlime(slimeLevel: 1, damage: 0);

        Frame(state, color: false).Should().NotContain("|#|").And.NotContain("| |").And.NotContain("XP",
            "the hero's HP and level live on the hero row; the owner removed the bars");
    }

    [Fact]
    public void Right_after_a_level_up_the_dodge_shown_is_the_next_attacks_22_percent_with_the_surge_label()
    {
        var state = HeroFacingASlime(slimeLevel: 1, damage: 0, levelsGained: 1);
        state.TurnsSinceLevelUp.Should().Be(0);

        var stats = HeroRow(Frame(state, color: false));

        stats.Should().Contain("Dodge chance 22% (surge!)", "the next attack rolls 2% base plus half the 40% surge");
    }

    [Fact]
    public void The_surge_label_follows_the_next_attacks_surge_clock()
    {
        var state = HeroFacingASlime(slimeLevel: 1, damage: 0, levelsGained: 1, idleTurns: 2);
        state.TurnsSinceLevelUp.Should().Be(2);

        var stats = HeroRow(Frame(state, color: false));

        stats.Should().Contain("Dodge chance 7%").And.NotContain("(surge!)", "the next attack rolls three turns after the level-up");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(42)]
    public void Every_row_of_every_turn_fits_80_columns_even_with_the_longest_name(ulong seed)
    {
        var longest = new string('W', GameConstants.MaxHeroNameLength);
        var (events, _) = ReplayParity.CanonicalSession(seed, longest);
        var player = new ReplayPlayer(events);

        for (var turn = 0; turn < player.TurnCount; turn++)
        {
            var state = player.StateAt(turn);
            var frame = new StringWriter();
            TurnView.Render(frame, state, player.NarrationAt(turn), player.FaceAt(turn), PlayCommand.ActionFooter(state), new RenderOptions(Color: true, ClearScreen: false));
            var slowestReplayFooter = ReplayCommand.Footer(turn, player.TurnCount, paused: false, ReplayController.MaxIntervalMs);
            TurnView.Render(frame, state, player.NarrationAt(turn), player.FaceAt(turn), slowestReplayFooter, new RenderOptions(Color: true, ClearScreen: false));
            foreach (var row in Rows(frame.ToString()).Select(r => AnsiCode().Replace(r, string.Empty)))
                row.Length.Should().BeLessThanOrEqualTo(ScreenColumns, "seed {0} turn {1} row \"{2}\" must not wrap", seed, turn, row);
        }
    }

    [Theory]
    [InlineData(7)]
    [InlineData(42)]
    public void The_frame_keeps_one_row_count_with_no_slime_at_full_hp_and_at_low_hp(ulong seed)
    {
        var (events, end) = ReplayParity.CanonicalSession(seed, heroName: "Aria");
        var noSlime = ReplayOracle.Fold(events.Take(1), () => new GameProjection());
        noSlime.HasSlime.Should().BeFalse("the first event starts the game before any slime spawns");
        var full = FirstState(events, s => s.HasSlime && s.CurrentHp == s.MaxHp);
        end.CurrentHp.Should().Be(0, "a canonical session ends with the hero fallen");

        var expected = Rows(Frame(full, color: false)).Length;
        Rows(Frame(noSlime, color: false)).Should().HaveCount(expected, "a frame with no slime keeps the full-HP frame's rows");
        Rows(Frame(end, color: false)).Should().HaveCount(expected, "a frame at 0 HP keeps the full-HP frame's rows");

        for (var step = 1; step <= events.Count; step++)
        {
            var state = ReplayOracle.Fold(events.Take(step), () => new GameProjection());
            Rows(Frame(state, color: false)).Should().HaveCount(expected,
                "step {0} (HP {1}/{2}, slime difficulty {3}) keeps the row count", step, state.CurrentHp, state.MaxHp, state.SlimeDifficulty);
        }
    }

    [Fact]
    public void A_turn_whose_two_entries_both_wrap_keeps_the_rows_of_an_empty_log()
    {
        var (_, state) = ReplayParity.CanonicalSession(seed: 7, heroName: "Aria");
        const string flavour = "the slime reconsiders every life choice that led it to this exact puddle.";
        BattleLogLine[] wrapped =
        [
            new("Crit hit for 120.", AnsiColor.BrightYellow, flavour),
            new("You take 22 damage.", AnsiColor.Red, flavour),
        ];

        var rows = Rows(Frame(state, color: false, wrapped));
        rows.Count(r => r.Trim() == flavour).Should().Be(2, "each entry's flavour is too long for its row and takes one of its own");

        rows.Should().HaveCount(Rows(Frame(state, color: false)).Length, "a log of two wrapped entries keeps the frame's height");
    }

    [Fact]
    public void The_action_footer_shows_the_crit_chance_of_the_heros_level()
    {
        var (_, state) = ReplayParity.CanonicalSession(seed: 7, heroName: "Aria");
        state.Level.Should().BeGreaterThan(GameConstants.StartingLevel, "a later level's chance differs from the base");

        var percent = (int)Math.Round(GameRules.CritChance(state.Level) * 100, MidpointRounding.AwayFromZero);

        PlayCommand.ActionFooter(state).Should().Contain(Invariant($"[C]ritical strike {percent}%"));
    }

    // The hero's row: it opens with "You: ".
    private static string HeroRow(string frame) =>
        Rows(frame).Single(r => r.TrimStart().StartsWith("You: ", StringComparison.Ordinal));

    // A hero who has killed one slime of killedSlimeLevel (0: none) and stands at heroLevel, facing a fresh slime. A kill
    // pays GameRules.KillXp of its slime's level, so the slime's level sets the hero's XP.
    private static GameProjection HeroAfterOneKill(int killedSlimeLevel, int heroLevel)
    {
        var payloads = new List<(string Kind, string Payload)>
        {
            GamePayloads.Write(new GameStartedPayload(Seed: 7, HeroName: "Aria")),
        };
        if (killedSlimeLevel > 0)
        {
            var slimeHp = GameRules.SlimeMaxHp(killedSlimeLevel, SlimeDifficulty.Normal);
            payloads.Add(GamePayloads.Write(new SlimeSpawnedPayload(killedSlimeLevel, slimeHp, SlimeDifficulty.Normal)));
            payloads.Add(GamePayloads.Write(new HeroActedPayload(HeroAction.Attack, 1.0, slimeHp, false, false, false)));
        }

        if (heroLevel > GameConstants.StartingLevel)
            payloads.Add(GamePayloads.Write(new HeroLeveledPayload(heroLevel, GameRules.HeroMaxHp(heroLevel))));
        payloads.Add(GamePayloads.Write(new SlimeSpawnedPayload(1, GameRules.SlimeMaxHp(1, SlimeDifficulty.Normal), SlimeDifficulty.Normal)));
        return ReplayOracle.Fold(payloads.Select((p, i) => Env(i + 1, p.Kind, p.Payload)), () => new GameProjection());
    }

    private static string Frame(GameProjection state, bool color, IReadOnlyList<BattleLogLine>? battleLog = null)
    {
        var writer = new StringWriter();
        TurnView.Render(writer, state, battleLog ?? [], SlimeFace.Normal, "footer", new RenderOptions(Color: color, ClearScreen: false));
        return writer.ToString();
    }

    // A hero facing a slime of the given level (slimeMaxHp overrides its HP) that has taken the given damage.
    // levelsGained levels arrive in one level-up. heroHp sets the hero's HP through a potion and one slime hit.
    // idleTurns hero actions that deal no damage follow.
    private static GameProjection HeroFacingASlime(
        int slimeLevel, int damage, int levelsGained = 0, int? slimeMaxHp = null, int? heroHp = null, int idleTurns = 0)
    {
        var level = GameConstants.StartingLevel + levelsGained;
        var payloads = new List<(string Kind, string Payload)>
        {
            GamePayloads.Write(new GameStartedPayload(Seed: 7, HeroName: "Aria")),
            GamePayloads.Write(new SlimeSpawnedPayload(slimeLevel, slimeMaxHp ?? GameRules.SlimeMaxHp(slimeLevel, SlimeDifficulty.Normal), SlimeDifficulty.Normal)),
        };
        if (levelsGained > 0)
            payloads.Add(GamePayloads.Write(new HeroLeveledPayload(level, GameRules.HeroMaxHp(level))));
        if (heroHp is { } hp)
        {
            payloads.Add(GamePayloads.Write(new HeroActedPayload(HeroAction.Potion, 0.0, 0, false, false, false)));
            payloads.Add(GamePayloads.Write(new SlimeActedPayload(Hit: true, GameRules.HeroMaxHp(level) - hp, false, false)));
        }

        if (damage > 0)
            payloads.Add(GamePayloads.Write(new HeroActedPayload(HeroAction.Attack, 1.0, damage, false, false, false)));
        for (var i = 0; i < idleTurns; i++)
            payloads.Add(GamePayloads.Write(new HeroActedPayload(HeroAction.Attack, 1.0, 0, false, false, false)));

        return ReplayOracle.Fold(payloads.Select((p, i) => Env(i + 1, p.Kind, p.Payload)), () => new GameProjection());
    }

    private static EventEnvelope Env(long sequence, string kind, string payload) => new()
    {
        Id = Invariant($"e{sequence}"),
        Sequence = sequence,
        OccurredAt = DateTimeOffset.UnixEpoch,
        StreamId = "s",
        Kind = kind,
        Payload = payload,
        SchemaVersion = GameEventKind.SchemaVersion,
    };

    private static string[] Rows(string frame) => [.. frame.Split('\n').Select(r => r.TrimEnd('\r'))];

    private static GameProjection FirstState(IReadOnlyList<EventEnvelope> events, Func<GameProjection, bool> match)
    {
        for (var step = 1; step <= events.Count; step++)
        {
            var state = ReplayOracle.Fold(events.Take(step), () => new GameProjection());
            if (match(state))
                return state;
        }

        throw new InvalidOperationException("no step of the session matches");
    }

    // An SGR escape: ESC, "[", digits and semicolons, "m".
    [GeneratedRegex(@"\x1B\[[0-9;]*m", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex AnsiCode();
}
