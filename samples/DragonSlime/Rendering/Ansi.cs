using System.Text;

namespace DragonSlime.Rendering;

/*
  Raw-ANSI rendering primitives. The whole TUI is hand-rolled escape codes — zero third-party UI library —
  to keep the sample at the kernel's no-dependency bar and to show that a readable terminal UI doesn't need
  one. We stick to the universally-supported ANSI 16-color SGR set and degrade to plain text when color
  isn't wanted (NO_COLOR, a redirected/piped stdout, or the --no-color flag).

  Two safety habits live here too:
    * Sanitize(): untrusted text (a hero name) is stripped of control/ESC characters and length-capped, so
      a name like "<ESC>[2J" can't clear your screen or smuggle in color. Input is assumed hostile.
    * Paint() is a no-op when color is disabled, so the same render code produces clean plain text for
      pipes, CI, and goldens.
*/
internal enum AnsiColor
{
    Default,
    Red,
    Green,
    Yellow,
    Blue,
    Magenta,
    Cyan,
    White,
    Gray,
    BrightRed,
    BrightGreen,
    BrightYellow,
    BrightBlue,
    BrightWhite,
}

internal static class Ansi
{
    // The control-sequence introducer: ESC (U+001B). Built from its code point so no invisible byte lives
    // in this file. Interpolated into the SGR/cursor strings below (which therefore can't be `const`).
    private const char Esc = (char)0x1B;

    internal static readonly string Reset = $"{Esc}[0m";
    internal static readonly string ClearScreen = $"{Esc}[2J{Esc}[H";
    internal static readonly string Home = $"{Esc}[H";
    internal static readonly string HideCursor = $"{Esc}[?25l";
    internal static readonly string ShowCursor = $"{Esc}[?25h";

    // Standard SGR foreground codes: 30-37 normal, 90-97 bright.
    private static string Code(AnsiColor color) => color switch
    {
        AnsiColor.Red => "31",
        AnsiColor.Green => "32",
        AnsiColor.Yellow => "33",
        AnsiColor.Blue => "34",
        AnsiColor.Magenta => "35",
        AnsiColor.Cyan => "36",
        AnsiColor.White => "37",
        AnsiColor.Gray => "90",
        AnsiColor.BrightRed => "91",
        AnsiColor.BrightGreen => "92",
        AnsiColor.BrightYellow => "93",
        AnsiColor.BrightBlue => "94",
        AnsiColor.BrightWhite => "97",
        _ => "39", // default foreground
    };

    // Wrap text in a color when enabled; otherwise return it untouched (plain-text fallback).
    internal static string Paint(string text, AnsiColor color, bool enabled) =>
        !enabled || color == AnsiColor.Default ? text : $"{Esc}[{Code(color)}m{text}{Reset}";

    // Defang untrusted text: keep printable characters, drop C0 controls (incl. ESC 0x1B), DEL 0x7F, and
    // C1 controls (0x80-0x9F), and cap the length. Cheap and standard — no fancy parsing, just an allow-list.
    internal static string Sanitize(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var sb = new StringBuilder(Math.Min(text.Length, maxLength));
        foreach (var ch in text)
        {
            if (sb.Length >= maxLength)
                break;
            var isC0OrDel = ch < ' ' || ch == (char)0x7F;
            var isC1 = ch >= (char)0x80 && ch <= (char)0x9F;
            if (!isC0OrDel && !isC1)
                sb.Append(ch);
        }

        return sb.ToString();
    }
}
