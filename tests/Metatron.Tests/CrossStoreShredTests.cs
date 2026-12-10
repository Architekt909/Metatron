using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Crypto-shredding across two store instances on one file (queue items metatron-49723 and metatron-49753). Store A
/// shreds, store B appends from a data-key cache it filled before the shred, and store C is a cold store opened after
/// the step under test. Each store holds its own connections and its own data-key cache, as a store in another process
/// does; all of them share one payload key provider, so they share the master key. Each fact runs in order on one
/// thread. A fact numbered Rnn proves the plan's fact Fnn. R10 to R12 watch the store through its two internal test seams. R18 and R19 answer the code review of pull request 194;
/// R19 watches A's connections through SQLite's statement trace, installed by the OnConnectionOpened option.
/// </summary>
public sealed class CrossStoreShredTests
{
    private static readonly DateTimeOffset Origin = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    // The wrap_codec of a key row double-wrapped under an external key-encryption key (ADR-0061), read back only.
    private const long KekDoubleWrapCodec = 3;

    private static EventData Note(string stream, string payload, string? keyScope = null) =>
        new() { StreamId = stream, Kind = "secret.note", Payload = payload, SchemaVersion = 1, KeyScope = keyScope };

    private static SqliteDatabaseOptions Options(TempDbPath path) =>
        new() { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true };

    // A connection factory for out-of-band row reads, outside every store.
    private static SqliteConnectionFactory Raw(TempDbPath path) => new(Options(path));

    // Each store gets its own factory and its own id prefix, so its connections and event ids are its own.
    private static SqliteEventStore Open(TempDbPath path, IKeyProvider keys, string idPrefix) =>
        Open(Options(path), keys, idPrefix);

    private static SqliteEventStore Open(SqliteDatabaseOptions options, IKeyProvider keys, string idPrefix) =>
        new(new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(idPrefix),
            payloadKeyProvider: keys);

    private static bool KeyRowExists(SqliteConnectionFactory factory, PayloadKeyScope scope)
    {
        using var connection = factory.Open();
        using var cmd = connection.CreateCommand();
        // One count of the scope's key row: TEXT for a stream, the BLOB form for a labelled pair (ADR-0103).
        cmd.CommandText = "SELECT COUNT(*) FROM stream_keys WHERE scope = $scope;";
        cmd.Parameters.AddWithValue("$scope", scope.StoredKey);
        return (long)cmd.ExecuteScalar()! > 0;
    }

    // Asks for SQLite's write lock straight on the connection's handle and releases it at once when granted. Returns
    // SQLite's result code: SQLITE_OK when granted, SQLITE_BUSY when another connection holds the lock.
    private static int TryBeginImmediate(Microsoft.Data.Sqlite.SqliteConnection connection)
    {
        var result = SQLitePCL.raw.sqlite3_exec(connection.Handle!, "BEGIN IMMEDIATE;");
        if (result == SQLitePCL.raw.SQLITE_OK)
            SQLitePCL.raw.sqlite3_exec(connection.Handle!, "ROLLBACK;").Should().Be(SQLitePCL.raw.SQLITE_OK);
        return result;
    }

    [Fact]
    public void R01_an_append_on_B_to_a_stream_that_A_shredded_is_refused_and_commits_nothing()
    {
        using var path = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        using var a = Open(path, keys, "a-");
        using var b = Open(path, keys, "b-");
        b.Append(Note("s", """{"n":1}"""));
        a.Maintenance.ShredStreamKey("s");
        var before = b.LastSequence;

        var append = () => b.Append(Note("s", """{"n":2}"""));

        append.Should().Throw<InvalidOperationException>().WithMessage("*crypto-shredded*");
        b.LastSequence.Should().Be(before, "a refused append commits no event");
    }

    [Fact]
    public void R02_a_new_label_on_B_under_a_stream_that_A_shredded_is_refused_and_writes_no_key_row()
    {
        using var path = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        using var a = Open(path, keys, "a-");
        using var b = Open(path, keys, "b-");
        b.Append(Note("s", """{"n":1}"""));
        a.Maintenance.ShredStreamKey("s");

        // B's cache still holds the stream's key here: no refused append has evicted it first.
        var append = () => b.Append(Note("s", """{"n":2}""", keyScope: "pii"));

        append.Should().Throw<InvalidOperationException>().WithMessage("*crypto-shredded*");
        KeyRowExists(Raw(path), new PayloadKeyScope("s", "pii")).Should().BeFalse("a refused label mints no key");
    }

