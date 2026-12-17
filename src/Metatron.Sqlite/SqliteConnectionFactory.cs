using System.Diagnostics;
using System.Globalization;
using Metatron;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

/// <summary>
/// Opens Metatron SQLite connections: keyed (encrypted at rest under the ChaCha20 cipher pinned explicitly — ADR-0063 —
/// with either the SQLite3MultipleCiphers <c>Password</c> keyword or, for a raw key, its native keying call — ADR-0102 —
/// when configured), set to the configured
/// journaling + durability pragmas (WAL + <c>synchronous=FULL</c> by default,
/// ADR-0028), with the consumer's extension-load hook invoked on each new connection (Metatron ADR-0001). An
/// unencrypted file opens through SQLite's own operating-system file layer, so a read the system refuses is an error,
/// never data (ADR-0096). The native provider is initialized once before the first open.
/// </summary>
public sealed class SqliteConnectionFactory
{
    private readonly string _connectionString;
    private readonly Action<SqliteConnection>? _onOpened;
    private readonly bool _encryptionConfigured;

    // The factory's own zeroable copy of SqliteDatabaseOptions.RawKey, or null for a password-keyed or unencrypted store
    // (ADR-0102). Keying happens through this copy on every open, so the key is never in the connection string.
    private readonly RawDatabaseKey? _rawKey;

    // How many stores currently hold this factory's raw key (RetainRawKey/ReleaseRawKey). The last one to go zeroes it.
    // Guarded by _rawKeyGate, which also covers the zeroing: a retain cannot slip between the last release and the wipe.
    private int _rawKeyHolders;
    private readonly Lock _rawKeyGate = new();

    private readonly string _synchronousPragma;
    private readonly bool _fullFsync;
    private readonly string _journalModePragma;
    private readonly string _lockingModePragma;
    private readonly string? _mmapPragma;
    private readonly string _busyTimeoutPragma;
    private readonly bool _disableAutoCheckpoint;
    private readonly bool _readOnly;
    private readonly bool _neverCheckpointOnClose;

    // The password, only on a factory that keys it through the native call (the internal constructor's
    // neverCheckpointOnClose); otherwise it is in the connection string, and this is null.
    private readonly string? _password;

    // True when a password keys a file: only then does SQLite3MultipleCiphers read the key's salt from the file, once,
    // when the connection is keyed (ADR-0136). A raw key needs no salt, and an in-memory database has no file.
    private readonly bool _saltReadFromFile;

    /// <summary>
    /// The data source this factory opens, as the options give it: a path, a <c>file:</c> URI or an in-memory form.
    /// </summary>
    public string DataSource { get; }

    // The data source as FileNamedDataSource.ForMessage shows it.
    internal string DataSourceForMessage { get; }

    /// <summary>
    /// The durable replication sink from the options, or null (Metatron ADR-0029). When set, connections open
    /// with auto-checkpointing OFF (the replication pump owns checkpointing) and the store runs the pump.
    /// </summary>
    internal IDurableReplicationSink? ReplicationSink { get; }

    /// <summary>The shipped-WAL size (bytes) at which the replication pump checkpoints and rotates (ADR-0029).</summary>
    internal long ReplicationCheckpointThresholdBytes { get; }

    /// <summary>The bound on the store's in-memory unwrapped per-stream data-key LRU cache (Metatron ADR-0067).</summary>
    internal int DataKeyCacheCapacity { get; }

    /// <summary>
    /// True when Exclusive locking is configured (ADR-0028): SQLite then holds the database lock on the single
    /// connection for its lifetime, so a second connection — even a reader — cannot open the file. The event
    /// store therefore routes its reads through the gated writer connection in that case, the same
    /// single-connection path it uses for <c>:memory:</c>.
    /// </summary>
    internal bool RequiresSingleConnection { get; }

    /// <summary>
    /// Whether a store opened through this factory may only read existing keys, never create one
    /// (<see cref="SqliteDatabaseOptions.NeverMintKeys"/>, Metatron ADR-0100).
    /// </summary>
    internal bool NeverMintKeys { get; }

    /// <summary>
    /// True when this factory opens every connection read-only (<see cref="SqliteDatabaseOptions.ReadOnly"/>, Metatron
    /// ADR-0101). The event store reads it to skip its migrations and anchor adoption and to refuse every write.
    /// </summary>
    internal bool ReadOnly => _readOnly;

    /// <summary>
    /// Test-only seam carried from <see cref="SqliteDatabaseOptions.HeadAnchorSeedCrashForTests"/> so the event store
    /// can read it during construction, the way <c>NetworkProbeForTests</c> reaches the factory. <c>null</c> in production.
    /// </summary>
    internal Action? HeadAnchorSeedCrashForTests { get; }

    /// <summary>
    /// Test-only seam carried from <see cref="SqliteDatabaseOptions.SchemaVersionCheckedForTests"/>, as
    /// <see cref="HeadAnchorSeedCrashForTests"/> is. <c>null</c> in production.
    /// </summary>
    internal Action<int>? SchemaVersionCheckedForTests { get; }

    /// <summary>
    /// Builds a factory from <paramref name="options"/>. Construction validates the options and enforces the
    /// store-level guards before any connection is opened: a file-backed database without a password is refused
    /// unless plaintext at rest was explicitly accepted (ADR-0035), WAL on a detected network filesystem is refused
    /// unless explicitly allowed (ADR-0028, ADR-0045), and durable replication requires WAL (ADR-0029). Every
    /// connection it opens then carries the same pinned cipher (ADR-0063) and the same journaling, durability and
    /// scrubbing pragmas.
    /// </summary>
    /// <param name="options">The database file, its password, and the journaling, durability and replication settings.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException"><see cref="SqliteDatabaseOptions.DataSource"/> is null or empty, or is a Windows
    /// verbatim path (<c>\\?\...</c>) that SQLite would open as a different file (a folder or file name in it ends in a dot
    /// or a space, or it holds a <c>.</c> or <c>..</c> folder), or is a SQLite <c>file://</c> URI whose authority (up to
    /// the next <c>/</c>) is neither empty nor <c>localhost</c>, or is a SQLite <c>file:</c> URI while a
    /// <see cref="SqliteDatabaseOptions.ReplicationSink"/> is set (replication reads the database's files by their plain
    /// path); <see cref="SqliteDatabaseOptions.BusyTimeoutMs"/> is negative; <see cref="SqliteDatabaseOptions.DataKeyCacheCapacity"/>
    /// is not positive; <see cref="SqliteDatabaseOptions.Synchronous"/>, <see cref="SqliteDatabaseOptions.JournalMode"/>
    /// or <see cref="SqliteDatabaseOptions.LockingMode"/> is not a defined value of its enum; or
    /// <see cref="SqliteDatabaseOptions.ReadOnly"/> is set with an in-memory database, with
    /// <see cref="SqliteLockingMode.Exclusive"/>, or with a <see cref="SqliteDatabaseOptions.ReplicationSink"/>.</exception>
    /// <exception cref="StoreOpenException">WAL is configured on a path detected to be on a network filesystem (or, with
    /// <see cref="SqliteDatabaseOptions.FailClosedOnNetworkProbeError"/>, on a path the probe could not classify) and
    /// <see cref="SqliteDatabaseOptions.AllowWalOnNetworkFilesystem"/> is false; <see cref="StoreOpenException.Failure"/> is
    /// <see cref="StoreOpenFailure.NetworkFilesystem"/>.</exception>
    /// <exception cref="InvalidOperationException">A file-backed database has no password and
    /// <see cref="SqliteDatabaseOptions.AllowUnencryptedAtRest"/> is false, or a
    /// <see cref="SqliteDatabaseOptions.ReplicationSink"/> is set with a journal mode other than WAL.</exception>
    public SqliteConnectionFactory(SqliteDatabaseOptions options)
        : this(options, neverCheckpointOnClose: false)
    {
    }

