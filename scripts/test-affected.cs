#:project Metatron.Scripts/Metatron.Scripts.csproj
using Metatron.Scripts;

// Runs the fast tests of only the test projects the staged change can reach (or, with nothing staged, the unstaged
// change). A deleted or renamed file counts, and a change to a shared build input runs the whole fast set. It says which
// of its outcomes it took, because a silent skip looks exactly like a silent pass.
const string Usage = """
    usage: test-affected
      Runs the fast tests of the test projects the staged change can reach. It takes no arguments.
      A change to a shared build input (a Directory.Build.props, .editorconfig, the solution, nuget.config,
      global.json) runs the whole fast set; a change no test project observes (docs, hooks) runs none.
    """;

return await Job.RunAsync("test-affected", Usage, args, async () =>
{
    _ = CommandLine.Parse(args, []);
    return await AffectedTests.RunAsync(noBuild: false);
});
