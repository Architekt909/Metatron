using System.Text;
using InkAndEcho.Bookbinder;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Rendering;

/*
  PageRenderer — draws one full chapter page to an injected TextWriter. NO field-of-view, NO fog: the open page
  is full-information by design (you are reading a book, and its whole power is that you can read the Echo's
  future because its future is your past). Deliberately the opposite of a roguelight — legibility over mystery.

  Everything drawn here is a projection of the fold (walls from the map, scribe/Echo positions and open/closed
  objects from the state); nothing is stored. Color degrades to plain text under --quiet / a pipe / NO_COLOR
  (TerminalProfile), and any player-controlled text (the scribe name) is sanitized before it is drawn.
*/
internal static class PageRenderer
{
    internal static void Render(TextWriter output, Page page, CampaignState state, TerminalProfile profile, string? bar = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (profile.ClearScreen)
            output.Write(Ansi.ClearScreen);
        output.Write(Compose(page, state, profile, bar: bar));
    }

    // Build the whole frame (map + panel + controls) as a string, without the leading screen-clear — so effects
    // can build animation frames from it (FrameAnimator redraws from Home). `scribeColor` lets the launch pulse
    // blink YOU without re-plumbing the renderer. `bar` is the line under the map; null is the player's ControlsBar.
    internal static string Compose(Page page, CampaignState state, TerminalProfile profile, AnsiColor scribeColor = AnsiColor.BrightGreen, string? bar = null)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(state);

        var scribe = state.Scribe.Position;
        var echoHere = state.Echo.HasAppeared && state.Echo.EchoChapter == page.Chapter;
        var echo = state.Echo.EchoPosition;

        // The Habit Lens overlay (only once lit): a faint trail of where the Echo is about to walk — its future
        // is your logged past, read forward from the held cursor. See Projection/Lenses.cs (HabitLens.Forecast).
        HashSet<Point> forecast = state.Scribe.LensesPurchased.Contains(LensName.Habit, StringComparer.Ordinal)
            ? [.. HabitLens.Forecast(state, GameRules.Lag)]
            : [];

        // The fading trail: the tiles you walked over the last Lag turns, drawn dim — so you can literally see
        // the Echo (which is you, twelve turns behind) retracing your own path — its dimmer twin walks 14 to 24
        // turns back, so it is never on this trail, which only reaches 12. The clearest, wordless teaching
        // of the whole mechanic: the E sits on your faint trail, and you watch it follow.
        // Bounded at the chapter entry turn: position history is keyed by turn and carries no chapter, so
        // without that floor the turns spent on the previous floor are painted onto this one wherever their
        // coordinates happen to be floor here — a ghost trail of somewhere the player has never walked. It is
        // intermittent by nature: it only shows where the old coordinates land on floor in the new maze.
        // The bound excludes the entry turn itself: that turn's history entry is where ScribeDescended left the
        // scribe - the old floor's stairs tile - so including it would draw one ghost for Lag turns after every
        // descent.
        var trail = new HashSet<Point>();
        var earliest = Math.Max(state.Scribe.ChapterEnteredTurn + 1, state.Turn - GameRules.Lag);
        for (var turn = state.Turn - 1; turn >= earliest; turn--)
        {
            if (state.Scribe.PositionAt(turn) is { } past && page.Grid.IsFloor(past) && past != scribe)
                trail.Add(past);
        }

        // The right-of-map HUD — one panel row per map row, so the whole frame stays rectangular. It carries the
        // live objective, the Echo's state, and the colour legend, so a cold-open player needs no manual.
        var panel = Hud.Panel(state, page, page.Grid.Height, profile.UseColor);

        var sb = new StringBuilder();
        for (var y = 0; y < page.Grid.Height; y++)
        {
            for (var x = 0; x < page.Grid.Width; x++)
                sb.Append(Glyph(new Point(x, y), page, state, scribe, echo, echoHere, forecast, trail, scribeColor, profile.UseColor));
            sb.Append("  "); // the gap between the map and the panel
            sb.Append(y < panel.Count ? panel[y] : string.Empty);
            sb.Append('\n');
        }

