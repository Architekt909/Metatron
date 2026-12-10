using System.Globalization;
using System.Runtime.CompilerServices;
using Metatron.Maintenance;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// A stream id that holds U+0000 or an unpaired UTF-16 surrogate is refused by
/// <see cref="EventData.ValidateStreamId"/>, by the append overloads of both stores and by the four erasure calls,
/// before anything is written, with the offending code unit and its UTF-16 index. Other ids stay accepted, and a
/// database the 0.55.7 build wrote with such ids still opens, reads and verifies.
/// </summary>
public sealed class StreamIdValidationTests
{
    private static readonly DateTimeOffset Origin = new(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);

    // The text a refused id carries around its offending unit. A refusal message must not echo it.
    private const string Marker = "mk";

    private const string FixtureName = "stream-ids-0.55.7.db";

    // A refused id, with the code unit and UTF-16 index its refusal reports.
    private sealed record RefusedId(string Id, char Unit, int Index);

    // Each id is built here and reaches a theory only by its printable name, so no NUL or lone surrogate passes through
    // xUnit's argument serialization or into a test report.
    private static readonly Dictionary<string, RefusedId> Refused = new(StringComparer.Ordinal)
    {
        ["NUL inside"] = new(Marker + "-\0y", '\0', 3),
        ["NUL alone"] = new("\0", '\0', 0),
        ["high surrogate at the end"] = new(Marker + "-\uD83D", '\uD83D', 3),
        ["low surrogate first"] = new("\uDE00" + Marker, '\uDE00', 0),
        ["high surrogate before a pair"] = new("\uD83D\uD83D\uDE00", '\uD83D', 0),
        ["D800 alone"] = new("\uD800", '\uD800', 0),
        ["DFFF alone"] = new("\uDFFF", '\uDFFF', 0),
    };

    // Ids at and around the refused set that stay accepted: U+FFFD, U+FFFF, a control character other than U+0000,
    // well-formed pairs (the range's first and last pair among them), and the units just outside U+D800 to U+DFFF.
    private static readonly Dictionary<string, string> Accepted = new(StringComparer.Ordinal)
    {
        ["FFFD after text"] = "s-\uFFFD",
        ["FFFF alone"] = "\uFFFF",
        ["0001 inside"] = "a\u0001b",
        ["pair D83D DE00"] = "\uD83D\uDE00",
        ["pair D835 DD38"] = "\uD835\uDD38",
        ["pair D800 DC00"] = "\uD800\uDC00",
        ["pair DBFF DFFF"] = "\uDBFF\uDFFF",
        ["D7FF alone"] = "\uD7FF",
        ["E000 alone"] = "\uE000",
    };

    private static readonly string[] StoreNames = [nameof(SqliteEventStore), nameof(InMemoryEventLog)];

    private static readonly Dictionary<string, Func<StoreUnderTest, EventData, Task>> AppendRoads = new(StringComparer.Ordinal)
    {
        ["Append(data)"] = (store, data) => Task.FromResult(store.Writer.Append(data)),
        ["Append(data, 0)"] = (store, data) => Task.FromResult(store.Writer.Append(data, 0)),
        ["Append([data])"] = (store, data) => Task.FromResult(store.Writer.Append([data])),
        ["AppendAsync(data)"] = (store, data) => store.AsyncWriter.AppendAsync(data),
    };

    // Each erasure call, with the name of the parameter its refusal reports.
    private static readonly Dictionary<string, (Action<ICompactionMaintenance, string> Call, string ParamName)> Doors = new(StringComparer.Ordinal)
    {
        [nameof(ICompactionMaintenance.ShredStreamKey)] = ((maintenance, id) => maintenance.ShredStreamKey(id), "scope"),
        [nameof(ICompactionMaintenance.RevokeScopeKey)] = ((maintenance, id) => maintenance.RevokeScopeKey(id), "scope"),
        [nameof(ICompactionMaintenance.ShredKeyScope)] = ((maintenance, id) => maintenance.ShredKeyScope(id, "pii"), "streamId"),
        [nameof(ICompactionMaintenance.RevokeKeyScope)] = ((maintenance, id) => maintenance.RevokeKeyScope(id, "pii"), "streamId"),
    };

