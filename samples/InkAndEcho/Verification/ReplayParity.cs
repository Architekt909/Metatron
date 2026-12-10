using System.Globalization;
using System.Text;
using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using Metatron;
using Metatron.Security;
using Metatron.Serialization;
using Metatron.Testing;

namespace InkAndEcho.Verification;

// The result of proving one seed: P1 (the live state equals a fresh fold of its own log) and P2 (a second run
// on the same seed produces a byte-identical event stream).
internal sealed record ParityResult(ulong Seed, bool FoldParity, bool SeedDeterminism, string? Diff)
{
    internal bool Ok => FoldParity && SeedDeterminism;
}

/*
  ReplayParity — the single proof authority the selfcheck and the tests both call. It drives the AutoScribe
  through a whole campaign on an in-memory log and checks the two properties every event-sourced system must
  have: the fold is exact (P1), and the whole run is a pure function of the seed (P2). This is the same shape
  as DragonSlime's ReplayParity (samples/DragonSlime/Verification/ReplayParity.cs) — see ADR-0080.
*/
internal static class ReplayParity
{
    // A generous ceiling: a real run ends (walked away or caught) in well under this. If a run ever hit it, that
    // would be a softlock bug — the tests assert the run actually terminated.
    private const int MaxTurns = 5000;

    // Drive a full campaign against a writer, returning the live final state (append-then-apply throughout).
    internal static CampaignState RunCampaign(
        ulong seed,
        string scribeName,
        IEventWriter writer,
        IEventLog log,
        IEventSerializer readSerializer,
        IEventSerializer writeSerializer,
        out bool terminated,
        Action<string>? shredStream = null)
    {
        var state = new CampaignState(readSerializer);
        var engine = new TurnEngine(writer, log, writeSerializer, state, seed, DeterministicProfile.RunId(seed), shredStream);
        engine.Start(scribeName);

        var guard = 0;
        while (!engine.IsOver && guard < MaxTurns)
        {
            engine.PlayTurn(AutoScribe.Decide(state, engine.CurrentPage));
            guard++;
        }

        terminated = engine.IsOver;
        return state;
    }

