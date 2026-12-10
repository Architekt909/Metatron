using System.Globalization;
using System.Text;

namespace MetatronGameKit.Terminal;

/*
  Raw-ANSI rendering primitives. Lifted from DragonSlime's Ansi
  (samples/DragonSlime/Rendering/Ansi.cs) — see ADR-0080 for why the original stays put.

  The whole TUI is hand-rolled escape codes — zero third-party UI libraries — to keep the samples at the
  kernel's no-dependency bar and to show that a readable terminal UI doesn't need one. We stick to the
  universally-supported ANSI 16-color SGR set and degrade to plain text when color isn't wanted (NO_COLOR,
  a redirected/piped stdout, or --no-color; see TerminalProfile).

  Two safety habits live here:
    * Sanitize(): untrusted text (a player-chosen name) is stripped of control/ESC characters and
      length-capped, so a name like "<ESC>[2J" can't clear the screen or smuggle in color. Input is hostile.
    * Paint() is a no-op when color is disabled, so the same render code produces clean plain text for
      pipes, CI, and goldens.

  Every control character here is written as a visible escape (`\e` for ESC) or a numeric code point (e.g.
  (char)0x7F for DEL), never as a raw byte, so this source file contains no invisible characters: the intent
  is legible and cannot be silently corrupted by an editor or a copy-paste.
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
    BrightMagenta,
    BrightCyan,
    BrightWhite,
}

internal static class Ansi
{
    // ESC (U+001B), which starts every control sequence below.
    private const char Esc = '\e';

    internal const string Reset = "\e[0m";
    internal const string ClearScreen = "\e[2J\e[H";
    internal const string Home = "\e[H";
    internal const string HideCursor = "\e[?25l";
    internal const string ShowCursor = "\e[?25h";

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
        AnsiColor.BrightMagenta => "95",
        AnsiColor.BrightCyan => "96",
        AnsiColor.BrightWhite => "97",
        _ => "39", // default foreground
    };

    // Wrap text in a color when enabled; otherwise return it untouched (plain-text fallback).
    internal static string Paint(string text, AnsiColor color, bool enabled) =>
        !enabled || color == AnsiColor.Default
            ? text
            : string.Create(CultureInfo.InvariantCulture, $"{Esc}[{Code(color)}m{text}{Reset}");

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

    // The number of visible columns in a string, ignoring SGR color escapes (ESC[...m). Once color codes are
    // interleaved you cannot use string.Length to align text — a painted "@" is one visible column but many
    // actual chars. Panels and legends pad by this.
    internal static int VisibleLength(string text)
    {
        var visible = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == Esc)
            {
                while (i < text.Length && text[i] != 'm')
                    i++; // skip the whole ESC[...m sequence
                continue;
            }

            visible++;
        }

        return visible;
    }

    // Right-pad to `width` visible columns with spaces (color-aware). A string already at/over width is returned
    // unchanged.
    internal static string PadRightVisible(string text, int width)
    {
        var pad = width - VisibleLength(text);
        return pad > 0 ? text + new string(' ', pad) : text;
    }

    // Fit to exactly `width` visible columns: truncate if longer, right-pad if shorter (color-aware). If the
    // visible text is cut mid-color, a Reset is appended so color never bleeds past the cut (e.g. a panel
    // border). This is what keeps a panel row a fixed width no matter what content it is handed.
    internal static string FitVisible(string text, int width)
    {
        var sb = new StringBuilder(text.Length);
        var visible = 0;
        var colorOpen = false;
        for (var i = 0; i < text.Length && visible < width; i++)
        {
            if (text[i] == Esc)
            {
                var start = i;
                while (i < text.Length && text[i] != 'm')
                    i++;
                var end = i < text.Length ? i + 1 : text.Length;
                var sequence = text[start..end];
                sb.Append(sequence);
                colorOpen = !sequence.EndsWith("[0m", StringComparison.Ordinal);
                continue;
            }

            sb.Append(text[i]);
            visible++;
        }

        if (colorOpen)
            sb.Append(Reset); // we may have truncated inside a color — close it

        if (visible < width)
            sb.Append(' ', width - visible);

        return sb.ToString();
    }
}
