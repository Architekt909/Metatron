using Metatron.Projections;
using Metatron.Snapshots;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Metatron.Tests.Golden;
using Metatron.Trace;

namespace Metatron.Tests;

/// <summary>
/// The snapshot + truncation replay oracle (Metatron ADR-0007, extending ADR-0002 #4): a committed golden
/// event series, when snapshotted at a watermark and replayed over a log whose prefix has been truncated away,
/// reproduces the EXACT same projection state as a full replay — and a plain rebuild over the truncated log
/// cannot, proving the snapshot is what carries the dropped prefix. Re-baseline ONLY via
/// <c>scripts/replay-baseline.*</c> (sets <c>METATRON_REBASELINE=1</c>).
/// </summary>
public sealed class SnapshotOracleTests
{
    private const string GoldenName = "snapshot-truncate.ndjson";
    private const long Watermark = 4;

    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Snapshot_then_truncate_then_replay_reproduces_full_replay_state()
    {
        // The committed golden is the canonical, byte-stable event series — pinned via the ADR-0019
        // public API (rebaseline, equivalence, and per-line byte stability all live in VerifyTrace).
        var events = ReplayOracle.VerifyTrace(GoldenName, OracleScenario.Events);

        // Reference: full replay over the whole series.
        var full = new SnapshotableSum();
        foreach (var @event in events)
            full.Apply(@event);
        full.Sum.Should().Be(OracleScenario.ExpectedSum);

        // Snapshot the projection at the watermark.
        var atWatermark = new SnapshotableSum();
        foreach (var @event in events.Where(e => e.Sequence <= Watermark))
            atWatermark.Apply(@event);

        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(new Snapshot
        {
            ProjectionName = atWatermark.Name,
            ThroughSequence = Watermark,
            State = atWatermark.CaptureState(),
            CreatedAt = Origin,
        });

        // Model the truncated log: only the kept tail (sequence > watermark), with original sequences intact.
        var truncated = new ListEventLog([.. events.Where(e => e.Sequence > Watermark)]);

        // Replay-from-snapshot reaches the full state even though the prefix is gone.
        var resumed = new SnapshotableSum();
        new Replayer(truncated).RebuildFromSnapshot(resumed, snapshots);
        resumed.Sum.Should().Be(full.Sum);
        resumed.Position.Should().Be(full.Position);

        // A plain rebuild over the truncated log cannot reach the full state — the snapshot is what carries the
        // dropped prefix. Since ADR-0048, Rebuild expresses "cannot" by FAILING LOUD (the prefix it needs
        // was scavenged) rather than silently returning a prefix-missing sum: it throws TruncatedHistoryException.
        var plain = new SnapshotableSum();
        var rebuild = () => new Replayer(truncated).Rebuild(plain);
        rebuild.Should().Throw<TruncatedHistoryException>(
            "a from-scratch rebuild over a truncated prefix must refuse, not silently return partial state");
    }
}
