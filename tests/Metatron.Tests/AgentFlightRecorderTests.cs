using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Metatron.Sqlite;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The agent flight recorder sample is a hook program: an agent pipes it each event as JSON that can hold prompts, tool
/// input and output, messages and paths. Only allow-listed metadata may reach its log or its output, a failure must never
/// be exit code 2 (which blocks the agent's tool call), and several hooks fired at once on a new home must all land. The
/// program is run as a process, the way a hook runs it.
/// <para>Tagged <c>[Trait("Category","CrossProcess")]</c>: it builds the sample and spawns processes.</para>
/// </summary>
[Trait("Category", "CrossProcess")]
public sealed class AgentFlightRecorderTests
{
    private const string Marker = "SECRET-7f3c";
    private const string Session = "session-1";

    private static readonly string[] PayloadFields =
        ["hook_event_name", "tool_name", "tool_use_id", "prompt_id", "turn_id", "agent_id", "agent_type", "model", "source", "reason", "duration_ms", "omitted"];

    // Hard ceilings on every child process, so a child that never exits fails the test instead of hanging the suite.
    private static readonly TimeSpan BuildBudget = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RunBudget = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan PipeDrainBudget = TimeSpan.FromSeconds(30);

    private static readonly Lazy<string> RecorderDll = new(() => BuildRecorder());

    [Fact]
    public void Content_in_hook_input_never_reaches_the_log_or_the_output()
    {
        using var dir = new TempDirectory("metatron-flight-recorder-");
        var home = Path.Combine(dir.Path, "home");
        var longModel = new string('m', 300) + Marker;
        string[] inputs =
        [
            $$"""{"session_id":"{{Session}}","transcript_path":"/t/{{Marker}}.jsonl","cwd":"/w/{{Marker}}","hook_event_name":"SessionStart","source":"startup","{{Marker}}":"x","attachments":[{"content":"{{Marker}}"}]}""",
            $$"""{"session_id":"{{Session}}","cwd":"/w/{{Marker}}","prompt_id":"p1","permission_mode":"{{Marker}}","hook_event_name":"UserPromptSubmit","prompt":"{{Marker}}"}""",
            $$"""{"session_id":"{{Session}}","prompt_id":"p1","effort":{"level":"{{Marker}}"},"model":"{{longModel}}","hook_event_name":"PostToolUse","tool_name":"Bash","tool_input":{"command":"echo {{Marker}}"},"tool_response":{"stdout":"{{Marker}}"},"tool_use_id":"toolu_1","duration_ms":12}""",
            $$"""{"session_id":"{{Session}}","prompt_id":"p1","hook_event_name":"PostToolUseFailure","tool_name":"Bash","tool_input":{"command":"{{Marker}}"},"tool_use_id":{"id":"{{Marker}}"},"error":"{{Marker}}","is_interrupt":false,"duration_ms":"{{Marker}}"}""",
            $$"""{"session_id":"{{Session}}","hook_event_name":"Stop","stop_hook_active":false,"last_assistant_message":"{{Marker}}","background_tasks":["{{Marker}}"]}""",
            $$"""{"session_id":"{{Session}}","turn_id":"t1","transcript_path":null,"cwd":"/w/{{Marker}}","hook_event_name":"PostToolUse","model":"gpt-x","tool_name":"shell","tool_input":{"command":["{{Marker}}"]},"tool_response":"{{Marker}}","tool_use_id":"call_1"}""",
        ];

        foreach (var input in inputs)
        {
            var run = Run(input, "record", "--home", home, "--unprotected-key");
            run.ExitCode.Should().Be(0, run.Stderr);
            (run.Stdout + run.Stderr).Should().BeEmpty("a hook's output can reach the model");
        }

        var events = ReadLog(home);
        events.Should().HaveCount(inputs.Length);
        foreach (var stored in events)
        {
            string?[] fields = [stored.StreamId, stored.Kind, stored.Payload, stored.Metadata, stored.CorrelationId, stored.CausationId];
            fields.Should().NotContain(field => field != null && field.Contains(Marker, StringComparison.Ordinal), stored.Payload);
            using var payload = JsonDocument.Parse(stored.Payload);
            payload.RootElement.EnumerateObject().Select(field => field.Name).Should().BeSubsetOf(PayloadFields);
        }

        // The allowed metadata did arrive, and the allowed fields that could not be kept are named, not silently dropped.
        events.Select(stored => stored.Payload).Should().Contain(new[]
        {
            """{"hook_event_name":"SessionStart","source":"startup"}""",
            """{"hook_event_name":"PostToolUse","tool_name":"Bash","tool_use_id":"toolu_1","prompt_id":"p1","duration_ms":12,"omitted":["model"]}""",
            """{"hook_event_name":"PostToolUseFailure","tool_name":"Bash","prompt_id":"p1","omitted":["tool_use_id","duration_ms"]}""",
            """{"hook_event_name":"PostToolUse","tool_name":"shell","tool_use_id":"call_1","turn_id":"t1","model":"gpt-x"}""",
        });

        string[][] verbs = [["show"], ["show", Session], ["verify"]];
        foreach (var verb in verbs)
        {
            var run = Run(null, [.. verb, "--home", home, "--unprotected-key"]);
            run.ExitCode.Should().Be(0, run.Stderr);
            (run.Stdout + run.Stderr).Should().NotContain(Marker);
        }
    }

