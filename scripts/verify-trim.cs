#:project Metatron.Scripts/Metatron.Scripts.csproj
using Metatron.Scripts;

// Proves Metatron works in a trimmed single-file binary, the shape a consumer such as a single-file CLI ships:
// publishes tests/Metatron.TrimConsumer trimmed (full mode) and single-file, fails on any trim or AOT analyzer
// warning, then runs it. A self-contained trimmed publish is slow, so no check runs this; run it deliberately.
// The consumer pattern it proves is described in docs/specs/metatron-adoption-surface.md ("Trim / AOT safety").
const string Usage = """
    usage: verify-trim [rid]
           verify-trim -Rid <rid>
      rid  the runtime to publish for, such as linux-x64 or win-x64 (default: this machine's)
    Exit code: the binary's own; dotnet publish's if the publish failed; 1 for an analyzer warning.
    """;

return await Job.RunAsync("verify-trim", Usage, args, async () =>
{
    var cli = CommandLine.Parse(args, [new OptionSpec("Rid", TakesValue: true, Position: 0)]);
    var exitCode = await TrimConsumerProof.RunAsync(
        "trimmed single-file",
        "trim-consumer",
        cli.Value("Rid") ?? TrimConsumerProof.DefaultRuntimeIdentifier,
        ["--self-contained", "-p:PublishTrimmed=true", "-p:TrimMode=full", "-p:PublishSingleFile=true"]);

    if (exitCode == ExitCodes.Success)
    {
        Job.Say("PASS: the trimmed single-file consumer ran green (append -> replay -> VerifyIntegrity on encrypted SQLite; no trim warnings).");
    }

    return exitCode;
});
