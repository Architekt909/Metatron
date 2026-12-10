using System.Globalization;
using InkAndEcho.Cli;
using InkAndEcho.Composition;
using MetatronGameKit.Cli;
using MetatronGameKit.Composition;

namespace InkAndEcho.Tests;

/*
  The CLI boundary: correct verbs run, and hostile input is a clean usage error (exit 1) that names what was wrong,
  never a crash. Every refusal here is asserted on its MESSAGE as well as its exit code: several verbs fail with the
  same exit code for a different reason further on (inspect on a missing book is also exit 1), so an exit code alone
  would stay green with the guard under test deleted.

  In the console collection: every test here prints the usage text or a verb's output (see ConsoleCapture). This is
  also the one class that runs `demo`, twice: the demo keeps its throwaway save at one path per process, so two demo
  runs must never overlap, and a class runs its own tests one at a time. The book the refusal tests read is recorded
  once, with every other book the console collection reads (ConsoleBooks): a refused command writes nothing, so they
  can share it.
*/
[Collection(ConsoleCapture.Collection)]
public sealed class CliUsageTests(ConsoleBooks shelves)
{
    private readonly RecordedBook _book = shelves.Recorded;

    [Fact]
    [Trait("Category", "Release")] // 38 s on the Mac, suite of 2026-11-09
    public async Task Selfcheck_verb_runs_its_proof_path_and_reports_the_pass()
    {
        // The verb's claim is that its proof path is wired up. It has no seed-dependent branch (the loop is the kit's
        // SeedCampaign), so one seed exercises the whole wiring; the per-seed checks it runs are swept over 200 seeds
        // by EngineTests and on the store by RealStoreTests.
        var (exit, output, _) = await ConsoleCapture.RunAsync(["selfcheck", "--count", "1", "--seed", "1"]);

        exit.Should().Be(ExitCodes.Ok);
        output.Should().Contain("selfcheck: all 1 seeds from 1 OK.", "the verb must report the seeds it proved, not only exit 0");
    }

    [Fact]
    public async Task An_unknown_verb_is_a_usage_error()
    {
        var (exit, _, errors) = await ConsoleCapture.RunAsync(["frobnicate"]);

        exit.Should().Be(ExitCodes.Usage);
        errors.Should().Contain("Unknown command 'frobnicate'");
    }

    [Fact]
    public async Task Help_is_exit_zero()
    {
        var (exit, output, _) = await ConsoleCapture.RunAsync(["help"]);

        exit.Should().Be(ExitCodes.Ok);
        output.Should().Contain("USAGE:");
    }

    [Fact]
    public async Task A_garbage_count_is_a_usage_error()
    {
        var (exit, _, errors) = await ConsoleCapture.RunAsync(["selfcheck", "--count", "not-a-number"]);

        exit.Should().Be(ExitCodes.Usage);
        errors.Should().Contain("not-a-number", "the error must quote the value it refused");
    }

    [Fact]
    public async Task No_args_is_exit_zero_and_never_hangs_when_piped()
    {
        // A GUI double-click shows the cover card and waits for a key; but a piped / CI invocation (redirected
        // stdin, as under dotnet test) must just print usage and leave — it must never block on a keypress.
        var (exit, output, _) = await ConsoleCapture.RunAsync([]);

        exit.Should().Be(ExitCodes.Ok);
        output.Should().Contain("USAGE:");
    }

    [Fact]
    [Trait("Category", "Release")] // 21 s on the Mac, suite of 2026-11-09
    public async Task The_demo_verb_plays_its_seed_to_the_end_in_a_throwaway_save_it_removes()
    {
        // The demo writes its save beside the temp folder, under a name made from this process's id, and must leave
        // nothing behind: not the save, its journal, its vault or its key folder. Stale leftovers are planted first,
        // so a demo that skipped its opening clean-up would trip over a save that is not a database.
        //
        // --delay 0: the demo's readable pace is only a wait between turns, which touches neither the log nor the exit
        // code, and under --quiet nothing is drawn; the default pace reaching `play` is pinned by DemoRiteTests.
        var db = Path.Combine(Path.GetTempPath(), string.Create(CultureInfo.InvariantCulture, $"inkandecho-demo-{Environment.ProcessId}.db"));
        var vault = StoreComposition.VaultDirectory(db);
        var keys = KeystoreSelector.KeyDirectory(db);
        await File.WriteAllTextAsync(db, "a stale leftover, not a database");
        Directory.CreateDirectory(vault);
        Directory.CreateDirectory(keys);

        var (exit, _, errors) = await ConsoleCapture.RunAsync(["demo", "--quiet", "--delay", "0"]);

        exit.Should().Be(ExitCodes.Ok, "the demo clears what an earlier run left and plays: {0}", errors);
        File.Exists(db).Should().BeFalse("the throwaway save is removed afterwards");
        File.Exists(db + "-wal").Should().BeFalse("and its journal");
        Directory.Exists(vault).Should().BeFalse("and its vault");
        Directory.Exists(keys).Should().BeFalse("and its key folder");
    }

    // STRICT FLAGS. An unknown flag would otherwise parse as a boolean switch nobody reads, so a typo would change
    // nothing and say nothing - and `--vault` being accepted would read as evidence that a shared out-of-tree vault
    // is supported. Per-verb, because a global list would still accept a flag on a verb that ignores it.
    [Theory]
    [InlineData("play", "--vualt")]
    [InlineData("inspect", "--verbose")]
    [InlineData("replay", "--step")]
    // A demo flag that does not exist (`--rite` is a real one).
    [InlineData("demo", "--ritual")]
    public async Task An_unknown_flag_is_a_usage_error(string verb, string flag)
    {
        // The book does not exist, and `inspect` would refuse that with exit 1 too: the message is what shows the
        // FLAG was refused.
        using var temp = new TempDir();
        var (exit, _, errors) = await ConsoleCapture.RunAsync([verb, temp.PathTo("book.db"), flag]);

        exit.Should().Be(ExitCodes.Usage);
        errors.Should().Contain($"'{flag}' is not a flag {verb} accepts");
    }

