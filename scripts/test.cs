#:project Metatron.Scripts/Metatron.Scripts.csproj
using Metatron.Scripts;

// Runs the fast set over the whole solution: every test except the property and golden suites, the soaks, the
// cross-process suite and the fail-closed test. It is a hand tool for a quick look at everything; the commit hook runs
// only the tests a change can reach (test-affected), and a push runs the full suite (test-full).
const string Usage = """
    usage: test
      Runs the fast tests of the whole solution. It takes no arguments.
    """;

return await Job.RunAsync("test", Usage, args, async () =>
{
    _ = CommandLine.Parse(args, []);
    return await GateSteps.Test(GateSteps.Solution, TestFilters.Fast).RunAsync();
});
