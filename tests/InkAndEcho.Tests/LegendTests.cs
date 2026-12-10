using InkAndEcho.Bookbinder;
using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Rendering;
using Metatron.Testing;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Tests;

/*
  THE LEGEND.

  Two glyphs carried door and plate STATE and appeared in no legend: '/' for a door standing open and 'o' for a plate
  held down. Deleting them for a colour-only distinction is impossible here: the terminal kit emits foreground SGR
  codes only and has no faint attribute, so colour vanishes under --no-color, --quiet, any pipe, the committed golden
  and every rendering test — exactly the modes where these two are the ONLY door/plate signal. So the legend went from
  two symbols per row to three, which fits every state glyph in the same four rows.

  EACH CHECK READS THE TILE OR THE RAW ROW, never the whole panel. A glyph check over the whole PANEL passes for
  the wrong reason: 'k' appears in "wakes in", '+' in the border, '/' in the title "1/6" and 'o' in the scribe's
  name. An overflow check over the RENDERED panel cannot fail, because SidePanel has already truncated every line.
  And a door check must drive a seed whose bot actually opens the door (FrameAssertionGateTests gates the kind).
*/
public sealed class LegendTests
{
    // THE STATE GLYPHS — the ones whose whole job is to distinguish one board state from another, which is what the
    // legend is for. '.' (trail), ':' (Habit forecast), '#' (wall) and blank are deliberately absent: the first two
    // are explained on the ? card and the lit INK row, and a wall needs no legend. This is not every glyph the
    // renderer can draw; it is every glyph the legend must name, including the lost Echo's lowercase 'e'.
    // A legend row's width budget: the panel's InnerWidth (26) minus SidePanel's one-character pad, its own FitVisible
    // truncation, and the legend section's two-space indent.
    private const int LegendRowBudget = 23;

    private static readonly string[] StateGlyphs = ["@", ">", "k", "+", "/", "_", "o", "=", "*", "E", "e"];

    [Fact]
    public void The_legend_names_every_state_glyph_the_map_draws()
    {
        // Cut into CELLS, and a cell must START with the glyph: a search of the whole row would find "e " inside
        // "gate " and pass with the lost Echo's cell deleted.
        var cells = Hud.LegendLines(color: false).SelectMany(Cells).ToList();

        foreach (var glyph in StateGlyphs)
        {
            cells.Should().Contain(cell => cell.StartsWith(glyph + " ", StringComparison.Ordinal),
                "the map can draw '{0}', so a legend CELL has to name it - a player reading a plain-text frame has"
                + " nothing else to go on", glyph);
        }
    }

    // A plain legend row's cells. The row is three cells of a fixed width (Hud.LegendLines: the 23-column budget split
    // in three), the last one unpadded.
    private static IEnumerable<string> Cells(string row)
    {
        const int cell = LegendRowBudget / 3;
        for (var at = 0; at < row.Length; at += cell)
            yield return row[at..Math.Min(at + cell, row.Length)];
    }

    [Fact]
    public void No_legend_row_overflows_its_budget()
    {
        // Measured on the RAW rows, because the rendered panel cannot fail - every line there has already been cut to fit.
        foreach (var color in (bool[])[false, true])
        {
            foreach (var row in Hud.LegendLines(color))
            {
                Ansi.VisibleLength(row).Should().BeLessThanOrEqualTo(LegendRowBudget,
                    "a legend row wider than its budget is silently cut and the reader never learns the glyph"
                    + " (color={0}): [{1}]", color, row);
            }
        }
    }

    [Fact]
    public void An_opened_door_reads_as_ajar_on_the_map_with_no_colour()
    {
        // READ AT THE TILE. Drive until the door is open AND the scribe has stepped off it (at the opening turn the
        // '@' covers it), then read that one character out of the plain-text frame.
        var opened = Until((state, page) =>
            state.Board.IsDoorOpen(page.Lock.Id) && state.Scribe.Position != page.Lock.DoorTile);
        opened.Should().NotBeNull("no run reached an open door, so this test would have proven nothing");

        var (state, page) = opened!.Value;
        GlyphAt(state, page, page.Lock.DoorTile).Should().Be('/',
            "an opened door must read as ajar with NO colour at all - the assertion the colour-only option fails");
    }