    [Fact]
    public void R03_an_append_on_B_under_a_cached_label_whose_stream_A_shredded_is_refused()
    {
        using var path = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        using var a = Open(path, keys, "a-");
        using var b = Open(path, keys, "b-");
        b.Append(Note("s", """{"n":1}""", keyScope: "pii"));
        a.Maintenance.ShredStreamKey("s");

        var append = () => b.Append(Note("s", """{"n":2}""", keyScope: "pii"));

        append.Should().Throw<InvalidOperationException>().WithMessage("*crypto-shredded*");
    }

    [Fact]
    public void R04_an_append_on_B_under_a_label_that_A_shredded_is_refused()
    {
        using var path = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        using var a = Open(path, keys, "a-");
        using var b = Open(path, keys, "b-");
        b.Append(Note("s", """{"n":1}""", keyScope: "pii"));
        a.Maintenance.ShredKeyScope("s", "pii");

        var append = () => b.Append(Note("s", """{"n":2}""", keyScope: "pii"));

        append.Should().Throw<InvalidOperationException>().WithMessage("*crypto-shredded*");
    }

    [Fact]
    public void R05_a_batch_on_B_that_holds_one_stream_A_shredded_is_refused_whole()
    {
        using var path = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        using var a = Open(path, keys, "a-");
        using var b = Open(path, keys, "b-");
        b.Append(Note("s1", """{"n":1}"""));
        b.Append(Note("s2", """{"n":2}"""));
        a.Maintenance.ShredStreamKey("s2");
        var before = b.LastSequence;

        var batch = () => b.Append([Note("s1", """{"n":3}"""), Note("s2", """{"n":4}""")]);

        batch.Should().Throw<InvalidOperationException>().WithMessage("*crypto-shredded*");
        b.LastSequence.Should().Be(before, "the live stream's event is refused with the shredded one");
        using var c = Open(path, keys, "c-");
        c.LastSequence.Should().Be(before, "a cold store finds no event of the refused batch");
    }

    [Fact]
    public void R06_after_A_shreds_two_streams_B_appends_to_a_new_stream_and_is_refused_on_a_shredded_one()
    {
        using var path = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        using var a = Open(path, keys, "a-");
        using var b = Open(path, keys, "b-");
        b.Append(Note("s1", """{"n":1}"""));
        b.Append(Note("s2", """{"n":2}"""));
        a.Maintenance.ShredStreamKey("s1");
        a.Maintenance.ShredStreamKey("s2");
        var before = b.LastSequence;

        b.Append(Note("s3", """{"n":3}""")).Sequence.Should().Be(before + 1, "a stream nobody shredded takes the append");
        var append = () => b.Append(Note("s2", """{"n":4}"""));

        append.Should().Throw<InvalidOperationException>().WithMessage("*crypto-shredded*");
    }

    [Fact]
    public async Task R07_an_async_append_on_B_to_a_stream_that_A_shredded_is_refused()
    {
        using var path = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        using var a = Open(path, keys, "a-");
        using var b = Open(path, keys, "b-");
        b.Append(Note("s", """{"n":1}"""));
        a.Maintenance.ShredStreamKey("s");
        var before = b.LastSequence;

        var append = () => b.AppendAsync(Note("s", """{"n":2}"""));

        await append.Should().ThrowAsync<InvalidOperationException>().WithMessage("*crypto-shredded*");
        b.LastSequence.Should().Be(before, "a refused append commits no event");
    }

    [Fact]
    public void R08_a_cold_store_finds_no_event_acknowledged_on_a_stream_after_its_shred()
    {
        const int acknowledged = 3;
        using var path = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        using var a = Open(path, keys, "a-");
        using var b = Open(path, keys, "b-");
        for (var n = 1; n <= acknowledged; n++)
            b.Append(Note("s", $$"""{"n":{{n}}}"""));
        var beforeShred = b.LastSequence;
        a.Maintenance.ShredStreamKey("s");

        // Whether B refuses this append is R01's fact; this one reads what a cold store finds after it.
        var refusal = Record.Exception(() => b.Append(Note("s", """{"n":4}""")));
        (refusal is null or InvalidOperationException).Should().BeTrue($"B either acknowledges the append or refuses it, never {refusal?.GetType().Name}");

        using var c = Open(path, keys, "c-");
        var stream = c.ReadStream("s");
        stream.Should().HaveCount(acknowledged, "an append after the shred leaves no event behind");
        stream.Select(e => e.Payload).Should().OnlyContain(p => p == ShreddedPayload.Json);
        c.LastSequence.Should().Be(beforeShred);
    }

