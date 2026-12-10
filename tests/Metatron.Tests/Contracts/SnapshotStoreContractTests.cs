using Metatron.Snapshots;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests.Contracts;

/// <summary>A snapshot store under test plus the disposable owning its resources (the SQLite temp file, or nothing).</summary>
internal interface ISnapshotStoreContext : IDisposable
{
    ISnapshotStore Store { get; }
}

/// <summary>
/// Cross-implementation contract for <see cref="ISnapshotStore"/> (Metatron ADR-0007). Authored once and
/// inherited by both the in-memory double and the SQLite store, so a consumer's test double can never drift
/// from the real store. The state blob is opaque to Metatron — it is stored and returned verbatim.
/// </summary>
public abstract class SnapshotStoreContractTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private protected abstract ISnapshotStoreContext NewStore();

    private static Snapshot Snap(string name, long through, byte[]? state = null) => new()
    {
        ProjectionName = name,
        ThroughSequence = through,
        State = state ?? [(byte)(through & 0xFF)],
        CreatedAt = Origin,
    };

    [Fact]
    public void Save_then_TryLoadLatest_returns_the_saved_snapshot()
    {
        using var ctx = NewStore();
        ctx.Store.Save(Snap("p", 5, [1, 2, 3]));

        var loaded = ctx.Store.TryLoadLatest("p");

        loaded.Should().NotBeNull();
        loaded!.ProjectionName.Should().Be("p");
        loaded.ThroughSequence.Should().Be(5);
        loaded.State.Should().Equal(1, 2, 3);
    }

    [Fact]
    public void Every_load_path_returns_the_whole_snapshot_including_its_state_version_and_creation_time()
    {
        // StateVersion is load-bearing: the replayer compares it to refuse a stale snapshot, so a load path that
        // dropped it to the default would let a stale snapshot restore silently. Each snapshot carries non-default
        // metadata distinct from its neighbours, so a path returning the wrong row or a default field fails.
        using var ctx = NewStore();
        var saved = new[] { 10L, 20L, 30L }
            .Select(through => Snap("p", through, [(byte)through, 0xFF]) with
            {
                StateVersion = (int)(through / 10) + 1,
                CreatedAt = Origin.AddMinutes(through),
            })
            .ToList();
        foreach (var snapshot in saved)
            ctx.Store.Save(snapshot);

        ctx.Store.TryLoadLatest("p").Should().BeEquivalentTo(saved[2]);
        ctx.Store.TryLoad("p", 20).Should().BeEquivalentTo(saved[1]);
        ctx.Store.TryLoadLatestBefore("p", 25).Should().BeEquivalentTo(saved[1]);
        ctx.Store.TryLoadLatestBefore("p", 10).Should().BeEquivalentTo(saved[0]);
        ctx.Store.List("p").Should().BeEquivalentTo(saved, o => o.WithStrictOrdering());
    }

    [Fact]
    public void TryLoadLatest_of_an_unknown_projection_is_null()
    {
        using var ctx = NewStore();
        ctx.Store.TryLoadLatest("never-saved").Should().BeNull();
    }

    [Fact]
    public void TryLoadLatest_returns_the_highest_watermark_and_List_is_ascending()
    {
        using var ctx = NewStore();
        ctx.Store.Save(Snap("p", 4));
        ctx.Store.Save(Snap("p", 8));
        ctx.Store.Save(Snap("p", 2));

        ctx.Store.TryLoadLatest("p")!.ThroughSequence.Should().Be(8);
        ctx.Store.List("p").Select(s => s.ThroughSequence).Should().Equal(2L, 4L, 8L); // ascending
    }

    [Fact]
    public void TryLoadLatestBefore_returns_the_newest_snapshot_not_overshooting_the_target()
    {
        using var ctx = NewStore();
        ctx.Store.Save(Snap("p", 10, [10]));
        ctx.Store.Save(Snap("p", 20, [20]));
        ctx.Store.Save(Snap("p", 30, [30]));

        // Target between watermarks: the newest one at or below it (ADR-0047).
        ctx.Store.TryLoadLatestBefore("p", 25)!.ThroughSequence.Should().Be(20);
        // Target exactly on a watermark includes it (<=, not <).
        ctx.Store.TryLoadLatestBefore("p", 20)!.ThroughSequence.Should().Be(20);
        ctx.Store.TryLoadLatestBefore("p", 20)!.State.Should().Equal(20);
        // Target above every watermark: the highest snapshot.
        ctx.Store.TryLoadLatestBefore("p", 1000)!.ThroughSequence.Should().Be(30);
        // Target below every watermark: nothing qualifies.
        ctx.Store.TryLoadLatestBefore("p", 5).Should().BeNull();
        // Unknown projection: null.
        ctx.Store.TryLoadLatestBefore("never", 1000).Should().BeNull();
    }

    [Fact]
    public void TryLoadLatestBefore_is_isolated_by_projection_name()
    {
        using var ctx = NewStore();
        ctx.Store.Save(Snap("a", 5, [1]));
        ctx.Store.Save(Snap("b", 9, [2]));

        // 'a' has no snapshot at or below a low target even though 'b' does — names never bleed across.
        ctx.Store.TryLoadLatestBefore("a", 9)!.ThroughSequence.Should().Be(5);
        ctx.Store.TryLoadLatestBefore("b", 9)!.ThroughSequence.Should().Be(9);
        ctx.Store.TryLoadLatestBefore("a", 4).Should().BeNull();
    }

    [Fact]
    public void TryLoad_matches_an_exact_watermark_and_misses_cleanly()
    {
        using var ctx = NewStore();
        ctx.Store.Save(Snap("p", 3));
        ctx.Store.Save(Snap("p", 7));

        ctx.Store.TryLoad("p", 3)!.ThroughSequence.Should().Be(3);
        ctx.Store.TryLoad("p", 5).Should().BeNull();     // no snapshot at exactly 5
        ctx.Store.TryLoad("other", 3).Should().BeNull(); // wrong projection
    }

    [Fact]
    public void Save_is_an_upsert_for_the_same_name_and_watermark()
    {
        using var ctx = NewStore();
        ctx.Store.Save(Snap("p", 5, [1]));
        ctx.Store.Save(Snap("p", 5, [9, 9])); // same (name, watermark) → replaces, not duplicates

        ctx.Store.List("p").Should().ContainSingle();
        ctx.Store.TryLoad("p", 5)!.State.Should().Equal(9, 9);
    }

    [Fact]
    public void Delete_removes_only_the_targeted_snapshot()
    {
        using var ctx = NewStore();
        ctx.Store.Save(Snap("p", 4));
        ctx.Store.Save(Snap("p", 8));

        ctx.Store.Delete("p", 4);

        ctx.Store.List("p").Select(s => s.ThroughSequence).Should().Equal(8L);
        ctx.Store.TryLoad("p", 4).Should().BeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4096)]
    public void State_blob_round_trips_verbatim_for_arbitrary_bytes(int size)
    {
        using var ctx = NewStore();
        // Metatron never opens the state blob (ADR-0007): any bytes — empty, large, non-UTF-8 — round-trip exactly.
        var state = new byte[size];
        for (var i = 0; i < size; i++)
            state[i] = (byte)((i * 31) & 0xFF);
        ctx.Store.Save(Snap("p", 1, state));

        ctx.Store.TryLoadLatest("p")!.State.Should().Equal(state);
    }

    [Fact]
    public void Snapshots_are_isolated_by_projection_name()
    {
        using var ctx = NewStore();
        ctx.Store.Save(Snap("a", 5, [1]));
        ctx.Store.Save(Snap("b", 9, [2]));

        ctx.Store.TryLoadLatest("a")!.ThroughSequence.Should().Be(5);
        ctx.Store.TryLoadLatest("b")!.ThroughSequence.Should().Be(9);
        ctx.Store.List("a").Should().ContainSingle();
    }

    [Fact]
    public void ListInfo_describes_exactly_the_snapshots_List_returns_in_the_same_order_without_their_blobs()
    {
        using var ctx = NewStore();
        ctx.Store.Save(Snap("p", 8, new byte[70_000]) with { StateVersion = 3, CreatedAt = Origin.AddMinutes(8) });
        ctx.Store.Save(Snap("p", 2, [7, 7]) with { CreatedAt = Origin.AddMinutes(2) });
        ctx.Store.Save(Snap("p", 5, []) with { StateVersion = 1, CreatedAt = Origin.AddMinutes(5) });
        ctx.Store.Save(Snap("other", 4, [1, 2, 3, 4]));

        var infos = ctx.Store.ListInfo("p");

        // The metadata of each listed snapshot, field for field, with the blob reduced to its byte count.
        var expected = ctx.Store.List("p").Select(s => new SnapshotInfo
        {
            ProjectionName = s.ProjectionName,
            ThroughSequence = s.ThroughSequence,
            CreatedAt = s.CreatedAt,
            StateVersion = s.StateVersion,
            StateLength = s.State.LongLength,
        });
        infos.Should().Equal(expected);
        infos.Select(i => i.ThroughSequence).Should().Equal(2, 5, 8);
        infos.Select(i => i.StateLength).Should().Equal(2, 0, 70_000);
        infos.Select(i => i.StateVersion).Should().Equal(0, 1, 3);
    }

    [Fact]
    public void ListInfo_of_an_unknown_projection_is_empty_and_follows_deletes_and_overwrites()
    {
        using var ctx = NewStore();
        ctx.Store.ListInfo("never-saved").Should().BeEmpty();

        ctx.Store.Save(Snap("p", 1, [1]));
        ctx.Store.Save(Snap("p", 2, [1]));
        ctx.Store.Save(Snap("p", 2, [9, 9, 9]));
        ctx.Store.Delete("p", 1);

        ctx.Store.ListInfo("p").Should().ContainSingle()
            .Which.Should().Match<SnapshotInfo>(i => i.ThroughSequence == 2 && i.StateLength == 3);
    }

    [Fact]
    public void ListInfo_rejects_a_null_or_empty_projection_name()
    {
        using var ctx = NewStore();
        ctx.Store.Invoking(s => s.ListInfo("")).Should().Throw<ArgumentException>();
        ctx.Store.Invoking(s => s.ListInfo(null!)).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_store_that_does_not_override_ListInfo_gets_the_default_built_from_List()
    {
        using var ctx = NewStore();
        ctx.Store.Save(Snap("p", 3, [1, 2, 3]) with { StateVersion = 2 });
        ISnapshotStore minimal = new ListOnlySnapshotStore(ctx.Store);

        minimal.ListInfo("p").Should().Equal(ctx.Store.ListInfo("p"));
    }

    // Implements only the members ISnapshotStore requires, so ListInfo resolves to the interface's default body.
    private sealed class ListOnlySnapshotStore(ISnapshotStore inner) : ISnapshotStore
    {
        public void Save(Snapshot snapshot) => inner.Save(snapshot);
        public Snapshot? TryLoadLatest(string projectionName) => inner.TryLoadLatest(projectionName);
        public Snapshot? TryLoadLatestBefore(string projectionName, long throughSequence) => inner.TryLoadLatestBefore(projectionName, throughSequence);
        public Snapshot? TryLoad(string projectionName, long throughSequence) => inner.TryLoad(projectionName, throughSequence);
        public IReadOnlyList<Snapshot> List(string projectionName) => inner.List(projectionName);
        public void Delete(string projectionName, long throughSequence) => inner.Delete(projectionName, throughSequence);
    }

    /// <summary>Runs the contract against the in-memory double.</summary>
    public sealed class InMemory : SnapshotStoreContractTests
    {
        private sealed class Context : ISnapshotStoreContext
        {
            public ISnapshotStore Store { get; } = new InMemorySnapshotStore();
            public void Dispose() { }
        }

        private protected override ISnapshotStoreContext NewStore() => new Context();
    }

    /// <summary>Runs the contract against the real SQLite snapshot store.</summary>
    public sealed class Sqlite : SnapshotStoreContractTests
    {
        private sealed class Context : ISnapshotStoreContext
        {
            private readonly TempEventStore _fixture;

            public Context()
            {
                _fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
                Store = new SqliteSnapshotStore(_fixture.Store);
            }

            public ISnapshotStore Store { get; }

            public void Dispose() => _fixture.Dispose();
        }

        private protected override ISnapshotStoreContext NewStore() => new Context();
    }
}
