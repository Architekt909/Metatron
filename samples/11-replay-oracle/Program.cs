// Sample 11 — Replay oracle (record -> replay -> assert).
//
// The replay oracle (ADR-0019) turns "does replay still behave the same?" into a committable regression
// test. ReplayOracle.ToTrace serializes events to a byte-stable NDJSON trace (one envelope per line);
// FromTrace parses it back; AssertEquivalent compares two event sequences with a human-readable
// first-divergence diff. The honest limit: it asserts deterministic content. Genuinely nondeterministic
// fields (an LLM's output payload, live ids/clocks) are captured in the trace but declared volatile with a
// TraceMask — explicit, per-field, so you never weaken whole assertions to get past one volatile field.
//
//   run:  dotnet run
using Metatron;
using Metatron.Sqlite;
using Metatron.Testing;

var root = Directory.CreateTempSubdirectory("metatron-sample-11-").FullName;
var dbPath = Path.Combine(root, "turns.db");
try
{
    var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbPath, Pooling = false, AllowUnencryptedAtRest = true });
    using var store = new SqliteEventStore(factory, new SystemClock(), new GuidIdGenerator());

    // Record a tiny "agent turn": a deterministic prompt event, then an LLM reply whose payload is
    // legitimately nondeterministic (the model could word it differently on a re-run).
    const string volatileKind = "llm.replied.v1";
    store.Append(new EventData { StreamId = "turn-1", Kind = "user.prompted.v1", Payload = """{"ask":"summarize the log"}""", SchemaVersion = 1 });
    store.Append(new EventData { StreamId = "turn-1", Kind = volatileKind, Payload = """{"text":"The log has two events."}""", SchemaVersion = 1 });

    var recorded = store.ReadFrom();

    // --- 1. Round-trip: ToTrace -> FromTrace must reproduce the events exactly. ---
    #region scenario-trace-roundtrip
    var trace = ReplayOracle.ToTrace(recorded);
    var parsed = ReplayOracle.FromTrace(trace);
    #endregion
    Console.WriteLine($"Recorded {recorded.Count} events; the NDJSON trace round-tripped to {parsed.Count}.");

    var roundTripOk = true;
    try
    {
        ReplayOracle.AssertEquivalent(recorded, parsed); // unmasked: a faithful round-trip is byte-equivalent
    }
    catch (InvalidOperationException ex)
    {
        roundTripOk = false;
        Console.Error.WriteLine($"Round-trip diverged: {ex.Message}");
    }

    // --- 2. A re-run with different LLM output: same events except the volatile payload changed. ---
    // Simulate replaying the turn where the model phrased its reply differently. Without a mask the oracle
    // (correctly) flags the difference; with a mask declaring that kind's payload volatile, it's equivalent.
    var rerun = parsed
        .Select(e => e.Kind == volatileKind ? e with { Payload = """{"text":"Two events are in the log."}""" } : e)
        .ToList();

    #region scenario-mask
    var mask = new TraceMask { MaskedPayloadKinds = [volatileKind] };

    // 2a. With the mask -> equivalent (the volatile payload is excluded from the comparison).
    var maskedEquivalent = true;
    try
    {
        ReplayOracle.AssertEquivalent(recorded, rerun, mask);
    }
    catch (InvalidOperationException)
    {
        maskedEquivalent = false;
    }
    #endregion

    // 2b. Without the mask -> the changed payload is caught (proving the mask is doing real work, not hiding
    // everything). We expect this to throw.
    var unmaskedCaughtTheDiff = false;
    try
    {
        ReplayOracle.AssertEquivalent(recorded, rerun);
    }
    catch (InvalidOperationException)
    {
        unmaskedCaughtTheDiff = true;
    }

    Console.WriteLine($"Re-run with different LLM output: equivalent WITH the mask = {maskedEquivalent}; caught WITHOUT it = {unmaskedCaughtTheDiff}.");

    // Self-verify: the trace round-tripped; the mask made the volatile-payload re-run equivalent; and the
    // unmasked comparison still caught the difference (the mask is precise, not a blanket pass).
    var ok = roundTripOk && parsed.Count == recorded.Count && maskedEquivalent && unmaskedCaughtTheDiff;
    if (!ok)
    {
        Console.Error.WriteLine(
            $"SAMPLE 11 FAILED: roundTrip={roundTripOk}, count={parsed.Count}/{recorded.Count}, " +
            $"maskedEquivalent={maskedEquivalent}, unmaskedCaughtDiff={unmaskedCaughtTheDiff}.");
        return 1;
    }

    Console.WriteLine("OK: the trace round-trips; with the mask the re-run is equivalent, and without it the difference is caught.");
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}
