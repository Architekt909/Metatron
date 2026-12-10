using System.Text.Json;
using DragonSlime.Composition;
using DragonSlime.Engine;
using DragonSlime.Events;
using DragonSlime.Projection;
using Metatron.Testing;

namespace DragonSlime.Tests;

/*
  The crit gamble through the engine: the chance the engine draws against is the hero's level-based chance,
  not a flat one. A scripted outcome is not possible (the engine owns its generator), so we search for a seed
  whose crit draw lands between the new level-1 chance (0.30) and the old flat chance (0.35). A probe generator of the
  same seed rebuilds the draws: GameRules.DrawDifficulty at each spawn, then each turn's own draws.
*/
public sealed class CritByLevelTests
{
    // The seeds a search walks, from 1 upward.
    private const ulong SeedSearchLimit = 10_000;

    [Fact]
    public void A_level_1_crit_draw_in_0_30_to_0_35_fails_because_the_chance_is_0_30()
    {
        var seed = FindSeedWhoseCritDrawIsBetween(0.30, 0.35);

        PlayOneCritTurn(seed).Should().BeFalse("a draw of 0.30 or more misses a 30% chance");
    }

    [Fact]
    public void A_level_1_crit_draw_below_0_30_succeeds()
    {
        var seed = FindSeedWhoseCritDrawIsBetween(0.0, 0.30);

        PlayOneCritTurn(seed).Should().BeTrue("a draw under 0.30 hits a 30% chance");
    }

    [Fact]
    public void A_successful_crit_pays_1_8_to_2_2_times_and_a_failed_crit_is_exactly_the_glance()
    {
        var successes = 0;
        var failures = 0;
        var successesOffAFixedDouble = 0;
        for (ulong seed = 1; seed <= 300; seed++)
        {
            var (roll, damage, crit) = PlayOneCritTurnDetail(seed);
            var attackBase = GameRules.HeroAttackBase(1);
            if (crit)
            {
                successes++;
                // The boundary at each end: the rounded 1.8x and the rounded 2.2x are both allowed.
                damage.Should().BeInRange(
                    GameRules.RoundToInt(attackBase * roll * GameRules.CritMultiplierMin),
                    GameRules.RoundToInt(attackBase * roll * GameRules.CritMultiplierMax));
                if (damage != GameRules.RoundToInt(attackBase * roll * 2.0))
                    successesOffAFixedDouble++;
            }
            else
            {
                failures++;
                damage.Should().Be(GameRules.RoundToInt(attackBase * roll * GameRules.GlanceMultiplier));
            }
        }

        successes.Should().BeGreaterThan(0);
        failures.Should().BeGreaterThan(0);
        successesOffAFixedDouble.Should().BeGreaterThan(0, "the multiplier is random, not a fixed 2.0");
    }

    [Fact]
    public void A_level_2_hero_crits_at_the_level_2_chance_of_0_31_not_the_level_1_chance_of_0_30()
    {
        // A seed whose plain attacks take the hero to level 2, and whose next crit draw is in [0.30, 0.31), which a 0.31
        // chance accepts and a 0.30 chance rejects.
        for (ulong seed = 1; seed < SeedSearchLimit; seed++)
        {
            var (engine, critDraw) = Level2HeroAndItsNextCritDraw(seed);
            if (engine is null || critDraw < 0.30 || critDraw >= 0.31)
                continue;

            engine.State.Level.Should().Be(2, "seed {0}: the setup is a level-2 hero", seed);

            engine.PlayTurn(HeroAction.Crit);
            var acted = engine.LastTurnEvents.First(e => e.Kind == "hero.acted");
            using var payload = JsonDocument.Parse(acted.Payload);
            payload.RootElement.GetProperty("crit").GetBoolean().Should().BeTrue("seed {0}: a draw of {1} hits a 31% chance", seed, critDraw);
            return;
        }

        throw new InvalidOperationException("no seed below the search limit has a level-2 hero whose crit draw is in [0.30, 0.31)");
    }

    private static ulong FindSeedWhoseCritDrawIsBetween(double lowInclusive, double highExclusive)
    {
        for (ulong seed = 1; seed < SeedSearchLimit; seed++)
        {
            // Start draws the first slime's difficulty; the crit turn draws the attack roll, then the crit gamble.
            var probe = new DeterministicRng(seed);
            GameRules.DrawDifficulty(probe);
            probe.NextUnit();
            var critDraw = probe.NextUnit();
            if (critDraw >= lowInclusive && critDraw < highExclusive)
                return seed;
        }

        throw new InvalidOperationException("no seed below the search limit puts the crit draw in the range");
    }

    // An engine on the seed whose plain attacks have just taken a living hero to level 2, and the crit gamble draw its
    // next crit turn makes; (null, 0) when the hero dies first or levels past 2. The draws are rebuilt from the log on
    // a probe generator of the same seed.
    private static (GameEngine? Engine, double CritDraw) Level2HeroAndItsNextCritDraw(ulong seed)
    {
        var log = new InMemoryEventLog(DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        var engine = new GameEngine(log, new GameProjection(), new DeterministicRng(seed), "ds", seed, "Hero");
        engine.Start();
        while (!engine.IsOver && engine.State.Level < 2)
            engine.PlayTurn(HeroAction.Attack);
        if (engine.IsOver || engine.State.Level != 2)
            return (null, 0);

        var probe = new DeterministicRng(seed);
        foreach (var e in log.ReadFrom(0))
        {
            switch (GamePayloads.Read(e))
            {
                case SlimeSpawnedPayload spawned:
                    if (GameRules.DrawDifficulty(probe) != spawned.Difficulty)
                        throw new InvalidOperationException($"seed {seed}: the probe's draw disagrees with the spawn at sequence {e.Sequence}");
                    break;
                case HeroActedPayload:
                    probe.NextUnit(); // a plain attack's roll
                    break;
                case SlimeActedPayload slime:
                    probe.NextUnit(); // hit
                    if (slime.Hit)
                    {
                        probe.NextUnit(); // dodge
                        if (!slime.DodgedByHero)
                            probe.NextUnit(); // mitigation
                    }

                    break;
                default:
                    break;
            }
        }

        probe.NextUnit(); // the crit turn's attack roll
        return (engine, probe.NextUnit());
    }

    // Starts a game at level 1, plays one crit turn, and says whether the logged hero.acted was a crit success.
    private static bool PlayOneCritTurn(ulong seed) => PlayOneCritTurnDetail(seed).Crit;

    private static (double Roll, int Damage, bool Crit) PlayOneCritTurnDetail(ulong seed)
    {
        var log = new InMemoryEventLog(DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        var engine = new GameEngine(log, new GameProjection(), new DeterministicRng(seed), "ds", seed, "Hero");
        engine.Start();
        engine.PlayTurn(HeroAction.Crit);

        var acted = engine.LastTurnEvents.First(e => e.Kind == "hero.acted");
        using var payload = JsonDocument.Parse(acted.Payload);
        var root = payload.RootElement;
        return (root.GetProperty("roll").GetDouble(), root.GetProperty("damage").GetInt32(), root.GetProperty("crit").GetBoolean());
    }
}
