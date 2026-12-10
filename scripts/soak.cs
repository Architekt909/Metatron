#:project Metatron.Scripts/Metatron.Scripts.csproj
using Metatron.Scripts;

// The at-scale endurance soak: only the tests marked [Trait("Category","Stress")] (many concurrent writers and
// readers, large event counts, sustained load). They are too slow for the commit and push checks, so they run on
// demand. Their threads are joined before any assertion, so a failure is a real defect, never timing noise.
const string Usage = """
    usage: soak
      Runs every Category=Stress test in the solution. Takes no arguments.
    Exit code: dotnet test's own.
    """;

return await Job.RunAsync("soak", Usage, args, async () =>
{
    CommandLine.Parse(args, []);
    return await Command.Of("dotnet", "test", Repo.PathTo("Metatron.slnx"), "--filter", "Category=Stress", "--nologo").RunAsync();
});