    [Fact]
    public void R09_a_rewrite_on_B_of_an_event_A_shredded_reaches_a_cold_store_as_the_new_payload()
    {
        const string replacement = """{"redacted":true}""";
        using var path = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        using var a = Open(path, keys, "a-");
        using var b = Open(path, keys, "b-");
        var sequence = b.Append(Note("s", """{"secret":1}""")).Sequence;
        a.Maintenance.ShredStreamKey("s");

        b.Maintenance.RewritePayload(sequence, replacement);

        // A rewrite of a shredded scope stores the replacement unencrypted: the hard-delete companion of a shred.
        using var c = Open(path, keys, "c-");
        c.ReadBySequence(sequence)!.Payload.Should().Be(replacement);
    }

    [Fact]
    public void R10_each_write_transaction_reads_a_scopes_key_row_once_before_it_uses_that_scope()
    {
        using var path = new TempDbPath();
        using var b = Open(path, new InMemoryKeyProvider(), "b-");
        PayloadKeyScope s = "s", t = "t";
        var pair = new PayloadKeyScope("s", "p");
        var reads = new Dictionary<PayloadKeyScope, int>();
        b.AfterWriteKeyReadForTests = scope => reads[scope] = reads.GetValueOrDefault(scope) + 1;

        // The key-row reads one batch makes, scope by scope. The default cache capacity holds every scope here, so no
        // eviction adds a read.
        Dictionary<PayloadKeyScope, int> ReadsOf(IReadOnlyList<EventData> batch)
        {
            reads.Clear();
            b.Append(batch);
            return new Dictionary<PayloadKeyScope, int>(reads);
        }

        ReadsOf([Note("s", """{"n":1}"""), Note("s", """{"n":2}"""), Note("s", """{"n":3}""")])
            .Should().Equal(new Dictionary<PayloadKeyScope, int> { [s] = 1 });
        ReadsOf([Note("s", """{"n":4}"""), Note("t", """{"n":5}"""), Note("s", """{"n":6}""")])
            .Should().Equal(new Dictionary<PayloadKeyScope, int> { [s] = 1, [t] = 1 }, "a new transaction reads a cached scope's row again");
        EventData[] labelled = [Note("s", """{"n":7}""", "p"), Note("s", """{"n":8}""", "p"), Note("s", """{"n":9}""", "p")];
        ReadsOf(labelled)
            .Should().Equal(new Dictionary<PayloadKeyScope, int> { [pair] = 1, [s] = 1 }, "a label reads its own row and its stream's");
        ReadsOf([Note("s", """{"n":10}""")])
            .Should().Equal(new Dictionary<PayloadKeyScope, int> { [s] = 1 });
    }

    [Fact]
    public void R11_no_other_connection_can_take_the_write_lock_between_a_shreds_read_and_its_tombstone()
    {
        using var path = new TempDbPath();
        var vault = new LookupVault();
        var keys = vault.Provider();
        using var a = Open(path, keys, "a-");
        using var b = Open(path, keys, "b-");
        KeyRowExists(Raw(path), "s").Should().BeFalse("the stream has no key yet, so a first mint can race the shred");

        // A rival writer that never waits: busy_timeout 0, and a BEGIN issued on the raw handle, so neither SQLite nor
        // Microsoft.Data.Sqlite retries a refused lock.
        var noWait = new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true, BusyTimeoutMs = 0 };
        using var rival = new SqliteConnectionFactory(noWait).Open();
        int? insideShred = null;
        a.AfterShredKeyReadForTests = () => insideShred = TryBeginImmediate(rival);

        a.Maintenance.ShredStreamKey("s");

