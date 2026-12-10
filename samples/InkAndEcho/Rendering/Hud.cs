using System.Globalization;
using InkAndEcho.Bookbinder;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Rendering;

/*
  Hud — the content of the right-of-map panel, built purely from the fold. It answers the three questions a
  cold-open player has and would otherwise have to read a manual for:
    "What do I do?"      — a live objective that advances key -> plates -> door -> stairs -> ending.
    "What's chasing me?" — the Echo's state, in words, incl. a countdown before it wakes and its distance once it does.
    "What are these?"    — a legend whose symbols are painted the same colours they are on the map (a live key).
  This is content only; the kit's SidePanel draws the border. (SidePanel is game-agnostic; this file is not.)
*/
internal static class Hud
{
    private const int InnerWidth = 26;

    // The scribe's name as the panel draws it: cut to fit the panel row. A display width, independent of
    // GameRules.MaxScribeNameLength, which caps what is logged.
    private const int PanelNameWidth = 20;

    // Within this many steps (Manhattan distance) the Echo's line turns urgent.
    private const int CloseDistance = 3;

    internal static IReadOnlyList<string> Panel(CampaignState state, Page page, int height, bool color)
    {
        var title = string.Create(CultureInfo.InvariantCulture, $"INK & ECHO  {state.Scribe.Chapter}/{GameRules.Chapters}");
        var name = Ansi.Sanitize(state.ScribeName, PanelNameWidth); // player-chosen text — sanitized before it is ever drawn
        var sections = new List<PanelSection>
        {
            new("OBJECTIVE", AnsiColor.BrightGreen, [Objective(state, page, color)]),
            new(string.Empty, AnsiColor.Default, [name.Length > 0 ? name : GameRules.DefaultScribeName, string.Create(CultureInfo.InvariantCulture, $"turn {state.Turn}")]),
            new("THE ECHO", AnsiColor.BrightRed, EchoLines(state, color)),
            new("INK", AnsiColor.Magenta, InkLines(state, color)),
            new("LEGEND", AnsiColor.Gray, LegendLines(color)),
        };

        return SidePanel.Render(title, AnsiColor.BrightWhite, sections, InnerWidth, height, color);
    }

    // The next goal, in the exact priority the puzzle enforces (mirrors AutoScribe.NextTarget). The named symbol
    // is painted its map colour so the words and the map agree.
    private static string Objective(CampaignState state, Page page, bool color)
    {
        if (state.FinalPageReached)
            return "Leave (w) or Rite (r)";
        if (!state.Scribe.HoldsKey(page.Lock.Id))
            return "Find the key  " + Ansi.Paint("k", AnsiColor.BrightYellow, color);
        foreach (var gate in page.Gates)
        {
            if (!state.Board.IsGateOpen(gate.Id))
                return "Step on the plate  " + Ansi.Paint("_", AnsiColor.BrightBlue, color);
        }

        if (!state.Board.IsDoorOpen(page.Lock.Id))
            return "Open the door  " + Ansi.Paint("+", AnsiColor.Yellow, color);
        return "Reach the stairs  " + Ansi.Paint(">", AnsiColor.BrightCyan, color);
    }

    // Ink is a collectible score and the key to the lenses: cross a threshold and the lens lights automatically.
    // Showing the threshold while locked ("lens at 10 ink") is what answers a cold-open player's "what is ink
    // for?" — then the line flips to "habit lens on" and the Echo's forecast (':') appears on the map.
    private static IReadOnlyList<string> InkLines(CampaignState state, bool color)
    {
        var habit = state.Scribe.LensesPurchased.Contains(LensName.Habit, StringComparer.Ordinal);
        var atlas = state.Scribe.LensesPurchased.Contains(LensName.Cartographer, StringComparer.Ordinal);

        // Two rows, and no more: chapter 1's panel body is exactly full and SidePanel truncates silently, so a third
        // row would drop a legend entry on the first floor (HudTests pins that it fits).
        //
        // The atlas key goes on the ink row, not in place of the forecast line: once the Cartographer is owned, the
        // red ':' the Habit lens draws on the map still needs its explanation, and the ink row has the width to spare.
        var line1 = Ansi.Paint("*", AnsiColor.Magenta, color) + string.Create(CultureInfo.InvariantCulture, $" ink {state.Scribe.Ink}")
            + (atlas ? "   " + Ansi.Paint(PageRenderer.AtlasKeyName, AnsiColor.BrightMagenta, color) + " atlas" : string.Empty);

        // Locked, show the threshold so a cold player learns ink has a purpose. Lit, show what it gives you — the
        // red ':' that marks where the Echo will step — so the forecast on the map is never a mystery mark.
        var line2 = habit
            ? Ansi.Paint(":", AnsiColor.Red, color) + " where the Echo steps"
            : string.Create(CultureInfo.InvariantCulture, $"habit lens at {GameRules.HabitLensThreshold}");
        return [line1, line2];
    }

