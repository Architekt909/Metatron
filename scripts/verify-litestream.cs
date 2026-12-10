#:project Metatron.Scripts/Metatron.Scripts.csproj
using Metatron.Scripts;

// The Litestream interop check of ADR-0020: append under load, let Litestream replicate to a local file replica,
// restore, then VerifyIntegrity and replay-to-head on the restored database. It needs the external litestream binary
// (officially supported on Linux and macOS), so no check runs it; run it on a machine that has Litestream. The recipe
// and the record of verified versions are in docs/backup-litestream.md.
const string Usage = """
    usage: verify-litestream [path]
           verify-litestream -LitestreamPath <path>
      path  the litestream binary (default: litestream, found on PATH)
    Exit code: dotnet test's own; 127 when litestream cannot be started.
    """;

return await Job.RunAsync("verify-litestream", Usage, args, async () =>
{
    var cli = CommandLine.Parse(args, [new OptionSpec("LitestreamPath", TakesValue: true, Position: 0)]);
    var litestream = cli.Value("LitestreamPath") ?? "litestream";

    // A path with a folder in it is made absolute, because the tests run it from their own output folder; a bare name
    // is left for the operating system to find on PATH.
    if (litestream.IndexOfAny(['/', '\\']) >= 0)
    {
        litestream = Path.GetFullPath(litestream);
    }

    CommandResult version;
    try
    {
        version = await Command.Of(litestream, "version").CaptureAsync();
    }
    catch (ScriptFailedException missing) when (missing.ExitCode == ExitCodes.ToolMissing)
    {
        throw new ScriptFailedException(
            $"litestream not found at '{litestream}'. Install it (https://litestream.io, tested line v0.5.x) or pass its path.",
            ExitCodes.ToolMissing);
    }

    var versionText = (version.StandardOutput + version.StandardError).Trim();
    if (!version.Succeeded)
    {
        throw new ScriptFailedException($"'{litestream} version' failed (exit {version.ExitCode}): {versionText}", version.ExitCode);
    }

    Job.Say($"verifying Metatron + Litestream interop (litestream {versionText})");
    var result = await Command.Of(
            "dotnet", "test", Repo.PathTo("tests", "Metatron.Tests", "Metatron.Tests.csproj"),
            "--filter", "FullyQualifiedName~LitestreamInterop", "-c", "Release", "--nologo", "--logger", "console;verbosity=detailed")
        .WithEnvironment("METATRON_LITESTREAM", "1")
        .WithEnvironment("METATRON_LITESTREAM_BIN", litestream)
        .RunAsync();

    if (result == ExitCodes.Success)
    {
        Job.Say($"PASS: replicate -> restore -> VerifyIntegrity + replay-to-head all green (litestream {versionText}).");
        Job.Say("Record this run (date, OS, litestream version) in docs/backup-litestream.md.");
    }

    return result;
});
