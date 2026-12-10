using System.Globalization;
using InkAndEcho.Composition;
using InkAndEcho.Events;
using InkAndEcho.Verification;
using MetatronGameKit.Cli;
using MetatronGameKit.Composition;

namespace InkAndEcho.Tests;

/*
  The replay/inspect verbs, through the CLI: their wiring, what they print, and their errors. The property both rest
  on - time travel to a past sequence equals the prefix fold - is proved at every frame by TimeTravelTests.

  In the console collection: every test here captures what a verb prints or runs a verb that prints (see
  ConsoleCapture for the rule). The books they read are recorded once, side by side, before the first test runs
  (ConsoleBooks), so the serialized chain waits on no recording of its own.
*/
[Collection(ConsoleCapture.Collection)]
public sealed class ReplayInspectTests(ConsoleBooks shelves)
{
    private readonly InspectBooks _books = shelves.Inspect;

    [Fact]
    public async Task Inspect_of_a_book_that_does_not_exist_is_a_clean_usage_error()
    {
        using var temp = new TempDir();
        var (exit, _, errors) = await ConsoleCapture.RunAsync(["inspect", temp.PathTo("nope.db")]);

        exit.Should().Be(ExitCodes.Usage);
        errors.Should().Contain("no book at", "the reader is told what is missing, not handed a stack trace");
    }

    [Fact]
    public async Task Inspect_and_replay_run_clean_over_a_recorded_book()
    {
        // A book that descends, so the whole-book fold behind both verbs crosses a page.
        RecordedBook.ReadLog(_books.CrossesAPage)
            .Should().Contain(e => string.Equals(e.Kind, GameEventKind.ScribeDescended, StringComparison.Ordinal),
                "the premise: this book leaves its first page");
        (await ConsoleCapture.RunAsync(["inspect", _books.CrossesAPage, "--quiet"])).Exit.Should().Be(ExitCodes.Ok);
        (await ConsoleCapture.RunAsync(["replay", _books.CrossesAPage, "--quiet"])).Exit.Should().Be(ExitCodes.Ok);
    }

    // THE ONE NUMBER. Proving the sample honest says nothing about whether it is FAST, and the game already knows
    // its own event count, so each verb prints what it rebuilt and how long the folds took. These pin what the
    // player actually SEES on each verb, and that the machine-readable path stays clean.
    [Fact]
    public async Task Replay_reports_what_it_rebuilt_on_the_non_quiet_path()
    {
        var log = RecordedBook.ReadLog(_books.Clean);
        var frames = FrameBoundaries.Of(log, EventRegistry.PostRebinding()).Count;
        frames.Should().BeLessThan(log.Count, "the premise: a frame is one turn, and a turn writes several events");

        var (exit, output, _) = await ConsoleCapture.RunAsync(["replay", _books.Clean]);

        exit.Should().Be(ExitCodes.Ok);
        output.Should().Contain(string.Create(CultureInfo.InvariantCulture, $"rebuilt {frames} frames from {log.Count} events in "),
            "the line must name the frames it rebuilt and the events they were rebuilt from - frames are a SUBSET of"
            + " events, so 'replayed N events' would be false");
        output.Should().MatchRegex(@"events in \d+ ms", "and what the folds cost");
        output.Should().Contain("nothing cached", "the point of the number is that every frame is folded from the log");
    }

    [Fact]
    public async Task Inspect_reports_storage_stats_on_the_non_quiet_path()
    {
        var (exit, output, _) = await ConsoleCapture.RunAsync(["inspect", _books.Clean]);

        exit.Should().Be(ExitCodes.Ok);
        output.Should().MatchRegex(@"\d+ events, \d+ KB book \+ \d+ KB journal",
            "what the log COSTS on disk, from the maintenance port the game already injects");
        output.Should().Contain("bytes/event", "the per-event figure is the one that scales to 'what happens at 40 GB'");
    }