    [Fact]
    public void A_shut_door_reads_as_a_door_on_the_map_with_no_colour()
    {
        var shut = Until((state, page) =>
            !state.Board.IsDoorOpen(page.Lock.Id) && state.Scribe.Position != page.Lock.DoorTile);
        shut.Should().NotBeNull();

        var (state, page) = shut!.Value;
        GlyphAt(state, page, page.Lock.DoorTile).Should().Be('+', "a shut door is still a door");
    }

    [Fact]
    public void A_pressed_plate_reads_as_down_on_the_map_with_no_colour()
    {
        // The half the earlier test named and never asserted.
        foreach (var seed in (ulong[])[7, 8, 11, 17, 23, 30])
        {
            var found = UntilPlate(seed);
            if (found is null)
                continue;

            var (state, page, tile) = found.Value;
            GlyphAt(state, page, tile).Should().Be('o', "a plate held down must read as down with no colour");
            return;
        }

        Assert.Fail("no seed pressed a plate and stepped off it, so the pressed-plate glyph was never measured");
    }

    // The character the plain-text frame draws at one tile. Plain mode is one character per tile, so the frame can be
    // indexed directly - which is the only way to assert a glyph rather than assert that a glyph exists somewhere.
    private static char GlyphAt(CampaignState state, Page page, Point tile)
    {
        // THE MAP ROWS ARE THE FRAME'S LINES THAT CARRY THE PANEL DIVIDER, and they start at grid row 1: the grid's
        // row 0 is solid wall and is drawn on the line carrying the panel's '+' border instead, so it is not among
        // them - indexing straight by tile.Y would read a blank.
        var rows = Render(state, page)
            .Split('\n')
            .Where(l => l.Contains('|', StringComparison.Ordinal) && l.Length > page.Grid.Width)
            .ToList();

        rows.Should().HaveCount(page.Grid.Height - 2,
            "the map's first and last rows are solid wall and ride on the panel's border lines");
        tile.Y.Should().BeInRange(1, page.Grid.Height - 2, "a tile on the wall border has nothing to read");
        return rows[tile.Y - 1][tile.X];
    }

    // Drive a campaign across a few seeds until a predicate holds, returning that state and its page.
    private static (CampaignState State, Page Page)? Until(Func<CampaignState, Page, bool> holds)
    {
        foreach (var seed in (ulong[])[7, 8, 11, 17, 23, 30])
        {
            var (state, engine) = Campaign(seed);
            var guard = 0;
            while (!engine.IsOver && guard++ < TestCampaign.TurnCeiling)
            {
                if (holds(state, engine.CurrentPage))
                    return (state, engine.CurrentPage);
                engine.PlayTurn(AutoScribe.Decide(state, engine.CurrentPage));
            }
        }

        return null;
    }

    private static (CampaignState State, Page Page, Point Tile)? UntilPlate(ulong seed)
    {
        var (state, engine) = Campaign(seed);
        var guard = 0;
        while (!engine.IsOver && guard++ < TestCampaign.TurnCeiling)
        {
            var page = engine.CurrentPage;
            foreach (var gate in page.Gates)
            {
                if (state.Board.IsPlatePressed(gate.Id) && state.Scribe.Position != gate.PlateTile)
                    return (state, page, gate.PlateTile);
            }

            engine.PlayTurn(AutoScribe.Decide(state, page));
        }

        return null;
    }

    private static (CampaignState State, TurnEngine Engine) Campaign(ulong seed)
    {
        var campaign = TestCampaign.Start(seed);
        return (campaign.State, campaign.Engine);
    }

    private static string Render(CampaignState state, Page page)
    {
        var writer = new StringWriter();
        PageRenderer.Render(writer, page, state,
            TerminalProfile.Resolve(noColorFlag: true, quietFlag: false, outputRedirected: true, noColorEnv: true));
        return writer.ToString();
    }
}
