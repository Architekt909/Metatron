using CsCheck;
using Xunit.Sdk;

namespace InkAndEcho.Tests;

/*
  The progress wait (ProgressWait.cs). The pure watchdog is driven with literal times and marks — no clock, no threads,
  no sleeps — so the verdicts below are exact. The old fixed budget is a special case of the new one: a
  CancellationTokenSource of 2 minutes is ProgressBudget(idle 2 min, ceiling 2 min), because before 2:00 no idle
  window can have elapsed and at 2:00 the ceiling fires. That lets the regression test run one trace through both.

  The last four tests run the async shell in real time. Each asserts an outcome that load cannot flip; load only makes
  them take longer.
*/
public sealed class ProgressWaitTests
{
    private static readonly TimeSpan OneTick = TimeSpan.FromTicks(1);

    // The fixed wall-clock budget the killed-and-resumed play test used before this fix.
    private static readonly ProgressBudget OldFixedBudget = new(idleTimeout: TimeSpan.FromMinutes(2), hardCeiling: TimeSpan.FromMinutes(2));

    private static TimeSpan Seconds(double seconds) => TimeSpan.FromSeconds(seconds);

    [Fact]
    public void A_run_that_keeps_progressing_past_the_old_two_minute_budget_is_not_failed()
    {
        // The Mac run that failed: still writing, every second, for 150 s. Each tick of the trace is new progress.
        var trace = Enumerable.Range(0, 151).Select(s => (At: Seconds(s), Mark: s)).ToList();

        var current = new ProgressWatchdog<int>(PlayTests.ChildBudget);
        trace.Select(o => current.Observe(o.At, o.Mark)).ToList().Should().AllBeEquivalentTo(ProgressVerdict.Waiting,
            "a run that keeps progressing is healthy however long it takes, below the ceiling");

        // The same trace under the old budget: the bug. It fails the healthy run at 2:00 exactly.
        var old = new ProgressWatchdog<int>(OldFixedBudget);
        var firstFailure = trace.Select(o => (o.At, Verdict: old.Observe(o.At, o.Mark))).ToList().First(v => v.Verdict != ProgressVerdict.Waiting);
        firstFailure.Should().Be((Seconds(120), ProgressVerdict.CeilingReached));
    }

    [Fact]
    public void A_run_that_stops_progressing_fails_once_it_has_been_idle_for_the_idle_timeout()
    {
        var budget = PlayTests.ChildBudget;
        var watchdog = new ProgressWatchdog<int>(budget);
        for (var s = 0; s <= 40; s++)
            watchdog.Observe(Seconds(s), s).Should().Be(ProgressVerdict.Waiting);

        // Flat from 40 s on: the idle window runs from the last change, not from the start.
        var lastProgress = Seconds(40);
        watchdog.Observe(lastProgress + budget.IdleTimeout - OneTick, 40).Should().Be(ProgressVerdict.Waiting);
        watchdog.Observe(lastProgress + budget.IdleTimeout, 40).Should().Be(ProgressVerdict.Stalled);
    }

    [Fact]
    public void A_run_that_never_shows_progress_fails_at_the_idle_timeout_from_the_start()
    {
        var budget = PlayTests.ChildBudget;
        var watchdog = new ProgressWatchdog<int>(budget);

        // The first observation is only the baseline, and the idle window starts at zero, not at that observation.
        watchdog.Observe(Seconds(5), 0).Should().Be(ProgressVerdict.Waiting);
        watchdog.Observe(budget.IdleTimeout - OneTick, 0).Should().Be(ProgressVerdict.Waiting);
        watchdog.Observe(budget.IdleTimeout, 0).Should().Be(ProgressVerdict.Stalled);
    }

    [Fact]
    public void A_run_that_progresses_until_the_hard_ceiling_fails_there()
    {
        var budget = PlayTests.ChildBudget;
        var watchdog = new ProgressWatchdog<int>(budget);
        var mark = 0;
        for (var at = TimeSpan.Zero; at < budget.HardCeiling; at += Seconds(1))
            watchdog.Observe(at, mark++).Should().Be(ProgressVerdict.Waiting);

        watchdog.Observe(budget.HardCeiling - OneTick, mark++).Should().Be(ProgressVerdict.Waiting);
        watchdog.Observe(budget.HardCeiling, mark).Should().Be(ProgressVerdict.CeilingReached, "a livelock keeps changing its mark forever");
    }

