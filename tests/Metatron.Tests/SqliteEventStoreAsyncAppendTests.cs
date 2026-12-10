using CsCheck;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// SQLite-store-specific guarantees for the per-op async durable append (Metatron ADR-0073) — the ones that need
/// the real WAL store, its tamper-evident chain, and on-disk concurrency, beyond the cross-implementation
/// <see cref="Contracts.AsyncEventWriterContractTests"/>: the async path writes a chain byte-for-byte identical to
/// the synchronous path (determinism for the replay oracle), interleaves cleanly with synchronous appends, faults
/// after disposal, and holds under sustained load. Its cross-process no-fork safety (ADR-0032) is proven with the other
/// append paths in <see cref="SqliteConcurrencyTests"/>.
/// </summary>
public sealed class SqliteEventStoreAsyncAppendTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int i) => new()
    {
        StreamId = "s-" + (i % 3),
        Kind = "test.kind.v1",
        Payload = $$"""{"i":{{i}}}""",
        SchemaVersion = 1,
    };

    [Fact]
    public async Task AppendAsync_after_dispose_faults_with_a_typed_ObjectDisposedException()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        fixture.Store.Dispose();

        var act = async () => await fixture.Store.AppendAsync(Data(0));

        // The typed ObjectDisposedException names the store — never a raw vendor "connection is closed" leak.
        (await act.Should().ThrowAsync<ObjectDisposedException>())
            .Which.ObjectName.Should().Be(typeof(SqliteEventStore).FullName);
    }

    [Fact]
    [Trait("Category", "Release")] // 15 s on the Mac, suite of 2026-11-09
    public async Task AppendAsync_writes_a_chain_byte_for_byte_identical_to_sync_Append()
    {
        // The async per-op append runs the IDENTICAL synchronous code path on a dedicated thread, so a single
        // producer must produce a byte-for-byte identical tamper-evident chain (ADR-0017) — same sequences, same
        // ids/times, the same keyed chain hash at every position — not merely an equivalent event list. Sharing one
        // chain key makes the HMAC hashes directly comparable; had the async path restamped or reordered anything,
        // a hash would diverge. This is the determinism the golden replay oracle relies on (ADR-0002).
        var chainKey = new InMemoryKeyProvider();
        using var viaAsync = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: chainKey);
        using var viaSync = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: chainKey);

        var data = Enumerable.Range(0, 25).Select(Data).ToList();
        foreach (var d in data)
            await viaAsync.Store.AppendAsync(d); // single producer, awaited in order
        foreach (var d in data)
            viaSync.Store.Append(d);

        viaAsync.Store.VerifyIntegrity().IsValid.Should().BeTrue();
        viaSync.Store.VerifyIntegrity().IsValid.Should().BeTrue();
        viaAsync.Store.ReadFrom().Should().BeEquivalentTo(viaSync.Store.ReadFrom(), o => o.WithStrictOrdering());
        for (long seq = 1; seq <= data.Count; seq++)
            viaAsync.Store.ChainHashAt(seq).Should().Equal(
                viaSync.Store.ChainHashAt(seq), "the async and sync chains must be identical at sequence {0}", seq);
    }

    [Trait("Category", "Property")]
    [Fact]
    [Trait("Category", "Release")] // 33 s on the Mac, suite of 2026-11-09
    public void Property_interleaved_sync_and_async_appends_stay_contiguous_and_valid()
    {
        // A single store driven by a deterministic mix of synchronous Append and awaited AppendAsync still yields
        // one globally contiguous 1..N sequence and a VALID chain — both paths share the same write gate and chain
        // walk, so interleaving them never gaps the sequence or forks the chain (ADR-0073). A `true` flag appends
        // via AppendAsync, a `false` flag via the synchronous Append. The store runs synchronous = NORMAL: the property
        // is about the gate and the chain walk, which do not depend on when SQLite fsyncs, so it skips a flush per commit.
        Gen.Bool.Array[1, 24].Sample(useAsyncFlags =>
        {
            using var path = new TempDbPath();
            using var store = new SqliteEventStore(
                new SqliteConnectionFactory(new SqliteDatabaseOptions
                {
                    DataSource = path.DbFile,
                    Pooling = false,
                    AllowUnencryptedAtRest = true,
                    Synchronous = SqliteSynchronous.Normal,
                }),
                new ManualClock(Origin), new MonotonicIdGenerator());
            var counter = 0;
            foreach (var flag in useAsyncFlags)
            {
                if (flag)
                    store.AppendAsync(Data(counter++)).GetAwaiter().GetResult();
                else
                    store.Append(Data(counter++));
            }

            var n = useAsyncFlags.Length;
            return store.VerifyIntegrity().IsValid
                && store.ReadFrom().Select(e => e.Sequence)
                    .SequenceEqual(Enumerable.Range(1, n).Select(i => (long)i));
        });
    }

    [Trait("Category", "Stress")]
    [Fact]
    public void Soak_high_concurrency_AppendAsync_stays_contiguous_and_the_chain_valid()
    {
        // Sustained concurrency against ONE store: many worker threads each awaiting AppendAsync hammer the per-op
        // dedicated-thread offload and the write gate at once. After the join the single global chain must be
        // gap-free 1..N and VerifyIntegrity VALID — the async append never drops, duplicates, or forks under load
        // (ADR-0073). Heavy → Stress category, out of the fast/per-push gate.
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        const int workers = 8;
        const int perWorker = 100;

        Soak.RunWorkers(workers, _ =>
        {
            for (var i = 0; i < perWorker; i++)
                fixture.Store.AppendAsync(Data(i)).GetAwaiter().GetResult();
        });

        var total = workers * perWorker;
        fixture.Store.LastSequence.Should().Be(total);
        fixture.Store.ReadFrom(0).Select(e => e.Sequence)
            .Should().Equal(Enumerable.Range(1, total).Select(i => (long)i));
        fixture.Store.VerifyIntegrity().IsValid.Should().BeTrue();
    }
}
