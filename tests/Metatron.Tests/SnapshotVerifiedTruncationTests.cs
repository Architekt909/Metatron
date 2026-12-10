using Metatron.Snapshots;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// ADR-0070 — the snapshot-VERIFIED truncation guard. The safe <c>TruncateBelow(keepFrom, projectionNames)</c>
/// overload reads the snapshot rows and REFUSES unless every named projection is covered through
/// <c>keepFrom - 1</c>, before deleting anything — so a retention-policy bug can no longer irreversibly drop
/// uncovered history on the honor system (the numeric overload trusts a caller-asserted number; this proves it).
/// </summary>
public sealed class SnapshotVerifiedTruncationTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int n) => new()
    {
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
    };

    private static TempEventStore SeededSixEvents()
    {
        var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        foreach (var n in new[] { 1, 2, 3, 4, 5, 6 })
            fixture.Store.Append(Data(n));
        return fixture;
    }

    // Saves a snapshot row covering `throughSequence` for `name` — the guard only inspects the watermark, so the
    // State blob content is irrelevant here.
    private static void SnapshotAt(SqliteSnapshotStore snapshots, string name, long throughSequence) =>
        snapshots.Save(new Snapshot { ProjectionName = name, ThroughSequence = throughSequence, State = [0], CreatedAt = Origin });

    [Fact]
    public void Safe_overload_refuses_when_no_snapshot_covers_the_dropped_prefix()
    {
        using var fixture = SeededSixEvents();
        var snapshots = new SqliteSnapshotStore(fixture.Store);
        // "p" is covered through 3, ONE short of the 4 that truncating below 5 drops — the boundary the guard must hold.
        SnapshotAt(snapshots, "p", 3);

        var act = () => fixture.Store.Maintenance.TruncateBelow(keepFromSequence: 5, coveredProjections: ["p"]);

        act.Should().Throw<InvalidOperationException>().WithMessage(
            "Refusing to truncate below 5: projection 'p' is snapshot-covered only through 3, but truncation drops events "
            + "through 4. Snapshot 'p' to at least sequence 4 first, or use the consumer-asserted numeric overload if "
            + "coverage is proven elsewhere.");
        fixture.Store.ReadFrom(0).Should().HaveCount(6, "a refused truncation deletes nothing");
    }

    [Fact]
    public void Safe_overload_refuses_when_a_named_projection_has_no_snapshot_at_all()
    {
        using var fixture = SeededSixEvents();
        var snapshots = new SqliteSnapshotStore(fixture.Store);
        SnapshotAt(snapshots, "covered", 5); // covered fine, but "absent" has nothing

        var act = () => fixture.Store.Maintenance.TruncateBelow(keepFromSequence: 5, coveredProjections: ["covered", "absent"]);

        act.Should().Throw<InvalidOperationException>().WithMessage("*'absent'*");
        fixture.Store.ReadFrom(0).Should().HaveCount(6);
    }

    [Fact]
    public void A_snapshot_at_watermark_zero_covers_only_the_empty_prefix_and_is_named_as_zero()
    {
        // A snapshot at 0 is a real snapshot (of the empty state), distinct from having none: it is reported as
        // "through 0", and it cannot cover dropping even sequence 1.
        using var fixture = SeededSixEvents();
        var snapshots = new SqliteSnapshotStore(fixture.Store);
        SnapshotAt(snapshots, "empty", 0);

        var act = () => fixture.Store.Maintenance.TruncateBelow(keepFromSequence: 2, coveredProjections: ["empty"]);

        act.Should().Throw<InvalidOperationException>().WithMessage("*projection 'empty' is snapshot-covered only through 0, but*");
        fixture.Store.ReadFrom(0).Should().HaveCount(6);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Safe_overload_refuses_a_null_or_empty_projection_name_naming_the_argument(string? projectionName)
    {
        using var fixture = SeededSixEvents();
        var snapshots = new SqliteSnapshotStore(fixture.Store);
        SnapshotAt(snapshots, "p", 4);

        var act = () => fixture.Store.Maintenance.TruncateBelow(keepFromSequence: 5, coveredProjections: ["p", projectionName!]);

        act.Should().Throw<ArgumentException>().WithParameterName("coveredProjections");
        fixture.Store.ReadFrom(0).Should().HaveCount(6, "a refused truncation deletes nothing");
    }

    [Fact]
    [Trait("Category", "Release")] // 11 s on the Mac, suite of 2026-11-09
    public void Safe_overload_truncates_when_every_named_projection_is_covered()
    {
        using var fixture = SeededSixEvents();
        var snapshots = new SqliteSnapshotStore(fixture.Store);
        // Both cover through 4 — enough to drop events 1..4 (truncate below 5).
        SnapshotAt(snapshots, "p", 4);
        SnapshotAt(snapshots, "q", 5);

        var removed = fixture.Store.Maintenance.TruncateBelow(keepFromSequence: 5, coveredProjections: ["p", "q"]);

        removed.Should().Be(4);
        fixture.Store.ReadFrom(0).Select(e => e.Sequence).Should().Equal(5L, 6L);
        // The surviving log still verifies — the delete re-chained from genesis in the same transaction.
        fixture.Store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    public void Safe_overload_requires_at_least_one_projection_name()
    {
        using var fixture = SeededSixEvents();
        var act = () => fixture.Store.Maintenance.TruncateBelow(keepFromSequence: 5, coveredProjections: []);
        act.Should().Throw<ArgumentException>().WithMessage("*at least one projection*");
        fixture.Store.ReadFrom(0).Should().HaveCount(6);
    }

    [Fact]
    public void Safe_overload_needs_no_coverage_when_nothing_is_dropped()
    {
        using var fixture = SeededSixEvents();
        // keepFrom 1 drops nothing (sequences are 1-based), so coverage is irrelevant — even an uncovered
        // projection name is accepted and the call is a no-op.
        var removed = fixture.Store.Maintenance.TruncateBelow(keepFromSequence: 1, coveredProjections: ["uncovered"]);
        removed.Should().Be(0);
        fixture.Store.ReadFrom(0).Should().HaveCount(6);
    }

    [Fact]
    public void The_numeric_overload_remains_consumer_asserted()
    {
        using var fixture = SeededSixEvents();
        // No snapshots exist at all, yet the numeric overload trusts the asserted coverage number and proceeds —
        // this is exactly the honor-system behavior the safe overload exists to replace (ADR-0070).
        var removed = fixture.Store.Maintenance.TruncateBelow(keepFromSequence: 5, coveredThroughSequence: 4);
        removed.Should().Be(4);
        fixture.Store.ReadFrom(0).Select(e => e.Sequence).Should().Equal(5L, 6L);
    }
}
