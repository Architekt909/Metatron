using System.Text;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Metatron.Tool;
using static Metatron.Tests.Fakes.InspectorCli;

namespace Metatron.Tests;

/// <summary>
/// The `metatron` command line, through the CLI entry point: every option a verb accepts does something, an option
/// the verb would ignore is a usage error, and a failure nothing classifies still ends in a message and exit 2, never
/// a stack trace.
/// </summary>
public sealed class ToolCommandLineTests
{
    // 66 events, all in stream "s", sequences 1 to 66.
    private const string Fixture = "legacy-unkeyed-66.db";

    // The widest payload `inspect` prints on one line; a longer one is cut to fit and ends in the marker.
    private const int PayloadPreviewWidth = 80;
    private const string TruncationMarker = "...";

    [Theory]
    [InlineData(ExitCode.Ok, 0, "ok")]
    [InlineData(ExitCode.UsageError, 1, "usage error")]
    [InlineData(ExitCode.Failure, 2, "failure")]
    [InlineData(ExitCode.VerifyProblems, 3, "verify found integrity problems")]
    [InlineData(ExitCode.DatabaseNotFound, 4, "database file not found")]
    [InlineData(ExitCode.CannotDecrypt, 5, "cannot open: the database is encrypted")]
    [InlineData(ExitCode.NotADatabase, 6, "not a Metatron database")]
    [InlineData(ExitCode.ChainAbsent, 7, "verify cannot run")]
    [InlineData(ExitCode.Corrupt, 8, "the database is corrupt")]
    [InlineData(ExitCode.ChainKeyNeeded, 9, "verify cannot run: the hash chain appears keyed and no chain key was given")]
    public void Each_exit_code_keeps_the_number_the_usage_text_documents(int exitCode, int documented, string meaning)
    {
        // Scripts branch on these numbers, so they are a published contract: renumbering one breaks every caller.
        exitCode.Should().Be(documented);

        var (_, usage, _) = Run("--help");
        usage.Should().Contain($"  {documented}  {meaning}", "the usage text documents what exit code {0} means", documented);
    }

    [Fact]
    public void Inspect_without_a_limit_lists_the_first_fifty_events()
    {
        using var db = CopyOfLegacyFixture(Fixture);

        var (exit, stdout, stderr) = Run("inspect", db.DbFile);

        exit.Should().Be(ExitCode.Ok, "stderr was: {0}", stderr);
        InspectVerb.DefaultLimit.Should().Be(50, "the usage text documents a default of 50");
        stdout.Should().Contain("#1  ").And.Contain("#50  ").And.NotContain("#51  ").And.Contain("50 event(s) shown.");
    }

    [Fact]
    public void Inspect_from_lists_the_events_after_the_given_sequence()
    {
        using var db = CopyOfLegacyFixture(Fixture);

        var (exit, stdout, stderr) = Run("inspect", db.DbFile, "--from", "60");

        exit.Should().Be(ExitCode.Ok, "stderr was: {0}", stderr);
        stdout.Should().NotContain("#60  ", "--from names the last sequence to skip").And.Contain("#61  ").And.Contain("#66  ")
            .And.Contain("6 event(s) shown.");
    }

    [Fact]
    public void Inspect_prints_a_payload_up_to_the_preview_width_whole_and_cuts_a_longer_one()
    {
        using var path = new TempDbPath();
        // {"s":"x...x"} is eight characters around the x's.
        var fits = $$"""{"s":"{{new string('x', PayloadPreviewWidth - 8)}}"}""";
        var tooLong = $$"""{"s":"{{new string('y', PayloadPreviewWidth - 7)}}"}""";
        using (var store = new SqliteEventStore(PlaintextFactory(path.DbFile), new ManualClock(Origin), new MonotonicIdGenerator()))
        {
            store.Append(new EventData { StreamId = "a", Kind = "t.v1", Payload = fits, SchemaVersion = 1 });
            store.Append(new EventData { StreamId = "a", Kind = "t.v1", Payload = tooLong, SchemaVersion = 1 });
        }

        var (exit, stdout, stderr) = Run("inspect", path.DbFile);

        exit.Should().Be(ExitCode.Ok, "stderr was: {0}", stderr);
        var lines = stdout.ReplaceLineEndings("\n").Split('\n');
        lines.Single(line => line.StartsWith("#1  ", StringComparison.Ordinal)).Should().EndWith("  " + fits,
            "a payload of exactly the preview width is printed whole");
        lines.Single(line => line.StartsWith("#2  ", StringComparison.Ordinal)).Should().EndWith(
            "  " + tooLong[..(PayloadPreviewWidth - TruncationMarker.Length)] + TruncationMarker,
            "a longer payload is cut so that it and the marker fill the preview width");
    }

