using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The explicit owner requirement: <see cref="SqliteEventStore.VerifyHead"/>,
/// <see cref="SqliteEventStore.ChainHashAt"/>, and the incremental
/// <see cref="SqliteEventStore.VerifyIntegrity(long, long)"/> are PURELY READ-ONLY — they must never mutate
/// the database (no anchor re-commit, no stray UPDATE, no autocommit side effect). Proven two ways: a rendering of
/// every row of every user table is identical before and after the calls, and <c>PRAGMA data_version</c> on a connection
/// held open across them does not move, which it does whenever another connection commits a change — so it also sees
/// a change the call made and then undid, which leaves every table rendering as before. Run on a clean log AND on a
/// tampered (verify-returns-false) log — the failure path must also be side-effect-free.
/// </summary>
public sealed class VerifyHeadNoWriteTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(string stream, int i) => new()
    {
        StreamId = stream,
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{i}}}""",
        SchemaVersion = 1,
    };

    // Many calls, not one or two: a write could be keyed to a call count (a re-anchor every N calls, a cache refreshed
    // on the k-th call), which only enough repeats reach.
    private const int Repeats = 25;

    [Fact]
    public void VerifyHead_performs_no_writes_on_a_clean_log()
    {
        var (path, factory, store) = NewStore();
        using var _ = path;
        using (store)
        {
            for (var i = 1; i <= 8; i++)
                store.Append(Data("s", i));

            ShouldPerformNoWrites(factory, () => store.VerifyHead().IsIntact.Should().BeTrue(), "VerifyHead must not mutate the database");
        }
    }

    [Fact]
    public void VerifyHead_performs_no_writes_even_when_it_reports_a_broken_head()
    {
        // The failure path is the dangerous one to get wrong (a "repair on detect" would silently re-bless a
        // truncation). Tamper so VerifyHead returns false, then prove repeated calls never touch the bytes.
        var (path, factory, store) = NewStore();
        using var _ = path;
        using (store)
        {
            for (var i = 1; i <= 6; i++)
                store.Append(Data("s", i));
            SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence > 4;"); // tail truncation

            ShouldPerformNoWrites(
                factory,
                () => store.VerifyHead().IsIntact.Should().BeFalse("the head is truncated"),
                "a broken-head verdict must not 're-anchor' the truncated head");
        }
    }

    [Fact]
    public void VerifyHead_performs_no_writes_when_the_anchor_row_is_missing()
    {
        // NoAnchor is the state an over-eager implementation might 'fix' by re-seeding the anchor — which is
        // exactly the ADR-0025 laundering bug. Prove the missing anchor stays missing across many calls.
        var (path, factory, store) = NewStore();
        using var _ = path;
        using (store)
        {
            for (var i = 1; i <= 5; i++)
                store.Append(Data("s", i));
            SqliteRaw.Exec(factory, "DELETE FROM chain_head;");

            SqliteRaw.LogicalStateChecksum(factory)
                .Should().Contain("[chain_head]\n[", "the anchor row was deleted, so its table renders with no rows");
            ShouldPerformNoWrites(
                factory,
                () => store.VerifyHead().Status.Should().Be(Metatron.Security.HeadIntegrityStatus.NoAnchor),
                "VerifyHead must not re-seed a missing anchor");
        }
    }

    [Fact]
    public void ChainHashAt_performs_no_writes()
    {
        var (path, factory, store) = NewStore();
        using var _p = path;
        using (store)
        {
            for (var i = 1; i <= 8; i++)
                store.Append(Data("s", i));

            ShouldPerformNoWrites(
                factory,
                () =>
                {
                    // Hit in-range, the head, below the log, and beyond it — none may write.
                    store.ChainHashAt(0).Should().BeNull();
                    store.ChainHashAt(4).Should().NotBeNull();
                    store.ChainHashAt(8).Should().NotBeNull();
                    store.ChainHashAt(99).Should().BeNull();
                },
                "ChainHashAt is a read-only point lookup");
        }
    }

    [Fact]
    public void Incremental_VerifyIntegrity_from_a_watermark_performs_no_writes()
    {
        // A ranged forward walk (fromSequence > 1) trusts the prefix and asserts internal consistency — it must
        // NOT re-chain or re-anchor anything. Prove it on a clean log AND from various watermarks.
        var (path, factory, store) = NewStore();
        using var _ = path;
        using (store)
        {
            for (var i = 1; i <= 10; i++)
                store.Append(Data("s", i));

            ShouldPerformNoWrites(
                factory,
                () =>
                {
                    store.VerifyIntegrity(fromSequence: 5).IsValid.Should().BeTrue();
                    store.VerifyIntegrity(fromSequence: 8).IsValid.Should().BeTrue();
                    store.VerifyIntegrity().IsValid.Should().BeTrue(); // the full backstop walk is also read-only
                },
                "verification never writes");
        }
    }

    // Runs the calls Repeats times; after each run every table must render as before, and at the end no other
    // connection may have committed anything.
    private static void ShouldPerformNoWrites(SqliteConnectionFactory factory, Action calls, string because)
    {
        using var watcher = factory.Open();
        var versionBefore = DataVersion(watcher);
        var before = SqliteRaw.LogicalStateChecksum(factory);
        for (var run = 0; run < Repeats; run++)
        {
            calls();
            SqliteRaw.LogicalStateChecksum(factory).Should().Be(before, because);
        }

        DataVersion(watcher).Should().Be(versionBefore, $"{because}: no other connection committed anything");
    }

    // PRAGMA data_version: a per-connection counter that changes when another connection commits a change to the
    // database (a statement that changes no stored byte commits nothing, so it does not move it).
    private static long DataVersion(Microsoft.Data.Sqlite.SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA data_version;";
        return (long)cmd.ExecuteScalar()!;
    }

    // A file-backed unkeyed store so a raw connection can read the on-disk rows/anchor for the checksum.
    private static (TempDbPath Path, SqliteConnectionFactory Factory, SqliteEventStore Store) NewStore()
    {
        var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
        var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        return (path, factory, store);
    }
}
