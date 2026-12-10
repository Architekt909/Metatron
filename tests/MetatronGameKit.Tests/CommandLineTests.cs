using MetatronGameKit.Cli;

namespace MetatronGameKit.Tests;

/*
  The hand-rolled arg parser, exercised with expected and hostile input. The rule: bad input is a clean
  UsageException (which a game turns into usage + exit 1), never a crash; unknown flags are harmless; missing
  values fall back to defaults. The kit change vs DragonSlime is that the VALUE-flag set is supplied by the
  caller — tested here with a representative set.
*/
public sealed class CommandLineTests
{
    private static readonly HashSet<string> ValueFlags =
        new(StringComparer.Ordinal) { "--count", "--seed", "--out", "--name" };

    private static CommandLine Parse(params string[] args) => new(args, ValueFlags);

    [Fact]
    public void Parses_verb_positionals_values_and_switches()
    {
        var cmd = Parse("selfcheck", "--count", "50", "--seed", "7", "--quiet", "extra");

        cmd.Verb.Should().Be("selfcheck");
        cmd.HasSwitch("--quiet").Should().BeTrue();
        cmd.IntValue("--count", fallback: 100, min: 1, max: 1000).Should().Be(50);
        cmd.UInt64Value("--seed", fallback: 1).Should().Be(7UL);
        cmd.Positionals.Should().ContainSingle().Which.Should().Be("extra");
    }

    [Fact]
    public void Falls_back_when_a_flag_is_absent()
    {
        var cmd = Parse("selfcheck");
        cmd.IntValue("--count", fallback: 100, min: 1, max: 1000).Should().Be(100);
        cmd.UInt64Value("--seed", fallback: 5).Should().Be(5UL);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-1")]
    [InlineData("3.5")]
    [InlineData("999999999999999999999999")]
    public void A_bad_integer_is_a_usage_error(string raw)
    {
        var cmd = Parse("selfcheck", "--count", raw);
        var act = () => cmd.IntValue("--count", fallback: 100, min: 0, max: 1000);
        act.Should().Throw<UsageException>();
    }

    [Fact]
    public void An_out_of_range_integer_is_a_usage_error()
    {
        var cmd = Parse("selfcheck", "--count", "0");
        var act = () => cmd.IntValue("--count", fallback: 100, min: 1, max: 1000);
        act.Should().Throw<UsageException>();
    }

    [Fact]
    public void A_value_flag_with_no_following_value_falls_back()
    {
        // "--count" is the final token, so no value follows it; it degrades to a valueless switch.
        var cmd = Parse("selfcheck", "--count");
        cmd.IntValue("--count", fallback: 42, min: 1, max: 1000).Should().Be(42);
    }

    [Fact]
    public void An_unknown_flag_is_a_harmless_switch()
    {
        var cmd = Parse("play", "--turbo");
        cmd.HasSwitch("--turbo").Should().BeTrue();
    }

    [Fact]
    public void A_flag_outside_the_value_set_does_not_swallow_the_next_token()
    {
        // "--turbo" is not a value flag, so the following token stays a positional (not consumed as a value).
        var cmd = Parse("play", "--turbo", "mybook.db");
        cmd.HasSwitch("--turbo").Should().BeTrue();
        cmd.Positionals.Should().ContainSingle().Which.Should().Be("mybook.db");
    }

    [Fact]
    public void Empty_args_yields_an_empty_verb()
    {
        var cmd = Parse();
        cmd.Verb.Should().BeEmpty();
    }

    // RejectConflict: two switches that contradict each other must fail LOUDLY, naming both flags and the way
    // out. A silent precedence rule is the failure mode this exists to prevent — the caller would have to run
    // an experiment to discover which flag won.
    [Fact]
    public void Reject_conflict_throws_when_both_switches_are_present()
    {
        var cmd = Parse("play", "--force-color", "--no-color");
        var act = () => cmd.RejectConflict("--force-color", "--no-color", "Pick one.");
        act.Should().Throw<UsageException>()
            .WithMessage("*--force-color*")
            .And.Message.Should().Contain("--no-color").And.Contain("Pick one.");
    }

    [Fact]
    public void Reject_conflict_is_silent_when_only_one_switch_is_present()
    {
        var cmd = Parse("play", "--force-color");
        var act = () => cmd.RejectConflict("--force-color", "--no-color", "Pick one.");
        act.Should().NotThrow();
    }

    [Fact]
    public void Reject_conflict_is_silent_when_neither_switch_is_present()
    {
        var cmd = Parse("play");
        var act = () => cmd.RejectConflict("--force-color", "--no-color", "Pick one.");
        act.Should().NotThrow();
    }
}
