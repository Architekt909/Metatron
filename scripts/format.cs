#:project Metatron.Scripts/Metatron.Scripts.csproj
using Metatron.Scripts;

// Formats every project in the solution and every script job (scripts/*.cs, which no project holds), or with --verify
// only checks that nothing would change (the commit hook and check use that form). An argument it does not know is refused, so a mistyped "check" never rewrites files.
const string Usage = """
    usage: format [--verify]
      (no option)  rewrite the solution's files into the repository's format
      --verify     change nothing; exit non-zero if any file is not formatted
    """;

return await Job.RunAsync("format", Usage, args, async () =>
{
    var cli = CommandLine.Parse(args, [new OptionSpec("verify")]);
    var verify = cli.Has("verify");
    var exitCode = await GateSteps.FormatAllAsync(verifyOnly: verify);

    // dotnet format says nothing when there is nothing to do, which reads as if nothing ran; say the outcome.
    if (exitCode == ExitCodes.Success)
    {
        Job.Say(verify ? "every file is formatted." : "done: the solution and the script jobs are formatted.");
    }

    return exitCode;
});
