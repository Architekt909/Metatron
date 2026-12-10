using MetatronGameKit.Terminal;

namespace MetatronGameKit.Tests;

/*
  Untrusted text (a player-chosen name) is treated as hostile. These tests prove the C0/ESC/DEL/C1 stripping
  and length cap, and that Paint honors the enabled flag (plain text out when color is off — the goldens/CI
  path). The ESC/DEL/C1 characters are built from their code points so the source has no invisible bytes.
*/
public sealed class AnsiTests
{
    private const char Esc = (char)0x1B;
    private const char Del = (char)0x7F;
    private const char C1 = (char)0x85; // a mid-range C1 control (NEL)

    [Fact]
    public void Sanitize_strips_escape_and_control_characters()
    {
        // ESC + tab interleaved with text. Sanitize removes the CONTROL characters (the dangerous part); the
        // leftover printable "[2J" is harmless text and stays. Neutralizing ESC defangs the sequence.
        var dirty = "ab" + Esc + "[2Jcd\tefgh";
        Ansi.Sanitize(dirty, maxLength: 100).Should().Be("ab[2Jcdefgh");
    }

    [Fact]
    public void Sanitize_strips_del_and_c1_controls()
    {
        var dirty = $"a{Del}b{C1}c";
        Ansi.Sanitize(dirty, maxLength: 100).Should().Be("abc");
    }

    [Fact]
    public void Sanitize_caps_length()
    {
        Ansi.Sanitize(new string('x', 1000), maxLength: 24).Should().HaveLength(24);
    }

    [Fact]
    public void Sanitize_keeps_ordinary_printable_text()
    {
        Ansi.Sanitize("Aria the Bold", maxLength: 100).Should().Be("Aria the Bold");
    }

    [Fact]
    public void Sanitize_of_null_or_empty_is_empty()
    {
        Ansi.Sanitize(null, maxLength: 10).Should().BeEmpty();
        Ansi.Sanitize(string.Empty, maxLength: 10).Should().BeEmpty();
    }

    [Fact]
    public void Paint_wraps_with_escape_codes_when_enabled()
    {
        var painted = Ansi.Paint("hi", AnsiColor.Red, enabled: true);
        painted.Should().Be($"{Esc}[31mhi{Esc}[0m");
    }

    [Fact]
    public void Paint_returns_plain_text_when_disabled_or_default()
    {
        Ansi.Paint("hi", AnsiColor.Red, enabled: false).Should().Be("hi");
        Ansi.Paint("hi", AnsiColor.Default, enabled: true).Should().Be("hi");
    }

    // FitVisible is what keeps a panel row a fixed width whatever it is handed: it counts only visible characters,
    // and a cut that lands inside a colour closes it, or the colour would bleed into the panel's border.
    [Fact]
    public void FitVisible_closes_a_colour_it_cuts_through()
    {
        Ansi.FitVisible(Ansi.Paint("hello", AnsiColor.Red, enabled: true), 3)
            .Should().Be($"{Esc}[31mhel{Esc}[0m", "the cut lands inside the red run, so a reset follows it");
    }

    [Fact]
    public void FitVisible_adds_no_reset_when_the_colour_already_closed()
    {
        Ansi.FitVisible(Ansi.Paint("hi", AnsiColor.Red, enabled: true) + "xyz", 3)
            .Should().Be($"{Esc}[31mhi{Esc}[0mx", "the red run closed before the cut, so nothing is left open");
    }

    [Fact]
    public void FitVisible_pads_short_text_to_the_width_counting_only_visible_characters()
    {
        Ansi.FitVisible("ab", 4).Should().Be("ab  ");
        Ansi.FitVisible(Ansi.Paint("ab", AnsiColor.Red, enabled: true), 4)
            .Should().Be($"{Esc}[31mab{Esc}[0m  ", "escape codes take no columns, so the padding is the same");
    }
}