    [Fact]
    public async Task Inspect_renders_the_book_as_it_stood_after_the_line_asked_for()
    {
        var head = RecordedBook.ReadLog(_books.Clean)[^1].Sequence;

        var (exit, output, _) = await ConsoleCapture.RunAsync(["inspect", _books.Clean, "5"]);

        exit.Should().Be(ExitCodes.Ok);
        output.Should().Contain(string.Create(CultureInfo.InvariantCulture, $"the book as it stood after event 5 of {head} "),
            "the line asked for is the line rendered, not the head");
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("3.5")]
    [InlineData("99999999999999999999")]
    [InlineData("-1")]
    public async Task A_line_that_is_not_a_non_negative_integer_is_a_usage_error(string line)
    {
        // Refused before the book is opened, so no book is needed. "-1" is refused one step earlier, as a single-dash
        // token, and both refusals quote what the reader typed.
        using var temp = new TempDir();
        var (exit, _, errors) = await ConsoleCapture.RunAsync(["inspect", temp.PathTo("book.db"), line]);

        exit.Should().Be(ExitCodes.Usage);
        errors.Should().Contain($"'{line}'", "the error must name the argument it refused");
    }

    [Fact]
    public async Task The_quiet_path_prints_no_numbers()
    {
        // --quiet output is compared byte-for-byte by the goldens and the parity oracle. A wall-clock figure in a
        // compared artifact is a permanent flake, so neither number may appear here.
        var replayQuiet = await ConsoleCapture.RunAsync(["replay", _books.Clean, "--quiet"]);
        var inspectQuiet = await ConsoleCapture.RunAsync(["inspect", _books.Clean, "--quiet"]);

        replayQuiet.Exit.Should().Be(ExitCodes.Ok);
        inspectQuiet.Exit.Should().Be(ExitCodes.Ok);
        replayQuiet.Out.Should().NotContain("rebuilt").And.NotContain(" ms");
        inspectQuiet.Out.Should().NotContain("bytes/event").And.NotContain("KB book");
    }

    [Fact]
    public async Task An_empty_book_has_nothing_to_inspect()
    {
        using var temp = new TempDir();
        var db = temp.PathTo("book.db");
        var keys = KeystoreSelector.Select(db, TextWriter.Null);
        using (StoreComposition.Open(db, keys.Provider, DeterministicProfile.NewClock(), DeterministicProfile.NewIds()))
        {
            // Opening creates the encrypted file and its schema; no event is written.
        }

        var (exit, output, _) = await ConsoleCapture.RunAsync(["inspect", db]);

        exit.Should().Be(ExitCodes.Ok, "an empty book is not damage");
        output.Should().Contain("This book has no events yet");
    }

    [Fact]
    public async Task Inspect_reports_a_forged_book_instead_of_dying_on_it()
    {
        // THE DEFECT GUARDED AGAINST: a read before the Oath throws on a forged payload, and the verb would exit 2
        // having reported nothing - yet inspect is the forensic tool that reports the Oath and PROCEEDS on a broken
        // book. So the Oath is spoken first, and a log that genuinely cannot be rebuilt says WHERE reconstruction
        // stopped and exits 3 (divergence) rather than 2 (the tool failed).
        var (exit, output, errors) = await ConsoleCapture.RunAsync(["inspect", _books.Forged]);

        exit.Should().Be(ExitCodes.Divergence,
            "part of what the reader asked for could not be read, and a script must be able to tell that from a"
            + " complete answer (0) and from the tool itself failing (2)");
        output.Should().Contain($"A stitch is wrong at line {InspectBooks.ForgedLine}",
            "the Oath is spoken FIRST, so the reader learns the book is damaged and where, even though the log"
            + " cannot be walked to its end")
            .And.Contain($"the book as it stood after event {InspectBooks.ForgedLine - 1}",
                "and the readable prefix is still RENDERED - inspecting damage is this verb's whole job");
        errors.Should().Contain($"cannot be read past line {InspectBooks.ForgedLine}")
            .And.Contain("still readable", "it must say what survived, not only what broke");
    }

