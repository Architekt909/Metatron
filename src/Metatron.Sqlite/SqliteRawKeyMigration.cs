using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

// The in-place migration of an encrypted event store to a raw file key, behind SqliteEventStore.MigrateToRawKeyAsync
// (ADR-0102). It changes only the file layer: no row is read through the store, no payload is decoded, and the chain, the
// wrapped keys and the idempotency keys are never touched, so a re-chain or a re-wrap cannot change the log's identity.
//
// The whole migration runs under SQLite's EXCLUSIVE lock on the source file, on one connection, without a copy and a
// rename. An offline "copy, then rename over the source" (the ADR-0075 re-key) has a gap between the last copy and the
// rename that nothing can close: a writer that does not know about the migration commits there and its acknowledged
// append is replaced with the older copy. Doing the rewrite in place, under the lock every SQLite writer respects, closes
// that gap: a commit that arrived first is already in the file, and a writer that arrives later fails on the new key.
internal static class SqliteRawKeyMigration
{
    private const string RollbackJournalMode = "delete";

    // Beside the store while a repair proves it. Always overwritten first, so a copy an earlier killed repair left behind is
    // never read as proof.
    private const string RepairCopySuffix = ".raw-key-repair";

    // Held exclusively for a whole repair, through the journal's deletion, so two repairs cannot overlap.
    private const string RepairLockSuffix = ".raw-key-repair.lock";

