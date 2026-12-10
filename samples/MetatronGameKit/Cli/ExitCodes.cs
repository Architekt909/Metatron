namespace MetatronGameKit.Cli;

// Process exit codes, kept in one place and shared by every game in the kit:
//   0 success · 1 you-typed-it-wrong · 2 runtime failure · 3 a self-check divergence or an integrity
//   failure (a real problem was found — distinct from the tool itself failing). Code 3 deliberately
//   matches `metatron verify`'s exit code for a chain divergence, so an in-game integrity refusal and the
//   external tool report the same number.
//
// Lifted from DragonSlime's ExitCodes (samples/DragonSlime/Cli/DragonSlimeCli.cs) — see ADR-0080.
internal static class ExitCodes
{
    internal const int Ok = 0;
    internal const int Usage = 1;
    internal const int Failure = 2;
    internal const int Divergence = 3;
}
