using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Cross-process regression for the tamper-evident hash chain (Metatron ADR-0017). The chain is a single GLOBAL
/// backward link, so it must stay intact even when several OS processes append to the same encrypted file at
/// once. The in-process write gate cannot reproduce a cross-process fork — only genuinely separate processes
/// race SQLite's own write lock — so this drives an out-of-process worker (<c>Metatron.ForkRepro</c>): it
/// launches three appenders CONCURRENTLY against one encrypted WAL database sharing a chain key, then proves
/// every worker committed cleanly and the whole chain still verifies with the exact total event count.
/// <para>The fix under test computes each row's chain predecessor from the COMMITTED head read under
/// <c>BEGIN IMMEDIATE</c>, not a per-process in-memory cache; before it, the chain forked (a worker died on the
/// "Sequence prediction diverged" invariant, or <see cref="SqliteEventStore.VerifyIntegrity(long, long)"/> went invalid).</para>
/// <para>Tagged <c>[Trait("Category","CrossProcess")]</c> — it builds a worker and spawns processes, so it is
/// excluded from the commit hook's affected-tests run (<c>scripts/test-affected.*</c>) but RUNS in the full suite
/// (<c>scripts/test-full.*</c>); run it directly with <c>--filter Category=CrossProcess</c>.</para>
/// </summary>
[Trait("Category", "CrossProcess")]
public sealed class CrossProcessChainTests
{
    // The passphrase the worker hardcodes (Metatron.ForkRepro/Program.cs) — every process must open the same
    // encrypted file with the same key.
    private const string Password = "fork-pw";

    // Three concurrent writers, 150 events each: enough interleave to fork a per-process chain reliably, while
    // staying quick. The assertions below derive from these, so they move together.
    private const int Writers = 3;
    private const int EventsPerWriter = 150;
    private const int ExpectedTotal = Writers * EventsPerWriter; // 450

    // Hard ceilings on every child process this test waits for. An unbounded wait on a child that never exits (the
    // worker build can wedge with the test host idle and no database open) hangs the whole suite with nothing to say
    // where. A ceiling turns that into a named failure carrying the child's output instead of a hang only a blame
    // collector can find. Generous against the measured runtimes (the build takes seconds warm; the three workers
    // finish in seconds).
    private static readonly TimeSpan BuildBudget = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan WorkerBudget = TimeSpan.FromMinutes(5);

    // How long to wait for a child's output AFTER it has exited. A descendant that inherited the pipes (a reused
    // build node) can keep them open past the child's exit, so the read would never see end-of-file.
    private static readonly TimeSpan PipeDrainBudget = TimeSpan.FromSeconds(30);

    // The worker is built once per test run and shared by both tests: the second build would be a no-op incremental
    // build that still pays a cold MSBuild start. Lazy runs the build once, and a failed build fails both tests
    // with the same message.
    private static readonly Lazy<string> WorkerDll = new(() => BuildWorker());

    // The built worker, for another cross-process test that drives it (RawKeyMigrationTests). The same single build.
    internal static string WorkerDllPath => WorkerDll.Value;

    [Fact]
    [Trait("Category", "Release")] // 38 s on the Mac, suite of 2026-11-09
    public void Concurrent_cross_process_appends_keep_the_single_global_chain_intact() =>
        RunConcurrentAppendRace("append");

    [Fact]
    [Trait("Category", "Release")] // 35 s on the Mac, suite of 2026-11-09
    public void Concurrent_cross_process_async_appends_keep_the_single_global_chain_intact() =>
        // The same race through the async API (Metatron ADR-0073): three OS processes each doing per-op
        // `await store.AppendAsync(...)` under SQLite's cross-process write lock must STILL produce one
        // contiguous, gap-free chain that verifies — the async per-op append, used the safe way, does not fork.
        RunConcurrentAppendRace("append-async");

