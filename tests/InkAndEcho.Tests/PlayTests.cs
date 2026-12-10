using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using FluentAssertions.Execution;
using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Rendering;
using InkAndEcho.Verification;
using Metatron.Projections;
using MetatronGameKit.Cli;
using MetatronGameKit.Composition;
using MetatronGameKit.Terminal;
using Xunit.Sdk;

namespace InkAndEcho.Tests;

/*
  The play verb, end to end. A full campaign runs headless (the --quiet scripted/auto path a CI can drive) and lands on
  the canonical end state; a finished save relaunches cleanly; an ANSI-injecting scribe name cannot escape a rendered
  frame (the sanitization habit); and - the headline - a REAL out-of-process kill mid-run resumes from the log to the
  same final state, exercising OS-level WAL/handle recovery an in-process simulation can't.

  The in-process tests play on a keystore they hand to the verb, with --quiet, so they write to no Console stream and
  need no place in the console collection.
*/
public sealed partial class PlayTests
{
    // Every wait on a child process is bounded: an unbounded wait is how a suite hangs forever on a machine that is
    // not this one. A child's RUN is bounded by progress rather than by a fixed wall clock (ProgressWait.cs): on a
    // loaded machine a healthy run can stretch many times past its normal few seconds, and a fixed 2 minute budget once
    // failed a run that was still writing. The idle timeout keeps those 2 minutes, now counted from the last sign of
    // progress (the largest healthy gap measured is about a quarter of a second). The ceiling only catches a run that
    // keeps writing but never finishes; two phases of it stay well under the push gate's own limit, so such a run is
    // reported here, by name. Internal so that ProgressWaitTests pins its regression test to this exact budget.
    internal static readonly ProgressBudget ChildBudget = new(idleTimeout: TimeSpan.FromMinutes(2), hardCeiling: TimeSpan.FromMinutes(10));

    // Fixed bounds on operations of the OS, not on a workload: a killed child exiting (milliseconds), and the last of a
    // finished child's output reaching its handlers.
    private static readonly TimeSpan KilledExitTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PipeDrainTimeout = TimeSpan.FromSeconds(30);

    // The kill lands once a frame shows this turn: past the Echo's appearance (it wakes after GameRules.Lag turns),
    // so the relaunch has a mid-chase run to recover, and long before seed 7's run could end.
    private const int KillAtTurn = 20;

    [Fact]
    [Trait("Category", "Release")] // 76 s on the Mac, suite of 2026-11-09
    public async Task Auto_play_completes_a_full_campaign_headless()
    {
        using var temp = new TempDir();
        var db = temp.PathTo("book.db");
        var keys = TestKeys.RevocableChoice();

        (await PlayVerb.RunAsync(keys, "play", db, "--seed", "7", "--auto", "--quiet")).Should().Be(ExitCodes.Ok);

        // Not only "exit 0 and a file exists", which a loop that quit after one turn would pass: the book holds the
        // whole campaign, ending where the canonical run of the same seed ends.
        var folded = Fold(db, keys.Provider);
        var (_, canonical, _) = ReplayParity.CanonicalRun(7, GameRules.DefaultScribeName);
        folded.RunEnded.Should().BeTrue("an auto campaign plays to its ending");
        folded.Outcome.Should().Be(canonical.Outcome);
        folded.CaptureState().Should().Equal(canonical.CaptureState(), "the book is the canonical run of its seed");
    }

    [Fact]
    [Trait("Category", "Release")] // 41 s on the Mac, suite of 2026-11-09
    public async Task Relaunching_a_finished_save_ends_cleanly_and_does_not_loop()
    {
        // The bug: after you were caught, relaunching the save just re-printed the death and exited — you could
        // never start over. A finished save must now END CLEANLY (exit 0), not hang, crash, or replay-loop, and
        // must write nothing. (Interactively the campaign loop then offers a new book; --quiet skips that prompt.)
        using var temp = new TempDir();
        var db = temp.PathTo("book.db");
        var keys = TestKeys.RevocableChoice();
        (await PlayVerb.RunAsync(keys, "play", db, "--seed", "1", "--auto", "--quiet")).Should().Be(ExitCodes.Ok);
        var finished = Fold(db, keys.Provider);
        finished.RunEnded.Should().BeTrue("the premise: the save is finished");

        (await PlayVerb.RunAsync(keys, "play", db, "--quiet")).Should().Be(ExitCodes.Ok);

        Fold(db, keys.Provider).Position.Should().Be(finished.Position, "relaunching a finished book appends nothing");
    }