    [Fact]
    public void A_run_that_is_both_idle_and_at_the_ceiling_is_reported_at_the_ceiling()
    {
        // Spec §6.1 rule 3: the ceiling is judged before the idle limit. Here both hold at once (flat since 0 s, well past
        // the idle timeout, and at the ceiling), so swapping the two checks would report a stall instead.
        var budget = PlayTests.ChildBudget;
        var watchdog = new ProgressWatchdog<int>(budget);
        watchdog.Observe(TimeSpan.Zero, 1);

        watchdog.Observe(budget.HardCeiling, 1).Should().Be(ProgressVerdict.CeilingReached, "the ceiling is the harder limit and is named first");
    }

    [Fact]
    public void A_poller_that_wakes_late_to_new_progress_does_not_report_a_stall()
    {
        var budget = PlayTests.ChildBudget;
        var lateWake = budget.IdleTimeout * 1.5;

        var progressed = new ProgressWatchdog<int>(budget);
        progressed.Observe(TimeSpan.Zero, 0);
        progressed.Observe(lateWake, 1).Should().Be(ProgressVerdict.Waiting, "the change is recorded before any limit is judged");

        // The control: the same late wake to an UNCHANGED mark is a stall, so the verdict above is not vacuous.
        var flat = new ProgressWatchdog<int>(budget);
        flat.Observe(TimeSpan.Zero, 0);
        flat.Observe(lateWake, 0).Should().Be(ProgressVerdict.Stalled);
    }

    [Fact]
    public void The_failure_message_names_the_limit_the_idle_time_and_the_last_progress()
    {
        var budget = new ProgressBudget(idleTimeout: Seconds(120), hardCeiling: Seconds(600));

        var stalled = new ProgressWatchdog<string>(budget);
        stalled.Observe(Seconds(0), "Mark { Lines = 0 }");
        stalled.Observe(Seconds(40), "Mark { Lines = 7 }");
        stalled.Observe(Seconds(160), "Mark { Lines = 7 }").Should().Be(ProgressVerdict.Stalled);
        stalled.Describe(Seconds(160)).Should()
            .Contain("no progress for 120 s", "it names how long the run was idle")
            .And.Contain("idle timeout is 120 s", "it names the limit that was hit")
            .And.Contain("last seen at 40 s", "it names when progress was last seen")
            .And.Contain("Mark { Lines = 7 }", "it names the last mark");

        var ceiling = new ProgressWatchdog<string>(budget);
        ceiling.Observe(Seconds(0), "Mark { Lines = 0 }");
        ceiling.Observe(Seconds(599), "Mark { Lines = 9 }");
        ceiling.Observe(Seconds(600), "Mark { Lines = 10 }").Should().Be(ProgressVerdict.CeilingReached);
        ceiling.Describe(Seconds(600)).Should()
            .Contain("hard ceiling of 600 s")
            .And.Contain("last seen at 600 s")
            .And.Contain("Mark { Lines = 10 }");
    }

    [Theory]
    [InlineData(0, 1_000, "idleTimeout")]
    [InlineData(-5, 1_000, "idleTimeout")]
    [InlineData(1_000, 999, "hardCeiling")]
    [InlineData(-1, 1_000, "idleTimeout")] // -1 ms is Timeout.InfiniteTimeSpan
    [InlineData(1_000, -1, "hardCeiling")]
    public void A_budget_that_is_not_positive_or_whose_ceiling_is_below_its_idle_timeout_is_refused(int idleMs, int ceilingMs, string parameter)
    {
        var building = () => new ProgressBudget(TimeSpan.FromMilliseconds(idleMs), TimeSpan.FromMilliseconds(ceilingMs));

        building.Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be(parameter);
    }

