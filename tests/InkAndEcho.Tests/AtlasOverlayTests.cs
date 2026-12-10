using System.Globalization;
using InkAndEcho.Bookbinder;
using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Rendering;
using Metatron;
using Metatron.Projections;
using Metatron.Testing;
using MetatronGameKit.Rng;

namespace InkAndEcho.Tests;

/*
  The Cartographer's Lens, drawn.

  THE DEFECT THIS TIER GUARDS AGAINST: a lens that is complete and unit-tested but never constructed by the game,
  while the ladder appends `lens.purchased` for it. Tests that build the projection themselves cannot see that —
  the tier meant to prove the feature would be supplying the input the app is supposed to supply. So these tests assert the OBSERVABLE
  CONSEQUENCE — what a player would see on the screen — over a lens driven from a real campaign's log.
*/
public sealed class AtlasOverlayTests
{
    [Fact]
    public void An_unlocked_run_builds_an_atlas_of_the_tiles_it_walked()
    {
        var (lens, state) = AtlasOverA(seed: 7);

        lens.VisitedTiles(1).Should().NotBeEmpty("the atlas re-mines the movement events the run already wrote");
        AtlasOverlay.Lines(lens, state, 1, color: false)
            .Should().Contain(l => l.Contains("tiles walked", StringComparison.Ordinal),
                "the overlay names how much of the chapter the player covered");
    }

    [Fact]
    public void Every_marked_tile_is_one_the_run_visited()
    {
        // The assertion that can actually fail: every '.' drawn must be a tile the lens says was walked, at the
        // same coordinates. A maze drawn from the wrong seed, or an off-by-one in the row/column mapping, breaks
        // this even though the screen would still look plausible.
        var (lens, state) = AtlasOverA(seed: 7);
        var visited = new HashSet<Point>(lens.VisitedTiles(1));
        var page = Bindery.Bind(1, new SplitMix64Rng(state.Seed));
        var rows = AtlasOverlay.Lines(lens, state, 1, color: false)
            .Where(l => l.StartsWith("  #", StringComparison.Ordinal)).ToList();

        rows.Should().HaveCount(page.Grid.Height, "the overlay draws the chapter at FULL SIZE, one row per grid row");
        var marked = 0;
        for (var y = 0; y < rows.Count; y++)
        {
            var row = rows[y][2..];
            for (var x = 0; x < row.Length; x++)
            {
                if (row[x] != '.')
                    continue;
                visited.Should().Contain(new Point(x, y),
                    "a marked tile at ({0},{1}) must be one the run actually walked, not a mis-mapped cell", x, y);
                marked++;
            }
        }

        marked.Should().BeGreaterThan(0, "the run walked somewhere, so the check must have had something to check");
    }

    [Fact]
    public void A_shredded_chapter_renders_as_a_blot_page()
    {
        var (lens, state) = AtlasOverA(seed: 7, shredChapterOne: true);

        lens.IsBlotted(1).Should().BeTrue("the run tore out chapter 1");
        var lines = AtlasOverlay.Lines(lens, state, 1, color: false);
        lines.Should().Contain(l => l.Contains("torn out", StringComparison.Ordinal),
            "a torn-out chapter must be NAMED as gone, not drawn as a chapter nobody walked");
        lines.Should().NotContain(l => l.StartsWith("  #", StringComparison.Ordinal),
            "a blot page draws no grid at all");
    }

    [Fact]
    public void Paging_stops_at_the_chapters_the_run_reached()
    {
        // The lens cannot tell "never entered" from "entered and walked nothing" - VisitedTiles returns an empty
        // set for both - so the overlay's caller must bound paging by the fold's chapter, never by asking the lens.
        var (lens, state) = AtlasOverA(seed: 7);

        state.Scribe.Chapter.Should().BeGreaterThan(0);
        lens.VisitedTiles(state.Scribe.Chapter + 5).Should().BeEmpty(
            "a chapter the run never entered is indistinguishable from one it walked nothing in, which is why the bound is the fold's");
        var bound = string.Create(CultureInfo.InvariantCulture, $"of {state.Scribe.Chapter}");
        AtlasOverlay.Lines(lens, state, 1, color: false)
            .Should().Contain(l => l.Contains(bound, StringComparison.Ordinal),
                "the header states the bound the player can page within");
    }

    [Fact]
    public void The_overlay_borrows_no_glyph_that_means_something_else()
    {
        // ':' is the Habit forecast and means "the Echo will step here"; the play frame asserts it appears nowhere
        // until that lens is lit. The atlas must not borrow it, and must not put a '.' outside its own grid, where
        // a '.' means "somewhere you walked".
        var (lens, state) = AtlasOverA(seed: 7);
        var lines = AtlasOverlay.Lines(lens, state, 1, color: false);

        lines.Should().NotContain(l => l.Contains(':', StringComparison.Ordinal),
            "':' is the forecast glyph and belongs to the Habit lens alone");
        lines.Where(l => !l.StartsWith("  #", StringComparison.Ordinal))
            .Should().NotContain(l => l.Contains('.', StringComparison.Ordinal),
                "outside the grid a '.' would read as a trail mark");
    }

