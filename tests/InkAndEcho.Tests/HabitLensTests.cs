using InkAndEcho.Bookbinder;
using InkAndEcho.Cli;
using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Rendering;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Tests;

/*
  The Habit Lens — the "snare-planning" view (ADR-0080 DESIGN). Its claim is strong and testable: the tiles it
  forecasts ARE the Echo's actual future, because the Echo's future is the player's logged past replayed from
  the held cursor. We prove the forecast equals what the Echo then does, and that the overlay is drawn only
  when the lens has been bought.
*/
public sealed class HabitLensTests
{
    [Fact]
    public void Each_lens_lights_with_its_own_words()
    {
        // A beat chosen on the lens COUNT moving would print the HABIT lens's line - about a forecast the
        // Cartographer does not draw - when the Cartographer lights. The two lines must be distinct, and each must
        // describe what its own lens actually does.
        // DRIVE THE SELECTOR, not the constants: asserting only that the two lines differ would pass count-based
        // selection unchanged.
        PlayCommand.LensBeat([LensName.Habit], []).Should().Be(FlavorBank.LensLit,
            "the first lens to light is the Habit lens, and it speaks about its forecast glyph");
        PlayCommand.LensBeat([LensName.Habit, LensName.Cartographer], [LensName.Habit])
            .Should().Be(FlavorBank.CartographerLit,
                "the Cartographer lighting SECOND is the case a count-based choice gets wrong");
        PlayCommand.LensBeat([LensName.Cartographer], []).Should().Be(FlavorBank.CartographerLit,
            "and it speaks its own words whatever order it lights in");

        FlavorBank.LensLit.Should().NotBe(FlavorBank.CartographerLit);
        FlavorBank.CartographerLit.Should().Contain("atlas", "the Cartographer's words must send the player to the thing it built")
            .And.NotContain("Echo is about to step", "that is the Habit lens's promise, not this one's");
    }

    [Fact]
    public void The_forecast_is_exactly_the_Echos_actual_future()
    {
        var campaign = TestCampaign.Start(seed: 1, name: "Habit");
        var engine = campaign.Engine;
        var state = campaign.State;

        // Twenty deterministic steps (past Lag, so the Echo is active and tracing the trail). Move-only means no
        // snare and no lost spell, so the forecast is a clean replay of the player's own positions.
        for (var turn = 1; turn <= 20; turn++)
            engine.PlayTurn(PlayerAction.Move(1, 0));

        // What the lens would draw NOW: the Echo's next five tiles.
        var forecast = HabitLens.Forecast(state, 5);
        forecast.Should().HaveCount(5, "no lost spell or chapter change, so all five upcoming replays are visible");

        // Play those five turns for real and record where the Echo actually went.
        var actual = new List<Point>();
        for (var turn = 21; turn <= 25; turn++)
        {
            engine.PlayTurn(PlayerAction.Move(1, 0));
            actual.Add(state.Echo.EchoPosition);
        }

        actual.Should().Equal(forecast, "the Habit Lens forecast IS the Echo's future — its future is your logged past");
    }

    [Fact]
    public void The_forecast_overlay_is_drawn_only_when_the_lens_is_owned()
    {
        // Auto-solve ~25 turns so the scribe (and its trail) stay on the real map and the Echo is active in the
        // current chapter with a RICH upcoming trail — several forecast tiles, so at least one is plain floor the
        // renderer can draw (a lone forecast tile can hide under the scribe/Echo/an object). The bot Steps, so
        // ink may auto-light the lens along the way — which is why the assertion below is a biconditional.
        var campaign = TestCampaign.Start(seed: 1, name: "Habit");
        campaign.PlayUntil(s => s.Turn >= 25);
        var engine = campaign.Engine;
        var state = campaign.State;
        HabitLens.Forecast(state, GameRules.Lag).Should().NotBeEmpty("the Echo is active in this chapter, so it has an upcoming trail");

        var plain = TerminalProfile.Resolve(noColorFlag: true, quietFlag: false, outputRedirected: true, noColorEnv: false);

        // The forecast overlay (the faint ':') is a PAID view: present IFF the Habit lens is owned. Absence is checked
        // over the whole frame, which is a real claim: nothing else draws a ':' until the lens is lit. Presence is read
        // AT THE FORECAST TILES, because once the lens is lit the panel's INK row prints ':' too, so a frame-wide
        // search would pass with the map drawing no forecast at all.
        if (!state.Scribe.LensesPurchased.Contains(LensName.Habit, StringComparer.Ordinal))
        {
            Render(engine, state, plain).Should().NotContain(":", "unbought, the forecast trail is not drawn");
            engine.PlayTurn(PlayerAction.UnlockLens(LensName.Habit));
        }

        var frame = Render(engine, state, plain);
        HabitLens.Forecast(state, GameRules.Lag).Select(tile => GlyphAt(frame, tile))
            .Should().Contain(':', "once owned, the lens draws the Echo's coming line on the floor it will cross");
    }

    // The character a plain frame draws at one tile: the frame's line y is the map's row y, one character per tile.
    private static char GlyphAt(string frame, Point tile) => frame.Split('\n')[tile.Y][tile.X];

    private static string Render(TurnEngine engine, CampaignState state, TerminalProfile plain)
    {
        var writer = new StringWriter();
        PageRenderer.Render(writer, engine.CurrentPage, state, plain);
        return writer.ToString();
    }
}
