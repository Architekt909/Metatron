using System.Globalization;
using Metatron;
using Metatron.Testing;

namespace DragonSlime.Composition;

/*
  DeterministicProfile — the wiring used whenever a session must be reproducible: the self-check harness and
  the committed goldens. It is the "deterministic" half of the lesson that the composition root teaches; the
  "real" half (a wall-clock and random ids) is in StoreComposition for `play`.

  Two ports decide whether two runs of the same seed are byte-identical: IClock (stamps OccurredAt) and
  IIdGenerator (stamps Id). We pin both:

    * A ManualClock that we never advance — so every event's OccurredAt is the same fixed instant. Why not
      a ticking clock? Because the self-check compares a run on the real SQLite store against a re-run on an
      in-memory store, and a clock that advanced per UtcNow read could be read a different number of times by
      two different store implementations. A frozen clock is identical regardless. (Realistic timestamps are
      `play`'s job; reproducibility is this profile's job.)
    * A MonotonicIdGenerator with a fixed prefix -> evt-1, evt-2, ... identical across runs.

  The sessionId (used as streamId AND correlationId on every event) is derived from the seed, so even the
  stream identity is reproducible. Everything a trace contains is thus a pure function of the one seed.
*/
internal static class DeterministicProfile
{
    // A fixed, arbitrary instant. Frozen — never advanced. (Value is cosmetic; only its stability matters.)
    internal static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    internal const string IdPrefix = "evt-";

    internal static string SessionId(ulong seed) => string.Create(CultureInfo.InvariantCulture, $"ds-{seed}");

    #region scenario-deterministic-ports
    internal static IClock NewClock() => new ManualClock(Epoch);

    internal static IIdGenerator NewIds() => new MonotonicIdGenerator(IdPrefix);
    #endregion
}
