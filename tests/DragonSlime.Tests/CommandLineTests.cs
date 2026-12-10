using DragonSlime.Cli;

namespace DragonSlime.Tests;

/*
  The hand-rolled arg parser, exercised with expected and hostile input. The rule: bad input is a clean
  UsageException (which the CLI turns into usage + exit 1), never a crash; an absent flag falls back to its
  default; a value flag given with nothing after it is refused here, at parse time. Unknown flags stay
  harmless AT THIS LAYER — the verb that knows what it reads refuses those one layer up, which is what the
  last three tests here cover.
*/
// Serialized with the other classes that redirect Console.Error or print the usage text: both are process-wide.
[Collection("console")]
public sealed class CommandLineTests
{
    [Fact]
    public void Parses_verb_positionals_values_and_switches()
    {
        var cmd = new CommandLine(["selfcheck", "--count", "50", "--seed", "7", "--quiet", "extra"]);

        cmd.Verb.Should().Be("selfcheck");
        cmd.HasSwitch("--quiet").Should().BeTrue();
        cmd.IntValue("--count", fallback: 100, min: 1, max: 1000).Should().Be(50);
        cmd.UInt64Value("--seed", fallback: 1).Should().Be(7UL);
        cmd.Positionals.Should().ContainSingle().Which.Should().Be("extra");
    }

    [Fact]
    public void Falls_back_when_a_flag_is_absent()
    {
        var cmd = new CommandLine(["selfcheck"]);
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
        var cmd = new CommandLine(["selfcheck", "--count", raw]);
        var act = () => cmd.IntValue("--count", fallback: 100, min: 0, max: 1000);
        act.Should().Throw<UsageException>();
    }

    [Fact]
    public void An_out_of_range_integer_is_a_usage_error()
    {
        var cmd = new CommandLine(["selfcheck", "--count", "0"]);
        var act = () => cmd.IntValue("--count", fallback: 100, min: 1, max: 1000);
        act.Should().Throw<UsageException>();
    }

    [Fact]
    public void A_value_flag_with_no_following_value_is_a_usage_error()
    {
        // "--count" is the final token, so no value follows it: refused at parse time (see FlagValueTests
        // for the same thing proven through the real CLI entry point).
        var act = () => new CommandLine(["selfcheck", "--count"]);
        act.Should().Throw<UsageException>();
    }

    [Fact]
    public void An_unknown_flag_is_a_harmless_switch()
    {
        var cmd = new CommandLine(["play", "--turbo"]);
        cmd.HasSwitch("--turbo").Should().BeTrue();
    }

    [Fact]
    public void Empty_args_yields_an_empty_verb()
    {
        var cmd = new CommandLine([]);
        cmd.Verb.Should().BeEmpty();
    }

    [Theory]
    [InlineData("play", "--quite")]      // a typo for --quiet
    [InlineData("selfcheck", "--sead")]  // a typo for --seed, a VALUE flag
    [InlineData("play", "--turbo")]      // a flag this game has never had
    public void A_flag_the_verb_does_not_read_is_a_usage_error(string verb, string flag)
    {
        // THE DEFECT: the parser turns any unrecognised token into a harmless switch, so every one of these RAN
        // THE GAME and silently did nothing the reader asked for - noisily for --quite, at full speed for --setp,
        // from seed 1 for --sead 7. A flag nobody reads is worse than a rejected one, because it looks like the
        // tool disobeying rather than the reader mistyping.
        //
        // Each case must be one the flag guard alone refuses: `replay --setp` is not among them, because `replay`
        // with no database is a usage error anyway, so that case would pass with the guard deleted.
        DragonSlimeCli.Run([verb, flag]).Should().Be(ExitCodes.Usage);
    }

    [Fact]
    [Trait("Category", "Release")] // 14 s on the Mac, suite of 2026-11-09
    public void Every_flag_the_headless_verb_reads_is_still_accepted()
    {
        // The other half, and what makes the table safe to extend: a flag the verb DOES read must never be
        // refused. Proven through `selfcheck`, the one verb that finishes on its own - the interactive verbs would
        // hang a test waiting for a keypress, which is why this is not a theory over all of them.
        DragonSlimeCli.Run(["selfcheck", "--count", "1", "--seed", "1", "--quiet", "--no-color"])
            .Should().Be(ExitCodes.Ok);
    }

    [Fact]
    public void An_unknown_verb_is_named_rather_than_its_flags()
    {
        // The MESSAGE is what is asserted: the unknown VERB path and the unknown FLAG path both return Usage, so the exit
        // code alone would stay green with the dispatcher's early return deleted.
        var errors = new StringWriter();
        var was = Console.Error;
        Console.SetError(errors);
        int exit;
        try
        {
            exit = DragonSlimeCli.Run(["pla", "--quite"]);
        }
        finally
        {
            Console.SetError(was);
        }

        exit.Should().Be(ExitCodes.Usage);
        errors.ToString().Should().Contain("Unknown command 'pla'",
            "a flag check on a verb that does not exist would bury the real mistake")
            .And.NotContain("does not take", "so the flag must not be judged at all here");
    }

    [Fact]
    public void A_usage_error_is_one_line_and_a_pointer_to_help_not_the_whole_usage()
    {
        // The whole usage text after a one-line error buried the error; the first line must be the mistake, and the
        // usage stays one --help away.
        var output = new StringWriter();
        var errors = new StringWriter();
        var (wasOut, wasError) = (Console.Out, Console.Error);
        Console.SetOut(output);
        Console.SetError(errors);
        int exit;
        try
        {
            exit = DragonSlimeCli.Run(["pla"]);
        }
        finally
        {
            Console.SetOut(wasOut);
            Console.SetError(wasError);
        }

        exit.Should().Be(ExitCodes.Usage);
        errors.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().HaveCount(2)
            .And.Subject.First().Should().Contain("Unknown command 'pla'");
        output.ToString().Should().NotContain("USAGE:", "the full usage is printed only when asked for");
    }

    [Fact]
    public void A_bare_run_at_a_terminal_plays() =>
        DragonSlimeCli.VerbFor([], inputRedirected: false).Should().Be("play");

    [Fact]
    public void A_bare_run_from_a_pipe_prints_the_usage() =>
        DragonSlimeCli.VerbFor([], inputRedirected: true).Should().BeEmpty();

    [Theory]
    [InlineData("replay")]
    [InlineData("help")]
    [InlineData("")]
    public void A_named_verb_is_kept(string verb) =>
        DragonSlimeCli.VerbFor([verb, "save.db"], inputRedirected: false).Should().Be(verb);
}
