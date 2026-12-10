using System.Globalization;

namespace MetatronGameKit.Terminal;

// One labelled block in a side panel: a colored header, then its lines (which may themselves carry color).
// An empty Header renders no header row — use it for an unlabelled block (e.g. a name + stats).
internal readonly record struct PanelSection(string Header, AnsiColor HeaderColor, IReadOnlyList<string> Lines);

/*
  SidePanel — a game-agnostic bordered info panel, drawn to the right of a game's map. Given a title and a list
  of sections it renders exactly `height` rows, each `innerWidth`+2 visible columns wide, so the caller can
  splice panel row y onto map row y and keep the whole frame rectangular. Light box-drawing when color is on
  (a modern terminal is implied), plain ASCII (+ - |) otherwise — so pipes, --no-color, and legacy terminals
  stay clean. Padding is color-aware (Ansi.PadRightVisible), so a row stays the right width even with SGR codes
  in it.

  Nothing in it is specific to one game's fiction, which is why it lives in the kit, not the game.
*/
internal static class SidePanel
{
    internal static IReadOnlyList<string> Render(
        string title,
        AnsiColor titleColor,
        IReadOnlyList<PanelSection> sections,
        int innerWidth,
        int height,
        bool color)
    {
        ArgumentNullException.ThrowIfNull(sections);

        var box = color ? BoxChars.Unicode : BoxChars.Ascii;
        var rows = new List<string>(height);

        // Top border with the title embedded: e.g. `┌─ INK & ECHO 1/6 ─────┐`
        var paintedTitle = Ansi.Paint(" " + title + " ", titleColor, color);
        var fill = Math.Max(0, innerWidth - 1 - Ansi.VisibleLength(paintedTitle)); // one leading run char, then the title
        rows.Add(string.Create(CultureInfo.InvariantCulture, $"{box.TopLeft}{box.Run}{paintedTitle}{new string(box.Run, fill)}{box.TopRight}"));

        // Flatten sections into content lines: an optional colored header, its indented lines, then a spacer.
        var content = new List<string>();
        foreach (var section in sections)
        {
            if (section.Header.Length > 0)
                content.Add(Ansi.Paint(section.Header, section.HeaderColor, color));
            foreach (var line in section.Lines)
                content.Add("  " + line);
            content.Add(string.Empty);
        }

        // Body rows = height minus the two borders. Pad short panels with blank rows; truncate an over-long one.
        var body = Math.Max(0, height - 2);
        for (var i = 0; i < body; i++)
        {
            var line = i < content.Count ? content[i] : string.Empty;
            rows.Add(string.Create(CultureInfo.InvariantCulture, $"{box.V} {Ansi.FitVisible(line, innerWidth - 1)}{box.V}"));
        }

        rows.Add(string.Create(CultureInfo.InvariantCulture, $"{box.BottomLeft}{new string(box.Run, innerWidth)}{box.BottomRight}"));
        return rows;
    }

    // The two border character sets. Box-drawing (U+2500 block) renders on every modern terminal; ASCII is the
    // universal fallback used whenever color is off (the same capability gate the rest of the TUI uses).
    private readonly record struct BoxChars(char TopLeft, char TopRight, char BottomLeft, char BottomRight, char Run, char V)
    {
        internal static readonly BoxChars Unicode = new('┌', '┐', '└', '┘', '─', '│');

        internal static readonly BoxChars Ascii = new('+', '+', '+', '+', '-', '|');
    }
}
