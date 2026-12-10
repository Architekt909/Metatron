using InkAndEcho.Cli;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Rendering;
using MetatronGameKit.Cli;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Tests;

/*
  What the atlas footer offers on each page, what an overlay key does under --quiet, and the bar under the map while
  the bot plays. The --auto run captures stdout, so the class is in the console collection.
*/
[Collection(ConsoleCapture.Collection)]
public sealed class AtlasPagingAndWatchBarTests
{
    private const char Marker = 'x';

    private static readonly TerminalProfile Plain =
        TerminalProfile.Resolve(noColorFlag: true, quietFlag: false, outputRedirected: true, noColorEnv: false);

    private static readonly TerminalProfile Quiet =
        TerminalProfile.Resolve(noColorFlag: true, quietFlag: true, outputRedirected: true, noColorEnv: false);

    [Fact]
    public void The_atlas_footer_offers_only_the_paging_keys_that_turn_a_page()
    {
        var (state, atlas) = AtlasOverThreeChapters();
        var last = state.Scribe.Chapter;

        var first = Footer(atlas, state, 1);
        first.Should().Contain("next chapter", "page 1 has a page after it");
        first.Should().NotContain("previous", "page 1 has no page before it, and p there closes the atlas");

        var middle = Footer(atlas, state, 2);
        middle.Should().Contain("next chapter").And.Contain("previous", "a middle page turns both ways");

        var opening = Footer(atlas, state, last);
        opening.Should().NotContain("next chapter", "the atlas opens on the latest page, where n closes it");
        opening.Should().Contain("previous");

        foreach (var footer in new[] { first, middle, opening })
            footer.Should().Contain(PageRenderer.WayBack, "every page names the way back to the book");
    }

    [Fact]
    public void Each_paging_key_the_opening_footer_offers_turns_the_page()
    {
        var (state, atlas) = AtlasOverThreeChapters();
        var output = new StringWriter();
        var keys = new ScriptedInputSource(new StringReader("p" + Marker));

        PlayOverlays.Handle(PageRenderer.AtlasKeyName[0], output, keys, () => atlas, state, Plain).Should().Be(OverlayResult.Shown);

        var before = AtlasOverlay.Lines(atlas, state, state.Scribe.Chapter - 1, color: false)
            .Single(l => l.Contains("tiles walked", StringComparison.Ordinal));
        output.ToString().Should().Contain(before, "p turns to the page before the opening one");
        keys.Next().Should().BeNull("p turned the page and the marker closed the atlas");
    }

    [Theory]
    [InlineData(PageRenderer.HelpKeyName)]
    [InlineData(PageRenderer.AtlasKeyName)]
    public void Under_quiet_an_overlay_key_draws_nothing_and_reads_no_key(string key)
    {
        var (state, atlas) = AtlasOverThreeChapters();
        var output = new StringWriter();
        var keys = new ScriptedInputSource(new StringReader(Marker.ToString()));

        var result = PlayOverlays.Handle(key[0], output, keys, () => atlas, state, Quiet);

        result.Should().NotBe(OverlayResult.Shown, "--quiet draws no page, so no page would cover the overlay");
        output.ToString().Should().BeEmpty("--quiet draws no screen");
        keys.Next()!.Value.Char.Should().Be(Marker, "a key the overlay does not draw for is not read");
    }

    [Fact]
    public async Task The_bot_plays_under_a_bar_that_names_no_play_key()
    {
        using var temp = new TempDir();
        var db = temp.PathTo("auto.db");
        var keys = TestKeys.RevocableChoice();

        var (exit, screen, _) = await ConsoleCapture.RunAsync(
            () => PlayVerb.RunAsync(keys, "play", db, "--seed", "8", "--name", GameRules.DefaultScribeName, "--auto", "--no-color"));

        exit.Should().Be(ExitCodes.Ok);
        screen.Should().Contain("INK & ECHO", "the frames are drawn");
        screen.Should().NotContain(PageRenderer.Controls, "under --auto a play key does nothing, and on a keyboard any key stops the bot");
    }

    private static string Footer(CartographerLens atlas, CampaignState state, int chapter) =>
        AtlasOverlay.Lines(atlas, state, chapter, color: false).Single(l => l.Contains(PageRenderer.WayBack, StringComparison.Ordinal));

    // A campaign on an in-memory log that owns the atlas and stands on chapter 3 or later, and the atlas over it.
    private static (CampaignState State, CartographerLens Atlas) AtlasOverThreeChapters()
    {
        var campaign = TestCampaign.Start(seed: 6);
        campaign.PlayUntil(s => s.Scribe.Chapter >= 3 && s.Scribe.LensesPurchased.Contains(LensName.Cartographer, StringComparer.Ordinal))
            .Should().BeTrue("the campaign owns the atlas and reaches chapter 3");
        return (campaign.State, AtlasSource.CatchUp(null, campaign.Log, owned: true)!);
    }
}
