using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Race-safe per-stream key mint (Metatron ADR-0074). First-touch of a new encrypted stream-scope mints that
/// scope's per-stream key with an INSERT inside the append's <c>BEGIN IMMEDIATE</c> transaction (ADR-0018,
/// ADR-0032). Two writers first-touching the SAME new scope concurrently must both succeed: the later one finds the
/// earlier one's key and converges on it, never a raw <c>"UNIQUE constraint failed: stream_keys.scope"</c>. This drives the race in-process with two independent stores (two
/// connections) over one encrypted file — the same connection-level race two OS processes run.
/// </summary>
public sealed class StreamKeyMintRaceTests
{
    private const string Password = "keymint-race-pw";

    [Fact]
    [Trait("Category", "Release")] // 25 s on the Mac, suite of 2026-11-09
    public void Concurrent_first_touch_of_the_same_new_encrypted_scope_converges_on_one_key_without_a_unique_failure()
    {
        using var db = new TempDbPath();
        using var keyDir = new TempDirectory("metatron-keymint-race-");
        var keys = new UnprotectedFileKeyProvider(keyDir.Path);

        // Pre-create the encrypted file single-store so the racers don't race header/migration creation — the
        // race UNDER TEST is the per-scope key mint, not file creation.
        using (var seed = OpenStore(db.DbFile, keys))
            _ = seed.ReadFrom(0);

        // Both writers first-touch the SAME 50 brand-new scopes, aligned by a 2-party Barrier so each scope's two
        // mints fire at the same instant: maximal collision on the key-mint INSERT. A non-idempotent
        // mint makes the loser throw "UNIQUE constraint failed: stream_keys.scope" (surfaced by Soak as an
        // AggregateException); the bounded barrier wait means a regressed mint that makes one writer throw fails the
        // OTHER fast (a timeout), never an infinite hang.
        var scopes = Enumerable.Range(0, 50).Select(i => "scope-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();
        using var gate = new System.Threading.Barrier(2);

        using (var a = OpenStore(db.DbFile, keys))
        using (var b = OpenStore(db.DbFile, keys))
        {
            Soak.RunWorkers(2, w =>
            {
                var store = w == 0 ? a : b;
                foreach (var scope in scopes)
                {
                    if (!gate.SignalAndWait(TimeSpan.FromSeconds(30)))
                        throw new TimeoutException(
                            $"worker {w} timed out aligning on '{scope}' — the other writer likely threw (a regressed key mint).");
                    store.Append(new EventData
                    {
                        StreamId = scope,
                        Kind = "keymint.v1",
                        Payload = $$"""{"w":{{w}}}""",
                        SchemaVersion = 1,
                    });
                }
            });
        }

        // Both writers committed with NO raw UNIQUE leak, and the global chain stayed intact.
        using var verify = OpenStore(db.DbFile, keys);
        var report = verify.VerifyIntegrity();
        report.IsValid.Should().BeTrue(
            $"the chain stayed intact across the concurrent first-mint race (failure: {report.Failure ?? "none"})");

        // SAME KEY: every event from BOTH writers decrypts cleanly through a fresh reader that holds the single
        // committed key row per scope. Each scope persists exactly ONE key (the winner's); had the race loser used
        // its own discarded key, that key would not match the stored row and its payloads would fail to decrypt. So
        // a complete, correct read-back of all 100 payloads — two per scope — is the proof both writers converged
        // on one key per scope.
        var all = verify.ReadFrom(0);
        all.Should().HaveCount(2 * scopes.Count, "every event from both concurrent writers committed");
        all.Select(e => e.Payload).Should().OnlyContain(p => p == """{"w":0}""" || p == """{"w":1}""");
        foreach (var scope in scopes)
            verify.ReadStream(scope).Should().HaveCount(2, "both writers' first-touch events for the scope are readable under one shared key");
    }

    // Opens the encrypted, file-backed, WAL store sharing the chain + payload keys via the file key provider, so
    // every store on the one file resolves the SAME keyed chain and per-scope key table. The adapter's Guid ids keep
    // event ids globally unique across the file's UNIQUE id index (a per-store counter would collide between the
    // racers).
    // Synchronous = Normal: the race under test is the key-mint INSERT ... ON CONFLICT (ADR-0074). The
    // synchronous mode changes only when the WAL is fsynced, not the order of statements, the locks SQLite takes or
    // its constraint checks, so the race is the same one; each lock-stepped append just stops waiting on an fsync.
    private static SqliteEventStore OpenStore(string dbFile, IKeyProvider keys) =>
        new(
            new SqliteConnectionFactory(new SqliteDatabaseOptions
            {
                DataSource = dbFile,
                Password = Password,
                Pooling = false,
                JournalMode = SqliteJournalMode.Wal,
                Synchronous = SqliteSynchronous.Normal,
            }),
            new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            new GuidIdGenerator(),
            chainKeyProvider: keys,
            payloadKeyProvider: keys);
}

