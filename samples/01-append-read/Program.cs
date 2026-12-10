// Sample 01 — Hello: append + read.
//
// The smallest possible Metatron consumer. An event log only ever grows: you append immutable events and
// read them back. Each event gets a globally-monotonic, 1-based Sequence and comes back in order. There is
// no update and no delete on the everyday path — the log IS the source of truth.
//
//   run:  dotnet run
using Metatron;
using Metatron.Sqlite;

// A throwaway directory for the demo database, deleted at the end together with the WAL sidecar files SQLite
// writes beside the database. A real app picks a durable path.
var root = Directory.CreateTempSubdirectory("metatron-sample-01-").FullName;
var dbPath = Path.Combine(root, "greeter.db");
try
{
    var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbPath, Pooling = false, AllowUnencryptedAtRest = true });

    // SystemClock + GuidIdGenerator are Metatron.Sqlite's batteries-included IClock/IIdGenerator (ADR-0024):
    // no need to hand-write them. (For deterministic replay/tests, inject Metatron.Testing's doubles instead.)
    using var store = new SqliteEventStore(factory, new SystemClock(), new GuidIdGenerator());

    // Append three events. The Payload is opaque JSON under a stable, versioned `kind` — Metatron never
    // looks inside it; the meaning is entirely the consumer's.
    string[] words = ["hello", "event", "sourcing"];
    foreach (var word in words)
    {
        store.Append(new EventData
        {
            StreamId = "greeter",
            Kind = "greeting.said.v1",
            Payload = $$"""{"text":"{{word}}"}""",
            SchemaVersion = 1,
        });
    }

    // Read the whole log back, oldest-first.
    var events = store.ReadFrom();
    Console.WriteLine($"Appended {words.Length} events; read back {events.Count}:");
    foreach (var stored in events)
    {
        Console.WriteLine($"  #{stored.Sequence}  [{stored.StreamId}]  {stored.Kind}  ->  {stored.Payload}");
    }

    // Self-verify the invariants this sample teaches: every append is durable + readable, and the log hands
    // out a gap-free, 1-based, monotonic Sequence.
    var sequences = events.Select(e => e.Sequence).ToArray();
    if (events.Count != words.Length || !sequences.SequenceEqual([1L, 2L, 3L]))
    {
        Console.Error.WriteLine($"SAMPLE 01 FAILED: expected 3 events with sequences 1,2,3; got [{string.Join(",", sequences)}].");
        return 1;
    }

    Console.WriteLine($"OK: the log grew by {events.Count} and read back in monotonic order.");
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}
