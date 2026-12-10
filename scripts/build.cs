#:project Metatron.Scripts/Metatron.Scripts.csproj
using Metatron.Scripts;

// Builds the whole solution. In the strict projects (all of them but the trim harness) a warning is an error, which
// the repository's Directory.Build.props arranges, so no flag is needed here.
const string Usage = """
    usage: build
      Builds Metatron.slnx. It takes no arguments.
    """;

return await Job.RunAsync("build", Usage, args, async () =>
{
    _ = CommandLine.Parse(args, []);
    return await GateSteps.BuildSolution().RunAsync();
});
