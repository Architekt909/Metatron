using System.Diagnostics;
using System.Globalization;
using FluentAssertions.Execution;

namespace InkAndEcho.Tests;

/*
  ProgressWait — a wait that fails on a lack of PROGRESS, not on a fixed wall clock. A fixed budget cannot tell a slow
  run from a hung one: on a loaded machine a healthy child process can stretch many times past its normal time (the
  play test's resumed run once ran more than 8x slower in a full parallel suite on a Mac and hit a 2 minute budget
  while still writing), and a budget large enough for that makes a real hang take just as long to report.

  So the wait watches a progress mark the caller supplies (lines printed, bytes written) and has two limits:
  - an IDLE timeout: no change to the mark for this long is a stall, reported within that window of the last
    progress, however long the run has been going;
  - a HARD CEILING: a total bound for a run that keeps changing its mark but never finishes (a livelock), which the
    idle limit alone can never see.

  The decision is a pure core (ProgressWatchdog) that never reads a clock, so its tests drive it with literal times;
  the shell (ProgressWait.UntilAsync) only polls, measures monotonic elapsed time and reports. It yields between polls
  and never spins, for the reason tests/Metatron.Tests/ReplicationWait.cs gives: a spin pins a core that the work
  being waited on may need.
*/

/// <summary>The two limits of a progress wait.</summary>
/// <remarks>
/// A class rather than a struct so that every instance has passed the constructor's checks: a struct's
/// <c>default</c> would be a budget of zero idle time and zero ceiling that nothing ever validated.
/// </remarks>
internal sealed record ProgressBudget
{
    /// <summary>Creates a budget, refusing one that could never be met or never ends.</summary>
    /// <param name="idleTimeout">How long the mark may stay unchanged before the wait counts as stalled.</param>
    /// <param name="hardCeiling">The total time after which the wait fails even while progress continues.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Either limit is <see cref="Timeout.InfiniteTimeSpan"/>, <paramref name="idleTimeout"/> is not positive, or
    /// <paramref name="hardCeiling"/> is below <paramref name="idleTimeout"/>.
    /// </exception>
    internal ProgressBudget(TimeSpan idleTimeout, TimeSpan hardCeiling)
    {
        // Infinite first: it is -1 ms, so the checks below would refuse it with a message about the wrong problem.
        if (idleTimeout == Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(idleTimeout), idleTimeout, "The idle timeout must be finite: a wait with no limit can hang the suite.");
        if (hardCeiling == Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(hardCeiling), hardCeiling, "The hard ceiling must be finite: a wait with no limit can hang the suite.");
        if (idleTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(idleTimeout), idleTimeout, "The idle timeout must be positive.");

        // A ceiling below the idle timeout would make the idle limit unreachable, which is a budget written by mistake.
        if (hardCeiling < idleTimeout)
            throw new ArgumentOutOfRangeException(nameof(hardCeiling), hardCeiling, $"The hard ceiling must be at least the idle timeout ({idleTimeout}).");

        IdleTimeout = idleTimeout;
        HardCeiling = hardCeiling;
    }

    /// <summary>How long the progress mark may stay unchanged before the wait counts as stalled.</summary>
    public TimeSpan IdleTimeout { get; }

    /// <summary>The total time after which the wait fails even while progress continues.</summary>
    public TimeSpan HardCeiling { get; }
}

/// <summary>What a progress wait makes of its latest observation.</summary>
internal enum ProgressVerdict
{
    /// <summary>Within both limits: keep waiting.</summary>
    Waiting,

    /// <summary>No progress for the whole idle timeout.</summary>
    Stalled,

    /// <summary>The hard ceiling is reached, whether or not progress continues.</summary>
    CeilingReached,
}

/// <summary>
/// The pure decision of a progress wait: no clock, no I/O, no threads. The caller passes the elapsed time of each
/// observation together with the progress mark it read; a mark that differs from the previous one
/// (<see cref="EqualityComparer{T}.Default"/>) is progress.
/// </summary>
/// <typeparam name="TMark">The progress mark, compared by value.</typeparam>
internal sealed class ProgressWatchdog<TMark>
{
    private readonly ProgressBudget _budget;
    private bool _observedAny;
    private bool _sawProgress;
    private TimeSpan _lastObservedAt;
    private TimeSpan _lastProgressAt;
    private TMark? _lastMark;

    internal ProgressWatchdog(ProgressBudget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        _budget = budget;
    }

