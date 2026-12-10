using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// A row holding a value the store never writes (here an integer too large for its 32-bit field, which SQLite accepts
/// because it does not enforce a column's type). The integrity walk is the consumer's tamper alarm, so it must report
/// the row as a divergence rather than throw; a read must fail with a typed error that names the row rather than a
/// reader exception with no sequence in it. Tampering goes through a raw connection, the only way to reach this state.
/// </summary>
public sealed class DamagedRowValueTests
{
    private static readonly DateTimeOffset Origin = new(2026, 9, 28, 12, 0, 0, TimeSpan.Zero);

    // One past int.MaxValue would do; this is the value the inspector probe measured, well clear of the boundary.
    private const long OutOfRangeSchemaVersion = 3_000_000_000;

    private const long DamagedSequence = 2;

    private static (TempDbPath Path, SqliteConnectionFactory Factory, SqliteEventStore Store) OpenWithDamagedRow()
    {
        var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
        });
        var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        for (var n = 1; n <= 3; n++)
            store.Append(new EventData { StreamId = "s", Kind = "test.n.v1", Payload = $$"""{"n":{{n}}}""", SchemaVersion = 1 });

        SqliteRaw.Exec(factory, $"UPDATE events SET schema_version = {OutOfRangeSchemaVersion} WHERE sequence = {DamagedSequence};");
        return (path, factory, store);
    }

    [Fact]
    public void The_integrity_walk_reports_an_out_of_range_value_as_a_divergence_at_its_row()
    {
        var (path, _, store) = OpenWithDamagedRow();
        using (path)
        using (store)
        {
            var report = store.VerifyIntegrity();

            report.IsValid.Should().BeFalse();
            report.FirstDivergenceSequence.Should().Be(DamagedSequence);
            report.Failure.Should().Contain($"sequence {DamagedSequence}").And.Contain("out-of-range");
        }
    }

    [Fact]
    public void A_read_that_reaches_an_out_of_range_value_fails_with_a_typed_error_naming_the_row()
    {
        var (path, _, store) = OpenWithDamagedRow();
        using (path)
        using (store)
        {
            var read = () => store.ReadFrom();

            read.Should().Throw<InvalidDataException>().WithMessage($"*sequence {DamagedSequence}*altered outside the store*");
        }
    }

    [Fact]
    public void A_read_that_stops_below_the_damaged_row_is_unaffected()
    {
        var (path, _, store) = OpenWithDamagedRow();
        using (path)
        using (store)
            store.ReadFrom(afterSequence: 0, limit: 1).Select(e => e.Sequence).Should().Equal(1);
    }

    // The anchor and marker tables declare every column NOT NULL, so a NULL takes a table rebuilt outside the store:
    // the only way to reach this state, and the walk must report it rather than throw on the reader's NULL check.
    private static void RebuildWithNulls(SqliteConnectionFactory factory, string table, string columns, string values) =>
        SqliteRaw.Exec(factory,
            $"DROP TABLE IF EXISTS {table}; CREATE TABLE {table} ({columns}); INSERT INTO {table} VALUES ({values});");

    [Fact]
    public void A_NULL_in_the_head_anchor_row_is_reported_by_both_checks_and_does_not_stop_the_store_opening()
    {
        var (path, factory, store) = OpenWithDamagedRow();
        using (path)
        {
            store.Dispose();
            SqliteRaw.Exec(factory, $"UPDATE events SET schema_version = 1 WHERE sequence = {DamagedSequence};");
            RebuildWithNulls(factory, "chain_head", "id INTEGER PRIMARY KEY, head_sequence INTEGER, head_anchor BLOB", "1, NULL, NULL");

            using var reopened = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());

            var walk = reopened.VerifyIntegrity();
            walk.IsValid.Should().BeFalse();
            walk.Failure.Should().Contain("head-anchor row").And.Contain("NULL");
            reopened.VerifyHead().Status.Should().Be(Metatron.Security.HeadIntegrityStatus.AnchorMismatch);
        }
    }

    [Fact]
    public void A_NULL_in_the_re_chain_marker_row_is_reported_by_the_integrity_walk()
    {
        var (path, factory, store) = OpenWithDamagedRow();
        using (path)
        using (store)
        {
            SqliteRaw.Exec(factory, $"UPDATE events SET schema_version = 1 WHERE sequence = {DamagedSequence};");
            RebuildWithNulls(factory, "chain_rechain",
                "id INTEGER PRIMARY KEY, break_sequence INTEGER, old_predecessor_hash BLOB, new_predecessor_hash BLOB, marker BLOB",
                "1, NULL, NULL, NULL, NULL");

            var walk = store.VerifyIntegrity();

            walk.IsValid.Should().BeFalse();
            walk.Failure.Should().Contain("re-chain marker row").And.Contain("NULL");
        }
    }
}
