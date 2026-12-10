#:project Metatron.Scripts/Metatron.Scripts.csproj
using Metatron.Scripts;

// Rewrites the committed replay-oracle golden fixtures (ADR-0002), and is the only sanctioned way to do so: the oracle
// tests overwrite their fixtures when METATRON_REBASELINE is 1. The variable is set for the test run only, so the
// caller's environment, and any value it already holds, is never touched. Review the fixture diff before committing.
const string Usage = """
    usage: replay-baseline
      Re-records the replay-oracle golden fixtures under tests/Metatron.Tests. Takes no arguments.
    Exit code: dotnet test's own.
    """;

return await Job.RunAsync("replay-baseline", Usage, args, async () =>
{
    CommandLine.Parse(args, []);
    return await Command.Of(
            "dotnet", "test", Repo.PathTo("tests", "Metatron.Tests", "Metatron.Tests.csproj"), "--filter", "FullyQualifiedName~Oracle", "--nologo")
        .WithEnvironment("METATRON_REBASELINE", "1")
        .RunAsync();
});
