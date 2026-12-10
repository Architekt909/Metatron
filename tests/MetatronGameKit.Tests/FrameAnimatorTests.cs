using MetatronGameKit.Terminal;

namespace MetatronGameKit.Tests;

/*
  The animation primitive. Three contracts: it is a COMPLETE no-op when disabled (so quiet/scripted/golden runs
  stay deterministic and effect-free), it draws every frame in order when enabled, and a keypress cuts it short.
*/
public sealed class FrameAnimatorTests
{
    [Fact]
    public async Task Disabled_writes_nothing_at_all()
    {
        var writer = new StringWriter();
        await FrameAnimator.PlayAsync(writer, ["a", "b", "c"], enabled: false, delay: () => Task.CompletedTask);
        writer.ToString().Should().BeEmpty("a disabled animator never touches the output — effects vanish in quiet/CI runs");
    }

    [Fact]
    public async Task Enabled_draws_every_frame_in_order()
    {
        var writer = new StringWriter();
        var delays = 0;
        await FrameAnimator.PlayAsync(writer, ["one", "two", "three"], enabled: true, delay: () => { delays++; return Task.CompletedTask; });

        var output = writer.ToString();
        output.Should().Contain("one").And.Contain("two").And.Contain("three");
        output.IndexOf("one", StringComparison.Ordinal).Should().BeLessThan(output.IndexOf("three", StringComparison.Ordinal), "frames play in order");
        delays.Should().Be(2, "a delay runs BETWEEN frames — three frames, two gaps");
    }

    [Fact]
    public async Task A_keypress_cuts_the_animation_short()
    {
        var writer = new StringWriter();
        var drawn = 0;
        // Abort reports "a key was pressed" after the first frame is drawn.
        await FrameAnimator.PlayAsync(writer, ["1", "2", "3", "4"], enabled: true, delay: () => Task.CompletedTask, abort: () => ++drawn >= 1);
        writer.ToString().Should().Contain("1").And.NotContain("4", "the animation stopped after the first frame's keypress");
    }
}
