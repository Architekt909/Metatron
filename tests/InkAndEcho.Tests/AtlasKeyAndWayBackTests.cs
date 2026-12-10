using System.Globalization;
using System.Text.RegularExpressions;
using InkAndEcho.Cli;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Rendering;
using MetatronGameKit.Cli;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Tests;

/*
  The atlas key and the way back from the overlays, read from the surfaces that name them (the controls bar, --help,
  the unlock message, the help cards, the atlas footer and the panel's ink row), and the overlays driven through
  PlayOverlays.Handle with scripted keys and a StringWriter. Pure: no test reads or writes a Console stream, so none
  needs the console collection.
*/
public sealed class AtlasKeyAndWayBackTests
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    // Plain text with no screen clear: what a test can read whole.
    private static readonly TerminalProfile Plain =
        TerminalProfile.Resolve(noColorFlag: true, quietFlag: false, outputRedirected: true, noColorEnv: false);

    private const string Esc = "\u001b";
    private const string Enter = "\r";

    // The key after the scripted dismissal: the first key an overlay leaves unread.
    private const char Marker = 'x';

    [Fact]
    public void The_controls_bar_names_a_letter_key_for_the_atlas() =>
        AtlasKeyOf(PageRenderer.ControlsBar(color: false)).Should().NotBeNull(
            "the bar under the map is where a player looks for the atlas key");

    [Fact]
    public void Help_names_the_same_atlas_key_as_the_controls_bar()
    {
        var helpKey = AtlasKeyOf(InkAndEchoCli.UsageText);

        helpKey.Should().NotBeNull("--help lists the play keys, so it names the atlas key");
        helpKey.Should().Be(AtlasKeyOf(PageRenderer.ControlsBar(color: false)), "--help and the bar name one atlas key");
    }

    [Fact]
    public void The_unlock_message_names_the_atlas_and_no_key()
    {
        // The line LensBeat picks for a newly owned Cartographer.
        var unlock = PlayCommand.LensBeat([LensName.Cartographer], []);

        unlock.Should().Contain("atlas", "the message tells the player what was lit");
        unlock.Should().NotContain("Press", "the message names no key");
        unlock.Should().NotContainEquivalentOf("key", "the message names no key");
        unlock.Should().NotContain("?", "the help key does not open the atlas");
    }

    [Fact]
    public void The_atlas_footer_names_ESC_and_ENTER_as_the_way_back_to_the_book()
    {
        var campaign = TestCampaign.Start(seed: 7);
        var lens = AtlasSource.CatchUp(null, campaign.Log, owned: true)!;

        var footer = AtlasOverlay.Lines(lens, campaign.State, campaign.State.Scribe.Chapter, color: false)
            .Last(l => !string.IsNullOrWhiteSpace(l));

        footer.Should().Contain("ESC").And.Contain("ENTER").And.Contain("book");
    }

    [Fact]
    public void The_in_play_card_shows_the_way_back_and_no_launch_menu()
    {
        var inPlay = HowToPlay.Lines(CardKind.InPlay, color: false);
        var card = string.Join("\n", inPlay);

        inPlay.Should().Contain(l => l.Contains(PageRenderer.WayBack, StringComparison.Ordinal), "the card says how to leave it");
        card.Should().NotContain("demo", "the launch menu stays on the launch card");
        card.Should().NotContain("ENTER play", "the launch menu stays on the launch card");
        string.Join("\n", HowToPlay.Lines(CardKind.Launch, color: false)).Should().Contain("demo", "the launch card keeps its menu");
    }

    [Theory]
    [InlineData(Esc)]
    [InlineData(Enter)]
    public void The_help_key_shows_the_in_play_card_and_one_key_returns_to_the_book(string dismissal)
    {
        var (state, atlas) = AnOwnedAtlas();
        var output = new StringWriter();
        var keys = Keys(dismissal + Marker);

        var result = PlayOverlays.Handle(PageRenderer.HelpKeyName[0], output, keys, () => atlas, state, Plain);

        result.Should().Be(OverlayResult.Shown);
        output.ToString().Should().Contain(PageRenderer.WayBack, "the in-play card is drawn");
        output.ToString().Should().NotContain(AtlasTitle(atlas, state), "the help card is never followed by the atlas");
        keys.Next()!.Value.Char.Should().Be(Marker, "the card reads exactly one key");
    }

    [Theory]
    [InlineData(Esc)]
    [InlineData(Enter)]
    public void The_atlas_key_opens_the_owned_atlas_and_one_key_returns_to_the_book(string dismissal)
    {
        var (state, atlas) = AnOwnedAtlas();
        var output = new StringWriter();
        var keys = Keys(dismissal + Marker);

        var result = PlayOverlays.Handle(PageRenderer.AtlasKeyName[0], output, keys, () => atlas, state, Plain);

        result.Should().Be(OverlayResult.Shown);
        output.ToString().Should().Contain(AtlasTitle(atlas, state), "the atlas is drawn");
        output.ToString().Should().Contain(PageRenderer.WayBack, "the atlas footer says how to leave it");
        keys.Next()!.Value.Char.Should().Be(Marker, "a key that does not turn the page is the only key read");
    }

    [Fact]
    public void The_atlas_key_before_the_atlas_is_lit_draws_nothing_and_reads_no_key()
    {
        var (state, _) = AnOwnedAtlas();
        var output = new StringWriter();
        var keys = Keys(Marker.ToString());

        var result = PlayOverlays.Handle(PageRenderer.AtlasKeyName[0], output, keys, () => null, state, Plain);

        result.Should().Be(OverlayResult.AtlasNotLit);
        output.ToString().Should().BeEmpty();
        keys.Next()!.Value.Char.Should().Be(Marker, "no key is read");
        FlavorBank.AtlasUnlit.Should().Contain("atlas")
            .And.Contain(GameRules.CartographerLensThreshold.ToString(CultureInfo.InvariantCulture))
            .And.Contain("ink");
    }

    [Theory]
    [InlineData(PageRenderer.HelpKeyName)]
    [InlineData(PageRenderer.AtlasKeyName)]
    public void With_no_keyboard_an_overlay_key_draws_nothing_and_asks_for_no_atlas(string key)
    {
        var (state, atlas) = AnOwnedAtlas();
        var output = new StringWriter();
        var asked = 0;

        var result = PlayOverlays.Handle(key[0], output, keys: null, () => { asked++; return atlas; }, state, Plain);

        result.Should().Be(OverlayResult.NoKeyboard);
        output.ToString().Should().BeEmpty();
        asked.Should().Be(0, "with no keyboard the atlas is not folded");
    }

    [Fact]
    public void A_key_that_opens_no_overlay_reads_no_key_and_draws_nothing()
    {
        var (state, atlas) = AnOwnedAtlas();
        var output = new StringWriter();
        var keys = Keys(Marker.ToString());

        PlayOverlays.Handle(Marker, output, keys, () => atlas, state, Plain).Should().Be(OverlayResult.NotAnOverlay);
        output.ToString().Should().BeEmpty();
        keys.Next()!.Value.Char.Should().Be(Marker, "no key is read");

        PlayOverlays.IsOverlayKey(Marker).Should().BeFalse();
        PlayOverlays.IsOverlayKey(PageRenderer.HelpKeyName[0]).Should().BeTrue();
        PlayOverlays.IsOverlayKey(PageRenderer.AtlasKeyName[0]).Should().BeTrue();
        PlayOverlays.IsOverlayKey(char.ToUpperInvariant(PageRenderer.AtlasKeyName[0])).Should().BeTrue("the atlas key opens in either case");
    }

    [Fact]
    public void The_ink_row_names_the_atlas_key_once_the_atlas_is_owned()
    {
        var campaign = OwnedCampaign();
        var panel = Hud.Panel(campaign.State, campaign.Engine.CurrentPage, campaign.Engine.CurrentPage.Grid.Height, color: false);

        // The ink row reads "* ink <count>"; the legend's "* ink" has no count after it.
        var inkRow = panel.Single(row => Regex.IsMatch(row, @"\* ink \d", RegexOptions.CultureInvariant, MatchTimeout));

        inkRow.TrimEnd('|', ' ').Should().EndWith(PageRenderer.AtlasKeyName + " atlas");
    }

    private static ScriptedInputSource Keys(string script) => new(new StringReader(script));

    // A campaign played on an in-memory log until the Cartographer is owned, and still running.
    private static TestCampaign OwnedCampaign()
    {
        var campaign = TestCampaign.Start(seed: 48);
        campaign.PlayUntil(s => s.Scribe.LensesPurchased.Contains(LensName.Cartographer, StringComparer.Ordinal))
            .Should().BeTrue("the campaign reaches the atlas unlock");
        return campaign;
    }

    // An owned campaign's state and the atlas folded from its log.
    private static (CampaignState State, CartographerLens Atlas) AnOwnedAtlas()
    {
        var campaign = OwnedCampaign();
        return (campaign.State, AtlasSource.CatchUp(null, campaign.Log, owned: true)!);
    }

    // The atlas page's title: its first line with text.
    private static string AtlasTitle(CartographerLens atlas, CampaignState state) =>
        AtlasOverlay.Lines(atlas, state, state.Scribe.Chapter, color: false).First(l => !string.IsNullOrWhiteSpace(l)).Trim();

    // The letter of the one "<letter> atlas" segment in the lines of `text`, or null when there is none. A segment is
    // the text between commas, sentence breaks and gaps of two or more spaces.
    private static char? AtlasKeyOf(string text)
    {
        var keys = text.Split('\n')
            .SelectMany(line => Regex.Split(line, @",|\.\s|\s{2,}", RegexOptions.None, MatchTimeout))
            .Select(segment => Regex.Match(
                segment.Trim(), @"^(?<key>[a-z]) atlas\b", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, MatchTimeout))
            .Where(m => m.Success)
            .Select(m => m.Groups["key"].Value[0])
            .ToList();

        keys.Should().HaveCountLessThanOrEqualTo(1, "one segment names the atlas key");
        return keys.Count == 1 ? keys[0] : null;
    }
}