    /// <summary>Records one observation, then judges it against the budget.</summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="elapsed"/> is negative or earlier than the previous observation.
    /// </exception>
    internal ProgressVerdict Observe(TimeSpan elapsed, TMark mark)
    {
        if (elapsed < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(elapsed), elapsed, "Elapsed time cannot be negative.");
        if (_observedAny && elapsed < _lastObservedAt)
            throw new ArgumentOutOfRangeException(nameof(elapsed), elapsed, $"Elapsed time cannot run backwards: the previous observation was at {_lastObservedAt}.");

        // Record before judging. A poller that was starved for longer than the idle timeout and wakes to a changed
        // mark has seen progress, so a busy host can never turn a healthy run into a stall. The first observation is
        // only the baseline: its mark is not progress, and the idle window counts from zero, so a run that never
        // changes its mark fails at the idle timeout.
        if (!_observedAny)
        {
            _observedAny = true;
            _lastMark = mark;
        }
        else if (!EqualityComparer<TMark>.Default.Equals(mark, _lastMark))
        {
            _lastMark = mark;
            _lastProgressAt = elapsed;
            _sawProgress = true;
        }

        _lastObservedAt = elapsed;
        return Judge(elapsed);
    }

    /// <summary>
    /// Describes the wait at <paramref name="elapsed"/> for a failure message: the limit it hit, how long it has been
    /// idle, when progress was last seen, and the last mark observed.
    /// </summary>
    internal string Describe(TimeSpan elapsed)
    {
        if (!_observedAny)
            return $"nothing was observed in {Seconds(elapsed)}";

        var idle = elapsed - _lastProgressAt;
        var lastProgress = _sawProgress
            ? $"progress was last seen at {Seconds(_lastProgressAt)}"
            : "no progress was seen since the wait began";
        return Judge(elapsed) switch
        {
            ProgressVerdict.CeilingReached =>
                $"it reached the hard ceiling of {Seconds(_budget.HardCeiling)} after {Seconds(elapsed)}; it had been idle for {Seconds(idle)} "
                + $"and {lastProgress}; the last observation was {_lastMark}",
            ProgressVerdict.Stalled =>
                $"it made no progress for {Seconds(idle)} (the idle timeout is {Seconds(_budget.IdleTimeout)}) after {Seconds(elapsed)}; "
                + $"{lastProgress}; the last observation was {_lastMark}",
            _ =>
                $"it was still within its limits after {Seconds(elapsed)}, idle for {Seconds(idle)}; {lastProgress}; the last observation was {_lastMark}",
        };
    }

    // The ceiling is checked first, so a run that is both idle and out of time reports the limit that bounds the
    // whole wait. Both boundaries are inclusive.
    private ProgressVerdict Judge(TimeSpan elapsed)
    {
        if (elapsed >= _budget.HardCeiling)
            return ProgressVerdict.CeilingReached;
        if (elapsed - _lastProgressAt >= _budget.IdleTimeout)
            return ProgressVerdict.Stalled;
        return ProgressVerdict.Waiting;
    }

    // Seconds with up to millisecond precision, invariant: "40 s", "120.5 s".
    private static string Seconds(TimeSpan time) => time.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture) + " s";
}

internal static class ProgressWait
{
    // How long to yield between two polls: each poll is cheap, and the play child changes its progress mark far more
    // often than this, so a finer poll would add work without adding information.
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Polls until <paramref name="isDone"/> holds, and fails the test when <paramref name="observe"/> shows no
    /// progress for the budget's idle timeout or when the hard ceiling is reached. The message reads
    /// "Expected {waitingFor}, but ...". Exceptions from either delegate propagate: a probe that throws is a test bug.
    /// </summary>
    /// <param name="isDone">The condition waited for; checked first on every poll and once more before a failure.</param>
    /// <param name="observe">Reads the current progress mark.</param>
    /// <param name="budget">The idle timeout and hard ceiling.</param>
    /// <param name="waitingFor">What the wait is for, completing "Expected ...".</param>
    internal static async Task UntilAsync<TMark>(Func<bool> isDone, Func<TMark> observe, ProgressBudget budget, string waitingFor)
    {
        ArgumentNullException.ThrowIfNull(isDone);
        ArgumentNullException.ThrowIfNull(observe);
        ArgumentException.ThrowIfNullOrWhiteSpace(waitingFor);

        var watchdog = new ProgressWatchdog<TMark>(budget);

        // A monotonic clock: a wall-clock jump (a sync, a DST change) cannot trip or extend the limits.
        var started = Stopwatch.GetTimestamp();
        while (!isDone())
        {
            var mark = observe();

            // Read AFTER the probe returns, so a slow probe counts against the limits instead of hiding behind them.
            var elapsed = Stopwatch.GetElapsedTime(started);
            if (watchdog.Observe(elapsed, mark) != ProgressVerdict.Waiting)
            {
                // The work may have finished between the check at the top of the loop and this verdict: that is a
                // success, never a false failure.
                if (isDone())
                    return;

                // Built as the message itself, not as {0} arguments, so it reads as a sentence rather than as quoted
                // values; braces are escaped because FluentAssertions formats the message with string.Format and a
                // mark's text (a record's ToString) contains them.
                Execute.Assertion.FailWith(EscapeBraces($"Expected {waitingFor}, but {watchdog.Describe(elapsed)}."));

                // Inside an AssertionScope FailWith records the failure instead of throwing; the wait is over either way.
                return;
            }

            await Task.Delay(PollInterval).ConfigureAwait(false);
        }
    }

    private static string EscapeBraces(string text) =>
        text.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal);
}
