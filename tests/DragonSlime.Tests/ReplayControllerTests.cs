using CsCheck;
using DragonSlime.Cli;

namespace DragonSlime.Tests;

/*
  ReplayController is the playback state machine. These tests cover EXPECTED, ACCIDENTAL, and ADVERSARIAL
  input — including the "cat dancing on the keyboard" case — and assert the invariants never break:
  the cursor stays in range, the speed stays within its bounds (100ms..10,000ms), and nothing throws.
*/
public sealed class ReplayControllerTests
{
    [Fact]
    public void Space_toggles_pause()
    {
        var control = new ReplayController(turnCount: 10, startPaused: false);
        control.Handle(ConsoleKey.Spacebar);
        control.Paused.Should().BeTrue();
        control.Handle(ConsoleKey.Spacebar);
        control.Paused.Should().BeFalse();
    }

    [Fact]
    public void Right_then_left_steps_and_autopauses()
    {
        var control = new ReplayController(turnCount: 10, startPaused: false);

        control.Handle(ConsoleKey.RightArrow);
        control.Cursor.Should().Be(1);
        control.Paused.Should().BeTrue("stepping should pause so you can read the frame");

        control.Handle(ConsoleKey.LeftArrow);
        control.Handle(ConsoleKey.LeftArrow);
        control.Cursor.Should().Be(0, "rewinding past the start clamps at 0");
    }

    [Fact]
    public void Right_arrow_clamps_at_the_last_turn()
    {
        var control = new ReplayController(turnCount: 3, startPaused: true);
        for (var i = 0; i < 50; i++)
            control.Handle(ConsoleKey.RightArrow);
        control.Cursor.Should().Be(2);
    }

    [Fact]
    public void Speed_clamps_to_the_owner_bounds()
    {
        var control = new ReplayController(turnCount: 10, startPaused: true);

        for (var i = 0; i < 100; i++)
            control.Handle(ConsoleKey.UpArrow); // faster
        control.IntervalMs.Should().Be(100, "the fastest allowed is 10 turns/second");

        for (var i = 0; i < 100; i++)
            control.Handle(ConsoleKey.DownArrow); // slower
        control.IntervalMs.Should().Be(10_000, "the slowest allowed is 1 turn / 10 seconds");
    }

    [Theory]
    [InlineData(ConsoleKey.Q)]
    [InlineData(ConsoleKey.Escape)]
    public void Q_and_escape_request_quit(ConsoleKey key)
    {
        var control = new ReplayController(turnCount: 10, startPaused: true);
        control.Handle(key).Should().BeTrue();
    }

    [Fact]
    public void Advance_stops_and_pauses_at_the_end()
    {
        var control = new ReplayController(turnCount: 2, startPaused: false);
        control.Advance().Should().BeTrue();   // 0 -> 1
        control.Cursor.Should().Be(1);
        control.Advance().Should().BeFalse();  // already at the end
        control.Paused.Should().BeTrue();
        control.Cursor.Should().Be(1);
    }

    [Fact]
    public void A_single_turn_session_keeps_the_cursor_pinned()
    {
        var control = new ReplayController(turnCount: 1, startPaused: false);
        control.Handle(ConsoleKey.RightArrow);
        control.Cursor.Should().Be(0);
        control.Advance().Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Property")]
    public void Keyboard_mashing_never_breaks_the_invariants()
    {
        // Hundreds of arbitrary key codes — valid AND undefined enum values — interleaved with auto-advance.
        Gen.Int[0, 300].Array[0, 500].Sample(codes =>
        {
            const int turnCount = 7;
            var control = new ReplayController(turnCount, startPaused: false);

            foreach (var code in codes)
            {
                control.Handle((ConsoleKey)code); // cast covers undefined enum values: the hostile case
                if (code % 3 == 0)
                    control.Advance();
            }

            return control.Cursor >= 0
                && control.Cursor < turnCount
                && control.IntervalMs >= ReplayController.MinIntervalMs
                && control.IntervalMs <= ReplayController.MaxIntervalMs;
        });
    }
}
