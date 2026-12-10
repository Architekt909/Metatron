using System.Runtime.Versioning;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Microsoft.Data.Sqlite;

namespace Metatron.Tests;

/// <summary>
/// ADR-0096: a read the operating system refuses is an error that names the lock, never data and never "corrupt".
/// Windows enforces a byte-range lock that another handle holds on the database file, so a read of a locked page is
/// refused. SQLite3MultipleCiphers' own VFS (the default) drops that refusal and hands SQLite the page buffer as it
/// was; before the fix a plaintext store read that buffer as a page (SQLITE_CORRUPT, or rows the file does not hold)
/// and a keyed store reported the page's failed authentication as SQLITE_CORRUPT. Each test enters through the
/// public surface a consumer calls: <see cref="SqliteEventStore"/>, <see cref="IEventLog.ReadFrom(long)"/> and
/// <see cref="IEventWriter.Append(EventData)"/>. ADR-0098: the lock is also a value a consumer can branch on,
/// <see cref="StoreFileAccessCause.Locked"/>, on the <see cref="StoreFileAccessException"/> an operation throws and on
/// the <see cref="StoreOpenException"/> an open throws.
/// The lock is taken in this process on a second handle; Windows applies a byte-range lock per handle, so SQLite's
/// own handle is refused exactly as it would be by a lock another process holds. Nothing here depends on timing.
/// </summary>
[Trait("Platform", "Windows")] // has a Windows-only branch: `scripts/test-full.cs --windows-only` runs this set on Windows
[SupportedOSPlatform("windows")] // every test skips elsewhere, so the lock calls below are reached only on Windows
public sealed class LockedFileReadTests
{
    private static readonly DateTimeOffset Origin = new(2026, 9, 28, 12, 0, 0, TimeSpan.Zero);

    // Enough events, with payloads long enough, that the events table fills many pages past page 1.
    private const int EventCount = 150;

    // SQLITE_IOERR (sqlite.org/rescode.html): SQLite's own file layer reports a read the system refused as
    // SQLITE_IOERR_READ, whose primary code this is. SQLite3MultipleCiphers' layer passes the refused read on as a success,
    // and SQLite then reports the unfilled page as corrupt (11) or not a database (26): a plaintext store whose inner
    // error is not this code did not read through SQLite's own layer.
    private const int SqliteIoError = 10;

    // SQLITE_CANTOPEN (sqlite.org/rescode.html): the result code SQLite gives when it cannot open a file at all.
    private const int SqliteCantOpen = 14;

    private const string WindowsOnly = "Windows enforces a byte-range lock against reads; POSIX record locks are advisory and never refuse one.";

    // SQLite's default page size: every page after the first starts at or past this offset.
    private const long SecondPageOffset = 4096;

    // The WAL file header (sqlite.org/fileformat.html): the frames, and so every page the log holds, start after it.
    private const long WalHeaderBytes = 32;

