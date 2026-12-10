// Sample 17 — Verify without reading (a publicly-verifiable, content-confidential log).
//
// Metatron can hand someone the power to prove a log's integrity and catch any tampering, while keeping them
// cryptographically unable to read a single payload. Three existing mechanisms combine into this (ADR-0026):
//   - Payloads are AES-GCM encrypted at the payload level under a private content key (ADR-0018).
//   - The file is not whole-file page-encrypted (no SqliteDatabaseOptions.Password), so anyone can open it.
//   - The tamper-evident chain (ADR-0017) is computed over the stored bytes; VerifyIntegrity() frames each
//     payload as stored and never decodes it, so it hashes the ciphertext and needs only the chain key.
// So a verifier holding only the (publishable) chain key proves integrity and detects tampering, with no
// content key. Hand out the verify key; keep the read key. The confidentiality boundary: only the payload is
// encrypted; kind/stream_id/metadata/correlation/occurred_at are stored in plaintext and are read by the
// verifier, so keep your secrets in the payload and keep those frame fields non-sensitive.
//
//   run:  dotnet run
using Metatron;
using Metatron.Security; // IntegrityReport
using Metatron.Sqlite;

var root = Directory.CreateTempSubdirectory("metatron-sample-17-").FullName;
var dbPath = Path.Combine(root, "notes.db");

// The one event kind, versioned by its suffix like every published kind.
const string sealedNoteKind = "note.sealed.v1";

// Two independent keys, in two separate directories, to make the distinction concrete: the chain (verify)
// key is publishable; the content (payload) key is the secret you withhold. UnprotectedFileKeyProvider works
// on every OS (good for a demo); in production use the OS-keystore providers (DpapiKeyProvider on Windows,
// MacKeychainKeyProvider on macOS, LibsecretKeyProvider on Linux). Neither key ever enters the log.
var chainKeyDir = Path.Combine(root, "chain-key");
var contentKeyDir = Path.Combine(root, "content-key");

try
{
    // An openable file: no Password ⇒ no whole-file page encryption ⇒ anyone can open it. Confidentiality
    // comes from per-payload AES-GCM (the content key), not from locking the whole file — which is exactly
    // what makes "verify without read" possible.
    var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbPath, Pooling = false, AllowUnencryptedAtRest = true });
    var chainKeys = new UnprotectedFileKeyProvider(chainKeyDir);
    var contentKeys = new UnprotectedFileKeyProvider(contentKeyDir);

    // --- Phase 1: the owner writes sensitive payloads, payload-encrypted, under both keys. ---
    #region scenario-owner
    using (var owner = new SqliteEventStore(
        factory, new SystemClock(), new GuidIdGenerator(),
        chainKeyProvider: chainKeys, payloadKeyProvider: contentKeys))
    #endregion
    {
        owner.Append(new EventData { StreamId = "subject-1", Kind = sealedNoteKind, Payload = """{"ssn":"123-45-6789"}""", SchemaVersion = 1 });
        owner.Append(new EventData { StreamId = "subject-1", Kind = sealedNoteKind, Payload = """{"path":"C:/Users/secret/notes.txt"}""", SchemaVersion = 1 });
        owner.Append(new EventData { StreamId = "subject-2", Kind = sealedNoteKind, Payload = """{"email":"private@example.com"}""", SchemaVersion = 1 });
    }
    Console.WriteLine($"Owner wrote 3 payload-encrypted events to {dbPath} (openable file; payloads sealed under the content key).");

    // --- Phase 2: a verifier opens with only the chain key (no payloadKeyProvider). ---
    // It proves integrity over the stored ciphertext, and is cryptographically unable to read a payload.
    IntegrityReport clean;
    var readFailedLoud = false;
    string? readError = null;
    #region scenario-verifier
    using (var verifier = new SqliteEventStore(
        factory, new SystemClock(), new GuidIdGenerator(),
        chainKeyProvider: chainKeys, payloadKeyProvider: null))
    {
        clean = verifier.VerifyIntegrity();
        Console.WriteLine($"Verifier (chain key only): IsValid={clean.IsValid} over {clean.CheckedCount} rows, preChain={clean.PreChainCount}.");

        // A read must fail loud: decoding an encrypted payload without the content key never returns
        // plaintext or garbage; it throws an actionable InvalidOperationException.
        try
        {
            _ = verifier.ReadFrom();
        }
        catch (InvalidOperationException ex)
        {
            readFailedLoud = true;
            readError = ex.Message;
            Console.WriteLine($"Read without the content key failed loud, as it must:\n  {ex.Message}");
        }
    }
    #endregion

    // --- Phase 3: someone edits a row out-of-band; the key-less verifier still catches it. ---
    // Reach around the store with a raw SQL UPDATE on a second connection — the "edited the file directly"
    // attack. Tamper-evidence does not depend on read access: the recomputed chain hash over the new
    // (ciphertext) bytes no longer matches what's stored.
    const long tamperedSeq = 2;
    using (var raw = factory.Open())
    {
        using var cmd = raw.CreateCommand();
        cmd.CommandText = "UPDATE events SET payload = $p WHERE sequence = $s;";
        cmd.Parameters.AddWithValue("$p", new byte[] { 0x00, 0x01, 0x02, 0x03 });
        cmd.Parameters.AddWithValue("$s", tamperedSeq);
        cmd.ExecuteNonQuery();
    }
    Console.WriteLine($"Tampered with row {tamperedSeq} via a raw SQL UPDATE (around the store).");

    IntegrityReport afterTamper;
    using (var verifier = new SqliteEventStore(
        factory, new SystemClock(), new GuidIdGenerator(),
        chainKeyProvider: chainKeys, payloadKeyProvider: null))
    {
        afterTamper = verifier.VerifyIntegrity();
        Console.WriteLine($"Re-verify (chain key only): IsValid={afterTamper.IsValid}, firstDivergence={afterTamper.FirstDivergenceSequence}, reason: {afterTamper.Failure}");
    }

    // Self-verify the three invariants this sample teaches: a clean chain over 3 rows without the content
    // key; a read that fails loud without the content key; and a tamper caught at exactly the edited
    // sequence without the content key.
    if (!clean.IsValid || clean.CheckedCount != 3 || clean.PreChainCount != 0)
    {
        Console.Error.WriteLine(
            $"SAMPLE 17 FAILED: expected a clean keyed chain over 3 rows verified without the content key; " +
            $"got IsValid={clean.IsValid}, checked={clean.CheckedCount}, preChain={clean.PreChainCount}.");
        return 1;
    }
    if (!readFailedLoud
        || readError is null
        || !readError.Contains("payload-encrypted", StringComparison.OrdinalIgnoreCase)
        || !readError.Contains("payloadKeyProvider", StringComparison.OrdinalIgnoreCase))
    {
        Console.Error.WriteLine(
            $"SAMPLE 17 FAILED: reading an encrypted payload without the content key must throw the actionable " +
            $"\"payload-encrypted ... no payloadKeyProvider\" error; got: {readError ?? "(no throw)"}.");
        return 1;
    }
    if (afterTamper.IsValid || afterTamper.FirstDivergenceSequence != tamperedSeq)
    {
        Console.Error.WriteLine(
            $"SAMPLE 17 FAILED: an out-of-band edit must be caught at seq {tamperedSeq} without the content key; " +
            $"got IsValid={afterTamper.IsValid}, firstDivergence={afterTamper.FirstDivergenceSequence}.");
        return 1;
    }

    Console.WriteLine("OK: verify without reading works. The chain verifies and catches tampering with the chain key alone; the content stays sealed.");
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}
