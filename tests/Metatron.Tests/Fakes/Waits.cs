namespace Metatron.Tests.Fakes;

/// <summary>
/// The bounds the concurrency tests wait with. Background work in these tests (a notifier's drainer, a channel's
/// consumer) runs on the thread pool, which a CPU-saturated parallel suite can starve for seconds while the code works
/// correctly, so a wait that must complete is bounded only generously, and a wait that must not complete is probed
/// briefly.
/// </summary>
internal static class Waits
{
    /// <summary>
    /// The ceiling on every wait that must complete. It only bounds a genuinely broken build, never the expected path,
    /// so it is set far above any healthy wait: a tight ceiling would turn scheduling starvation into a false failure.
    /// </summary>
    internal static readonly TimeSpan HangCeiling = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long a wait that must NOT complete is given before the test concludes it is blocked. A pass on a correct
    /// build never depends on it: the blocked wait cannot complete until the test releases it.
    /// </summary>
    internal static readonly TimeSpan BlockedProbe = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Waits until <paramref name="condition"/> holds, and throws a <see cref="TimeoutException"/> naming
    /// <paramref name="what"/> if it has not held within <see cref="HangCeiling"/>.
    /// </summary>
    internal static void Until(Func<bool> condition, string what)
    {
        // SpinWait.SpinUntil spins briefly, then yields and sleeps between checks, so a long wait does not burn the
        // core the background work it is waiting for needs.
        if (!SpinWait.SpinUntil(condition, HangCeiling))
            throw new TimeoutException($"Condition not reached within {HangCeiling}: {what}");
    }
}
