using MetatronGameKit.Terminal;

namespace MetatronGameKit.Tests;

/*
  SidePanel draws a bordered panel of exactly `height` rows, each `innerWidth` + 2 visible columns, so a game can
  splice panel row y onto map row y and keep its frame rectangular. Box-drawing when colour is on, ASCII otherwise; a
  short panel is padded and an over-long one is cut. Asserted here on the kit's own terms, not through a game's frame.
*/
public sealed class SidePanelTests
{
    private const int InnerWidth = 12;

    private static readonly PanelSection[] Sections =
    [
        new("HEAD", AnsiColor.Red, ["one", "two"]),
        new(string.Empty, AnsiColor.Default, ["three"]),
    ];

    [Fact]
    public void A_plain_panel_is_ascii_bordered_and_every_row_is_the_same_width()
    {
        var rows = SidePanel.Render("T", AnsiColor.White, Sections, InnerWidth, height: 9, color: false);

        rows.Should().HaveCount(9, "a panel is exactly as tall as it is asked to be");
        rows.Should().OnlyContain(row => Ansi.VisibleLength(row) == InnerWidth + 2, "every row is innerWidth plus two borders");
        rows[0].Should().StartWith("+- T ").And.EndWith("+");
        rows[^1].Should().Be("+" + new string('-', InnerWidth) + "+");
        rows.Skip(1).Take(rows.Count - 2).Select(row => row[2..^1].TrimEnd())
            .Should().Equal(["HEAD", "  one", "  two", string.Empty, "  three", string.Empty, string.Empty],
                "each section is its header (if any), its indented lines and a spacer, then blank rows to the height");
    }

    [Fact]
    public void A_coloured_panel_is_box_drawn()
    {
        var rows = SidePanel.Render("T", AnsiColor.White, Sections, InnerWidth, height: 9, color: true);

        rows[0].Should().StartWith("┌─").And.EndWith("┐");
        rows[1].Should().StartWith("│ ").And.EndWith("│");
        rows[^1].Should().Be("└" + new string('─', InnerWidth) + "┘");
        rows.Should().OnlyContain(row => Ansi.VisibleLength(row) == InnerWidth + 2, "colour codes take no columns");
    }

    [Fact]
    public void A_panel_too_long_for_its_height_is_cut_from_the_end()
    {
        // Seven content lines into three body rows: the first three survive, in order, and nothing overflows.
        var rows = SidePanel.Render("T", AnsiColor.White, Sections, InnerWidth, height: 5, color: false);

        rows.Should().HaveCount(5);
        rows.Skip(1).Take(3).Select(row => row[2..^1].TrimEnd()).Should().Equal(["HEAD", "  one", "  two"]);
    }
}
