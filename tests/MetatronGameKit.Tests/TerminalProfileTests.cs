using MetatronGameKit.Terminal;

namespace MetatronGameKit.Tests;

/*
  The color/quiet/clear-screen decision, exercised as a pure matrix through Resolve (every input explicit,
  so no environment fiddling). The rules under test: --quiet forces plain + no-clear; color needs NOT
  --no-color AND not redirected AND NO_COLOR unset; the screen only clears on an interactive, non-quiet run.

  --force-color adds one more rule with a deliberate asymmetry: it overrides the AMBIENT suppressors (a
  redirected stdout, NO_COLOR) because those only INFER what the consumer wants, and it does NOT override the
  EXPLICIT ones (--no-color, --quiet) because those STATE it. The contradictory pairs never reach this type —
  the CLI rejects them as a usage error — but they are pinned here anyway so the precedence cannot silently
  invert under a refactor. ClearScreen must stay off under redirection even when color is forced: a caller
  capturing a stream wants color, never cursor-positioning escapes rewriting what it already captured.
*/
public sealed class TerminalProfileTests
{
    [Fact]
    public void Default_interactive_run_uses_color_and_clears()
    {
        var p = TerminalProfile.Resolve(noColorFlag: false, quietFlag: false, outputRedirected: false, noColorEnv: false);
        p.UseColor.Should().BeTrue();
        p.Quiet.Should().BeFalse();
        p.ClearScreen.Should().BeTrue();
    }

    [Fact]
    public void No_color_flag_disables_color_but_still_clears()
    {
        var p = TerminalProfile.Resolve(noColorFlag: true, quietFlag: false, outputRedirected: false, noColorEnv: false);
        p.UseColor.Should().BeFalse();
        p.ClearScreen.Should().BeTrue();
    }

    [Fact]
    public void No_color_env_disables_color()
    {
        var p = TerminalProfile.Resolve(noColorFlag: false, quietFlag: false, outputRedirected: false, noColorEnv: true);
        p.UseColor.Should().BeFalse();
    }

    [Fact]
    public void Redirected_output_disables_color_and_clear()
    {
        var p = TerminalProfile.Resolve(noColorFlag: false, quietFlag: false, outputRedirected: true, noColorEnv: false);
        p.UseColor.Should().BeFalse();
        p.ClearScreen.Should().BeFalse();
    }

    [Fact]
    public void Quiet_forces_plain_text_and_no_clear()
    {
        var p = TerminalProfile.Resolve(noColorFlag: false, quietFlag: true, outputRedirected: false, noColorEnv: false);
        p.UseColor.Should().BeFalse();
        p.Quiet.Should().BeTrue();
        p.ClearScreen.Should().BeFalse();
    }

    [Fact]
    public void Force_color_overrides_a_redirected_stdout()
    {
        var p = TerminalProfile.Resolve(noColorFlag: false, quietFlag: false, outputRedirected: true, noColorEnv: false, forceColorFlag: true);
        p.UseColor.Should().BeTrue();
    }

    [Fact]
    public void Force_color_overrides_the_no_color_env()
    {
        var p = TerminalProfile.Resolve(noColorFlag: false, quietFlag: false, outputRedirected: false, noColorEnv: true, forceColorFlag: true);
        p.UseColor.Should().BeTrue();
    }

    [Fact]
    public void Force_color_does_not_start_clearing_a_redirected_screen()
    {
        var p = TerminalProfile.Resolve(noColorFlag: false, quietFlag: false, outputRedirected: true, noColorEnv: false, forceColorFlag: true);
        p.UseColor.Should().BeTrue();
        p.ClearScreen.Should().BeFalse();
    }

    [Fact]
    public void Force_color_loses_to_the_explicit_no_color_flag()
    {
        var p = TerminalProfile.Resolve(noColorFlag: true, quietFlag: false, outputRedirected: true, noColorEnv: false, forceColorFlag: true);
        p.UseColor.Should().BeFalse();
    }

    [Fact]
    public void Force_color_loses_to_quiet()
    {
        var p = TerminalProfile.Resolve(noColorFlag: false, quietFlag: true, outputRedirected: true, noColorEnv: false, forceColorFlag: true);
        p.UseColor.Should().BeFalse();
        p.Quiet.Should().BeTrue();
    }

    [Fact]
    public void Force_color_is_harmless_on_an_already_colored_interactive_run()
    {
        var p = TerminalProfile.Resolve(noColorFlag: false, quietFlag: false, outputRedirected: false, noColorEnv: false, forceColorFlag: true);
        p.UseColor.Should().BeTrue();
        p.ClearScreen.Should().BeTrue();
    }
}
