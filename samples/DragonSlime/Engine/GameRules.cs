using DragonSlime.Events;

namespace DragonSlime.Engine;

/*
  GameRules — the pure math of "Slime & Sequence". Every rule here is a deterministic function of its
  inputs: no clock, no state, and no RNG except the one DrawDifficulty is handed. The engine layers the rest of
  the RNG on top (a damage roll, a crit gamble); this file answers "given a level and a difficulty, what is the
  curve?".

  The named curves are the public, teachable part of the design; the constants are starting points tuned
  by feel. The shape we want: storybook-easy at low levels, smoothly impossible at high levels — so the
  game always ends, and the death is earned by the math, not a coin flip.

  Determinism — why there is not a single Math.Pow() in this file:
    Math.Pow is not guaranteed bit-identical across OS/CPU/runtime. Any power that then feeds an int/long
    rounding boundary could round differently on Windows vs Linux and split the cross-platform goldens.
    So every "power" here is expressed in a provably-portable way:
      * L^3            -> integer multiply (exact)
      * mL^1.5         -> mL * sqrt(mL); Math.Sqrt is `IEEE-754` correctly-rounded => identical everywhere
      * 0.5^n (decay)  -> Math.ScaleB(1, -n) = 2^-n exactly
*/
internal static class GameRules
{
    // ---- A hard safety net: every session must terminate. The difficulty curve guarantees death long
    //      before this, but a mis-tuned constant must never spin forever. The engine forces a death here. ----
    internal const int MaxTurns = 100_000;

    // ---- Hero growth ----
    internal const int BaseMaxHp = 100;
    internal const int HpPerLevel = 15;
    internal const int BaseAttack = 8;
    internal const int AttackPerLevel = 4;

    // Pokemon "medium-fast" leveling: total XP to reach level L is L^3. So the gap to the next level widens and
    // early levels fly by while later ones drag — a familiar, satisfying curve. Integer cube => exact.
    internal static long TotalXpToReach(int level) => (long)level * level * level;

    // Largest level L (>=1) whose cumulative L^3 threshold is covered by totalXp. Bounded loop: totalXp
    // grows slowly (a few XP per kill) so L stays small.
    internal static int LevelForTotalXp(long totalXp)
    {
        if (totalXp < TotalXpToReach(2))
            return 1;
        var level = 1;
        while (TotalXpToReach(level + 1) <= totalXp)
            level++;
        return level;
    }

    internal static int HeroMaxHp(int level) => BaseMaxHp + ((level - 1) * HpPerLevel);

    internal static int HeroAttackBase(int level) => BaseAttack + (level * AttackPerLevel);

    // ---- Attack roll & critical strike ----
    internal const double AttackRollMin = 0.85; // every swing lands for 85-100% of base — never a pure whiff
    internal const double AttackRollMax = 1.00;
    // The gamble: a "critical strike" action succeeds 30% of the time at level 1, gains 1% per level, and
    // stops at 50%. A flat chance made a crit worth about the same as a plain attack, so growth is what
    // makes the gamble worth taking.
    internal const double CritChanceBase = 0.30;
    internal const double CritChancePerLevel = 0.01;
    internal const double CritChanceCap = 0.50;
    internal const double CritMultiplierMin = 1.8;
    internal const double CritMultiplierMax = 2.2;
    internal const double GlanceMultiplier = 0.5; // ...and only a glancing half on failure (risk/reward)

    // Level 1 is the base; each later level adds CritChancePerLevel until the cap (level 21 and up).
    internal static double CritChance(int level) =>
        Math.Min(CritChanceCap, CritChanceBase + (CritChancePerLevel * (level - 1)));

    // ---- Dodge & the level-up surge ----
    // Base dodge creeps up 1% per level to a hard 20% floor-of-usefulness cap. On level-up the hero gets a
    // brief 40% surge that halves every turn (the "I just leveled, I feel invincible" window), and the
    // total is hard-capped at 75% so the hero is never untouchable. Mitigation (half-damage on a landed
    // hit) rides the same decaying surge.
    internal const double DodgePerLevel = 0.01;
    internal const double BaseDodgeCap = 0.20;
    internal const double SurgeInitial = 0.40;
    internal const double DodgeHardCap = 0.75;

    internal static double BaseDodge(int level) => Math.Min(BaseDodgeCap, DodgePerLevel * level);

    internal static double LevelUpSurge(int turnsSinceLevelUp)
    {
        if (turnsSinceLevelUp < 0)
            return 0.0;
        // 0.40 * 0.5^turns. ScaleB(1, -turns) is 2^-turns exactly (and underflows cleanly to 0 when the
        // surge has long since decayed away), so this is identical on every platform.
        return SurgeInitial * Math.ScaleB(1.0, -turnsSinceLevelUp);
    }

    internal static double EffectiveDodge(int level, int turnsSinceLevelUp) =>
        Math.Min(DodgeHardCap, BaseDodge(level) + LevelUpSurge(turnsSinceLevelUp));

    internal static double MitigationChance(int turnsSinceLevelUp) =>
        Math.Min(DodgeHardCap, LevelUpSurge(turnsSinceLevelUp));

    // ---- Slime stats ----
    // HP is superlinear (coefficient * mL^1.5): slimes get spongier faster than they get numerous, so fights
    // lengthen as you climb — more turns exposed per kill, which is what eventually gets you killed.
    internal const double SlimeHpCoefficient = 6.0;

    internal static int SlimeMaxHp(int slimeLevel, SlimeDifficulty difficulty) =>
        RoundToInt(SlimeHpCoefficient * slimeLevel * Math.Sqrt(slimeLevel) * FactorsOf(difficulty).Hp);

