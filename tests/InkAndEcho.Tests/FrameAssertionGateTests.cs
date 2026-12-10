using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace InkAndEcho.Tests;

/*
  A BUILD-FAILING GATE OVER ONE KIND OF BAD ASSERTION: searching a whole rendered frame or panel for a bare character.

  Why it exists. The kind recurs, and each instance passes for the wrong reason rather than failing:
    * a glyph test that searches the whole panel, where 'k' occurs in "wakes in", '+' in the ASCII border, '/' in the
      title "1/6" and 'o' in the scribe's name - so dropping a glyph from the map still passes;
    * a width test that measures the rendered panel, after SidePanel has already truncated every line to fit, so an
      overlong label vanishes instead of failing;
    * a door test that compares a turn-0 frame with a game-over frame and matches '/' in the panel title.
  The shape is always the same: a frame is prose plus a border plus a title plus a name, so any single character a test
  looks for is probably already in it for an unrelated reason - and the assertion then passes for the wrong reason
  forever. So the kind is gated rather than each instance patched.

  What it refuses, precisely, and why nothing broader. Not every single-character assertion against a frame is wrong:
  asserting that ':' appears nowhere until the Habit lens is lit is a real frame-wide claim about a character reserved
  to one feature, and a lambda using Contains('|') to pick out map rows is not an assertion at all.

  So it refuses exactly one shape: a positive existence claim about a state glyph - the symbols the legend names, plus
  the Habit forecast's ':' (which the lit INK row prints too) - since those are the ones that collide with prose, a
  border, a title and the scribe's name. Every spelling of that claim is caught: `.Should().Contain` or `.And.Contain`,
  with the glyph as a literal or painted through Ansi.Paint. "The frame contains '/' somewhere"
  proves nothing, because the panel title reads "1/6". A negative claim is left alone: a glyph being absent from an
  entire frame is a meaningful, non-colliding thing to assert.

  THE FIX when it fires: address the smallest unit that carries the claim. Index the TILE (a plain-text render is one
  character per tile), take the legend ROWS, or read the state instead of the picture.
*/
public sealed partial class FrameAssertionGateTests
{
    // The calls that produce a whole frame or panel. A test that makes one of these AND asserts a bare character is
    // the shape being refused.
    private static readonly string[] Renderers = ["PageRenderer.Render(", "Hud.Panel(", "AtlasOverlay.Lines("];

    [Fact]
    public void No_test_searches_a_rendered_frame_for_a_bare_character()
    {
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Here(), "*.cs"))
        {
            var text = File.ReadAllText(file);
            if (!Renderers.Any(r => text.Contains(r, StringComparison.Ordinal)))
                continue;

            // Positive state-glyph existence claims only - see this type's header for why nothing broader is refused.
            foreach (var match in StateGlyphExistenceClaim().Matches(text).Cast<Match>())
            {
                var line = text.Take(match.Index).Count(c => c == '\n') + 1;
                offenders.Add($"{Path.GetFileName(file)}:{line}  {match.Value.Trim()}");
            }
        }

        offenders.Should().BeEmpty(
            "a rendered frame contains prose, a border, a title and the scribe's name, so asserting that a STATE"
            + " GLYPH appears somewhere in it proves nothing - the panel title alone contains '/'. Address the"
            + " smallest unit that carries the claim: index the tile, or take the legend rows. Offenders:\n{0}",
            string.Join('\n', offenders));
    }

    // A POSITIVE `.Should().Contain(x)` or `.And.Contain(x)` where x is one of those glyphs, written as a literal or as
    // Ansi.Paint of one. Not NotContain, not a bare Contains used as a lambda predicate, and not a multi-character phrase.
    [GeneratedRegex(
        @"(\.Should\(\)|\.And)\.Contain\(\s*(Ansi\.Paint\(\s*)?""(?<glyph>[@>k+/_o=*Ee:])""\s*[,)]",
        RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 2000)]
    private static partial Regex StateGlyphExistenceClaim();

    private static string Here([CallerFilePath] string here = "") =>
        Path.GetDirectoryName(here) ?? throw new InvalidOperationException("No caller path for the frame-assertion gate.");
}
