#:project Metatron.Scripts/Metatron.Scripts.csproj
using Metatron.Scripts;

// Builds Metatron.Tool from this checkout and installs the read-only `metatron` inspector as a global dotnet tool.
//
// The package is packed into a fresh private temporary folder, which is removed afterwards whatever happens, and the
// install runs outside the repository from that folder, with a NuGet configuration naming it as the only source. A
// sole local source means no other feed can supply a package with the same id and version, and no nuget.config in a
// folder above that pins where packages come from (a package source mapping, a guard against dependency confusion)
// can refuse the local folder.
//
// An installed Metatron.Tool is replaced, and the job says which version it replaces first. It is uninstalled and
// installed again rather than updated, because a build from source usually carries the same version number as the
// tool already installed, and both `dotnet tool update` and `dotnet tool install` leave an installed version alone
// when the numbers match (they report it as already installed).
const string Usage = """
    usage: install-tool
      Packs src/Metatron.Tool and installs it as the global tool 'metatron', replacing any installed
      Metatron.Tool (the version being replaced is named first). Takes no arguments.
    Exit code: the failing dotnet command's own; 0 when the tool is installed.
    """;

const string PackageId = "Metatron.Tool";

return await Job.RunAsync("install-tool", Usage, args, async () =>
{
    CommandLine.Parse(args, []);
    Interruption.SurviveFirstCtrlC();

    using var workspace = TemporaryFolder.Create("metatron-install-tool-");
    var packages = Path.Combine(workspace.Path, "packages");

    Job.Say($"packing {PackageId} from this checkout");
    await RunStepAsync(Command.Of("dotnet", "pack", Repo.PathTo("src", PackageId, PackageId + ".csproj"), "-c", "Release", "-o", packages, "--nologo"), "dotnet pack");

    var packed = Directory.EnumerateFiles(packages, "*.nupkg")
        .Select(path => ToolInstall.PackedVersion(Path.GetFileName(path), PackageId))
        .OfType<string>()
        .ToList();
    if (packed.Count != 1)
    {
        throw new ScriptFailedException($"expected exactly one {PackageId} package from dotnet pack in {packages}, found {packed.Count}.");
    }

    var version = packed[0];
    var config = Path.Combine(workspace.Path, "nuget.config");
    await File.WriteAllTextAsync(config, ToolInstall.LocalOnlyNuGetConfig(packages));

    Interruption.ThrowIfRequested();
    var list = await Command.Of("dotnet", "tool", "list", "--global").In(workspace.Path).CaptureAsync();
    if (!list.Succeeded)
    {
        throw new ScriptFailedException($"dotnet tool list --global failed (exit {list.ExitCode}): {list.StandardError.Trim()}", list.ExitCode);
    }

    var installed = ToolInstall.InstalledVersion(list.StandardOutput, PackageId);
    if (installed is not null)
    {
        Job.Say($"replacing the installed {PackageId} {installed} with {version} built from this checkout");
        await RunStepAsync(Command.Of("dotnet", "tool", "uninstall", "--global", PackageId).In(workspace.Path), "dotnet tool uninstall");
    }

    Job.Say($"installing {PackageId} {version} as the global tool 'metatron'");
    var install = Command.Of("dotnet", "tool", "install", "--global", PackageId, "--version", version, "--configfile", config).In(workspace.Path);
    var failureNote = installed is null
        ? string.Empty
        : $" {PackageId} {installed} was uninstalled first; run this job again, or reinstall that version from its feed.";
    await RunStepAsync(install, "dotnet tool install", failureNote);

    // Global tools live under DOTNET_CLI_HOME when it is set, and under the user's profile otherwise.
    var home = Environment.GetEnvironmentVariable("DOTNET_CLI_HOME") is { Length: > 0 } cliHome
        ? cliHome
        : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    var tools = Path.Combine(home, ".dotnet", "tools");
    Job.Say($"done. If 'metatron' is not found, add the global tools folder ({tools}) to PATH:");
    Job.Say("  sh:          export PATH=\"$PATH:$HOME/.dotnet/tools\"   (add it to ~/.bashrc or ~/.profile to keep it)");
    Job.Say("  PowerShell:  $env:PATH += [IO.Path]::PathSeparator + \"$HOME/.dotnet/tools\"   (add it to your profile to keep it)");
    Job.Say("Then run: metatron --help");
    return ExitCodes.Success;
});

// Runs one step with the console and stops the job with the step's own exit code when it fails.
static async Task RunStepAsync(Command step, string name, string failureNote = "")
{
    Interruption.ThrowIfRequested();
    var exitCode = await step.RunAsync();

    // A step stopped by Ctrl+C is reported as the interruption it was, not as a failure of the step.
    Interruption.ThrowIfRequested();
    if (exitCode != ExitCodes.Success)
    {
        throw new ScriptFailedException($"{name} failed (exit {exitCode}); see its output above.{failureNote}", exitCode);
    }
}