    // The fixture's events in append order, as the 0.55.7 build received them.
    private static readonly EventData[] FixtureEvents =
    [
        Note("x\0y", """{"n":1}""", idempotencyKey: "order-1"),
        Note("x\0y", """{"n":2}"""),
        Note("s-\uD83D", """{"n":3}"""),
        Note("s-\uD83D", """{"n":4}"""),
        Note("plain", """{"n":5}"""),
    ];

    public static TheoryData<string, string, string> RefusedIdOnEachStoreAndRoad()
    {
        var rows = new TheoryData<string, string, string>();
        foreach (var id in Refused.Keys)
        {
            foreach (var store in StoreNames)
            {
                foreach (var road in AppendRoads.Keys)
                    rows.Add(id, store, road);
            }
        }

        return rows;
    }

    public static TheoryData<string, string> AcceptedIdOnEachStore()
    {
        var rows = new TheoryData<string, string>();
        foreach (var id in Accepted.Keys)
        {
            foreach (var store in StoreNames)
                rows.Add(id, store);
        }

        return rows;
    }

    public static TheoryData<string, string> RefusedIdAtEachDoor()
    {
        var rows = new TheoryData<string, string>();
        foreach (var id in Refused.Keys)
        {
            foreach (var door in Doors.Keys)
                rows.Add(id, door);
        }

        return rows;
    }

    public static TheoryData<string> StoreNameRows() => Rows(StoreNames);

    public static TheoryData<string> DoorNames() => Rows(Doors.Keys);

    public static TheoryData<string> RefusedIdNames() => Rows(Refused.Keys);

    public static TheoryData<string> AcceptedIdNames() => Rows(Accepted.Keys);

    private static TheoryData<string> Rows(IEnumerable<string> names)
    {
        var rows = new TheoryData<string>();
        foreach (var name in names)
            rows.Add(name);
        return rows;
    }

    private static EventData Note(string stream, string payload, string? idempotencyKey = null) =>
        new() { StreamId = stream, Kind = "stream.note", Payload = payload, SchemaVersion = 1, IdempotencyKey = idempotencyKey };

    private static SqliteDatabaseOptions Options(string dbFile, bool readOnly = false) =>
        new() { DataSource = dbFile, Pooling = false, AllowUnencryptedAtRest = true, ReadOnly = readOnly };

    private static SqliteEventStore OpenSqlite(SqliteDatabaseOptions options, IKeyProvider payloadProvider, IIdGenerator? ids = null) =>
        new(new SqliteConnectionFactory(options), new ManualClock(Origin), ids ?? new MonotonicIdGenerator(), payloadKeyProvider: payloadProvider);

    private static string UnitText(char unit) => "U+" + ((int)unit).ToString("X4", CultureInfo.InvariantCulture);

    // The append refusal: the field, the offending unit and its index, and never the id itself.
    private static void ShouldBeAppendRefusal(ArgumentException refusal, RefusedId id)
    {
        refusal.ParamName.Should().Be("data");
        refusal.Message.Should().Contain("EventData.StreamId")
            .And.Contain(UnitText(id.Unit))
            .And.Contain("index " + id.Index.ToString(CultureInfo.InvariantCulture))
            .And.NotContain(Marker, "a refusal names the unit and its index, never the id");
    }

    // The refusal of EventData.ValidateStreamId, which each erasure call makes: the caller's parameter, the offending
    // unit and its index, and never the id itself.
    private static void ShouldBeStreamIdRefusal(Exception? refusal, string paramName, RefusedId id)
    {
        var argument = refusal.Should().BeOfType<ArgumentException>().Which;
        argument.ParamName.Should().Be(paramName);
        argument.Message.Should().Contain(UnitText(id.Unit))
            .And.Contain("index " + id.Index.ToString(CultureInfo.InvariantCulture))
            .And.NotContain(Marker, "a refusal names the unit and its index, never the id");
    }

    // Each row of the key table, read through a connection of its own: its scope as SQLite's quote() renders it (a
    // stream's TEXT scope and a labelled pair's BLOB scope alike) and whether its wrapped key is NULL (a tombstone).
    private static List<string> KeyRows(string dbFile)
    {
        using var connection = new SqliteConnectionFactory(Options(dbFile)).Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT quote(scope) || ' tombstone=' || (wrapped_key IS NULL) FROM stream_keys ORDER BY 1;";
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
            rows.Add(reader.GetString(0));
        return rows;
    }

