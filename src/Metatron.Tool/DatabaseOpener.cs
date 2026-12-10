using System.Globalization;
using Metatron.Sqlite;
using Microsoft.Data.Sqlite;

namespace Metatron.Tool;

// The SQLite result codes the inspector classifies (https://sqlite.org/rescode.html).
internal static class SqliteResultCode
{
    // SQLITE_BUSY / SQLITE_LOCKED: another connection holds a lock this read needs.
    public const int Busy = 5;
    public const int Locked = 6;

    // SQLITE_READONLY: the operation needs to write, and the connection is read-only.
    public const int ReadOnly = 8;

    // SQLITE_IOERR: the operating system reported an I/O error.
    public const int IoError = 10;

    // SQLITE_CORRUPT: a stored page or b-tree is malformed (disk rot, a torn write, a bit flip).
    public const int Corrupt = 11;

    // SQLITE_CANTOPEN: SQLite could not open the database file or a file it needs beside it.
    public const int CantOpen = 14;

    // SQLITE_NOTADB: the file is not a database — or, under SQLite3MultipleCiphers, an encrypted database opened
    // with the wrong key or none.
    public const int NotADatabase = 26;

    // Extended codes of SQLITE_READONLY. SQLITE_READONLY_ROLLBACK: a hot journal left by an interrupted write must be
    // rolled back before the database can be read. SQLITE_READONLY_RECOVERY and SQLITE_READONLY_CANTINIT: a WAL
    // database's write-ahead log or its shared-memory index must be recovered or initialised, which needs write access.
    public const int ReadOnlyRecovery = 264;
    public const int ReadOnlyRollback = 776;
    public const int ReadOnlyCantInit = 1288;
}

// Opens a database for reading and turns every known open failure into a classified CliError. Never constructs
// SqliteEventStore (its constructor runs migrations, a write) and opens in SQLite's read-only mode only: a read-write
// open can recover a write-ahead log, roll back a hot journal or create files beside the database, and each of those
// writes to the evidence the inspector exists to examine.
internal static class DatabaseOpener
{
    // The 16-byte cleartext SQLite file header ("SQLite format 3\0"). A plaintext SQLite database starts with
    // exactly these bytes; an encrypted SQLite3MultipleCiphers database does not (page 1 is ciphertext).
    private static ReadOnlySpan<byte> PlaintextSqliteMagic =>
    [
        (byte)'S', (byte)'Q', (byte)'L', (byte)'i', (byte)'t', (byte)'e', (byte)' ',
        (byte)'f', (byte)'o', (byte)'r', (byte)'m', (byte)'a', (byte)'t', (byte)' ', (byte)'3', 0x00,
    ];

    // The SQLite file header is 100 bytes; nothing smaller can be a database of any kind — encrypted or not.
    private const int SqliteHeaderBytes = 100;

    // The events-table columns every Metatron schema has had since its first migration. Later migrations only add
    // columns, and the inspector reads each of those by name when it is present.
    private static readonly string[] RequiredEventColumns =
        ["sequence", "id", "occurred_at", "stream_id", "kind", "payload", "schema_version"];

    public static SqliteConnection Open(string dbPath, string? password)
    {
        // Microsoft.Data.Sqlite.Core needs the native provider initialized explicitly; the bundle's init is
        // idempotent. Same SQLite3MultipleCiphers provider Metatron.Sqlite uses, so encrypted DBs open.
        SQLitePCL.Batteries_V2.Init();

        try
        {
            return OpenReadOnly(dbPath, password);
        }
        catch (SqliteException ex)
        {
            // The file's own bytes decide first: when they cannot be read at all, that is the answer. Through
            // SQLite3MultipleCiphers' layer (every keyed open) SQLite receives a read it was refused as the page buffer
            // as it was, zeros or stale bytes, and reports the page as not a database or as corrupt; through SQLite's
            // own layer it is an I/O error. Each would otherwise misdiagnose a locked file as encrypted or damaged.
            if (FileReadability.WhyDatabaseUnreadable(dbPath, BytesBehindTheVerdict(ex)) is { } unreadable)
                throw new CliError(ExitCode.Failure, $"metatron: cannot read '{dbPath}': {unreadable}");

            // SQLITE_CORRUPT propagates to Program, which reports a corrupt database (exit 8) wherever it surfaces.
            if (ex.SqliteErrorCode == SqliteResultCode.Corrupt)
                throw;

            if (ex.SqliteErrorCode != SqliteResultCode.NotADatabase)
                throw new CliError(ExitCode.Failure, $"metatron: cannot open '{dbPath}': {SqliteFailure.Describe(ex)}");

            // Read again for the classification itself; another process can lock the file between the two reads.
            var peek = PeekHeader(dbPath);
            if (peek.Unreadable is { } unreadableNow)
                throw new CliError(ExitCode.Failure, $"metatron: cannot read '{dbPath}': {unreadableNow}");
            throw ClassifyNotADatabase(dbPath, password, peek);
        }
    }

