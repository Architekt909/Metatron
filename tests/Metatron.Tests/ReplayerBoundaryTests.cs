using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using Metatron.Projections;
using Metatron.Snapshots;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The replayer's retention guards at their exact boundaries (Metatron ADR-0009 / ADR-0048 / ADR-0064), the refusal
/// messages a consumer acts on, and the Reset-before-restore step of the snapshot path. The logs here are
/// <see cref="ListEventLog"/>s holding real sequences, so a truncated prefix is modelled exactly: events below the
/// first retained sequence simply are not there.
/// </summary>
public sealed class ReplayerBoundaryTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventEnvelope Event(long sequence) => new()
    {
        Id = "evt-" + sequence.ToString(CultureInfo.InvariantCulture),
        Sequence = sequence,
        OccurredAt = Origin,
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{sequence}}}""",
        SchemaVersion = 1,
    };

    // A log that retains only [first..last]: everything below `first` was truncated away.
    private static ListEventLog Retaining(long first, long last) =>
        new([.. Enumerable.Range((int)first, (int)(last - first + 1)).Select(s => Event(s))]);

    private static Snapshot SnapshotOf(SnapshotableSum state, int stateVersion = 0) => new()
    {
        ProjectionName = state.Name,
        ThroughSequence = state.Position,
        State = state.CaptureState(),
        CreatedAt = Origin,
        StateVersion = stateVersion,
    };

    private static SnapshotableSum SumThrough(long sequence)
    {
        var projection = new SnapshotableSum();
        new Replayer(Retaining(1, sequence)).Rebuild(projection);
        return projection;
    }

    [Fact]
    public void Rebuild_to_sequence_one_refuses_when_sequence_one_itself_was_truncated()
    {
        // The guard's lowest boundary: target 1 needs event 1. Only target 0 (the empty state) needs nothing.
        var log = Retaining(2, 4);

        var act = () => new Replayer(log).Rebuild(new SummingProjection(), throughSequence: 1);

        act.Should().Throw<TruncatedHistoryException>()
            .Which.Message.Should().Be(
                "Cannot rebuild 'test.sum' to sequence 1 from scratch: events 1..1 were truncated. Provide a snapshot " +
                "store holding a snapshot at or below the target.");
    }

    [Fact]
    public void RebuildTo_restores_a_snapshot_taken_exactly_at_the_target_even_after_later_history_was_truncated()
    {
        // Snapshots at 5 and 6 cover the truncation below 7. Rebuilding to 5 restores the snapshot AT 5 and needs no
        // event at all, so the truncated 6 is irrelevant: this is a correct, reachable state, not a gap.
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(SnapshotOf(SumThrough(5)));
        snapshots.Save(SnapshotOf(SumThrough(6)));
        var projection = new SnapshotableSum();

        new Replayer(Retaining(7, 8)).RebuildTo(projection, throughSequence: 5, snapshots);

        projection.Sum.Should().Be(1 + 2 + 3 + 4 + 5);
        projection.Position.Should().Be(5);
    }

    [Fact]
    public void RebuildTo_names_the_truncated_gap_between_the_snapshot_and_the_retained_tail()
    {
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(SnapshotOf(SumThrough(5)));

        var act = () => new Replayer(Retaining(8, 9)).RebuildTo(new SnapshotableSum(), throughSequence: 9, snapshots);

        act.Should().Throw<TruncatedHistoryException>()
            .Which.Message.Should().Be(
                "Cannot rebuild 'test.snapsum' to sequence 9: events 6..7 were truncated and the newest usable " +
                "snapshot only covers through 5.");
    }

    [Fact]
    public void Resuming_from_a_snapshot_resets_the_projection_before_restoring_it()
    {
        // A projection over an external row set (IProjection's "external, e.g. a SQLite table" case): Reset clears the
        // rows and RestoreState inserts the snapshot's rows. Rewinding a projection that already folded to the head
        // must not leave the rows the snapshot does not contain behind.
        var log = Retaining(1, 4);
        var projection = new RowSetProjection();
        new Replayer(log).Rebuild(projection);
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(new Snapshot
        {
            ProjectionName = projection.Name,
            ThroughSequence = 2,
            State = RowSetProjection.Encode([1, 2]),
            CreatedAt = Origin,
        });

        new Replayer(log).RebuildTo(projection, throughSequence: 2, snapshots);

        projection.Rows.Should().BeEquivalentTo([1L, 2L], "rows 3 and 4 were folded after the snapshot and must be gone");
    }

    [Fact]
    public void A_stale_format_snapshot_is_refused_with_a_message_naming_both_versions_and_the_recovery()
    {
        var snapshots = new InMemorySnapshotStore();
        snapshots.Save(SnapshotOf(SumThrough(2), stateVersion: 1));

        var act = () => new Replayer(Retaining(1, 4)).RebuildFromSnapshot(new VersionedSum(), snapshots);

        act.Should().Throw<SnapshotStateVersionMismatchException>()
            .Which.Message.Should().Be(
                "Snapshot for projection 'test.snapsum' was captured at state version 1, but the projection now reports " +
                "state version 2: the snapshot format is stale. Rebuild 'test.snapsum' from events (and re-snapshot); " +
                "a matching snapshot is required to resume from one.");
    }

    [Fact]
    public void RebuildFromSnapshot_reports_a_null_projection_before_any_other_argument()
    {
        var act = () => new Replayer(Retaining(1, 1)).RebuildFromSnapshot(null!, null!);

        act.Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("projection");
    }

    [Fact]
    public void RebuildTo_reports_a_null_projection_before_an_out_of_range_target()
    {
        var act = () => new Replayer(Retaining(1, 1)).RebuildTo(null!, throughSequence: -1);

        act.Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("projection");
    }

    // Every rebuild entry point refuses a negative target the same way, before it touches the projection. Only
    // RebuildTo used to; the others folded nothing and returned an empty state as if the target were valid.
    [Theory]
    [InlineData("Rebuild")]
    [InlineData("RebuildAll")]
    [InlineData("RebuildFromSnapshot")]
    [InlineData("RebuildTo")]
    public void Every_rebuild_entry_point_refuses_a_negative_target_without_touching_the_projection(string entryPoint)
    {
        var replayer = new Replayer(Retaining(1, 3));
        var projection = new SnapshotableSum();
        replayer.Rebuild(projection);
        var before = projection.Position;

        Action act = entryPoint switch
        {
            "Rebuild" => () => replayer.Rebuild(projection, throughSequence: -1),
            "RebuildAll" => () => replayer.RebuildAll([projection], throughSequence: -1),
            "RebuildFromSnapshot" => () => replayer.RebuildFromSnapshot(projection, new InMemorySnapshotStore(), throughSequence: -1),
            _ => () => replayer.RebuildTo(projection, throughSequence: -1),
        };

        act.Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("throughSequence");
        projection.Position.Should().Be(before, "a refused rebuild must not reset the projection first");
    }

    // The set of sequences folded, held as rows the way a table-backed projection holds them. RestoreState INSERTS the
    // snapshot's rows (it does not clear first — clearing is Reset's job), exactly like loading a snapshot into a table.
    private sealed class RowSetProjection : IProjection, ISnapshotable
    {
        public string Name => "test.rows";

        public long Position { get; private set; }

        public HashSet<long> Rows { get; } = [];

        public static byte[] Encode(long[] rows) => JsonSerializer.SerializeToUtf8Bytes(rows);

        public void Reset()
        {
            Rows.Clear();
            Position = 0;
        }

        public void Apply(EventEnvelope @event)
        {
            Rows.Add(@event.Sequence);
            Position = @event.Sequence;
        }

        public byte[] CaptureState() => Encode([.. Rows]);

        public void RestoreState(byte[] state)
        {
            var rows = JsonSerializer.Deserialize<long[]>(state) ?? [];
            Rows.UnionWith(rows);
            Position = rows.Length == 0 ? 0 : rows.Max();
        }
    }

    // SnapshotableSum's shape after a (hypothetical) state-format change: it now reports state version 2.
    private sealed class VersionedSum : IProjection, ISnapshotable
    {
        public string Name => "test.snapsum";

        public long Position { get; private set; }

        public int StateVersion => 2;

        public void Reset() => Position = 0;

        public void Apply(EventEnvelope @event) => Position = @event.Sequence;

        public byte[] CaptureState()
        {
            var state = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(state, Position);
            return state;
        }

        public void RestoreState(byte[] state) => Position = BinaryPrimitives.ReadInt64LittleEndian(state);
    }
}
