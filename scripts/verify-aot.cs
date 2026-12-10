#:project Metatron.Scripts/Metatron.Scripts.csproj
using Metatron.Scripts;

// Proves Metatron works in a NativeAOT binary: publishes tests/Metatron.TrimConsumer with PublishAot (self-contained,
// one native file), fails on any trim or AOT analyzer warning, then runs it. The harness opens an encrypted store,
// appends every kind, replays, verifies the hash chain, reopens to decrypt after a restart, round-trips an unknown
// kind and crypto-shreds a stream. NativeAOT faults (managed code that is not AOT-compatible, or the native SQLite
// library failing to link or load) appear only at publish or run time, never in a normal build. An AOT publish is
// slow, so no check runs this; run it deliberately. It needs a C/C++ toolchain: clang and the zlib headers on Linux,
// the Xcode Command Line Tools on macOS, the Visual Studio "Desktop development with C++" workload on Windows.
const string Usage = """
    usage: verify-aot [rid]
           verify-aot -Rid <rid>
      rid  the runtime to publish for, such as linux-x64 or win-x64 (default: this machine's)
    Exit code: the binary's own; dotnet publish's if the publish failed; 1 for an analyzer warning.
    """;

return await Job.RunAsync("verify-aot", Usage, args, async () =>
{
    var cli = CommandLine.Parse(args, [new OptionSpec("Rid", TakesValue: true, Position: 0)]);
    var exitCode = await TrimConsumerProof.RunAsync(
        "NativeAOT",
        "aot-consumer",
        cli.Value("Rid") ?? TrimConsumerProof.DefaultRuntimeIdentifier,
        ["-p:PublishAot=true"],
        WithVisualStudioLocator,
        OperatingSystem.IsWindows() ? "On Windows, check that the Visual Studio \"Desktop development with C++\" workload is installed." : null);

    if (exitCode == ExitCodes.Success)
    {
        Job.Say("PASS: the NativeAOT consumer ran green (encrypted append -> replay -> VerifyIntegrity -> unknown kind -> crypto-shred; no trim/AOT warnings).");
    }

    return exitCode;
});

// On Windows the native link uses the MSVC toolchain, which the AOT compiler finds through vswhere.exe. vswhere lives
// in the Visual Studio Installer folder, which is on PATH only inside a Developer prompt; from any other shell the
// link fails with a garbled command line. So the publish, and only the publish, gets that folder on its PATH.
// Elsewhere, or without Visual Studio, the command is unchanged and the publish names the missing toolchain itself.
static Command WithVisualStudioLocator(Command publish)
{
    if (!OperatingSystem.IsWindows())
    {
        return publish;
    }

    var installer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Visual Studio", "Installer");
    return File.Exists(Path.Combine(installer, "vswhere.exe"))
        ? publish.WithEnvironment("PATH", installer + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"))
        : publish;
}
