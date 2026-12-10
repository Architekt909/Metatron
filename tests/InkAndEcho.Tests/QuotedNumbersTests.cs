using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using InkAndEcho.Cli;
using InkAndEcho.Events;
using InkAndEcho.Verification;
using Metatron;

namespace InkAndEcho.Tests;

/*
  THE NUMBERS THIS REPO QUOTES ABOUT ITS OWN FIXTURES, GATED.

  Documents and tests quote measurements of the seed-8 fixtures (event counts, golden line and byte counts, sizes
  in KB) and of the rite demo's pinned campaign (its length in turns). Each such number drifts the next time the
  golden is regenerated or the campaign changes, and nothing fails, because a number in prose is a claim with no
  gate.

  So this test is the gate. It MEASURES the fixtures and then asserts that each document contains the measured
  figure, spelled the way that document spells it. Regenerate the golden and this test fails, naming the file
  that now lies — which is the only thing that makes those sentences maintainable.

  WHY TEST COUNTS ARE DELIBERATELY NOT GATED HERE: counting the suite from inside the suite is circular. A
  sentence whose point is that data tests cannot see a layout change does not need a count to make it, so no
  document states one as a live fact.
*/
public sealed class QuotedNumbersTests
{
    [Fact]
    public void Every_document_quoting_a_seed_8_measurement_quotes_the_measured_one()
    {
        var root = RepoRoot();
        var fixtures = Path.Combine(root, "tests", "InkAndEcho.Tests", "Golden", "_Fixtures");
        var golden = Path.Combine(fixtures, "inkandecho-seed-8-frames.txt");

        // The log is one JSON object per line; the trailing newline is not an event.
        var events = File.ReadLines(Path.Combine(fixtures, "inkandecho-seed-8.ndjson")).Count(l => l.Length > 0);
        var goldenText = File.ReadAllText(golden);
        // Frame headers are "--- frame N of TOTAL (seq S) ---"; counting them counts frames without parsing.
        var frames = goldenText.Split("--- frame ", StringSplitOptions.None).Length - 1;
        // Lines counted as newline characters, the same definition `wc -l` uses, so a quoted figure taken from a
        // shell matches this one.
        var lines = goldenText.Count(c => c == '\n');
        var bytes = new FileInfo(golden).Length;
        var kb = bytes / 1024;

        // The seed-6 frame count, measured by running the SHIPPED selector over the committed trace. There is no
        // seed-6 golden (it was measured as too large to commit), so this is the only way to keep the number that
        // three documents quote about it honest.
        var sixFrames = FrameBoundaries.Of(
            File.ReadLines(Path.Combine(fixtures, "inkandecho-seed-6.ndjson"))
                .Where(l => l.Length > 0)
                .Select(l => JsonSerializer.Deserialize<EventEnvelope>(l)
                    ?? throw new InvalidOperationException("a committed trace line did not deserialize")),
            EventRegistry.PostRebinding()).Count;

        string N(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
        var quotes = new (string Path, string Quote)[]
        {
            ("tests/InkAndEcho.Tests/DeterminismWitnessTests.cs", $"({N(events)} events"),
            ("tests/InkAndEcho.Tests/ScreenTranscriptTests.cs", $"{N(frames)} frames / ~{N(kb)} KB"),
            ("docs/screen-transcript-goldens.md", $"{N(frames)} frames and {N(kb)} KB"),
            ("docs/plans/playtest-program/specs/70-screen-transcript-goldens.md",
                $"{N(frames)} frames / {N(lines)} lines / {N(bytes)} bytes"),
            ("docs/plans/playtest-program/specs/70-screen-transcript-goldens.md", $"measured at {N(kb)} KB"),
            ("docs/plans/playtest-program/specs/77-s1-visibility.md", $"{N(frames)} frames from {N(events)} events"),
            // The SAME numbers a second time in that file, spelled differently - a grep for "76 events" misses
            // "46 vs 76", which is the whole argument for gating a number rather than searching for it once.
            ("docs/plans/playtest-program/specs/77-s1-visibility.md", $"{N(frames)} vs {N(events)} on seed 8"),
            // SEED 6 IS QUOTED IN THREE PLACES and has no committed frames golden, so a change to frame SELECTION
            // would make its frame count quietly wrong in all three. The count is computable from the committed
            // trace without a golden: run the shipped selector over it.
            ("tests/InkAndEcho.Tests/ScreenTranscriptTests.cs", $"seed 6 is {N(sixFrames)} frames"),
            ("docs/screen-transcript-goldens.md", $"is {N(sixFrames)} frames"),
            ("docs/plans/playtest-program/specs/70-screen-transcript-goldens.md", $"seed 6 is {N(sixFrames)} frames"),
        };

        // docs/plans/ is private planning material that the public export does not ship. Its quotes are gated wherever
        // the folder exists, so a renamed plan still fails here; where the whole folder is absent there is nothing to
        // keep honest, and requiring it would fail every outside contributor's first run.
        var plansShipped = Directory.Exists(Path.Combine(root, "docs", "plans"));
        foreach (var (path, quote) in quotes)
        {
            if (!plansShipped && path.StartsWith("docs/plans/", StringComparison.Ordinal))
                continue;

            var full = Path.Combine(root, path);
            File.Exists(full).Should().BeTrue("the gate names {0}, so it must still exist", path);
            File.ReadAllText(full).Should().Contain(quote,
                "{0} quotes a seed-8 measurement and the fixtures now measure \"{1}\" — the golden was regenerated"
                + " and that sentence was not updated with it (events {2}, frames {3}, lines {4}, bytes {5})",
                path, quote, events, frames, lines, bytes);
        }
    }

    [Fact]
    public void Every_quote_of_the_rite_campaign_length_is_the_measured_one()
    {
        // `demo --rite` plays a pinned seed to the final page, and several sentences say how long that book is. The length
        // moves whenever the bot, the page generator or the rules change, and prose cannot notice. So it is measured
        // here by playing the pinned seed through the same canonical run the parity oracle uses. The Rite and the
        // walk-away are the same decision at the same final-page turn (AutoScribe.Decide), so the canonical
        // walk-away run is exactly as long as the book the rite demo writes.
        var (_, state, terminated) = ReplayParity.CanonicalRun(DemoCommand.RiteSeed, "Auto");
        terminated.Should().BeTrue("the pinned rite seed must finish, or it has no length to quote");
        var seed = DemoCommand.RiteSeed.ToString(CultureInfo.InvariantCulture);
        var turns = state.Turn.ToString(CultureInfo.InvariantCulture);

        var quotes = new (string Path, string Quote)[]
        {
            ("samples/InkAndEcho/Cli/DemoCommand.cs", $"is {seed} at {turns} turns"),
            ("samples/InkAndEcho/Cli/DemoCommand.cs", $"a real {turns}-turn book"),
            ("samples/InkAndEcho/Cli/DemoCommand.cs", $"// {turns} turns, reaches the final page"),
            ("samples/InkAndEcho/Cli/InkAndEchoCli.cs", $"a whole {turns}-turn book"),
            ("samples/InkAndEcho/Cli/PlayCommand.cs", $"playing {turns} turns to reach it"),
            ("tests/InkAndEcho.Tests/DemoRiteTests.cs", $"store: {turns} turns, the bot takes the Rite"),
            ("tests/InkAndEcho.Tests/DemoRiteTests.cs", $"{turns}-turn encrypted book"),
        };

        var root = RepoRoot();
        foreach (var (path, quote) in quotes)
        {
            var full = Path.Combine(root, path);
            File.Exists(full).Should().BeTrue("the gate names {0}, so it must still exist", path);
            File.ReadAllText(full).Should().Contain(quote,
                "{0} quotes the rite campaign's length and seed {1} now plays {2} turns to its ending - the"
                + " campaign changed and that sentence was not updated with it", path, seed, turns);
        }
    }

    // The repo root, from this source file's own path. This project turns deterministic source paths OFF
    // (InkAndEcho.Tests.csproj), so CallerFilePath is the real on-disk path of this file rather than a remapped "/_/"
    // one - the same anchoring GoldenFile uses to find its fixtures beside the calling test.
    private static string RepoRoot([CallerFilePath] string here = "")
    {
        var dir = Path.GetDirectoryName(here)
            ?? throw new InvalidOperationException("No caller source path for QuotedNumbersTests.");
        return Path.GetFullPath(Path.Combine(dir, "..", ".."));
    }
}
