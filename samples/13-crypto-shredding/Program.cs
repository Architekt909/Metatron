// Sample 13 — Crypto-shredding (forget a stream's payloads without breaking the log).
//
// With a payloadKeyProvider configured, every payload is AES-GCM-encrypted under a per-stream data key
// (wrapped by a master key in the OS keystore — never in the log). Maintenance.ShredStreamKey(scope)
// destroys that stream's data key and leaves a tombstone (ADR-0018). The consequences are precise:
//   - the stream's payloads now read back as a defined shredded marker (never garbage, never empty);
//   - the envelope (sequence, stream, kind, timestamps) stays fully readable — only the payload's meaning is gone;
//   - new appends to the shredded scope are refused (a forgotten stream must not accumulate fresh secrets);
//   - the append-only log and its tamper-evident chain stay intact — the chain hashes the stored ciphertext,
//     which shredding never touches, so VerifyIntegrity() still passes.
//
// Honest scope (verbatim from the ADR): key destruction is defense-in-depth, not a GDPR-erasure claim;
// RewritePayload is the hard-delete companion. Metatron provides mechanism, never compliance claims.
//
//   run:  dotnet run
using Metatron;
using Metatron.Security;
using Metatron.Sqlite;

var root = Directory.CreateTempSubdirectory("metatron-sample-13-").FullName;
var dbPath = Path.Combine(root, "profiles.db");
var keyDir = Path.Combine(root, "keys");

try
{
    var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbPath, Pooling = false, AllowUnencryptedAtRest = true });
    // The payload master key (wraps each per-stream data key). UnprotectedFileKeyProvider for a portable
    // demo; production uses the OS keystore providers (DPAPI/Keychain/libsecret).
    #region scenario-payload-store
    var payloadKeys = new UnprotectedFileKeyProvider(keyDir);

    using var store = new SqliteEventStore(factory, new SystemClock(), new GuidIdGenerator(), payloadKeyProvider: payloadKeys);
    #endregion

    // Two streams. We'll shred "user-42" and leave "user-99" untouched, to show shredding is per-stream.
    store.Append(Profile("user-42", """{"name":"Mallory","ssn":"123-45-6789"}"""));
    store.Append(Profile("user-42", """{"name":"Mallory","email":"m@example.com"}"""));
    store.Append(Profile("user-99", """{"name":"Trent","email":"t@example.com"}"""));

    var beforeValid = store.VerifyIntegrity().IsValid;

    // Forget user-42's payloads.
    #region scenario-shred
    store.Maintenance.ShredStreamKey("user-42");
    Console.WriteLine("Shredded the data key for stream 'user-42'.");

    // The shredded stream's payloads now read back as the defined marker; its envelopes are still readable.
    var shredded = store.ReadStream("user-42");
    Console.WriteLine($"Stream 'user-42' after shred ({shredded.Count} events, envelopes intact):");
    foreach (var e in shredded)
    {
        Console.WriteLine($"  #{e.Sequence} {e.Kind} -> {e.Payload}");
    }
    var allShredded = shredded.All(e => ShreddedPayload.IsShredded(e.Payload));
    #endregion

    // The untouched stream is unaffected — its payload still decrypts to the original cleartext.
    var intact = store.ReadStream("user-99");
    var otherIntact = intact.Count == 1 && intact[0].Payload.Contains("Trent", StringComparison.Ordinal);
    if (intact.Count == 1)
    {
        Console.WriteLine($"Stream 'user-99' is untouched: {intact[0].Payload}");
    }

    // A new append to the shredded scope must fail closed.
    var appendRefused = false;
    try
    {
        store.Append(Profile("user-42", """{"name":"Mallory","note":"sneaking back in"}"""));
    }
    catch (InvalidOperationException ex)
    {
        appendRefused = true;
        Console.WriteLine($"Append to the shredded stream was refused: {ex.Message}");
    }

    // The chain still verifies — shredding never touched the append-only stored bytes.
    var afterValid = store.VerifyIntegrity().IsValid;
    Console.WriteLine($"Integrity after shredding: IsValid={afterValid}.");

    // Self-verify all four guarantees.
    var ok = beforeValid
        && allShredded
        && otherIntact
        && appendRefused
        && afterValid;
    if (!ok)
    {
        Console.Error.WriteLine(
            $"SAMPLE 13 FAILED: beforeValid={beforeValid}, allShredded={allShredded}, otherIntact={otherIntact}, " +
            $"appendRefused={appendRefused}, afterValid={afterValid}.");
        return 1;
    }

    Console.WriteLine("OK: shred forgot the payload (marker), the envelope stayed readable, append-to-shredded was refused, and the chain still verifies.");
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}

static EventData Profile(string user, string payload) => new()
{
    StreamId = user,
    Kind = "profile.updated.v1",
    Payload = payload,
    SchemaVersion = 1,
};
