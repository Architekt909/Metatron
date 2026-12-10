using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// VerifyIntegrity must read the whole chain + head-anchor against ONE pinned WAL snapshot (ADR-0046).
/// The walk runs several statements — the predecessor-hash probe, the row scan, the actual-head read,
/// the anchor read. If each ran in its own autocommit snapshot, an append committing between the row scan
/// (which stops at head N) and the head/anchor read (which now sees N+1) would make the recorded anchor
/// disagree with the rows the walk actually checked, and verify would FALSELY report a truncation/divergence
/// on a perfectly intact log. Pinning a single deferred read snapshot closes that window.
/// </summary>
public sealed class VerifyIntegritySnapshotTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(string stream, int i) => new()
    {
        StreamId = stream,
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{i}}}""",
        SchemaVersion = 1,
    };

    [Fact]
    [Trait("Category", "Release")] // 57 s on the Mac, suite of 2026-11-09
    public void Verify_never_falsely_fails_on_an_intact_log_while_a_writer_appends_concurrently()
    {
        // A real file-backed store (pooled reads: VerifyIntegrity runs on a separate read connection, so a
        // concurrent committed append is visible mid-walk). A keyed chain + head anchor (ADR-0025) means every
        // append re-commits the anchor atomically with the row, so the log is ALWAYS internally consistent at
        // any commit boundary — therefore a whole-log VerifyIntegrity must NEVER return IsValid == false here.
        // Were the walk's statements not pinned to one snapshot, it could observe row-head N and anchor-head N+1 and
        // report a spurious "head was truncated" / divergence.
        // The file is unencrypted and runs synchronous = NORMAL: snapshot visibility depends on neither the page
        // cipher nor when SQLite fsyncs, and NORMAL only makes commits (so interleavings) more frequent.
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = true, // pooled read connections — the path where a concurrent commit can be observed mid-walk
            AllowUnencryptedAtRest = true,
            Synchronous = SqliteSynchronous.Normal,
        });
        using var store = new SqliteEventStore(
            factory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: new InMemoryKeyProvider());

        // Seed a non-empty log so the very first verify already has a head anchor to check.
        for (var i = 1; i <= 20; i++)
            store.Append(Data("s", i));

        const int appends = 400;
        var appendFailure = (Exception?)null;
        var writer = new Thread(() =>
        {
            try
            {
                for (var i = 0; i < appends; i++)
                    store.Append(Data("s", i));
            }
            catch (Exception ex)
            {
                appendFailure = ex;
            }
        });

        writer.Start();

        // Hammer verify while the writer races ahead. Every single verdict must be valid — the log is intact at
        // every commit boundary, so any false failure is the snapshot-isolation bug.
        var verifications = 0;
        while (writer.IsAlive)
        {
            var report = store.VerifyIntegrity();
            report.IsValid.Should().BeTrue(
                $"an intact, atomically-anchored log must verify clean even under concurrent appends " +
                $"(failure: {report.Failure}; firstDivergence: {report.FirstDivergenceSequence})");
            verifications++;
        }

        writer.Join();
        appendFailure.Should().BeNull("the concurrent writer must not fault");
        verifications.Should().BeGreaterThan(0, "verify must run at least once while the writer is alive");

        // The final state is consistent (that a tamper is still caught under the pin is the next test).
        store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    public void Pinned_snapshot_still_catches_a_genuine_tamper()
    {
        // Pinning one read snapshot must not weaken detection: an out-of-band edit to a chained row is still
        // localized to its exact sequence.
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = true,
            AllowUnencryptedAtRest = true,
        });
        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        for (var i = 1; i <= 5; i++)
            store.Append(Data("s", i));

        SqliteRaw.Exec(factory, "UPDATE events SET payload = '{\"n\":999}' WHERE sequence = 3;");

        var report = store.VerifyIntegrity();
        report.IsValid.Should().BeFalse("a genuine out-of-band edit must still fail verification");
        report.FirstDivergenceSequence.Should().Be(3);
    }
}
