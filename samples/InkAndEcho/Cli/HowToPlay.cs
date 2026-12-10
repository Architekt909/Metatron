using System.Globalization;
using InkAndEcho.Engine;
using InkAndEcho.Rendering;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Cli;

// Which how-to-play card: the launch card, whose last line is the play / demo / quit menu, or the in-play card, whose
// last line is the way back to the book.
internal enum CardKind
{
    Launch,
    InPlay,
}

// The how-to-play card content. Every symbol is drawn its real map colour so the card doubles as a legend. Content
// only: it returns lines.
internal static class HowToPlay
{
    internal static IReadOnlyList<string> Lines(CardKind kind, bool color)
    {
        var lastLine = kind switch
        {
            CardKind.Launch => "        " + Ansi.Paint("ENTER", AnsiColor.BrightGreen, color) + " play        " + Ansi.Paint("D", AnsiColor.BrightCyan, color) + " watch a demo        " + Ansi.Paint("Q", AnsiColor.Gray, color) + " quit",
            CardKind.InPlay => "        " + Ansi.Paint(PageRenderer.WayBack, AnsiColor.BrightGreen, color),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "no such card"),
        };

        return
        [
            string.Empty,
            "    " + Ansi.Paint("I N K   &   E C H O", AnsiColor.BrightGreen, color),
            "    " + Ansi.Paint("a chase through a book that hunts you with your own past", AnsiColor.Gray, color),
            string.Empty,
            "    You are the Scribe " + Ansi.Paint("@", AnsiColor.BrightGreen, color) + " .  Flee down through six chapters to the",
            "    stairs " + Ansi.Paint(">", AnsiColor.BrightCyan, color) + " .  The " + Ansi.Paint("E", AnsiColor.BrightRed, color) + "cho is YOU, " + GameRules.Lag.ToString(CultureInfo.InvariantCulture) + " or more turns behind, retracing your",
            "    every step.  It only catches you if it ends its move ON your",
            "    tile, so you can slip right past it in a corridor.",
            string.Empty,
            "    A door you have opened stands " + Ansi.Paint("/", AnsiColor.Yellow, color) + " ajar and a plate you pressed",
            "    stays " + Ansi.Paint("o", AnsiColor.BrightBlue, color) + " down, both readable with no colour at all.",
            string.Empty,
            "    A dimmer " + Ansi.Paint("E", AnsiColor.Red, color) + " walks with it from the first page: you from much",
            "    further back, closing every chapter you descend.  It kills the same way.",
            string.Empty,
            "    " + Ansi.Paint("Just walk.", AnsiColor.BrightWhite, color) + "  Step onto the key " + Ansi.Paint("k", AnsiColor.BrightYellow, color) + " to take it, onto the door " + Ansi.Paint("+", AnsiColor.Yellow, color) + " to",
            "    open it, onto a plate " + Ansi.Paint("_", AnsiColor.BrightBlue, color) + " to raise its gate " + Ansi.Paint("=", AnsiColor.BrightBlue, color) + " , onto the stairs " + Ansi.Paint(">", AnsiColor.BrightCyan, color) + " to",
            "    descend.  Collect ink " + Ansi.Paint("*", AnsiColor.Magenta, color) + " to light a lens that shows the Echo's path.",
            "    Shred (s) a chapter the Echo has yet to replay to blind it, losing its ink.",
            "    Your faint " + Ansi.Paint(".", AnsiColor.Gray, color) + " trail is exactly the path the Echo will retrace.",
            string.Empty,
            "    " + Ansi.Paint("MOVE", AnsiColor.BrightWhite, color) + "  " + PageRenderer.Controls,
            string.Empty,
            lastLine,
            string.Empty,
        ];
    }
}
