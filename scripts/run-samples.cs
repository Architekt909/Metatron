#:project Metatron.Scripts/Metatron.Scripts.csproj
using Metatron.Scripts;

// Runs every numbered tour sample (samples/NN-*) and the Quickstart, and fails if any of them exits non-zero. Each
// sample checks its own claim and exits non-zero when it does not hold, so this is the tour's runtime smoke check:
// documented usage cannot rot unnoticed. It runs on demand; the solution build already compiles every sample on every
// commit. The two games have their own test projects and are not run here.
//
// Every sample runs inside one fresh temporary folder, which is removed afterwards whatever happens: anything a
// sample writes lands there. The Quickstart in particular leaves its database, key folder and trace on disk for the
// inspector, so it is given a database path inside that folder.
const string Usage = """
    usage: run-samples
      Runs samples/NN-* in order, then samples/Quickstart, each in Release. Takes no arguments.
    Exit code: 0 when every sample passes, 1 when any fails (all of them are still run).
    """;

return await Job.RunAsync("run-samples", Usage, args, async () =>
{
    CommandLine.Parse(args, []);
    Interruption.SurviveFirstCtrlC();

    var samplesFolder = Repo.PathTo("samples");
    if (!Directory.Exists(samplesFolder))
    {
        throw new ScriptFailedException($"there is no samples folder at {samplesFolder}.");
    }

    var tour = Directory.EnumerateDirectories(samplesFolder)
        .Where(path => IsTourSample(Path.GetFileName(path)))
        .Order(StringComparer.Ordinal)
        .ToList();
    if (tour.Count == 0)
    {
        throw new ScriptFailedException($"found no numbered samples (NN-name folders) in {samplesFolder}.");
    }

    var failed = new List<string>();
    using var workspace = TemporaryFolder.Create("metatron-run-samples-");
    foreach (var sample in tour)
    {
        if (!await PassesAsync(sample, workspace.Path))
        {
            failed.Add(Path.GetFileName(sample));
        }
    }

    if (!await PassesAsync(Path.Combine(samplesFolder, "Quickstart"), workspace.Path, Path.Combine(workspace.Path, "metatron-quickstart.db")))
    {
        failed.Add("Quickstart");
    }

    var total = tour.Count + 1;
    if (failed.Count > 0)
    {
        Job.Warn($"{failed.Count} of {total} sample(s) failed: {string.Join(", ", failed)}");
        return ExitCodes.Failure;
    }

    Job.Say($"all {total} sample(s) passed.");

    // The Quickstart printed an inspect command for its database, but that database lives in the temporary folder
    // this job removes when it ends, so say where to get one that stays.
    Job.Say("The Quickstart ran in a temporary folder that is removed when this job ends, so the inspect command it printed will not work. " +
        "To keep a database to inspect, run it yourself: dotnet run --project samples/Quickstart");
    return ExitCodes.Success;
});

// A tour sample's folder starts with its two-digit place in the tour and a dash, such as 01-append-read.
static bool IsTourSample(string folderName) =>
    folderName.Length > 3 && char.IsAsciiDigit(folderName[0]) && char.IsAsciiDigit(folderName[1]) && folderName[2] == '-';

// Runs one sample from workingDirectory and says whether it passed.
static async Task<bool> PassesAsync(string folder, string workingDirectory, params string[] sampleArguments)
{
    Interruption.ThrowIfRequested();
    var name = Path.GetFileName(folder);
    Console.WriteLine($"=== sample: {name} ===");
    if (!Directory.Exists(folder))
    {
        Job.Warn($"{name}: there is no sample folder at {folder}.");
        return false;
    }

    var exitCode = await Command.Of("dotnet", "run", "--project", folder, "-c", "Release", "--")
        .With(sampleArguments)
        .In(workingDirectory)
        .RunAsync();
    Interruption.ThrowIfRequested();
    if (exitCode != ExitCodes.Success)
    {
        Job.Warn($"{name} failed (exit {exitCode}).");
    }

    return exitCode == ExitCodes.Success;
}
