using System.Globalization;
using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Rendering;
using Metatron.Testing;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Tests;

/*
  The HUD side panel — the "no-manual" surface. These prove the composed frame stays rectangular (map + gap +
  panel, every row equal width), that the OBJECTIVE tracks the puzzle, that the ECHO section reads correctly
  before and after it wakes, and that the legend + sanitized name are present. A cold-open player should be
  able to answer "what do I do / what's chasing me / what are these symbols" from this panel alone.
*/
public sealed class HudTests
{
    [Fact]
    public void The_composed_frame_map_plus_panel_is_rectangular()
    {
        var engine = Play(1, "Scribe", 30);
        var plain = TerminalProfile.Resolve(noColorFlag: true, quietFlag: false, outputRedirected: true, noColorEnv: false);
        var writer = new StringWriter();
        PageRenderer.Render(writer, engine.CurrentPage, engine.State, plain);

        var lines = writer.ToString().Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n');
        var mapRows = lines.Take(engine.CurrentPage.Grid.Height).ToList();
        mapRows.Select(r => r.Length).Distinct().Should().HaveCount(1, "every map+panel row is the same width");
        mapRows[0].Length.Should().BeGreaterThan(engine.CurrentPage.Grid.Width + 2, "each row carries the map, a gap, and the panel");
    }

    [Fact]
    public void The_objective_tracks_the_puzzle_key_then_door_or_plates()
    {
        var engine = Play(1, "Scribe", 0);
        Panel(engine).Should().Contain(l => l.Contains("Find the key", StringComparison.Ordinal), "with no key, the objective is to find it");

        // Drive to the key and take it; the objective must move off "find the key".
        var guard = 0;
        while (!engine.State.Scribe.HoldsKey(engine.CurrentPage.Lock.Id) && !engine.IsOver && guard++ < TestCampaign.TurnCeiling)
            engine.PlayTurn(AutoScribe.Decide(engine.State, engine.CurrentPage));

        engine.State.Scribe.HoldsKey(engine.CurrentPage.Lock.Id).Should().BeTrue();
        Panel(engine).Should().NotContain(l => l.Contains("Find the key", StringComparison.Ordinal), "once the key is held the objective advances");
    }

    [Fact]
    public void The_echo_section_counts_down_then_reports_the_hunt()
    {
        // Seed 1 is deterministic, so each state has exactly one right line. At turn 3 the Echo, which wakes after
        // twelve turns, is ten turns away; at turn 30 it is awake and hunting, the shadow is on the page too (" x2"),
        // four steps off and replaying exactly the Echo's lag behind.
        var early = Play(1, "Scribe", 3);
        EchoLines(early).Should().Equal(["still sleeping", "wakes in 10 turns"],
            "before it wakes, the panel counts down so its arrival is expected");

        var later = Play(1, "Scribe", 30);
        later.State.Echo.HasAppeared.Should().BeTrue();
        EchoLines(later).Should().Equal(["hunting you x2", "4 away, 12 behind"], "once awake, the panel names the threat");
    }
    [Fact]
    public void The_echo_panel_names_how_far_behind_the_echo_is_replaying()
    {
        // The Echo's EFFECTIVE lag - turn minus the turn it is replaying - is the game's one compounding,
        // non-spatial cost, and a shred moves it. The panel shows it, so a player can see it while deciding rather
        // than only through the forensic CLI.
        var engine = Play(1, "Scribe", 30);
        engine.State.Echo.HasAppeared.Should().BeTrue();

        // The CLAIM, not a restatement of the formula: on a run where nothing has been shredded the Echo replays
        // exactly GameRules.Lag turns behind, so that is the number the panel must show. Asserting the constant
        // rather than recomputing the same expression is what makes this test able to fail - an off-by-one here
        // would print 13 while the game's own text and constant say twelve.
        engine.State.Scribe.ShreddedChapters.Should().BeEmpty("this seed does not shred, so the lag is untouched");
        var expected = string.Create(CultureInfo.InvariantCulture, $"{GameRules.Lag} behind");
        Panel(engine).Should().Contain(
            l => l.Contains(expected, StringComparison.Ordinal),
            "the panel must name how many turns behind the Echo is replaying, not only how far away it is");
    }

