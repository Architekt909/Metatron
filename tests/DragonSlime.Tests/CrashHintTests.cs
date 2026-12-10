using DragonSlime.Cli;
using DragonSlime.Composition;

namespace DragonSlime.Tests;

/*
  The crash hint must match the failure, not be printed unconditionally for every one: "the database may be
  missing, not a DragonSlime save, or encrypted with a different key" is false for a locked file, a full disk, a
  permissions error or this sample's own invariant failures - and a wrong hint is worse than none, because it
  sends the reader hunting a key problem that does not exist. This tier asserts what discriminates one failure
  from another, not the exact wording.
*/
// Serialized with the other classes that redirect Console.Error or print the usage text: the writers are process-wide,
// and two classes swapping one at once can each restore the other's StringWriter.
[Collection("console")]
public sealed class CrashHintTests
{
    [Fact]
    public void A_save_whose_key_is_gone_is_told_so()
    {
        // Through the verb, on a real encrypted save: the hint depends on how the library wraps a wrong-key open,
        // so a test that built that exception by hand would stay green when the wrapping changed and the hint
        // silently stopped matching. Losing the sidecar key folder is the realistic way a save meets the wrong key:
        // the next open mints a fresh key, and the file does not decrypt under it.
        var dir = Directory.CreateTempSubdirectory("dragonslime-hint-").FullName;
        try
        {
            var db = Path.Combine(dir, "save.db");
            using (StoreComposition.Open(db, DeterministicProfile.NewClock(), DeterministicProfile.NewIds()))
            {
                // Opening creates the encrypted file and applies the schema; that is all the save needs to be.
            }

            Directory.Delete(Path.Combine(dir, ".dragonslime-keys"), recursive: true);

            var errors = new StringWriter();
            var was = Console.Error;
            Console.SetError(errors);
            int exit;
            try
            {
                exit = DragonSlimeCli.Run(["inspect", db, "0"]);
            }
            finally
            {
                Console.SetError(was);
            }

            exit.Should().Be(ExitCodes.Failure);
            errors.ToString().Should().Contain("encrypted with a different key",
                "a save that will not decrypt must be told the one thing the player can act on")
                .And.NotContain("   at ", "the player gets a message, never a stack trace");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_directory_where_the_save_should_be_is_told_so()
    {
        // Through the verb, as above: the library wraps a path it cannot open, and a hand-built exception would stay
        // green if that wrapping changed and the hint stopped matching.
        var dir = Directory.CreateTempSubdirectory("dragonslime-hint-").FullName;
        try
        {
            var db = Path.Combine(dir, "save.db");
            Directory.CreateDirectory(db);

            // play, because it opens the store at once; inspect and replay check the file exists first and never reach it.
            var errors = new StringWriter();
            var wasError = Console.Error;
            var wasIn = Console.In;
            Console.SetError(errors);
            Console.SetIn(new StringReader(string.Empty));
            int exit;
            try
            {
                exit = DragonSlimeCli.Run(["play", db, "--quiet"]);
            }
            finally
            {
                Console.SetError(wasError);
                Console.SetIn(wasIn);
            }

            exit.Should().Be(ExitCodes.Failure);
            errors.ToString().Should().Contain("could not be opened at that path",
                "a directory in the way is a path problem, and the hint must say so in its own words")
                .And.NotContain("encrypted with a different key");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_fault_that_is_not_about_the_save_says_nothing_about_keys()
    {
        // Every one of these reached the old unconditional hint and was told its key might be wrong.
        foreach (var fault in new Exception[]
        {
            new UnauthorizedAccessException("denied"),
            new IOException("the process cannot access the file"),
        })
        {
            var hint = DragonSlimeCli.HintFor(fault);
            hint.Should().NotBeNull("a fault the player can act on deserves a hint");
            hint!.Should().NotContain("encrypted with a different key",
                "nothing about {0} implicates the save's keys", fault.GetType().Name);
        }
    }

    [Fact]
    public void An_unexpected_fault_gets_no_hint_rather_than_a_guess()
    {
        // Silence is a valid answer: the exception's own message is still printed above it, and --debug still prints
        // the whole exception. A guess would be the defect this tier exists to prevent.
        DragonSlimeCli.HintFor(new InvalidTimeZoneException("nothing to do with saves")).Should().BeNull();
    }
}
