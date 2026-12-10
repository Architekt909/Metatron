using Metatron.Scripts;

namespace Metatron.Scripts.Tests;

/// <summary>
/// The argument rules every script shares. The launchers pass arguments through untouched, so these rules are the
/// whole of what a script accepts on either platform: the Unix and the PowerShell spelling of an option mean the same
/// thing, and anything undeclared is refused before the script does any work.
/// </summary>
public sealed class CommandLineTests
{
    private static readonly OptionSpec[] SoakOptions =
    [
        new("count", TakesValue: true, Position: 0),
        new("seed", TakesValue: true, Position: 1),
        new("verify"),
    ];

    [Theory]
    [InlineData("--verify")]
    [InlineData("-Verify")]
    [InlineData("--VERIFY")]
    [InlineData("-verify")]
    public void Unix_and_PowerShell_spellings_of_a_flag_are_the_same_flag(string spelling)
    {
        CommandLine.Parse([spelling], SoakOptions).Has("verify").Should().BeTrue();
    }

    [Theory]
    [InlineData("--count 500 --seed 7")]
    [InlineData("--count=500 --seed=7")]
    [InlineData("-Count 500 -Seed 7")]
    [InlineData("500 7")]
    [InlineData("500 --seed 7")]
    [InlineData("--seed 7 500")]
    public void Named_and_positional_values_bind_to_the_same_option(string typed)
    {
        var cli = CommandLine.Parse(typed.Split(' '), SoakOptions);

        cli.Number("count", fallback: 0).Should().Be(500);
        cli.UnsignedNumber("seed", fallback: 0).Should().Be(7UL);
    }

    [Theory]
    [InlineData(new[] { "--check" }, "unknown option '--check'")]
    [InlineData(new[] { "--verify-no-changes" }, "unknown option '--verify-no-changes'")]
    [InlineData(new[] { "--count" }, "option '--count' needs a value")]
    [InlineData(new[] { "--verify=yes" }, "takes no value")]
    [InlineData(new[] { "--verify", "--verify" }, "more than once")]
    [InlineData(new[] { "1", "2", "3" }, "unexpected argument '3'")]
    [InlineData(new[] { "--", "x" }, "'--' is not accepted")]
    [InlineData(new[] { "--count", "--verify" }, "option '--count' needs a value")]
    [InlineData(new[] { "-Count", "-Verify" }, "option '-Count' needs a value")]
    public void Anything_undeclared_or_malformed_is_refused_with_a_message_naming_it(string[] arguments, string message)
    {
        var parse = () => CommandLine.Parse(arguments, SoakOptions);

        parse.Should().Throw<UsageException>().WithMessage($"*{message}*");
    }

    [Theory]
    [InlineData("abc", "must be a whole number")]
    [InlineData("-3", "must be at least 1")]
    public void A_number_that_is_not_one_or_is_too_small_is_refused(string value, string message)
    {
        var cli = CommandLine.Parse(["--count", value], SoakOptions);

        cli.Invoking(c => c.Number("count", fallback: 10, minimum: 1)).Should().Throw<UsageException>().WithMessage($"*{message}*");
    }

    [Fact]
    public void A_negative_number_is_a_value_so_its_range_is_what_gets_reported()
    {
        var positional = CommandLine.Parse(["-3"], SoakOptions);
        var named = CommandLine.Parse(["--count", "-3"], SoakOptions);

        positional.Value("count").Should().Be("-3");
        named.Invoking(c => c.Number("count", fallback: 10, minimum: 1)).Should().Throw<UsageException>().WithMessage("*at least 1*");
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("seven")]
    [InlineData("18446744073709551616")]
    public void A_seed_must_be_a_non_negative_64_bit_number(string value)
    {
        var cli = CommandLine.Parse(["--seed", value], SoakOptions);

        cli.Invoking(c => c.UnsignedNumber("seed", fallback: 0)).Should().Throw<UsageException>();
    }

    [Fact]
    public void An_option_that_is_not_given_reads_as_its_fallback()
    {
        var cli = CommandLine.Parse([], SoakOptions);

        cli.Has("verify").Should().BeFalse();
        cli.Value("count").Should().BeNull();
        cli.Number("count", fallback: 10_000).Should().Be(10_000);
    }

    [Fact]
    public void A_repeatable_option_keeps_every_value_in_order()
    {
        var cli = CommandLine.Parse(["--file", "a.cs", "-File", "b.cs"], [new OptionSpec("file", TakesValue: true, Repeatable: true)]);

        cli.Values("file").Should().Equal("a.cs", "b.cs");
    }

    [Fact]
    public void After_a_double_dash_everything_is_passed_through_verbatim_when_the_script_allows_it()
    {
        var cli = CommandLine.Parse(["--verify", "--", "--filter", "*Append*", "-v"], SoakOptions, allowRest: true);

        cli.Has("verify").Should().BeTrue();
        cli.Rest.Should().Equal("--filter", "*Append*", "-v");
    }

    [Theory]
    [InlineData(new[] { "-h" }, true)]
    [InlineData(new[] { "--help" }, true)]
    [InlineData(new[] { "-Help" }, true)]
    [InlineData(new[] { "-?" }, true)]
    [InlineData(new[] { "/?" }, true)]
    [InlineData(new[] { "--", "--help" }, false)]
    [InlineData(new[] { "--verify" }, false)]
    public void A_help_request_is_recognised_in_every_spelling_but_not_after_a_double_dash(string[] arguments, bool asksForHelp)
    {
        CommandLine.AsksForHelp(arguments).Should().Be(asksForHelp);
    }
}