        sb.Append(bar ?? ControlsBar(profile.UseColor));
        sb.Append('\n');
        return sb.ToString();
    }

    private static string Glyph(Point tile, Page page, CampaignState state, Point scribe, Point echo, bool echoHere, HashSet<Point> forecast, HashSet<Point> trail, AnsiColor scribeColor, bool color)
    {
        // The Echo is drawn before you, so at the one tile where you overlap — the catch — its E lands on top,
        // which is exactly the "why did I die?" answer made visible (a mid-game frame never overlaps: an overlap
        // is the catch, which ends the turn before the next render).
        if (echoHere && tile == echo)
        {
            // Pursuing = a bright-red E (danger); lost = a lowercase e (blind, wandering); stalled/held in an
            // ink-blot = a dim gray E (inert this turn — the snare bought you time). Colour carries the threat.
            var (glyph, tint) = state.Echo.StallTurnsRemaining > 0 ? ("E", AnsiColor.Gray)
                : state.Echo.IsDrifting ? ("e", AnsiColor.BrightRed)
                : ("E", AnsiColor.BrightRed);
            return Ansi.Paint(glyph, tint, color);
        }

        // The second Echo (ADR-0089) — the same letter in the dim twin of the same colour. "Dim" can only mean a
        // colour here: the kit emits foreground SGR codes and has no faint attribute, so Red (31) against the
        // Echo's BrightRed (91) is the dim E. Gray was not available — it already means a wall, a trail and a
        // stalled Echo, three meanings deep.
        //
        // Drawn after the Echo and before you, so when both pursuers stand on your tile the bright one is on top:
        // the death frame has to answer "what killed me", and the nearer threat is the truer answer. When only the
        // shadow has you, it is on top of you, which is the same answer for the same reason.
        if (state.Shadow is { } shadow && tile == shadow)
            return Ansi.Paint("E", AnsiColor.Red, color);

        if (tile == scribe)
            return Ansi.Paint("@", scribeColor, color); // YOU — a vibrant green (the launch pulse blinks this)

        if (tile == page.Stairs)
            return Ansi.Paint(">", AnsiColor.BrightCyan, color); // the exit — a cool, inviting cyan (distinct from YOU)

        if (tile == page.Lock.KeyTile && !state.Scribe.HoldsKey(page.Lock.Id))
            return Ansi.Paint("k", AnsiColor.BrightYellow, color);
        if (tile == page.Lock.DoorTile)
            // Both painted Yellow: the legend claims each symbol is drawn "exactly as it appears on the map", and an
            // unpainted '/' made that false the moment the legend started colouring it.
            return Ansi.Paint(state.Board.IsDoorOpen(page.Lock.Id) ? "/" : "+", AnsiColor.Yellow, color);

        foreach (var gate in page.Gates)
        {
            if (tile == gate.PlateTile)
                return Ansi.Paint(state.Board.IsPlatePressed(gate.Id) ? "o" : "_", AnsiColor.BrightBlue, color);
            if (tile == gate.GateTile)
                return state.Board.IsGateOpen(gate.Id) ? " " : Ansi.Paint("=", AnsiColor.BrightBlue, color); // open gate = passable floor (blank)
        }

        // An uncollected ink cache. Once taken it vanishes (InkTakenAt) — a step banks it, so leaving it drawn
        // would read as "still there". A vivid magenta '*' so it reads as treasure worth a detour.
        foreach (var ink in page.Ink)
        {
            if (tile == ink && !state.Scribe.InkTakenAt(ink))
                return Ansi.Paint("*", AnsiColor.Magenta, color);
        }

        // The Habit Lens forecast marks otherwise-plain floor the Echo is about to cross (drawn last, so it
        // never hides the scribe, the Echo, or an object). A faint ':' in the Echo's own RED — its coming line,
        // not yet written — so it reads as the danger it is, distinct from your gray '.' past-trail. It is the
        // only ':' on the whole frame, which is what lets a test use its presence as the lens signal.
        if (forecast.Contains(tile) && page.Grid.IsFloor(tile))
            return Ansi.Paint(":", AnsiColor.Red, color);

        // Your recent footsteps — a faint gray '.' the Echo will retrace (the floor itself is blank now, so a
        // '.' can only ever be your trail: the clearest wordless teaching that the Echo walks where YOU walked).
        if (trail.Contains(tile))
            return Ansi.Paint(".", AnsiColor.Gray, color);

        // Walls recede in dim gray so the vibrant actors pop; open floor is blank (no '.' clutter).
        if (!page.Grid.IsFloor(tile))
            return Ansi.Paint("#", AnsiColor.Gray, color);
        return " ";
    }

    // The key that shows the in-play help card, and the key that opens the atlas.
    internal const string HelpKeyName = "?";
    internal const string AtlasKeyName = "a";

    // How to leave the in-play help card and the atlas. No ':' and no '.'.
    internal const string WayBack = "ESC or ENTER returns to the book";

    // The controls. Plain ASCII, with no ':' and no '.', and a gap of two spaces or more between items.
    internal const string Controls =
        $"arrows or hjkl    space wait    s shred   {AtlasKeyName} atlas   {HelpKeyName} help   q quit";

    // The controls hint bar under the map.
    internal static string ControlsBar(bool color) => Ansi.Paint("move  " + Controls, AnsiColor.Gray, color);

    // The bar under the map while the bot plays (--auto and the demo), where no play key acts. `keyStops` is whether a
    // key press stops the bot: true on a keyboard, false when stdin is redirected. No ':' and no '.'.
    internal static string WatchBar(bool keyStops, bool color) =>
        Ansi.Paint(keyStops ? "watching the bot    any key stops it" : "watching the bot", AnsiColor.Gray, color);
}