    [Fact]
    public void Password_env_reads_the_password_from_the_named_variable()
    {
        const string password = "cli-password-env";
        using var path = new TempDbPath();
        SeedStore(path.DbFile, 2, password);
        using var variable = new UniqueEnvironmentVariable(password);

        var (exit, stdout, stderr) = Run("inspect", path.DbFile, "--password-env", variable.Name);

        exit.Should().Be(ExitCode.Ok, "stderr was: {0}", stderr);
        stdout.Should().Contain("2 event(s) shown.");

        // A variable that is not set is a mistake in the command line, named in the message.
        var unset = $"METATRON_TEST_{Guid.NewGuid():N}";
        (exit, stdout, stderr) = Run("inspect", path.DbFile, "--password-env", unset);
        exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
        stderr.Should().Contain(unset);
        stdout.Should().BeEmpty();
    }

    [Fact]
    public void An_option_given_without_its_value_is_a_usage_error_naming_the_option()
    {
        using var db = CopyOfLegacyFixture(Fixture);

        var (exit, stdout, stderr) = Run("inspect", db.DbFile, "--stream");

        exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
        stderr.Should().Contain("'--stream' requires a value");
        stdout.Should().BeEmpty("nothing runs after a usage error");
    }

    [Fact]
    public void A_second_token_that_is_not_an_option_is_a_usage_error_naming_the_token()
    {
        using var db = CopyOfLegacyFixture(Fixture);

        var (exit, stdout, stderr) = Run("inspect", db.DbFile, "stream", "s");

        exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
        stderr.Should().Contain("Unexpected argument 'stream'").And.Contain("'--'");
        stdout.Should().BeEmpty("nothing runs after a usage error");
    }

    [Theory]
    [InlineData("verify", "--head", "{db}")]
    [InlineData("inspect", "--last", "2", "{db}", "--stream", "a")]
    [InlineData("inspect", "--stream", "a", "--from", "2", "{db}")]
    [InlineData("stats", "{db}")]
    public void The_database_path_may_stand_anywhere_among_the_options(string verb, params string[] arguments)
    {
        // A current store, so that --head has an anchor to check: events 1 to 4 in stream "a".
        using var db = new TempDbPath();
        SeedStore(db.DbFile, 4);

        var (exit, stdout, stderr) = Run([verb, .. arguments.Select(argument => argument == "{db}" ? db.DbFile : argument)]);

        exit.Should().Be(ExitCode.Ok, "stderr was: {0}", stderr);
        stdout.Should().NotBeEmpty();
        if (verb == "inspect")
            stdout.Should().Contain("#3  ").And.Contain("#4  ").And.Contain("2 event(s) shown.", "the options still apply");
    }

    [Fact]
    public void A_verb_without_a_database_path_is_a_usage_error_saying_so()
    {
        var (exit, stdout, stderr) = Run("verify", "--head");

        exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
        stderr.Should().Contain("'verify' needs a database path");
        stdout.Should().BeEmpty();

        (exit, _, stderr) = Run("stats");
        exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
        stderr.Should().Contain("'stats' needs a database path");
    }

