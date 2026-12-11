#:project Metatron.Scripts/Metatron.Scripts.csproj
using Metatron.Scripts;

// Builds the API reference site of the four packages from their XML documentation with DocFX, the pinned local tool
// in .config/dotnet-tools.json, configured by docs/api/docfx.json (ADR-0131). DocFX runs with --warningsAsErrors, so a
// broken cross-reference fails the job. The metadata folder and the site are deleted first: a type removed from the
// source must not survive in the site from an earlier run.
const string Usage = """
    usage: build-docs
      Restores the pinned docfx tool, generates the API metadata of the four packages from their XML docs, and
      builds the site into artifacts/api-docs/site with no file that names the build folder. Publish only a site
      built from the public release tag (ADR-0131). Any docfx warning, such as a broken cross-reference, fails the
      run. Takes no arguments.
    Exit code: 0 when the site is built; dotnet tool restore's own if the restore failed; 1 for a docfx warning or error.
    """;

return await Job.RunAsync("build-docs", Usage, args, async () =>
{
    CommandLine.Parse(args, []);
    Interruption.SurviveFirstCtrlC();

    var config = Repo.PathTo("docs", "api", "docfx.json");
    var metadata = Repo.PathTo("docs", "api", "api");
    var site = Repo.PathTo("artifacts", "api-docs", "site");
    if (!File.Exists(config))
    {
        throw new ScriptFailedException($"the DocFX configuration {config} is missing; restore it from git (git checkout -- docs/api/docfx.json).");
    }

    Job.Say("restoring the pinned docfx tool (.config/dotnet-tools.json)");
    var restoreExit = await Command.Of("dotnet", "tool", "restore").In(Repo.Root).RunAsync();
    Interruption.ThrowIfRequested();
    if (restoreExit != ExitCodes.Success)
    {
        throw new ScriptFailedException(
            $"dotnet tool restore failed (exit {restoreExit}); see its output above. It needs nuget.org: check the network and the NuGet sources, then run this job again.",
            restoreExit);
    }

    DeleteFolder(metadata);
    DeleteFolder(site);

    Job.Say("building the API site with docfx (warnings are errors)");
    var docfx = await Command.Of("dotnet", "tool", "run", "docfx", "--", config, "--warningsAsErrors").In(Repo.Root).TeeAsync();
    Interruption.ThrowIfRequested();

    var findings = docfx.StandardOutput
        .Split('\n')
        .Select(line => line.TrimEnd('\r'))
        .Where(IsFinding)
        .Distinct(StringComparer.Ordinal)
        .ToList();
    if (docfx.ExitCode != ExitCodes.Success || findings.Count > 0)
    {
        if (findings.Count == 0)
        {
            throw new ScriptFailedException($"docfx failed (exit {docfx.ExitCode}); see its output above.");
        }

        var crefHint = findings.Any(f => f.Contains("InvalidCref", StringComparison.Ordinal))
            ? " An InvalidCref is a <see cref> or <seealso cref> that resolves to nothing: fix the XML doc comment of the member it names."
            : string.Empty;
        throw new ScriptFailedException(
            $"docfx failed (exit {docfx.ExitCode}) with {findings.Count} finding(s); warnings count as errors here:" +
            $"{Environment.NewLine}  {string.Join(Environment.NewLine + "  ", findings)}{Environment.NewLine}" +
            $"Fix each one where it points, then run this job again.{crefHint}");
    }

    var index = Path.Combine(site, "index.html");
    if (!File.Exists(index))
    {
        throw new ScriptFailedException($"docfx reported success but wrote no {index}; check the build.output setting in {config}.");
    }

    // The site is what GitHub Pages serves. DocFX's manifest.json is a build record the site never serves, and it
    // names the absolute folder the site was built from; .nojekyll stops Pages from running Jekyll over the files.
    File.Delete(Path.Combine(site, "manifest.json"));
    await File.WriteAllTextAsync(Path.Combine(site, ".nojekyll"), string.Empty);

    var fileCount = Directory.EnumerateFiles(site, "*", SearchOption.AllDirectories).Count();
    Job.Say($"done: the site is in {site} ({fileCount} files). Browse it with: dotnet docfx serve \"{site}\" (opening index.html as a file loses the menu and search)");
    return ExitCodes.Success;
});

static void DeleteFolder(string path)
{
    try
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        throw new ScriptFailedException($"could not delete the earlier output {path}: {exception.Message} Close whatever holds a file there (a browser or a docfx serve) and run this job again.");
    }
}

// docfx prints each finding as "<file>: warning <Code>: <text>" or "warning: <Code>: <text>", and the same with "error".
// Its closing tally ("    1 warning(s)") and verdict ("Build succeeded with warning.") match neither form.
static bool IsFinding(string line) =>
    line.StartsWith("warning", StringComparison.Ordinal) || line.StartsWith("error", StringComparison.Ordinal)
    || line.Contains(": warning", StringComparison.Ordinal) || line.Contains(": error", StringComparison.Ordinal);
