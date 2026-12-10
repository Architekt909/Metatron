using InkAndEcho.Verification;

namespace InkAndEcho.Tests;

/*
  The whole run loop, proven on the in-memory log: the AutoScribe drives a campaign to a terminal state, the
  fold is exact (P1), and the event stream is a pure function of the seed (P2). The heavy sweep is a Property
  test (full gate); a pinned-seed check runs on every commit.
*/
public sealed class EngineTests
{
    [Fact]
    public void A_run_terminates_with_fold_parity_and_determinism_on_pinned_seeds()
    {
        foreach (var seed in new ulong[] { 1, 7, 42, 20260713 })
        {
            var result = ReplayParity.Check(seed, "Auto");
            result.Ok.Should().BeTrue($"seed {seed} parity: {result.Diff}");
        }
    }

    // Every seed 1..200. The seeds are independent (each run owns its in-memory log, and the sample holds no mutable
    // static state), so they run in parallel and prove what one-at-a-time would; a red run names every failing seed.
    [Trait("Category", "Property")]
    [Fact]
    public void Every_seed_folds_and_replays_identically()
    {
        var failures = Sweep.FailuresOf(Sweep.Seeds(1, 200), seed =>
        {
            var result = ReplayParity.Check(seed, "Auto");
            result.Ok.Should().BeTrue($"seed {seed} parity: {result.Diff}");
        });

        failures.Should().BeEmpty();
    }
}
