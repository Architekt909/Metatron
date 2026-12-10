// Sample 12 — Hash-chain verify (tamper-evident log).
//
// Every appended row carries a chain hash over (the previous row's hash + this row's canonical bytes), so
// any out-of-band edit breaks the chain from that row onward (ADR-0017). The recommended posture is keyed:
// pass a chainKeyProvider and the chain is HMAC-SHA256 under a secret key, so a tamper is detectable by
// anyone holding the key and unforgeable by anyone without it. (Unkeyed SHA-256 still catches corruption and
// any edit made without recomputing the chain, but anyone who can write rows can recompute it.)
//
// We append under a key, confirm VerifyIntegrity() is clean, then reach around the store with a raw SQL
// UPDATE on a second connection — exactly the "edited the file directly" attack — and show the verifier
// catches it and names the first diverging sequence. Before that, it shows the one change the chain cannot see on
// its own: an older but intact copy of the whole file put back in place. A head watermark kept outside the file
// catches it.
//
//   run:  dotnet run
using Metatron;
using Metatron.Security;
using Metatron.Sqlite;

var root = Directory.CreateTempSubdirectory("metatron-sample-12-").FullName;
var dbPath = Path.Combine(root, "ledger.db");

// A directory for the chain's HMAC key. UnprotectedFileKeyProvider works on every OS (good for a demo); in
// production use DpapiKeyProvider (Windows) / MacKeychainKeyProvider (macOS) / LibsecretKeyProvider (Linux)
// so the key lives in the OS keystore, never a plain file. The key never enters the log.
var keyDir = Path.Combine(root, "keys");

try
{
    var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbPath, Pooling = false, AllowUnencryptedAtRest = true });
    #region scenario-keyed-store
    var chainKeys = new UnprotectedFileKeyProvider(keyDir);

    using var store = new SqliteEventStore(factory, new SystemClock(), new GuidIdGenerator(), chainKeyProvider: chainKeys);
    #endregion

    // Append a few events. Because we append and verify under the same key from the start, no RechainLog() is
    // needed — every row is chained keyed as it lands. (RechainLog is only for adopting a key on a log whose
    // rows were written unkeyed or before the chain existed.) After the second event, take a copy of the whole
    // file, as a backup made then would be: SQLite's online backup copies the committed pages, the head anchor
    // included.
    var earlierCopyFactory = new SqliteConnectionFactory(new SqliteDatabaseOptions
    {
        DataSource = Path.Combine(root, "ledger-at-2.db"),
        Pooling = false,
        AllowUnencryptedAtRest = true,
    });
    for (var i = 1; i <= 4; i++)
    {
        store.Append(new EventData { StreamId = "ledger", Kind = "entry.posted.v1", Payload = $$"""{"n":{{i}}}""", SchemaVersion = 1 });
        if (i == 2)
        {
            using var live = factory.Open();
            using var copy = earlierCopyFactory.Open();
            live.BackupDatabase(copy);
        }
    }

    var clean = store.VerifyIntegrity();
    Console.WriteLine($"Keyed chain over {clean.CheckedCount} rows: IsValid={clean.IsValid}, preChain={clean.PreChainCount}.");

    #region scenario-head-check
    // The cheap check for every tick and every start. `verified` is the VerifyHead result of your last clean check,
    // kept outside the database file. VerifyHead compares the head with an anchor in the same file, so an older but
    // intact copy of the file passes it. Only the comparison with `verified` shows that the log went back.
    static string? CheckHead(SqliteEventStore log, HeadVerification verified)
    {
        var head = log.VerifyHead();
        if (!head.IsIntact)
            return head.Failure;
        if (head.HeadSequence < verified.HeadSequence)
            return $"The head is at sequence {head.HeadSequence}, below the {verified.HeadSequence} you verified: an older copy of the log is in place.";
        if (head.HeadSequence == verified.HeadSequence && !head.HeadChainHash.AsSpan().SequenceEqual(verified.HeadChainHash))
            return $"The event at sequence {head.HeadSequence} is not the one you verified.";

        var newer = log.VerifyIntegrity(verified.HeadSequence + 1);
        return newer.IsValid ? null : newer.Failure;
    }
    #endregion

    #region scenario-rollback
    // After a clean full check, record the head as the watermark. Keep it where the file cannot take it back with
    // it: your app's settings, another machine, or a note you sign.
    var verified = store.VerifyHead();

    var liveProblem = CheckHead(store, verified);
    Console.WriteLine($"Live log against the watermark at {verified.HeadSequence}: {liveProblem ?? "intact"}");

    // The earlier copy is intact in itself, so VerifyHead passes on it. The watermark catches the step back.
    HeadVerification copyHead;
    string? copyProblem;
    using (var earlier = new SqliteEventStore(earlierCopyFactory, new SystemClock(), new GuidIdGenerator(), chainKeyProvider: chainKeys))
    {
        copyHead = earlier.VerifyHead();
        copyProblem = CheckHead(earlier, verified);
    }

    Console.WriteLine($"Earlier copy: VerifyHead intact={copyHead.IsIntact} at {copyHead.HeadSequence}; against the watermark: {copyProblem ?? "intact"}");
    #endregion

    // Tamper: open a second connection straight through the factory (the same options, so it opens the same file)
    // and overwrite the stored payload of row 3 — bypassing every Metatron append path. The bytes change, so
    // row 3's recomputed hash no longer matches what's stored, and the break propagates forward.
    const long tamperedSeq = 3;
    using (var raw = factory.Open())
    {
        using var cmd = raw.CreateCommand();
        cmd.CommandText = "UPDATE events SET payload = $p WHERE sequence = $s;";
        cmd.Parameters.AddWithValue("$p", """{"n":999}""");
        cmd.Parameters.AddWithValue("$s", tamperedSeq);
        cmd.ExecuteNonQuery();
    }
    Console.WriteLine($"Tampered with row {tamperedSeq} via a raw SQL UPDATE (around the store).");

    #region scenario-verify
    var afterTamper = store.VerifyIntegrity();
    Console.WriteLine($"Re-verify: IsValid={afterTamper.IsValid}, firstDivergence={afterTamper.FirstDivergenceSequence}, reason: {afterTamper.Failure}");
    #endregion

    // Self-verify: the keyed chain verified clean before; the live log passes the watermark check; the earlier copy
    // passes VerifyHead on its own at sequence 2 but fails the watermark check; and the tamper is caught at exactly
    // the edited sequence after.
    var ok = clean.IsValid
        && clean.CheckedCount == 4
        && clean.PreChainCount == 0
        && liveProblem is null
        && copyHead.IsIntact
        && copyHead.HeadSequence == 2
        && copyProblem is not null
        && !afterTamper.IsValid
        && afterTamper.FirstDivergenceSequence == tamperedSeq;
    if (!ok)
    {
        Console.Error.WriteLine(
            $"SAMPLE 12 FAILED: expected a clean keyed chain over 4 rows, the live log intact against the watermark, the " +
            $"copy at seq 2 intact alone but refused against the watermark, then a detected tamper at seq {tamperedSeq}; " +
            $"got cleanValid={clean.IsValid} (checked {clean.CheckedCount}), live={liveProblem ?? "intact"}, " +
            $"copyIntact={copyHead.IsIntact} at {copyHead.HeadSequence}, copy={copyProblem ?? "intact"}, " +
            $"tamperValid={afterTamper.IsValid}, firstDivergence={afterTamper.FirstDivergenceSequence}.");
        return 1;
    }

    Console.WriteLine("OK: the keyed chain verifies clean; a rolled-back copy is caught by the watermark; an out-of-band edit is caught at the diverging sequence.");
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}
