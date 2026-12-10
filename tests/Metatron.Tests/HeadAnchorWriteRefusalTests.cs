using System.Globalization;
using Metatron.Maintenance;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// A chain write over a log whose head anchor (ADR-0025) does not name its newest event (queue item metatron-46943): the
/// append that would re-anchor on a shorter head is refused with nothing written and the anchor unchanged, so
/// VerifyIntegrity, VerifyHead and the next store still see the truncation. Each fact opens real stores on a temp file;
/// an edit outside the store goes through a raw connection. A second store instance on the same file stands in for
/// another process: it holds its own connection and its own verified-head memo.
/// </summary>
public sealed class HeadAnchorWriteRefusalTests
{
    private static readonly DateTimeOffset Origin = new(2026, 12, 9, 9, 0, 0, TimeSpan.Zero);

    private const string NothingWritten = "No event was written or changed";

    private static EventData Data(int n) => new()
    {
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
    };

    // A chain key that a delegate returns for every name, with 0xA1 as every byte, so a reopened store holds the same key.
    private static DelegateKeyProvider ChainKey()
    {
        static byte[] Key(int size) => Enumerable.Repeat((byte)0xA1, size).ToArray();
        return new DelegateKeyProvider((_, size) => Key(size), destroy: null, lookup: (_, size) => Key(size));
    }

    private static SqliteConnectionFactory Factory(TempDbPath path) => new(new SqliteDatabaseOptions
    {
        DataSource = path.DbFile,
        Pooling = false,
        AllowUnencryptedAtRest = true,
    });

    private static SqliteEventStore Open(SqliteConnectionFactory factory, bool keyed, string idPrefix) =>
        new(factory, new ManualClock(Origin), new MonotonicIdGenerator(idPrefix), chainKeyProvider: keyed ? ChainKey() : null);

    private static void WriteLog(SqliteConnectionFactory factory, bool keyed, int events)
    {
        using var writer = Open(factory, keyed, "w-");
        for (var n = 1; n <= events; n++)
            writer.Append(Data(n));
    }

    // The three append shapes of IEventStore; the async twins run these same calls on another thread.
    private static void AppendIn(SqliteEventStore store, string shape, int n)
    {
        switch (shape)
        {
            case "single":
                store.Append(Data(n));
                break;
            case "expected-version":
                store.Append(Data(n), expectedStreamVersion: store.LastSequence);
                break;
            default:
                store.Append([Data(n), Data(n + 1)]);
                break;
        }
    }

    // What a refused write must leave as it found: every row of every user table (the anchor row included) and the
    // anchor row itself.
    private readonly record struct FileState(string Rows, long AnchorSequence, string AnchorHex);

    private static FileState Capture(SqliteConnectionFactory factory)
    {
        var anchor = SqliteRaw.ReadHeadAnchor(factory);
        return new FileState(SqliteRaw.LogicalStateChecksum(factory), anchor.Sequence, Convert.ToHexString(anchor.Anchor));
    }

    // The rows of the one-row chain_head table: 0 when the anchor row is missing.
    private static long AnchorRows(SqliteConnectionFactory factory)
    {
        using var connection = factory.Open();
        using var count = connection.CreateCommand();
        // One count over chain_head, which holds at most the row id = 1.
        count.CommandText = "SELECT COUNT(*) FROM chain_head;";
        return (long)count.ExecuteScalar()!;
    }

    private static void ShouldBeTheAnchorRefusal(Exception? refusal, string storePath, long recorded, long found)
    {
        refusal.Should().BeOfType<StoreChainMismatchException>("the head anchor does not name the newest event");
        var mismatch = (StoreChainMismatchException)refusal!;
        mismatch.StorePath.Should().Be(storePath);
        mismatch.NewestSequence.Should().Be(found);

        var message = mismatch.Message;
        message.Should().Contain(storePath);
        message.Should().Contain(
            $"recorded head sequence {recorded.ToString(CultureInfo.InvariantCulture)}, found {found.ToString(CultureInfo.InvariantCulture)}",
            "the refusal names the recorded and the actual head");
        message.Should().Contain(NothingWritten);

        var verify = message.IndexOf(nameof(SqliteEventStore.VerifyIntegrity), StringComparison.Ordinal);
        var rechain = message.IndexOf("Maintenance." + nameof(ICompactionMaintenance.RechainLog), StringComparison.Ordinal);
        verify.Should().BeGreaterThanOrEqualTo(0, "the refusal names the verifier");
        rechain.Should().BeGreaterThan(verify, "the refusal names the verifier before the re-anchor that accepts the log");

        // A backup older than the surviving head lacks events this file holds: the message never sends a restore over it.
        var copyAside = message.IndexOf("Copy the file aside first", StringComparison.Ordinal);
        copyAside.Should().BeGreaterThanOrEqualTo(0, "the refusal says to keep the file before anything else");
        copyAside.Should().BeLessThan(rechain);
        message.Should().Contain("restore your newest backup to a new path, never over this file");
    }

