using System.Text;
using DragonSlime.Composition;
using DragonSlime.Engine;
using DragonSlime.Projection;
using Metatron;
using Metatron.Testing;

namespace DragonSlime.Verification;

/*
  ReplayParity — the self-verification harness. This is the point of the whole sample: because a session is
  a pure function of its seed, we can mechanically check that the event log behaves. Two properties:

    P1 — Fold parity. Fold the logged events with a fresh projection; the result must equal the state the
         engine accumulated live. `Check` runs it over an in-memory log, so it catches projection/fold bugs and
         the in-memory round-trip (serialization, ordering); `VerifyPersistence` below runs the same check
         over the real encrypted SQLite store, which is what proves that path too.

    P2 — Seed determinism (the primary oracle). Replay from the seed alone — re-run the auto-player + seeded
         RNG into a fresh store — and the event stream must be byte-identical to the first run. Every seed
         has exactly one canonical event stream; any deviation is a real bug.

  When something diverges, Metatron's own oracle localizes it: ReplayOracle.AssertEquivalent prints the
  first differing event (index + each differing field), and the NDJSON trace is a deterministic repro you
  can commit as a regression golden. We dogfood the kernel to debug the sample.
*/
internal sealed record ParityResult(
    ulong Seed,
    bool FoldParity,
    bool SeedDeterminism,
    string? Diff,
    IReadOnlyList<EventEnvelope> Events,
    GameProjection State)
{
    internal bool Ok => FoldParity && SeedDeterminism;
}

internal static class ReplayParity
{
    // Drive one full deterministic session into the given writer and return the live (folded) end-state.
    // Works against any IEventWriter — an in-memory log (fast) or the real encrypted SQLite store.
    internal static GameProjection RunSession(ulong seed, string heroName, string sessionId, IEventWriter writer)
    {
        var state = new GameProjection();
        var engine = new GameEngine(writer, state, new DeterministicRng(seed), sessionId, seed, heroName);
        // The policy RNG is a separate stream (seed XOR salt) so decisions don't perturb outcome rolls.
        var autoPlayer = new AutoPlayer(new DeterministicRng(seed ^ GameConstants.PolicySeedSalt));

        engine.Start();
        while (!engine.IsOver)
            engine.PlayTurn(autoPlayer.Decide(state));

        return state;
    }

    // The canonical session for a seed: run it on a fresh in-memory log with the deterministic profile.
    // Returns the events and the live end-state.
    #region scenario-in-memory-session
    internal static (IReadOnlyList<EventEnvelope> Events, GameProjection State) CanonicalSession(ulong seed, string heroName)
    {
        var log = new InMemoryEventLog(DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        var state = RunSession(seed, heroName, DeterministicProfile.SessionId(seed), log);
        return (log.ReadFrom(0), state);
    }
    #endregion

    // The full in-memory P1 + P2 check for one seed. Fast, deterministic, offline — the workhorse for the
    // property tier, the soak campaign, and the bulk of `selfcheck`.
    internal static ParityResult Check(ulong seed, string heroName)
    {
        var (events, state) = CanonicalSession(seed, heroName);

        #region scenario-fold-parity
        // P1: an independent fold of the stored events must reproduce the live end-state.
        var folded = ReplayOracle.Fold(events, () => new GameProjection());
        var foldParity = string.Equals(folded.StateSnapshot(), state.StateSnapshot(), StringComparison.Ordinal);

        // P2: the same seed, run again, must produce a byte-identical event stream.
        var (events2, _) = CanonicalSession(seed, heroName);
        var seedDeterminism = string.Equals(
            ReplayOracle.ToTrace(events),
            ReplayOracle.ToTrace(events2),
            StringComparison.Ordinal);
        #endregion

        var diff = foldParity && seedDeterminism
            ? null
            : BuildDiff(events, events2, folded, state, foldParity, seedDeterminism);

        return new ParityResult(seed, foldParity, seedDeterminism, diff, events, state);
    }

    // Persistence proof for the real encrypted SQLite store (used by `selfcheck`): run the session on the
    // store, fold it back from the store, and confirm both equal the canonical in-memory end-state. This is
    // what proves the encrypted-at-rest round-trip is faithful, on top of the in-memory determinism check.
    internal static bool VerifyPersistence(
        ulong seed,
        string heroName,
        IEventWriter writer,
        IEventLog log,
        out string? diff)
    {
        var canonical = CanonicalSession(seed, heroName).State;
        var live = RunSession(seed, heroName, DeterministicProfile.SessionId(seed), writer);
        var folded = ReplayOracle.Fold(log.ReadFrom(0), () => new GameProjection());

        var ok = string.Equals(folded.StateSnapshot(), canonical.StateSnapshot(), StringComparison.Ordinal)
            && string.Equals(live.StateSnapshot(), canonical.StateSnapshot(), StringComparison.Ordinal);

        diff = ok
            ? null
            : "persistence mismatch:\n  canonical : " + canonical.StateSnapshot() +
              "\n  live      : " + live.StateSnapshot() +
              "\n  from-store: " + folded.StateSnapshot();
        return ok;
    }

    private static string BuildDiff(
        IReadOnlyList<EventEnvelope> a,
        IReadOnlyList<EventEnvelope> b,
        GameProjection folded,
        GameProjection live,
        bool foldParity,
        bool seedDeterminism)
    {
        var report = new StringBuilder();

        if (!seedDeterminism)
        {
            report.AppendLine("P2 seed-determinism FAILED: one seed produced two different event streams:");
            // AssertEquivalent throws InvalidOperationException carrying the first-divergence diff.
            try
            {
                ReplayOracle.AssertEquivalent(a, b, TraceMask.None);
            }
            catch (InvalidOperationException ex)
            {
                report.AppendLine(ex.Message);
            }
        }

        if (!foldParity)
        {
            report.AppendLine("P1 fold-parity FAILED: folding the log did not reproduce the live state:");
            report.AppendLine("  live  : " + live.StateSnapshot());
            report.AppendLine("  folded: " + folded.StateSnapshot());
        }

        return report.ToString();
    }
}