    [Fact]
    public void Several_records_released_at_once_on_a_new_home_all_land()
    {
        const int Count = 8;
        using var dir = new TempDirectory("metatron-flight-recorder-");
        var home = Path.Combine(dir.Path, "home");
        var processes = Enumerable.Range(0, Count).Select(_ => Start(redirectInput: true, "record", "--home", home, "--unprotected-key")).ToList();
        try
        {
            // Each program reads its whole input before it touches the home, so closing the inputs back to back sends the
            // programs into their first open of the home close together.
            for (var i = 0; i < Count; i++)
                processes[i].StandardInput.Write($$"""{"session_id":"{{Session}}","hook_event_name":"PostToolUse","tool_name":"Read","tool_use_id":"toolu_{{i}}"}""");
            processes.Should().OnlyContain(process => !process.HasExited, "each program must still be waiting for its input");
            Directory.Exists(home).Should().BeFalse("the home must be new when the records are released");
            foreach (var process in processes)
                process.StandardInput.Close();

            foreach (var run in processes.Select(process => RunToExit(process, "a record")))
            {
                run.ExitCode.Should().Be(0, run.Stderr);
                (run.Stdout + run.Stderr).Should().BeEmpty();
            }
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }

        ReadLog(home).Select(stored => ToolUseId(stored.Payload)).Should().BeEquivalentTo(Enumerable.Range(0, Count).Select(i => $"toolu_{i}"));
        var verify = Run(null, "verify", "--home", home, "--unprotected-key");
        verify.ExitCode.Should().Be(0, verify.Stderr);
    }

    [Theory]
    [InlineData("")]
    [InlineData(Marker + " is not JSON")]
    [InlineData($$"""["{{Marker}}"]""")]
    [InlineData($$"""{"hook_event_name":"Stop","prompt":"{{Marker}}"}""")]
    [InlineData($$"""{"session_id":{"id":"{{Marker}}"},"hook_event_name":"Stop"}""")]
    [InlineData($$"""{"session_id":"{{Session}}","prompt":"{{Marker}}"}""")]
    public void Hook_input_the_recorder_cannot_use_fails_with_exit_code_1_without_quoting_it(string input)
    {
        using var dir = new TempDirectory("metatron-flight-recorder-");
        var home = Path.Combine(dir.Path, "home");

        var run = Run(input, "record", "--home", home, "--unprotected-key");

        run.ExitCode.Should().Be(1, "exit code 2 would block the agent's tool call");
        run.Stdout.Should().BeEmpty();
        run.Stderr.TrimEnd().Should().StartWith("AgentFlightRecorder: ").And.NotContain(Marker).And.NotContain("\n");
        Directory.Exists(home).Should().BeFalse("input that is refused creates nothing");
    }