    private static string FixturePath([CallerFilePath] string callerFile = "") =>
        Path.Combine(Path.GetDirectoryName(callerFile)!, "Fixtures", "LegacyDatabases", FixtureName);

    // A temp copy of the committed fixture, so a test that writes never changes the committed file.
    private static TempDbPath CopyOfFixture()
    {
        var fixture = FixturePath();
        File.Exists(fixture).Should().BeTrue($"the fixture {FixtureName} is committed beside the other legacy databases");
        var temp = new TempDbPath();
        File.Copy(fixture, temp.DbFile, overwrite: true);
        return temp;
    }

    // One store under test, with the key names its payload provider holds (the in-memory log holds none).
    private sealed class StoreUnderTest : IDisposable
    {
        private readonly TempDbPath? _path;
        private readonly SqliteEventStore? _sqlite;
        private readonly LookupVault? _vault;

        private StoreUnderTest(IEventWriter writer, IAsyncEventWriter asyncWriter, IEventLog log, TempDbPath? path = null, SqliteEventStore? sqlite = null, LookupVault? vault = null)
        {
            Writer = writer;
            AsyncWriter = asyncWriter;
            Log = log;
            _path = path;
            _sqlite = sqlite;
            _vault = vault;
        }

        public IEventWriter Writer { get; }

        public IAsyncEventWriter AsyncWriter { get; }

        public IEventLog Log { get; }

        public IReadOnlyCollection<string> KeyNames => _vault?.Names ?? [];

        public static StoreUnderTest Open(string name)
        {
            if (name == nameof(InMemoryEventLog))
            {
                var log = new InMemoryEventLog(new ManualClock(Origin), new MonotonicIdGenerator());
                return new StoreUnderTest(log, log, log);
            }

            var path = new TempDbPath();
            var vault = new LookupVault();
            var store = OpenSqlite(Options(path.DbFile), vault.Provider());
            return new StoreUnderTest(store, store, store, path, store, vault);
        }

        public void Dispose()
        {
            _sqlite?.Dispose();
            _path?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(RefusedIdOnEachStoreAndRoad))]
    public async Task R01_A_stream_id_holding_NUL_or_an_unpaired_surrogate_is_refused_by_the_append_overloads_before_anything_is_written(
        string idName, string storeName, string roadName)
    {
        var id = Refused[idName];
        using var store = StoreUnderTest.Open(storeName);
        var keyNamesBefore = store.KeyNames.ToList();

        Func<Task> append = () => AppendRoads[roadName](store, Note(id.Id, """{"n":1}"""));

        var refusal = (await append.Should().ThrowExactlyAsync<ArgumentException>()).Which;
        ShouldBeAppendRefusal(refusal, id);
        store.Log.LastSequence.Should().Be(0, "a refused append writes nothing");
        store.KeyNames.Should().BeEquivalentTo(keyNamesBefore, "a refused append mints no key");
    }

    [Theory]
    [MemberData(nameof(StoreNameRows))]
    public void R02_A_batch_with_one_refused_id_after_a_good_one_is_refused_whole_and_mints_no_key(string storeName)
    {
        var refused = Refused["high surrogate at the end"];
        using var store = StoreUnderTest.Open(storeName);
        var keyNamesBefore = store.KeyNames.ToList();

        var append = () => store.Writer.Append([Note("good", """{"n":1}"""), Note(refused.Id, """{"n":2}""")]);

        ShouldBeAppendRefusal(append.Should().ThrowExactly<ArgumentException>().Which, refused);
        store.Log.LastSequence.Should().Be(0, "the batch is all or nothing");
        store.KeyNames.Should().BeEquivalentTo(keyNamesBefore, "no key is minted for the good item of a refused batch");
    }

    // BOUNDARY: holds before the change and must keep holding.
    [Theory]
    [MemberData(nameof(AcceptedIdOnEachStore))]
    public void R03_Other_ids_at_the_edges_of_the_refused_set_are_appended_and_read_back_exactly(string idName, string storeName)
    {
        var id = Accepted[idName];
        using var store = StoreUnderTest.Open(storeName);

        store.Writer.Append(Note(id, """{"n":1}"""));

        var read = store.Log.ReadStream(id).Should().ContainSingle().Which;
        read.StreamId.Should().Be(id);
        read.Payload.Should().Be("""{"n":1}""");
    }