    // The shared race: launch three concurrent worker processes appending (synchronously or via AppendAsync,
    // per `mode`) to one encrypted WAL file, then prove every worker committed cleanly and the whole global chain
    // still verifies with the exact total. A forked chain makes a worker die on "Sequence prediction diverged"
    // (non-zero exit) or flips VerifyIntegrity invalid — either way the assertions below fail loudly.
    private static void RunConcurrentAppendRace(string mode)
    {
        var workerDll = WorkerDll.Value;

        using var db = new TempDbPath();
        using var keyDir = new TempDirectory("metatron-xproc-keys-");

        // Pre-create the encrypted database + the shared key files SINGLE-PROCESS before the trio races. Three
        // processes opening a brand-NEW encrypted file simultaneously would race the encrypted-header creation
        // (the losers read a half-written header and die with SQLITE_NOTADB), which would mask the chain-fork
        // race this test targets. Opening the store once here materializes a valid encrypted .db + schema + the
        // metatron-chain / metatron-payload-master key files, with ZERO events — so the workers race APPENDS
        // (the fork condition) from sequence 1 and the total is exactly Writers * EventsPerWriter.
        PreCreateEncryptedDatabase(db.DbFile, keyDir.Path);

        // Launch ALL workers first, THEN wait — so they overlap as much as the OS allows (maximal interleave).
        var labels = new[] { "A", "B", "C" };
        var workers = labels
            .Select(label => StartWorker(workerDll, mode, db.DbFile, keyDir.Path, EventsPerWriter, label))
            .ToList();

        var failures = new List<string>();
        foreach (var (label, process) in labels.Zip(workers))
        {
            using (process)
            {
                var result = RunToExit(process, WorkerBudget, $"worker[{label}]");
                if (result.ExitCode != 0)
                {
                    // A forked chain makes a worker throw the "Sequence prediction diverged" invariant (or the
                    // append fails outright) — surface its stderr so the failure is diagnosable, never a bare code.
                    failures.Add($"worker[{label}] exit={result.ExitCode} stderr={result.Stderr.Trim()}");
                }
            }
        }

        failures.Should().BeEmpty(
            "every concurrent cross-process append must commit cleanly — a forked chain dies on 'Sequence prediction diverged'");

        // Re-open the encrypted store IN-PROCESS with the same shared key and walk the whole chain: the global
        // hash chain must verify and carry exactly every event all three processes appended.
        using var store = OpenStore(db.DbFile, keyDir.Path);
        var report = store.VerifyIntegrity();
        report.IsValid.Should().BeTrue(
            $"the single global chain stayed intact across concurrent cross-process append (failure: {report.Failure ?? "none"})");
        var events = store.ReadFrom(0);
        events.Should().HaveCount(ExpectedTotal, "every event from every concurrent writer landed in the one log");

        // Each worker writes its label as the stream id and its own index as the payload, so every worker's events
        // must be all there, in its own append order.
        string[] expectedPayloads = [.. Enumerable.Range(0, EventsPerWriter).Select(i => $$"""{"i":{{i}}}""")];
        foreach (var label in labels)
        {
            events.Where(e => e.StreamId == label).Select(e => e.Payload).Should().Equal(expectedPayloads,
                $"worker[{label}] committed each of its events exactly once, in its own order");
        }

    }

    // Opens the store once to create the encrypted file, run migrations, and mint the shared key files — then
    // disposes, leaving a valid 0-event encrypted database the worker processes can open without racing creation.
    private static void PreCreateEncryptedDatabase(string dbFile, string keyDir)
    {
        using var store = OpenStore(dbFile, keyDir);
        _ = store.ReadFrom(0); // touch a read so migrations + the encrypted header are fully materialized
    }

    // Opens the encrypted, file-backed, WAL store with the SAME options + shared keys the worker uses, so the
    // page encryption and the keyed chain both resolve. ManualClock + MonotonicIdGenerator suffice here: this
    // store only pre-creates (0 events) and verifies (read-only), so its clock/ids are never the ones under test.
    private static SqliteEventStore OpenStore(string dbFile, string keyDir)
    {
        var options = new SqliteDatabaseOptions
        {
            DataSource = dbFile,
            Password = Password,
            Pooling = false,
            JournalMode = SqliteJournalMode.Wal,
        };
        var keys = new UnprotectedFileKeyProvider(keyDir);
        return new SqliteEventStore(
            new SqliteConnectionFactory(options),
            new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            new MonotonicIdGenerator(),
            chainKeyProvider: keys,
            payloadKeyProvider: keys);
    }

