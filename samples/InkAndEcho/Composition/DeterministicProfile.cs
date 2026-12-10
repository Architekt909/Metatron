using System.Globalization;
using Metatron;
using Metatron.Testing;

namespace InkAndEcho.Composition;

/*
  DeterministicProfile — the frozen clock + monotonic ids + seed-derived run id that make a run byte-identical
  everywhere. The selfcheck and the goldens depend on this: with a ManualClock that never advances and ids of
  the form evt-1, evt-2, …, the only thing that varies the event stream is the seed. (Interactive play uses a
  real clock + GUID ids instead; determinism is a testing property, not a play requirement.)
*/
internal static class DeterministicProfile
{
    // Frozen — never advanced. occurred_at is identical on every event, so it can't perturb a golden.
    private static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private const string IdPrefix = "evt-";

    internal static IClock NewClock() => new ManualClock(Epoch);

    internal static IIdGenerator NewIds() => new MonotonicIdGenerator(IdPrefix);

    // Seed-derived so a canonical run's correlation id is itself a pure function of the seed.
    internal static string RunId(ulong seed) => "ie-" + seed.ToString(CultureInfo.InvariantCulture);
}