    [Theory]
    [MemberData(nameof(RefusedIdAtEachDoor))]
    public void R04_An_erasure_call_refuses_such_an_id_and_writes_and_revokes_no_key(string idName, string doorName)
    {
        var id = Refused[idName];
        var (call, paramName) = Doors[doorName];
        using var path = new TempDbPath();
        var provider = new RecordingRevocableKeyProvider();
        using var store = OpenSqlite(Options(path.DbFile), provider);
        store.Append(Note("live", """{"live":true}"""));
        var keyRowsBefore = KeyRows(path.DbFile);

        var refusal = Record.Exception(() => call(store.Maintenance, id.Id));

        ShouldBeStreamIdRefusal(refusal, paramName, id);
        KeyRows(path.DbFile).Should().Equal(keyRowsBefore, "a refused erasure writes no key row, so no tombstone");
        provider.LastRevokedName.Should().BeNull("a refused erasure revokes no key");
        store.ReadStream("live").Should().ContainSingle().Which.Payload.Should().Be("""{"live":true}""");
    }

    [Fact]
    public void R05_A_shred_of_a_long_id_that_starts_with_a_live_stream_name_and_NUL_is_refused_and_that_stream_still_reads()
    {
        // The NUL follows "x", the name of a live stream, and 600 ASCII units follow the NUL.
        var longId = new RefusedId("x\0" + string.Concat(Enumerable.Repeat(Marker, 300)), '\0', 1);
        using var path = new TempDbPath();
        var vault = new LookupVault();
        using var store = OpenSqlite(Options(path.DbFile), vault.Provider());
        store.Append(Note("x", """{"live":true}"""));

        var refusal = Record.Exception(() => store.Maintenance.ShredStreamKey(longId.Id));

        store.ReadStream("x").Should().ContainSingle().Which.Payload
            .Should().Be("""{"live":true}""", "the shred of another id leaves stream x readable");
        ShouldBeStreamIdRefusal(refusal, "scope", longId);
    }

    // BOUNDARY: holds before the change and must keep holding.
    [Fact]
    public void R06_The_erasure_calls_keep_their_rules_for_whitespace_null_and_empty_ids()
    {
        using var path = new TempDbPath();
        var vault = new LookupVault();
        using var store = OpenSqlite(Options(path.DbFile), vault.Provider());

        var whitespaceShred = () => store.Maintenance.ShredStreamKey("   ");
        whitespaceShred.Should().NotThrow("a whitespace-only scope stays shreddable");

        var whitespacePair = () => store.Maintenance.ShredKeyScope("  ", "pii");
        whitespacePair.Should().ThrowExactly<ArgumentException>().WithParameterName("streamId");

        var nullShred = () => store.Maintenance.ShredStreamKey(null!);
        nullShred.Should().ThrowExactly<ArgumentNullException>().WithParameterName("scope");

        var emptyShred = () => store.Maintenance.ShredStreamKey("");
        emptyShred.Should().ThrowExactly<ArgumentException>().WithParameterName("scope").WithMessage("*empty*");
    }

    // BOUNDARY: holds before the change and must keep holding.
    [Theory]
    [MemberData(nameof(DoorNames))]
    public void R07_A_read_only_store_refuses_an_erasure_call_as_read_only_before_it_judges_the_id(string doorName)
    {
        var (call, _) = Doors[doorName];
        using var path = new TempDbPath();
        var vault = new LookupVault();
        using (var writer = OpenSqlite(Options(path.DbFile), vault.Provider()))
            writer.Append(Note("live", """{"live":true}"""));
        using var store = OpenSqlite(Options(path.DbFile, readOnly: true), vault.Provider());

        var erase = () => call(store.Maintenance, Refused["NUL inside"].Id);

        erase.Should().ThrowExactly<StoreReadOnlyException>();
    }

    // R08 calls the rule through its public member. Each call passes a local named myId, so a ParamName of "myId" shows
    // that the name comes from the caller's argument expression, not from the member's own parameter.
    [Fact]
    public void R08a_ValidateStreamId_refuses_null_under_the_callers_argument_name()
    {
        string myId = null!;

        var validate = () => EventData.ValidateStreamId(myId);

        validate.Should().ThrowExactly<ArgumentNullException>().WithParameterName("myId");
    }