    private static void ShouldStillReportTheTruncation(SqliteEventStore store, long recorded, long found)
    {
        var report = store.VerifyIntegrity();
        report.IsValid.Should().BeFalse("the refused write left the evidence of the dropped tail");
        report.FirstDivergenceSequence.Should().Be(found + 1, "a dropped tail diverges at the first missing sequence");
        report.Failure.Should().Contain(
            $"recorded head sequence {recorded.ToString(CultureInfo.InvariantCulture)}, found {found.ToString(CultureInfo.InvariantCulture)}");
        store.VerifyHead().Status.Should().Be(HeadIntegrityStatus.TailTruncated);
    }

    // ---- refused: the tail was deleted with plain SQL ------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_append_after_the_tail_was_deleted_is_refused_and_the_anchor_is_unchanged(bool keyed)
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, keyed, events: 5);
        SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence > 3;");
        var before = Capture(factory);

        using var store = Open(factory, keyed, "r-");
        var refusal = Record.Exception(() => store.Append(Data(6)));

        ShouldBeTheAnchorRefusal(refusal, factory.DataSource, recorded: 5, found: 3);
        Capture(factory).Should().Be(before, "a refused append writes no row and leaves the anchor as it was");
        store.LastSequence.Should().Be(3);
        ShouldStillReportTheTruncation(store, recorded: 5, found: 3);

        // A store opened after the refusal sees the same evidence: nothing re-anchored on the way.
        using var next = Open(factory, keyed, "n-");
        ShouldStillReportTheTruncation(next, recorded: 5, found: 3);
    }

    [Theory]
    [InlineData("single")]
    [InlineData("expected-version")]
    [InlineData("batch")]
    public void Every_append_shape_is_refused_over_a_deleted_tail(string shape)
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, keyed: true, events: 5);
        SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence > 3;");
        var before = Capture(factory);

        using var store = Open(factory, keyed: true, "r-");
        var refusal = Record.Exception(() => AppendIn(store, shape, 6));

        ShouldBeTheAnchorRefusal(refusal, factory.DataSource, recorded: 5, found: 3);
        Capture(factory).Should().Be(before);
    }

    [Fact]
    public async Task An_async_append_after_the_tail_was_deleted_faults_with_the_refusal()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, keyed: false, events: 5);
        SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence > 3;");
        var before = Capture(factory);

        using var store = Open(factory, keyed: false, "r-");
        var refusal = await Record.ExceptionAsync(() => store.AppendAsync(Data(6)));

        ShouldBeTheAnchorRefusal(refusal, factory.DataSource, recorded: 5, found: 3);
        Capture(factory).Should().Be(before);
    }

    [Fact]
    public void The_store_that_wrote_the_tail_refuses_its_next_append_after_the_tail_is_deleted()
    {
        // The writer's memo holds sequence 5; the head is now 3, so the memo misses and the anchor check decides.
        using var path = new TempDbPath();
        var factory = Factory(path);
        using var store = Open(factory, keyed: true, "w-");
        for (var n = 1; n <= 5; n++)
            store.Append(Data(n));
        SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence > 3;");
        var before = Capture(factory);

        var refusal = Record.Exception(() => store.Append(Data(6)));

        ShouldBeTheAnchorRefusal(refusal, factory.DataSource, recorded: 5, found: 3);
        Capture(factory).Should().Be(before);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_memo_that_still_names_the_shorter_head_does_not_skip_the_anchor_check(bool keyed)
    {
        // Store A wrote 1..3 and remembers (3, hash of 3). Store B, another writer on the same file, appends 4 and 5 and
        // moves the anchor to 5. Deleting 4 and 5 puts the head back on exactly the (3, hash) A remembers: a memo hit.
        using var path = new TempDbPath();
        var factory = Factory(path);
        using var first = Open(factory, keyed, "a-");
        for (var n = 1; n <= 3; n++)
            first.Append(Data(n));
        using (var second = Open(factory, keyed, "b-"))
        {
            second.Append(Data(4));
            second.Append(Data(5));
        }

        SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence > 3;");
        var before = Capture(factory);

        var refusal = Record.Exception(() => first.Append(Data(6)));

        ShouldBeTheAnchorRefusal(refusal, factory.DataSource, recorded: 5, found: 3);
        Capture(factory).Should().Be(before);
        ShouldStillReportTheTruncation(first, recorded: 5, found: 3);
    }

    [Fact]
    public void An_append_after_every_event_was_deleted_is_refused()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, keyed: false, events: 3);
        SqliteRaw.Exec(factory, "DELETE FROM events;");
        var before = Capture(factory);

        using var store = Open(factory, keyed: false, "r-");
        var refusal = Record.Exception(() => store.Append(Data(4)));

        ShouldBeTheAnchorRefusal(refusal, factory.DataSource, recorded: 3, found: 0);
        Capture(factory).Should().Be(before);
        store.VerifyHead().Status.Should().Be(HeadIntegrityStatus.TailTruncated);
    }

    [Fact]
    public void An_append_over_a_rolled_back_anchor_is_refused()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        using var store = Open(factory, keyed: true, "w-");
        for (var n = 1; n <= 3; n++)
            store.Append(Data(n));
        var earlier = SqliteRaw.ReadHeadAnchor(factory);
        store.Append(Data(4));
        store.Append(Data(5));
        SqliteRaw.WriteHeadAnchor(factory, earlier.Sequence, earlier.Anchor);
        var before = Capture(factory);

        var refusal = Record.Exception(() => store.Append(Data(6)));

        refusal.Should().BeOfType<StoreChainMismatchException>();
        refusal!.Message.Should().Contain("recorded head sequence 3, found 5").And.Contain("rolled back").And.Contain(NothingWritten);
        Capture(factory).Should().Be(before);
        store.VerifyHead().Status.Should().Be(HeadIntegrityStatus.AnchorMismatch);
    }

    [Fact]
    public void An_append_over_an_overwritten_anchor_is_refused()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        using var store = Open(factory, keyed: true, "w-");
        for (var n = 1; n <= 3; n++)
            store.Append(Data(n));
        SqliteRaw.WriteHeadAnchorBlob(factory, new byte[ChainHash.Length]);
        var before = Capture(factory);

        var refusal = Record.Exception(() => store.Append(Data(4)));

        refusal.Should().BeOfType<StoreChainMismatchException>();
        refusal!.Message.Should().Contain("does not match the head row at sequence 3").And.Contain(NothingWritten);
        Capture(factory).Should().Be(before);
        store.VerifyHead().Status.Should().Be(HeadIntegrityStatus.AnchorMismatch);
    }

    // ---- refused: the maintenance writes that re-anchor from the actual head ------------------------------------------

    [Fact]
    public void A_payload_rewrite_after_the_tail_was_deleted_is_refused()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, keyed: true, events: 5);
        SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence > 3;");
        var before = Capture(factory);

        using var store = Open(factory, keyed: true, "r-");
        var refusal = Record.Exception(() => store.Maintenance.RewritePayload(2, """{"redacted":true}"""));

        ShouldBeTheAnchorRefusal(refusal, factory.DataSource, recorded: 5, found: 3);
        Capture(factory).Should().Be(before);
    }

    [Fact]
    public void A_batched_payload_rewrite_after_the_tail_was_deleted_is_refused()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, keyed: true, events: 5);
        SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence > 3;");
        var before = Capture(factory);

        using var store = Open(factory, keyed: true, "r-");
        var refusal = Record.Exception(() => store.Maintenance.RewritePayloads([new PayloadRewrite(2, """{"redacted":true}""")]));

        ShouldBeTheAnchorRefusal(refusal, factory.DataSource, recorded: 5, found: 3);
        Capture(factory).Should().Be(before);
    }

    [Fact]
    public void A_truncation_that_removes_rows_after_the_tail_was_deleted_is_refused()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, keyed: true, events: 5);
        SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence > 3;");
        var before = Capture(factory);

        using var store = Open(factory, keyed: true, "r-");
        var refusal = Record.Exception(() => store.Maintenance.TruncateBelow(keepFromSequence: 2, coveredThroughSequence: 1));

        ShouldBeTheAnchorRefusal(refusal, factory.DataSource, recorded: 5, found: 3);
        Capture(factory).Should().Be(before);
    }

    // ---- goes on: writes that move the head and the anchor together ---------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Two_store_instances_on_one_file_append_in_turn(bool keyed)
    {
        // Each instance's appends move the head and the anchor in one transaction, so the other's next append finds an
        // anchor that names the head, whether its memo hits (it wrote last) or misses (the other one did).
        using var path = new TempDbPath();
        var factory = Factory(path);
        using var first = Open(factory, keyed, "a-");
        using var second = Open(factory, keyed, "b-");

        first.Append(Data(1));
        first.Append(Data(2));
        second.Append(Data(3));
        first.Append(Data(4));
        second.Append([Data(5), Data(6)]);
        second.Append(Data(7));

        first.LastSequence.Should().Be(7);
        SqliteRaw.ReadHeadAnchor(factory).Sequence.Should().Be(7);
        first.VerifyIntegrity().IsValid.Should().BeTrue();
        second.VerifyHead().Status.Should().Be(HeadIntegrityStatus.Intact);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_first_append_on_an_empty_log_with_no_anchor_row_writes_the_anchor(bool keyed)
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        using var store = Open(factory, keyed, "w-");
        AnchorRows(factory).Should().Be(0, "precondition: an empty log carries no anchor row");

        store.Append(Data(1));

        SqliteRaw.ReadHeadAnchor(factory).Sequence.Should().Be(1);
        store.VerifyHead().Status.Should().Be(HeadIntegrityStatus.Intact);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void An_append_on_a_non_empty_log_with_no_anchor_row_is_refused_until_RechainLog(bool keyed, bool tailDeleted)
    {
        // The anchor row deleted out of band, alone or with the newest events: re-anchoring here would bless whatever
        // head remains (ADR-0025's fail-closed rule), so the write is refused and RechainLog is the deliberate acceptance.
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, keyed, events: 5);
        SqliteRaw.Exec(factory, (tailDeleted ? "DELETE FROM events WHERE sequence > 3; " : string.Empty) + "DELETE FROM chain_head;");
        var head = tailDeleted ? 3 : 5;
        var rows = SqliteRaw.LogicalStateChecksum(factory);

        using var store = Open(factory, keyed, "r-");
        var refusal = Record.Exception(() => store.Append(Data(6)));

        refusal.Should().BeOfType<StoreChainMismatchException>();
        var mismatch = (StoreChainMismatchException)refusal!;
        mismatch.NewestSequence.Should().Be(head);
        mismatch.Message.Should().Contain(factory.DataSource)
            .And.Contain($"Head anchor missing on a non-empty log (head sequence {head.ToString(CultureInfo.InvariantCulture)})")
            .And.Contain(NothingWritten);
        SqliteRaw.LogicalStateChecksum(factory).Should().Be(rows, "a refused append writes no row");
        AnchorRows(factory).Should().Be(0, "a refused append writes no anchor");
        store.VerifyHead().Status.Should().Be(HeadIntegrityStatus.NoAnchor);
        store.VerifyIntegrity().IsValid.Should().BeFalse();

        using (var next = Open(factory, keyed, "n-"))
            next.VerifyHead().Status.Should().Be(HeadIntegrityStatus.NoAnchor, "reopening a migrated log never re-seeds the anchor");

        store.Maintenance.RechainLog();
        store.Append(Data(6)).Sequence.Should().Be(6);
        store.VerifyHead().Status.Should().Be(HeadIntegrityStatus.Intact);
    }

    [Fact]
    public void A_keyed_legacy_log_first_opened_without_its_key_refuses_the_key_holder_until_RechainLog()
    {
        // Migration #8 seeds the anchor under the configuration of the store that opens the log. Opened first without
        // its chain key, a keyed pre-anchor log is anchored unkeyed, and the key holder's links verify but its anchor
        // does not: the write is refused, with RechainLog under the key as the way back (review of PR 188, finding 2).
        using var path = new TempDbPath();
        VerifyHeadTests.SeedFiveEventsAndRewindToPreAnchor(path.DbFile, ChainKey());
        var factory = Factory(path);
        using (var keyless = Open(factory, keyed: false, "k-"))
            keyless.VerifyHead().Status.Should().Be(HeadIntegrityStatus.Intact, "precondition: the seed is unkeyed");
        var rows = SqliteRaw.LogicalStateChecksum(factory);

        using var keyHolder = Open(factory, keyed: true, "a-");
        keyHolder.VerifyHead().Status.Should().Be(HeadIntegrityStatus.AnchorMismatch);
        var refusal = Record.Exception(() => keyHolder.Append(Data(6)));

        refusal.Should().BeOfType<StoreChainMismatchException>();
        refusal!.Message.Should().Contain("different chain key or mode")
            .And.Contain("Maintenance." + nameof(ICompactionMaintenance.RechainLog))
            .And.Contain(NothingWritten);
        SqliteRaw.LogicalStateChecksum(factory).Should().Be(rows, "a refused append writes nothing");

        keyHolder.Maintenance.RechainLog();
        keyHolder.Append(Data(6)).Sequence.Should().Be(6);
        keyHolder.VerifyIntegrity().IsValid.Should().BeTrue();
        keyHolder.VerifyHead().Status.Should().Be(HeadIntegrityStatus.Intact);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RechainLog_re_anchors_a_log_whose_tail_was_deleted_and_appends_go_on(bool keyed)
    {
        // RechainLog is the deliberate acceptance of the log as it stands; it is not refused.
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, keyed, events: 5);
        SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence > 3;");

        using var store = Open(factory, keyed, "r-");
        store.Maintenance.RechainLog();

        SqliteRaw.ReadHeadAnchor(factory).Sequence.Should().Be(3);
        store.Append(Data(6)).Sequence.Should().Be(6, "AUTOINCREMENT never re-issues 4 and 5");
        store.VerifyIntegrity().IsValid.Should().BeTrue();
        store.VerifyHead().Status.Should().Be(HeadIntegrityStatus.Intact);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_maintenance_writes_re_anchor_a_whole_log_and_appends_go_on(bool keyed)
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        using var store = Open(factory, keyed, "w-");
        for (var n = 1; n <= 6; n++)
            store.Append(Data(n));

        void ShouldBeAnchoredAt(long head, string after)
        {
            SqliteRaw.ReadHeadAnchor(factory).Sequence.Should().Be(head, after);
            store.VerifyHead().Status.Should().Be(head == 0 ? HeadIntegrityStatus.Empty : HeadIntegrityStatus.Intact, after);
            store.VerifyIntegrity().IsValid.Should().BeTrue(after);
        }

        var headBefore = SqliteRaw.ReadHeadAnchor(factory).Anchor;
        store.Maintenance.RewritePayload(6, """{"redacted":true}""");
        SqliteRaw.ReadHeadAnchor(factory).Anchor.Should().NotEqual(headBefore, "the head row's hash changed");
        ShouldBeAnchoredAt(6, "after RewritePayload");

        store.Maintenance.RewritePayloads([new PayloadRewrite(5, """{"redacted":true}""")]);
        ShouldBeAnchoredAt(6, "after RewritePayloads");

        store.Maintenance.TruncateBelow(keepFromSequence: 3, coveredThroughSequence: 2);
        ShouldBeAnchoredAt(6, "after TruncateBelow");

        store.Maintenance.RechainLog();
        ShouldBeAnchoredAt(6, "after RechainLog");

        store.Append(Data(7));
        ShouldBeAnchoredAt(7, "after an append that follows the maintenance");

        // A full truncation records sequence 0 and genesis; the next append anchors its own head.
        store.Maintenance.TruncateBelow(keepFromSequence: 8, coveredThroughSequence: 7);
        ShouldBeAnchoredAt(0, "after a full truncation");
        store.Append(Data(8));
        ShouldBeAnchoredAt(8, "after an append on the emptied log");
    }

    [Fact]
    public void Another_store_instance_appends_after_this_one_re_anchored_by_maintenance()
    {
        // A maintenance write by one instance moves the anchor with the head; the other instance's memo misses and its
        // append goes on.
        using var path = new TempDbPath();
        var factory = Factory(path);
        using var first = Open(factory, keyed: true, "a-");
        using var second = Open(factory, keyed: true, "b-");
        for (var n = 1; n <= 4; n++)
            first.Append(Data(n));
        second.Append(Data(5));

        first.Maintenance.RewritePayload(5, """{"redacted":true}""");
        second.Append(Data(6)).Sequence.Should().Be(6);
        first.Append(Data(7)).Sequence.Should().Be(7);

        second.VerifyIntegrity().IsValid.Should().BeTrue();
    }
}
