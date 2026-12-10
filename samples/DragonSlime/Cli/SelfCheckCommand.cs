using System.Globalization;
using DragonSlime.Composition;
using DragonSlime.Verification;
using Metatron;
using Metatron.Testing;

namespace DragonSlime.Cli;

/*
  `selfcheck --count N --seed S [--out DIR] [--quiet]` — the runnable verification campaign. For each seed
  it proves three things and is fully headless, deterministic, and offline:

    * P1 fold parity        (in-memory)            — folding the log reproduces the live state
    * P2 seed determinism   (in-memory, byte-wise) — the same seed regenerates the same event stream
    * persistence round-trip (REAL encrypted SQLite store) — the state survives a write+read through the
      encrypted-at-rest file unchanged

  On any divergence it does what the ADR promises: prints the failing seed, dumps that session's NDJSON
  trace to --out (a deterministic repro you can commit as a golden), and surfaces the oracle's
  first-divergence diff. It exits 0 if every seed passes, or 3 (a found bug, not a crash) with the list of
  failing seeds.
*/
internal static class SelfCheckCommand
{
    private const string HeroName = "Auto";

    internal static int Run(CommandLine cmd)
    {
        var count = cmd.IntValue("--count", fallback: 100, min: 1, max: 1_000_000);
        var startSeed = cmd.UInt64Value("--seed", fallback: 1);
        var outDir = cmd.Value("--out");
        var quiet = cmd.HasSwitch("--quiet");

        if (outDir is not null)
            Directory.CreateDirectory(outDir);

        var failures = new List<ulong>();
        var progressEvery = Math.Max(1, count / 20);

        for (var i = 0; i < count; i++)
        {
            var seed = startSeed + (ulong)i;

            // P1 + P2, all in memory (fast).
            var parity = ReplayParity.Check(seed, HeroName);

            // Persistence round-trip through the real encrypted SQLite store.
            var persisted = VerifyPersistence(seed, out var persistenceDiff);

            if (parity.Ok && persisted)
            {
                if (!quiet && i % progressEvery == 0)
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  ok  seed {seed} ({i + 1}/{count})"));
                continue;
            }

            failures.Add(seed);
            Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture, $"DIVERGENCE at seed {seed}:"));
            Console.Error.WriteLine(parity.Diff ?? persistenceDiff ?? "(no diff)");

            if (outDir is not null)
            {
                var tracePath = Path.Combine(outDir, string.Create(CultureInfo.InvariantCulture, $"seed-{seed}.ndjson"));
                File.WriteAllText(tracePath, ReplayOracle.ToTrace(parity.Events));
                Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  trace dumped: {tracePath}"));
            }
        }

        if (failures.Count == 0)
        {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"selfcheck: {count} seeds from {startSeed}: ALL PASSED (P1 fold parity + P2 seed determinism + encrypted-store persistence)."));
            return ExitCodes.Ok;
        }

        Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"selfcheck: {failures.Count}/{count} seeds DIVERGED: {string.Join(", ", failures)}"));
        return ExitCodes.Divergence;
    }

    // Run the session on a throwaway encrypted SQLite database and confirm the state survives the round-trip. Each
    // check gets its own new folder, removed with everything in it (the database and its key folder) afterwards, so no
    // key file outlives the check and two checks running at once never share a folder.
    private static bool VerifyPersistence(ulong seed, out string? diff)
    {
        var dir = Directory.CreateTempSubdirectory("dragonslime-selfcheck-");
        var dbPath = Path.Combine(dir.FullName, string.Create(CultureInfo.InvariantCulture, $"seed-{seed}.db"));

        try
        {
            using var store = StoreComposition.Open(dbPath, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
            return ReplayParity.VerifyPersistence(seed, HeroName, store, store, out diff);
        }
        finally
        {
            // Cleanup never replaces the check's result: an exception thrown from here would.
            try
            {
                StoreComposition.DeleteDatabaseFiles(dbPath);
                dir.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file still held open or mapped for a moment (Windows reports the second as access denied); the
                // folder is in the temp root, which the system cleans. The check's own result stands.
            }
        }
    }
}