    [Fact]
    [Trait("Category", "Release")] // 13 s on the Mac, suite of 2026-11-09
    public async Task A_value_flag_is_refused_on_a_verb_that_does_not_read_it()
    {
        // A value flag is not exempt from the per-verb list: skipping value flags before consulting it would accept
        // `inspect db --seed 3` and `replay db --name x` in silence - the exact defect the check exists to kill.
        var db = _book.Path;
        (await ConsoleCapture.RunAsync(["inspect", db, "--seed", "3", "--quiet"])).Exit.Should().Be(ExitCodes.Usage);
        (await ConsoleCapture.RunAsync(["replay", db, "--name", "x", "--quiet"])).Exit.Should().Be(ExitCodes.Usage);
        (await ConsoleCapture.RunAsync(["play", db, "--count", "5", "--auto", "--quiet"])).Exit.Should().Be(ExitCodes.Usage);
        (await ConsoleCapture.RunAsync(["demo", "--delay", "0", "--quiet"])).Exit.Should().Be(ExitCodes.Ok, "demo DOES read --delay");
    }

    [Fact]
    public async Task A_single_dash_token_is_a_usage_error()
    {
        // `play -x` made "-x" the DATABASE PATH, creating a file called -x; `inspect db -h` made "-h" the
        // sequence to inspect, and -h is documented as a verb. Both are refused by name.
        using var temp = new TempDir();

        var play = await ConsoleCapture.RunAsync(["play", "-x"]);
        play.Exit.Should().Be(ExitCodes.Usage);
        play.Error.Should().Contain("'-x' is not a flag");

        var inspect = await ConsoleCapture.RunAsync(["inspect", temp.PathTo("book.db"), "-h"]);
        inspect.Exit.Should().Be(ExitCodes.Usage);
        inspect.Error.Should().Contain("'-h' is not a flag", "not 'no book at', which is exit 1 as well");
    }

    [Fact]
    public async Task A_flag_is_refused_on_a_verb_that_does_not_read_it()
    {
        // --auto is real, and PlayCommand is the only thing that reads it. On inspect it did nothing, silently.
        var (exit, _, errors) = await ConsoleCapture.RunAsync(["inspect", _book.Path, "--auto", "--quiet"]);

        exit.Should().Be(ExitCodes.Usage);
        errors.Should().Contain("'--auto' is not a flag inspect accepts");
    }

    [Fact]
    [Trait("Category", "Release")] // 18 s on the Mac, suite of 2026-11-09
    public async Task Every_flag_the_game_reads_is_accepted()
    {
        // The must-allow side: miss one boolean out of the allow-list and a large part of this suite turns red,
        // including the tests that spawn the real executable. A flag's VALUE may look like anything, including a
        // token starting with a dash, so --name is passed a dash-leading value here on purpose.
        using var temp = new TempDir();
        var db = temp.PathTo("book.db");
        (await ConsoleCapture.RunAsync(["play", db, "--seed", "8", "--auto", "--delay", "0", "--quiet", "--debug"])).Exit.Should().Be(ExitCodes.Ok);
        (await ConsoleCapture.RunAsync(["play", db, "--name", "-Scribe", "--auto", "--quiet"])).Exit.Should().Be(ExitCodes.Ok);
        (await ConsoleCapture.RunAsync(["inspect", db, "--quiet", "--debug"])).Exit.Should().Be(ExitCodes.Ok);
        (await ConsoleCapture.RunAsync(["replay", db, "--quiet", "--no-color"])).Exit.Should().Be(ExitCodes.Ok);
    }

    // --force-color is the flag that lets a piped capture keep its palette (an automated player, or a human
    // piping to `less -R`). These pin the WIRING, which the pure TerminalProfile matrix cannot see: that every
    // rendering verb actually goes through InkAndEchoCli.ResolveProfile, so the contradiction check and the
    // precedence cannot drift apart between play, replay and inspect. The book does not exist, which `inspect`
    // also refuses with exit 1, so the message is what shows the CONFLICT was refused.
    [Theory]
    [InlineData("play")]
    [InlineData("replay")]
    [InlineData("inspect")]
    public async Task Force_color_with_no_color_is_a_usage_error_on_every_rendering_verb(string verb)
    {
        using var temp = new TempDir();
        var (exit, _, errors) = await ConsoleCapture.RunAsync([verb, temp.PathTo("book.db"), "--force-color", "--no-color"]);

        exit.Should().Be(ExitCodes.Usage);
        errors.Should().Contain("--force-color and --no-color cannot be used together", "the refusal names the contradiction");
    }

    [Theory]
    [InlineData("play")]
    [InlineData("replay")]
    [InlineData("inspect")]
    public async Task Force_color_with_quiet_is_a_usage_error_on_every_rendering_verb(string verb)
    {
        using var temp = new TempDir();
        var (exit, _, errors) = await ConsoleCapture.RunAsync([verb, temp.PathTo("book.db"), "--force-color", "--quiet"]);

        exit.Should().Be(ExitCodes.Usage);
        errors.Should().Contain("--force-color and --quiet cannot be used together", "the refusal names the contradiction");
    }
}
