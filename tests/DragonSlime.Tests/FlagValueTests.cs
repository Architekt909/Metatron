using System.Text.RegularExpressions;
using DragonSlime.Cli;

namespace DragonSlime.Tests;

/*
  A value flag given as the LAST token, with nothing after it, is a usage error. Accepted as a valueless switch, it
  would run on the flag's default and say nothing: `selfcheck --count` (the number forgotten) would check the default
  100 seeds and report success, and `play book.db --seed` would play a random seed. The parser refuses a value flag it
  cannot fill, the same as `metatron`'s own CLI. Every value flag the game documents is proved here, and the last test
  proves that "every" stays true when a flag is added.
*/
// Serialized with the other classes that redirect Console.Error or print the usage text: both are process-wide.
[Collection("console")]
public sealed partial class FlagValueTests
{
    // Every value flag, each with a verb that reads it, given as the LAST token. The parser refuses it while parsing,
    // before any verb runs, so even `play` returns at once instead of starting a game.
    private static readonly string[][] Cases =
    [
        ["selfcheck", "--count"],
        ["selfcheck", "--seed"],
        ["selfcheck", "--out"],
        ["play", "--name"],
    ];

    public static TheoryData<string[]> FlagsMissingTheirValue => new(Cases);

    [Theory]
    [MemberData(nameof(FlagsMissingTheirValue))]
    public void A_flag_given_without_its_value_is_a_usage_error(string[] args)
    {
        var flag = args[^1];
        var errors = new StringWriter();
        var was = Console.Error;
        Console.SetError(errors);
        int exit;
        try
        {
            exit = DragonSlimeCli.Run(args);
        }
        finally
        {
            Console.SetError(was);
        }

        exit.Should().Be(ExitCodes.Usage, "a value flag with no value must not fall back to its default in silence");
        errors.ToString().Should().Contain($"'{flag}' requires a value", "the error must name the flag that is missing its value");
    }

    [Fact]
    public void Every_value_flag_the_help_names_is_covered_above()
    {
        // The flags the help text documents, each tried as a last token: the ones the parser refuses for want of a
        // value ARE the value flags. Read from the parser's own behaviour, so a new value flag needs a case above.
        var documented = DocumentedFlag().Matches(Help()).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
        documented.Should().Contain("--count", "the premise: the help documents the flags");

        var valueFlags = documented.Where(RefusedWithoutAValue).ToHashSet(StringComparer.Ordinal);

        valueFlags.Should().BeEquivalentTo(Cases.Select(c => c[^1]), "every flag that takes a value needs a missing-value case");
    }

    private static bool RefusedWithoutAValue(string flag)
    {
        try
        {
            _ = new CommandLine(["selfcheck", flag]);
            return false;
        }
        catch (UsageException ex) when (ex.Message.Contains("requires a value", StringComparison.Ordinal))
        {
            return true;
        }
    }

    private static string Help()
    {
        var output = new StringWriter();
        var was = Console.Out;
        Console.SetOut(output);
        try
        {
            DragonSlimeCli.Run(["help"]).Should().Be(ExitCodes.Ok);
        }
        finally
        {
            Console.SetOut(was);
        }

        return output.ToString();
    }

    [GeneratedRegex(@"--[a-z][a-z-]*", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex DocumentedFlag();
}
