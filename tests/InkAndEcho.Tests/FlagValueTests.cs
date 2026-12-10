using InkAndEcho.Cli;
using MetatronGameKit.Cli;

namespace InkAndEcho.Tests;

/*
  A flag that takes a value, given as the last word with its value forgotten, is a usage error. The kit's parser
  turns such a flag into a switch nobody reads, so without this check `selfcheck --count` checks the default 100
  seeds and `play book.db --seed` plays a random one, and neither says a word. The `metatron` tool refuses the same
  mistake. Each verb's value flags are listed below, and the last test proves the list covers every value flag the
  game knows, so a new one cannot slip past untested.
*/
// In the console collection: every case captures stderr and prints the usage text (see ConsoleCapture).
[Collection(ConsoleCapture.Collection)]
public sealed class FlagValueTests
{
    // Every (verb, value flag) pair the game accepts, each run with the flag as the LAST token. Every other token
    // is chosen so the command would finish quickly if the flag were silently dropped (`--auto` for play, a small
    // count for selfcheck), which keeps the failing form of this test from waiting on an interactive game.
    private static readonly string[][] Cases =
    [
        ["play", "{db}", "--auto", "--quiet", "--name"],
        ["play", "{db}", "--auto", "--quiet", "--seed"],
        ["play", "{db}", "--auto", "--quiet", "--delay"],
        ["demo", "--quiet", "--delay"],
        ["selfcheck", "--seed", "1", "--count"],
        ["selfcheck", "--count", "1", "--seed"],
        ["selfcheck", "--count", "1", "--seed", "1", "--out"],
    ];

    public static TheoryData<string[]> FlagsMissingTheirValue => new(Cases);

    [Theory]
    [MemberData(nameof(FlagsMissingTheirValue))]
    public async Task A_flag_given_without_its_value_is_a_usage_error(string[] template)
    {
        using var temp = new TempDir();
        var args = template.Select(a => a == "{db}" ? temp.PathTo("book.db") : a).ToArray();
        var flag = args[^1];

        var (exit, _, errors) = await ConsoleCapture.RunAsync(args);

        exit.Should().Be(ExitCodes.Usage, "a value flag with no value must not fall back to its default in silence");
        errors.Should().Contain($"'{flag}' requires a value", "the error must name the flag that is missing its value");
    }

    [Fact]
    public void Every_value_flag_is_covered_above()
    {
        var covered = Cases.Select(args => args[^1]).ToHashSet(StringComparer.Ordinal);

        covered.Should().BeEquivalentTo(InkAndEchoCli.ValueFlags, "every flag that takes a value needs a missing-value case");
    }
}