    // A fresh canonical run on an in-memory log (no crypto), under the deterministic profile.
    internal static (IReadOnlyList<EventEnvelope> Events, CampaignState State, bool Terminated) CanonicalRun(ulong seed, string scribeName)
    {
        var log = new InMemoryEventLog(DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        var state = RunCampaign(seed, scribeName, log, log, EventRegistry.PostRebinding(), EventRegistry.PreRebinding(), out var terminated);
        return (log.ReadFrom(0), state, terminated);
    }

    // Prove one seed: P1 fold parity + P2 seed determinism.
    internal static ParityResult Check(ulong seed, string scribeName)
    {
        var (events, state, terminated) = CanonicalRun(seed, scribeName);
        if (!terminated)
            return new ParityResult(seed, false, false, string.Create(CultureInfo.InvariantCulture, $"run did not terminate within {MaxTurns} turns (softlock)"));

        // P1: a fresh fold of the log lands on the same snapshot as the live, append-then-apply state.
        var refolded = new CampaignState(EventRegistry.PostRebinding());
        foreach (var e in events)
            refolded.Apply(e);
        var live = state.StateSnapshot();
        var cold = refolded.StateSnapshot();
        var foldParity = string.Equals(cold, live, StringComparison.Ordinal);

        // P2: a second run on the same seed produces a byte-identical event stream.
        var (events2, _, _) = CanonicalRun(seed, scribeName);
        var diff = FirstTraceDifference(events, events2);

        // A P1 failure shows both snapshots, so the first differing field is there to read.
        return new ParityResult(seed, foldParity, diff is null, foldParity ? diff : $"P1 fold mismatch:\n  live:      {live}\n  refolded:  {cold}");
    }

    // The real-store leg: drive the run on a fresh encrypted SQLite store, reopen, and read it back — it must
    // equal the canonical in-memory run with the tombstone transform applied (the in-memory log has no crypto,
    // so the transform closes the semantic gap where a shred leaves the marker). Returns null on success.
    internal static string? CheckAgainstStore(ulong seed, string scribeName, IKeyProvider keys, string databasePath)
    {
        var (memEvents, _, terminated) = CanonicalRun(seed, scribeName);
        if (!terminated)
            return string.Create(CultureInfo.InvariantCulture, $"seed {seed}: in-memory run did not terminate");
        var expected = TombstoneTransform(memEvents);

        StoreComposition.DeleteDatabaseFiles(databasePath);
        using (var store = StoreComposition.Open(databasePath, keys, DeterministicProfile.NewClock(), DeterministicProfile.NewIds()))
            RunCampaign(seed, scribeName, store, store, EventRegistry.PostRebinding(), EventRegistry.PreRebinding(), out _, store.Maintenance.ShredStreamKey);

        // Dispose above flushes + releases the file; reopen and fold the persisted log back.
        IReadOnlyList<EventEnvelope> actual;
        using (var reopened = StoreComposition.Open(databasePath, keys, DeterministicProfile.NewClock(), DeterministicProfile.NewIds()))
            actual = reopened.ReadFrom(0);

        var diff = FirstTraceDifference(expected, actual);
        return diff is null ? null : string.Create(CultureInfo.InvariantCulture, $"seed {seed}: {diff}");
    }

    // Replace every payload on a shredded chapter's streams (chNN and chNN.*) with the shred marker, matching
    // what a real store returns after ShredStreamKey. A run with no shred is a no-op.
    internal static IReadOnlyList<EventEnvelope> TombstoneTransform(IReadOnlyList<EventEnvelope> events)
    {
        var serializer = EventRegistry.PostRebinding();
        var shredded = new HashSet<int>();
        foreach (var e in events)
        {
            if (string.Equals(e.Kind, GameEventKind.ChapterShredded, StringComparison.Ordinal)
                && serializer.DeserializePayload(e.Kind, e.Payload) is ChapterShredded sh)
                shredded.Add(sh.Chapter);
        }

        if (shredded.Count == 0)
            return events;

        var prefixes = new List<string>();
        foreach (var c in shredded)
            prefixes.Add(Streams.Chapter(c));

        var result = new List<EventEnvelope>(events.Count);
        foreach (var e in events)
        {
            var shreddedStream = false;
            foreach (var p in prefixes)
            {
                if (string.Equals(e.StreamId, p, StringComparison.Ordinal) || e.StreamId.StartsWith(p + ".", StringComparison.Ordinal))
                {
                    shreddedStream = true;
                    break;
                }
            }

            result.Add(shreddedStream ? e with { Payload = ShreddedPayload.Json } : e);
        }

        return result;
    }

    // A comparison key for a run: one line per event, sequence + stream + kind + payload. Two runs that must be
    // identical compare equal on it (the determinism contract), and a difference reads line by line. It is not the
    // library's NDJSON trace (ReplayOracle.ToTrace), which is what a repro file or a golden holds.
    internal static string ToTrace(IReadOnlyList<EventEnvelope> events)
    {
        var sb = new StringBuilder();
        foreach (var e in events)
            sb.Append(CultureInfo.InvariantCulture, $"{e.Sequence}|{e.StreamId}|{e.Kind}|{e.Payload}\n");
        return sb.ToString();
    }

    private static string? FirstTraceDifference(IReadOnlyList<EventEnvelope> a, IReadOnlyList<EventEnvelope> b)
    {
        if (a.Count != b.Count)
            return string.Create(CultureInfo.InvariantCulture, $"event count differs: {a.Count} vs {b.Count}");
        for (var i = 0; i < a.Count; i++)
        {
            var la = string.Create(CultureInfo.InvariantCulture, $"{a[i].StreamId}|{a[i].Kind}|{a[i].Payload}");
            var lb = string.Create(CultureInfo.InvariantCulture, $"{b[i].StreamId}|{b[i].Kind}|{b[i].Payload}");
            if (!string.Equals(la, lb, StringComparison.Ordinal))
                return string.Create(CultureInfo.InvariantCulture, $"event {i} differs: [{la}] vs [{lb}]");
        }

        return null;
    }
}