    // Starts a worker process with stdout+stderr redirected (so the parent can capture a diverged-chain message
    // and drain the pipes). Not awaited here — the caller starts the whole trio, then waits, for maximal overlap.
    private static Process StartWorker(string workerDll, string mode, string dbFile, string keyDir, int count, string label)
    {
        var info = new ProcessStartInfo
        {
            FileName = "dotnet",
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        info.ArgumentList.Add(workerDll);
        info.ArgumentList.Add(mode);
        info.ArgumentList.Add(dbFile);
        info.ArgumentList.Add(keyDir);
        info.ArgumentList.Add(count.ToString(CultureInfo.InvariantCulture));
        info.ArgumentList.Add(label);

        return Process.Start(info)
            ?? throw new InvalidOperationException("Failed to start the Metatron.ForkRepro worker process.");
    }

    // Builds the out-of-process worker to a known output and returns its DLL path. Building in the SAME
    // configuration this test assembly was built in keeps the worker's Metatron.Sqlite in step with the code
    // under test. The worker project sits at ../../tests/Metatron.ForkRepro relative to THIS source file
    // (DeterministicSourcePaths is off for the test project, so [CallerFilePath] is the real on-disk path).
    private static string BuildWorker([CallerFilePath] string thisFile = "")
    {
        var testsDir = Path.GetDirectoryName(Path.GetDirectoryName(thisFile))!; // .../tests
        var workerProject = Path.Combine(testsDir, "Metatron.ForkRepro", "Metatron.ForkRepro.csproj");
        File.Exists(workerProject).Should().BeTrue($"the worker project must exist at {workerProject}");

        var configuration = BuildConfiguration();
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("build");
        startInfo.ArgumentList.Add(workerProject);
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(configuration);
        startInfo.ArgumentList.Add("--nologo");
        // Leave NO long-lived build processes behind. By default `dotnet build` starts or reuses MSBuild worker nodes
        // and compiler servers that outlive it. One started by this build can keep the redirected output pipes open
        // after the build exits, so reading the build's output never reaches end of file and the test hangs inside
        // the build. --disable-build-servers (SDK 7+) and -nodeReuse:false plus MSBUILDDISABLENODEREUSE cover the
        // compiler server and the MSBuild nodes.
        startInfo.ArgumentList.Add("--disable-build-servers");
        startInfo.ArgumentList.Add("-nodeReuse:false");
        startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";

        using var build = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start 'dotnet build' for the worker.");
        var result = RunToExit(build, BuildBudget, "'dotnet build' of the worker");
        result.ExitCode.Should().Be(0, $"the worker must build:\n{result.Stdout}\n{result.Stderr}");

        var workerDll = Path.Combine(
            testsDir, "Metatron.ForkRepro", "bin", configuration, "net10.0", "Metatron.ForkRepro.dll");
        File.Exists(workerDll).Should().BeTrue($"the built worker DLL must exist at {workerDll}");
        return workerDll;
    }

    // Waits for a started child process under a hard budget and returns its exit code and output. Both pipes are read
    // CONCURRENTLY: reading one to its end before the other deadlocks as soon as the child fills the other pipe's
    // buffer. On a blown budget the child's whole process tree is killed and the test fails with what it had written.
    private static ProcessResult RunToExit(Process process, TimeSpan budget, string what)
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

            throw new TimeoutException(
                $"{what} did not exit within {budget}; its process tree was killed. stdout: {Drain(stdout)} stderr: {Drain(stderr)}");
        }

        return new ProcessResult(process.ExitCode, Drain(stdout), Drain(stderr));
    }

    // The captured output of one pipe, waiting at most PipeDrainBudget: after the child exits, a descendant that
    // inherited the pipe can hold it open indefinitely, and the test must still finish.
    private static string Drain(Task<string> read) =>
        read.Wait(PipeDrainBudget)
            ? read.Result
            : "<output not captured: the pipe was still held open by another process after the child exited>";

    private readonly record struct ProcessResult(int ExitCode, string Stdout, string Stderr);

    // The build configuration of the running test assembly (Debug/Release), so the worker is built to match —
    // the assembly lives under bin/<configuration>/net10.0, so the parent directory name is the configuration.
    private static string BuildConfiguration()
    {
        var assemblyDir = Path.GetDirectoryName(typeof(CrossProcessChainTests).Assembly.Location)!;
        var configuration = Path.GetFileName(Path.GetDirectoryName(assemblyDir));
        return string.IsNullOrEmpty(configuration) ? "Debug" : configuration;
    }

}
