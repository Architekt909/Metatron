#:project Metatron.Scripts/Metatron.Scripts.csproj
using Metatron.Scripts;

// Mutation testing with Stryker.NET, the repository's pinned local tool: it plants small bugs ("mutants") in the code
// and counts how many the tests catch, which shows whether the tests have teeth. It is slow and runs on demand only.
//
// Two runs, in order, each writing its reports under tests/Metatron.Tests/StrykerOutput/<core|sqlite>/:
//   1. the pure core, src/Metatron (stryker-config.json). Its break threshold is 85, so the job fails when the core's
//      score drops below 85%.
//   2. the SQLite adapter's core guarantees (stryker-config-sqlite.json): the append path, the integrity walk, the
//      rolling re-chain, payload keys and encoding, payload crypto and key material. It only measures (break=0).
// The adapter run happens even when the core run fails, so one run yields both reports; the core's result decides
// the exit code first. One gap no exit code shows: a mutate glob that matches nothing (a guarantee file renamed) is a
// zero-mutant run, which Stryker reports as success with no score, so a rename updates stryker-config-sqlite.json too.
const string Usage = """
    usage: mutation
      Restores the pinned Stryker tool, then mutates the core and the SQLite adapter. Takes no arguments.
    Exit code: the core run's when it failed, otherwise the adapter run's; dotnet tool restore's if the restore failed.
    """;

return await Job.RunAsync("mutation", Usage, args, async () =>
{
    CommandLine.Parse(args, []);

    var restore = await Command.Of("dotnet", "tool", "restore").In(Repo.Root).RunAsync();
    if (restore != ExitCodes.Success)
    {
        throw new ScriptFailedException("dotnet tool restore failed, so the pinned Stryker tool is not available; see its output above.", restore);
    }

    // Stryker runs from the test project's folder, where it finds both configuration files.
    var stryker = Command.Of("dotnet", "stryker").In(Repo.PathTo("tests", "Metatron.Tests"));
    var core = await stryker.With("--config-file", "stryker-config.json", "--output", "StrykerOutput/core").RunAsync();
    if (core != ExitCodes.Success)
    {
        Job.Warn($"the core mutation run failed (exit {core}); running the adapter anyway so both reports exist.");
    }

    var adapter = await stryker.With("--config-file", "stryker-config-sqlite.json", "--output", "StrykerOutput/sqlite").RunAsync();
    if (core != ExitCodes.Success)
    {
        Job.Warn($"the core mutation run failed (exit {core}).");
        return core;
    }

    if (adapter != ExitCodes.Success)
    {
        Job.Warn($"the SQLite adapter mutation run failed (exit {adapter}).");
    }

    return adapter;
});
