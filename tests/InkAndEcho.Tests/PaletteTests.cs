using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Rendering;
using Metatron.Testing;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Tests;

/*
  The palette is load-bearing for approachability: YOU must be instantly findable and every symbol distinct
  (the v1 scribe was dim white, lost in a wall of `#.k+>*`). These lock the colours so a refactor can't quietly
  wash the player out again. A colour is an SGR escape like ESC[92m; we assert the code precedes its glyph, and
  that plain mode still emits none.
*/
public sealed class PaletteTests
{
    private const char Esc = (char)27;

    [Fact]
    public void The_player_the_exit_and_the_walls_are_painted_their_distinct_colours()
    {
        var frame = RenderFirstFrame(colour: true);

        frame.Should().Contain($"{Esc}[92m@", "YOU are bright green — unmistakable at a glance");
        frame.Should().Contain($"{Esc}[96m>", "the exit is a cool bright cyan, distinct from YOU");
        frame.Should().Contain($"{Esc}[90m#", "walls recede in dim gray so the actors pop");
    }

    [Fact]
    public void Plain_mode_emits_no_colour_and_no_escape()
    {
        RenderFirstFrame(colour: false).Should().NotContain(Esc.ToString(),
            "a plain render carries no escape codes — safe for pipes, goldens, and legacy terminals");
    }

    private static string RenderFirstFrame(bool colour)
    {
        var campaign = TestCampaign.Start(1, "Palette");
        var (engine, state) = (campaign.Engine, campaign.State);

        var profile = colour
            ? TerminalProfile.Resolve(noColorFlag: false, quietFlag: false, outputRedirected: false, noColorEnv: false)
            : TerminalProfile.Resolve(noColorFlag: true, quietFlag: false, outputRedirected: true, noColorEnv: false);
        var writer = new StringWriter();
        PageRenderer.Render(writer, engine.CurrentPage, state, profile);
        return writer.ToString();
    }
}