    internal static async Task<SqliteRekeyResult> MigrateAsync(
        SqliteDatabaseOptions source, ReadOnlyMemory<byte> rawKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        RawDatabaseKey.RequireValid(rawKey, password: null, nameof(rawKey));
        RequireMigratableSource(source);

        var newKey = RawDatabaseKey.Copy(rawKey.Span);
        var currentRawKey = source.RawKey is { } current ? RawDatabaseKey.Copy(current.Span) : null;
        try
        {
            // Offloaded for the same reason as RekeyAsync: a self-contained run of blocking SQLite and file work. Cancellation
            // is honoured before the rekey starts; the rekey itself is one indivisible transaction.
            return await Task.Run(() => MigrateCore(source, newKey, currentRawKey, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            newKey.Zero();
            currentRawKey?.Zero();
        }
    }

    // Everything that can be refused before a file is opened. The source's journal, durability and locking settings do
    // not apply: the migration chooses its own and leaves the journal mode as it found it.
    private static void RequireMigratableSource(SqliteDatabaseOptions source)
    {
        ArgumentException.ThrowIfNullOrEmpty(source.DataSource, nameof(source));
        if (source.ReadOnly)
            throw new StoreReadOnlyException(source.DataSource);
        if (SqliteConnectionFactory.IsInMemory(source.DataSource))
            throw new InvalidOperationException("MigrateToRawKeyAsync requires a file-backed event store; an in-memory database has no file to re-key.");
        FileNamedDataSource.RefuseUri(source.DataSource, "MigrateToRawKeyAsync", "source.DataSource", nameof(source));

        // Before the existence check below, which reads the path as Windows spells it while SQLite would open another file.
        SqliteConnectionFactory.RefuseAPathSqliteWouldOpenAsAnotherFile(source.DataSource, nameof(source));
        RawDatabaseKey.RequireValid(source.RawKey, source.Password, nameof(source));
        if (string.IsNullOrEmpty(source.Password) && source.RawKey is null)
        {
            throw new InvalidOperationException(
                "MigrateToRawKeyAsync needs the source's current key (Password or RawKey). A plaintext store cannot be "
                + "migrated this way, because the pinned cipher is applied before keying; to encrypt one, create a new "
                + "encrypted store and copy its events into it.");
        }

        if (source.ReplicationSink is not null)
        {
            throw new InvalidOperationException(
                "MigrateToRawKeyAsync refuses a source configured with a ReplicationSink: the shipped generations are "
                + "encrypted under the current key and a running pump would ship frames while every page is rewritten. "
                + "Migrate with a source opened without a sink, then start a new generation.");
        }

        if (!File.Exists(source.DataSource))
        {
            throw new InvalidOperationException(
                $"MigrateToRawKeyAsync source '{source.DataSource}' does not exist. Check the path: a mistyped path must "
                + "fail here, never become a new empty log reported as migrated.");
        }
    }

    private static SqliteRekeyResult MigrateCore(
        SqliteDatabaseOptions source, RawDatabaseKey newKey, RawDatabaseKey? currentRawKey, CancellationToken cancellationToken)
    {
        var path = Path.GetFullPath(source.DataSource);
        const string operation = nameof(SqliteEventStore.MigrateToRawKeyAsync);
        var (database, realFile) = DatabaseFileLocation.Locate(path, operation);

        // Through a Windows link SQLite names the -wal and -journal after the link, so writes left in the real file's
        // -wal or -journal by a store opened through the real path are not in what this open reads, and the rekey would
        // leave them behind.
        DatabaseFileLocation.RefuseUnreadWrites(database, realFile, realFile, source.DataSource, operation, FileIdentity.Read);

        // Drop idle pooled connections this process holds on the file, so only a connection in real use can refuse the
        // exclusive lock below (the same process-wide trade RekeyCore makes).
        SqliteConnection.ClearAllPools();

        LogFacts facts;
        byte[] digest;
        string journalMode;
        try
        {
            using var connection = OpenExclusive(path, source.Password, currentRawKey, source.BusyTimeoutMs, out journalMode);
            (digest, facts) = DigestWholeFile(connection, cancellationToken);

            // Durability of the rewrite and of the rollback journal's deletion, the commit point: FULL syncs both files,
            // and EXTRA also syncs the directory after the journal is unlinked, so a power loss right after success cannot
            // bring the journal back and undo the commit. Hardening is one extra sync once; the migration is one-time.
            ExecuteNonQuery(connection, "PRAGMA synchronous=EXTRA;");

            cancellationToken.ThrowIfCancellationRequested();

            // Everything above left the log complete and under its current key. From this call on, the only states on
            // disk are the old key (before commit) or the new key (after it); SQLite's journal decides which. That holds
            // only because the salt stays the same: see RekeyOpenDatabase and ADR-0104.
            var result = newKey.RekeyOpenDatabase(connection, ReadCipherSalt(connection, source.DataSource));
            if (result != SQLitePCL.raw.SQLITE_OK)
            {
                throw new LedgerRekeyAbortedException(
                    RekeyAbortReason.TargetVerificationFailed,
                    $"SQLite could not re-encrypt '{source.DataSource}' under the new raw key (result {result}: "
                    + $"{SQLitePCL.raw.sqlite3_errmsg(connection.Handle!).utf8_to_string()}). SQLite rolled the change back, "
                    + "so the log is complete and still opens under its current key.");
            }
        }
        catch (LedgerRekeyAbortedException)
        {
            throw;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteResultCodes.NotADatabase)
        {
            // The current key did not open the file. A re-run of a migration that already finished lands here too: the
            // file then opens under the new key, and the outcome is a clean no-op.
            return TryDescribeAlreadyMigrated(path, newKey, source)
                ?? TryRepairInterruptedMigration(path, database, newKey, source)
                ?? throw new LedgerRekeyAbortedException(
                    RekeyAbortReason.SourceUnopenable,
                    $"Could not open '{source.DataSource}' under the supplied current key (Password or RawKey): it is wrong, "
                    + "or the file is not a Metatron database, and the file does not open under the new raw key either. "
                    + (HasJournal(database)
                        ? "The file has a rollback journal, and without that journal the file did not prove complete under the new key, so neither was changed. Do not delete the journal."
                        : "Nothing was changed."),
                    innerException: ex);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteResultCodes.Busy or SqliteResultCodes.Locked)
        {
            throw new StoreBusyException(
                $"Could not get exclusive access to '{source.DataSource}' within {source.BusyTimeoutMs} ms: another connection "
                + "or process still has the log open, or a writer is mid-append. Migration needs every writer and reader of "
                + "this log closed. Stop them and retry; nothing was changed.",
                ex);
        }
        catch (SqliteException ex)
        {
            throw new LedgerRekeyAbortedException(
                RekeyAbortReason.SourceUnopenable,
                $"Could not migrate '{source.DataSource}' to a raw key (SQLite result {ex.SqliteErrorCode}, extended "
                + $"{ex.SqliteExtendedErrorCode}). Nothing was committed: the log still opens under its current key, and a "
                + "storage error left a rollback journal that the next open recovers. Fix the storage problem and retry.",
                innerException: ex);
        }

        // The rekey is committed. Opening the file again under the new key, on a new connection, proves what a store will
        // see: the key is right, the bytes that were written decrypt, and nothing moved. Page cache from the connection
        // above is gone with it, so this reads the disk.
        VerifyMigrated(path, newKey, digest, facts, journalMode, source);

        return new SqliteRekeyResult
        {
            Performed = true,
            HeadSequence = facts.HeadSequence,
            EventCount = facts.EventCount,
            StreamKeysRewrapped = 0,
        };
    }

    // Opens the file with the exclusive lock held and in rollback-journal mode, the only mode a rekey accepts, reporting
    // the journal mode the file had. EXCLUSIVE must be set before the first page access; the first read then takes the
    // lock and holds it for this connection's life. Switching a WAL file to DELETE checkpoints every committed frame into
    // the database and removes the -wal and -shm, so a log whose newest events exist only in the WAL is complete in the
    // main file from here on. Under locking_mode=EXCLUSIVE that switch needs every other connection gone, because an idle
    // WAL connection holds a shared lock; a live writer or reader therefore makes it fail busy, within the budget set by
    // busyTimeoutMs, and the file is left as it was.
    private static SqliteConnection OpenExclusive(string path, string? password, RawDatabaseKey? currentRawKey, int busyTimeoutMs, out string journalMode)
    {
        var connection = SqliteConnectionFactory.OpenForRawKeyMigration(path, password, currentRawKey, busyTimeoutMs);
        try
        {
            // PRAGMA locking_mode=EXCLUSIVE sets the lock this connection will hold from its first page access to close, and
            // answers the mode now in force; a non-"exclusive" answer means the lock is not ours.
            RequirePragmaAnswer(connection, "PRAGMA locking_mode=EXCLUSIVE;", "exclusive", path);

            // PRAGMA journal_mode with no value returns the file's current mode. It reads page 1, so this is the first page
            // access: a wrong key fails here as SQLITE_NOTADB.
            journalMode = RequireNonEmptyAnswer(connection, "PRAGMA journal_mode;", path);

            // PRAGMA journal_mode=DELETE converts the file to a rollback journal and answers the mode now in force.
            RequirePragmaAnswer(connection, "PRAGMA journal_mode=DELETE;", RollbackJournalMode, path);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    // Opens the migrated file under the new key on a fresh connection, holds the lock, and checks three things before
    // reporting success: every table reads identically to the digest taken before the rekey, every page (index pages too)
    // decrypts, and the file's journal mode is back to what it was. The gap between the rekey connection closing and this
    // one locking is the one place a concurrent new-key writer could change the digest; an old-key writer cannot, because
    // it can no longer read the file. A digest mismatch therefore means real change, and is reported with the file's
    // state stated plainly.
    private static void VerifyMigrated(string path, RawDatabaseKey newKey, byte[] digest, LogFacts facts, string journalMode, SqliteDatabaseOptions source)
    {
        try
        {
            using var connection = SqliteConnectionFactory.OpenForRawKeyMigration(path, password: null, newKey, source.BusyTimeoutMs);
            RequirePragmaAnswer(connection, "PRAGMA locking_mode=EXCLUSIVE;", "exclusive", path);

            var (after, afterFacts) = DigestWholeFile(connection, CancellationToken.None);
            if (!CryptographicOperations.FixedTimeEquals(after, digest) || afterFacts != facts)
                throw MigratedVerificationFailed(source, "its contents differ from the digest taken before the rekey");

            // PRAGMA quick_check(1) reads every page, index pages included, and returns "ok" or its first finding; each page
            // read checks the page's authentication tag under the new key. A table scan would not read index pages.
            var check = RequireNonEmptyAnswer(connection, "PRAGMA quick_check(1);", path);
            if (!string.Equals(check, "ok", StringComparison.OrdinalIgnoreCase))
                throw MigratedVerificationFailed(source, $"SQLite's page check reported '{check}'");

            // Restore the journal mode the log had (normally WAL). This is the last step, and a crash before it leaves a
            // complete rollback-journal log under the new key; the next store open switches it back to WAL anyway.
            RequirePragmaAnswer(connection, journalMode.ToUpperInvariant() switch
            {
                "WAL" => "PRAGMA journal_mode=WAL;",
                "TRUNCATE" => "PRAGMA journal_mode=TRUNCATE;",
                "PERSIST" => "PRAGMA journal_mode=PERSIST;",
                "MEMORY" => "PRAGMA journal_mode=MEMORY;",
                _ => "PRAGMA journal_mode=DELETE;",
            }, journalMode.ToLowerInvariant(), path);
        }
        catch (LedgerRekeyAbortedException)
        {
            throw;
        }
        catch (SqliteException ex)
        {
            throw MigratedVerificationFailed(source, $"SQLite reported {ex.SqliteErrorCode} (extended {ex.SqliteExtendedErrorCode})", ex);
        }
    }

    private static LedgerRekeyAbortedException MigratedVerificationFailed(SqliteDatabaseOptions source, string finding, Exception? inner = null) => new(
        RekeyAbortReason.TargetVerificationFailed,
        $"The migration of '{source.DataSource}' committed, so the log is now keyed by the raw key, but verifying it failed: "
        + $"{finding}. Do not append to it. Restore it from a backup, or inspect it, and retry the migration with the "
        + "new key's value and the restored file.",
        innerException: inner);

    // Re-run after a finished migration: the file does not open under the current key but does under the new one. Read
    // facts straight from the file; the digest is not used because there is no "before" to compare with. Returns null when
    // the new key does not open it either, or the file holds no event log.
    private static SqliteRekeyResult? TryDescribeAlreadyMigrated(string path, RawDatabaseKey newKey, SqliteDatabaseOptions source)
    {
        try
        {
            using var connection = SqliteConnectionFactory.OpenForRawKeyMigration(path, password: null, newKey, source.BusyTimeoutMs);
            return NotPerformed(ReadLogFacts(connection));
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteResultCodes.Busy or SqliteResultCodes.Locked)
        {
            // A busy file says nothing about the key, so it must not count as "the new key does not open it".
            throw new StoreBusyException(
                $"Could not read '{source.DataSource}' within {source.BusyTimeoutMs} ms: another connection or process has it "
                + "locked. Migration needs every writer and reader of this log closed. Stop them and retry; nothing was changed.",
                ex);
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    // Repairs a store left by a migration killed under Metatron 0.53.0 to 0.54.1, which replaced the salt (ADR-0104): every
    // page is under the new key, and a hot journal of old-key pages stops either key opening it. The journal is only in the
    // way once every page is proven under the new key, and each page carries an authentication tag, so a file a crash left
    // part-written cannot pass. The proof runs on a copy with no journal beside it, because SQLite would try to roll the
    // journal back on the real file; the store itself is not touched until the proof holds. Returns null when there is no
    // journal or the proof fails, leaving both files as they were.
    private static SqliteRekeyResult? TryRepairInterruptedMigration(
        string path, string database, RawDatabaseKey newKey, SqliteDatabaseOptions source)
    {
        if (!HasJournal(database))
            return null;

        var journal = SqliteSidecar.RollbackJournalPath(database);
        var copy = database + RepairCopySuffix;
        try
        {
            // Held from before the check below until the journal is gone, so one repair's delete can never meet another's
            // work. No writer can be active: no key opens the store while the journal is there.
            using var repairLock = new FileStream(
                database + RepairLockSuffix, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);

            // Another repair may have finished between the check above and taking the lock.
            if (!HasJournal(database))
                return TryDescribeAlreadyMigrated(path, newKey, source);

            File.Copy(database, copy, overwrite: true);
            var proven = ProveCompleteUnderNewKey(copy, newKey, source.BusyTimeoutMs);
            File.Delete(copy);
            if (proven is not { } facts)
                return null;

            // The commit point of the repair. A crash before it leaves both files as they were, and the next retry starts over.
            File.Delete(journal);
            return NotPerformed(facts);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LedgerRekeyAbortedException(
                RekeyAbortReason.SourceUnopenable,
                $"Could not repair the interrupted migration of '{source.DataSource}': {ex.GetType().Name} on its rollback journal "
                + $"or on the temporary files beside it ('{copy}'). The store and its journal are unchanged. Check that no other "
                + "repair is running and that the folder has space and is writable, then retry the migration. Do not delete the "
                + "journal by hand.",
                innerException: ex);
        }
    }

    // `database` is the name SQLite gives the database, and so its journal.
    private static bool HasJournal(string database)
    {
        var journal = new FileInfo(SqliteSidecar.RollbackJournalPath(database));
        return journal.Exists && journal.Length > 0;
    }

    // Proves a journal-free copy is the whole log under the new key. PRAGMA quick_check(1) reads every page, index pages
    // included, checking each page's authentication tag, and returns "ok" or its first finding; the digest then reads every
    // row of every table, and ReadLogFacts fails on a file with no events table. Null when any of it fails.
    private static LogFacts? ProveCompleteUnderNewKey(string copy, RawDatabaseKey newKey, int busyTimeoutMs)
    {
        try
        {
            using var connection = SqliteConnectionFactory.OpenForRawKeyMigration(copy, password: null, newKey, busyTimeoutMs);
            var check = RequireNonEmptyAnswer(connection, "PRAGMA quick_check(1);", copy);
            if (!string.Equals(check, "ok", StringComparison.OrdinalIgnoreCase))
                return null;

            return DigestWholeFile(connection, CancellationToken.None).Facts;
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    private static SqliteRekeyResult NotPerformed(LogFacts facts) => new()
    {
        Performed = false,
        HeadSequence = facts.HeadSequence,
        EventCount = facts.EventCount,
        StreamKeysRewrapped = 0,
    };

    // The file's salt, which the rekey must keep. PRAGMA cipher_salt returns it as hex and reads it through this connection on
    // purpose: on Linux and macOS, opening a second descriptor on the file and closing it would cancel every POSIX lock this
    // process holds on it, the migration's exclusive lock included (ADR-0096).
    private static byte[] ReadCipherSalt(SqliteConnection connection, string dataSource)
    {
        var hex = RequireNonEmptyAnswer(connection, "PRAGMA cipher_salt;", dataSource);
        var salt = new byte[RawDatabaseKey.CipherSaltBytes];
        var status = Convert.FromHexString(hex, salt, out _, out var written);
        if (status != System.Buffers.OperationStatus.Done || written != salt.Length)
        {
            throw new LedgerRekeyAbortedException(
                RekeyAbortReason.SourceUnopenable,
                $"SQLite did not report a {salt.Length}-byte key-derivation salt for '{dataSource}', so the migration stopped before "
                + "rewriting anything. The log is complete and still opens under its current key.");
        }

        return salt;
    }

    // SHA-256 over every table in the file, in file order, with a tag and length per value: the schema, every row of every
    // table (the events, the wrapped keys, the chain head and the idempotency keys alike), and the AUTOINCREMENT high-water
    // mark in sqlite_sequence. Generic by design, so a table added by a later migration needs no change here. A rekey
    // rewrites pages and must change none of this. Bounded memory: a row is hashed as it is read.
    private static (byte[] Digest, LogFacts Facts) DigestWholeFile(SqliteConnection connection, CancellationToken cancellationToken)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        // The schema itself, in a fixed order. PRAGMA user_version is the migration cursor; it lives in the header, so it is
        // read separately.
        foreach (var column in new[] { "type", "name", "tbl_name", "sql" })
            AppendText(sha, column);
        AppendInt64(sha, ReadInt64(connection, "PRAGMA user_version;"));

        // sqlite_schema, oldest object first by rowid, so two scans of the same file visit the same order.
        using (var schema = connection.CreateCommand())
        {
            schema.CommandText = "SELECT type, name, tbl_name, sql FROM sqlite_schema ORDER BY rowid;";
            using var reader = schema.ExecuteReader();
            while (reader.Read())
                HashRow(sha, reader);
        }

        // Every table named in the schema, sqlite_sequence included, in the order the schema lists them.
        var tables = new List<string>();
        using (var names = connection.CreateCommand())
        {
            names.CommandText = "SELECT name FROM sqlite_schema WHERE type = 'table' ORDER BY rowid;";
            using var reader = names.ExecuteReader();
            while (reader.Read())
                tables.Add(reader.GetString(0));
        }

        foreach (var table in tables)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AppendText(sha, table);
            using var read = connection.CreateCommand();
            read.CommandText = SelectAllFrom(table);
            using var reader = read.ExecuteReader();
            while (reader.Read())
                HashRow(sha, reader);
        }

        return (sha.GetHashAndReset(), ReadLogFacts(connection));
    }

    // The table name comes from sqlite_schema, this database's own catalog, and is quoted as an identifier by doubling
    // its double quotes, so it cannot terminate the identifier. SELECT * returns the columns in table order and the rows
    // in rowid order (or primary-key order for a WITHOUT ROWID table), which the page-level rekey does not change.
    [SuppressMessage("Security", "CA2100", Justification = "The table name is read from the database's own sqlite_schema and is quoted as an identifier; PRAGMA and table names cannot be bound.")]
    private static string SelectAllFrom(string table) => "SELECT * FROM \"" + table.Replace("\"", "\"\"", StringComparison.Ordinal) + "\";";

    private static void HashRow(IncrementalHash sha, SqliteDataReader reader)
    {
        for (var i = 0; i < reader.FieldCount; i++)
        {
            switch (reader.GetFieldType(i))
            {
                case var t when reader.IsDBNull(i) || t == typeof(DBNull):
                    sha.AppendData([0]); // null marker: distinct from an empty string or blob
                    break;
                case var t when t == typeof(long):
                    AppendInt64(sha, reader.GetInt64(i));
                    break;
                case var t when t == typeof(double):
                    AppendInt64(sha, BitConverter.DoubleToInt64Bits(reader.GetDouble(i)));
                    break;
                case var t when t == typeof(string):
                    AppendText(sha, reader.GetString(i));
                    break;
                default:
                    AppendBytes(sha, reader.GetFieldValue<byte[]>(i));
                    break;
            }
        }
    }

    private static void AppendInt64(IncrementalHash sha, long value)
    {
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buffer, value);
        sha.AppendData(buffer);
    }

    private static void AppendText(IncrementalHash sha, string value) => AppendBytes(sha, Encoding.UTF8.GetBytes(value));

    // Length-prefixed, so a value boundary can never be confused with the next value.
    private static void AppendBytes(IncrementalHash sha, byte[] value)
    {
        Span<byte> prefix = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(prefix, value.Length);
        sha.AppendData(prefix);
        sha.AppendData(value);
    }

    // The head sequence and event count the result reports. The events table is the proof this is a Metatron log; a file
    // without one has no log to migrate.
    private static LogFacts ReadLogFacts(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*), COALESCE(MAX(sequence), 0) FROM events;";
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return new LogFacts(reader.GetInt64(1), reader.GetInt64(0));
    }

    private static long ReadInt64(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void ExecuteNonQuery(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // Runs a pragma whose answer says whether it took effect, and refuses a silent no-op: a locking_mode or journal_mode
    // that did not change is the difference between holding the exclusive lock and only believing so.
    private static void RequirePragmaAnswer(SqliteConnection connection, string sql, string expected, string path)
    {
        var answer = RequireNonEmptyAnswer(connection, sql, path);
        if (!string.Equals(answer, expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new LedgerRekeyAbortedException(
                RekeyAbortReason.SourceUnopenable,
                $"Could not migrate '{path}': SQLite answered '{answer}' to {sql}, so the connection does not hold the state "
                + "the migration needs. Nothing was changed.");
        }
    }

    private static string RequireNonEmptyAnswer(SqliteConnection connection, string sql, string path)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture)
            ?? throw new LedgerRekeyAbortedException(RekeyAbortReason.SourceUnopenable,
                $"Could not migrate '{path}': SQLite gave no answer to {sql}. Nothing was changed.");
    }

    private readonly record struct LogFacts(long HeadSequence, long EventCount);
}
