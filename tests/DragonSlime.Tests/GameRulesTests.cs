using DragonSlime.Engine;
using DragonSlime.Events;

namespace DragonSlime.Tests;

/*
  The named curves, pinned. These guard both correctness (the difficulty really does ramp to unwinnable)
  and the determinism choices (e.g., the dodge hard cap, the cube XP curve) that the goldens depend on.
*/
public sealed class GameRulesTests
{
    [Theory]
    [InlineData(1, 1L)]
    [InlineData(2, 8L)]
    [InlineData(3, 27L)]
    [InlineData(10, 1000L)]
    public void Total_xp_to_reach_a_level_is_its_cube(int level, long expected) =>
        GameRules.TotalXpToReach(level).Should().Be(expected);

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    [InlineData(27)]
    [InlineData(100)]
    public void Level_for_total_xp_inverts_the_cube(int level) =>
        GameRules.LevelForTotalXp(GameRules.TotalXpToReach(level)).Should().Be(level);

    [Fact]
    public void Hero_hp_and_attack_rise_every_level()
    {
        for (var level = 1; level < 50; level++)
        {
            GameRules.HeroMaxHp(level + 1).Should().BeGreaterThan(GameRules.HeroMaxHp(level));
            GameRules.HeroAttackBase(level + 1).Should().BeGreaterThan(GameRules.HeroAttackBase(level));
        }
    }

    [Fact]
    public void Effective_dodge_never_exceeds_the_hard_cap()
    {
        for (var level = 1; level <= 100; level++)
        {
            for (var turnsSinceLevelUp = 0; turnsSinceLevelUp <= 20; turnsSinceLevelUp++)
                GameRules.EffectiveDodge(level, turnsSinceLevelUp).Should().BeLessThanOrEqualTo(0.75);
        }
    }

    [Fact]
    public void The_surge_decays_after_a_level_up()
    {
        // Strictly decreasing as turns pass (until it underflows to the base dodge).
        GameRules.LevelUpSurge(0).Should().BeGreaterThan(GameRules.LevelUpSurge(1));
        GameRules.LevelUpSurge(1).Should().BeGreaterThan(GameRules.LevelUpSurge(2));
    }

    [Fact]
    public void Difficulty_ramps_until_a_single_hit_can_one_shot_expected_hp()
    {
        var becomesUnwinnable = Enumerable.Range(1, 200)
            .Any(slimeLevel => GameRules.SlimeDamage(slimeLevel, SlimeDifficulty.Normal) >= GameRules.ExpectedHeroHp(slimeLevel));
        becomesUnwinnable.Should().BeTrue("the game must become mathematically unwinnable as levels climb");
    }

    [Fact]
    public void A_no_damage_streak_pays_more_and_caps()
    {
        GameRules.KillScore(5, streak: 3, SlimeDifficulty.Normal).Should().BeGreaterThan(GameRules.KillScore(5, streak: 0, SlimeDifficulty.Normal));
        GameRules.StreakMultiplier(1000).Should().Be(4.0); // hard cap
    }

    [Theory]
    [InlineData(1, 0.30)]
    [InlineData(5, 0.34)]
    [InlineData(11, 0.40)]
    [InlineData(20, 0.49)]
    [InlineData(21, 0.50)] // the boundary: the first level at the cap
    [InlineData(40, 0.50)]
    public void Crit_chance_starts_at_30_percent_gains_1_percent_a_level_and_caps_at_50(int level, double expected) =>
        GameRules.CritChance(level).Should().BeApproximately(expected, 1e-9);
}