    [Fact]
    public void Time_that_runs_backwards_is_refused()
    {
        var watchdog = new ProgressWatchdog<int>(PlayTests.ChildBudget);

        var beforeTheStart = () => watchdog.Observe(-OneTick, 0);
        beforeTheStart.Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("elapsed");

        watchdog.Observe(Seconds(10), 0);
        var backwards = () => watchdog.Observe(Seconds(9), 1);
        backwards.Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("elapsed");
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Any_trace_whose_gaps_stay_under_the_idle_timeout_is_never_failed_before_the_ceiling()
    {
        // Invariant: while every change of the mark comes less than the idle timeout after the previous one (the first
        // counting from zero), and the ceiling is not reached, every verdict is Waiting — whatever the budget, however
        // long the trace, and however many unchanged observations fall between the changes.
        var gen =
            from idleTicks in Gen.Long[1, TimeSpan.TicksPerMinute * 10]
            from ceilingFactor in Gen.Int[1, 20]
            from segments in Gen.Select(Gen.Long[0, idleTicks - 1], Gen.Long[0, idleTicks - 1].Array[0, 4]).Array[0, 60]
            select (Budget: new ProgressBudget(TimeSpan.FromTicks(idleTicks), TimeSpan.FromTicks(idleTicks * ceilingFactor)), Segments: segments);

        gen.Sample(t =>
        {
            var watchdog = new ProgressWatchdog<int>(t.Budget);
            var lastChange = 0L;
            var mark = 0;
            watchdog.Observe(TimeSpan.Zero, mark);
            foreach (var (gap, quietOffsets) in t.Segments)
            {
                // Unchanged observations inside the gap, then the change at its end.
                var observations = quietOffsets.Where(o => o <= gap).Order().Select(o => (At: lastChange + o, Mark: mark))
                    .Append((At: lastChange + gap, Mark: mark + 1));
                foreach (var (at, observed) in observations)
                {
                    if (at >= t.Budget.HardCeiling.Ticks)
                        return true;
                    if (watchdog.Observe(TimeSpan.FromTicks(at), observed) != ProgressVerdict.Waiting)
                        return false;
                }

                lastChange += gap;
                mark++;
            }

            return true;
        });
    }

    [Fact]
    public async Task The_wait_returns_once_the_condition_holds()
    {
        var checks = 0;
        var observations = 0;

        await ProgressWait.UntilAsync(
            () => ++checks >= 3,
            () => ++observations,
            new ProgressBudget(idleTimeout: TimeSpan.FromHours(1), hardCeiling: TimeSpan.FromHours(1)),
            "the condition to hold");

        checks.Should().Be(3, "the wait stops polling as soon as the condition holds");
        observations.Should().Be(2, "the probe runs only while the condition does not hold");
    }

    [Fact]
    public async Task The_wait_fails_as_stalled_when_the_probe_never_changes()
    {
        var waiting = () => ProgressWait.UntilAsync(
            () => false,
            () => new Mark(7),
            new ProgressBudget(idleTimeout: TimeSpan.FromMilliseconds(50), hardCeiling: TimeSpan.FromHours(1)),
            "a probe that never changes to change");

        var failure = (await waiting.Should().ThrowAsync<XunitException>()).Which;
        failure.Message.Should()
            .StartWith("Expected a probe that never changes to change, but it made no progress for")
            .And.Contain(new Mark(7).ToString(), "a mark's text, braces and all, reaches the message intact");
    }

    [Fact]
    public async Task The_wait_fails_at_the_ceiling_while_the_probe_keeps_changing()
    {
        // The idle timeout equals the ceiling, and the ceiling is judged first, so only the ceiling can end this wait,
        // however late any poll lands. (A shorter idle timeout would let a late FIRST poll, which only sets the baseline,
        // read as a stall under load: the review measured that with a 60 ms delay.)
        var counter = 0;
        var waiting = () => ProgressWait.UntilAsync(
            () => false,
            () => ++counter,
            new ProgressBudget(idleTimeout: TimeSpan.FromMilliseconds(300), hardCeiling: TimeSpan.FromMilliseconds(300)),
            "a livelocked probe to finish");

        (await waiting.Should().ThrowAsync<XunitException>()).Which.Message.Should().Contain("hard ceiling");
    }

    [Fact]
    public async Task A_condition_that_holds_by_the_time_the_limit_is_reached_still_succeeds()
    {
        // The probe outlasts the whole 1 ms idle timeout, so the first verdict is Stalled; the work finished meanwhile,
        // and the re-check before failing sees it.
        var checks = 0;

        await ProgressWait.UntilAsync(
            () => ++checks >= 2,
            () =>
            {
                Thread.Sleep(5);
                return 0;
            },
            new ProgressBudget(idleTimeout: TimeSpan.FromMilliseconds(1), hardCeiling: TimeSpan.FromHours(1)),
            "the work to finish");

        checks.Should().Be(2, "the condition was checked once before the probe and once more before failing");
    }

    // A mark whose text has braces, like the play test's record-struct probe.
    private sealed record Mark(int Lines);
}
