using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// A stored <c>chain_hash</c> of the wrong length on a row the store reads as a <b>seed</b> (the predecessor a ranged
/// walk or an append chains from). A chain hash is always 32 bytes, so any other length can only come from a write
/// outside the store: it is tampering. A verifier must report it as a failed check and a writer must refuse with an
/// error that names the damaged row; neither may surface the hash primitive's argument check as if the caller had
/// passed a bad argument. Tampering goes through a raw connection, the only way to reach this state.
/// </summary>
public sealed class DamagedChainHashTests
{
    private static readonly DateTimeOffset Origin = new(2026, 9, 27, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int n) => new()
    {
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
    };

    private static (TempDbPath Path, SqliteConnectionFactory Factory, SqliteEventStore Store) OpenWithThreeEvents(bool keyedChain)
    {
        var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
        });
        var store = new SqliteEventStore(
            factory, new ManualClock(Origin), new MonotonicIdGenerator(),
            chainKeyProvider: keyedChain ? new InMemoryKeyProvider() : null);
        for (var n = 1; n <= 3; n++)
            store.Append(Data(n));
        return (path, factory, store);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_ranged_walk_over_a_damaged_predecessor_reports_tampering(bool keyedChain)
    {
        var (path, factory, store) = OpenWithThreeEvents(keyedChain);
        using var _ = path;
        using var __ = store;

        // Row 2 seeds a walk that starts at row 3.
        SqliteRaw.Exec(factory, "UPDATE events SET chain_hash = x'0102' WHERE sequence = 2;");

        var report = store.VerifyIntegrity(fromSequence: 3);

        report.IsValid.Should().BeFalse("a damaged predecessor is tampering, not a usage error");
        report.FirstDivergenceSequence.Should().Be(2, "the damage is on the row that seeds the walk");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_append_onto_a_damaged_head_is_refused_and_names_the_row(bool keyedChain)
    {
        var (path, factory, store) = OpenWithThreeEvents(keyedChain);
        using var _ = path;
        using var __ = store;

        SqliteRaw.Exec(factory, "UPDATE events SET chain_hash = x'0102' WHERE sequence = 3;");

        var act = () => store.Append(Data(4));

        act.Should().Throw<InvalidOperationException>()
            .Where(e => e.Message.Contains("sequence 3", StringComparison.Ordinal), "the error names the damaged row");
        store.ReadFrom(0).Should().HaveCount(3, "nothing is appended onto a damaged chain");
    }
}
