using System.Diagnostics;
using System.Runtime.CompilerServices;
using Metatron.Tests.Fakes;
using Microsoft.Data.Sqlite;

namespace Metatron.Tests;

/// <summary>
/// The Quickstart sample starts each tour from a clean slate by replacing its previous database. It must never do that
/// to a file it did not write: a path a user passes may name a file they care about. The program is run as a process,
/// the way a newcomer runs it, because the decision lives in its command-line handling.
/// <para>Tagged <c>[Trait("Category","CrossProcess")]</c>: it builds the sample and spawns processes, so it stays out of
/// the commit hook's fast set and runs in the full suite.</para>
/// </summary>
[Trait("Category", "CrossProcess")]
public sealed class QuickstartDatabasePathTests
{
    // Hard ceilings on every child process: an unbounded wait on a child that never exits hangs the whole suite with
    // nothing to say where. Generous against the measured runtimes (a warm build takes seconds; a tour, about one).
    private static readonly TimeSpan BuildBudget = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RunBudget = TimeSpan.FromMinutes(2);

    // How long to wait for a child's output after it has exited. A descendant that inherited the pipes (a reused build
    // node) can keep them open past the child's exit, so the read would never see end-of-file.
    private static readonly TimeSpan PipeDrainBudget = TimeSpan.FromSeconds(30);

    // The sample is built once per test run and shared by every test, which then runs the built program directly.
    private static readonly Lazy<string> QuickstartDll = new(() => BuildQuickstart());

    [Fact]
    public void An_existing_file_the_quickstart_did_not_write_is_refused_and_left_untouched()
    {
        using var dir = new TempDirectory("metatron-quickstart-path-", create: true);
        var precious = Path.Combine(dir.Path, "precious.db");
        File.WriteAllText(precious, "my important data");

        var run = RunQuickstart(precious);

        run.ExitCode.Should().Be(2, $"a path the tour cannot use is exit 2; output:\n{run.Output}");
        run.Output.Should().Contain("precious.db").And.Contain("already exists");
        File.ReadAllText(precious).Should().Be("my important data", "the tour must not delete a file it did not write");
    }

    [Fact]
    public void A_users_database_that_shares_a_name_stem_with_a_previous_tour_is_refused_and_left_untouched()
    {
        // data.db and data.sqlite share the stem the tour names its trace after, so after a tour on data.db, a trace
        // sits beside the user's data.sqlite. The user's file even holds a table named events: only the file itself,
        // opened under the tour's password, can prove it is the tour's.
        using var dir = new TempDirectory("metatron-quickstart-path-", create: true);
        var tourDatabase = Path.Combine(dir.Path, "data.db");
        var usersDatabase = Path.Combine(dir.Path, "data.sqlite");
        CreatePlaintextDatabaseWithAnEventsTable(usersDatabase);
        var before = File.ReadAllBytes(usersDatabase);

        var tour = RunQuickstart(tourDatabase);
        var run = RunQuickstart(usersDatabase);

        tour.ExitCode.Should().Be(0, tour.Output);
        run.ExitCode.Should().Be(2, $"a database the tour did not write is refused; output:\n{run.Output}");
        run.Output.Should().Contain("data.sqlite").And.Contain("already exists");
        File.ReadAllBytes(usersDatabase).Should().Equal(before, "the tour must not delete or change a file it did not write");
    }

    [Fact]
    public void A_previous_tour_database_is_replaced_so_the_tour_starts_clean()
    {
        using var dir = new TempDirectory("metatron-quickstart-path-", create: true);
        var database = Path.Combine(dir.Path, "tour.db");

        var first = RunQuickstart(database);
        var second = RunQuickstart(database);

        first.ExitCode.Should().Be(0, first.Output);
        second.ExitCode.Should().Be(0, $"a database the tour wrote itself is replaced on the next run; output:\n{second.Output}");
    }

    [Fact]
    public void A_tour_database_left_without_its_trace_is_still_recognised_as_the_tours()
    {
        // A run that stops before its last step leaves its database but no trace, because each run deletes the previous
        // trace first. The next run must still recognise its own database.
        using var dir = new TempDirectory("metatron-quickstart-path-", create: true);
        var database = Path.Combine(dir.Path, "tour.db");
        var first = RunQuickstart(database);
        first.ExitCode.Should().Be(0, first.Output);
        File.Delete(Path.ChangeExtension(database, ".local.ndjson"));

        var second = RunQuickstart(database);

        second.ExitCode.Should().Be(0, $"the tour's own database needs no trace beside it; output:\n{second.Output}");
    }