    // How much of the database must read cleanly before SQLite's failure is taken as a statement about its content.
    // SQLITE_NOTADB is decided on page 1 alone, which is at most the largest page size SQLite supports; SQLITE_CORRUPT
    // can come from any page, and so can SQLITE_IOERR, the refused read itself. Every other failure is exit 2 whatever
    // the bytes hold; reading the file header, which SQLite reads first on every open, only lets the message name a
    // lock when there is one.
    private static long BytesBehindTheVerdict(SqliteException ex) => ex.SqliteErrorCode switch
    {
        SqliteResultCode.NotADatabase => LargestPageBytes,
        SqliteResultCode.Corrupt or SqliteResultCode.IoError => FileReadability.WholeFile,
        _ => SqliteHeaderBytes,
    };

    // SQLITE_MAX_PAGE_SIZE: the largest page SQLite can use (https://sqlite.org/limits.html), so page 1 of any database
    // lies within this many bytes of the file's start.
    private const int LargestPageBytes = 65536;

    // Turns a SQLITE_NOTADB into the right actionable message + exit code by reading the file's own bytes:
    //  - cleartext SQLite magic present  → a real plaintext DB that is corrupt (or a key was wrongly supplied) → NotADatabase (6)
    //  - smaller than a SQLite header    → far too small to be any database, encrypted or not → NotADatabase (6)
    //  - its first bytes are text        → a text file, which no database is, encrypted or not → NotADatabase (6)
    //  - otherwise                       → most plausibly an encrypted DB (key missing/wrong) → CannotDecrypt (5)
    // The size and text checks keep a foreign text file from being misdiagnosed as "looks encrypted". The residual
    // ambiguity (a foreign binary file vs. a real encrypted DB) is inherent without the key, and the
    // "looks encrypted — try a key" guidance is the right first move there.
    private static CliError ClassifyNotADatabase(string dbPath, string? password, HeaderPeek peek)
    {
        if (peek.HasPlaintextHeader)
        {
            return new CliError(ExitCode.NotADatabase,
                $"metatron: Could not open '{dbPath}'. It has a SQLite header but could not be read"
                + (password is null
                    ? ": the file is corrupt, or not a Metatron database."
                    : " with this --password. Drop --password if the database is not encrypted, otherwise the file is corrupt."));
        }

        if (peek.ByteLength < SqliteHeaderBytes)
        {
            return new CliError(ExitCode.NotADatabase,
                string.Create(CultureInfo.InvariantCulture,
                    $"metatron: Could not open '{dbPath}'. It is not a SQLite/Metatron database (only {peek.ByteLength} bytes, too small to be one)."));
        }

        if (peek.IsText)
        {
            return new CliError(ExitCode.NotADatabase,
                $"metatron: Could not open '{dbPath}'. It is a text file, not a SQLite database, so it is not a Metatron database.");
        }

        var hint = password is null
            ? "It looks encrypted: pass the key with --password-env VAR (preferred) or --password PW."
            : "The password is wrong for this encrypted database.";
        var rawKey = string.Create(CultureInfo.InvariantCulture,
            $"If your code opens it with {nameof(SqliteDatabaseOptions.RawKey)} (or migrated it with {nameof(SqliteEventStore.MigrateToRawKeyAsync)}), "
            + $"pass --password-env VAR with the value raw: followed by the key's {RawDatabaseKey.KeyBytes * 2} hex digits, in upper or lower case.");
        return new CliError(ExitCode.CannotDecrypt,
            $"metatron: Could not open '{dbPath}'. {hint} {rawKey} (If it is not a Metatron database, there is nothing here to inspect.)");
    }

    // What reading the start of the file showed: whether it starts with the SQLite magic or reads as text, and its
    // length; or why it could not be read.
    private readonly record struct HeaderPeek(bool HasPlaintextHeader, bool IsText, long ByteLength, string? Unreadable);

    // How much of the file the text check reads: SQLite's default page size, so for an encrypted database the whole
    // sample is its first, encrypted page.
    private const int TextSampleBytes = 4096;