    // The lock starts past page 1 (the read's connection opens, then its page reads are refused) or at 0 (the read's
    // own connection cannot read page 1 as it opens). Either way the caller of a read gets the read's error.
    [SkippableTheory]
    [InlineData(SecondPageOffset)]
    [InlineData(0L)]
    public void A_plaintext_store_reports_a_locked_page_as_a_lock_not_as_data(long lockStart)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), WindowsOnly);

        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(Options(path.DbFile, password: null));
        var written = Seed(factory);

        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        using (LockFrom(path.DbFile, lockStart))
        {
            var read = () => store.ReadFrom(0);

            var thrown = read.Should().Throw<StoreFileAccessException>().Which;
            thrown.Cause.Should().Be(StoreFileAccessCause.Locked);
            thrown.Message.Should().Contain(path.DbFile).And.Contain("locked");
            thrown.Message.Should().NotContainEquivalentOf("malformed").And.NotContainEquivalentOf("corrupt");

            // The routing itself, not only the message: the after-the-fact check would name the lock whatever SQLite
            // said, so the SQLite error inside is what shows the read went through SQLite's own layer.
            thrown.InnerException.Should().BeOfType<SqliteException>()
                .Which.SqliteErrorCode.Should().Be(SqliteIoError, "SQLite's own layer reports the refused read as an I/O error");
        }

        // The refusal left nothing behind: once the lock is gone the same store reads every event it holds.
        store.ReadFrom(0).Select(e => e.Payload).Should().Equal(written);
    }

    [SkippableTheory]
    [InlineData(SecondPageOffset)]
    [InlineData(0L)]
    public void A_keyed_store_reports_a_locked_page_as_a_lock_not_as_corruption(long lockStart)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), WindowsOnly);

        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(Options(path.DbFile, password: "locked-page-pw"));
        var written = Seed(factory);

        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        using (LockFrom(path.DbFile, lockStart))
        {
            // A keyed store must go through SQLite3MultipleCiphers' VFS to decrypt, so the refused read still reaches
            // the cipher; its page authentication rejects the buffer, which fails closed as SQLITE_CORRUPT (SQLITE_NOTADB
            // for page 1). The store reads the file itself before it reports that, and names the lock instead.
            var read = () => store.ReadFrom(0);

            var thrown = read.Should().Throw<StoreFileAccessException>().Which;
            thrown.Cause.Should().Be(StoreFileAccessCause.Locked);
            thrown.Message.Should().Contain(path.DbFile).And.Contain("locked");
            thrown.Message.Should().NotContainEquivalentOf("malformed").And.NotContainEquivalentOf("corrupt");
            thrown.InnerException.Should().BeOfType<SqliteException>();
        }

        store.ReadFrom(0).Select(e => e.Payload).Should().Equal(written);
    }

    [SkippableTheory]
    [InlineData(null)]
    [InlineData("locked-wal-pw")]
    public void A_store_reports_a_locked_write_ahead_log_as_a_lock_not_as_data(string? password)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), WindowsOnly);

        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(Options(path.DbFile, password));
        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());

        // The store stays open, so nothing checkpoints the appends: the events' pages live in the write-ahead log, and a
        // read takes them from there. SQLite3MultipleCiphers' VFS dropped a refused WAL read the same way (mcReadWal).
        var written = Payloads();
        foreach (var payload in written)
            store.Append(new EventData { StreamId = "s", Kind = "locked.v1", Payload = payload, SchemaVersion = 1 });

        var wal = path.DbFile + "-wal";
        using (LockFrom(wal, WalHeaderBytes))
        {
            var read = () => store.ReadFrom(0);

            var thrown = read.Should().Throw<StoreFileAccessException>().Which;
            thrown.Cause.Should().Be(StoreFileAccessCause.Locked);
            thrown.Message.Should().Contain(path.DbFile).And.Contain("locked").And.Contain("write-ahead log");
            thrown.Message.Should().NotContainEquivalentOf("malformed").And.NotContainEquivalentOf("corrupt");
            if (password is null)
            {
                thrown.InnerException.Should().BeOfType<SqliteException>()
                    .Which.SqliteErrorCode.Should().Be(SqliteIoError, "SQLite's own layer reports the refused read as an I/O error");
            }
        }

        store.ReadFrom(0).Select(e => e.Payload).Should().Equal(written);
    }

    [SkippableTheory]
    [InlineData(null)]
    [InlineData("locked-open-pw")]
    public void Opening_a_locked_store_names_the_lock_not_a_wrong_key(string? password)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), WindowsOnly);

        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(Options(path.DbFile, password));
        var written = Seed(factory);

        using (LockFrom(path.DbFile, 0))
        {
            // Page 1 itself is refused. Before the fix SQLite judged the refused header as "file is not a database",
            // which the factory reported as a wrong or missing key: the wrong advice for a file another program holds.
            var open = () => new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());

            var thrown = open.Should().Throw<StoreOpenException>().Which;
            thrown.Failure.Should().Be(StoreOpenFailure.CannotOpen);
            thrown.FileAccessCause.Should().Be(StoreFileAccessCause.Locked);
            thrown.Message.Should().Contain(path.DbFile).And.Contain("locked");
            thrown.Message.Should().NotContain("Password");
            if (password is null)
            {
                thrown.InnerException.Should().BeOfType<SqliteException>()
                    .Which.SqliteErrorCode.Should().Be(SqliteIoError, "SQLite's own layer reports the refused read as an I/O error");
            }
        }

        using var reopened = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        reopened.ReadFrom(0).Select(e => e.Payload).Should().Equal(written);
    }

    [SkippableTheory]
    [InlineData(null)]
    [InlineData("locked-append-pw")]
    public void An_append_to_a_locked_write_ahead_log_reports_the_lock(string? password)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), WindowsOnly);

        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(Options(path.DbFile, password));
        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        var written = Payloads();
        foreach (var payload in written)
            store.Append(Event(payload));

        // The lock covers the frames already written and every byte past them, so the append's own write of its frame is
        // refused as well as any read of the log. The append must report the lock, not an unexplained I/O error.
        var wal = path.DbFile + "-wal";
        using (var holder = new FileStream(wal, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            holder.Lock(WalHeaderBytes, long.MaxValue - WalHeaderBytes);

            var append = () => store.Append(Event("{\"refused\":true}"));

            var thrown = append.Should().Throw<StoreFileAccessException>().Which;
            thrown.Cause.Should().Be(StoreFileAccessCause.Locked);
            thrown.Message.Should().Contain(path.DbFile).And.Contain("locked").And.Contain("write-ahead log");
            thrown.InnerException.Should().BeOfType<SqliteException>();
        }

        // Nothing half-written survives the refusal: the log still holds exactly what was appended before it, and it
        // accepts the next append.
        store.ReadFrom(0).Select(e => e.Payload).Should().Equal(written);
        store.Append(Event("{\"after\":true}")).Sequence.Should().Be(written.Count + 1);
    }

    [SkippableTheory]
    [InlineData(null)]
    [InlineData("held-open-pw")]
    public void Opening_a_store_another_program_holds_open_without_sharing_names_the_lock(string? password)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), WindowsOnly);

        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(Options(path.DbFile, password));
        var written = Seed(factory);

        // A handle that shares nothing: SQLite's own open of the file fails with ERROR_SHARING_VIOLATION, which its
        // win32 layer retries and then reports as SQLITE_CANTOPEN alone. The store's own open of the file names it.
        using (new FileStream(path.DbFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var open = () => new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());

            var thrown = open.Should().Throw<StoreOpenException>().Which;
            thrown.Failure.Should().Be(StoreOpenFailure.CannotOpen);
            thrown.FileAccessCause.Should().Be(StoreFileAccessCause.Locked);
            thrown.Message.Should().Contain(path.DbFile).And.Contain("locked");
            thrown.InnerException.Should().BeOfType<SqliteException>()
                .Which.SqliteErrorCode.Should().Be(SqliteCantOpen, "SQLite itself reports only that it could not open the file");
        }

        using var reopened = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        reopened.ReadFrom(0).Select(e => e.Payload).Should().Equal(written);
    }

    private static EventData Event(string payload) => new() { StreamId = "s", Kind = "locked.v1", Payload = payload, SchemaVersion = 1 };

    private static SqliteDatabaseOptions Options(string dbFile, string? password) => new()
    {
        DataSource = dbFile,
        Password = password,
        AllowUnencryptedAtRest = password is null,
        // Pooling off, so every read opens a fresh connection with an empty page cache and must read the file.
        Pooling = false,
    };

    // Appends the events, then disposes the store: the last connection to close checkpoints the write-ahead log into
    // the database file and deletes it, so every page the read needs lies in the file the test locks.
    private static List<string> Seed(SqliteConnectionFactory factory)
    {
        var payloads = Payloads();
        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        foreach (var payload in payloads)
            store.Append(new EventData { StreamId = "s", Kind = "locked.v1", Payload = payload, SchemaVersion = 1 });
        return payloads;
    }

    private static List<string> Payloads() =>
        Enumerable.Range(0, EventCount)
            .Select(i => $$"""{"i":{{i}},"text":"{{new string((char)('a' + (i % 26)), 200)}}"}""")
            .ToList();

    // Holds a byte-range lock from `offset` to the end of the file on a second handle, until disposed. The share mode
    // admits SQLite's own read-write handles, so only the locked range is refused.
    private static FileStream LockFrom(string dbFile, long offset)
    {
        var holder = new FileStream(dbFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        holder.Length.Should().BeGreaterThan(offset + SecondPageOffset, "the seeded events must fill pages past the lock start");
        holder.Lock(offset, holder.Length - offset);
        return holder;
    }
}
