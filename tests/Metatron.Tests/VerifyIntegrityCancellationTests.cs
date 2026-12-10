using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The integrity walk is cancellable, and disposing the store during a walk can never produce a verdict. A Dispose
/// that did not wait for in-flight reads would zero the chain key in place while a walk on another thread kept hashing
/// rows with it, so a keyed file-backed store would report TAMPERING on an intact log (IsValid=false, "Chain hash
/// mismatch"), with no exception. Dispose therefore drains in-flight reads before zeroing keys, and the walk checks for
/// cancellation and disposal before every row, so a walk ends in a real report, an OperationCanceledException, or an
/// ObjectDisposedException, never a false verdict.
/// </summary>
public sealed class VerifyIntegrityCancellationTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    // Long enough that a Dispose which does not wait for in-flight reads finishes inside it, short enough to keep the
    // test quick.
    private static readonly TimeSpan DisposeWindow = TimeSpan.FromSeconds(1);

    private static EventData Data(int i) => new()
    {
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{i}}}""",
        SchemaVersion = 1,
    };

    // A keyed chain on a real file with pooled reads: the walk runs on its own read connection, off the write gate,
    // which is the path where Dispose could zero the key under a running walk. The key at risk is the chain key, so
    // the file needs no page cipher.
    private static SqliteEventStore OpenKeyedFileStore(TempDbPath path, int events)
    {
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = true,
            AllowUnencryptedAtRest = true,
        });
        var store = new SqliteEventStore(
            factory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: new InMemoryKeyProvider());
        for (var i = 1; i <= events; i++)
            store.Append(Data(i));
        return store;
    }

    [Fact]
    [Trait("Category", "Release")] // 14 s on the Mac, suite of 2026-11-09
    public async Task Disposing_the_store_mid_walk_ends_the_walk_with_ObjectDisposedException_never_a_false_tamper_verdict()
    {
        using var path = new TempDbPath();
        using var store = OpenKeyedFileStore(path, events: 50);
        store.VerifyIntegrity().IsValid.Should().BeTrue("the log is intact before the race");

        Task? dispose = null;
        var disposeFinishedWhileWalkWasStillRunning = false;
        store.OnVerifyIntegrityRow = sequence =>
        {
            if (sequence != 10 || dispose is not null)
                return;

            // Dispose from another thread at an exact row, then give it time to finish. It must wait for the walk to
            // end rather than complete here and zero the chain key under the running walk.
            dispose = Task.Run(store.Dispose);
            disposeFinishedWhileWalkWasStillRunning = dispose.Wait(DisposeWindow);
        };

        var walk = () => store.VerifyIntegrity();

        walk.Should().Throw<ObjectDisposedException>(
            "a walk the store is disposed under must stop, not return a verdict computed with a zeroed chain key");
        disposeFinishedWhileWalkWasStillRunning.Should().BeFalse(
            "Dispose must not zero key material while a read is still running");
        dispose.Should().NotBeNull();
        // Dispose completes once the walk has ended; WaitAsync throws TimeoutException if it never does.
        await dispose!.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void A_cancelled_walk_throws_OperationCanceledException_and_leaves_the_store_usable()
    {
        using var path = new TempDbPath();
        using var store = OpenKeyedFileStore(path, events: 50);
        using var cancellation = new CancellationTokenSource();
        var rowsSeen = 0;
        store.OnVerifyIntegrityRow = sequence =>
        {
            rowsSeen++;
            if (sequence == 10)
                cancellation.Cancel();
        };

        var walk = () => store.VerifyIntegrity(1, long.MaxValue, cancellation.Token);

        walk.Should().Throw<OperationCanceledException>("a cancelled walk returns no partial report");
        rowsSeen.Should().Be(10, "the token is checked before every row, so the walk stops at the next row");

        store.OnVerifyIntegrityRow = null;
        var report = store.VerifyIntegrity();
        report.IsValid.Should().BeTrue("cancelling a walk changes nothing in the log");
        report.CheckedCount.Should().Be(50);
    }

    [Fact]
    public void An_already_cancelled_token_stops_the_walk_before_any_row_is_judged()
    {
        using var path = new TempDbPath();
        using var store = OpenKeyedFileStore(path, events: 5);
        var rowsSeen = 0;
        store.OnVerifyIntegrityRow = _ => rowsSeen++;

        var walk = () => store.VerifyIntegrity(1, long.MaxValue, new CancellationToken(canceled: true));

        walk.Should().Throw<OperationCanceledException>();
        rowsSeen.Should().Be(0);
    }

    [Fact]
    public void An_uncancelled_token_produces_the_same_report_as_the_original_overload_for_whole_and_ranged_walks()
    {
        using var path = new TempDbPath();
        using var store = OpenKeyedFileStore(path, events: 30);
        using var cancellation = new CancellationTokenSource();

        store.VerifyIntegrity(1, long.MaxValue, cancellation.Token).Should().BeEquivalentTo(store.VerifyIntegrity());
        store.VerifyIntegrity(11, 20, cancellation.Token).Should().BeEquivalentTo(store.VerifyIntegrity(11, 20));
    }

    [Fact]
    public void Verifying_a_disposed_store_throws_ObjectDisposedException_on_both_overloads()
    {
        using var path = new TempDbPath();
        var store = OpenKeyedFileStore(path, events: 3);
        store.Dispose();

        store.Invoking(s => s.VerifyIntegrity()).Should().Throw<ObjectDisposedException>();
        store.Invoking(s => s.VerifyIntegrity(1, long.MaxValue, CancellationToken.None)).Should().Throw<ObjectDisposedException>();
    }
}