    [Theory]
    [InlineData(".local.ndjson")]
    [InlineData(".db-wal")]
    [InlineData(".db-shm")]
    public void A_file_beside_a_new_database_path_that_the_tour_would_replace_is_refused_and_left_untouched(string suffix)
    {
        // With no database at the path, nothing proves the trace or a write-ahead-log file beside it is the tour's.
        using var dir = new TempDirectory("metatron-quickstart-path-", create: true);
        var database = Path.Combine(dir.Path, "report.db");
        var neighbour = Path.Combine(dir.Path, "report" + suffix);
        File.WriteAllText(neighbour, "my own notes");

        var run = RunQuickstart(database);

        run.ExitCode.Should().Be(2, $"the run refuses the path; output:\n{run.Output}");
        run.Output.Should().Contain(Path.GetFileName(neighbour)).And.Contain("already exists");
        File.ReadAllText(neighbour).Should().Be("my own notes", "the tour must not delete a file it did not write");
        File.Exists(database).Should().BeFalse("a refused run creates nothing");
    }

    [Fact]
    public void A_trace_beside_the_tours_database_that_is_not_its_trace_is_refused_and_left_untouched()
    {
        // After a tour on report.db, the user saves their own file as report.local.ndjson. The database is the tour's,
        // but the trace is not, so the next run must not delete it.
        using var dir = new TempDirectory("metatron-quickstart-path-", create: true);
        var database = Path.Combine(dir.Path, "report.db");
        var trace = Path.ChangeExtension(database, ".local.ndjson");
        var tour = RunQuickstart(database);
        tour.ExitCode.Should().Be(0, tour.Output);
        File.WriteAllText(trace, "my own trace");

        var run = RunQuickstart(database);

        run.ExitCode.Should().Be(2, $"the run refuses the path; output:\n{run.Output}");
        run.Output.Should().Contain("report.local.ndjson").And.Contain("not the trace this tour wrote");
        File.ReadAllText(trace).Should().Be("my own trace", "the tour must not delete a file it did not write");
    }

    [Fact]
    public void A_trace_the_user_edited_after_a_tour_is_refused_and_left_untouched()
    {
        // The edit keeps every event's sequence and id, so only the exact bytes show the file is no longer the tour's.
        using var dir = new TempDirectory("metatron-quickstart-path-", create: true);
        var database = Path.Combine(dir.Path, "report.db");
        var trace = Path.ChangeExtension(database, ".local.ndjson");
        var tour = RunQuickstart(database);
        tour.ExitCode.Should().Be(0, tour.Output);
        // A blank line: the trace still reads as the same events, but its bytes differ.
        var edited = File.ReadAllText(trace) + "\n";
        File.WriteAllText(trace, edited);

        var run = RunQuickstart(database);

        run.ExitCode.Should().Be(2, $"the run refuses the path; output:\n{run.Output}");
        run.Output.Should().Contain("report.local.ndjson").And.Contain("not the trace this tour wrote");
        File.ReadAllText(trace).Should().Be(edited, "the tour must not delete a trace the user edited");
    }

    [Fact]
    public void A_trace_that_appears_while_the_tour_runs_is_left_untouched()
    {
        // The file is planted once the tour has created its database, which is after every startup check. If the tour
        // writes its own trace first, the attempt shows nothing either way and is made again.
        const int Attempts = 5;
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            using var dir = new TempDirectory("metatron-quickstart-path-", create: true);
            var database = Path.Combine(dir.Path, "report.db");
            var trace = Path.ChangeExtension(database, ".local.ndjson");
            var planted = false;

            var run = RunQuickstart(database, whileRunning: () => planted = PlantOnceTheDatabaseExists(database, trace));

            if (!planted)
                continue;
            run.ExitCode.Should().Be(2, $"the run refuses to overwrite the file; output:\n{run.Output}");
            run.Output.Should().Contain("report.local.ndjson").And.Contain("appeared while the tour ran");
            File.ReadAllText(trace).Should().Be("planted", "the tour must not overwrite a file it did not write");
            return;
        }