    private static HeaderPeek PeekHeader(string dbPath)
    {
        try
        {
            Span<byte> sample = stackalloc byte[TextSampleBytes];
            // Shared as SQLite shares the file, and on Linux and macOS without .NET's flock, which on macOS conflicts with
            // a writer's SQLite locks: the peek must neither be refused by them nor make that writer's commit fail.
            // 4096 and no options are what the FileStream constructor this replaced used by default.
            using var fs = LockFreeRead.Open(dbPath, bufferSize: 4096, FileOptions.None);
            var length = fs.Length;
            var read = fs.ReadAtLeast(sample, sample.Length, throwOnEndOfStream: false);
            var start = sample[..read];
            return new HeaderPeek(
                start.StartsWith(PlaintextSqliteMagic),
                TextFileSniffer.LooksLikeText(start, isWholeFile: read >= length),
                length,
                null);
        }
        catch (Exception ex) when (FileReadability.Describe(ex) is { } unreadable)
        {
            return new HeaderPeek(false, false, 0, unreadable);
        }
    }

    private static SqliteConnection OpenReadOnly(string dbPath, string? password)
    {
        var keyed = !string.IsNullOrEmpty(password);
        var builder = new SqliteConnectionStringBuilder
        {
            // Pin the at-rest cipher explicitly (ADR-0063), via the same shared helper Metatron.Sqlite's factory
            // uses, so the inspector opens an encrypted database under the identical pinned ChaCha20 cipher (no
            // drift): an encrypted, file-backed source becomes a file: URI carrying ?cipher=chacha20. A database
            // opened without a key goes through SQLite's own operating-system layer, which reports a failed read as
            // an error (SqliteOsLayer). A keyed one needs SQLite3MultipleCiphers' layer to decrypt; there a page the
            // system refused fails the cipher's authentication, and the file's own bytes then classify the failure.
            DataSource = keyed ? SqliteCipherPin.DataSource(dbPath, keyed) : SqliteOsLayer.DataSource(dbPath),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        };
        if (keyed)
            builder.Password = password;

        var connection = new SqliteConnection(builder.ToString());
        try
        {
            connection.Open();

            // memory_security=1 (ADR-0063): scrub heap allocations on free so decrypted pages read during
            // inspection are not left recoverable in this process's freed memory. Defense-in-depth, matching the
            // library's connection profile; a no-op if the bundle was built without the feature.
            using (var harden = connection.CreateCommand())
            {
                harden.CommandText = "PRAGMA memory_security=1;";
                harden.ExecuteNonQuery();
            }

            // Fail fast (and clearly) on a wrong/missing password: the first real read of an encrypted DB without
            // the right key fails with "file is not a database". COUNT(*) over sqlite_master reads page 1, which
            // is ciphertext under a wrong key.
            using (var probe = connection.CreateCommand())
            {
                probe.CommandText = "SELECT COUNT(*) FROM sqlite_master;";
                probe.ExecuteScalar();
            }

            RequireEventsTable(connection, dbPath);
            return connection;
        }
        catch
        {
            // Don't leak the open connection (and its OS file handle) when the open, the probe or the shape check
            // fails — the caller translates the failure, and a held handle would outlive it.
            connection.Dispose();
            throw;
        }
    }

    // Refuses a readable SQLite file that is not a Metatron event store, before any verb runs: every verb reads the
    // events table by the columns below, and a foreign table would otherwise fail mid-verb with a raw SQLite error
    // or a missing-column crash.
    private static void RequireEventsTable(SqliteConnection connection, string dbPath)
    {
        using var cmd = connection.CreateCommand();
        // PRAGMA table_info returns one row per column of the named table (cid, name, type, notnull, dflt_value, pk),
        // and no rows when no such table exists.
        cmd.CommandText = "PRAGMA table_info(events);";
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
                columns.Add(reader.GetString(1));
        }

        if (columns.Count == 0)
        {
            throw new CliError(ExitCode.NotADatabase, new FileInfo(dbPath).Length == 0
                ? $"metatron: '{dbPath}' is empty (0 bytes), so it is not a Metatron database."
                : $"metatron: '{dbPath}' is a SQLite database but has no events table, so it is not a Metatron database.");
        }

        var missing = RequiredEventColumns.Where(column => !columns.Contains(column)).ToList();
        if (missing.Count > 0)
        {
            throw new CliError(ExitCode.NotADatabase,
                $"metatron: '{dbPath}' has an events table without the column(s) {string.Join(", ", missing)} "
                + "that every Metatron event log has, so it is not a Metatron database.");
        }
    }
}
