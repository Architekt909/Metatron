using DragonSlime.Cli;
using DragonSlime.Engine;
using DragonSlime.Projection;
using DragonSlime.Verification;
using Metatron.Testing;

namespace DragonSlime.Tests;

/*
  The projection's progress through the hero's current level: a fresh hero holds 0 XP of the XP that reaches
  level 2, and at the end of every turn the progress lies between 0 and the level's span.
*/
public sealed class ProjectionXpTests
{
    [Fact]
    public void A_fresh_hero_has_0_xp_into_its_level_of_the_xp_that_reaches_level_2()
    {
        var (events, _) = ReplayParity.CanonicalSession(seed: 7, heroName: "Aria");
        var fresh = ReplayOracle.Fold(events.Take(1), () => new GameProjection());

        fresh.Level.Should().Be(GameConstants.StartingLevel);
        fresh.TotalXp.Should().Be(0);
        fresh.XpIntoLevel.Should().Be(0, "a fresh hero has earned nothing yet");
        fresh.XpForThisLevel.Should().Be(GameRules.TotalXpToReach(GameConstants.StartingLevel + 1));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(42)]
    public void At_the_end_of_every_turn_the_xp_into_the_level_lies_within_the_level(ulong seed)
    {
        // Turn-end states only: inside a turn, a kill's XP folds in one event before its level-up.
        var (events, _) = ReplayParity.CanonicalSession(seed, heroName: "Aria");
        var player = new ReplayPlayer(events);

        for (var turn = 0; turn < player.TurnCount; turn++)
        {
            var state = player.StateAt(turn);
            state.XpIntoLevel.Should().BeInRange(0, state.XpForThisLevel - 1,
                "turn {0} at level {1} with {2} XP", turn, state.Level, state.TotalXp);
        }
    }
}
