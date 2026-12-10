using Metatron.Maintenance;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The integrity walk's verdicts at the edges the tamper batteries do not reach (Metatron ADR-0017 / ADR-0025 /
/// ADR-0086): a hash hole after chained rows, a forged or malformed re-chain marker, an orphan marker found by a ranged
/// walk that ends exactly at the head, an anchor forged in place, and a ranged walk anchored on a pre-chain row. Each
/// verdict must be a report naming the right sequence and cause — never a crash, and never a pass.
/// </summary>
public sealed class SqliteIntegrityEdgeTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int n) => new()
    {
        StreamId = "s" + (n % 3),
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
    };

    private static SqliteConnectionFactory Factory(string dbFile) =>
        new(new SqliteDatabaseOptions { DataSource = dbFile, Pooling = false, AllowUnencryptedAtRest = true });

    private static SqliteEventStore Open(SqliteConnectionFactory factory) =>
        new(factory, new ManualClock(Origin), new MonotonicIdGenerator());

    private static void Seed(SqliteEventStore store, int count)
    {
        for (var n = 1; n <= count; n++)
            store.Append(Data(n));
    }

    // Leaves a bounded re-chain in progress: rewriting sequence 4 three rows per transaction and stopping after two
    // committed transactions re-hashes 4..9 and records the one authenticated break at sequence 10.
    private static void LeaveARechainInProgress(SqliteEventStore store)
    {
        var options = new PayloadRewriteOptions { MaxRowsPerTransaction = 3, MaxTransactionDuration = Timeout.InfiniteTimeSpan };
        var stop = () => store.Maintenance.RewritePayloads([new PayloadRewrite(4, """{"n":40}""")], options, new StopAfter(windows: 2));
        stop.Should().Throw<StoppedException>();
        store.VerifyIntegrity().IsValid.Should().BeTrue("precondition: a re-chain in progress verifies");
    }

    [Fact]
    public void A_missing_hash_after_chained_rows_is_reported_at_that_row_as_a_hole()
    {
        using var path = new TempDbPath();
        var factory = Factory(path.DbFile);
        using var store = Open(factory);
        Seed(store, 5);
        SqliteRaw.Exec(factory, "UPDATE events SET chain_hash = NULL WHERE sequence = 3;");

        var report = store.VerifyIntegrity();

        report.IsValid.Should().BeFalse();
        report.FirstDivergenceSequence.Should().Be(3);
        report.Failure.Should().Be("Row 3 has no chain hash but follows chained rows.");
    }

    [Fact]
    public void A_forged_re_chain_marker_is_reported_at_the_break_naming_the_marker()
    {
        using var path = new TempDbPath();
        var factory = Factory(path.DbFile);
        using var store = Open(factory);
        Seed(store, 20);
        LeaveARechainInProgress(store);
        SqliteRaw.Exec(factory, "UPDATE chain_rechain SET marker = zeroblob(32) WHERE id = 1;");

        var report = store.VerifyIntegrity();

        report.IsValid.Should().BeFalse();
        report.FirstDivergenceSequence.Should().Be(10);
        report.Failure.Should().Be(
            "Re-chain marker at sequence 10 does not match the log: it failed authentication or its recorded predecessor " +
            "differs from the stored chain; the rows or the marker were altered outside a sanctioned re-chain.");
    }

    [Fact]
    public void A_re_chain_marker_holding_a_hash_of_the_wrong_length_is_a_divergence_not_a_crash()
    {
        // A marker is data read from the file, so a malformed one is tampering to REPORT — the walk must not hand the
        // short hash to the marker MAC (which refuses it as a caller error) and throw instead of answering.
        using var path = new TempDbPath();
        var factory = Factory(path.DbFile);
        using var store = Open(factory);
        Seed(store, 20);
        LeaveARechainInProgress(store);
        SqliteRaw.Exec(factory, "UPDATE chain_rechain SET new_predecessor_hash = zeroblob(31) WHERE id = 1;");

        var report = store.VerifyIntegrity();

        report.IsValid.Should().BeFalse();
        report.FirstDivergenceSequence.Should().Be(10);
        report.Failure.Should().Be(
            "Re-chain marker at sequence 10 does not match the log: it failed authentication or its recorded predecessor " +
            "differs from the stored chain; the rows or the marker were altered outside a sanctioned re-chain.");
    }

    [Fact]
    public void A_ranged_walk_ending_exactly_at_the_head_still_finds_an_orphan_marker()
    {
        using var path = new TempDbPath();
        var factory = Factory(path.DbFile);
        using var store = Open(factory);
        Seed(store, 5);
        SqliteRaw.Exec(factory,
            "INSERT INTO chain_rechain (id, break_sequence, old_predecessor_hash, new_predecessor_hash, marker) " +
            "VALUES (1, 99, zeroblob(32), zeroblob(32), zeroblob(32));");

        var report = store.VerifyIntegrity(fromSequence: 1, toSequence: 5);

        report.IsValid.Should().BeFalse("a walk that reached the head without meeting the break has found an orphan");
        report.FirstDivergenceSequence.Should().Be(99);
        report.Failure.Should().Contain("beyond the log head 5");
    }

    [Fact]
    public void A_head_anchor_forged_in_place_is_reported_at_the_head_not_past_it()
    {
        // Only a dropped tail diverges at head + 1 (the first missing row); an anchor that simply does not match the
        // intact head is a divergence AT the head.
        using var path = new TempDbPath();
        var factory = Factory(path.DbFile);
        using var store = Open(factory);
        Seed(store, 5);
        SqliteRaw.Exec(factory, "UPDATE chain_head SET head_anchor = zeroblob(32) WHERE id = 1;");

        var report = store.VerifyIntegrity();

        report.IsValid.Should().BeFalse();
        report.FirstDivergenceSequence.Should().Be(5);
    }

    [Fact]
    public void A_ranged_walk_anchored_on_a_pre_chain_row_starts_from_genesis()
    {
        // Rows 1..2 predate the chain (no hash); rows 3..4 were appended after and chain from genesis. A walk from 3 has
        // a predecessor with no stored hash, which must read as "anchor on genesis", not fail to read.
        using var path = new TempDbPath();
        var factory = Factory(path.DbFile);
        using var store = Open(factory);
        SqliteRaw.InsertPreChainRows(factory, 2);
        store.Append(Data(3));
        store.Append(Data(4));

        var report = store.VerifyIntegrity(fromSequence: 3, toSequence: long.MaxValue);

        report.IsValid.Should().BeTrue(report.Failure);
        report.CheckedCount.Should().Be(2);
    }

    [Fact]
    public void A_bounded_rewrite_over_a_log_with_pre_chain_rows_is_refused_with_the_adoption_remedy()
    {
        using var path = new TempDbPath();
        var factory = Factory(path.DbFile);
        using var store = Open(factory);
        SqliteRaw.InsertPreChainRows(factory, 2);
        store.Append(Data(3));
        store.Append(Data(4));

        var act = () => store.Maintenance.RewritePayloads([new PayloadRewrite(3, """{"n":30}""")]);

        act.Should().Throw<InvalidOperationException>().WithMessage(
            "Cannot rewrite payloads with a bounded re-chain: the log still carries rows written before the hash chain " +
            "existed (ADR-0017). Adopt them into the chain with Maintenance.RechainLog() first, then retry.*");
    }

    private sealed class StopAfter(int windows) : IProgress<PayloadRewriteProgress>
    {
        public void Report(PayloadRewriteProgress value)
        {
            if (value.CommittedTransactions == windows)
                throw new StoppedException();
        }
    }

    private sealed class StoppedException : Exception
    {
        public StoppedException()
            : base("Test stop: simulates a failure between two committed transactions.")
        {
        }

        public StoppedException(string message)
            : base(message)
        {
        }

        public StoppedException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }
}
