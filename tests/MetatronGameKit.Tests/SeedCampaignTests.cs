using MetatronGameKit.Cli;
using MetatronGameKit.Verification;

namespace MetatronGameKit.Tests;

/*
  SeedCampaign is the selfcheck loop every game shares: run the game's check over a seed range, report each
  divergence, hand the failed seed to the game for a repro, and return the exit-code contract (0 all passed, 3 any
  divergence). The check is a stub here, so the loop's own behaviour - including the failure path no correct game can
  reach - is what is tested.
*/
public sealed class SeedCampaignTests
{
    [Fact]
    public void Every_seed_passing_is_exit_zero_with_a_summary_naming_the_range()
    {
        var checkedSeeds = new List<ulong>();
        var output = new StringWriter();

        var exit = SeedCampaign.Run(5, 3, seed => { checkedSeeds.Add(seed); return null; }, onFailure: null, output);

        exit.Should().Be(ExitCodes.Ok);
        checkedSeeds.Should().Equal([5UL, 6UL, 7UL], "each seed of the range is checked once, in order");
        output.ToString().Should().Contain("selfcheck: all 3 seeds from 5 OK.").And.NotContain("DIVERGENCE");
    }

    [Fact]
    public void A_divergence_is_exit_three_names_each_failing_seed_and_hands_it_to_the_game()
    {
        var handedOver = new List<(ulong Seed, string Failure)>();
        var output = new StringWriter();

        var exit = SeedCampaign.Run(
            1,
            4,
            seed => seed % 2 == 0 ? $"seed {seed} disagreed" : null,
            onFailure: (seed, failure) => handedOver.Add((seed, failure)),
            output);

        exit.Should().Be(ExitCodes.Divergence, "a found divergence is a real bug, told apart from the tool failing (2)");
        handedOver.Should().Equal([(2UL, "seed 2 disagreed"), (4UL, "seed 4 disagreed")],
            "the game gets each failing seed and its reason, so it can dump a repro");
        var text = output.ToString();
        text.Should().Contain("DIVERGENCE at seed 2: seed 2 disagreed").And.Contain("DIVERGENCE at seed 4: seed 4 disagreed");
        text.Should().Contain("selfcheck: 2/4 seeds DIVERGED: 2,4").And.NotContain(" OK.");
    }

    [Fact]
    public void A_long_run_prints_a_progress_tick_every_twenty_five_seeds()
    {
        var output = new StringWriter();

        SeedCampaign.Run(1, 51, _ => null, onFailure: null, output);

        var ticks = output.ToString().Split('\n').Where(line => line.Contains("checked", StringComparison.Ordinal)).Select(line => line.Trim());
        ticks.Should().Equal(["… 25/51 checked", "… 50/51 checked"], "a long run shows it is alive without a line per seed");
    }
}