    // The key difficulty lever (see the ADR): slime damage is tuned to the player's expected HP at the
    // slime's level, not their actual HP, times a fraction that ramps from a gentle 8% upward. Past a point
    // the fraction crosses what the hero can heal/out-DPS, so survival becomes impossible on a smooth curve
    // rather than a cliff. Capped well above 1.0 so a single hit can one-shot at the very top.
    internal const double DmgFractionBase = 0.08;
    internal const double DmgFractionPerLevel = 0.03;
    internal const double DmgFractionCap = 2.0;

    internal static double DamageFraction(int slimeLevel) =>
        Math.Min(DmgFractionCap, DmgFractionBase + (DmgFractionPerLevel * (slimeLevel - 1)));

    internal static int ExpectedHeroHp(int slimeLevel) => HeroMaxHp(slimeLevel);

    internal static int SlimeDamage(int slimeLevel, SlimeDifficulty difficulty) =>
        RoundToInt(ExpectedHeroHp(slimeLevel) * DamageFraction(slimeLevel) * FactorsOf(difficulty).Attack);

    // Slimes grow more accurate with level, capped so dodging always has a sliver of value.
    internal const double SlimeHitChanceBase = 0.5;
    internal const double SlimeHitChancePerLevel = 0.02;
    internal const double SlimeHitChanceCap = 0.95;

    internal static double SlimeHitChance(int slimeLevel) =>
        Math.Min(SlimeHitChanceCap, SlimeHitChanceBase + (SlimeHitChancePerLevel * slimeLevel));

    // ---- Rewards ----
    internal const double KillXpPerLevel = 5.0;
    internal const double KillScorePerLevelSquared = 10.0;

    internal static long KillXp(int slimeLevel, SlimeDifficulty difficulty) =>
        RoundToLong(KillXpPerLevel * slimeLevel * FactorsOf(difficulty).Reward);

    internal static long BaseKillScore(int slimeLevel) => RoundToLong(KillScorePerLevelSquared * slimeLevel * slimeLevel);

    // No-damage streak multiplier (a fun, optional flair): clear a slime without taking a scratch and your
    // kill score multiplier climbs +0.5 per clean kill, capped at 4x. One hit taken resets it. Rewards the
    // surge-window aggression and gives a reason to dodge.
    internal const double StreakMultStep = 0.5;
    internal const double StreakMultCap = 4.0;

    internal static double StreakMultiplier(int streak) =>
        Math.Min(StreakMultCap, 1.0 + (StreakMultStep * Math.Max(0, streak)));

    internal static long KillScore(int slimeLevel, int streak, SlimeDifficulty difficulty) =>
        RoundToLong(BaseKillScore(slimeLevel) * StreakMultiplier(streak) * FactorsOf(difficulty).Reward);

    // ---- Slime difficulty ----
    // Each difficulty's spawn weight, in draw order.
    internal static IReadOnlyList<(SlimeDifficulty Difficulty, int Weight)> SpawnOdds { get; } =
        [(SlimeDifficulty.Easy, 30), (SlimeDifficulty.Normal, 50), (SlimeDifficulty.Hard, 20)];

    // The weights' sum.
    internal static int SpawnOddsTotal { get; } = SpawnOdds.Sum(odds => odds.Weight);

    private static readonly DifficultyFactors EasyFactors = new(Hp: 0.75, Attack: 0.80, Reward: 0.75);
    private static readonly DifficultyFactors NormalFactors = new(Hp: 1.0, Attack: 1.0, Reward: 1.0);
    private static readonly DifficultyFactors HardFactors = new(Hp: 1.30, Attack: 1.25, Reward: 1.5);

    // One draw below SpawnOddsTotal.
    internal static SlimeDifficulty DrawDifficulty(DeterministicRng rng)
    {
        ArgumentNullException.ThrowIfNull(rng);
        return DifficultyForDraw(rng.NextInt(SpawnOddsTotal));
    }

    // The difficulty a draw in [0, SpawnOddsTotal) lands on, with the weights laid end to end in SpawnOdds order:
    // each weight but the last takes its share off the draw until the draw falls below 0. The bound check leaves the
    // last weight the rest. O(number of difficulties).
    internal static SlimeDifficulty DifficultyForDraw(int draw)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(draw);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(draw, SpawnOddsTotal);
        for (var i = 0; i < SpawnOdds.Count - 1; i++)
        {
            draw -= SpawnOdds[i].Weight;
            if (draw < 0)
                return SpawnOdds[i].Difficulty;
        }

        return SpawnOdds[^1].Difficulty;
    }

    // Normal's factors are 1.0, so a Normal slime's curves are the level curves unchanged.
    internal static DifficultyFactors FactorsOf(SlimeDifficulty difficulty) => difficulty switch
    {
        SlimeDifficulty.Easy => EasyFactors,
        SlimeDifficulty.Normal => NormalFactors,
        SlimeDifficulty.Hard => HardFactors,
        _ => throw new ArgumentOutOfRangeException(nameof(difficulty), difficulty, "not a slime difficulty"),
    };

    // ---- Rounding: the single real->integer boundary ----
    // Round-half-away-from-zero is the "round()" a designer means, and Math.Round is deterministic across
    // platforms for a given double. Applied once, where a real number becomes HP/damage/score.
    internal static int RoundToInt(double value) => (int)Math.Round(value, MidpointRounding.AwayFromZero);

    internal static long RoundToLong(double value) => (long)Math.Round(value, MidpointRounding.AwayFromZero);
}

// How a difficulty scales a slime's curves: Hp its max HP, Attack its damage, Reward its kill XP and kill score. Each
// curve multiplies its unrounded value by the factor and rounds once.
internal sealed record DifficultyFactors(double Hp, double Attack, double Reward);
