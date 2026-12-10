using System.Globalization;
using System.IO;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Metatron.Trace;

namespace Metatron.Tests;

/// <summary>
/// Batch (multi-event) append (Metatron ADR-0056): the atomic one-transaction / one-chain-walk /
/// one-anchor / one-fsync batch must be byte-for-byte equivalent to appending the same events one by one —
/// same sequences, same tamper-evident chain (ADR-0017), same head anchor (ADR-0025) — and all-or-nothing.
/// Cross-implementation invariants (contiguity, all-or-nothing, empty/null) live in the shared
/// <see cref="Contracts.EventStoreContractTests"/>; these are the SQLite-specific chain/anchor proofs.
/// </summary>
public sealed class BatchAppendTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int i) => new()
    {
        StreamId = "stream-" + (i % 3),
        Kind = "test.kind.v1",
        Payload = $$"""{"i":{{i}}}""",
        SchemaVersion = 1,
    };

    [Fact]
    [Trait("Category", "Release")] // 13 s on the Mac, suite of 2026-11-09
    public void Batch_append_is_byte_for_byte_equivalent_to_appending_the_same_events_one_by_one()
    {
        // Static clock + sequential ids + plaintext payloads ⇒ every chain-frame input (id, sequence, time,
        // stream, kind, stored payload) is identical between the batch store and the one-by-one store, so the
        // chain hashes and head anchor must match exactly. (Encryption would diverge here only because AES-GCM
        // nonces are random per write — covered separately by the round-trip/integrity test below.)
        var data = Enumerable.Range(0, 25).Select(Data).ToList();

        using var batched = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        using var singly = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());

        var envelopes = batched.Store.Append(data);
        foreach (var d in data)
            singly.Store.Append(d);

        envelopes.Select(e => e.Sequence).Should().Equal(Enumerable.Range(1, 25).Select(i => (long)i));
        batched.Store.ReadFrom().Should().BeEquivalentTo(singly.Store.ReadFrom(), o => o.WithStrictOrdering());

        // The tamper-evident chain is identical at every sequence — the batch chained the run exactly as N
        // separate appends would have.
        for (var seq = 1L; seq <= 25; seq++)
            batched.Store.ChainHashAt(seq).Should().Equal(singly.Store.ChainHashAt(seq),
                $"chain hash at sequence {seq} must match the one-by-one store");

        var head = batched.Store.VerifyHead();
        head.IsIntact.Should().BeTrue();
        head.HeadSequence.Should().Be(25);
        head.HeadChainHash.Should().Equal(singly.Store.VerifyHead().HeadChainHash);
        batched.Store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    public void Encrypted_batch_round_trips_every_stream_and_verifies_intact()
    {
        // A batch spanning three streams mints three per-stream data keys before the one transaction and
        // commits all rows atomically; every payload decrypts back to its original on read and the chain verifies.
        using var store = new TempEventStore(
            new ManualClock(Origin), new MonotonicIdGenerator(), payloadKeyProvider: new InMemoryKeyProvider());
        var data = new[] { Data(0), Data(1), Data(2), Data(3), Data(4) };

        var envelopes = store.Store.Append(data);

        envelopes.Select(e => e.Sequence).Should().Equal(1L, 2L, 3L, 4L, 5L);
        store.Store.ReadFrom().Select(e => e.Payload).Should().Equal(data.Select(d => d.Payload));
        store.Store.VerifyIntegrity().IsValid.Should().BeTrue();
        store.Store.VerifyHead().IsIntact.Should().BeTrue();
    }

    [Fact]
    public void A_failed_batch_leaves_the_chain_intact_and_unchanged()
    {
        using var store = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        store.Store.Append(Data(0)); // seq 1
        var headBefore = store.Store.VerifyHead().HeadChainHash;

        // A blank Kind is rejected during up-front validation, before the transaction opens.
        var bad = new[] { Data(1), new EventData { StreamId = "s", Kind = " ", Payload = "{}", SchemaVersion = 1 } };
        ((Action)(() => store.Store.Append(bad))).Should().Throw<ArgumentException>();

        store.Store.LastSequence.Should().Be(1);
        store.Store.VerifyHead().HeadChainHash.Should().Equal(headBefore, "a rolled-back batch leaves the head anchor unchanged");
        store.Store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    public void A_batch_that_fails_inside_its_transaction_after_inserting_rows_leaves_the_log_unchanged()
    {
        // The up-front validation above fails before the transaction opens. This batch passes it and fails on its
        // SECOND insert: the second event reuses an id already in the log, which the UNIQUE id index refuses after the
        // first event's row was written. All-or-nothing means that first row is rolled back with it.
        using var path = new TempDbPath();
        using var store = new SqliteEventStore(
            new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true }),
            new ManualClock(Origin), new ScriptedIdGenerator("id-1", "id-2", "id-1"));
        store.Append(Data(0)); // seq 1, id-1
        var before = store.ReadFrom();
        var headBefore = store.VerifyHead().HeadChainHash;

        var act = () => store.Append([Data(1), Data(2)]); // id-2 is inserted, then id-1 collides

        act.Should().Throw<Microsoft.Data.Sqlite.SqliteException>()
            .Which.SqliteExtendedErrorCode.Should().Be(SqliteConstraintUnique, "the repeated id violates the UNIQUE id index");
        store.LastSequence.Should().Be(1);
        store.ReadFrom().Should().BeEquivalentTo(before, o => o.WithStrictOrdering(), "the row inserted before the failure was rolled back");
        store.VerifyHead().HeadChainHash.Should().Equal(headBefore, "the head anchor was not moved");
        store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    // SQLITE_CONSTRAINT_UNIQUE (19 | 8 << 8): the extended result code for a UNIQUE index violation.
    private const int SqliteConstraintUnique = 2067;

    // Hands out a fixed list of ids in order, so a test can make an append reuse an id deliberately.
    private sealed class ScriptedIdGenerator(params string[] ids) : IIdGenerator
    {
        private readonly Queue<string> _ids = new(ids);

        public string NewId() => _ids.Dequeue();
    }

    [Fact]
    public void Batch_append_produces_a_diagnostic_trace_identical_to_appending_one_by_one()
    {
        // The NDJSON flight-recorder trace (ADR-0002) is built from the envelopes; a batch and N single appends
        // produce byte-identical traces, so the diagnostic/replay surface is unaffected by batching.
        var data = Enumerable.Range(0, 16).Select(Data).ToList();
        using var batched = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        using var singly = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());

        batched.Store.Append(data);
        foreach (var d in data)
            singly.Store.Append(d);

        Trace(batched.Store.ReadFrom()).Should().Be(Trace(singly.Store.ReadFrom()));
    }

    private static string Trace(IReadOnlyList<EventEnvelope> events)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        NdjsonEventFormat.WriteAll(writer, events);
        return writer.ToString();
    }

    // The batch path threads the predecessor across its run instead of reading the committed head per event, so
    // concurrent batches are the harder case for the chain: they must still serialize into one intact chain.

    private static EventData NData(int n) => new()
    {
        StreamId = "s" + (n % 4),
        Kind = "test.kind.v1",
        Payload = $$"""{"i":{{n}}}""",
        SchemaVersion = 1,
    };

    [Fact]
    [Trait("Category", "Release")] // 11 s on the Mac, suite of 2026-11-09
    public void Concurrent_batch_appends_on_one_store_keep_a_valid_contiguous_chain()
    {
        const int writers = 4;
        const int batchesPerWriter = 10;
        const int batchSize = 5;
        const int total = writers * batchesPerWriter * batchSize;

        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());

        Soak.RunWorkers(writers, w =>
        {
            for (var b = 0; b < batchesPerWriter; b++)
            {
                var batch = Enumerable.Range(0, batchSize).Select(i => NData((w * batchesPerWriter + b) * batchSize + i)).ToList();
                temp.Store.Append(batch);
            }
        });

        var events = temp.Store.ReadFrom(0);
        events.Should().HaveCount(total, "no batched event may be lost");
        events.Select(e => e.Sequence).Should().Equal(Enumerable.Range(1, total).Select(i => (long)i), "sequences stay contiguous across interleaved batches");
        events.Select(e => e.Id).Should().OnlyHaveUniqueItems();
        temp.Store.VerifyIntegrity().IsValid.Should().BeTrue("concurrent batch chain-walks keep the single global chain intact");
        temp.Store.VerifyHead().IsIntact.Should().BeTrue();
    }
}