        Assert.Fail($"the tour wrote its trace before the test could plant one, in each of {Attempts} attempts");
    }

    // Waits, within RunBudget, for the tour to create its database, then creates the trace file only if it is still
    // absent. False when the tour wrote its own trace first, or never created the database.
    private static bool PlantOnceTheDatabaseExists(string database, string trace)
    {
        var deadline = DateTime.UtcNow + RunBudget;
        while (!File.Exists(database))
        {
            if (DateTime.UtcNow > deadline)
                return false;
            Thread.Sleep(1);
        }

        try
        {
            using var file = new FileStream(trace, FileMode.CreateNew, FileAccess.Write);
            file.Write("planted"u8);
            return true;
        }
        catch (IOException) when (File.Exists(trace))
        {
            return false;
        }
    }

    // A plaintext SQLite database, as another program would write it, with a table named events.
    private static void CreatePlaintextDatabaseWithAnEventsTable(string path)
    {
        // Microsoft.Data.Sqlite.Core needs the native provider initialized explicitly; the call is idempotent.
        SQLitePCL.Batteries_V2.Init();
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE events (id INTEGER PRIMARY KEY, note TEXT); INSERT INTO events (note) VALUES ('mine');";
            command.ExecuteNonQuery();
        }

        File.Exists(path + "-wal").Should().BeFalse("precondition: the user's database is a single, closed file");
    }

    private static (int ExitCode, string Output) RunQuickstart(string databasePath, Action? whileRunning = null)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(databasePath)!,
        };
        info.ArgumentList.Add(QuickstartDll.Value);
        info.ArgumentList.Add(databasePath);

        using var process = Process.Start(info) ?? throw new InvalidOperationException("could not start the Quickstart");
        var concurrent = whileRunning is null ? Task.CompletedTask : Task.Run(whileRunning);
        var (exitCode, stdout, stderr) = RunToExit(process, RunBudget, "the Quickstart");
        concurrent.Wait(RunBudget).Should().BeTrue("the work done while the Quickstart ran must finish");
        return (exitCode, stdout + stderr);
    }

    // Builds the sample in the configuration this test assembly was built in, so it runs against the library under test,
    // and returns the path of its program.
    private static string BuildQuickstart([CallerFilePath] string thisFile = "")
    {
        var repoRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));
        var projectDirectory = Path.Combine(repoRoot, "samples", "Quickstart");
        var configuration = BuildConfiguration();
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "build", Path.Combine(projectDirectory, "Quickstart.csproj"), "-c", configuration, "--nologo" })
            info.ArgumentList.Add(argument);

        // No build server or MSBuild node may outlive the build and hold the redirected pipes open, or reading the
        // build's output never reaches end of file (see CrossProcessChainTests).
        info.ArgumentList.Add("--disable-build-servers");
        info.ArgumentList.Add("-nodeReuse:false");
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";

        using var build = Process.Start(info) ?? throw new InvalidOperationException("could not start 'dotnet build' for the Quickstart");
        var (exitCode, stdout, stderr) = RunToExit(build, BuildBudget, "'dotnet build' of the Quickstart");
        exitCode.Should().Be(0, $"the Quickstart must build:\n{stdout}\n{stderr}");

        var program = Path.Combine(projectDirectory, "bin", configuration, "net10.0", "Quickstart.dll");
        File.Exists(program).Should().BeTrue($"the built Quickstart must exist at {program}");
        return program;
    }

    // Waits for a started child under a hard budget and returns its exit code and output. Both pipes are read at once:
    // reading one to its end first deadlocks as soon as the child fills the other's buffer. On a blown budget the child's
    // whole process tree is killed and the test fails with what it had written.
    private static (int ExitCode, string Stdout, string Stderr) RunToExit(Process process, TimeSpan budget, string what)
    {
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(budget))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // It exited between the timed-out wait and the kill; there is nothing left to stop.
            }

            throw new TimeoutException($"{what} did not exit within {budget}; its process tree was killed. stdout: {Drain(stdout)} stderr: {Drain(stderr)}");
        }

        return (process.ExitCode, Drain(stdout), Drain(stderr));
    }

    // The captured output of one pipe, waiting at most PipeDrainBudget: after the child exits, a descendant that
    // inherited the pipe can hold it open indefinitely, and the test must still finish.
    private static string Drain(Task<string> read) =>
        read.Wait(PipeDrainBudget)
            ? read.Result
            : "<output not captured: the pipe was still held open by another process after the child exited>";

    // The build configuration of the running test assembly (Debug or Release): the assembly lives under
    // bin/<configuration>/net10.0, so the parent directory's name is the configuration.
    private static string BuildConfiguration()
    {
        var assemblyDirectory = Path.GetDirectoryName(typeof(QuickstartDatabasePathTests).Assembly.Location)!;
        var configuration = Path.GetFileName(Path.GetDirectoryName(assemblyDirectory));
        return string.IsNullOrEmpty(configuration) ? "Debug" : configuration;
    }
}
