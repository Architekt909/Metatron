#:project Metatron.Scripts/Metatron.Scripts.csproj
using Metatron.Scripts;

// Runs the full test suite (unit, property, SQLite integration, architecture, cross-process and the golden replay
// oracle). check runs the same code as its last step.
//
// It leaves out the soaks (Category=Stress; run scripts/soak.sh), the fail-closed key-store test
// (Category=FailClosed), which must run in a process of its own, and the tests measured too slow for an everyday run
// (Category=Release); CONTRIBUTING.md says how to run all three.
const string Usage = """
    usage: test-full [--windows-only]
      (no option)     run the full suite
      --windows-only  run only the tests tagged [Trait("Platform", "Windows")], in every test project that has
                      them. Windows only: elsewhere those tests pass without checking anything, so it refuses (exit 2).

    Exit codes: 0 passed; the test run's own code when it failed; 2 for a bad argument.
    """;

return await Job.RunAsync("test-full", Usage, args, async () =>
{
    var cli = CommandLine.Parse(args, [new OptionSpec("windows-only")]);
    return cli.Has("windows-only")
        ? await FullSuite.RunWindowsOnlyAsync()
        : await FullSuite.RunAsync();
});
