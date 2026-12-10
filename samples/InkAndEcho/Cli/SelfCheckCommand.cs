using System.Globalization;
using InkAndEcho.Verification;
using Metatron.Testing;
using MetatronGameKit.Cli;
using MetatronGameKit.Composition;
using MetatronGameKit.Verification;

namespace InkAndEcho.Cli;

/*
  `selfcheck --count N --seed S [--out DIR]` — the headless proof that the game is correct AND deterministic on
  every seed. Per seed it runs replay parity (P1 fold-exact + P2 seed-deterministic) on the in-memory log and
  then a round-trip against a REAL encrypted SQLite store (drive → dispose → reopen → fold), which must match
  byte-for-byte after the tombstone transform. Any divergence is the failing seed + (with --out) an NDJSON
  repro, and exit code 3 — a real bug found, distinct from the tool failing.
*/
internal static class SelfCheckCommand
{
    // The scribe name every selfcheck run writes into run.started. Fixed, because the run must be a pure function
    // of the seed.
    private const string CanonicalScribeName = "Auto";

    internal static int Run(CommandLine cmd)
    {
        var count = cmd.IntValue("--count", fallback: 100, min: 1, max: 1_000_000);
        var startSeed = cmd.UInt64Value("--seed", fallback: 1);
        var outDir = cmd.Value("--out");

        // The selfcheck is a verification tool, so it mints throwaway keys rather than touching the machine's OS
        // keystore; revocable, because a seed's run can shred a chapter.
        var keys = HeadlessKeystore.Revocable();
        var workRoot = Directory.CreateTempSubdirectory("inkandecho-selfcheck-").FullName;
        try
        {
            return SeedCampaign.Run(
                startSeed,
                count,
                check: seed =>
                {
                    var parity = ReplayParity.Check(seed, CanonicalScribeName);
                    if (!parity.Ok)
                        return parity.Diff;
                    var db = Path.Combine(workRoot, string.Create(CultureInfo.InvariantCulture, $"seed-{seed}.db"));
                    return ReplayParity.CheckAgainstStore(seed, CanonicalScribeName, keys, db);
                },
                onFailure: (seed, _) =>
                {
                    if (outDir is not null)
                        DumpTrace(seed, outDir);
                },
                Console.Out);
        }
        finally
        {
            TryDelete(workRoot);
        }
    }

    // The failing seed's run as the library's NDJSON trace — the format the usage text promises and the committed
    // goldens use, so the file can be diffed against them or read back with ReplayOracle.FromTrace.
    private static void DumpTrace(ulong seed, string outDir)
    {
        Directory.CreateDirectory(outDir);
        var (events, _, _) = ReplayParity.CanonicalRun(seed, CanonicalScribeName);
        var path = Path.Combine(outDir, string.Create(CultureInfo.InvariantCulture, $"seed-{seed}.ndjson"));
        File.WriteAllText(path, ReplayOracle.ToTrace(events));
        Console.Error.WriteLine($"  repro trace dumped: {path}");
    }

    // Best-effort removal of the temporary work folder: a file something still holds must not turn a verification
    // verdict into a tool failure, so a refusal leaves the folder behind in the temp directory.
    private static void TryDelete(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