    [Fact]
    public void The_whole_legend_fits_on_the_tightest_page()
    {
        // SidePanel renders height-2 body rows and SILENTLY TRUNCATES the rest, so a panel one line too long loses its
        // last row with no signal. The legend is the last section, so it is what truncation eats first; and chapter 1's
        // page is the shortest, so if the legend survives there it survives everywhere. Asserted as the OBSERVABLE
        // CONSEQUENCE: the panel's last content rows are the four legend rows, verbatim and in order. (A search for the
        // legend's words would pass on the objective and ink rows, which also say "key", "door", "plate" and "ink".)
        Enumerable.Range(1, GameRules.Chapters).Select(GameRules.GridHeight).Min()
            .Should().Be(GameRules.GridHeight(1), "the premise: chapter 1 is the tightest page");

        var engine = Play(1, "Scribe", 30);
        var body = Body(Hud.Panel(engine.State, engine.CurrentPage, GameRules.GridHeight(1), color: false));
        var content = body.Take(body.FindLastIndex(row => row.Length > 0) + 1).ToList();

        content.TakeLast(Hud.LegendLines(color: false).Count).Should().Equal(
            Hud.LegendLines(color: false).Select(row => "  " + row),
            "every legend row must still be drawn on a page {0} rows tall", GameRules.GridHeight(1));
    }

    [Fact]
    public void The_panel_shows_a_legend_and_the_sanitized_name()
    {
        const char esc = (char)27;
        var engine = Play(1, $"{esc}[31mEVE", 5); // an ANSI-injecting name must be defanged before it is drawn
        var panel = string.Join("\n", Panel(engine));

        panel.Should().Contain("LEGEND");
        panel.Should().Contain("you").And.Contain("exit").And.Contain("Echo");
        panel.Should().Contain("EVE").And.NotContain(esc.ToString());
    }

    [Fact]
    public void The_fading_trail_marks_your_recent_footsteps()
    {
        // No steps yet -> no trail. The '.' marker is unique to the trail now that the floor draws blank (the
        // map, panel, and controls bar use no '.'), so its presence/absence is a clean signal.
        RenderPlain(Play(1, "Scribe", 0)).Should().NotContain(".", "nothing walked yet, so no trail (and the floor draws blank)");
        RenderPlain(Play(1, "Scribe", 10)).Should().Contain(".", "after moving, your recent path is drawn as a faint '.' trail the Echo will retrace");
    }

    private static string RenderPlain(TurnEngine engine)
    {
        var plain = TerminalProfile.Resolve(noColorFlag: true, quietFlag: false, outputRedirected: true, noColorEnv: false);
        var writer = new StringWriter();
        PageRenderer.Render(writer, engine.CurrentPage, engine.State, plain);
        return writer.ToString();
    }

    private static IReadOnlyList<string> Panel(TurnEngine engine) =>
        Hud.Panel(engine.State, engine.CurrentPage, engine.CurrentPage.Grid.Height, color: false);

    // A plain panel's body rows with the border stripped: each row is "| " + content + "|", padded to the width.
    private static List<string> Body(IReadOnlyList<string> panel) =>
        [.. panel.Skip(1).Take(panel.Count - 2).Select(row => row[2..^1].TrimEnd())];

    // The two lines under THE ECHO.
    private static List<string> EchoLines(TurnEngine engine)
    {
        var body = Body(Panel(engine));
        var header = body.IndexOf("THE ECHO");
        return [.. body.Skip(header + 1).Take(2).Select(row => row.Trim())];
    }

    private static TurnEngine Play(ulong seed, string name, int turns)
    {
        var campaign = TestCampaign.Start(seed, name);
        for (var i = 0; i < turns && !campaign.Engine.IsOver; i++)
            campaign.Engine.PlayTurn(AutoScribe.Decide(campaign.State, campaign.Engine.CurrentPage));
        return campaign.Engine;
    }
}