    [Theory]
    [InlineData("frob")]
    [InlineData("frob", "events.db")]
    [InlineData("Frob", "--head")]
    public void An_unknown_verb_is_named_first_with_a_pointer_to_the_help(params string[] args)
    {
        var (exit, stdout, stderr) = Run(args);

        exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
        stderr.Should().StartWith($"metatron: unknown verb '{args[0]}'").And.Contain("metatron --help");
        stderr.Should().NotContain("exit codes:", "a pointer to the help, not the whole help");
        stdout.Should().BeEmpty();
    }

    [Theory]
    [InlineData("--version")]
    [InlineData("-v")]
    public void Version_prints_the_tool_version_and_exits_0(string flag)
    {
        var (exit, stdout, stderr) = Run(flag);

        exit.Should().Be(ExitCode.Ok, "stderr was: {0}", stderr);
        stdout.Trim().Should().Be($"metatron {MetatronVersion.Current}", "the tool is versioned in lockstep with the library");
        stderr.Should().BeEmpty();
    }

    [Theory]
    [InlineData("--stream", "nope")]
    [InlineData("--last", "2", "--stream", "nope")]
    public void Inspect_of_a_stream_with_no_events_says_the_log_has_no_such_stream(params string[] options)
    {
        using var db = CopyOfLegacyFixture(Fixture);

        var (exit, stdout, stderr) = Run(["inspect", db.DbFile, .. options]);

        exit.Should().Be(ExitCode.Ok, "an empty answer is still an answer; stderr was: {0}", stderr);
        stdout.Should().Contain("stream 'nope' has no events in this log (there is no stream by that name)").And.Contain("0 event(s) shown.");

        // A stream that exists but has nothing past --from is not reported as missing.
        (exit, stdout, _) = Run("inspect", db.DbFile, "--stream", "s", "--from", "66");
        exit.Should().Be(ExitCode.Ok);
        stdout.Should().Contain("0 event(s) shown.").And.NotContain("no stream by that name");
    }

    [Fact]
    public void Help_and_verify_output_name_no_internal_decision_records_and_versions_only_as_metatron_versions()
    {
        var (_, help, _) = Run("--help");
        using var legacy = CopyOfLegacyFixture(Fixture);
        var (_, verifyOut, verifyErr) = Run("verify", legacy.DbFile);
        var (_, headOut, headErr) = Run("verify", legacy.DbFile, "--head");

        foreach (var output in new[] { help, verifyOut + verifyErr, headOut + headErr })
        {
            output.Should().NotMatchRegex(@"ADR-\d", "the help and the verdicts are self-contained: a user reads them without the design records beside them");
            output.Should().NotMatchRegex(@"pre-0\.\d", "a version reads as a Metatron version a user can look up");
        }

        help.Should().Contain("written before Metatron 0.14");
        verifyErr.Should().Contain("Head anchor missing on a non-empty log", "the missing-anchor verdict is among the outputs the loop above checks");
    }

    [Fact]
    public void Inspect_last_lists_the_newest_events_of_the_stream_it_is_given()
    {
        using var db = CopyOfLegacyFixture(Fixture);

        var (exit, stdout, stderr) = Run("inspect", db.DbFile, "--last", "2", "--stream", "s");
        exit.Should().Be(ExitCode.Ok, "stderr was: {0}", stderr);
        stdout.Should().Contain("#65").And.Contain("#66").And.Contain("2 event(s) shown.");

        (exit, stdout, stderr) = Run("inspect", db.DbFile, "--last", "2", "--stream", "absent");
        exit.Should().Be(ExitCode.Ok, "stderr was: {0}", stderr);
        stdout.Should().Contain("0 event(s) shown.", "--stream narrows --last instead of being ignored");
    }

    [Theory]
    [InlineData("export", "--stream", "s")]
    [InlineData("stats", "--stream", "s")]
    [InlineData("stats", "--limit", "1")]
    [InlineData("verify", "--output", "out.ndjson")]
    [InlineData("inspect", "--chain-key-env", "KEY")]
    public void An_option_the_verb_does_not_read_is_a_usage_error_not_silently_ignored(string verb, string option, string value)
    {
        using var db = CopyOfLegacyFixture(Fixture);

        var (exit, stdout, stderr) = Run(verb, db.DbFile, option, value);

        exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
        stderr.Should().Contain($"'{option}' does not apply to '{verb}'");
        stdout.Should().BeEmpty("nothing runs after a usage error");
    }