    [Fact]
    public void R08b_ValidateStreamId_refuses_an_empty_id_under_the_callers_argument_name()
    {
        var myId = "";

        var validate = () => EventData.ValidateStreamId(myId);

        validate.Should().ThrowExactly<ArgumentException>().WithParameterName("myId").WithMessage("*empty*");
    }

    [Theory]
    [MemberData(nameof(RefusedIdNames))]
    public void R08c_ValidateStreamId_refuses_each_id_an_append_refuses_with_its_unit_and_index(string idName)
    {
        var id = Refused[idName];
        var myId = id.Id;

        var refusal = Record.Exception(() => EventData.ValidateStreamId(myId));

        ShouldBeStreamIdRefusal(refusal, "myId", id);
    }

    [Theory]
    [MemberData(nameof(AcceptedIdNames))]
    public void R08d_ValidateStreamId_accepts_each_id_an_append_accepts(string idName)
    {
        var myId = Accepted[idName];

        var validate = () => EventData.ValidateStreamId(myId);

        validate.Should().NotThrow();
    }

    // BOUNDARY: holds before the change and must keep holding.
    [Fact]
    public void R09a_A_database_written_by_0_55_7_with_such_ids_still_reads_verifies_rewrites_and_appends()
    {
        using var copy = CopyOfFixture();
        // The fixture's event ids came from a MonotonicIdGenerator, so a new append here takes its id from another source.
        using var store = OpenSqlite(Options(copy.DbFile), new InMemoryKeyProvider(), new GuidIdGenerator());

        // The lone surrogate was stored as U+FFFD, so that stream reads back under "s-" + U+FFFD.
        store.ReadFrom(0).Select(e => (e.StreamId, e.Payload)).Should().Equal(
            ("x\0y", """{"n":1}"""),
            ("x\0y", """{"n":2}"""),
            ("s-\uFFFD", """{"n":3}"""),
            ("s-\uFFFD", """{"n":4}"""),
            ("plain", """{"n":5}"""));
        store.ReadStream("x\0y").Select(e => e.Payload).Should().Equal("""{"n":1}""", """{"n":2}""");

        var report = store.VerifyIntegrity();
        report.IsValid.Should().BeTrue($"the log the 0.55.7 build wrote verifies (failure: {report.Failure})");

        store.Maintenance.RewritePayload(1, """{"n":"rewritten"}""");
        store.ReadBySequence(1)!.Payload.Should().Be("""{"n":"rewritten"}""");

        store.Append(Note("s-\uFFFD", """{"n":6}"""));
        store.ReadStream("s-\uFFFD").Select(e => e.Payload).Should().Equal("""{"n":3}""", """{"n":4}""", """{"n":6}""");
    }

    [Fact]
    public void R09b_A_database_written_by_0_55_7_refuses_erasure_by_its_NUL_stream_id_and_that_stream_still_reads()
    {
        var nulId = new RefusedId("x\0y", '\0', 1);
        using var copy = CopyOfFixture();
        using var store = OpenSqlite(Options(copy.DbFile), new InMemoryKeyProvider());

        ShouldBeStreamIdRefusal(Record.Exception(() => store.Maintenance.ShredStreamKey(nulId.Id)), "scope", nulId);
        ShouldBeStreamIdRefusal(Record.Exception(() => store.Maintenance.RevokeScopeKey(nulId.Id)), "scope", nulId);
        store.ReadStream(nulId.Id).Select(e => e.Payload).Should().Equal("""{"n":1}""", """{"n":2}""");
    }

    // Writes Fixtures/LegacyDatabases/stream-ids-0.55.7.db: the 0.55.7 build's public append of FixtureEvents under payload
    // encryption with InMemoryKeyProvider, no page password. The committed file is its one run at 55d4db2.
    [Fact(Skip = "Fixture writer, kept to show how stream-ids-0.55.7.db was made; the committed file is its run at 0.55.7 (55d4db2).")]
    public void Fixture_writer_for_stream_ids_0_55_7()
    {
        var fixture = FixturePath();
        File.Exists(fixture).Should().BeFalse("the fixture is written once and committed verbatim");

        using var temp = new TempDbPath();
        using (var store = OpenSqlite(Options(temp.DbFile), new InMemoryKeyProvider()))
        {
            foreach (var data in FixtureEvents)
                store.Append(data);
        }

        File.Exists(temp.DbFile + "-wal").Should().BeFalse("the closed store leaves every event in the database file");
        File.Copy(temp.DbFile, fixture);
    }
}