        insideShred.Should().Be(SQLitePCL.raw.SQLITE_BUSY, "the shred holds the write lock from its read to its commit");
        TryBeginImmediate(rival).Should().Be(SQLitePCL.raw.SQLITE_OK, "the shred releases the write lock when it returns");
        var append = () => b.Append(Note("s", """{"n":1}"""));
        append.Should().Throw<InvalidOperationException>().WithMessage("*crypto-shredded*");
        SqliteRaw.ReadWrapCodec(Raw(path), "s").Should().NotBe(KekDoubleWrapCodec, "no first mint committed under the shred");
    }

    [Fact]
    public void R12_a_shred_that_fails_between_its_read_and_its_tombstone_changes_nothing()
    {
        const string payload = """{"secret":1}""";
        const string failure = "the test stops the shred after its key-row read";
        using var path = new TempDbPath();
        var vault = new LookupVault();
        var keys = vault.Provider();
        using var a = Open(path, keys, "a-");
        using var b = Open(path, keys, "b-");
        var sequence = b.Append(Note("s", payload)).Sequence;
        a.AfterShredKeyReadForTests = () => throw new IOException(failure);

        var shred = () => a.Maintenance.ShredStreamKey("s");

        shred.Should().ThrowExactly<IOException>().WithMessage(failure);
        a.ReadBySequence(sequence)!.Payload.Should().Be(payload, "the failed shred poisons nothing in A's cache");
        using (var c = Open(path, keys, "c-"))
            c.ReadBySequence(sequence)!.Payload.Should().Be(payload, "the failed shred commits no tombstone");
        a.Append(Note("s", """{"secret":2}""")).StreamId.Should().Be("s", "A still appends to the stream after the failed shred");
        vault.Has(SqliteEventStore.ScopeKekName("s")).Should().BeTrue("a failed shred revokes nothing");
    }

    [Fact]
    public void R13_after_A_shreds_one_stream_B_still_appends_to_a_live_one_and_a_cold_store_reads_it()
    {
        const string payload = """{"n":3}""";
        using var path = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        using var a = Open(path, keys, "a-");
        using var b = Open(path, keys, "b-");
        b.Append(Note("s", """{"n":1}"""));
        b.Append(Note("t", """{"n":2}"""));
        a.Maintenance.ShredStreamKey("t");

        var appended = b.Append(Note("s", payload));

        using var c = Open(path, keys, "c-");
        c.ReadBySequence(appended.Sequence)!.Payload.Should().Be(payload);
    }

    [Fact]
    public void R14_A_revokes_the_key_encryption_key_of_a_stream_B_minted_and_B_is_then_refused()
    {
        using var path = new TempDbPath();
        var vault = new LookupVault();
        var keys = vault.Provider();
        var kekName = SqliteEventStore.ScopeKekName("s");
        using var a = Open(path, keys, "a-");
        using var b = Open(path, keys, "b-");
        b.Append(Note("s", """{"n":1}"""));
        SqliteRaw.ReadWrapCodec(Raw(path), "s").Should().Be(KekDoubleWrapCodec, "B escrowed the stream's key");
        vault.Has(kekName).Should().BeTrue();

        a.Maintenance.ShredStreamKey("s");

        vault.Has(kekName).Should().BeFalse("A's shred revokes the key-encryption key B minted");
        var append = () => b.Append(Note("s", """{"n":2}"""));
        append.Should().Throw<InvalidOperationException>().WithMessage("*crypto-shredded*");
    }

    [Fact]
    public void R15_a_stream_A_sealed_before_any_write_refuses_B_and_revokes_nothing()
    {
        using var path = new TempDbPath();
        var kms = new CountingRevocableKeyProvider();
        using var a = Open(path, kms, "a-");
        using var b = Open(path, kms, "b-");
        a.Maintenance.ShredStreamKey("s");

        var append = () => b.Append(Note("s", """{"n":1}"""));

        append.Should().Throw<InvalidOperationException>().WithMessage("*crypto-shredded*");
        SqliteRaw.ReadWrapCodec(Raw(path), "s").Should().NotBe(KekDoubleWrapCodec, "a seal escrows no key");
        kms.Revoked.Should().BeEmpty();
    }

    [Fact]
    public void R16_with_a_one_entry_key_cache_B_appends_across_live_streams_and_is_refused_on_a_shredded_one()
    {
        string[] first = ["""{"n":1}""", """{"n":2}""", """{"n":3}""", """{"n":4}"""];
        using var path = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        using var a = Open(path, keys, "a-");
        var oneEntryCache = new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            DataKeyCacheCapacity = 1,
        };
        using var b = Open(oneEntryCache, keys, "b-");

        // Each scope change evicts the other scope's key inside the one transaction.
        b.Append([Note("s", first[0]), Note("t", first[1]), Note("s", first[2]), Note("t", first[3])]);
        using (var c = Open(path, keys, "c-"))
            c.ReadFrom(0).Select(e => e.Payload).Should().Equal(first);

        a.Maintenance.ShredStreamKey("t");
        var before = b.LastSequence;
        var batch = () => b.Append([Note("s", """{"n":5}"""), Note("t", """{"n":6}""")]);

        batch.Should().Throw<InvalidOperationException>().WithMessage("*crypto-shredded*");
        b.LastSequence.Should().Be(before, "a batch holding a shredded stream commits nothing");
    }

    [Fact]
    public void R17_appends_on_B_under_a_cached_live_key_fetch_no_key_encryption_key()
    {
        using var path = new TempDbPath();
        var kms = new CountingRevocableKeyProvider();
        using var b = Open(path, kms, "b-");
        b.Append(Note("s", """{"n":1}"""));
        kms.ResetCounts();

        for (var n = 2; n <= 4; n++)
            b.Append(Note("s", $$"""{"n":{{n}}}"""));

        kms.FetchesOf(SqliteEventStore.ScopeKekName("s")).Should().Be(0, "a live cached key needs no unwrap");
    }

    [Fact]
    public void R18_with_a_one_entry_key_cache_appends_under_a_cached_live_label_fetch_no_key_encryption_key()
    {
        using var path = new TempDbPath();
        var kms = new CountingRevocableKeyProvider();
        var oneEntryCache = new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            DataKeyCacheCapacity = 1,
        };
        using var b = Open(oneEntryCache, kms, "b-");
        var pair = new PayloadKeyScope("s", "p");

        // The first append mints the stream's key and then the label's, so the label's key is the one cached entry.
        b.Append(Note("s", """{"n":1}""", keyScope: "p"));
        kms.ResetCounts();

        for (var n = 2; n <= 4; n++)
            b.Append(Note("s", $$"""{"n":{{n}}}""", keyScope: "p"));

        kms.FetchesOf(pair.KekName).Should().Be(0, "the label's key is cached and its row is live");
        kms.FetchesOf(SqliteEventStore.ScopeKekName("s")).Should().Be(0, "a live stream row is checked without its key");
    }

    [Fact]
    public void R19_the_shreds_key_row_read_runs_while_its_connection_holds_the_write_lock()
    {
        using var path = new TempDbPath();
        var keys = new LookupVault().Provider();
        var noWait = new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true, BusyTimeoutMs = 0 };
        using var rival = new SqliteConnectionFactory(noWait).Open();

        // Each key-row SELECT A's connections start while the shred runs, observed as it begins: whether its connection
        // is inside a transaction, and whether the rival can take the write lock at that moment.
        var shredding = false;
        var reads = new List<(bool InTransaction, int RivalBegin)>();
        var traced = new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            OnConnectionOpened = connection => SQLitePCL.raw.sqlite3_trace(connection.Handle!, (object _, string sql) =>
            {
                if (shredding && sql.Contains("FROM stream_keys", StringComparison.Ordinal)
                    && sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
                    reads.Add((SQLitePCL.raw.sqlite3_get_autocommit(connection.Handle!) == 0, TryBeginImmediate(rival)));
            }, null),
        };
        using var a = Open(traced, keys, "a-");
        using var b = Open(path, keys, "b-");
        b.Append(Note("s", """{"n":1}"""));

        shredding = true;
        a.Maintenance.ShredStreamKey("s");
        shredding = false;

        reads.Should().NotBeEmpty("the shred reads the scope's key row");
        reads.Should().AllBeEquivalentTo((InTransaction: true, RivalBegin: SQLitePCL.raw.SQLITE_BUSY),
            "each read runs inside the shred's IMMEDIATE transaction");
    }

    // A revocable in-memory key service: the same key for a name on every fetch, so every store on the file unwraps what
    // another wrapped; a fetch count per name; and a record of every revocation asked of it.
    private sealed class CountingRevocableKeyProvider : IRevocableKeyProvider
    {
        private readonly Dictionary<string, int> _fetches = new(StringComparer.Ordinal);

        public List<string> Revoked { get; } = [];

        public bool CanRevoke => true;

        public byte[] GetOrCreateKey(string name, int sizeInBytes = 32)
        {
            _fetches[name] = FetchesOf(name) + 1;
            return RecordingKeyProvider.DeterministicKey(name, sizeInBytes);
        }

        public void RevokeKey(string name) => Revoked.Add(name);

        public int FetchesOf(string name) => _fetches.GetValueOrDefault(name);

        public void ResetCounts() => _fetches.Clear();
    }
}