    // The factory, and with neverCheckpointOnClose a factory whose every connection is promised, before it is keyed or
    // reads a page, that SQLite will not checkpoint the file when it closes (DisableCheckpointOnClose): SQLite's
    // checkpoint on close of a connection whose open failed deletes a -wal that holds no frame it could read. Such a
    // connection keys a password through the native keying call (KeyWithPassword), never the connection string, and
    // never pools, as a raw-key connection never does.
    internal SqliteConnectionFactory(SqliteDatabaseOptions options, bool neverCheckpointOnClose)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrEmpty(options.DataSource))
            throw new ArgumentException("DataSource is required.", nameof(options));
        DataSourceForMessage = FileNamedDataSource.ForMessage(options.DataSource);
        if (options.BusyTimeoutMs < 0)
            throw new ArgumentException("BusyTimeoutMs must be non-negative (milliseconds).", nameof(options));
        // A raw key of the wrong length, or a raw key alongside a password, is refused here, before any file is touched
        // and before a key provider could be asked for anything (ADR-0102).
        RawDatabaseKey.RequireValid(options.RawKey, options.Password, nameof(options));
        if (options.DataKeyCacheCapacity <= 0)
            throw new ArgumentException("DataKeyCacheCapacity must be positive (the bound on cached unwrapped data keys, ADR-0067).", nameof(options));
        // An undefined enum value (for example a cast integer) would otherwise map silently to a default pragma, and
        // an undefined journal mode would also skip the network WAL guard, which runs only for Wal.
        if (!Enum.IsDefined(options.Synchronous))
            throw new ArgumentException($"Synchronous must be a defined SqliteSynchronous value; {options.Synchronous} is not one.", nameof(options));
        if (!Enum.IsDefined(options.JournalMode))
            throw new ArgumentException($"JournalMode must be a defined SqliteJournalMode value; {options.JournalMode} is not one.", nameof(options));
        if (!Enum.IsDefined(options.LockingMode))
            throw new ArgumentException($"LockingMode must be a defined SqliteLockingMode value; {options.LockingMode} is not one.", nameof(options));

        // Read-only (ADR-0101) means "read a log that already exists, beside whatever else is using it", so the three
        // options that contradict that are refused before any file is touched. An in-memory database has no log to
        // read. Exclusive locking would hold the database lock for the store's lifetime and block the log's own
        // writer. Replication would start a pump that checkpoints.
        if (options.ReadOnly)
        {
            if (IsInMemory(options.DataSource))
                throw new ArgumentException($"ReadOnly requires a file-backed database; '{DataSourceForMessage}' is in memory, so there is no existing log to read.", nameof(options));
            if (options.LockingMode == SqliteLockingMode.Exclusive)
                throw new ArgumentException("ReadOnly cannot be combined with LockingMode = Exclusive: an exclusive lock would block the log's own writer for as long as this reader is open. Use Normal, the default.", nameof(options));
            if (options.ReplicationSink is not null)
                throw new ArgumentException("ReadOnly cannot be combined with a ReplicationSink: the replication pump checkpoints the write-ahead log, and a read-only store never does. Replicate from the store that owns the log.", nameof(options));
        }

        // A raw key (ADR-0102) and a password both mean the file is encrypted; everything below keys off this one fact,
        // so a raw-key store is treated exactly as a keyed store: the cipher pin, the encrypting file layer, and the
        // encryption-engaged guard (ADR-0035).
        var keyed = !string.IsNullOrEmpty(options.Password) || options.RawKey is not null;

        // Fail-closed encryption (ADR-0035): Metatron is headlined "encrypted at rest", so a file-backed store
        // opened with no key would silently write every payload in the clear — a fail-open footgun. Refuse it
        // unless the consumer explicitly opted in to a plaintext file. An in-memory database is exempt: it never
        // persists, so there is nothing at rest to expose. Detection is conservative — only a form SQLite really opens
        // in memory is treated as ephemeral (IsInMemory); anything else is assumed to be a real file (fail safe, not
        // fail open).
        if (!keyed
            && !options.AllowUnencryptedAtRest
            && !IsInMemory(options.DataSource))
        {
            throw new InvalidOperationException(
                $"Refusing to open the file-backed Metatron database at '{DataSourceForMessage}' UNENCRYPTED. " +
                "No Password or RawKey was supplied, so every event payload would be written to disk in plaintext " +
                "while Metatron is documented as encrypted at rest. Supply SqliteDatabaseOptions.Password (or wire a " +
                "key provider) to encrypt the file; or, only for non-sensitive / rebuildable / throwaway data, set " +
                "SqliteDatabaseOptions.AllowUnencryptedAtRest = true to explicitly accept a plaintext file on disk. " +
                "An in-memory (:memory:) store is exempt because it never persists.");
        }

        RefuseAPathSqliteWouldOpenAsAnotherFile(options.DataSource, nameof(options));
        RefuseAFileUriAuthority(options.DataSource, nameof(options));

        // A replicating store refuses a `file:` URI data source, before any file is opened.
        if (options.ReplicationSink is not null)
        {
            FileNamedDataSource.RefuseUri(
                options.DataSource, "Durable replication (SqliteDatabaseOptions.ReplicationSink)", "SqliteDatabaseOptions.DataSource",
                nameof(options));
        }

        // Network-filesystem WAL guard (ADR-0028, ADR-0045): refuse WAL on a path detected to be on a network
        // filesystem, where SQLite's write-ahead log can silently corrupt the log.
        NetworkFilesystem.EnforceWalGuard(options);

        var builder = new SqliteConnectionStringBuilder
        {
            // Pin the at-rest cipher explicitly (ADR-0063): for an encrypted, file-backed store the data source
            // becomes a SQLite filename URI carrying ?cipher=chacha20 (SqliteCipherPin), so SQLite3MultipleCiphers
            // selects ChaCha20 before keying instead of inheriting the bundle's default cipher. Unencrypted and
            // in-memory stores keep the raw value (nothing to encrypt). The DataSource property below stays the
            // value the options give, so the file-header guard reads the real on-disk path, not the cipher URI.
            DataSource = SqliteCipherPin.DataSource(options.DataSource, keyed),
            // ReadOnly maps to SQLITE_OPEN_READONLY: SQLite itself refuses to write the database file, and a path that
            // does not exist fails instead of being created (ADR-0101).
            Mode = options.ReadOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            // A raw-key store never pools (ADR-0102): Microsoft.Data.Sqlite pools by connection string, and the raw key
            // is deliberately not in it. A pooled connection is already authenticated, so a second factory on the same
            // path with a different raw key would be handed a working connection instead of a wrong-key failure.
            Pooling = options.Pooling && options.RawKey is null && !neverCheckpointOnClose,
        };
        if (options.RawKey is { } rawKey)
            _rawKey = RawDatabaseKey.Copy(rawKey.Span);
        else if (keyed && neverCheckpointOnClose)
            _password = options.Password;
        else if (keyed)
            builder.Password = options.Password;
        else if (!IsInMemory(options.DataSource))
        {
            // An unencrypted file opens through SQLite's own operating-system VFS, not SQLite3MultipleCiphers' wrapper
            // around it, which reports a refused read as success and lets SQLite read a page it never received
            // (ADR-0096, SqliteOsVfs). Microsoft.Data.Sqlite passes this keyword to sqlite3_open_v2 as its VFS argument,
            // so the data source stays the raw path; a `vfs=` parameter in a consumer's own `file:` URI still wins, as
            // SQLite gives the URI parameter precedence. A keyed store (password or raw key) must keep the wrapper: it is
            // what decrypts.
            builder.Vfs = SqliteOsVfs.Name;
        }

        DataSource = options.DataSource;
        _connectionString = builder.ToString();
        _onOpened = options.OnConnectionOpened;
        _encryptionConfigured = keyed;
        _saltReadFromFile = !string.IsNullOrEmpty(options.Password) && !IsInMemory(options.DataSource);
        _synchronousPragma = SynchronousPragma(options.Synchronous);
        _fullFsync = options.FullFsync;
        _journalModePragma = JournalModePragma(options.JournalMode);
        _lockingModePragma = LockingModePragma(options.LockingMode);
        RequiresSingleConnection = options.LockingMode == SqliteLockingMode.Exclusive;
        // mmap_size is an optional numeric pragma; the value is a long (no string injection possible). Built once
        // here, applied per open. CultureInfo.InvariantCulture so the integer formats identically on every locale.
        _mmapPragma = options.MmapSize is { } mmapBytes
            ? string.Create(CultureInfo.InvariantCulture, $"PRAGMA mmap_size={mmapBytes};")
            : null;
        // busy_timeout is a numeric pragma (validated non-negative above — no string injection possible). Built
        // once here, applied first on every open so the busy handler is in force for the very first page access.
        _busyTimeoutPragma = string.Create(CultureInfo.InvariantCulture, $"PRAGMA busy_timeout={options.BusyTimeoutMs};");

        // Durable replication (ADR-0029) ships physical WAL frames, which only exist in WAL journal mode — refuse
        // the contradictory combination up front rather than silently never replicating.
        if (options.ReplicationSink is not null && options.JournalMode != SqliteJournalMode.Wal)
        {
            throw new InvalidOperationException(
                "Durable replication (SqliteDatabaseOptions.ReplicationSink) requires JournalMode = Wal: the pump " +
                "ships physical WAL frames, which exist only in WAL journal mode.");
        }

        ReplicationSink = options.ReplicationSink;
        ReplicationCheckpointThresholdBytes = options.ReplicationCheckpointThresholdBytes;
        DataKeyCacheCapacity = options.DataKeyCacheCapacity;
        // A read-only open must never create key material, so it implies the existing-only policy (ADR-0100, ADR-0101).
        NeverMintKeys = options.NeverMintKeys || options.ReadOnly;
        _readOnly = options.ReadOnly;
        _neverCheckpointOnClose = neverCheckpointOnClose;
        HeadAnchorSeedCrashForTests = options.HeadAnchorSeedCrashForTests;
        SchemaVersionCheckedForTests = options.SchemaVersionCheckedForTests;
        _disableAutoCheckpoint = options.ReplicationSink is not null;
    }

    /// <summary>
    /// Opens a new connection. Microsoft.Data.Sqlite issues <c>PRAGMA key</c> during <c>Open</c> when a
    /// password is set; a raw key is applied through the native keying call instead, so it never enters SQL text (ADR-0102).
    /// This then applies the configured pragmas (busy timeout, locking and journal mode, durability,
    /// secure delete and memory scrubbing) and runs the extension-load hook. A password-keyed open that fails as a wrong key
    /// opens once more, because the file may have been created by another opener after this connection was keyed
    /// (ADR-0136). The caller owns disposal.
    /// </summary>
    /// <exception cref="StoreOpenException">The database could not be opened: <see cref="StoreOpenException.Failure"/> says
    /// whether the file is not a database or the key is wrong, or the path itself could not be opened or read (for example,
    /// another process has locked the file; the message says which).</exception>
    public SqliteConnection Open()
    {
        var mayReopen = true;
        return Open(static (_, _) => { }, ref mayReopen);
    }

    // Open, with the connection and its schema version (PRAGMA user_version) handed to `onSchemaVersion` as soon as the
    // version is read: on a writable connection after the locking mode and before the journal mode, so a callback that
    // throws leaves the file's journal mode as it was; on a read-only one at the first page access. The callback may read
    // through the connection, and runs again on a re-open. An exception from the callback disposes the connection and
    // propagates unchanged.
    //
    // While `mayReopen` is true, a failure that MayHoldAnotherCreatorsSalt accepts opens once more and sets it false. A
    // caller that may re-open for the same reason later passes the same variable to share the one re-open.
    internal SqliteConnection Open(Action<SqliteConnection, int> onSchemaVersion, ref bool mayReopen)
    {
        try
        {
            return OpenOnce(onSchemaVersion);
        }
        catch (StoreOpenException failure) when (mayReopen && MayHoldAnotherCreatorsSalt(failure))
        {
            mayReopen = false;
            return OpenOnce(onSchemaVersion);
        }
    }

    // Whether `failure` can be this factory's password meeting a salt another opener wrote (ADR-0136). A connection keyed
    // while the file was still empty holds a random salt of its own; once another opener writes page 1 with its salt,
    // the first page this connection reads fails as SQLITE_NOTADB, the answer a wrong password gets. The failure is that
    // SqliteException, or the NotADatabaseOrWrongKey refusal wrapping it. A refusal with no SQLite error inside, such as
    // a file without the events table, is not this.
    internal bool MayHoldAnotherCreatorsSalt(Exception failure)
    {
        var sqliteFailure = failure is StoreOpenException { Failure: StoreOpenFailure.NotADatabaseOrWrongKey } refusal
            ? refusal.InnerException
            : failure;
        return _saltReadFromFile && sqliteFailure is SqliteException { SqliteErrorCode: SqliteResultCodes.NotADatabase };
    }

    private SqliteConnection OpenOnce(Action<SqliteConnection, int> onSchemaVersion)
    {
        SqliteProvider.EnsureInitialized();

        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();

            // Before the native keying call and before this factory reads a page. A password in the connection string was
            // keyed, and page 1 read, inside connection.Open above; a factory built to never checkpoint on close keys its
            // password below instead, so for it the promise holds for every way this open can end.
            if (_readOnly || _neverCheckpointOnClose)
                DisableCheckpointOnClose(connection);

            // A raw key (ADR-0102), and a password on a factory that never checkpoints on close, go in through the native
            // keying call, before any page is read. Microsoft.Data.Sqlite issued no PRAGMA key, because the connection
            // string deliberately carries no Password. Keying cannot fail for a wrong key: that surfaces below, at the
            // first page access, as SQLITE_NOTADB like any other wrong key. A factory whose key was zeroed (its store
            // closed) throws ObjectDisposedException here, not a wrong-key error.
            _rawKey?.ApplyTo(connection);
            if (_password is not null)
                KeyWithPassword(connection, _password);

            using var pragma = connection.CreateCommand();

            // busy_timeout first, before any page access: how long SQLite's native busy
            // handler waits for a held lock before returning "database is locked" under cross-process /
            // cross-connection contention. Set explicitly so the contention budget is pinned and consumer-tunable
            // (SqliteDatabaseOptions.BusyTimeoutMs), in force for the very first page access below.
            pragma.CommandText = _busyTimeoutPragma;
            pragma.ExecuteNonQuery();

            if (_readOnly)
            {
                // PRAGMA user_version returns the schema cursor from page 1. This is the first page access, so a wrong or
                // missing key, a file that is not a database, and a log whose WAL files cannot be opened all surface here,
                // where they are translated below. None of the writer's pragmas apply: journal_mode in particular would try
                // to convert a log kept in another mode (ADR-0101), and a read-only connection must use the mode the file has.
                onSchemaVersion(connection, SqliteMigrator.GetUserVersion(connection));
            }
            else
            {
                ApplyWriterPragmas(connection, pragma, onSchemaVersion);
            }

            // memory_security=1 (ADR-0063, complements ADR-0038): SQLite3MultipleCiphers scrubs each heap
            // allocation before freeing it, so transient plaintext (decrypted pages, the derived page key,
            // intermediate buffers) is not left recoverable in freed process memory / a core dump. This is
            // defense-in-depth on top of the native secure-free fix (SQLite3MC issue #230, present in 2.3.3)
            // and Metatron's own managed key zeroing on Dispose (ADR-0038). Set per connection, after keying:
            // it governs runtime allocations from here on; the key-derivation done by PRAGMA key during Open()
            // is covered by the #230 native scrub. A no-op if the bundle was built without the feature.
            pragma.CommandText = "PRAGMA memory_security=1;";
            pragma.ExecuteNonQuery();

            if (_mmapPragma is not null)
            {
                // Optional memory-mapped I/O size (PRAGMA mmap_size). Can speed read-heavy workloads; no benefit
                // on a network filesystem. The value is a validated long built in the constructor (numeric only,
                // no string injection possible).
                pragma.CommandText = _mmapPragma;
                pragma.ExecuteNonQuery();
            }
        }
        catch (SqliteException ex) when (FileAccessFailure.MayBeRefusedAccess(ex) || ex.SqliteErrorCode == SqliteResultCodes.CantOpen
                                         || (_readOnly && ex.SqliteErrorCode is SqliteResultCodes.ReadOnly or SqliteResultCodes.Permission))
        {
            // Release the handle first: the translation below may read the file, and a failed open must not hold it.
            ReleaseRefusedConnection(connection);

            // SQLITE_READONLY_DIRECTORY: SQLite must create a -wal or -shm and the directory refuses it. It is the same
            // situation Windows reports as SQLITE_CANTOPEN (MEASURED, ADR-0101), so it gets the same answer; no writer's
            // recovery is pending, and telling the caller to open the log writably would send them the wrong way.
            var directoryRefused = _readOnly && ex.SqliteExtendedErrorCode == SqliteResultCodes.ReadOnlyDirectory;

            if (_readOnly && ex.SqliteErrorCode == SqliteResultCodes.ReadOnly && !directoryRefused)
            {
                // SQLITE_READONLY during a read-only open: SQLite needs to change a file before it can read this log
                // (a hot rollback journal left by a crash, extended 776; or a write-ahead-log index it cannot rebuild,
                // extended 264 or 1288), and this connection may not. Only a writable open can finish that recovery.
                throw new StoreOpenException(
                    StoreOpenFailure.RecoveryRequired,
                    $"Could not open the Metatron database at '{DataSourceForMessage}' read-only: it needs crash recovery that only a "
                    + "writable open can perform (a rollback journal or write-ahead-log index left by an interrupted writer). "
                    + "Open it once without ReadOnly, from the project that owns the log, then read it again. Nothing was changed.",
                    ex);
            }

            if (_readOnly && ex.SqliteErrorCode == SqliteResultCodes.Permission)
            {
                // SQLITE_PERM: a `file:` URI data source asked for more access (mode=rw or rwc) than the read-only open allows.
                throw new StoreOpenException(
                    StoreOpenFailure.CannotOpen,
                    $"Could not open the Metatron database at '{DataSourceForMessage}' read-only: the URI asks for more access than a "
                    + "read-only open allows. Remove the mode parameter from the data source.",
                    ex);
            }

            // A read the operating system refused (ADR-0096) reaches here as SQLITE_IOERR, or, when a keyed page 1 was
            // refused and its authentication then failed, as SQLITE_NOTADB. On Windows the file's own bytes decide first,
            // so a file another program has locked is reported as locked, never as a wrong key or a foreign file
            // (FileAccessFailure; on Linux and macOS no lock refuses a read, and the store never reads the file itself).
            if (FileAccessFailure.ForOpen(ex, DataSource) is { } refused)
                throw refused;

            if (ex.SqliteErrorCode == SqliteResultCodes.NotADatabase)
            {
                // SQLITE_NOTADB: SQLite3MultipleCiphers returns this on the first real page access when an
                // encrypted file is opened with the wrong key (or none), and also for a genuinely non-SQLite file. The CLI
                // translates this (ADR-0016); do the same at the library boundary so a consumer never sees the
                // raw "file is not a database" vendor message. Fail closed and actionable.
                var hint = _rawKey is not null
                    ? "The configured RawKey is wrong for this encrypted database, or the file is not a SQLite/Metatron database, or it is still keyed by a passphrase and has not been migrated (SqliteEventStore.MigrateToRawKeyAsync)."
                    : _encryptionConfigured
                        ? "The configured Password is wrong for this encrypted database, or the file is not a SQLite/Metatron database."
                        : "If the database is encrypted, set SqliteDatabaseOptions.Password (or RawKey, or wire a key provider); otherwise the file is not a SQLite/Metatron database.";
                throw new StoreOpenException(StoreOpenFailure.NotADatabaseOrWrongKey, $"Could not open the Metatron database at '{DataSourceForMessage}'. {hint}", ex);
            }

            if (ex.SqliteErrorCode != SqliteResultCodes.CantOpen && !directoryRefused)
                throw; // SQLITE_CORRUPT from a file that reads cleanly: real damage, reported as SQLite reported it.

            // SQLITE_CANTOPEN: the path could not be opened at all (a missing directory, a directory where the file
            // should be, no permission, a file another program holds without sharing). On Windows the store's own open
            // of the file decides between the last two first (ADR-0098): SQLite's win32 layer retries both errors for
            // about 1.4 s and then reports CANTOPEN alone, with no word of which it was.
            if (FileAccessFailure.ForCantOpen(ex, DataSource) is { } held)
                throw held;

            // Otherwise translated like SQLITE_NOTADB above, so a consumer never has to match the raw "unable to open
            // database file" vendor message or its result code.
            throw new StoreOpenException(StoreOpenFailure.CannotOpen, CannotOpenMessage(), ex);
        }
        catch
        {
            // Any other open failure, a refused schema version included: don't leak the half-open connection (and its
            // file handle).
            ReleaseRefusedConnection(connection);
            throw;
        }

        // The consumer's extension-load hook runs on the fully configured connection. If it throws (for example a
        // missing extension), release the connection (ReleaseRefusedConnection) so its file handle is not held until
        // finalization, which on Windows would keep the database file locked; the hook's own exception propagates
        // unchanged.
        try
        {
            _onOpened?.Invoke(connection);
        }
        catch
        {
            ReleaseRefusedConnection(connection);
            throw;
        }

        return connection;
    }

    // Closes a connection that Open refuses, so the file is released when the refusal reaches the caller. A pooled
    // connection that is only disposed goes back to Microsoft.Data.Sqlite's pool with its native handle still open, and
    // under Exclusive locking with the lock it took at its first read. Clearing the pool first marks it not to be
    // pooled ("Any open connections will not be returned to the pool when closed", SqliteConnection.ClearPool), so the
    // dispose closes it. The clear also closes the idle pooled connections of this connection string; a later open
    // makes new ones.
    private static void ReleaseRefusedConnection(SqliteConnection connection)
    {
        SqliteConnection.ClearPool(connection);
        connection.Dispose();
    }

    // The message for SQLITE_CANTOPEN, and for SQLITE_READONLY_DIRECTORY on a read-only open. A read-only open differs in two
    // ways (MEASURED on Windows and macOS, ADR-0101): a missing
    // file fails here rather than being created, and a log in write-ahead-log mode needs its -wal and -shm files, so
    // SQLite fails here too when they are absent and the directory cannot be written.
    private string CannotOpenMessage() => _readOnly
        ? $"Could not open the Metatron database at '{DataSourceForMessage}' read-only: the file does not exist, or this process may "
          + "not read it. A log in write-ahead-log mode also needs its -wal and -shm files beside it, so when they are absent "
          + "the directory must be writable for SQLite to create them. Check the path, the permissions, and the directory."
        : $"Could not open the Metatron database at '{DataSourceForMessage}': the path could not be opened. Check that its "
          + "directory exists, that no directory sits where the file should be, that this process may read and "
          + "write there, and that it has not run out of open file handles.";

    // Asks SQLite never to checkpoint when this connection closes (SQLITE_DBCONFIG_NO_CKPT_ON_CLOSE), the checkpoint a
    // write-ahead log gets from the last connection to it. A read-only file handle already cannot take the exclusive
    // lock that close checkpoint needs (MEASURED on Windows; ADR-0101), so this states the contract instead of resting it
    // on that detail of the file layer. A non-zero result throws: a connection that cannot promise this is not opened.
    private static void DisableCheckpointOnClose(SqliteConnection connection)
    {
        var result = SQLitePCL.raw.sqlite3_db_config(connection.Handle!, SQLitePCL.raw.SQLITE_DBCONFIG_NO_CKPT_ON_CLOSE, 1, out _);
        SqliteException.ThrowExceptionForRC(result, connection.Handle!);
    }

    // Keys the connection with the password through sqlite3_key_v2, the call a raw key uses (RawDatabaseKey.ApplyTo),
    // with the bytes Microsoft.Data.Sqlite's Password keyword hands SQLite3MultipleCiphers through PRAGMA key: the
    // password as UTF-8. That keyword keys inside SqliteConnection.Open and then reads page 1 there, before this factory
    // holds the connection, so it cannot be told first not to checkpoint on close. The call reads no page; a wrong
    // password surfaces at the first page access as SQLITE_NOTADB, as it does through the keyword.
    private static void KeyWithPassword(SqliteConnection connection, string password)
    {
        var passwordBytes = System.Text.Encoding.UTF8.GetBytes(password);
        try
        {
            var result = SQLitePCL.raw.sqlite3_key_v2(connection.Handle!, SQLitePCL.utf8z.FromString("main"), passwordBytes);
            if (result != SQLitePCL.raw.SQLITE_OK)
            {
                throw new InvalidOperationException(
                    $"SQLite refused the password key (result {result}): the loaded native library is not an encryption-capable "
                    + "SQLite3MultipleCiphers build (reference SQLite3MC.PCLRaw.bundle, ADR-0063). Failing closed so nothing is "
                    + "written unencrypted.");
            }
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }

    // The pragmas only a connection that may write needs: locking and journal mode, the checkpoint owner, durability
    // and scrubbing on delete, with the schema version read between the first two. A read-only connection applies
    // none of them (Open, ADR-0101).
    private void ApplyWriterPragmas(SqliteConnection connection, SqliteCommand pragma, Action<SqliteConnection, int> onSchemaVersion)
    {
        // Locking mode first, before any page access: Exclusive holds the database lock for the connection's
        // lifetime (the recommended single-writer profile on a network share); Normal (the default) is a
        // no-op. Setting it before journal_mode is SQLite's recommended order when the two are combined.
        pragma.CommandText = _lockingModePragma;
        pragma.ExecuteNonQuery();

        // PRAGMA user_version returns the schema cursor from page 1. It is the first page access, so a wrong or missing
        // encryption key surfaces here, and it runs before journal_mode, so a version the caller refuses never
        // converts the file to this open's journal mode.
        onSchemaVersion(connection, SqliteMigrator.GetUserVersion(connection));

        // Journal mode (default WAL). WAL: readers don't block the single writer and commits are durable
        // without rewriting the whole DB; WAL persists on the file, so this is idempotent per open. The
        // rollback modes (Delete/Truncate) and Memory are for substrates where WAL is unsafe/unavailable
        // (e.g. a network share: refused in the constructor unless opted out, ADR-0028).
        pragma.CommandText = _journalModePragma;
        pragma.ExecuteNonQuery();

        if (_disableAutoCheckpoint)
        {
            // Durable replication owns checkpointing (ADR-0029): turn OFF SQLite's automatic WAL checkpoint so
            // the pump decides when the -wal is checkpointed and a new generation begins. Otherwise SQLite
            // would checkpoint behind the pump (default ~1000 pages) and reset the WAL salts unobserved.
            pragma.CommandText = "PRAGMA wal_autocheckpoint=0;";
            pragma.ExecuteNonQuery();
        }

        // Pin the durability level explicitly (ADR-0028): don't inherit the native bundle's
        // compile-time WAL synchronous default (it can vary by build/OS). `FULL` fsyncs on every commit, so an
        // acknowledged Append survives an OS crash / power loss.
        pragma.CommandText = _synchronousPragma;
        pragma.ExecuteNonQuery();

        // secure_delete=ON: when a row/page is freed, SQLite overwrites its content with zeros instead of
        // leaving it in the freelist for forensic recovery (ADR-0037). The normal append-only
        // log never deletes, so this is free on the hot path; it bites only on the operations that DO free
        // pages — crypto-shred (NULLing a wrapped per-stream key, ADR-0018), prefix TruncateBelow,
        // RewritePayload, and VACUUM — which is exactly where lingering key/payload ciphertext must be
        // scrubbed, not recoverable from the raw .db file. Set explicitly (not relying on the bundle's
        // compile-time default, which can vary by build/OS — the same discipline as synchronous/fullfsync).
        pragma.CommandText = "PRAGMA secure_delete=ON;";
        pragma.ExecuteNonQuery();

        if (_fullFsync)
        {
            // fullfsync=ON forces Apple's F_FULLFSYNC barrier. It matters only on macOS, where a plain
            // fsync() returns once data reaches the drive's write cache, NOT the platter — so without this
            // an acknowledged Append at `synchronous=FULL` is not truly power-loss-durable on a Mac (measured:
            // ~69 us soft-fsync vs ~4.3 ms with F_FULLFSYNC on an M4). SQLite docs: "Only Mac OS X supports
            // F_FULLFSYNC", so this is a harmless no-op on Linux/Windows (their fsync is already a real
            // flush) and only bites at the fsyncing levels (`FULL`/`EXTRA`).
            pragma.CommandText = "PRAGMA fullfsync=ON;";
            pragma.ExecuteNonQuery();
        }
    }

    // Releases the idle pooled connections behind this factory's connection string (Microsoft.Data.Sqlite
    // pools per connection string). Called by SqliteEventStore.Dispose so per-operation read connections
    // (ADR-0012) don't keep the database file locked after the store is gone; in-use connections elsewhere
    // are unaffected.
    internal void ClearPool()
    {
        using var probe = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(probe);
    }

    // Offline re-key seam (ADR-0075): opens a bare keyed connection on one database file for the build-then-swap
    // re-key pipeline (the backup destination, the PRAGMA rekey, the per-stream key re-wrap, and the final
    // consolidation). It pins the same ChaCha20 cipher via the filename URI (SqliteCipherPin) as every normal open,
    // but deliberately uses a ROLLBACK journal (journal_mode=DELETE) rather than WAL: PRAGMA rekey re-encrypts every
    // page and wants a rollback journal, and a self-contained single .db file (no -wal/-shm sidecar) is exactly what
    // the atomic file swap publishes. Switching an existing WAL database to DELETE here also checkpoints and removes
    // its -wal/-shm. A wrong-key open is translated like the main Open() so a re-key never leaks the raw SQLITE_NOTADB
    // "file is not a database". Pooling is OFF so the file handle is released the moment the caller disposes it (the
    // pipeline reopens the same file several times and then renames it). Like Open(), an unkeyed connection opens through
    // SQLite's own operating-system VFS, which reports a refused read as an error (ADR-0096); the one exception is the
    // connection that will add a key to a plaintext copy (`addsKey`), because PRAGMA rekey works only on a file opened
    // through SQLite3MultipleCiphers' VFS. The caller owns disposal.
    internal static SqliteConnection OpenRekeyConnection(string dataSource, string? password, bool addsKey = false)
    {
        SqliteProvider.EnsureInitialized();
        var keyed = !string.IsNullOrEmpty(password);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = SqliteCipherPin.DataSource(dataSource, keyed),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        };
        if (keyed)
            builder.Password = password;
        else if (!addsKey && !IsInMemory(dataSource))
            builder.Vfs = SqliteOsVfs.Name;

        var connection = new SqliteConnection(builder.ToString());
        try
        {
            connection.Open();
            using var pragma = connection.CreateCommand();
            // busy_timeout first, before any page access, so a momentary lock from a just-closed connection is waited
            // out instead of failing this offline op (the same ordering the main Open uses). The budget is the
            // options' default, not the caller's configured BusyTimeoutMs: this seam receives only a path and a password.
            pragma.CommandText = RekeyBusyTimeoutPragma;
            pragma.ExecuteNonQuery();
            // Rollback journal, NOT WAL (see method remark). This is the first real page access, so a wrong key
            // surfaces here as SQLITE_NOTADB and is translated below into an actionable, fail-closed message.
            pragma.CommandText = "PRAGMA journal_mode=DELETE;";
            pragma.ExecuteNonQuery();
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteResultCodes.NotADatabase)
        {
            connection.Dispose();
            throw new StoreOpenException(
                StoreOpenFailure.NotADatabaseOrWrongKey,
                $"Could not open the Metatron database at '{dataSource}' for re-key: the supplied password is wrong " +
                "for this encrypted database, or the file is not a SQLite/Metatron database.", ex);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteResultCodes.CantOpen)
        {
            // SQLITE_CANTOPEN: the file/path could not be opened (missing directory, permissions, locked). Fail
            // closed with an actionable message rather than leaking the raw "unable to open database file".
            connection.Dispose();
            throw new StoreOpenException(
                StoreOpenFailure.CannotOpen,
                $"Could not open the Metatron database at '{dataSource}' for re-key: the file or its directory is " +
                "missing or inaccessible (check the path and permissions).", ex);
        }
        catch
        {
            connection.Dispose();
            throw;
        }

        return connection;
    }

    // Opens the bare connection the raw-key migration (ADR-0102) runs on: keyed with the given key (a password through the
    // connection string, or a raw key through the native call), under the pinned ChaCha20 cipher, unpooled, and with both
    // of SQLite's busy budgets set so contention fails within a bound: about busyTimeoutMs, plus up to a second of
    // Microsoft.Data.Sqlite's own retry. It reads no page: the caller sets the locking mode first, then the first page
    // access reports a wrong key as SQLITE_NOTADB. The caller passes exactly one key and owns disposal.
    internal static SqliteConnection OpenForRawKeyMigration(string dataSource, string? password, RawDatabaseKey? rawKey, int busyTimeoutMs)
    {
        SqliteProvider.EnsureInitialized();
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = SqliteCipherPin.DataSource(dataSource, keyed: true),
            Mode = SqliteOpenMode.ReadWrite,    // never Create: a path that does not exist must fail, not become an empty log
            Pooling = false,
            // Default Timeout is Microsoft.Data.Sqlite's own managed retry budget for a busy command, in whole seconds. It
            // runs on top of the native busy_timeout below, so it stays at its 1-second minimum and the native wait carries
            // the caller's budget.
            DefaultTimeout = 1,
        };
        if (rawKey is null)
            builder.Password = password;

        var connection = new SqliteConnection(builder.ToString());
        try
        {
            connection.Open();
            rawKey?.ApplyTo(connection);

            using var pragma = connection.CreateCommand();
            // busy_timeout before any page access: how long SQLite's native busy handler waits for a held lock. Numeric
            // (validated by the options), so no string input reaches the pragma.
            pragma.CommandText = string.Create(CultureInfo.InvariantCulture, $"PRAGMA busy_timeout={busyTimeoutMs};");
            pragma.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    // The busy_timeout pragma for OpenRekeyConnection, built once from the numeric default (no string input).
    private static readonly string RekeyBusyTimeoutPragma =
        string.Create(CultureInfo.InvariantCulture, $"PRAGMA busy_timeout={SqliteDatabaseOptions.DefaultBusyTimeoutMs};");

    // True when a Password or RawKey was configured, so the file is expected to be encrypted at rest (ADR-0035, ADR-0102).
    internal bool EncryptionConfigured => _encryptionConfigured;

    /// <summary>
    /// Zeroes this factory's copy of <see cref="SqliteDatabaseOptions.RawKey"/> (ADR-0038, ADR-0102). A store built on this
    /// factory does this itself when the last such store closes or fails to open, so call it only when you open connections
    /// from the factory directly, without a store. Afterwards <see cref="Open()"/> throws <see cref="ObjectDisposedException"/>.
    /// Idempotent, and a no-op on a factory with no raw key.
    /// </summary>
    public void ZeroRawKey()
    {
        if (_rawKey is null)
            return;
        lock (_rawKeyGate)
            _rawKey.Zero();
    }

    // A store takes one hold on the raw key for its whole lifetime, starting before its first Open. A key already zeroed
    // is refused here (ObjectDisposedException), so a store is never built on a dead key.
    internal void RetainRawKey()
    {
        if (_rawKey is null)
            return;
        lock (_rawKeyGate)
        {
            _rawKey.ThrowIfZeroed();
            _rawKeyHolders++;
        }
    }

    // Each hold is released when its store closes or fails to open; the last one zeroes the key, in one step against a
    // retain. Open itself is not ref-counted: the store drains its in-flight reads before it releases, so no connection
    // is still using the key.
    internal void ReleaseRawKey()
    {
        if (_rawKey is null)
            return;
        lock (_rawKeyGate)
        {
            if (--_rawKeyHolders <= 0)
                _rawKey.Zero();
        }
    }

    // A Windows verbatim path (\\?\C:\... or \\?\UNC\...) whose ordinary spelling Windows normalises to another path
    // (a folder or file name that ends in a dot or a space, a "." or ".." folder) names one file to Windows and
    // another to SQLite, which opens the normalised one on either file layer (WindowsPathSpelling, ADR-0096). Whatever
    // opened it would then read and write a database the path does not name, so every path into a keyed connection
    // is refused here: the factory's own and the raw-key migration's, which opens connections without a factory.
    internal static void RefuseAPathSqliteWouldOpenAsAnotherFile(string dataSource, string parameterName)
    {
        if (WindowsPathSpelling.OtherFileSqliteWouldOpen(dataSource) is { } otherFile)
        {
            throw new ArgumentException(
                $"DataSource '{dataSource}' is a Windows verbatim path that SQLite would open as '{otherFile}', a "
                + "different file. Use a path that Windows does not change: no folder or file name that ends in a dot or a "
                + "space, and no '.' or '..' folder.",
                parameterName);
        }
    }

    // SQLite reads a `file://` URI's authority up to the next '/', and refuses every authority but an empty one or
    // "localhost" with an error that repeats the authority whole (sqlite3ParseUri, sqlite.org/uri.html). With no '/' after
    // `file://`, as in a Windows path or a bare file name written after it, the authority holds the query, and a query can
    // carry a key, so SQLite's own exception would put the key in the consumer's logs. Refused here, before SQLite parses
    // the data source, with the data source as FileNamedDataSource.ForMessage shows it. Only a data source SQLite reads
    // as a URI is checked (FileNamedDataSource.IsSqliteUri, the lower-case scheme), and the comparison with "localhost"
    // is exact, as SQLite's is.
    private void RefuseAFileUriAuthority(string dataSource, string parameterName)
    {
        // The authority starts after the scheme and its "//".
        var authorityStart = FileNamedDataSource.UriScheme.Length + 2;
        if (!FileNamedDataSource.IsSqliteUri(dataSource)
            || !dataSource.AsSpan(FileNamedDataSource.UriScheme.Length).StartsWith("//", StringComparison.Ordinal))
        {
            return;
        }

        var authorityEnd = dataSource.IndexOf('/', authorityStart);
        var authority = authorityEnd < 0 ? dataSource[authorityStart..] : dataSource[authorityStart..authorityEnd];
        if (authority.Length == 0 || string.Equals(authority, "localhost", StringComparison.Ordinal))
            return;

        throw new ArgumentException(
            $"DataSource '{DataSourceForMessage}' is a SQLite 'file:' URI whose authority, the part between 'file://' and the "
            + "next '/', is neither empty nor 'localhost', and SQLite refuses such a URI. Write the path after 'file:' "
            + "with forward slashes, for example 'file:/var/lib/app/ledger.db' or 'file:///C:/data/ledger.db', or give the "
            + "plain path.",
            parameterName);
    }

    // The SQLite file header is the first 100 bytes of page 1 (sqlite.org/fileformat2.html); a shorter file holds no page 1.
    private const long SqliteHeaderBytes = 100;

    /// <summary>
    /// Fail-closed proof that encryption actually engaged on a keyed store (ADR-0035, ADR-0102). A SQLitePCLRaw
    /// bundle that is NOT an encryption-capable SQLite3MultipleCiphers build silently
    /// ignores the key and writes a plaintext file — so the "whole DB is encrypted" guarantee would be silently
    /// false. After the schema migrations have materialized page 1, the main database file's page 1 reads as a SQLite
    /// page without any key IFF the file was written unencrypted; if a key was configured yet it does, encryption
    /// did not engage and we fail closed with an actionable message. No-ops when no key is configured (nothing to
    /// prove), for an in-memory store (no file) and for a <c>file:</c> URI data source (no plain path to read).
    /// </summary>
    internal void VerifyEncryptionEngagedOrThrow()
    {
        if (!_encryptionConfigured || IsInMemory(DataSource) || FileNamedDataSource.IsSqliteUri(DataSource))
            return;

        // An empty file reads as an empty database without a key, so the probe below would call it plaintext. A file with
        // no page 1 on disk yet cannot disprove encryption: never a false refusal.
        if (FileLength(DataSource) < SqliteHeaderBytes)
            return;

        if (PageOneReadsWithoutAKey(DataSource))
        {
            throw new InvalidOperationException(
                $"Encryption did NOT engage for the Metatron database at '{DataSource}': a Password or RawKey was configured " +
                "but the file is written in PLAINTEXT (its on-disk header is the cleartext SQLite magic). This means " +
                "the loaded SQLitePCLRaw provider is not an encryption-capable SQLite3MultipleCiphers bundle and " +
                "silently ignored the key. Reference the SQLite3MC.PCLRaw.bundle package (do NOT also reference a " +
                "plain e_sqlite3/SQLitePCLRaw.bundle_* that wins provider registration), and delete this " +
                "already-plaintext file before retrying. Failing closed so plaintext data is never mistaken for " +
                "encrypted.");
        }
    }

    // The size of the file, read by path (FileInfo stats it), so no descriptor is opened and none is closed; 0 when the
    // file is not there.
    private static long FileLength(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? file.Length : 0;
    }

    // True when page 1 of the main database file, as it lies on disk, reads as a SQLite page with no key: the file is
    // plaintext. A keyed SQLite3MultipleCiphers database encrypts page 1, so SQLite finds no "SQLite format 3" magic
    // there and reports SQLITE_NOTADB. (PRAGMA cipher and cipher_version cannot answer this: `cipher` reports the
    // configured cipher for an unkeyed connection too, and `cipher_version` returns no row.)
    //
    // The page is read through SQLite's own operating-system VFS, never through a FileStream. On Linux and macOS,
    // closing any descriptor this process has on the file releases every fcntl lock the process holds on it, the store's
    // own SHARED lock included (os_unix.c; FileReadCheck), and a store without that lock can have its write-ahead log
    // checkpointed and deleted by another process while it still writes to it. SQLite's unix VFS keeps one record per
    // file for all its connections in the process (unixInodeInfo) and, while any of them holds a lock, defers closing a
    // descriptor until those locks clear (unixClose), so this probe leaves every lock in force. `immutable=1`
    // (sqlite.org/uri.html) opens the file read-only and takes no lock; SQLite opens an immutable file like a temporary
    // one (pager.c, act_like_temp_file), which never opens a write-ahead log, so the unkeyed probe reads the main file
    // alone and never touches the keyed store's WAL or its -shm index.
    private static bool PageOneReadsWithoutAKey(string path)
    {
        SqliteProvider.EnsureInitialized();
        var probe = new SqliteConnectionStringBuilder
        {
            DataSource = SqliteCipherPin.FileUri(path) + "?immutable=1",
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            Vfs = SqliteOsVfs.Name,
        };
        try
        {
            using var connection = new SqliteConnection(probe.ToString());
            connection.Open();
            using var command = connection.CreateCommand();

            // PRAGMA schema_version returns the schema cookie from page 1's header; before it reads the header, SQLite
            // checks that page 1 starts with the plaintext magic and fails with SQLITE_NOTADB when it does not.
            command.CommandText = "PRAGMA schema_version;";
            command.ExecuteScalar();
            return true;
        }
        catch (SqliteException)
        {
            return false; // page 1 is not plaintext, or could not be read now: can't disprove encryption, never a false refusal
        }
    }

    // True when DataSource names an in-memory database — the only form exempt from the encrypted-at-rest
    // guard (ADR-0035), because an in-memory database never touches the disk. Two forms are exempt (ADR-0092):
    // `:memory:` exactly, and `file::memory:` with nothing after it but an optional `?query` (for example
    // `?cache=shared`), matched case-sensitively. Measured: SQLite opens `:memory:?cache=shared`, `:MEMORY:`,
    // `FILE::memory:`, `file::MEMORY:` and `file::memory:extra` as files on disk, so each of them is a file here too.
    // Any other form SQLite might open in memory (a URI with `mode=memory`, for instance) is also treated as a file on
    // purpose: at worst it is refused without a password, which fails closed, where exempting a form that turned out
    // to be a file would write plaintext.
    internal static bool IsInMemory(string dataSource)
    {
        if (string.Equals(dataSource, MemoryDataSource, StringComparison.Ordinal))
            return true;

        return dataSource.StartsWith(MemoryUriDataSource, StringComparison.Ordinal)
            && (dataSource.Length == MemoryUriDataSource.Length || dataSource[MemoryUriDataSource.Length] == '?');
    }

    // SQLite's reserved in-memory filename, and its URI spelling (see IsInMemory).
    private const string MemoryDataSource = ":memory:";
    private const string MemoryUriDataSource = "file::memory:";

    // Maps the durability level to a literal PRAGMA string (no interpolation in CommandText — keeps the
    // dynamic-SQL analyzers quiet; the value is one of four known constants, never consumer input). The
    // constructor rejects an undefined value, so the default arm is unreachable.
    private static string SynchronousPragma(SqliteSynchronous level) => level switch
    {
        SqliteSynchronous.Off => "PRAGMA synchronous=OFF;",
        SqliteSynchronous.Normal => "PRAGMA synchronous=NORMAL;",
        SqliteSynchronous.Full => "PRAGMA synchronous=FULL;",
        SqliteSynchronous.Extra => "PRAGMA synchronous=EXTRA;",
        _ => throw new UnreachableException($"Undefined SqliteSynchronous value {level} passed constructor validation."),
    };

    // Maps the journal mode to a literal PRAGMA string (one of a few known constants, never consumer input —
    // keeps the dynamic-SQL analyzers quiet, like SynchronousPragma above).
    private static string JournalModePragma(SqliteJournalMode mode) => mode switch
    {
        SqliteJournalMode.Wal => "PRAGMA journal_mode=WAL;",
        SqliteJournalMode.Delete => "PRAGMA journal_mode=DELETE;",
        SqliteJournalMode.Truncate => "PRAGMA journal_mode=TRUNCATE;",
        SqliteJournalMode.Memory => "PRAGMA journal_mode=MEMORY;",
        _ => throw new UnreachableException($"Undefined SqliteJournalMode value {mode} passed constructor validation."),
    };

    // Maps the locking mode to a literal PRAGMA string (known constants only).
    private static string LockingModePragma(SqliteLockingMode mode) => mode switch
    {
        SqliteLockingMode.Normal => "PRAGMA locking_mode=NORMAL;",
        SqliteLockingMode.Exclusive => "PRAGMA locking_mode=EXCLUSIVE;",
        _ => throw new UnreachableException($"Undefined SqliteLockingMode value {mode} passed constructor validation."),
    };
}
