namespace DragonSlime.Engine;

/*
  DeterministicRng — a tiny, fixed-algorithm pseudo-random generator owned by the sample.

  WHY NOT System.Random?
  ----------------------
  Replay parity is the whole point of this sample: the same seed must produce a byte-identical event
  stream on Windows, macOS, and Linux, today and after a .NET upgrade. System.Random gives NO such
  promise — its algorithm is an implementation detail that HAS changed between runtime versions, and the
  seedless shared instance differs per run. Tying our goldens to it would be tying them to the runtime.

  So we own the generator. This is SplitMix64 (Steele/Lea/Vigna) — a 64-bit counter run through a strong
  finalizer. It is dead simple, fast, has excellent statistical quality for a game, and — crucially —
  its output is a pure function of the seed and the number of draws. Identical everywhere, forever.

  Determinism rules this class quietly enforces:
    * integer ops + one multiply by an exact power of two (2^-53) to make a double — no platform-specific
      float paths;
    * unsigned wraparound arithmetic (the C# default for ulong) is part of the algorithm, not a bug.

  The caller (GameEngine) draws from this in a fixed order each turn. Order is part of the contract: swap
  two draws and you get a different — but still deterministic — universe. The seed is logged in
  `game.started`, so any session can be regrown from that one number.
*/
internal sealed class DeterministicRng
{
    // The golden-ratio-derived odd increment from the reference SplitMix64. Any odd constant works; this
    // is the published one, kept so our stream matches the well-known algorithm exactly.
    private const ulong Increment = 0x9E3779B97F4A7C15UL;

    private ulong _state;

    internal DeterministicRng(ulong seed) => _state = seed;

    // One SplitMix64 step: bump the counter, then avalanche it through two xor-shift-multiplies and a
    // final xor-shift. The shifts/multipliers are the reference constants; together they scatter even a
    // sequential counter into well-distributed 64-bit values.
    internal ulong NextUInt64()
    {
        _state += Increment;
        var z = _state;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    // A double in [0, 1). Take the top 53 bits (the mantissa width of a double) and scale by exactly
    // 2^-53. Multiplying by an exact power of two is the one floating-point op here and is identical on
    // every `IEEE-754` platform — no rounding ambiguity, so no cross-platform drift.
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
}