    [Fact]
    public void A_malicious_scribe_name_cannot_inject_ansi_into_a_frame()
    {
        const char esc = (char)27;
        var maliciousName = $"{esc}[2J{esc}[31mPWNED";

        var campaign = TestCampaign.Start(7, maliciousName);
        for (var i = 0; i < 5 && !campaign.Engine.IsOver; i++)
            campaign.Engine.PlayTurn(AutoScribe.Decide(campaign.State, campaign.Engine.CurrentPage));

        // Render plain (no color): the frame must contain NO escape byte — any would be an injection from the
        // untrusted name (which the store sanitized before it was ever logged, and the renderer sanitizes again).
        var writer = new StringWriter();
        var plain = TerminalProfile.Resolve(noColorFlag: true, quietFlag: false, outputRedirected: true, noColorEnv: false);
        PageRenderer.Render(writer, campaign.Engine.CurrentPage, campaign.State, plain);

        writer.ToString().Should().NotContain(esc.ToString(), "the renderer must never emit the untrusted name's escapes");
    }

    // Windows-tagged: the child is started through the apphost on Windows (StartPlay), a branch only Windows runs, so
    // `scripts/test-full.cs --windows-only` runs this test there as well as everywhere else.
    [Trait("Category", "Property")]
    [Trait("Platform", "Windows")]
    [Fact]
    [Trait("Category", "Release")] // 285 s on the Mac, suite of 2026-11-09
    public async Task A_killed_auto_play_resumes_from_the_log_to_the_same_final_state()
    {
        using var temp = new TempDir();
        var db = temp.PathTo("book.db");
        const ulong seed = 7;

        // Start a slowed, WATCHED auto-play and read its frames: the HUD's turn counter says how far the run has
        // committed, so the kill is timed by the game's own progress rather than by a sleep that is too short on a
        // slow machine and too long on a fast one.
        await PlayWatchedAndKillAtTurnAsync(db, seed, delayMs: 30);

        // The kill must have landed MID-RUN, or there is nothing to recover and the relaunch below proves nothing.
        var keys = KeystoreSelector.Select(db, TextWriter.Null);
        var interrupted = Fold(db, keys.Provider);
        interrupted.Turn.Should().BeGreaterThanOrEqualTo(KillAtTurn, "the killed run committed the turns it drew");
        interrupted.RunEnded.Should().BeFalse("the kill landed before the run ended");

        // Relaunch to completion — it resumes from the log (boot Oath + crash recovery), no re-derivation. The run is
        // --quiet and prints nothing, so its progress is the save file and its WAL changing length.
        using (var resumed = StartPlay(db, seed, delayMs: 0, quiet: true))
        {
            var output = ChildOutput.Attach(resumed);
            try
            {
                await ProgressWait.UntilAsync(
                    () => resumed.HasExited,
                    () => ChildProgress.Of(db, output.StdoutLines),
                    ChildBudget,
                    "the resumed run to play to its end and exit");

                // HasExited can hold before the last output reaches its handlers: drain it, so stderr is complete.
                using var drained = new CancellationTokenSource(PipeDrainTimeout);
                await resumed.WaitForExitAsync(drained.Token);
                resumed.ExitCode.Should().Be(ExitCodes.Ok, "the resumed run plays to its end; its stderr ended with: {0}", output.StderrTail());
            }
            finally
            {
                await StopIfRunningAsync(resumed);
            }
        }

        // The resumed run's final fold equals the never-killed canonical run — nothing lost, nothing doubled.
        var (_, canonical, _) = ReplayParity.CanonicalRun(seed, GameRules.DefaultScribeName);
        Fold(db, keys.Provider).StateSnapshot().Should().Be(canonical.StateSnapshot());
    }

