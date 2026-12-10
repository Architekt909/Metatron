namespace MetatronGameKit.Rng;

/*
  SplitMix64Rng — a tiny, fixed-algorithm pseudo-random generator owned by the sample kit.

  Lifted (algorithm + rationale) from DragonSlime's DeterministicRng
  (samples/DragonSlime/Engine/DeterministicRng.cs) — see ADR-0080 for why the original stays put. This
  kit copy adds one thing DragonSlime did by hand: DeriveChild(salt), a keyed way to fan one campaign
  seed into independent sub-streams (per chapter, per subsystem) without them sharing draws.

  WHY NOT System.Random?
  ----------------------
  Replay parity is the whole point of these samples: the same seed must produce a byte-identical event
  stream on Windows, macOS, and Linux, today and after a .NET upgrade. System.Random gives NO such
  promise — its algorithm is an implementation detail that HAS changed between runtime versions. Tying
  goldens to it would be tying them to the runtime. So the kit owns the generator.

  This is SplitMix64 (Steele/Lea/Vigna): a 64-bit counter run through a strong finalizer. Dead simple,
  fast, excellent statistical quality for a game, and — crucially — its output is a pure function of the
  seed and the number of draws. Identical everywhere, forever.

  Determinism rules this class quietly enforces:
    * integer ops + one multiply by an exact power of two (2^-53) to make a double — no platform float paths;
    * unsigned wraparound arithmetic (the C# default for ulong) is part of the algorithm, not a bug.

  The caller draws from this in a fixed order. Order is part of the contract: swap two draws and you get
  a different — but still deterministic — universe.
*/
internal sealed class SplitMix64Rng
{
    // The golden-ratio-derived odd increment ("gamma") from the reference SplitMix64. Any odd constant
    // works; this is the published one, kept so our stream matches the well-known algorithm exactly.
    private const ulong Increment = 0x9E3779B97F4A7C15UL;

    // The construction seed, retained so DeriveChild is a pure function of (seed, salt) regardless of how
    // many draws this generator has already made.
    private readonly ulong _seed;
    private ulong _state;

    internal SplitMix64Rng(ulong seed)
    {
        _seed = seed;
        _state = seed;
    }

    // One SplitMix64 step: bump the counter, then avalanche it. The finalizer scatters even a sequential
    // counter into well-distributed 64-bit values.
    internal ulong NextUInt64()
    {
        _state += Increment;
        return Avalanche(_state);
    }

    // A double in [0, 1). Take the top 53 bits (a double's mantissa width) and scale by exactly 2^-53.
    // Multiplying by an exact power of two is the only floating-point op here and is identical on every
    // IEEE-754 platform — no rounding ambiguity, so no cross-platform drift.
    internal double NextUnit() => (NextUInt64() >> 11) * (1.0 / (1UL << 53));

    // A double in [min, max). Single multiply + add over the unit value — deterministic.
    internal double NextDouble(double min, double max) => min + (NextUnit() * (max - min));

    // True with probability p. Drawing a unit and comparing keeps the draw count predictable (exactly one
    // draw), which keeps the fixed-order contract easy to reason about.
    internal bool Chance(double probability) => NextUnit() < probability;

    // A uniform int in [0, exclusiveUpperBound). Scaling the unit value avoids modulo bias and stays in
    // float space we already proved deterministic. NextUnit() < 1, so the product never reaches the bound.
    internal int NextInt(int exclusiveUpperBound)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(exclusiveUpperBound);
        return (int)(NextUnit() * exclusiveUpperBound);
    }

    /*
      DeriveChild — fan this generator's seed into an independent sub-stream keyed by `salt`.

      WHY: the campaign RNG must never be shared across subsystems that draw at independent rates (e.g.
      the map generator for chapter 3 vs. chapter 4), or a change in one would ripple into the others and
      break replay. Instead we derive a fresh generator whose seed is a well-scattered function of this
      generator's construction seed and the salt.

      HOW it stays independent: `_seed + salt * Increment` maps distinct salts to distinct values (Increment
      is odd, so multiplication by it is a bijection mod 2^64; adding _seed preserves distinctness), and the
      SplitMix64 finalizer is itself a bijection that avalanches those values far apart in the 64-bit output
      space. So DeriveChild(0), DeriveChild(1), … yield uncorrelated child seeds — the standard way to split
      a seed into per-subsystem generators. Using _seed (not the live _state) makes the result independent of
      how many draws the parent has taken.
    */
    internal SplitMix64Rng DeriveChild(ulong salt) => new(Avalanche(_seed + (salt * Increment)));

    // The SplitMix64 finalizer (avalanche): two xor-shift-multiplies and a final xor-shift, with the
    // reference constants. A bijection on 64 bits — used both to produce each draw and to scatter child seeds.
    private static ulong Avalanche(ulong z)
    {
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}
