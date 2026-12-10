#:project Metatron.Scripts/Metatron.Scripts.csproj
using Metatron.Scripts;

// The commit hook's gate, kept fast so committing stays cheap: format verify, the build, a compile of the script jobs
// the commit touches, then only the tests the staged change can reach. It never runs the full suite; that runs once,
// before a push. It only verifies the formatting, so it never rewrites or re-stages a file behind the author's back.
const string Usage = """
    usage: pre-commit
      Runs what the pre-commit hook runs: format verify, build, compile the script jobs the staged change touches,
      then the fast tests of the test projects it can reach. It takes no arguments.
    """;

return await Job.RunAsync("pre-commit", Usage, args, async () =>
{
    _ = CommandLine.Parse(args, []);
    var changes = await ChangedPaths.ReadAsync(Command.Of("git", "-C", Repo.Root));

    // This job is excluded from its own compile step: the dotnet run that started it compiled it from the same source.
    var jobs = ScriptJobs.ToCompile(changes.Paths, ScriptJobs.All(Repo.PathTo("scripts")), except: "scripts/pre-commit.cs");
    var compileJobs = new GateStep(
        "compile the script jobs the change touches",
        "Fix the errors above. The scripts are built with the strict settings, so warnings are errors.",
        async () =>
        {
            if (jobs.Count == 0)
            {
                Job.Say("no script job is touched.");
                return ExitCodes.Success;
            }

            var output = Path.Combine(Path.GetTempPath(), $"metatron-script-jobs-{Guid.NewGuid():N}");
            try
            {
                foreach (var job in jobs)
                {
                    var exitCode = await GateSteps.BuildScriptJob(job, Path.Combine(output, Path.GetFileNameWithoutExtension(job))).RunAsync();
                    if (exitCode != ExitCodes.Success)
                    {
                        return exitCode;
                    }
                }

                return ExitCodes.Success;
            }
            finally
            {
                if (Directory.Exists(output))
                {
                    Directory.Delete(output, recursive: true);
                }
            }
        });

    // The build step has just built every project in the solution, test projects included, so the tests run on it.
    var affectedTests = new GateStep(
        "the tests the change can reach",
        "Fix the failing tests above.",
        () => AffectedTests.RunAsync(changes, noBuild: true));

    return await GateSequence.RunAsync([GateSequence.FormatVerify, GateSequence.Build, compileJobs, affectedTests]);
});
