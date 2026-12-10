using System.Globalization;
using BenchmarkDotNet.Attributes;
using Metatron;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Microsoft.Data.Sqlite;

namespace Metatron.Benchmarks;

/// <summary>
/// APPEND — I/O-bound (durable write). Every variant appends ONE event to a real encrypted WAL SQLite store
/// with <c>synchronous=FULL</c> as shipped, so each measured op includes an fsync to the WAL — the append
/// path is fsync/disk-DOMINATED, which the doc states explicitly (§4/§5). The baseline is a plain durable
/// append; the variants layer on expected-version, a notifier, payload compression, and the keyed hash
/// chain so the per-feature overhead shows up as a Ratio against that baseline. A RAW
/// <c>Microsoft.Data.Sqlite</c> INSERT into an equivalent table (same WAL+FULL durability) anchors how much
/// Metatron's append machinery costs over bare SQLite.
/// <para>Construction note: each store/connection is opened ONCE in <see cref="GlobalSetup"/> and reused
/// across iterations (opening per-op would measure migration + key derivation, not append). Pooling is OFF
/// so <see cref="GlobalCleanup"/> can unlock and delete the temp files deterministically.</para>
/// </summary>
[MemoryDiagnoser]
[Config(typeof(BenchConfig))]
[BenchmarkCategory("Append")]
public class AppendBenchmarks
{
    private SqliteEventStore _plain = null!;
    private SqliteEventStore _withNotifier = null!;
    private SqliteEventStore _withCompression = null!;
    private SqliteEventStore _withKeyedChain = null!;
    private EventNotifier _notifier = null!;
    private SqliteConnection _rawConnection = null!;

    // Expected-version appends need the running stream version; this store tracks it across iterations.
    private long _expectedVersion;

    private string _plainPath = null!;
    private string _notifierPath = null!;
    private string _compressionPath = null!;
    private string _chainPath = null!;
    private string _rawPath = null!;
    private string _chainKeyDir = null!;

    // A ~512-byte JSON payload — above the 256-byte compression threshold so the compression variant
    // actually compresses, and representative of a real event.
    private string _payload = null!;

    [GlobalSetup]
    public void GlobalSetup()
    {
        _payload = Payloads.Json(512);

        _plainPath = TempDb.NewPath("append-plain");
        _notifierPath = TempDb.NewPath("append-notifier");
        _compressionPath = TempDb.NewPath("append-compress");
        _chainPath = TempDb.NewPath("append-chain");
        _rawPath = TempDb.NewPath("append-raw");
        _chainKeyDir = _chainPath + ".keys";

        // BASELINE: plain durable append — encrypted, WAL, synchronous=FULL (the shipped default), unkeyed
        // SHA-256 chain (always on). No compression, no notifier, no keyed chain, no expected-version.
        _plain = OpenStore(_plainPath);

        // VARIANT: a notifier attached — adds a post-gate watermark signal per append (ADR-0015).
        _notifier = new EventNotifier();
        _withNotifier = OpenStore(_notifierPath, notifier: _notifier);

        // VARIANT: payload compression on (zstd, ADR-0007) — payload >= 256B so it is actually compressed.
        _withCompression = OpenStore(_compressionPath, codec: new ZstdPayloadCodec());

        // VARIANT: the KEYED hash chain (HMAC-SHA256, ADR-0017) — the recommended posture vs the unkeyed
        // default the baseline uses. Key minted under the temp key dir.
        _withKeyedChain = OpenStore(_chainPath, chainKeys: new UnprotectedFileKeyProvider(_chainKeyDir));

        // RAW Microsoft.Data.Sqlite anchor: an equivalent single-column-per-field table with the SAME
        // durability posture (WAL + synchronous=FULL), so the comparison is honest — bare INSERT vs
        // Metatron's INSERT + id/clock stamping + chain hash + head-anchor upsert in a transaction. The
        // native SQLite provider is already initialized by the Metatron stores opened above (their factory
        // calls it on first Open), so a bare SqliteConnection here resolves the same native bundle.
        _rawConnection = OpenRawConnection(_rawPath);
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        _plain.Dispose();
        _withNotifier.Dispose();
        _withCompression.Dispose();
        _withKeyedChain.Dispose();
        // Drains pending callbacks then stops the drainer (ADR-0015 teardown order: notifier disposed with
        // its store already closed is fine — no subscriber reads the store here).
        _notifier.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _rawConnection.Dispose();
        SqliteConnection.ClearPool(new SqliteConnection($"Data Source={_rawPath}"));

        foreach (var path in new[] { _plainPath, _notifierPath, _compressionPath, _chainPath, _rawPath })
            TempDb.Delete(path);
        TempDb.DeleteDirectory(_chainKeyDir);
    }