    // The Echo, in plain words + colour. Before it wakes: a countdown (so its arrival is expected, not a shock).
    // After: pursuing (with distance, urgent when close), wandering (post-shred), or blotted (snared/held).
    private static IReadOnlyList<string> EchoLines(CampaignState state, bool color)
    {
        if (!state.Echo.HasAppeared)
        {
            var wakes = Math.Max(1, GameRules.Lag + 1 - state.Turn);
            return [Ansi.Paint("still sleeping", AnsiColor.Gray, color), string.Create(CultureInfo.InvariantCulture, $"wakes in {wakes} turns")];
        }

        if (state.Echo.StallTurnsRemaining > 0)
            return [Ansi.Paint("blotted, held", AnsiColor.Gray, color), "the snare bought time"];
        if (state.Echo.IsLost)
            return [Ansi.Paint("LOST on this floor", AnsiColor.BrightYellow, color), string.Create(CultureInfo.InvariantCulture, $"searching, {state.Echo.LostTurnsRemaining} turns")];
        if (state.Echo.IsDrifting)
            return [Ansi.Paint("wandering, blind", AnsiColor.BrightYellow, color), "you erased its trail"];

        if (state.Echo.EchoChapter != state.Scribe.Chapter)
            return [Ansi.Paint("hunting you", AnsiColor.BrightRed, color), "on an earlier page"];

        var dist = Math.Abs(state.Echo.EchoPosition.X - state.Scribe.Position.X) + Math.Abs(state.Echo.EchoPosition.Y - state.Scribe.Position.Y);
        // Two pursuers get three characters, not a third row (see LegendLines for the row budget). " x2" says what
        // the map already shows - there are two of them - and the dim E carries where.
        var pair = state.Shadow is null ? string.Empty : " x2";
        var lead = dist <= CloseDistance
            ? Ansi.Paint("HUNTING, CLOSE!" + pair, AnsiColor.BrightRed, color)
            : Ansi.Paint("hunting you" + pair, AnsiColor.BrightRed, color);

        // Two numbers on one line, because the panel has no third row to give. 'away' is spatial (Manhattan
        // distance). 'behind' is the effective lag: the turn on screen minus the turn the Echo has actually
        // replayed. With no shred it is exactly GameRules.Lag (12), what a player can count along their own trail;
        // a shred moves it, and it is the only compounding cost in the game. No '.' and no ':' in this text: a '.'
        // is the trail glyph and a ':' is the Habit forecast, and tests assert both are unique to those.
        //
        // The screen golden reads this number from replay frames. If the golden and the live screen ever disagree
        // here, the frame selection (Verification/FrameBoundaries.cs) moved — look there before you look here.
        var behind = state.Turn - state.Echo.LastReplayOfTurn;
        return [lead, string.Create(CultureInfo.InvariantCulture, $"{dist} away, {behind} behind")];
    }

    // The living colour key: each symbol drawn exactly as it appears on the map, so the legend is the map's key.
    // Internal so a test can measure these rows before SidePanel truncates them at the panel width: every line of
    // the rendered panel is already cut to fit, so an overlong label would vanish there rather than fail.
    //
    // The row budget. The panel body is 19 rows on chapter 1 and already emits 20 content lines, so its trailing
    // spacer is truncated and one more row anywhere would drop the legend row that carries the only plain-text
    // "Echo" in a frame. So the legend is four rows of three: that fits all twelve glyphs, including the state
    // glyphs '/' (a door ajar), 'o' (a plate held down) and 'e' (a lost Echo), which must be labelled because
    // colour alone vanishes under --no-color, --quiet, any pipe and the screen golden.
    internal static IReadOnlyList<string> LegendLines(bool color)
    {
        return
        [
            Triple(("@", AnsiColor.BrightGreen, "you"), (">", AnsiColor.BrightCyan, "exit"), ("k", AnsiColor.BrightYellow, "key"), color),
            Triple(("+", AnsiColor.Yellow, "door"), ("/", AnsiColor.Yellow, "ajar"), ("_", AnsiColor.BrightBlue, "plate"), color),
            Triple(("o", AnsiColor.BrightBlue, "down"), ("=", AnsiColor.BrightBlue, "gate"), ("*", AnsiColor.Magenta, "ink"), color),
            Triple(("E", AnsiColor.BrightRed, "Echo"), ("E", AnsiColor.Red, "far"), ("e", AnsiColor.BrightRed, "lost"), color),
        ];

        static string Triple(
            (string Symbol, AnsiColor Colour, string Label) a,
            (string Symbol, AnsiColor Colour, string Label) b,
            (string Symbol, AnsiColor Colour, string Label) c,
            bool color)
        {
            // The 23-column row budget: SidePanel pads each content line by one and truncates at InnerWidth - 1, and
            // this section's lines carry a two-space indent, so a legend row has InnerWidth - 3. Three 8-wide cells
            // would be 24 and truncate silently; "plate" is the longest label and fills row 2 to exactly 23.
            const int budget = InnerWidth - 3;
            const int cell = budget / 3;
            return Ansi.PadRightVisible(Cell(a, color), cell)
                + Ansi.PadRightVisible(Cell(b, color), cell)
                + Cell(c, color);

            static string Cell((string Symbol, AnsiColor Colour, string Label) g, bool color) =>
                Ansi.Paint(g.Symbol, g.Colour, color) + " " + g.Label;
        }
    }
}
