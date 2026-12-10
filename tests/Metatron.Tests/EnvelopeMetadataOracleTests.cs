using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Metatron.Tests.Golden;
using Metatron.Trace;

namespace Metatron.Tests;

/// <summary>
/// Envelope causality metadata (Metatron ADR-0011): CorrelationId / CausationId / opaque Metadata are
/// consumer-owned, nullable, round-trip verbatim through SQLite, the in-memory log, and the NDJSON trace —
/// and their ABSENCE costs nothing: an unstamped envelope serializes byte-identically to the pre-0011
/// line format, so committed goldens and old trace files stay valid forever.
/// </summary>
public sealed class EnvelopeMetadataOracleTests
{
    private const string GoldenName = "envelope-metadata.ndjson";

    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Golden_metadata_record_is_byte_stable_and_round_trips()
    {
        // Pinned via the ADR-0019 public API (rebaseline + equivalence + per-line byte stability).
        ReplayOracle.VerifyTrace(GoldenName, MetadataScenario.Events);

        // null fields are OMITTED, not written as null — the unstamped line carries no trace of ADR-0011
        var unstampedLine = NdjsonEventFormat.ToLine(MetadataScenario.Events[2]);
        unstampedLine.Should().NotContainAny("CorrelationId", "CausationId", "Metadata");
    }

    [Fact]
    public void A_pre_0011_trace_line_parses_with_null_metadata()
    {
        // A literal line in the exact pre-0011 format (no causality fields): absent ⇒ null, never an error.
        const string oldLine =
            """{"Id":"evt-1","Sequence":1,"OccurredAt":"2026-06-01T12:00:00+00:00","StreamId":"s","Kind":"test.n.v1","Payload":"{\"n\":1}","SchemaVersion":1}""";

        var envelope = NdjsonEventFormat.FromLine(oldLine);

        envelope.CorrelationId.Should().BeNull();
        envelope.CausationId.Should().BeNull();
        envelope.Metadata.Should().BeNull();
        NdjsonEventFormat.ToLine(envelope).Should().Be(oldLine); // and re-serializes byte-identically
    }

    [Fact]
    public void Sqlite_round_trips_stamped_and_unstamped_envelopes_verbatim()
    {
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator(), password: "meta-test");

        var stamped = temp.Store.Append(new EventData
        {
            StreamId = "s",
            Kind = "test.n.v1",
            Payload = """{"n":1}""",
            SchemaVersion = 1,
            CorrelationId = "run-42",
            CausationId = "evt-0",
            Metadata = """{"agent":"demo"}""",
        });
        temp.Store.Append(new EventData { StreamId = "s", Kind = "test.n.v1", Payload = """{"n":2}""", SchemaVersion = 1 });

        stamped.CorrelationId.Should().Be("run-42");

        var read = temp.Store.ReadFrom(0);
        read[0].CorrelationId.Should().Be("run-42");
        read[0].CausationId.Should().Be("evt-0");
        read[0].Metadata.Should().Be("""{"agent":"demo"}""");
        read[1].CorrelationId.Should().BeNull();
        read[1].CausationId.Should().BeNull();
        read[1].Metadata.Should().BeNull();

        // every read path shares the same mapper — spot-check the stream read too
        temp.Store.ReadStream("s")[0].CorrelationId.Should().Be("run-42");
    }

    [Fact]
    public void Rows_written_without_the_columns_read_back_as_null_like_every_pre_migration_row()
    {
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());

        // Model a pre-0011 row exactly: insert naming only the old columns, so the new ones hold SQL NULL.
        using (var conn = factory.Open())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                """
                INSERT INTO events (id, occurred_at, stream_id, kind, payload, schema_version)
                VALUES ('old-1', '2026-06-01T12:00:00.0000000+00:00', 's', 'test.n.v1', '{"n":1}', 1);
                """;
            cmd.ExecuteNonQuery();
        }

        var read = store.ReadFrom(0).Single();
        read.CorrelationId.Should().BeNull();
        read.CausationId.Should().BeNull();
        read.Metadata.Should().BeNull();
    }

    [Fact]
    public void In_memory_log_mirrors_the_sqlite_semantics()
    {
        var log = new InMemoryEventLog(new ManualClock(Origin), new MonotonicIdGenerator());

        log.Append(new EventData
        {
            StreamId = "s",
            Kind = "test.n.v1",
            Payload = """{"n":1}""",
            SchemaVersion = 1,
            CorrelationId = "run-42",
            CausationId = "evt-0",
            Metadata = """{"k":"v"}""",
        });
        log.Append(new EventData { StreamId = "s", Kind = "test.n.v1", Payload = """{"n":2}""", SchemaVersion = 1 });

        var read = log.ReadFrom(0);
        read[0].CorrelationId.Should().Be("run-42");
        read[0].CausationId.Should().Be("evt-0");
        read[0].Metadata.Should().Be("""{"k":"v"}""");
        read[1].CorrelationId.Should().BeNull();
    }
}