    [Fact]
    public async Task Inspecting_a_line_before_the_damage_is_a_complete_answer()
    {
        // Exit 3 means "part of what you asked for could not be read". A line wholly below the damage was read in
        // full, so a script asking for it must get 0 and the frame it asked for, not a damaged-book code that sends
        // it looking for a problem its answer does not have. The damage is still reported, as information.
        var (exit, output, errors) = await ConsoleCapture.RunAsync(["inspect", _books.Forged, "3"]);

        exit.Should().Be(ExitCodes.Ok, "line 3 lies before the forged line, so the answer is complete");
        output.Should().Contain("the book as it stood after event 3", "the line asked for is the line rendered");
        errors.Should().Contain($"cannot be read past line {InspectBooks.ForgedLine}", "the damage is still reported")
            .And.NotContain("as it stood at line", "the answer was not cut short, so it must not say it was");

        // The quiet path keeps the same contract: a script reading the one-line state gets 0 for a complete answer
        // and 3 only when the line it asked for lies at or past the damage.
        (await ConsoleCapture.RunAsync(["inspect", _books.Forged, "3", "--quiet"])).Exit.Should().Be(ExitCodes.Ok);
        (await ConsoleCapture.RunAsync(["inspect", _books.Forged, Line(InspectBooks.ForgedLine), "--quiet"])).Exit.Should().Be(ExitCodes.Divergence);
    }

    private static string Line(long sequence) => sequence.ToString(CultureInfo.InvariantCulture);

    [Fact]
    public async Task A_line_past_the_damage_is_answered_with_the_furthest_readable_state()
    {
        // Asked for a line the log cannot reach, the forensic verb answers with what exists and says where it stops,
        // rather than refusing: the reader asked to see the book.
        var readable = InspectBooks.ForgedLine - 1;

        var head = RecordedBook.ReadLog(_books.Clean)[^1].Sequence;
        var (exit, output, errors) = await ConsoleCapture.RunAsync(["inspect", _books.Forged, Line(head)]);

        exit.Should().Be(ExitCodes.Divergence, "the line asked for could not be read, so the answer is partial");
        output.Should().Contain($"the book as it stood after event {readable} ", "the furthest state that can be rebuilt is rendered");
        errors.Should().Contain($"this is the book as it stood at line {readable}", "and the reader is told the answer stops short");
    }

    [Fact]
    public async Task A_book_damaged_from_its_first_line_is_reported_not_rendered()
    {
        var (exit, output, errors) = await ConsoleCapture.RunAsync(["inspect", _books.ForgedAtLineOne]);

        exit.Should().Be(ExitCodes.Divergence, "nothing the reader asked for can be read");
        errors.Should().Contain("unreadable from its first line", "there is no readable prefix, and the verb says so");
        output.Should().NotContain("the book as it stood after event", "no state can be rebuilt, so none is drawn");
    }
}

// The books ReplayInspectTests read, recorded side by side on the machine's own keystore (the one inspect and replay
// use): a clean seed-8 book; the same campaign with line 5 forged; the same with line 1 forged, so nothing is readable;
// and seed 41, a short campaign that crosses a page. Inspecting a book changes nothing, so each serves every test that
// reads it.
public sealed class InspectBooks : Bookshelf
{
    // The forged line. Early, so the readable prefix is short but not empty.
    internal const long ForgedLine = 5;

    public InspectBooks()
    {
        Add("clean", db => Played(Run, db, RecordedBook.Seed));
        Add("forged", async db =>
        {
            await Played(Run, db, RecordedBook.Seed);
            DamagedBook.ForgePayload(db, ForgedLine);
        });
        Add("forged-at-one", async db =>
        {
            await Played(Run, db, RecordedBook.Seed);
            DamagedBook.ForgePayload(db, sequence: 1);
        });
        Add("crosses-a-page", db => Played(Run, db, 41));
    }

    internal string Clean => PathOf("clean");

    internal string Forged => PathOf("forged");

    internal string ForgedAtLineOne => PathOf("forged-at-one");

    internal string CrossesAPage => PathOf("crosses-a-page");

    private static Task<int> Run(string[] args) => InkAndEcho.Cli.InkAndEchoCli.Run(args);
}
