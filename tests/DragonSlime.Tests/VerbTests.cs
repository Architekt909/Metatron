using System.Globalization;
using DragonSlime.Cli;
using DragonSlime.Composition;
using DragonSlime.Verification;
using Metatron;

namespace DragonSlime.Tests;

/*
  The verbs that read a save - inspect, replay, play - on the input that is not a good save: missing arguments, a
  sequence that is not one, a path with nothing there, an empty database, a database from something else, a sequence
  past the end. Each must end in the documented exit code (1 usage, 2 failure) with a line saying which, never a crash.
  None of these reaches a keypress: each is refused before any interactive loop starts.

  In the console collection: every test here captures what the verb prints.
*/
[Collection("console")]
public sealed class VerbTests
{
    [Theory]
    [InlineData("inspect", "inspect needs: inspect <db> <sequence>")]
    [InlineData("replay", "replay needs: replay <db>")]
    public void A_verb_missing_its_arguments_is_a_usage_error(string verb, string message)
    {
        var (exit, _, errors) = Run(verb);

        exit.Should().Be(ExitCodes.Usage);
        errors.Should().Contain(message);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("3.5")]
    [InlineData("-1")]
    public void Inspect_refuses_a_sequence_that_is_not_a_non_negative_integer(string sequence)
    {
        using var temp = new TempDirectory();
        var (exit, _, errors) = Run("inspect", temp.PathTo("save.db"), sequence);

        exit.Should().Be(ExitCodes.Usage);
        errors.Should().Contain($"sequence must be a non-negative integer (got '{sequence}')");
    }

    [Theory]
    [InlineData("inspect", "1")]
    [InlineData("replay", null)]
    public void A_verb_pointed_at_nothing_says_there_is_no_database(string verb, string? sequence)
    {
        using var temp = new TempDirectory();
        var db = temp.PathTo("nope.db");
        var (exit, _, errors) = sequence is null ? Run(verb, db) : Run(verb, db, sequence);

        exit.Should().Be(ExitCodes.Failure);
        errors.Should().Contain($"No database at '{db}'");
        File.Exists(db).Should().BeFalse("reading a save that is not there must not create one");
    }

    [Fact]
    public void Inspect_answers_a_sequence_in_the_log_and_refuses_one_past_its_end()
    {
        using var temp = new TempDirectory();
        var db = temp.PathTo("save.db");
        long last;
        using (var store = StoreComposition.Open(db, DeterministicProfile.NewClock(), DeterministicProfile.NewIds()))
        {
            ReplayParity.RunSession(13, "Seat", DeterministicProfile.SessionId(13), store);
            last = store.LastSequence;
        }

        var inside = Run("inspect", db, "1");
        inside.Exit.Should().Be(ExitCodes.Ok);
        inside.Out.Should().Contain(string.Create(CultureInfo.InvariantCulture, $"State as of sequence 1 (of {last}):"));

        var past = Run("inspect", db, (last + 1).ToString(CultureInfo.InvariantCulture));
        past.Exit.Should().Be(ExitCodes.Usage);
        past.Error.Should().Contain(string.Create(CultureInfo.InvariantCulture, $"is past the end of the log (it has {last} events)"));
    }

    [Fact]
    public void Replay_of_an_empty_database_says_it_holds_no_session()
    {
        using var temp = new TempDirectory();
        var db = temp.PathTo("empty.db");
        using (StoreComposition.Open(db, DeterministicProfile.NewClock(), DeterministicProfile.NewIds()))
        {
            // Opening creates the encrypted file and its schema; nothing is written.
        }

        var (exit, _, errors) = Run("replay", db);

        exit.Should().Be(ExitCodes.Failure);
        errors.Should().Contain("That database is empty or not a DragonSlime session.");
    }

    [Theory]
    [InlineData("replay")]
    [InlineData("play")]
    public void A_database_from_something_else_is_refused_rather_than_played(string verb)
    {
        // A real, readable encrypted log whose first event is not this game's opening.
        using var temp = new TempDirectory();
        var db = temp.PathTo("foreign.db");
        using (var store = StoreComposition.Open(db, DeterministicProfile.NewClock(), DeterministicProfile.NewIds()))
            store.Append(new EventData { StreamId = "elsewhere", Kind = "note", Payload = "{}", SchemaVersion = 1 });

        var (exit, _, errors) = Run(verb, db, "--no-color");

        exit.Should().Be(ExitCodes.Failure);
        errors.Should().ContainAny(["is not a DragonSlime save", "not a DragonSlime session"],
            "the verb names why it will not go on");
    }

    private static (int Exit, string Out, string Error) Run(params string[] args)
    {
        var output = new StringWriter();
        var errors = new StringWriter();
        var outWas = Console.Out;
        var errWas = Console.Error;
        Console.SetOut(output);
        Console.SetError(errors);
        try
        {
            var exit = DragonSlimeCli.Run(args);
            return (exit, output.ToString(), errors.ToString());
        }
        finally
        {
            Console.SetOut(outWas);
            Console.SetError(errWas);
        }
    }

    // A temp folder that cleans itself up. DragonSlime keeps its keys in a folder beside the save, so each test gets its
    // own folder and its own key space.
    private sealed class TempDirectory : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("dragonslime-verb-").FullName;

        internal string PathTo(string name) => Path.Combine(_root, name);

        public void Dispose()
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
