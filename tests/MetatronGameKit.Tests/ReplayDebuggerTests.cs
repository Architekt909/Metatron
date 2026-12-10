using MetatronGameKit.Cli;
using MetatronGameKit.Verification;

namespace MetatronGameKit.Tests;

/*
  The replay-as-debugger scaffold, game-agnostic. These prove the step/quit loop without any game: it visits
  every frame in order when played straight through, advances one frame per keypress, and quits on q/Q leaving
  the later frames untouched (the record is never mutated, so you can always replay again). The RECONSTRUCTION
  half — RebuildEphemeral at each frame == the prefix fold — is proven per-game against a real store, since
  only the game knows how to fold and render.
*/
public sealed class ReplayDebuggerTests
{
    [Fact]
    public void Walk_with_no_input_renders_every_frame_in_order_then_the_epilogue()
    {
        var frames = new long[] { 5, 9, 14, 20 };
        var visited = new List<long>();
        var output = new StringWriter();

        ReplayDebugger.Walk(frames, visited.Add, input: null, output, "the record ends");

        visited.Should().Equal(frames);
        output.ToString().Should().Contain("the record ends");
    }

    [Fact]
    public void Walk_advances_one_frame_per_keypress_through_the_whole_run()
    {
        var frames = new long[] { 1, 2, 3 };
        var visited = new List<long>();
        var input = new ScriptedInputSource(new StringReader("   ")); // three non-quit keys

        ReplayDebugger.Walk(frames, visited.Add, input, new StringWriter(), "done");

        visited.Should().Equal(frames);
    }

    [Fact]
    public void Walk_quits_early_on_q_leaving_later_frames_unrendered()
    {
        var frames = new long[] { 1, 2, 3, 4 };
        var visited = new List<long>();
        var input = new ScriptedInputSource(new StringReader(" q")); // step once, then quit

        ReplayDebugger.Walk(frames, visited.Add, input, new StringWriter(), "done");

        // Frame 1 renders before the first key; the space steps to 2; 'q' after 2 stops the walk.
        visited.Should().Equal(1L, 2L);
    }

    [Theory]
    [InlineData('q')]
    [InlineData('Q')]
    public void Walk_treats_quit_case_insensitively(char quit)
    {
        var visited = new List<long>();
        var input = new ScriptedInputSource(new StringReader(quit.ToString()));

        ReplayDebugger.Walk([1, 2, 3], visited.Add, input, new StringWriter(), "x");

        visited.Should().Equal(1L); // rendered the first frame, then quit
    }
}
