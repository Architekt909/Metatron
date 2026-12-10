using DragonSlime.Verification;
using Metatron.Testing;

namespace DragonSlime.Tests;

/*
  Cross-platform determinism witnesses. A fixed handful of seeds are pinned as committed golden NDJSON traces
  + end-state snapshots; because the session is a pure function of the seed (SplitMix64 + a frozen clock +
  monotonic ids + source-generated JSON with a stable field order), these files are BYTE-IDENTICAL on
  Windows, macOS, and Linux. TraceMask.None means we mask nothing — the strongest possible claim. Re-baseline
  deliberately with METATRON_REBASELINE=1.
*/
public sealed class DeterminismWitnessTests
{
    [Theory]
    [InlineData(1UL)]
    [InlineData(7UL)]
    [InlineData(42UL)]
    public void Canonical_trace_and_end_state_are_byte_stable(ulong seed)
    {
        var (events, state) = ReplayParity.CanonicalSession(seed, "Auto");

        ReplayOracle.VerifyTrace($"dragonslime-seed-{seed}.ndjson", events, TraceMask.None);
        GoldenFile.VerifyText($"dragonslime-seed-{seed}-state.txt", state.StateSnapshot());
    }
}
