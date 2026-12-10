using System.Globalization;
using Metatron.Projections;
using Metatron.Snapshots;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// A replay owes the projection every event in (start, target]. When a truncation removes owed events the replay has
/// not read yet, it refuses with <see cref="TruncatedHistoryException"/> instead of returning state that skips them.
/// The refusal facts drive a file-backed <see cref="SqliteEventStore"/>; where the truncation must land between two
/// of the replayer's reads, <see cref="InterleavingEventLog"/> commits it there. The boundary facts are replays that
/// return a state, and they keep returning it. Where an append or a truncation overtakes a rebuild, the fact accepts a
/// refusal or a state equal to a fold through a head the log really had. Every sequence comes from the test's own appends, snapshots and keep
/// points, or from <see cref="IEventLog.LastSequence"/> and <see cref="Replayer.PageSize"/>.
/// </summary>
public sealed class ReplayOwedEventsTests
{
    // Two full pages of events and half of a third.
    private const int TwoAndAHalfPages = Replayer.PageSize * 5 / 2;

    private static readonly DateTimeOffset Origin = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int n) => new()
    {
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
    };

    private static EventEnvelope Envelope(long sequence) => new()
    {
        Id = "evt-" + sequence.ToString(CultureInfo.InvariantCulture),
        Sequence = sequence,
        OccurredAt = Origin,
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{sequence}}}""",
        SchemaVersion = 1,
    };

    // A file-backed store holding `count` events, appended in one batch.
    private static TempEventStore StoreWith(int count)
    {
        var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        fixture.Store.Append(Enumerable.Range(1, count).Select(Data).ToList());
        return fixture;
    }

    // A read-only log holding exactly these sequences, gaps included.
    private static ListEventLog LogOf(params long[] sequences) => new([.. sequences.Select(Envelope)]);

    // The projection's snapshot at `watermark`, folded from the log without the replayer.
    private static Snapshot SnapshotAt(IEventLog log, long watermark) =>
        FoldedSnapshot.Of(new SnapshotableSum(), log, watermark, Origin);

    // The state a plain fold of the log's events through `sequence` reaches, made without the replayer: the reference
    // a replay's result is compared with.
    private static SnapshotableSum FoldedThrough(IEventLog log, long sequence)
    {
        var reference = new SnapshotableSum();
        foreach (var @event in log.ReadFrom(0).TakeWhile(e => e.Sequence <= sequence))
            reference.Apply(@event);
        return reference;
    }

    private static TruncatedHistoryException Refusal(Action replay) =>
        replay.Should().Throw<TruncatedHistoryException>().Which;

    // The owed range as a refusal prints it, with a space on each side, so 3..4 does not match inside 13..4 or 3..40.
    private static string PrintedRange(long first, long last) =>
        string.Create(CultureInfo.InvariantCulture, $" {first}..{last} ");

    [Fact]
    public void R01_a_rebuild_to_a_target_refuses_when_a_truncation_between_its_tail_pages_removes_events_it_has_not_read()
    {
        using var fixture = StoreWith(TwoAndAHalfPages);
        var store = fixture.Store;
        const long watermark = 10;
        var cursorAfterFirstPage = watermark + Replayer.PageSize;
        var keep = Replayer.PageSize + (Replayer.PageSize / 2);
        var target = 2L * Replayer.PageSize;
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(SnapshotAt(store, watermark));
        var log = new InterleavingEventLog(store)
            .Before(ReadKind.Page, ordinal: 2, () => store.Maintenance.TruncateBelow(keep, coveredThroughSequence: keep - 1));
        var projection = new SnapshotableSum();

        var refusal = Refusal(() => new Replayer(log).RebuildTo(projection, target, snapshots));

        log.PendingActions.Should().Be(0, "the truncation ran before the second tail page read");
        refusal.ProjectionName.Should().Be(projection.Name);
        refusal.RequestedSequence.Should().Be(target);
        refusal.FirstRetainedSequence.Should().Be(keep);
        refusal.Message.Should().Contain(PrintedRange(cursorAfterFirstPage + 1, keep - 1)).And.Contain("from a snapshot");
    }

    [Fact]
    public void R02_a_rebuild_to_a_target_inside_the_removed_events_refuses_with_a_range_that_ends_at_the_target()
    {
        // The target lies above the cursor after the first tail page and below the first retained sequence.
        using var fixture = StoreWith(TwoAndAHalfPages);
        var store = fixture.Store;
        const long watermark = 10;
        var cursorAfterFirstPage = watermark + Replayer.PageSize;
        var keep = Replayer.PageSize + (Replayer.PageSize / 2);
        var target = cursorAfterFirstPage + (Replayer.PageSize / 4);
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(SnapshotAt(store, watermark));
        var log = new InterleavingEventLog(store)
            .Before(ReadKind.Page, ordinal: 2, () => store.Maintenance.TruncateBelow(keep, coveredThroughSequence: keep - 1));
        var projection = new SnapshotableSum();

        var refusal = Refusal(() => new Replayer(log).RebuildTo(projection, target, snapshots));

        log.PendingActions.Should().Be(0, "the truncation ran before the second tail page read");
        refusal.ProjectionName.Should().Be(projection.Name);
        refusal.RequestedSequence.Should().Be(target);
        refusal.FirstRetainedSequence.Should().Be(keep);
        refusal.Message.Should().Contain(PrintedRange(cursorAfterFirstPage + 1, target)).And.Contain("from a snapshot");
    }

    [Fact]
    public void R03_a_rebuild_refuses_when_a_truncation_before_its_first_page_removes_events_it_has_not_read()
    {
        using var fixture = StoreWith(20);
        var store = fixture.Store;
        const long keep = 8;
        var log = new InterleavingEventLog(store)
            .Before(ReadKind.Page, ordinal: 1, () => store.Maintenance.TruncateBelow(keep, coveredThroughSequence: keep - 1));
        var projection = new SnapshotableSum();

        var refusal = Refusal(() => new Replayer(log).Rebuild(projection));

        log.PendingActions.Should().Be(0, "the truncation ran before the first page read");
        refusal.ProjectionName.Should().Be(projection.Name);
        refusal.FirstRetainedSequence.Should().Be(keep);
        refusal.Message.Should().Contain(PrintedRange(1, keep - 1)).And.Contain("from a snapshot");
    }

    [Fact]
    public void R04_a_rebuild_to_a_target_refuses_when_a_truncation_before_its_first_tail_page_removes_events_above_the_snapshot()
    {
        using var fixture = StoreWith(20);
        var store = fixture.Store;
        const long watermark = 5;
        const long keep = 12;
        var target = store.LastSequence;
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(SnapshotAt(store, watermark));
        var log = new InterleavingEventLog(store)
            .Before(ReadKind.Page, ordinal: 1, () => store.Maintenance.TruncateBelow(keep, coveredThroughSequence: keep - 1));
        var projection = new SnapshotableSum();

        var refusal = Refusal(() => new Replayer(log).RebuildTo(projection, target, snapshots));

        log.PendingActions.Should().Be(0, "the truncation ran before the first page read");
        refusal.ProjectionName.Should().Be(projection.Name);
        refusal.RequestedSequence.Should().Be(target);
        refusal.FirstRetainedSequence.Should().Be(keep);
        refusal.Message.Should().Contain(PrintedRange(watermark + 1, keep - 1)).And.Contain("from a snapshot");
    }

    [Fact]
    public void R05_a_rebuild_refuses_when_a_truncation_between_its_pages_empties_the_log_it_began_on()
    {
        using var fixture = StoreWith(TwoAndAHalfPages);
        var store = fixture.Store;
        var head = store.LastSequence;
        var log = new InterleavingEventLog(store)
            .Before(ReadKind.Page, ordinal: 2, () => store.Maintenance.TruncateBelow(head + 1, coveredThroughSequence: head));
        var projection = new SnapshotableSum();

        var refusal = Refusal(() => new Replayer(log).Rebuild(projection));

        log.PendingActions.Should().Be(0, "the truncation ran before the second page read");
        refusal.ProjectionName.Should().Be(projection.Name);
        refusal.FirstRetainedSequence.Should().Be(0, "the log holds no event");
        refusal.Message.Should().Contain(PrintedRange(Replayer.PageSize + 1, head)).And.Contain("from a snapshot");
    }

    [Fact]
    public void R06_a_rebuild_refuses_when_a_truncation_before_its_prefix_probe_empties_the_log_it_began_on()
    {
        using var fixture = StoreWith(20);
        var store = fixture.Store;
        var head = store.LastSequence;
        var log = new InterleavingEventLog(store)
            .Before(ReadKind.Probe, ordinal: 1, () => store.Maintenance.TruncateBelow(head + 1, coveredThroughSequence: head));
        var projection = new SnapshotableSum();

        var refusal = Refusal(() => new Replayer(log).Rebuild(projection));

        log.PendingActions.Should().Be(0, "the truncation ran before the first floor probe");
        refusal.ProjectionName.Should().Be(projection.Name);
        refusal.FirstRetainedSequence.Should().Be(0, "the log holds no event");
        refusal.Message.Should().Contain(PrintedRange(1, head)).And.Contain("from a snapshot");
    }

    [Fact]
    public void R07_a_second_truncation_before_the_floor_probe_keeps_the_range_the_returned_page_showed()
    {
        // R01's arrange, and a second truncation that empties the log between the second tail page and the floor probe
        // that follows it.
        using var fixture = StoreWith(TwoAndAHalfPages);
        var store = fixture.Store;
        var head = store.LastSequence;
        const long watermark = 10;
        var cursorAfterFirstPage = watermark + Replayer.PageSize;
        var keep = Replayer.PageSize + (Replayer.PageSize / 2);
        var target = 2L * Replayer.PageSize;
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(SnapshotAt(store, watermark));
        var log = new InterleavingEventLog(store)
            .Before(ReadKind.Page, ordinal: 2, () => store.Maintenance.TruncateBelow(keep, coveredThroughSequence: keep - 1))
            .Before(ReadKind.Probe, ordinal: 2, () => store.Maintenance.TruncateBelow(head + 1, coveredThroughSequence: head));
        var projection = new SnapshotableSum();

        var refusal = Refusal(() => new Replayer(log).RebuildTo(projection, target, snapshots));

        log.PendingActions.Should().Be(0, "both truncations ran");
        refusal.ProjectionName.Should().Be(projection.Name);
        refusal.RequestedSequence.Should().Be(target);
        refusal.FirstRetainedSequence.Should().Be(0, "the log holds no event");
        refusal.Message.Should().Contain(PrintedRange(cursorAfterFirstPage + 1, keep - 1)).And.Contain("from a snapshot");
    }

    [Fact]
    public void R08_a_rebuild_to_a_target_below_the_newest_snapshot_of_an_emptied_log_refuses_and_names_that_snapshot()
    {
        using var emptied = new EmptiedLog();
        var target = emptied.Newest - 1;
        var projection = new SnapshotableSum();

        var refusal = Refusal(() => new Replayer(emptied.Store).RebuildTo(projection, target, emptied.Snapshots));

        refusal.ProjectionName.Should().Be(projection.Name);
        refusal.RequestedSequence.Should().Be(target);
        refusal.FirstRetainedSequence.Should().Be(0, "the log holds no event");
        refusal.Message.Should().Contain(PrintedRange(emptied.Older + 1, target))
            .And.Contain($"through {emptied.Newest}")
            .And.Contain("restore a backup")
            .And.NotContain("again", "a retry reads the same empty log and refuses the same way");
    }

    [Theory]
    [InlineData("RebuildTo")]
    [InlineData("RebuildFromSnapshot")]
    public void R09_a_rebuild_to_sequence_one_of_an_emptied_log_refuses_on_both_snapshot_doors(string door)
    {
        // No snapshot lies at or below sequence 1, so both doors fall back to the fold from empty.
        using var emptied = new EmptiedLog();
        const long target = 1;
        var projection = new SnapshotableSum();
        var replayer = new Replayer(emptied.Store);
        Action replay = door switch
        {
            "RebuildTo" => () => replayer.RebuildTo(projection, target, emptied.Snapshots),
            _ => () => replayer.RebuildFromSnapshot(projection, emptied.Snapshots, target),
        };

        var refusal = Refusal(replay);

        refusal.ProjectionName.Should().Be(projection.Name);
        refusal.RequestedSequence.Should().Be(target);
        refusal.FirstRetainedSequence.Should().Be(0, "the log holds no event");
        refusal.Message.Should().Contain(PrintedRange(1, target))
            .And.Contain($"through {emptied.Newest}")
            .And.Contain("restore a backup")
            .And.NotContain("again", "a retry reads the same empty log and refuses the same way");
    }

    [Fact]
    public void R10_a_rebuild_refuses_when_a_truncation_between_its_pages_removes_only_the_next_owed_event()
    {
        using var fixture = StoreWith(TwoAndAHalfPages);
        var store = fixture.Store;
        var keep = Replayer.PageSize + 2;
        var log = new InterleavingEventLog(store)
            .Before(ReadKind.Page, ordinal: 2, () => store.Maintenance.TruncateBelow(keep, coveredThroughSequence: keep - 1));
        var projection = new SnapshotableSum();

        var refusal = Refusal(() => new Replayer(log).Rebuild(projection));

        log.PendingActions.Should().Be(0, "the truncation ran before the second page read");
        refusal.ProjectionName.Should().Be(projection.Name);
        refusal.FirstRetainedSequence.Should().Be(keep);
        refusal.Message.Should().Contain(PrintedRange(Replayer.PageSize + 1, Replayer.PageSize + 1)).And.Contain("from a snapshot");
    }

    [Fact]
    public void R11_an_emptied_log_still_rebuilds_to_each_snapshot_at_or_below_the_target_and_plainly_to_the_empty_state()
    {
        using var emptied = new EmptiedLog();
        var replayer = new Replayer(emptied.Store);

        Rebuilt(p => replayer.RebuildTo(p, emptied.Newest, emptied.Snapshots))
            .Should().BeEquivalentTo(emptied.StateAtNewest, "the snapshot at the target needs no event");
        Rebuilt(p => replayer.RebuildTo(p, emptied.Newest + 4, emptied.Snapshots))
            .Should().BeEquivalentTo(emptied.StateAtNewest, "the log never held an event above the newest snapshot");
        Rebuilt(p => replayer.RebuildTo(p, emptied.Older, emptied.Snapshots))
            .Should().BeEquivalentTo(emptied.StateAtOlder, "the snapshot at the target needs no event");
        Rebuilt(p => replayer.Rebuild(p))
            .Should().BeEquivalentTo(new SnapshotableSum(), "a plain rebuild takes no snapshot store and folds what the log holds");

        static SnapshotableSum Rebuilt(Action<SnapshotableSum> rebuild)
        {
            var projection = new SnapshotableSum();
            rebuild(projection);
            return projection;
        }
    }

    [Fact]
    public void R12_a_truncation_between_pages_that_keeps_the_next_owed_event_leaves_the_rebuild_whole()
    {
        // The second page begins at the cursor's next sequence, so no owed event is missing.
        using var fixture = StoreWith(TwoAndAHalfPages);
        var store = fixture.Store;
        var expected = FoldedThrough(store, store.LastSequence);
        var keep = Replayer.PageSize + 1;
        var log = new InterleavingEventLog(store)
            .Before(ReadKind.Page, ordinal: 2, () => store.Maintenance.TruncateBelow(keep, coveredThroughSequence: keep - 1));
        var projection = new SnapshotableSum();

        new Replayer(log).Rebuild(projection);

        log.PendingActions.Should().Be(0, "the truncation ran before the second page read");
        projection.Should().BeEquivalentTo(expected);
    }

    [Fact]
    public void R13_a_rebuild_to_the_end_of_its_first_page_ignores_a_truncation_above_that_target()
    {
        // The removed events lie above the target, so the rebuild owes none of them.
        using var fixture = StoreWith(TwoAndAHalfPages);
        var store = fixture.Store;
        long target = Replayer.PageSize;
        var expected = FoldedThrough(store, target);
        var keep = target + 10;
        var log = new InterleavingEventLog(store)
            .Before(ReadKind.Page, ordinal: 2, () => store.Maintenance.TruncateBelow(keep, coveredThroughSequence: keep - 1));
        var projection = new SnapshotableSum();

        new Replayer(log).Rebuild(projection, target);

        log.PendingActions.Should().Be(0, "the truncation ran before the second page read");
        projection.Should().BeEquivalentTo(expected);
    }

    [Fact]
    public void R14_a_gap_in_a_log_that_was_never_truncated_is_folded_as_the_log_holds_it()
    {
        // The log's floor is 1, at or below the cursor, so the jump from 3 to 10 is a gap the log holds, not a truncation.
        var log = LogOf(1, 2, 3, 10, 11);
        const long watermark = 3;
        var target = log.LastSequence;
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(SnapshotAt(log, watermark));
        var projection = new SnapshotableSum();

        new Replayer(log).RebuildTo(projection, target, snapshots);

        projection.Should().BeEquivalentTo(FoldedThrough(log, target));
    }

    [Fact]
    public void R15_a_log_whose_head_is_above_its_last_event_still_rebuilds_from_a_snapshot_at_that_event()
    {
        // The log's floor is 1, at or below the snapshot's watermark, so a head above the last row is not a truncation.
        var rows = LogOf(1, 2, 3, 4, 5);
        var watermark = rows.LastSequence;
        var log = new OverstatedHeadLog(rows, lastSequence: watermark * 2);
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(SnapshotAt(rows, watermark));
        var projection = new SnapshotableSum();

        new Replayer(log).RebuildTo(projection, log.LastSequence, snapshots);

        projection.Should().BeEquivalentTo(FoldedThrough(rows, watermark));
    }

    [Fact]
    public void R16_a_rebuild_whose_log_an_append_extends_and_truncations_empty_refuses_or_returns_the_head_it_began_on()
    {
        // An append before the second page extends the log past the head the rebuild read first. A truncation before
        // the third page removes events above that head, and a second one empties the log before the floor probe. A
        // rebuild that folds past the head it read first owes those events and refuses; one that stops at that head
        // reads no third page and returns its state.
        const int initial = Replayer.PageSize + (Replayer.PageSize / 2);
        using var fixture = StoreWith(initial);
        var store = fixture.Store;
        var atFirstHead = FoldedThrough(store, store.LastSequence);
        var appendedHead = store.LastSequence + Replayer.PageSize;
        var firstMissing = (2L * Replayer.PageSize) + 1;
        const long removed = 200;
        var keep = firstMissing + removed;
        var log = new InterleavingEventLog(store)
            .Before(ReadKind.Page, ordinal: 2, () => store.Append(Enumerable.Range(initial + 1, Replayer.PageSize).Select(Data).ToList()))
            .Before(ReadKind.Page, ordinal: 3, () => store.Maintenance.TruncateBelow(keep, coveredThroughSequence: keep - 1))
            .Before(ReadKind.Probe, ordinal: 2, () => store.Maintenance.TruncateBelow(appendedHead + 1, coveredThroughSequence: appendedHead));
        var projection = new SnapshotableSum();

        var thrown = Record.Exception(() => new Replayer(log).Rebuild(projection));

        if (thrown is null)
        {
            projection.Should().BeEquivalentTo(atFirstHead, "a rebuild that returns holds every event through the head it read first");
            return;
        }

        var refusal = thrown.Should().BeOfType<TruncatedHistoryException>().Which;
        log.PendingActions.Should().Be(0, "the append and both truncations ran");
        refusal.ProjectionName.Should().Be(projection.Name);
        refusal.FirstRetainedSequence.Should().Be(0, "the log holds no event");
        refusal.Message.Should().Contain(PrintedRange(firstMissing, keep - 1)).And.Contain("from a snapshot");
    }

    [Fact]
    public void R17_a_rebuild_to_a_snapshot_of_an_emptied_log_loads_only_that_snapshot()
    {
        using var emptied = new EmptiedLog();
        var replayer = new Replayer(emptied.Store);

        RebuiltTo(emptied.Older, out var loadedForOlder).Should().BeEquivalentTo(emptied.StateAtOlder);
        loadedForOlder.Should().Equal(emptied.Older);
        RebuiltTo(emptied.Newest, out var loadedForNewest).Should().BeEquivalentTo(emptied.StateAtNewest);
        loadedForNewest.Should().Equal(emptied.Newest);

        SnapshotableSum RebuiltTo(long target, out IReadOnlyList<long> loaded)
        {
            var snapshots = new LoadCountingSnapshotStore(emptied.Snapshots, unreadableWatermark: null);
            var projection = new SnapshotableSum();
            replayer.RebuildTo(projection, target, snapshots);
            loaded = snapshots.LoadedWatermarks;
            return projection;
        }
    }

    [Fact]
    public void R18_a_rebuild_to_an_older_snapshot_of_an_emptied_log_restores_it_when_the_newest_snapshot_is_unreadable()
    {
        using var emptied = new EmptiedLog();
        var snapshots = new LoadCountingSnapshotStore(emptied.Snapshots, unreadableWatermark: emptied.Newest);
        var projection = new SnapshotableSum();

        new Replayer(emptied.Store).RebuildTo(projection, emptied.Older, snapshots);

        projection.Should().BeEquivalentTo(emptied.StateAtOlder);
    }

    [Fact]
    public void R19_a_rebuild_reads_past_a_short_page_when_the_log_returns_fewer_events_than_it_asked_for()
    {
        // The log holds more events than its page cap, so its first page is short and the fold owes the rest.
        const int pageCap = 100;
        const int count = 150;
        var rows = LogOf([.. Enumerable.Range(1, count).Select(n => (long)n)]);
        var projection = new SnapshotableSum();

        new Replayer(new PageCappedLog(rows, pageCap)).Rebuild(projection, count);

        projection.Should().BeEquivalentTo(FoldedThrough(rows, count));
    }

    [Fact]
    public void R20_a_rebuild_to_the_last_event_of_a_short_page_stops_there()
    {
        const int pageCap = 100;
        const int count = 150;
        var rows = LogOf([.. Enumerable.Range(1, count).Select(n => (long)n)]);
        var projection = new SnapshotableSum();

        new Replayer(new PageCappedLog(rows, pageCap)).Rebuild(projection, pageCap);

        projection.Should().BeEquivalentTo(FoldedThrough(rows, pageCap));
    }

    [Fact]
    public void R21_a_rebuild_that_an_append_and_then_an_emptying_truncation_overtake_refuses_or_returns_a_head_the_log_had()
    {
        // The rebuild begins at one and a half pages. One atomic append commits a full page before the second page
        // read, so the log's head jumps straight to the target. A truncation empties the log before the third page.
        const int initial = Replayer.PageSize + (Replayer.PageSize / 2);
        using var fixture = StoreWith(initial);
        var store = fixture.Store;
        var target = store.LastSequence + Replayer.PageSize;
        var atFirstHead = FoldedThrough(store, store.LastSequence);
        SnapshotableSum? atAppendedHead = null;
        var log = new InterleavingEventLog(store)
            .Before(ReadKind.Page, ordinal: 2, () =>
            {
                store.Append(Enumerable.Range(initial + 1, Replayer.PageSize).Select(Data).ToList());
                atAppendedHead = FoldedThrough(store, store.LastSequence);
            })
            .Before(ReadKind.Page, ordinal: 3, () => store.Maintenance.TruncateBelow(target + 1, coveredThroughSequence: target));
        var projection = new SnapshotableSum();

        var thrown = Record.Exception(() => new Replayer(log).Rebuild(projection, target));

        atAppendedHead.Should().NotBeNull("the append committed before the second page read");
        RefusedOrAtACommittedHead(thrown, projection, atFirstHead, atAppendedHead!);
    }

    [Fact]
    public void R22_a_rebuild_over_short_pages_that_an_append_overtakes_refuses_or_returns_a_head_the_log_had()
    {
        // The log serves at most pageCap events a read. The rebuild begins at a head inside its second short page, and
        // one atomic append moves the head past that page before the page is read.
        const int pageCap = 100;
        const int initial = pageCap + (pageCap / 2);
        const int appended = 2 * pageCap;
        using var fixture = StoreWith(initial);
        var store = fixture.Store;
        var atFirstHead = FoldedThrough(store, store.LastSequence);
        SnapshotableSum? atAppendedHead = null;
        var log = new InterleavingEventLog(new PageCappedLog(store, pageCap))
            .Before(ReadKind.Page, ordinal: 2, () =>
            {
                store.Append(Enumerable.Range(initial + 1, appended).Select(Data).ToList());
                atAppendedHead = FoldedThrough(store, store.LastSequence);
            });
        var projection = new SnapshotableSum();

        var thrown = Record.Exception(() => new Replayer(log).Rebuild(projection));

        atAppendedHead.Should().NotBeNull("the append committed before the second page read");
        RefusedOrAtACommittedHead(thrown, projection, atFirstHead, atAppendedHead!);
    }

    [Fact]
    public void R23_rebuild_all_does_not_return_its_projections_at_different_positions_when_a_truncation_empties_the_log_between_them()
    {
        // The first projection applies the target event, its last owed one, and a truncation empties the log before
        // the replayer reads anything for the second projection.
        using var fixture = StoreWith(5);
        var store = fixture.Store;
        var target = store.LastSequence;
        var first = new ActingProjection(target, () => store.Maintenance.TruncateBelow(target + 1, coveredThroughSequence: target));
        var second = new SnapshotableSum();

        var thrown = Record.Exception(() => new Replayer(store).RebuildAll([first, second], target));

        store.ReadFrom(0).Should().BeEmpty("the truncation ran once the first projection applied the target event");
        if (thrown is not null)
        {
            thrown.Should().BeOfType<TruncatedHistoryException>();
            return;
        }

        second.Should().BeEquivalentTo(first.State, "a RebuildAll that returns leaves every projection at one position");
    }

    // A rebuild the log changed under either refuses with TruncatedHistoryException, or returns a projection equal to
    // a plain fold through a head the log really had.
    private static void RefusedOrAtACommittedHead(Exception? thrown, SnapshotableSum projection, params SnapshotableSum[] committedHeads)
    {
        if (thrown is not null)
        {
            thrown.Should().BeOfType<TruncatedHistoryException>();
            return;
        }

        committedHeads.Should().ContainEquivalentOf(projection, "a rebuild that returns holds every event through a head the log had");
    }

    // R08, R09 and R11's arrange: five events, snapshots of SnapshotableSum at sequence 2 and at the head in the store's
    // own snapshot table, then the snapshot-verified TruncateBelow(head + 1) that leaves the log holding no event. The
    // states at both watermarks are folded before the truncation.
    private sealed class EmptiedLog : IDisposable
    {
        private readonly TempEventStore _fixture = StoreWith(5);

        public EmptiedLog()
        {
            Older = 2;
            Newest = Store.LastSequence;
            StateAtOlder = FoldedThrough(Store, Older);
            StateAtNewest = FoldedThrough(Store, Newest);
            Snapshots = new SqliteSnapshotStore(Store);
            Snapshots.Save(SnapshotAt(Store, Older));
            Snapshots.Save(SnapshotAt(Store, Newest));
            Store.Maintenance.TruncateBelow(Newest + 1, coveredProjections: [new SnapshotableSum().Name]);
            Store.ReadFrom(0).Should().BeEmpty("the truncation removed every event");
        }

        public SqliteEventStore Store => _fixture.Store;

        public SqliteSnapshotStore Snapshots { get; }

        public long Older { get; }

        public long Newest { get; }

        public SnapshotableSum StateAtOlder { get; }

        public SnapshotableSum StateAtNewest { get; }

        public void Dispose() => _fixture.Dispose();
    }

    private enum ReadKind
    {
        // A bounded read of more than one event: a page of the fold.
        Page,

        // A bounded read of one event: a floor probe.
        Probe,
    }

    // Passes every member through to the inner log; a double overrides only what it changes.
    private abstract class ForwardingEventLog(IEventLog inner) : IEventLog
    {
        public virtual long LastSequence => inner.LastSequence;

        public IReadOnlyList<EventEnvelope> ReadFrom(long afterSequence = 0) => inner.ReadFrom(afterSequence);

        public virtual IReadOnlyList<EventEnvelope> ReadFrom(long afterSequence, int limit) => inner.ReadFrom(afterSequence, limit);

        public IReadOnlyList<EventEnvelope> ReadStream(string streamId, long afterSequence = 0) => inner.ReadStream(streamId, afterSequence);

        public IReadOnlyList<EventEnvelope> ReadStreamLatest(string streamId, int count) => inner.ReadStreamLatest(streamId, count);

        public IReadOnlyList<EventEnvelope> ReadLatest(int count) => inner.ReadLatest(count);

        public IReadOnlyList<EventEnvelope> ReadByCorrelation(string correlationId) => inner.ReadByCorrelation(correlationId);

        public EventEnvelope? ReadById(string id) => inner.ReadById(id);

        public EventEnvelope? ReadBySequence(long sequence) => inner.ReadBySequence(sequence);

        public long StreamVersion(string streamId) => inner.StreamVersion(streamId);
    }

    // Runs each registered action once, just before the inner log serves the k-th bounded read of its kind. An action
    // stands in for a maintenance job that commits between two of the replayer's reads.
    private sealed class InterleavingEventLog(IEventLog inner) : ForwardingEventLog(inner)
    {
        private readonly Dictionary<(ReadKind Kind, int Ordinal), Action> _actions = [];
        private int _pages;
        private int _probes;

        // The registered actions that have not run.
        public int PendingActions => _actions.Count;

        public InterleavingEventLog Before(ReadKind kind, int ordinal, Action action)
        {
            _actions.Add((kind, ordinal), action);
            return this;
        }

        public override IReadOnlyList<EventEnvelope> ReadFrom(long afterSequence, int limit)
        {
            var read = limit == 1 ? (ReadKind.Probe, ++_probes) : (ReadKind.Page, ++_pages);
            if (_actions.Remove(read, out var action))
                action();
            return base.ReadFrom(afterSequence, limit);
        }
    }

    // Serves each bounded read with at most `pageCap` events.
    private sealed class PageCappedLog(IEventLog rows, int pageCap) : ForwardingEventLog(rows)
    {
        public override IReadOnlyList<EventEnvelope> ReadFrom(long afterSequence, int limit) =>
            base.ReadFrom(afterSequence, Math.Min(limit, pageCap));
    }

    // Passes every member through to the inner store and records the watermark of each snapshot it returns, blob
    // included. ListInfo returns metadata only, so it records nothing. A snapshot at `unreadableWatermark` stands in
    // for a blob the store cannot read: returning it throws instead.
    private sealed class LoadCountingSnapshotStore(ISnapshotStore inner, long? unreadableWatermark) : ISnapshotStore
    {
        private readonly List<long> _loaded = [];

        // The watermarks of the snapshots returned with their blobs, in the order they were returned.
        public IReadOnlyList<long> LoadedWatermarks => _loaded;

        public void Save(Snapshot snapshot) => inner.Save(snapshot);

        public Snapshot? TryLoadLatest(string projectionName) => Loaded(inner.TryLoadLatest(projectionName));

        public Snapshot? TryLoadLatestBefore(string projectionName, long throughSequence) =>
            Loaded(inner.TryLoadLatestBefore(projectionName, throughSequence));

        public Snapshot? TryLoad(string projectionName, long throughSequence) =>
            Loaded(inner.TryLoad(projectionName, throughSequence));

        public IReadOnlyList<Snapshot> List(string projectionName) =>
            [.. inner.List(projectionName).Select(s => Loaded(s)!)];

        public IReadOnlyList<SnapshotInfo> ListInfo(string projectionName) => inner.ListInfo(projectionName);

        public void Delete(string projectionName, long throughSequence) => inner.Delete(projectionName, throughSequence);

        private Snapshot? Loaded(Snapshot? snapshot)
        {
            if (snapshot is null)
                return null;
            if (snapshot.ThroughSequence == unreadableWatermark)
                throw new InvalidDataException($"The blob of the snapshot at {snapshot.ThroughSequence} is unreadable.");
            _loaded.Add(snapshot.ThroughSequence);
            return snapshot;
        }
    }

    // A SnapshotableSum that runs `action` once, right after it applies the event at `sequence`. The action stands in
    // for a maintenance job that commits once the projection has its last owed event.
    private sealed class ActingProjection(long sequence, Action action) : IProjection
    {
        private Action? _pending = action;

        public SnapshotableSum State { get; } = new();

        public string Name => State.Name;

        public long Position => State.Position;

        public void Reset() => State.Reset();

        public void Apply(EventEnvelope @event)
        {
            State.Apply(@event);
            if (@event.Sequence != sequence || _pending is not { } run)
                return;
            _pending = null;
            run();
        }
    }

    // Reports `lastSequence` as its head over rows that end below it.
    private sealed class OverstatedHeadLog(IEventLog rows, long lastSequence) : ForwardingEventLog(rows)
    {
        public override long LastSequence => lastSequence;
    }
}