    [Fact]
    public void Record_keeps_a_gitignore_that_ignores_everything_in_the_keys_folder_and_only_there()
    {
        using var dir = new TempDirectory("metatron-flight-recorder-");
        var home = Path.Combine(dir.Path, "home");
        var ignore = Path.Combine(home, "keys", ".gitignore");
        const string Event = $$"""{"session_id":"{{Session}}","hook_event_name":"Stop"}""";

        Run(Event, "record", "--home", home, "--unprotected-key").ExitCode.Should().Be(0);

        File.Exists(ignore).Should().BeTrue("the keys folder must hold a .gitignore");
        File.ReadAllText(ignore).Trim().Should().Be("*", "a key file must never be staged by accident");
        File.Exists(Path.Combine(home, ".gitignore")).Should().BeFalse("the home may be a folder of the person's own");

        File.Delete(ignore);
        Run(Event, "record", "--home", home, "--unprotected-key").ExitCode.Should().Be(0);
        File.ReadAllText(ignore).Trim().Should().Be("*", "a record puts a missing file back");

        File.WriteAllText(ignore, "*\n# mine\n");
        Run(Event, "record", "--home", home, "--unprotected-key").ExitCode.Should().Be(0);
        File.ReadAllText(ignore).Should().Be("*\n# mine\n", "a record leaves a file that is there alone");
    }

    [SkippableTheory]
    [Trait("Platform", "macOS")]
    [Trait("Platform", "Linux")]
    [InlineData("record")]
    [InlineData("show")]
    [InlineData("verify")]
    [UnsupportedOSPlatform("windows")]
    public void A_home_that_cannot_be_read_is_not_a_home_without_a_log(string verb)
    {
        Skip.If(OperatingSystem.IsWindows(), "The test removes a folder's access with a POSIX mode.");

        using var dir = new TempDirectory("metatron-flight-recorder-");
        var home = Path.Combine(dir.Path, "home");
        const string Event = $$"""{"session_id":"{{Session}}","hook_event_name":"Stop"}""";
        Run(Event, "record", "--home", home, "--unprotected-key").ExitCode.Should().Be(0);
        var before = File.ReadAllBytes(Path.Combine(home, "flight-log.db"));

        var original = File.GetUnixFileMode(home);
        File.SetUnixFileMode(home, UnixFileMode.None);
        (int ExitCode, string Stdout, string Stderr) run;
        try
        {
            // A root user, or a file system that ignores modes, still reads the folder, and then nothing can be proved.
            var readable = false;
            try
            {
                _ = Directory.GetFileSystemEntries(home);
                readable = true;
            }
            catch (UnauthorizedAccessException)
            {
                // The access is really gone.
            }

            Skip.If(readable, "This user reads a folder whose access is removed (root, or a file system without modes).");
            run = Run(verb == "record" ? Event : null, verb, "--home", home, "--unprotected-key");
        }
        finally
        {
            File.SetUnixFileMode(home, original);
        }

        run.ExitCode.Should().Be(1);
        run.Stdout.Should().BeEmpty();
        run.Stderr.TrimEnd().Should().StartWith("AgentFlightRecorder: ").And.NotContain("\n");
        run.Stderr.Should().NotContain("no log", "an unreadable folder is not an absent log");
        File.ReadAllBytes(Path.Combine(home, "flight-log.db")).Should().Equal(before, "the log is not touched");
    }

    [Theory]
    [InlineData("record")]
    [InlineData("show")]
    public void A_home_option_followed_by_another_option_is_refused_and_creates_nothing(string verb)
    {
        using var dir = new TempDirectory("metatron-flight-recorder-", create: true);

        var run = RunIn(dir.Path, $$"""{"session_id":"{{Session}}","hook_event_name":"Stop"}""", verb, "--home", "--unprotected-key");

        run.ExitCode.Should().Be(1);
        run.Stderr.Should().Contain("--home needs one folder");
        Directory.GetFileSystemEntries(dir.Path).Should().BeEmpty("the next option is not a folder name");
    }

    [Fact]
    public void A_key_file_that_is_not_a_raw_key_is_blamed_on_the_log_not_on_the_key_store()
    {
        using var dir = new TempDirectory("metatron-flight-recorder-");
        var home = Path.Combine(dir.Path, "home");
        const string Event = $$"""{"session_id":"{{Session}}","hook_event_name":"Stop"}""";
        Run(Event, "record", "--home", home, "--unprotected-key").ExitCode.Should().Be(0);
        foreach (var keyFile in Directory.GetFiles(Path.Combine(home, "keys"), "*.key"))
            File.WriteAllBytes(keyFile, new byte[5]);

        var run = Run(Event, "record", "--home", home, "--unprotected-key");

        run.ExitCode.Should().Be(1);
        run.Stdout.Should().BeEmpty();
        run.Stderr.TrimEnd().Should().StartWith("AgentFlightRecorder: ").And.NotContain("\n");
        run.Stderr.Should().NotContain("key store", "this call never used one").And.NotContain("use --unprotected-key", "the call already gave it");
    }

