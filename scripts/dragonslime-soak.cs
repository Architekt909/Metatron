#:project Metatron.Scripts/Metatron.Scripts.csproj
using Metatron.Scripts;

// The DragonSlime determinism campaign, for an unattended run: the game's selfcheck (fold parity, seed determinism
// and encrypted-store persistence) over a block of seeds. On a divergence the game exits non-zero, lists the failing
// seeds and writes each one's NDJSON trace, a deterministic repro, under artifacts/dragonslime-soak. The xUnit
// counterpart is the soak job.
const string Usage = """
    usage: dragonslime-soak [count] [startSeed]
           dragonslime-soak [--count N] [--seed S]      (or -Count N -Seed S)
      count      how many seeds to check, at least 1 (default 10000)
      startSeed  the first seed, a non-negative 64-bit number (default 1)
    Exit code: the game's own (0 when every seed passes); 2 for a bad argument.
    """;

return await Job.RunAsync("dragonslime-soak", Usage, args, () => SoakCampaign.RunAsync("DragonSlime", "dragonslime-soak", args));