    // The watched phase must fail AT ONCE when its child dies, naming why, rather than wait out the idle timeout and
    // then report a crash as a stall. A --delay one over its maximum is a usage error that the child reports on stderr
    // before it opens anything, so it exits 1 at startup. Windows-tagged for the same reason as the test above: the
    // child is started through StartPlay's Windows-only apphost branch.
    [Trait("Platform", "Windows")]
    [Fact]
    public async Task A_watched_run_that_exits_early_fails_at_once_naming_its_exit_code_and_stderr()
    {
        using var temp = new TempDir();

        var watching = () => PlayWatchedAndKillAtTurnAsync(temp.PathTo("book.db"), seed: 7, delayMs: 5001);

        var failure = (await watching.Should().ThrowAsync<XunitException>()).Which;
        failure.Message.Should().Contain("exited with code 1")
            .And.Contain("--delay must be an integer in [0, 5000]")
            .And.NotContain("no progress", "an early exit is reported as an exit, not as a stall");
    }

    // Phase 1 of the kill-and-resume test, shared with the early-exit test: start a watched (not quiet) auto-play, wait
    // until a frame shows KillAtTurn, then kill the child's process tree and wait for it to exit. Its progress is the
    // stream of frames on stdout, together with the save file changing length. If the child exits before that turn,
    // the wait fails at once with the exit code and the end of stderr.
    private static async Task PlayWatchedAndKillAtTurnAsync(string db, ulong seed, int delayMs)
    {
        using var watched = StartPlay(db, seed, delayMs, quiet: false);
        var output = ChildOutput.Attach(watched);
        try
        {
            await ProgressWait.UntilAsync(
                () => output.TurnReached || watched.HasExited,
                () => ChildProgress.Of(db, output.StdoutLines),
                ChildBudget,
                $"the watched run to reach turn {KillAtTurn}");

            if (!output.TurnReached)
            {
                // It exited on its own. Let the last of its output arrive, so the stderr quoted below is complete.
                using var drained = new CancellationTokenSource(PipeDrainTimeout);
                await watched.WaitForExitAsync(drained.Token);
                Execute.Assertion.FailWith(
                    "Expected the watched run to reach turn {0}, but it exited with code {1} before the test saw that turn; its stderr ended with: {2}",
                    KillAtTurn, watched.ExitCode, output.StderrTail());
                return;
            }

            watched.Kill(entireProcessTree: true);
            using var exited = new CancellationTokenSource(KilledExitTimeout);
            await watched.WaitForExitAsync(exited.Token);
        }
        finally
        {
            await StopIfRunningAsync(watched);
        }
    }

    // The orphan guard. A child the test is done with must not outlive it: `using` only disposes the Process object, so
    // a child left running after a failed wait would keep the save open (TempDir then fails to delete it, silently) and
    // keep loading the machine. The child is identified by its own Process handle, never by image name, so no other
    // process can be touched.
    private static async Task StopIfRunningAsync(Process child)
    {
        if (child.HasExited)
            return;
        child.Kill(entireProcessTree: true);
        using var exited = new CancellationTokenSource(KilledExitTimeout);
        await child.WaitForExitAsync(exited.Token);
    }

