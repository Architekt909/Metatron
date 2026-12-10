using System.Globalization;

namespace Metatron.Scripts;

/// <summary>
/// The overnight determinism campaign the two sample games share (the <c>dragonslime-soak</c> and
/// <c>inkandecho-soak</c> jobs): the game's <c>selfcheck</c> verb over a block of seeds, in Release, with the traces of
/// any diverging seed written under <c>artifacts/</c>. The arguments are checked here, before anything is built, so a
/// mistyped count or seed is a usage error rather than a failure reported by the game after a Release build.
/// </summary>
public static class SoakCampaign
{
    /// <summary>How many seeds a campaign checks when no count is given: a long unattended run.</summary>
    public const long DefaultCount = 10_000;

    /// <summary>The first seed when none is given.</summary>
    public const ulong DefaultSeed = 1;

    // The count and seed may be typed by name in either spelling, or positionally in that order: `soak 500 7`,
    // `soak --count 500 --seed 7` and `soak -Count 500 -Seed 7` are the same campaign.
    private static readonly OptionSpec[] Options =
    [
        new("count", TakesValue: true, Position: 0),
        new("seed", TakesValue: true, Position: 1),
    ];

    /// <summary>The campaign <paramref name="arguments"/> ask for.</summary>
    /// <exception cref="UsageException">An argument is unknown or surplus, the count is below 1, or the seed is not a non-negative 64-bit number.</exception>
    public static (long Count, ulong Seed) Read(IReadOnlyList<string> arguments)
    {
        var cli = CommandLine.Parse(arguments, Options);
        return (cli.Number("count", DefaultCount, minimum: 1), cli.UnsignedNumber("seed", DefaultSeed));
    }

    /// <summary>
    /// Runs the campaign for the game in <c>samples/<paramref name="sampleFolder"/></c>, writing into
    /// <c>artifacts/<paramref name="artifactsFolder"/></c>, and returns the game's own exit code.
    /// </summary>
    /// <exception cref="UsageException">The arguments are not valid (see <see cref="Read"/>).</exception>
    public static async Task<int> RunAsync(string sampleFolder, string artifactsFolder, IReadOnlyList<string> arguments)
    {
        var (count, seed) = Read(arguments);
        var output = Repo.PathTo("artifacts", artifactsFolder);
        Directory.CreateDirectory(output);

        return await Command.Of("dotnet", "run", "--project", Repo.PathTo("samples", sampleFolder), "-c", "Release", "--")
            .With(
                "selfcheck",
                "--count", count.ToString(CultureInfo.InvariantCulture),
                "--seed", seed.ToString(CultureInfo.InvariantCulture),
                "--out", output)
            .RunAsync()
            .ConfigureAwait(false);
    }
}
