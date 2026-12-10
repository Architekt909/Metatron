using InkAndEcho.Verification;
using Metatron.Testing;

namespace InkAndEcho.Tests;

/*
  Cross-platform determinism witnesses (ADR-0080 tier 4). Three seeds are pinned as committed golden NDJSON
  traces + end-state snapshots. Because a whole campaign is a pure function of the seed (SplitMix64 + a frozen
  clock + monotonic ids + source-generated camelCase JSON with a stable field order), these files are
  BYTE-IDENTICAL on Windows, macOS, and Linux. TraceMask.None masks nothing — the strongest possible claim.

  The three are chosen for coverage-per-byte: seed 8 is a tiny CAUGHT run (81 events — small enough to read
  end to end); seed 1 is a longer CAUGHT run; seed 6 is a full six-chapter run, caught on the last page, that
  crosses the Rebinding (v1 -> v2 moves) AND shreds chapter 1 (so its streams read as tombstones and the Echo, which
  was replaying them, goes lost) — the one comprehensive witness. The live-snare / held-paradox-cursor path — which
  no auto seed reaches — is pinned separately in ParadoxCursorTests. Re-baseline deliberately with
  METATRON_REBASELINE=1.
*/
public sealed class DeterminismWitnessTests
{
    [Theory]
    [InlineData(8UL)]
    [InlineData(1UL)]
    [InlineData(6UL)]
    public void Canonical_trace_and_end_state_are_byte_stable(ulong seed)
    {
        var (events, state, terminated) = ReplayParity.CanonicalRun(seed, "Scribe");
        terminated.Should().BeTrue("a pinned seed must reach a deterministic terminal state");

        // Pinned POST tombstone-transform: a shredded chapter's payloads read as the shred marker, byte-for-byte
        // what a real encrypted store returns after ShredStreamKey (the in-memory log has no crypto, so the
        // transform closes that one gap — see ReplayParity). A run with no shred is a no-op transform.
        var pinned = ReplayParity.TombstoneTransform(events);

        ReplayOracle.VerifyTrace($"inkandecho-seed-{seed}.ndjson", pinned, TraceMask.None);
        GoldenFile.VerifyText($"inkandecho-seed-{seed}-state.txt", state.StateSnapshot());
    }
}