    [Fact]
    public void The_atlas_stays_out_of_the_state_snapshot()
    {
        // StateSnapshot() is what the state goldens and the parity oracle compare byte-for-byte. The lens is a
        // SEPARATE projection with its own state and CampaignState holds no reference to it, so this pins the
        // boundary directly rather than waiting for a golden to notice.
        var (lens, state) = AtlasOverA(seed: 7);

        lens.VisitedTiles(1).Should().NotBeEmpty("there IS atlas state that could leak");
        state.StateSnapshot().Should().NotContain("atlas").And.NotContain("visited").And.NotContain("cartographer");
    }

    [Fact]
    public void The_atlas_shows_what_was_walked_after_it_was_built()
    {
        // THE BUG THIS EXISTS FOR: a lens built once and never updated misses every tile walked after the unlock,
        // and draws a chapter entered afterwards as "0 tiles walked" over an empty maze while the player stands on
        // it. A test that builds the lens only AFTER the run ends cannot see that, so this one builds it mid-run.
        var (log, engine, state) = CampaignInProgress(seed: 7);
        var atlas = AtlasSource.CatchUp(null, log, owned: true);
        atlas.Should().NotBeNull();
        var chapterWhenBuilt = state.Scribe.Chapter;
        var tilesWhenBuilt = atlas!.VisitedTiles(chapterWhenBuilt).Count;

        // Keep playing. Without the catch-up the atlas stays frozen at the moment above.
        var guard = 0;
        while (state.Scribe.Chapter == chapterWhenBuilt && !engine.IsOver && guard++ < TestCampaign.TurnCeiling)
            engine.PlayTurn(AutoScribe.Decide(state, engine.CurrentPage));

        atlas = AtlasSource.CatchUp(atlas, log, owned: true);

        atlas!.VisitedTiles(chapterWhenBuilt).Count.Should().BeGreaterThan(tilesWhenBuilt,
            "the tiles walked after the lens was built must appear in it");
        atlas.VisitedTiles(state.Scribe.Chapter).Should().NotBeEmpty(
            "the chapter the player is standing in must not draw as a floor nobody crossed");
    }

    [Fact]
    public void A_chapter_shredded_after_the_atlas_was_built_comes_back_blotted()
    {
        // The same freeze, in the form that contradicts the library's headline: the atlas kept drawing the trail of
        // a chapter whose events the log no longer holds. CartographerLens.Apply handles a late ChapterShredded, so
        // catching up is all that was missing.
        var (log, engine, state) = CampaignInProgress(seed: 7);
        var atlas = AtlasSource.CatchUp(null, log, owned: true);
        atlas!.IsBlotted(1).Should().BeFalse("chapter 1 is intact when the atlas is built");
        atlas.VisitedTiles(1).Should().NotBeEmpty();

        engine.PlayTurn(PlayerAction.Shred(1));
        atlas = AtlasSource.CatchUp(atlas, log, owned: true);

        atlas!.IsBlotted(1).Should().BeTrue("the chapter was torn out after the atlas was built");
        atlas.VisitedTiles(1).Should().BeEmpty("its trail came away with the page");
        AtlasOverlay.Lines(atlas, state, 1, color: false)
            .Should().Contain(l => l.Contains("torn out", StringComparison.Ordinal));
    }

    [Fact]
    public void An_unowned_lens_yields_no_atlas()
    {
        var (log, _, _) = CampaignInProgress(seed: 7);
        AtlasSource.CatchUp(null, log, owned: false).Should().BeNull("nothing is drawn for a lens nobody bought");
    }

    // A campaign STILL IN PROGRESS, with its log, engine and state - so a test can build an atlas mid-run and then
    // keep playing. The helper below (AtlasOverA) ends the run first, which is what hid the staleness bug.
    private static (IEventLog Log, TurnEngine Engine, CampaignState State) CampaignInProgress(ulong seed)
    {
        var campaign = TestCampaign.Start(seed);
        campaign.PlayUntil(state => state.Scribe.Chapter >= 2);
        return (campaign.Log, campaign.Engine, campaign.State);
    }

    // Drive a real campaign on an in-memory log, then buy the lens the way the game will: construct it and run ONE
    // Replayer.Rebuild over the log already written. Returns the lens and the campaign's folded state.
    private static (CartographerLens Lens, CampaignState State) AtlasOverA(ulong seed, bool shredChapterOne = false)
    {
        var campaign = TestCampaign.Start(seed);
        var (log, state, engine) = (campaign.Log, campaign.State, campaign.Engine);
        campaign.PlayUntil(s => s.Scribe.Chapter >= 2);

        if (shredChapterOne)
            engine.PlayTurn(PlayerAction.Shred(1));

        var lens = new CartographerLens(EventRegistry.PostRebinding());
        new Replayer(log).Rebuild(lens);
        return (lens, state);
    }
}