    /// <summary>Baseline: one plain durable append (encrypted, WAL, FULL fsync, unkeyed chain).</summary>
    [Benchmark(Baseline = true)]
    public long AppendPlain() => _plain.Append(Payloads.Event("s", _payload)).Sequence;

    /// <summary>Optimistic-concurrency append (ADR-0013): the atomic verify-and-append on a single stream.</summary>
    [Benchmark]
    public long AppendExpectedVersion()
    {
        // The stream grows by one each call; feed the running version so the check always passes (we are
        // measuring the check's cost, not contention).
        var env = _plain.Append(Payloads.Event("ev-stream", _payload), expectedStreamVersion: _expectedVersion);
        _expectedVersion++;
        return env.Sequence;
    }

    /// <summary>Append with an in-process notifier attached (ADR-0015) — one watermark signal per append.</summary>
    [Benchmark]
    public long AppendWithNotifier() => _withNotifier.Append(Payloads.Event("s", _payload)).Sequence;

    /// <summary>Append with transparent zstd payload compression at rest (ADR-0007).</summary>
    [Benchmark]
    public long AppendWithCompression() => _withCompression.Append(Payloads.Event("s", _payload)).Sequence;

    /// <summary>Append with the KEYED HMAC-SHA256 tamper-evident chain + head anchor (ADR-0017/0025).</summary>
    [Benchmark]
    public long AppendWithKeyedChain() => _withKeyedChain.Append(Payloads.Event("s", _payload)).Sequence;

    /// <summary>
    /// RAW Microsoft.Data.Sqlite INSERT into an equivalent table with the same WAL+FULL durability — the
    /// "bare SQLite" floor Metatron's append is measured against.
    /// </summary>
    [Benchmark]
    public int AppendRawSqliteInsert()
    {
        using var cmd = _rawConnection.CreateCommand();
        // Same shape as an event row's core fields; no chain/anchor/transaction — exactly what a hand-rolled
        // "just INSERT it" baseline would do. AUTOINCREMENT assigns the sequence, mirroring the real schema.
        cmd.CommandText =
            "INSERT INTO raw_events (id, occurred_at, stream_id, kind, payload, schema_version) " +
            "VALUES ($id, $occurred_at, $stream_id, $kind, $payload, 1);";
        cmd.Parameters.AddWithValue("$id", Guid.CreateVersion7().ToString());
        cmd.Parameters.AddWithValue("$occurred_at", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$stream_id", "s");
        cmd.Parameters.AddWithValue("$kind", "bench.recorded.v1");
        cmd.Parameters.AddWithValue("$payload", _payload);
        return cmd.ExecuteNonQuery();
    }

    // Opens a Metatron store the way a real consumer does: encrypted (Password), WAL, synchronous=FULL
    // (the SqliteDatabaseOptions default), pooling OFF so the temp file unlocks on dispose for cleanup.
    private static SqliteEventStore OpenStore(
        string path,
        IPayloadCodec? codec = null,
        IEventNotifier? notifier = null,
        IKeyProvider? chainKeys = null)
    {
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path,
            Password = Payloads.Password,
            Pooling = false,
        });
        // ManualClock/MonotonicIdGenerator (deterministic doubles) keep id/time stamping out of the
        // measurement's variance — we are timing the durable write, not Guid/clock syscalls. (The raw
        // baseline DOES call Guid/clock, which slightly favors Metatron there; noted in the doc.)
        return new SqliteEventStore(
            factory,
            new ManualClock(DateTimeOffset.UnixEpoch),
            new MonotonicIdGenerator(),
            payloadCodec: codec,
            notifier: notifier,
            chainKeyProvider: chainKeys);
    }

    // A bare WAL+FULL SQLite connection with an equivalent events table — the raw-INSERT comparison floor.
    private static SqliteConnection OpenRawConnection(string path)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            Password = Payloads.Password, // SAME encryption as Metatron, so the comparison isolates machinery.
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        using var pragma = connection.CreateCommand();
        // WAL + FULL: match Metatron's durability exactly so the ratio reflects machinery, not durability.
        pragma.CommandText = "PRAGMA journal_mode=WAL;";
        pragma.ExecuteNonQuery();
        pragma.CommandText = "PRAGMA synchronous=FULL;";
        pragma.ExecuteNonQuery();
        pragma.CommandText =
            "CREATE TABLE IF NOT EXISTS raw_events (" +
            "sequence INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT NOT NULL, occurred_at TEXT NOT NULL, " +
            "stream_id TEXT NOT NULL, kind TEXT NOT NULL, payload TEXT NOT NULL, schema_version INTEGER NOT NULL);";
        pragma.ExecuteNonQuery();
        return connection;
    }
}
