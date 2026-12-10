using System.Diagnostics;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Metatron.Tool;
using Microsoft.Data.Sqlite;
using static Metatron.Tests.Fakes.InspectorCli;

namespace Metatron.Tests;

/// <summary>
/// The <c>metatron</c> inspector is read-only (ADR-0016, ADR-0093): its own reads of a database's bytes must never be
/// refused only because a writer holds SQLite's locks, and must never make that writer's commit fail. On its failure
/// paths the inspector reads the file itself: FileReadability before a verdict that the database is damaged or
/// unreadable, and DatabaseOpener's header peek before one that it is encrypted. Both used a .NET
/// <see cref="FileStream"/> opened by path, which on Linux and macOS takes flock(LOCK_SH | LOCK_NB) (SafeFileHandle.Unix.cs,
/// Init, .NET 10); on macOS flock and SQLite's fcntl byte-range locks conflict. MEASURED on macOS 26 before the fix:
/// with a writer holding RESERVED on a rollback-journal database, the inspector reported "The process cannot access the
/// file ... because it is being used by another process" instead of SQLite's verdict. In WAL mode a writer takes no
/// lock on the database file that such a read meets, so these tests use a rollback journal.
/// <para>The writer is a connection in this process and the inspector runs as a process of its own, as it does in use.
/// The other way round would be wrong: the inspector closes its descriptor on the file, and on Linux and macOS a close
/// in this process would release the writer's own fcntl locks (ADR-0096), a different hazard from the one under test.
/// The same failure is MEASURED with the writer in another process (the sqlite3 shell): it is the lock kinds that
/// conflict, not the processes.</para>
/// <para>They run on every system. On Linux flock and fcntl locks are independent, and on Windows the read shares the
/// file as SQLite does and steps over SQLite's lock bytes, so SQLite's verdict must stand there as well.</para>
/// </summary>
public sealed class InspectorReadLockTests
{
    private const string Fixture = "legacy-unkeyed-66.db";
    private const string Password = "inspector-read-lock-pw";
    private static readonly DateTimeOffset Origin = new(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);

    // A ceiling on the inspector process, so a hang fails with a message instead of stalling the suite. It exits in
    // well under a second when it works.
    private static readonly TimeSpan InspectorBudget = TimeSpan.FromMinutes(2);

    [Fact]
    public void A_damaged_database_a_writer_is_changing_is_reported_as_damaged_and_the_writer_still_commits()
    {
        using var db = CopyOfLegacyFixture(Fixture);
        var factory = RollbackJournalFactory(db.DbFile, password: null);
        SqliteRaw.Exec(factory, "CREATE TABLE writer_rows (n INTEGER NOT NULL);");
        SmashEventsRootPage(factory, db.DbFile);

        // The inspector opens (page 1 is intact) and fails with SQLITE_CORRUPT on the events' root page; before it reports
        // the database as damaged, it reads every byte of the file to rule out a read the system refused.
        var (exit, stderr) = InspectWhileAWriterHoldsReserved(factory, db.DbFile);

        stderr.Should().NotContain("being used by another process", "a writer's SQLite lock is not a refused read");
        exit.Should().Be(ExitCode.Corrupt, "SQLite's verdict on the damaged page stands; stderr was: {0}", stderr);
        stderr.Should().Contain("corrupt");
        ShouldShowNoStackTrace(stderr);
    }

    [Fact]
    public void An_encrypted_database_a_writer_is_changing_is_reported_as_encrypted_and_the_writer_still_commits()
    {
        using var db = new TempDbPath();
        var factory = RollbackJournalFactory(db.DbFile, Password);
        using (var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator()))
            store.Append(new EventData { StreamId = "s", Kind = "t.v1", Payload = """{"n":1}""", SchemaVersion = 1 });
        SqliteRaw.Exec(factory, "CREATE TABLE writer_rows (n INTEGER NOT NULL);");

        // Without the key SQLite answers SQLITE_NOTADB. The inspector then reads page 1's bytes to rule out a refused read,
        // and peeks at the file's first bytes to tell an encrypted database from a foreign file: both reads of the file.
        var (exit, stderr) = InspectWhileAWriterHoldsReserved(factory, db.DbFile);

