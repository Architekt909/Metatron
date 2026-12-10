using System.Security.Cryptography;
using System.Text.Json;
using Metatron.Maintenance;
using Metatron.Projections;
using Metatron.Security;
using Metatron.Serialization;
using Metatron.Snapshots;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests.Scenarios;

/// <summary>
/// Exhaustive consumer-misuse + adversarial battery: every realistic AND hostile way a
/// consumer can drive the PUBLIC surface — intended, rare, erroneous, bugged, malevolent — asserting the ACTUAL
/// behavior (a typed, loud failure with asserted message content, OR documented graceful handling). Entry is
/// always through the public seam, on a SYNTHETIC domain (never a real consumer's types), so the foundation
/// stays domain-agnostic (ADR-0001). Complements <see cref="ConsumerScenarioTests"/> (the happy-path lens):
/// this file is the unhappy/edge/adversarial lens. Anything potentially hanging carries a bounded timeout.
/// </summary>
public sealed class MisusePathTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static InMemoryEventLog NewInMemory() => new(new ManualClock(Origin), new MonotonicIdGenerator());

    private static EventData Data(string stream = "s", string kind = "k", string payload = "{}", int schema = 1) =>
        new() { StreamId = stream, Kind = kind, Payload = payload, SchemaVersion = schema };

    private static TempEventStore NewStore() => new(new ManualClock(Origin), new MonotonicIdGenerator());

    // ════════════════════════════════════════════════════════════════════════════════════════════════════
    //  DISPOSAL — use-after-dispose must be a typed ObjectDisposedException (NOT a raw vendor error), and
    //  double-dispose must be idempotent.
    // ════════════════════════════════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Appending_to_a_disposed_store_throws_a_typed_object_disposed_error_not_a_raw_driver_error()
    {
        var temp = NewStore();
        temp.Store.Append(Data());
        temp.Dispose();

        var append = () => temp.Store.Append(Data());

        // Must be the .NET-standard typed signal naming the store — never the raw vendor
        // "BeginTransaction can only be called when the connection is open.", which says nothing about disposal.
        append.Should().Throw<ObjectDisposedException>()
            .Which.Message.Should().Contain(nameof(SqliteEventStore));
    }

    [Fact]
    public void Expected_version_appending_to_a_disposed_store_throws_object_disposed()
    {
        var temp = NewStore();
        temp.Store.Append(Data());
        temp.Dispose();

        var append = () => temp.Store.Append(Data(), expectedStreamVersion: 0);

        append.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void Reading_a_disposed_store_throws_a_typed_object_disposed_error_not_a_misleading_no_such_table()
    {
        var temp = NewStore();
        temp.Store.Append(Data());
        temp.Dispose();

        // Every read seam. A raw SqliteException "no such table: events" here would be untyped AND would
        // misdirect debugging toward database corruption rather than "you disposed the store".
        var seams = new (string Name, Action Act)[]
        {
            ("LastSequence", () => _ = temp.Store.LastSequence),
            ("ReadFrom", () => temp.Store.ReadFrom(0)),
            ("ReadFrom(limit)", () => temp.Store.ReadFrom(0, 10)),
            ("ReadStream", () => temp.Store.ReadStream("s")),
            ("ReadLatest", () => temp.Store.ReadLatest(1)),
            ("ReadStreamLatest", () => temp.Store.ReadStreamLatest("s", 1)),
            ("ReadByCorrelation", () => temp.Store.ReadByCorrelation("c")),
            ("ReadById", () => temp.Store.ReadById("evt-1")),
            ("ReadBySequence", () => temp.Store.ReadBySequence(1)),
            ("StreamVersion", () => temp.Store.StreamVersion("s")),
            ("VerifyIntegrity", () => temp.Store.VerifyIntegrity()),
        };

        foreach (var (name, act) in seams)
            act.Should().Throw<ObjectDisposedException>($"{name} on a disposed store must be typed")
                .Which.Message.Should().Contain(nameof(SqliteEventStore));
    }

    [Fact]
    public async Task Streaming_a_disposed_store_throws_a_typed_object_disposed_error_on_the_first_read()
    {
        var temp = NewStore();
        temp.Store.Append(Data(stream: "s") with { CorrelationId = "c" });
        temp.Dispose();

        // The async reads are lazy: the call itself only builds the stream, and the first MoveNextAsync runs the
        // first page read, which is where the disposal check has to fire.
        var seams = new (string Name, Func<IAsyncEnumerable<EventEnvelope>> Open)[]
        {
            ("ReadFromAsync", () => temp.Store.ReadFromAsync()),
            ("ReadStreamAsync", () => temp.Store.ReadStreamAsync("s")),
            ("ReadByCorrelationAsync", () => temp.Store.ReadByCorrelationAsync("c")),
        };

        foreach (var (name, open) in seams)
        {
            var firstRead = async () =>
            {
                await using var events = open().GetAsyncEnumerator();
                await events.MoveNextAsync();
            };

            (await firstRead.Should().ThrowAsync<ObjectDisposedException>($"{name} on a disposed store must be typed"))
                .Which.Message.Should().Contain(nameof(SqliteEventStore));
        }
    }

    [Fact]
    public void Maintenance_on_a_disposed_store_throws_object_disposed()
    {
        // Payload encryption is on, through a revocable provider, so the key seams (shred, revoke) get past their
        // configuration refusals ("encryption is not configured", "the provider cannot revoke") and reach the
        // disposal check this test is about. The keys are cached per name, as a real keystore would.
        var keys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var revocable = new DelegateKeyProvider(
            (name, size) => keys.TryGetValue(name, out var key) ? key : keys[name] = RandomNumberGenerator.GetBytes(size),
            name => keys.Remove(name));
        var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator(), payloadKeyProvider: revocable);
        temp.Store.Append(Data());
        var maintenance = temp.Store.Maintenance; // capture the door before disposal
        temp.Dispose();

        var seams = new (string Name, Action Act)[]
        {
            ("RewritePayload", () => maintenance.RewritePayload(1, "{}")),
            ("RewritePayloads", () => maintenance.RewritePayloads([new(1, "{}")])),
            ("TruncateBelow", () => maintenance.TruncateBelow(1, 0)),
            ("GetStorageStats", () => maintenance.GetStorageStats()),
            ("ShredStreamKey", () => maintenance.ShredStreamKey("s")),
            ("RevokeScopeKey", () => maintenance.RevokeScopeKey("s")),
            ("ArchiveSegment", () => maintenance.ArchiveSegment(1, 1, allowPlaintextExport: true)),
        };

        foreach (var (name, act) in seams)
            act.Should().Throw<ObjectDisposedException>($"{name} on a disposed store must be typed");
    }

    [Fact]
    public void Double_dispose_is_idempotent_and_never_throws()
    {
        // The fixture's own Dispose disposes the store a third time and then deletes the temp database.
        using var temp = NewStore();
        temp.Store.Append(Data());

        var twice = () =>
        {
            temp.Store.Dispose();
            temp.Store.Dispose();
        };

        twice.Should().NotThrow();
    }

    [Fact]
    public void A_disposed_store_releases_the_file_lock_so_a_fresh_store_can_reopen_the_same_database()
    {
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true };

        using (var first = new SqliteEventStore(new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator()))
            first.Append(Data());

        // The first store is disposed: a second open of the SAME file must succeed and see the durable row,
        // proving the file unlocked deterministically on dispose (the IDisposable contract). The second
        // generator uses a distinct id prefix so its append's opaque id can't collide with the first's
        // (both default generators restart at evt-1 — an id-uniqueness collision, unrelated to the lock).
        using var second = new SqliteEventStore(new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator("reopen-"));
        second.LastSequence.Should().Be(1);
        second.Append(Data(stream: "s2")).Sequence.Should().Be(2);
    }

    // ════════════════════════════════════════════════════════════════════════════════════════════════════
    //  NULL ARGUMENTS — every public entry that takes a reference type guards null with a typed throw.
    //  The append and read ports' null guards belong to the store contract (EventStoreContractTests, both
    //  implementations); this section covers the replayer, the projection registry, the in-memory snapshot,
    //  checkpoint and config stores, SegmentArchive and the SQLite store constructor.
    // ════════════════════════════════════════════════════════════════════════════════════════════════════

    [Fact]
    public void The_replayer_rejects_a_null_log_and_every_rebuild_entry_rejects_its_null_arguments()
    {
        ((Action)(() => _ = new Replayer(null!))).Should().Throw<ArgumentNullException>().WithParameterName("log");

        var replayer = new Replayer(NewInMemory());
        ((Action)(() => replayer.Rebuild(null!))).Should().Throw<ArgumentNullException>().WithParameterName("projection");
        ((Action)(() => replayer.RebuildAll(null!))).Should().Throw<ArgumentNullException>().WithParameterName("projections");
        ((Action)(() => replayer.RebuildTo(null!, 0))).Should().Throw<ArgumentNullException>().WithParameterName("projection");
        // A negative target names no point in the log; sequence 0 (the empty state) is the lowest legal target.
        ((Action)(() => replayer.RebuildTo(new SummingProjection(), -1))).Should().Throw<ArgumentOutOfRangeException>();
        ((Action)(() => replayer.RebuildFromSnapshot(null!, new InMemorySnapshotStore()))).Should().Throw<ArgumentNullException>().WithParameterName("projection");
        ((Action)(() => replayer.RebuildFromSnapshot(new SummingProjection(), null!))).Should().Throw<ArgumentNullException>().WithParameterName("snapshots");
        ((Action)(() => replayer.RebuildEphemeral<SummingProjection>(null!, 0))).Should().Throw<ArgumentNullException>().WithParameterName("projectionFactory");
    }

    [Fact]
    public void A_projection_factory_that_returns_null_is_a_loud_error_never_a_null_projection()
    {
        var replayer = new Replayer(NewInMemory());

        var ephemeral = () => replayer.RebuildEphemeral<SummingProjection>(() => null!, 0);

        ephemeral.Should().Throw<InvalidOperationException>().WithMessage("*factory returned null*");
    }

    [Fact]
    public void The_projection_registry_rejects_a_null_projection_and_a_duplicate_name()
    {
        var registry = new ProjectionRegistry().Register(new SummingProjection());

        ((Action)(() => registry.Register(null!))).Should().Throw<ArgumentNullException>().WithParameterName("projection");
        // A second projection under the same Name is a configuration error named by the message.
        ((Action)(() => registry.Register(new SummingProjection())))
            .Should().Throw<ArgumentException>().WithMessage("*test.sum*already registered*");
        // The refused registrations leave the registry exactly as it was.
        registry.Projections.Should().ContainSingle().Which.Name.Should().Be("test.sum");
    }

    [Fact]
    public void The_in_memory_stores_reject_null_or_empty_keys_and_null_values()
    {
        var snapshots = new InMemorySnapshotStore();
        var checkpoints = new InMemoryCheckpointStore();
        var config = new InMemoryConfigStore();

        ((Action)(() => snapshots.Save(null!))).Should().Throw<ArgumentNullException>();
        ((Action)(() => snapshots.TryLoadLatest(""))).Should().Throw<ArgumentException>();
        ((Action)(() => snapshots.List(null!))).Should().Throw<ArgumentException>();
        ((Action)(() => checkpoints.GetPosition(""))).Should().Throw<ArgumentException>();
        ((Action)(() => checkpoints.SetPosition("p", -1))).Should().Throw<ArgumentOutOfRangeException>();
        ((Action)(() => config.Set("k", null!))).Should().Throw<ArgumentNullException>();
        ((Action)(() => config.TryGet("", out _))).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Segment_archive_read_rejects_a_null_or_empty_path()
    {
        ((Action)(() => SegmentArchive.Read(null!))).Should().Throw<ArgumentException>();
        ((Action)(() => SegmentArchive.Read(""))).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Opening_a_store_with_an_empty_data_source_or_null_clock_or_ids_is_rejected_up_front()
    {
        ((Action)(() => _ = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = "" })))
            .Should().Throw<ArgumentException>().WithMessage("*DataSource is required*");

        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = ":memory:" });
        ((Action)(() => _ = new SqliteEventStore(null!, new ManualClock(Origin), new MonotonicIdGenerator())))
            .Should().Throw<ArgumentNullException>().WithParameterName("factory");
        ((Action)(() => _ = new SqliteEventStore(factory, null!, new MonotonicIdGenerator())))
            .Should().Throw<ArgumentNullException>().WithParameterName("clock");
        ((Action)(() => _ = new SqliteEventStore(factory, new ManualClock(Origin), null!)))
            .Should().Throw<ArgumentNullException>().WithParameterName("ids");
    }

    [Fact]
    public void Maintenance_rejects_null_or_empty_arguments_with_typed_throws()
    {
        using var temp = NewStore();
        temp.Store.Append(Data());

        ((Action)(() => temp.Store.Maintenance.RewritePayload(1, null!)))
            .Should().Throw<ArgumentNullException>().WithParameterName("newPayload");
        ((Action)(() => temp.Store.Maintenance.RewritePayloads(null!)))
            .Should().Throw<ArgumentNullException>().WithParameterName("rewrites");
        // ShredStreamKey guards the scope BEFORE checking whether encryption is configured.
        ((Action)(() => temp.Store.Maintenance.ShredStreamKey(null!))).Should().Throw<ArgumentException>();
        ((Action)(() => temp.Store.Maintenance.ShredStreamKey(""))).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void An_empty_or_whitespace_payload_is_opaque_so_it_round_trips_verbatim()
    {
        // The PAYLOAD stays fully opaque (ADR-0001): empty or whitespace is the consumer's bookkeeping, not a
        // Metatron error — it comes back byte-identical. (StreamId/Kind, by contrast, must be non-blank;
        // their rejection is asserted by the store contract, EventStoreContractTests.Append_rejects_a_null_blank_or_whitespace_stream_id_or_kind.)
        var log = NewInMemory();
        var weird = new EventData { StreamId = "s", Kind = "k", Payload = "   ", SchemaVersion = 0 };

        var stamped = log.Append(weird);
        var read = log.ReadStream("s").Single();

        read.Payload.Should().Be("   ");
        read.SchemaVersion.Should().Be(0);
        read.Sequence.Should().Be(stamped.Sequence);

        // An empty payload is equally opaque and equally accepted.
        log.Append(new EventData { StreamId = "s", Kind = "k", Payload = "", SchemaVersion = 0 });
        var all = log.ReadStream("s");
        all[^1].Payload.Should().BeEmpty();
    }

    [Fact]
    public void Sqlite_also_stores_an_empty_payload_verbatim_with_a_valid_stream_and_kind()
    {
        using var temp = NewStore();
        var weird = new EventData { StreamId = "s", Kind = "k", Payload = "", SchemaVersion = 0 };

        temp.Store.Append(weird);
        var read = temp.Store.ReadStream("s").Single();

        read.Payload.Should().BeEmpty();
        temp.Store.VerifyIntegrity().IsValid.Should().BeTrue("an opaque empty payload does not break the chain");
    }

    // ════════════════════════════════════════════════════════════════════════════════════════════════════
    //  afterSequence BOUNDARIES — negative, zero, past-the-head, long.MaxValue. (The store contract,
    //  EventStoreContractTests, covers the exclusive cursor and the limit and count bounds on both
    //  implementations; this adds the extreme cursor values, on both, asserted as identical.)
    // ════════════════════════════════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Reads_at_extreme_after_sequence_boundaries_behave_identically_on_both_implementations()
    {
        var mem = NewInMemory();
        using var temp = NewStore();
        for (var i = 1; i <= 3; i++)
        {
            var d = Data(payload: $$"""{"n":{{i}}}""");
            mem.Append(d);
            temp.Store.Append(d);
        }

        foreach (var log in new IEventLog[] { mem, temp.Store })
        {
            // Negative cursor: every event has sequence > -1, so the whole log comes back (the WHERE is
            // sequence > afterSequence with no lower clamp — negative is simply "before the first").
            log.ReadFrom(-1).Should().HaveCount(3);
            log.ReadFrom(long.MinValue).Should().HaveCount(3);
            // afterSequence == 0 is the documented "read everything".
            log.ReadFrom(0).Should().HaveCount(3);
            // Exactly at the head: nothing is strictly greater.
            log.ReadFrom(3).Should().BeEmpty();
            // Past the head and at long.MaxValue: empty, never an error.
            log.ReadFrom(4).Should().BeEmpty();
            log.ReadFrom(long.MaxValue).Should().BeEmpty();
            // Bounded variants at the extremes.
            log.ReadFrom(-1, int.MaxValue).Should().HaveCount(3);
            log.ReadFrom(long.MaxValue, 10).Should().BeEmpty();
            log.ReadStream("s", -1).Should().HaveCount(3);
            log.ReadStream("s", long.MaxValue).Should().BeEmpty();
        }
    }
}