    private static string? ToolUseId(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.GetProperty("tool_use_id").GetString();
    }

    // Every event in the log, read with the key the recorder created under --unprotected-key.
    private static IReadOnlyList<EventEnvelope> ReadLog(string home)
    {
        var keys = new UnprotectedFileKeyProvider(Path.Combine(home, "keys"));
        keys.TryGetKey("agent-flight-log", 32, out var key).Should().BeTrue("the recorder keeps its database key there");
        using var store = new SqliteEventStore(
            new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = Path.Combine(home, "flight-log.db"), RawKey = key, ReadOnly = true }),
            new SystemClock(),
            new GuidIdGenerator(),
            chainKeyProvider: keys);
        return store.ReadFrom(0);
    }

    private static (int ExitCode, string Stdout, string Stderr) Run(string? input, params string[] arguments) =>
        RunIn(null, input, arguments);

    private static (int ExitCode, string Stdout, string Stderr) RunIn(string? workingDirectory, string? input, params string[] arguments)
    {
        using var process = StartIn(workingDirectory, redirectInput: input is not null, arguments);
        if (input is not null)
        {
            process.StandardInput.Write(input);
            process.StandardInput.Close();
        }

        return RunToExit(process, "the recorder");
    }

    private static Process Start(bool redirectInput, params string[] arguments) => StartIn(null, redirectInput, arguments);

    private static Process StartIn(string? workingDirectory, bool redirectInput, params string[] arguments)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory ?? "",
            RedirectStandardInput = redirectInput,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        info.ArgumentList.Add(RecorderDll.Value);
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new InvalidOperationException("could not start the recorder");
    }

    // Builds the sample in the configuration this test assembly was built in, so it runs against the library under test,
    // and returns the path of its program.
    private static string BuildRecorder([CallerFilePath] string thisFile = "")
    {
        var repoRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));
        var projectDirectory = Path.Combine(repoRoot, "samples", "AgentFlightRecorder");
        var configuration = BuildConfiguration();
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "build", Path.Combine(projectDirectory, "AgentFlightRecorder.csproj"), "-c", configuration, "--nologo" })
            info.ArgumentList.Add(argument);

        // No build server or MSBuild node may outlive the build and hold the redirected pipes open.
        info.ArgumentList.Add("--disable-build-servers");
        info.ArgumentList.Add("-nodeReuse:false");
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";

        using var build = Process.Start(info) ?? throw new InvalidOperationException("could not start 'dotnet build' for the recorder");
        var (exitCode, stdout, stderr) = RunToExit(build, "'dotnet build' of the recorder", BuildBudget);
        exitCode.Should().Be(0, $"the recorder must build:\n{stdout}\n{stderr}");

        var program = Path.Combine(projectDirectory, "bin", configuration, "net10.0", "AgentFlightRecorder.dll");
        File.Exists(program).Should().BeTrue($"the built recorder must exist at {program}");
        return program;
    }

    // Waits for a started child under a hard budget and returns its exit code and output. Both pipes are read at once,
    // since reading one to its end first deadlocks when the child fills the other. A blown budget kills the child's tree.
    private static (int ExitCode, string Stdout, string Stderr) RunToExit(Process process, string what, TimeSpan? budget = null)
    {
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        var limit = budget ?? RunBudget;
        if (!process.WaitForExit(limit))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // It exited between the timed-out wait and the kill.
            }

            throw new TimeoutException($"{what} did not exit within {limit}; its process tree was killed. stdout: {Drain(stdout)} stderr: {Drain(stderr)}");
        }

        return (process.ExitCode, Drain(stdout), Drain(stderr));
    }

    // A descendant that inherited a pipe can hold it open after the child exits, and the test must still finish.
    private static string Drain(Task<string> read) =>
        read.Wait(PipeDrainBudget)
            ? read.Result
            : "<output not captured: the pipe was still held open by another process after the child exited>";

    // The build configuration of the running test assembly: it lives under bin/<configuration>/net10.0.
    private static string BuildConfiguration()
    {
        var assemblyDirectory = Path.GetDirectoryName(typeof(AgentFlightRecorderTests).Assembly.Location)!;
        var configuration = Path.GetFileName(Path.GetDirectoryName(assemblyDirectory));
        return string.IsNullOrEmpty(configuration) ? "Debug" : configuration;
    }
}