        stderr.Should().NotContain("being used by another process", "a writer's SQLite lock is not a refused read");
        exit.Should().Be(ExitCode.CannotDecrypt, "the file's own bytes say it is encrypted; stderr was: {0}", stderr);
        stderr.Should().Contain("looks encrypted");
        ShouldShowNoStackTrace(stderr);
    }

    // Holds SQLite's RESERVED lock on the database from a connection in this process while the inspector runs `inspect`
    // on it in its own process, then commits. Returns the inspector's exit code and error output, once the commit has
    // succeeded and its row is in the database.
    private static (int ExitCode, string Stderr) InspectWhileAWriterHoldsReserved(SqliteConnectionFactory factory, string dbFile)
    {
        SqliteRaw.PragmaText(factory, "PRAGMA journal_mode;").Should().Be("delete", "the conflict is with a rollback-journal writer's locks");

        int exit;
        string stderr;
        using (var writer = factory.Open())
        {
            // BEGIN IMMEDIATE takes RESERVED at once (sqlite.org/lang_transaction.html): on Linux and macOS an fcntl write
            // lock on the RESERVED byte. The one-row insert fits in the page cache, so nothing spills and the lock stays
            // RESERVED, which still lets a reader take SHARED: the inspector's own connection opens and reads.
            Exec(writer, "BEGIN IMMEDIATE;");
            Exec(writer, "INSERT INTO writer_rows (n) VALUES (1);");

            (exit, stderr) = RunInspectorProcess("inspect", dbFile);

            // The commit needs the writer's EXCLUSIVE lock. Nothing the inspector did may stand in its way.
            var commit = () => Exec(writer, "COMMIT;");
            commit.Should().NotThrow("a read-only inspector never makes a writer's commit fail");
        }

        SqliteRaw.PragmaInt64(factory, "SELECT count(*) FROM writer_rows;").Should().Be(1, "the writer's row is committed");
        return (exit, stderr);
    }

    // A rollback-journal factory. The default journal mode is WAL, and the factory applies its mode on every open, so a
    // default factory would convert the database.
    private static SqliteConnectionFactory RollbackJournalFactory(string dbFile, string? password) =>
        new(new SqliteDatabaseOptions
        {
            DataSource = dbFile,
            Password = password,
            AllowUnencryptedAtRest = password is null,
            Pooling = false,
            JournalMode = SqliteJournalMode.Delete,
        });

    // Overwrites the events table's root page with 0xFF, which is no b-tree page type, so a read of the events raises
    // SQLITE_CORRUPT. Page 1 (the schema) and the writer's own table are left intact. sqlite_master's rootpage column is
    // the table's first page, counted from 1; PRAGMA page_size returns the size of every page.
    private static void SmashEventsRootPage(SqliteConnectionFactory factory, string dbFile)
    {
        var rootPage = SqliteRaw.PragmaInt64(factory, "SELECT rootpage FROM sqlite_master WHERE type = 'table' AND name = 'events';");
        var pageSize = (int)SqliteRaw.PragmaInt64(factory, "PRAGMA page_size;");
        rootPage.Should().BeGreaterThan(1, "the events table lives past the schema page");

        using var file = new FileStream(dbFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        file.Seek((rootPage - 1) * pageSize, SeekOrigin.Begin);
        file.Write(Enumerable.Repeat((byte)0xFF, pageSize).ToArray());
    }

    private static void Exec(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    // Runs the built inspector (Metatron.Tool.dll, copied beside this test assembly by its project reference) in a
    // process of its own, and returns its exit code and error output.
    private static (int ExitCode, string Stderr) RunInspectorProcess(params string[] args)
    {
        var tool = Path.Combine(AppContext.BaseDirectory, "Metatron.Tool.dll");
        File.Exists(tool).Should().BeTrue($"the inspector is built beside the tests at {tool}");

        var info = new ProcessStartInfo
        {
            FileName = DotnetHost(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        info.ArgumentList.Add(tool);
        foreach (var arg in args)
            info.ArgumentList.Add(arg);

        using var process = Process.Start(info) ?? throw new InvalidOperationException("The inspector process did not start.");
        // Both pipes are read at once: reading one to its end first deadlocks when the child fills the other.
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(InspectorBudget))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"the inspector did not exit within {InspectorBudget}; it was killed.");
        }

        _ = stdout.GetAwaiter().GetResult();
        return (process.ExitCode, stderr.GetAwaiter().GetResult());
    }

    // The dotnet host that runs this test host, so the inspector runs on the same runtime even where dotnet is not on
    // PATH; "dotnet" from PATH when this process was started some other way.
    private static string DotnetHost()
    {
        var current = Environment.ProcessPath;
        return current is not null && Path.GetFileNameWithoutExtension(current).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? current
            : "dotnet";
    }
}
