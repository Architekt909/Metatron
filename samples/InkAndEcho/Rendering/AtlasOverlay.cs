using System.Globalization;
using InkAndEcho.Bookbinder;
using InkAndEcho.Engine;
using InkAndEcho.Projection;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Rendering;

/*
  AtlasOverlay — the Cartographer's Lens, drawn. Content only: it returns lines, so a test can assert what a
  player would see without a console. The play loop owns the screen and the keys.

  CartographerLens re-mines every movement event into a per-chapter atlas and blots a chapter you tore out; the
  ladder unlocks it at 15 ink and appends `lens.purchased`. This overlay is where the player receives what that
  receipt records.

  What it demonstrates, which is the point of a sample: a projection unlocked late, rebuilt over history already
  written, answering a question nobody asked while that history was being recorded. Nothing about the log changes.

  The maze comes from the seed, not from the lens. A page is a pure function of (chapter, campaign seed) — see
  PageCache, which is also how ReplayView draws any past chapter — so this needs no access to the lens's private
  page cache, and it cannot disagree with the map the player walked.
*/
internal static class AtlasOverlay
{
    // The glyphs are deliberately the map's own vocabulary: '#' a wall, '>' the stairs, '.' a tile you walked.
    // A '.' means the same thing here as on the play screen — somewhere you have been — so there is nothing new to
    // learn. Plain ASCII, like the controls bar, so it reads on every terminal.
    private const char Walked = '.';

    internal static IReadOnlyList<string> Lines(CartographerLens lens, CampaignState state, int chapter, bool color)
    {
        ArgumentNullException.ThrowIfNull(lens);
        ArgumentNullException.ThrowIfNull(state);

        var lines = new List<string>
        {
            string.Empty,
            "    " + Ansi.Paint("THE CARTOGRAPHER'S LENS", AnsiColor.BrightMagenta, color),
            string.Empty,
        };

        if (lens.IsBlotted(chapter))
        {
            // A torn-out chapter has no atlas, and drawing an empty grid would read as "you walked nowhere" rather
            // than "this page is gone". The lens blots it for the same reason the fold does: the events are
            // unreadable, so the honest answer is the absence, named.
            lines.Add("    " + Ansi.Paint(string.Create(CultureInfo.InvariantCulture, $"chapter {chapter}, torn out"), AnsiColor.Gray, color));
            lines.Add(string.Empty);
            lines.Add("    Its trail came away with the page. The lens re-reads the log,");
            lines.Add("    and the log no longer holds this chapter to read.");
        }
        else
        {
            var visited = lens.VisitedTiles(chapter);
            lines.Add("    " + Ansi.Paint(
                string.Create(CultureInfo.InvariantCulture, $"chapter {chapter} of {state.Scribe.Chapter}, {visited.Count} tiles walked"),
                AnsiColor.Gray,
                color));
            lines.Add(string.Empty);

            var page = new PageCache(state.Seed).For(chapter);
            var walked = new HashSet<Point>(visited);
            for (var y = 0; y < page.Grid.Height; y++)
            {
                var row = new char[page.Grid.Width];
                for (var x = 0; x < page.Grid.Width; x++)
                {
                    var here = new Point(x, y);
                    row[x] = !page.Grid.IsFloor(here) ? '#'
                        : here == page.Stairs ? '>'
                        : walked.Contains(here) ? Walked
                        : ' ';
                }

                lines.Add("  " + new string(row));
            }
        }

        lines.Add(string.Empty);
        // No ':' anywhere in this overlay, not even in prose ("any other key: back" would break the rule) — the game
        // reserves that glyph for the Habit lens's forecast and a test asserts it appears nowhere else.
        //
        // The paging keys are named only here. They must not reach the ? card, the controls bar or --help: a test
        // extracts every key those surfaces name and asserts PlayerInput.Map handles it, and Map has no case for
        // 'n' or 'p'; they belong to this overlay, not to the turn loop. The footer names a paging key only where
        // the page has a page to turn to.
        var footer = new List<string>();
        if (HasNextPage(chapter, state))
            footer.Add(Ansi.Paint("n", AnsiColor.BrightWhite, color) + " next chapter");
        if (HasPreviousPage(chapter))
            footer.Add(Ansi.Paint("p", AnsiColor.BrightWhite, color) + " previous");
        footer.Add(PageRenderer.WayBack);
        lines.Add("    " + string.Join("    ", footer));
        lines.Add(string.Empty);
        return lines;
    }

    // The atlas's pages run from chapter 1 to the scribe's chapter. The footer and the pager both read these two.
    internal static bool HasNextPage(int chapter, CampaignState state) => chapter < state.Scribe.Chapter;

    internal static bool HasPreviousPage(int chapter) => chapter > 1;
}
