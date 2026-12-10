using MetatronGameKit.Cli;

namespace InkAndEcho.Tests;

/*
  THE CRASH HINT, through the verb, on real files. The hint depends on how the library reports a file it cannot open,
  and a hand-built exception would stay green if that report changed, so these put a real non-book where a book should
  be and read what the player reads. Asserted on the HINT's own words: a string the LIBRARY prints would pass with the
  hint arm deleted. The mapping from each fault family to its words is CrashHintTests' job.

  In the console collection: every test here captures stderr (see ConsoleCapture).
*/
[Collection(ConsoleCapture.Collection)]
public sealed class CrashHintThroughTheVerbTests
{
    [Fact]
    public async Task A_file_that_is_not_a_book_is_told_it_may_have_another_key()
    {
        using var temp = new TempDir();
        var notABook = temp.PathTo("garbage.db");
        await File.WriteAllTextAsync(notABook, "this is not a database, it is a text file");

        var (exit, _, errors) = await ConsoleCapture.RunAsync(["play", notABook, "--auto", "--quiet"]);

        exit.Should().Be(ExitCodes.Failure);
        errors.Should().Contain("encrypted with a different key",
            "the HINT's own words, not the library's sentence: asserting the library text let the hint arm be deleted with the test still green");
    }

    [Fact]
    public async Task A_directory_where_the_book_should_be_is_a_path_problem_not_a_key_problem()
    {
        // A directory where a book should be is a filesystem fault. A hint that told the player their key might be
        // wrong is the exact failure this test exists to prevent.
        using var temp = new TempDir();
        var dir = temp.PathTo("a-directory.db");
        Directory.CreateDirectory(dir);

        var (exit, _, errors) = await ConsoleCapture.RunAsync(["play", dir, "--auto", "--quiet"]);

        exit.Should().Be(ExitCodes.Failure);
        errors.Should().Contain("could not be opened at that path",
                "a directory in the way is a path problem, and the hint must say so in its own words")
            .And.NotContain("encrypted with a different key", "nothing about a directory in the way suggests a key problem");
    }

    [Fact]
    public async Task A_foreign_file_is_told_it_may_not_be_a_book()
    {
        // Through `inspect` this time, on a file of the size a database page would have, so the refusal comes from the
        // store reading a header that is not a database's.
        using var temp = new TempDir();
        var foreign = temp.PathTo("not-a-book.db");
        await File.WriteAllTextAsync(foreign, new string('x', 4096));

        var (exit, _, errors) = await ConsoleCapture.RunAsync(["inspect", foreign]);

        exit.Should().Be(ExitCodes.Failure);
        errors.Should().Contain("encrypted with a different key", "this is the family the hint exists for");
    }

    [Fact]
    public async Task The_debug_flag_prints_the_whole_fault_and_its_absence_does_not()
    {
        // --debug is read at the CLI boundary, where it re-surfaces the full exception for a developer; without it the
        // player gets the message and the hint, never a stack trace. The same fault is raised both ways - a directory
        // where the book should be - so only the flag differs.
        using var temp = new TempDir();
        var dir = temp.PathTo("a-directory.db");
        Directory.CreateDirectory(dir);

        var plain = await ConsoleCapture.RunAsync(["play", dir, "--auto", "--quiet"]);
        var debug = await ConsoleCapture.RunAsync(["play", dir, "--auto", "--quiet", "--debug"]);

        plain.Exit.Should().Be(ExitCodes.Failure);
        debug.Exit.Should().Be(ExitCodes.Failure);
        plain.Error.Should().NotContain("StoreOpenException", "a player is never handed the exception itself");
        debug.Error.Should().Contain("Metatron.Sqlite.StoreOpenException", "--debug prints the whole fault, type and all")
            .And.Contain(" at ", "including where it was thrown");
    }
}
