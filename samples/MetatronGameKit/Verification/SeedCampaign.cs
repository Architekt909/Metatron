using System.Globalization;
using MetatronGameKit.Cli;

namespace MetatronGameKit.Verification;

/*
  SeedCampaign — the shared selfcheck loop every game reuses. It runs a per-seed check (supplied by the game;
  the kit stays game-agnostic) over a seed range, reports each divergence, optionally dumps a repro for a
  failed seed, and returns the exit-code contract (0 all-ok, 3 any divergence). The check is where a game
  plugs in its replay-parity proof; the loop is the same for every game.
*/
internal static class SeedCampaign
{
    // Print a progress tick every this many seeds, so a long run shows it is alive without a line per seed.
    private const int ProgressEverySeeds = 25;

    // `check` returns null when a seed passes, or a human-readable divergence description. `onFailure` (given
    // the seed + description) can dump a trace for the repro. Progress ticks keep a long run legible.
    internal static int Run(ulong startSeed, int count, Func<ulong, string?> check, Action<ulong, string>? onFailure, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(check);
        ArgumentNullException.ThrowIfNull(output);

        var diverged = new List<ulong>();
        for (var i = 0; i < count; i++)
        {
            var seed = startSeed + (ulong)i;
            var failure = check(seed);
            if (failure is not null)
            {
                diverged.Add(seed);
                output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"DIVERGENCE at seed {seed}: {failure}"));
                onFailure?.Invoke(seed, failure);
            }

            if (i > 0 && i % ProgressEverySeeds == 0)
                output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  … {i}/{count} checked"));
        }

        if (diverged.Count > 0)
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"selfcheck: {diverged.Count}/{count} seeds DIVERGED: {string.Join(",", diverged)}"));
            return ExitCodes.Divergence;
        }

        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"selfcheck: all {count} seeds from {startSeed} OK."));
        return ExitCodes.Ok;
    }
}