    [Theory]
    [InlineData("inspect", "--last", "2", "--from", "10")]
    [InlineData("inspect", "--last", "2", "--limit", "10")]
    [InlineData("inspect", "--password", "pw", "--password-env", "PW")]
    [InlineData("verify", "--head", "--allow-legacy")]
    [InlineData("inspect", "--stream", "s", "--stream", "t")]
    public void Options_that_would_override_or_ignore_each_other_are_a_usage_error(string verb, params string[] options)
    {
        using var db = CopyOfLegacyFixture(Fixture);

        var (exit, _, stderr) = Run([verb, db.DbFile, .. options]);

        exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
        stderr.Should().Contain(options[0], "the message names the option");
    }

    [Theory]
    [InlineData("export", "--output", "")]
    [InlineData("inspect", "--stream", "")]
    [InlineData("verify", "--chain-key-env", "")]
    [InlineData("inspect", "--password-env", "")]
    [InlineData("inspect", "--password", "   ")]
    [InlineData("export", "--output", " \t")]
    public void An_empty_or_whitespace_only_option_value_is_a_usage_error_naming_the_option(string verb, string option, string value)
    {
        using var db = CopyOfLegacyFixture(Fixture);

        var (exit, _, stderr) = Run(verb, db.DbFile, option, value);

        exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
        stderr.Should().Contain(option).And.Contain("not empty or whitespace-only");
        ShouldShowNoStackTrace(stderr);
    }

    [Theory]
    [InlineData("verify", "--help")]
    [InlineData("export", "-h")]
    public void Help_after_a_verb_prints_the_usage_instead_of_reading_it_as_a_database_path(string verb, string help)
    {
        var (exit, stdout, stderr) = Run(verb, help);

        exit.Should().Be(ExitCode.Ok, "stderr was: {0}", stderr);
        stdout.Should().Contain("usage:").And.Contain("--head", "the usage text states the --head boundary the docs point to");
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public void Help_as_the_value_of_an_option_is_that_value_not_a_help_request(string value)
    {
        using var db = CopyOfLegacyFixture(Fixture);

        var (exit, stdout, stderr) = Run("inspect", db.DbFile, "--stream", value);

        exit.Should().Be(ExitCode.Ok, "the stream is named '{0}'; stderr was: {1}", value, stderr);
        stdout.Should().NotContain("usage:").And.Contain("0 event(s) shown.", "the fixture has no stream named '{0}'", value);
    }

    [Fact]
    public void Help_where_an_option_name_belongs_prints_the_usage()
    {
        using var db = CopyOfLegacyFixture(Fixture);

        var (exit, stdout, stderr) = Run("inspect", db.DbFile, "--stream", "s", "--help");

        exit.Should().Be(ExitCode.Ok, "stderr was: {0}", stderr);
        stdout.Should().Contain("usage:");
    }

    [Fact]
    public void A_failure_nothing_classifies_ends_in_exit_2_and_a_report_request_not_a_stack_trace()
    {
        using var db = CopyOfLegacyFixture(Fixture);
        using var stdout = new RefusingWriter();
        using var stderr = new StringWriter();

        var exit = Tool.Program.Run(["inspect", db.DbFile], stdout, stderr);

        exit.Should().Be(ExitCode.Failure);
        stderr.ToString().Should().Contain("internal error").And.Contain(nameof(NotSupportedException)).And.Contain("please report");
        stderr.ToString().Should().NotContain("   at ", "the last resort prints no stack trace");
    }

    // A writer that fails in a way no caller expects, standing in for any defect the inspector does not classify.
    private sealed class RefusingWriter : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value) => throw new NotSupportedException("this writer refuses every character");
    }
}
