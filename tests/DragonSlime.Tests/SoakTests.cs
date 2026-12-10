using DragonSlime.Verification;

namespace DragonSlime.Tests;

/*
  The soak tier (on-demand / overnight via scripts/soak.*). Fuzz thousands of seeds through P1 + P2; any
  divergence is collected as a deterministic repro (the seed). Marked Stress so it stays out of the fast and
  full gates and runs only when asked.
*/
public sealed class SoakTests
{
    [Fact]
    [Trait("Category", "Stress")]
    public void Thousands_of_seeds_all_satisfy_fold_parity_and_seed_determinism()
    {
        var failures = new List<ulong>();
        for (ulong seed = 1; seed <= 5000; seed++)
        {
            if (!ReplayParity.Check(seed, "Auto").Ok)
                failures.Add(seed);
        }

        failures.Should().BeEmpty("every seed must round-trip; any failing seed is a deterministic repro");
    }
}
