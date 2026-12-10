using Metatron.Projections;
using Metatron.Snapshots;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Snapshot-resume replay must fetch ONLY the one snapshot it needs — the newest watermark not overshooting
/// the target — never materialize every snapshot blob to pick the best (ADR-0047). Proven two ways:
/// the Replayer picks the correct latest-before snapshot (correctness), and a counting store records that the
/// resume path deserializes exactly ONE blob regardless of how many are stored (the allocation win). That each store
/// picks the right snapshot is the cross-implementation contract (Contracts.SnapshotStoreContractTests).
/// </summary>
public sealed class SnapshotLoadLatestBeforeTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static InMemoryEventLog NewLog(int count)
    {
        var log = new InMemoryEventLog(new ManualClock(Origin), new MonotonicIdGenerator());
        for (var n = 1; n <= count; n++)
            log.Append(new EventData { StreamId = "s", Kind = "test.n.v1", Payload = $$"""{"n":{{n}}}""", SchemaVersion = 1 });
        return log;
    }

    // Captures the SnapshotableSum state as of a watermark by folding 1..watermark.
    private static Snapshot SnapshotAt(IEventLog log, long watermark) =>
        FoldedSnapshot.Of(new SnapshotableSum(), log, watermark, Origin);

    [Fact]
    public void Replayer_resumes_from_the_correct_latest_before_snapshot()
    {
        // Snapshots at 1..5; rebuild to 4 must resume from the snapshot at 4 (the newest not overshooting),
        // then fold nothing further, landing on the exact state of 1..4.
        var log = NewLog(6); // n = 1..6, so the running sum at k is k*(k+1)/2
        var snapshots = new InMemorySnapshotStore();
        for (long w = 1; w <= 5; w++)
            snapshots.Save(SnapshotAt(log, w));

        var projection = new SnapshotableSum();
        new Replayer(log).RebuildFromSnapshot(projection, snapshots, throughSequence: 4);

        projection.Position.Should().Be(4);
        projection.Sum.Should().Be(1 + 2 + 3 + 4); // == 10, the state as of sequence 4
    }

    [Fact]
    public void Replayer_picks_the_highest_snapshot_at_or_below_a_target_between_watermarks()
    {
        // Snapshots only at 2 and 5; rebuild to 4 resumes from 2 (the newest <= 4) and folds 3..4.
        var log = NewLog(6);
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(SnapshotAt(log, 2));
        snapshots.Save(SnapshotAt(log, 5));

        var projection = new SnapshotableSum();
        new Replayer(log).RebuildFromSnapshot(projection, snapshots, throughSequence: 4);

        projection.Position.Should().Be(4);
        projection.Sum.Should().Be(10); // 1+2 (from the snapshot at 2) + 3+4 (folded tail)
    }

    [Fact]
    public void Resume_deserializes_exactly_one_snapshot_blob_regardless_of_how_many_exist()
    {
        // The allocation guarantee (ADR-0047): a counting store records every blob the resume path hands back.
        // The Replayer must request exactly the one snapshot it resumes from — not all N — so the count is 1.
        const int snapshotCount = 50;
        var log = NewLog(snapshotCount + 5);
        var inner = new InMemorySnapshotStore();
        for (long w = 1; w <= snapshotCount; w++)
            inner.Save(SnapshotAt(log, w));
        var counting = new CountingSnapshotStore(inner);

        var projection = new SnapshotableSum();
        new Replayer(log).RebuildFromSnapshot(projection, counting, throughSequence: snapshotCount);

        counting.BlobsMaterialized.Should().Be(
            1,
            "resume must read ONLY the newest qualifying snapshot's blob, never materialize all {0}",
            snapshotCount);
        counting.ListCalls.Should().Be(0, "the resume path must use the bounded TryLoadLatestBefore, not List");
        projection.Position.Should().Be(snapshotCount);
    }

    // A pass-through ISnapshotStore that counts how many snapshot blobs the consumer actually materializes,
    // so a test can prove the resume path reads ONE, not N (ADR-0047). Delegates to a real double.
    private sealed class CountingSnapshotStore(ISnapshotStore inner) : ISnapshotStore
    {
        private int _blobs;
        private int _listCalls;

        public int BlobsMaterialized => _blobs;

        public int ListCalls => _listCalls;

        public void Save(Snapshot snapshot) => inner.Save(snapshot);

        public Snapshot? TryLoadLatest(string projectionName) => Count(inner.TryLoadLatest(projectionName));

        public Snapshot? TryLoadLatestBefore(string projectionName, long throughSequence) =>
            Count(inner.TryLoadLatestBefore(projectionName, throughSequence));

        public Snapshot? TryLoad(string projectionName, long throughSequence) =>
            Count(inner.TryLoad(projectionName, throughSequence));

        public IReadOnlyList<Snapshot> List(string projectionName)
        {
            Interlocked.Increment(ref _listCalls);
            var all = inner.List(projectionName);
            Interlocked.Add(ref _blobs, all.Count); // List materializes every blob — the O(N) cost ADR-0047 removes
            return all;
        }

        public void Delete(string projectionName, long throughSequence) => inner.Delete(projectionName, throughSequence);

        private Snapshot? Count(Snapshot? snapshot)
        {
            if (snapshot is not null)
                Interlocked.Increment(ref _blobs);
            return snapshot;
        }
    }
}