    // The HUD's turn line in a plain frame: the panel's ASCII border, then "turn N".
    [GeneratedRegex(@"\|\s+turn (?<turn>\d+)\s", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex HudTurn();

    // What a play child has printed, captured as it arrives on the reader threads: the number of stdout lines (the
    // watched run's progress), whether a frame has shown KillAtTurn yet, and the last lines of stderr for a failure
    // message. Both streams are read even when unused, because a full pipe would block the child.
    private sealed class ChildOutput
    {
        private const int StderrTailLines = 20;
        private readonly Queue<string> _stderrTail = new();
        private readonly Lock _stderrGate = new();
        private long _stdoutLines;
        private int _turnReached;

        internal long StdoutLines => Interlocked.Read(ref _stdoutLines);

        internal bool TurnReached => Volatile.Read(ref _turnReached) != 0;

        internal static ChildOutput Attach(Process child)
        {
            var output = new ChildOutput();
            child.OutputDataReceived += (_, line) => output.OnStdout(line.Data);
            child.ErrorDataReceived += (_, line) => output.OnStderr(line.Data);
            child.BeginOutputReadLine();
            child.BeginErrorReadLine();
            return output;
        }

        internal string StderrTail()
        {
            lock (_stderrGate)
                return _stderrTail.Count == 0 ? "(nothing)" : string.Join(Environment.NewLine, _stderrTail);
        }

        // A null line marks the end of the stream, not a line of output.
        private void OnStdout(string? text)
        {
            if (text is null)
                return;
            Interlocked.Increment(ref _stdoutLines);
            if (HudTurn().Match(text) is { Success: true } m
                && int.Parse(m.Groups["turn"].Value, CultureInfo.InvariantCulture) >= KillAtTurn)
            {
                Volatile.Write(ref _turnReached, 1);
            }
        }

        private void OnStderr(string? text)
        {
            if (text is null)
                return;
            lock (_stderrGate)
            {
                _stderrTail.Enqueue(text);
                if (_stderrTail.Count > StderrTailLines)
                    _stderrTail.Dequeue();
            }
        }
    }

    // A play child's progress mark: its stdout line count and the lengths of its save file and of the save's WAL.
    // Every committed turn appends WAL frames; the WAL only shrinks when the replication pump checkpoints it into the
    // save, which grows the save instead. So a run that commits changes one of the two lengths, and ProgressWatchdog
    // counts any change, never only growth. The lengths are metadata reads that open no data handle, so the probe
    // cannot collide with the child's own file sharing. A file that is missing or cannot be read is -1, and the probe
    // never throws. The compiler-written ToString is what a stall message prints.
    private readonly record struct ChildProgress(long StdoutLines, long SaveBytes, long WalBytes)
    {
        internal static ChildProgress Of(string db, long stdoutLines) =>
            new(stdoutLines, LengthOrMissing(db), LengthOrMissing(db + "-wal"));

        private static long LengthOrMissing(string path)
        {
            try
            {
                return new FileInfo(path).Length;
            }
            catch (IOException)
            {
                // Missing (FileNotFoundException) or unreadable: not written yet, or already gone.
                return -1;
            }
            catch (UnauthorizedAccessException)
            {
                return -1;
            }
        }
    }

    private static CampaignState Fold(string db, Metatron.IKeyProvider keys)
    {
        using var store = StoreComposition.Open(db, keys, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        var state = new CampaignState(EventRegistry.PostRebinding());
        new Replayer(store).Rebuild(state);
        return state;
    }

    private static Process StartPlay(string db, ulong seed, int delayMs, bool quiet)
    {
        // Run the ALREADY-BUILT executable directly (not `dotnet run`, whose build check delays startup and
        // would make a mid-run kill land before the app even started).
        var config = AppContext.BaseDirectory.Contains("Release", StringComparison.Ordinal) ? "Release" : "Debug";
        var binDir = Path.Combine(RepoRoot(), "samples", "InkAndEcho", "bin", config, "net10.0");
        var onWindows = OperatingSystem.IsWindows();

        var start = new ProcessStartInfo(onWindows ? Path.Combine(binDir, "InkAndEcho.exe") : "dotnet")
        {
            WorkingDirectory = binDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        if (!onWindows)
            start.ArgumentList.Add(Path.Combine(binDir, "InkAndEcho.dll"));
        start.ArgumentList.Add("play");
        start.ArgumentList.Add(db);
        start.ArgumentList.Add("--seed");
        start.ArgumentList.Add(seed.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--auto");
        if (quiet)
            start.ArgumentList.Add("--quiet");
        if (delayMs > 0)
        {
            start.ArgumentList.Add("--delay");
            start.ArgumentList.Add(delayMs.ToString(CultureInfo.InvariantCulture));
        }

        return Process.Start(start) ?? throw new InvalidOperationException("failed to start the play process");
    }

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Metatron.slnx")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("could not locate the repo root (Metatron.slnx)");
    }
}
