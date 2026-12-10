namespace DragonSlime.Engine;

/*
  GameConstants — the handful of tuning knobs that aren't curves. Curves live in GameRules; these are the
  flat starting values and the auto-player's policy. All deliberately in one place so a designer can tweak
  feel without spelunking.
*/
internal static class GameConstants
{
    // The hero starts at level 1 (GameProjection.Reset() and ApplyGameStarted both key off this).
    internal const int StartingLevel = 1;

    // The hero starts with three full-heal potions.
    internal const int StartingPotions = 3;

    // Hero names are user input: cap the length so the HUD layout can't be blown out. (Control/ANSI
    // characters are stripped separately, at the input boundary — see the CLI.)
    internal const int MaxHeroNameLength = 24;

    // ---- Deterministic auto-player policy ----
    // Drink a potion when below this fraction of max HP and at least one potion remains.
    internal const double PotionHpThreshold = 0.35;

    // Otherwise attempt a critical strike this often; else a normal attack. Drawn from a separate policy
    // RNG (seeded from the master seed) so decisions are reproducible without perturbing the outcome RNG.
    internal const double CritPolicyChance = 0.25;

    // Salt mixed into the master seed to derive the policy RNG stream — keeps "what the auto-player decides"
    // independent of "how a turn resolves," while both stay a pure function of the one logged seed.
    internal const ulong PolicySeedSalt = 0x5DEECE66DUL;

    // Salt mixed into the seed to derive the flavor-text RNG stream, so a session's cosmetic flavor lines
    // are reproducible from the same seed on both `play` and `replay` without perturbing the outcome RNG.
    internal const ulong FlavorSeedSalt = 0xF1A0F1A0UL;
}
