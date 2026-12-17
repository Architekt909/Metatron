using Metatron.Maintenance;
using Metatron.Security;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

/// <summary>
/// The append-only WAL SQLite event store (Metatron ADR-0001). Implements the durable write port
/// (<see cref="IEventWriter"/>) and the read port (<see cref="IEventLog"/>) with an explicit
/// thread-safety contract (ADR-0012): <see cref="Append(EventData)"/> assigns the globally monotonic
/// <see cref="EventEnvelope.Sequence"/> via <c>INSERT … RETURNING</c> on one internally-serialized writer
/// connection, stamps the id from <see cref="IIdGenerator"/> and the time from <see cref="IClock"/>, and
/// never updates or deletes a row; reads run on per-operation pooled connections so WAL readers proceed
/// concurrently with the writer. The schema is applied as tracked migrations (<see cref="SqliteMigrator"/>).
/// </summary>
/// <remarks>
/// <para><b>Thread-safety contract (ADR-0012):</b> every member is safe for concurrent use. Concurrent
/// appends are serialized on a private gate over the long-lived writer connection (the
/// <c>Microsoft.Data.Sqlite</c> connection object is not thread-safe); each read executes on its own
/// connection from the factory (a pool hit when pooling is on) and observes a consistent committed
/// snapshot — WAL readers never block the writer, nor vice versa. The maintenance door and the
/// snapshot/checkpoint stores that share this store's database synchronize through the same gate.</para>
/// <para><b>In-memory databases</b> (<c>:memory:</c>, or the URI form <c>file::memory:</c>): every new
/// connection to a private in-memory database is a separate empty database (and shared cache + WAL is a
/// discouraged combination per the Microsoft.Data.Sqlite docs), so for an in-memory <c>DataSource</c> reads run
/// on the writer connection under the same gate — correct, just serialized.</para>
/// <para>The consumer extension-load hook (<see cref="SqliteDatabaseOptions.OnConnectionOpened"/>) runs
/// for every read connection too, including pooled re-opens — it must stay idempotent per connection.</para>
/// <para><b>A refused file access (ADR-0096, ADR-0098):</b> when the operating system refuses to read or write the
/// database file (another process has locked part of it, the process lacks permission, or the disk or network share
/// failed) while an append or a read reads or writes the open file, the operation throws a
/// <see cref="StoreFileAccessException"/> (an <see cref="IOException"/>) whose message names the file and the cause,
/// with the SQLite error as its inner exception. When the file cannot be opened at all (the most common form of a
/// missing permission), the failure is a <see cref="StoreOpenException"/> with <see cref="StoreOpenFailure.CannotOpen"/>:
/// while the store opens, and also from a read, because a read opens its own connection. A rollback journal that cannot
/// be created during an append is not classified yet and surfaces as the SQLite error. Both types carry the cause as
/// a <see cref="StoreFileAccessCause"/> (<see cref="StoreFileAccessException.Cause"/>,
/// <see cref="StoreOpenException.FileAccessCause"/>): <see cref="StoreFileAccessCause.Locked"/> or
/// <see cref="StoreFileAccessCause.PermissionDenied"/> only when the store's own read or open of the file got that error
/// from Windows, and <see cref="StoreFileAccessCause.NotDetermined"/> otherwise, which is always the value on Linux and
/// macOS. What the failure covers depends on the store and the system:</para>
/// <list type="bullet">
/// <item>An unencrypted store reads through SQLite's own file layer, which reports every refused read, so on every
/// system the failure is this <see cref="StoreFileAccessException"/> and a read never returns data it did not
/// receive.</item>
/// <item>An encrypted store must read through SQLite3MultipleCiphers' layer, which in the pinned bundle passes a refused
/// read on as a success. The cipher's page authentication then rejects the page, which SQLite reports as corrupt
/// (<c>SQLITE_CORRUPT</c>, or <c>SQLITE_NOTADB</c> for page 1). On Windows the store reads the file itself before that
/// error stands, and a read the system still refuses becomes the <see cref="StoreFileAccessException"/> above; a lock
/// released before that check leaves SQLite's error, so retry before restoring from a backup. On Linux and macOS the store never
/// reads the file itself (closing its own handle would release the locks its connections hold), so there a disk error
/// on an encrypted store is reported as SQLite reports it until the bundle carries the upstream fix.</item>
/// <item>A <c>file:</c> URI data source is not read by the store: an encrypted store named by a URI reports a refused
/// read as SQLite does.</item>
/// </list>
/// </remarks>
public sealed partial class SqliteEventStore : IEventWriter, IAsyncEventWriter, IEventLog, IAsyncEventLog, IDisposable, IAsyncDisposable
{
    private readonly SqliteConnectionFactory _factory;
    private readonly SqliteConnection _writeConnection;

    // System.Threading.Lock per the house convention. Guards every use of _writeConnection: the
    // Microsoft.Data.Sqlite connection object is not thread-safe, so appends, maintenance mutations, and
    // (for an in-memory database) reads all serialize here. File-backed reads never touch it — they get own connections.
    private readonly Lock _writeGate = new();

    // True when reads must share the (gated) writer connection instead of going per-operation: for in-memory
    // databases (a second connection would be a different empty database) AND for Exclusive locking (the writer
    // holds the database lock for its lifetime, so a second connection cannot open — ADR-0028). See class remarks.
    private readonly bool _serializeReads;

    // Set once in Dispose (under the write gate) so use-after-dispose fails with the .NET-standard typed
    // ObjectDisposedException naming this store — never a raw vendor leak ("BeginTransaction can only be
    // called when the connection is open" on writes, or the actively-misleading "no such table: events" on
    // reads, where a post-dispose ClearPool makes a fresh connection open an empty, schema-less database).
    // Volatile because off-gate reads read it without the lock: an in-flight read registers itself in _activeReads
    // and then re-reads this flag, while Dispose writes the flag and then waits for _activeReads to drain. Volatile
    // write-then-read on both sides is the handshake that stops a read from starting after Dispose began draining.
    private volatile bool _disposed;

    // The number of off-gate reads (ExecuteRead on a per-operation connection) currently running. Dispose waits for
    // it to reach zero before it clears the pool and zeroes key material, so a read in progress can never observe a
    // zeroed chain or payload key. A walk that read with a zeroed chain key reported tampering on an intact log
    // (IsValid=false, "Chain hash mismatch"), with no exception. Reads that go through the write gate need no count:
    // Dispose already waits for the gate.
    private int _activeReads;

    // Set first in a close, under the write gate, before the replication pump's final flush (ADR-0043). The two append
    // gates and ExecuteWrite check it after acquiring the gate, so a write that wins the gate after the close began is
    // rejected (ObjectDisposedException) rather than committing past the flush, durable locally but never replicated.
    // Distinct from _disposed because the writer connection is still open during the pump's flush. A plain bool
    // guarded by the write gate, read only inside it.
    private bool _closing;

    // The head sequence read when the close began, or the read's failure (ADR-0030): what GetReplicationStatus reports
    // once the writer connection may be gone. Set in TryBeginClose, only on a replicating store; each pump capture after
    // that replaces its sequence with the capture's head (ReadCaptureHead). Written only under the write gate.
    private volatile HeadAtClose? _headAtClose;

    // Test-only seam, null in production: when set, it replaces the head read in TryBeginClose, so a test can make that
    // read fail.
    internal Func<SqliteConnection, long>? HeadReadAtCloseForTests { get; set; }

    // Test seams, null in production. BetweenHeadAndTailReadForTests runs in each pump capture between its head read and
    // its -wal tail read; AfterWalHeaderReadForTests runs inside that tail read, after the -wal header read and before
    // the frame reads.
    internal Action? BetweenHeadAndTailReadForTests { get; set; }

    internal Action? AfterWalHeaderReadForTests { get; set; }

    // The head the store holds since a close began: the sequence read then or by a later pump capture (null when the read
    // at close failed and no capture has run since), and the SqliteException the read at close threw, if it did.
    private sealed record HeadAtClose(long? Sequence, SqliteException? ReadFailure);

    /// <summary>
    /// The name under which the store fetches or mints its chain HMAC key from the <c>chainKeyProvider</c>
    /// (ADR-0017). A consumer that verifies the chain outside the store (for example with the <c>metatron</c>
    /// inspector's <c>--chain-key-env</c>) reads the key under this name. The value is permanent: changing it would
    /// orphan every existing chain key.
    /// </summary>
    public const string ChainKeyName = "metatron-chain";

    private readonly IClock _clock;
    private readonly IIdGenerator _ids;
    private readonly IPayloadCodec? _codec;
    private readonly int _compressionMinBytes;
    private readonly IEventNotifier? _notifier;

    // Whether this store may create keys or may only read existing ones (SqliteDatabaseOptions.NeverMintKeys,
    // ADR-0100). Applied at every key the store fetches: at open and at the lazy per-scope KEK paths.
    private readonly StoreKeyPolicy _keyPolicy;

    // The chain key (null = unkeyed SHA-256 chain).
    private readonly byte[]? _chainKey;

    // The default compressionMinBytes: the smallest UTF-8 payload, in bytes, worth handing to the codec. Smaller
    // payloads are stored verbatim, because a tiny payload is not worth compressing (ADR-0007).
    private const int DefaultCompressionMinBytes = 256;

    // The background durable-replication pump (ADR-0029), or null when no ReplicationSink is configured.
    private readonly WalReplicationPump? _replicationPump;

    /// <summary>
    /// Opens the writer connection via <paramref name="factory"/> and applies the event-log schema
    /// migrations. When a <paramref name="payloadCodec"/> is supplied, payloads of at least
    /// <paramref name="compressionMinBytes"/> UTF-8 bytes are transparently compressed at rest (ADR-0007);
    /// reads always return the original payload, so compression is invisible to fold/replay/serialization.
    /// Pass <see langword="null"/> to store verbatim. When a <paramref name="notifier"/> is supplied, it is
    /// signalled with the new head sequence after every durable append (ADR-0015). The tamper-evident
    /// chain (ADR-0017) is always on: keyed (HMAC-SHA256, key minted via
    /// <paramref name="chainKeyProvider"/> under the name <c>metatron-chain</c>) when a provider is
    /// supplied — the recommended posture — otherwise unkeyed SHA-256 (see
    /// <see cref="Metatron.Security.ChainHash"/> for the honest threat-model difference). When a
    /// <paramref name="payloadKeyProvider"/> is supplied, crypto-shredding (ADR-0018) turns ON: every
    /// payload is AES-GCM-encrypted under a per-stream data key (wrapped by the provider's
    /// <c>metatron-payload-master</c> key), so destroying a stream's key via
    /// <c>Maintenance.ShredStreamKey</c> forgets that stream's payloads forever without touching the
    /// append-only log or the chain.
    /// </summary>
    /// <param name="factory">Opens this store's connections; its options decide the file, the encryption, the
    /// journaling and durability pragmas, and whether durable replication runs.</param>
    /// <param name="clock">Stamps each appended event's <see cref="EventEnvelope.OccurredAt"/>.</param>
    /// <param name="ids">Stamps each appended event's <see cref="EventEnvelope.Id"/>.</param>
    /// <param name="payloadCodec">Compresses payloads at rest, or <see langword="null"/> to store them verbatim. Its
    /// <see cref="IPayloadCodec.CodecId"/> must be <c>1</c> or at least <c>6</c>; the others are reserved.</param>
    /// <param name="compressionMinBytes">The smallest payload, in UTF-8 bytes, that is compressed; smaller payloads
    /// are stored verbatim. Defaults to 256 bytes. Ignored when <paramref name="payloadCodec"/> is null.</param>
    /// <param name="notifier">Signalled with the new head sequence after every durable append; required when the
    /// factory configures durable replication, because it drives the replication pump.</param>
    /// <param name="chainKeyProvider">Supplies the HMAC key of the tamper-evident chain, or <see langword="null"/> for
    /// the unkeyed SHA-256 chain.</param>
    /// <param name="payloadKeyProvider">Supplies the master key that turns on per-stream payload encryption and
    /// crypto-shredding, or <see langword="null"/> to store payloads unencrypted inside the (optionally encrypted)
    /// database file.</param>
    /// <exception cref="ArgumentNullException"><paramref name="factory"/>, <paramref name="clock"/> or
    /// <paramref name="ids"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="compressionMinBytes"/> is negative.</exception>
    /// <exception cref="ArgumentException"><paramref name="payloadCodec"/> claims a reserved
    /// <see cref="IPayloadCodec.CodecId"/> (0, 2, 3, 4 or 5).</exception>
    /// <exception cref="StoreOpenException">The database could not be opened (a wrong password, a file that is not a
    /// Metatron database, a path that is missing or inaccessible, a file the operating system refused to read, for
    /// example because another process has locked it, or, for <see cref="SqliteDatabaseOptions.ReadOnly"/>, a log that
    /// needs crash recovery first); <see cref="StoreOpenException.Failure"/> says which.</exception>
    /// <exception cref="StoreSchemaVersionException">The log's schema is newer than the one this release reads; the
    /// store stopped when it found that version, and wrote no event. Or a
    /// <see cref="SqliteDatabaseOptions.ReadOnly"/> store found a log whose schema is older (ADR-0101).</exception>
    /// <exception cref="StoreKeyMissingException">A key the log needs does not exist and the store may not create one
    /// (<see cref="SqliteDatabaseOptions.NeverMintKeys"/> or <see cref="SqliteDatabaseOptions.ReadOnly"/>).</exception>
    /// <exception cref="InvalidOperationException">A password was configured but encryption did not engage; or
    /// durable replication is configured on an in-memory database or without a
    /// <paramref name="notifier"/>.</exception>
    public SqliteEventStore(
        SqliteConnectionFactory factory,
        IClock clock,
        IIdGenerator ids,
        IPayloadCodec? payloadCodec = null,
        int compressionMinBytes = DefaultCompressionMinBytes,
        IEventNotifier? notifier = null,
        IKeyProvider? chainKeyProvider = null,
        IKeyProvider? payloadKeyProvider = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentOutOfRangeException.ThrowIfNegative(compressionMinBytes);

        _clock = clock;
        _ids = ids;
        // Reject a consumer codec claiming a marker the store writes itself (PayloadCodecMarker.IsReservedForStore: the
        // stored-verbatim marker and the store's own encrypted framings). A custom IPayloadCodec with one of those would
        // stamp a permanently-ambiguous on-disk marker that the read path decodes as the wrong framing (an
        // encrypted-payload read of unencrypted bytes, or vice versa). A published marker is a forever compatibility
        // contract, so refuse it up front. The compression slot and the custom range stay open to a consumer. The
        // key-scoped framings (ADR-0103) need no check: a CodecId is a byte, and they are above byte.MaxValue.
        if (payloadCodec is not null && PayloadCodecMarker.IsReservedForStore(payloadCodec.CodecId))
            throw new ArgumentException(
                $"IPayloadCodec.CodecId {payloadCodec.CodecId} is reserved by Metatron (0 = stored-verbatim; 2-5 = the " +
                "encrypted payload framings) and would write an ambiguous, unreadable on-disk marker. Use CodecId 1 (the " +
                "compression slot) or a value >= 6 for a custom codec.", nameof(payloadCodec));
        _codec = payloadCodec;
        _compressionMinBytes = compressionMinBytes;
        _notifier = notifier;
        _factory = factory;
        // Bounded LRU for unwrapped per-scope data keys (ADR-0067); capacity is the consumer-tunable
        // SqliteDatabaseOptions.DataKeyCacheCapacity, surfaced through the factory.
        _dataKeys = new DataKeyCache(factory.DataKeyCacheCapacity);
        _serializeReads = SqliteConnectionFactory.IsInMemory(factory.DataSource) || factory.RequiresSingleConnection;
        DataSource = factory.DataSource;
        _keyPolicy = factory.NeverMintKeys ? StoreKeyPolicy.ExistingOnly(factory.DataSource) : StoreKeyPolicy.MintOnFirstUse;
        // Refused before the file is opened, so a provider that cannot look up a key fails loud here and never gets a
        // chance to mint: not at this open, and not at a later read that reaches a key it cannot look up (ADR-0100). A
        // no-op unless NeverMintKeys is set.
        _keyPolicy.RequireLookup(chainKeyProvider, nameof(chainKeyProvider));
        _keyPolicy.RequireLookup(payloadKeyProvider, nameof(payloadKeyProvider));
        // A raw-key factory counts its stores and zeroes its key when the last one goes (ADR-0102), so a failed open must
        // release the hold it took; a failure inside factory.Open would otherwise leave the key alive with no owner.
        factory.RetainRawKey();
        // The schema version the factory read at open, before the journal-mode pragma, once RequireKnownSchemaVersion
        // and RequireEventsTable accepted it. Each open sets it, so after a re-open it is the version of the store as that
        // open found it, which another opener may already have migrated.
        var versionAtOpen = 0;
        void CheckVersionAtOpen(SqliteConnection connection, int found)
        {
            RequireKnownSchemaVersion(found);
            RequireEventsTable(connection, found);
            versionAtOpen = found;
        }

        void MigrateWriter() =>
            SqliteMigrator.Migrate(_writeConnection, Migrations, RequireKnownSchemaVersion, SeedHeadAnchorForMigration, batchFreshSchema: true);

        // One re-open for another opener's salt (ADR-0136), shared by the factory's open and the migrations below.
        var mayReopen = true;
        try
        {
            _writeConnection = factory.Open(CheckVersionAtOpen, ref mayReopen);
        }
        catch
        {
            factory.ReleaseRawKey();
            throw;
        }

        // Everything after the open can throw (migrations, the encryption-engaged guard, key minting, anchor
        // adoption, replication validation); on any of those the constructor never completes, so dispose the
        // just-opened writer connection rather than leak its open file handle, then rethrow unchanged.
        try
        {
            // Clone the provider's key into a store-owned array (ADR-0038): the store zeroes its key material on
            // Dispose, and it must never wipe the array the IKeyProvider owns and may legitimately hand to
            // another store (e.g. the in-memory provider returns its cached array by reference). Cloning makes
            // the store the sole owner of the copy it later zeros — the provider's array is untouched. The
            // unwrapped per-stream data keys in _dataKeys are already store-minted (fresh CSPRNG or a fresh array
            // from PayloadCrypto.Decrypt), so they are owned by the store and safe to zero directly.
            // Fetched before Migrate (fetching a key never touches the DB) so the migration #8 head-anchor seed below
            // knows, inside the same transaction as the CREATE TABLE, whether this store holds a chain key. Under
            // NeverMintKeys a key that does not exist throws here (ADR-0100), before any migration or adoption, and
            // the catch below releases the connection this open took.
            _chainKey = chainKeyProvider is null ? null : _keyPolicy.Acquire(chainKeyProvider, ChainKeyName, ChainHash.Length);
            _payloadMasterKey = payloadKeyProvider is null ? null : _keyPolicy.Acquire(payloadKeyProvider, PayloadMasterKeyName, PayloadCrypto.KeyLength);
            // Retain the provider itself (not just the cloned master key) so per-scope KEKs can be minted,
            // fetched, and revoked on demand (ADR-0061). A provider that can revoke right now (CanRevoke) is
            // the emergent selector for propagating erasure — new scopes are then KEK-double-wrapped; with a
            // non-revocable provider _revocableKeyProvider stays null and scopes are local-shred only.
            _payloadKeyProvider = payloadKeyProvider;
            _revocableKeyProvider = payloadKeyProvider as IRevocableKeyProvider is { CanRevoke: true } revocable ? revocable : null;

            // Migration #8 seeds the head anchor inside its own transaction (SeedHeadAnchorForMigration). A brand-new log
            // applies every migration in one transaction (ADR-0102): one commit instead of one per migration. A read-only
            // store writes nothing here (ADR-0101).
            if (!factory.ReadOnly)
            {
                try
                {
                    MigrateWriter();
                }
                catch (SqliteException failure) when (mayReopen && factory.MayHoldAnotherCreatorsSalt(failure))
                {
                    // In a rollback journal mode the open reads and writes no page of an empty file, so this connection
                    // can be keyed with its own salt while another opener creates the store. The re-open reads that
                    // opener's salt; the pool is cleared so it is not handed this connection back. A read Windows
                    // refuses also ends as SQLITE_NOTADB, so the file is checked first, after the handle is released: a
                    // locked file is reported as locked and not opened again.
                    mayReopen = false;
                    _writeConnection.Dispose();
                    _factory.ClearPool();
                    if (FileAccessFailure.ForOpen(failure, DataSource) is { } refused)
                        throw refused;
                    _writeConnection = factory.Open(CheckVersionAtOpen, ref mayReopen);
                    MigrateWriter();
                }
            }

            // An open connection's DataSource is SQLite's own name for the file it opened (sqlite3_db_filename), the name
            // it gives the -wal and -shm. For a database with no file SQLite reports an empty name or none, and for none
            // the client returns the connection string's in-memory data source instead.
            var openedFile = _writeConnection.DataSource;
            DatabaseFile = string.IsNullOrEmpty(openedFile) || SqliteConnectionFactory.IsInMemory(openedFile) ? null : openedFile;

            // Fail-closed proof that encryption actually engaged (ADR-0035): migrations have now materialized page 1,
            // so if a Password was configured yet the file's on-disk header is the cleartext SQLite magic, the loaded
            // provider silently ignored the key (a non-mc bundle) and is writing plaintext — refuse rather than let
            // plaintext masquerade as encrypted. No-op when no Password / for an in-memory database.
            _factory.VerifyEncryptionEngagedOrThrow();
            // The fallback for a non-empty log with no anchor row (AdoptHeadAnchorIfMissing, SeedHeadAnchorForMigration):
            // head-anchor adoption must know whether migration #8 ran on this open, which the version at open tells.
            if (!factory.ReadOnly)
                AdoptHeadAnchorIfMissing(anchorMigrationJustApplied: versionAtOpen < AnchorMigrationUserVersion);
            Maintenance = new SqliteMaintenance(this);

            if (_factory.ReplicationSink is { } replicationSink)
            {
                // Durable replication (ADR-0029) ships physical -wal frames, so it needs a file-backed WAL database
                // (the factory already enforced JournalMode = Wal) and a notifier as the pump's trigger. Fail loud
                // rather than silently never replicating.
                if (DatabaseFile is null)
                    throw new InvalidOperationException(
                        "Durable replication requires a file-backed database; it cannot replicate an in-memory (:memory:) store.");
                // Drive the pump from the IEventNotifier port (ADR-0068), not the concrete EventNotifier — a
                // consumer's own notifier whose Subscribe honors the contract is now substitutable. Only a missing
                // notifier is fatal: the pump's wake-up is its Subscribe trigger, so replication cannot run without
                // one. (Teardown-time Quiesce, ADR-0049, stays an optional concrete capability — see Dispose.)
                if (_notifier is null)
                    throw new InvalidOperationException(
                        "Durable replication (SqliteDatabaseOptions.ReplicationSink) requires an IEventNotifier on the " +
                        "store: its Subscribe drives the pump. Pass a notifier (e.g. new EventNotifier(...)) as the " +
                        "store's notifier.");
                _replicationPump = new WalReplicationPump(this, replicationSink, _factory.ReplicationCheckpointThresholdBytes, _notifier);
            }
        }
        catch (SqliteException ex) when (FileAccessFailure.MayBeRefusedAccess(ex))
        {
            // A refused read or write of the file while the store opens (the migrations read and write it) is an open
            // failure: report it like one the factory reports (ADR-0096), after releasing the handle, since the check
            // reads the file. A file that reads cleanly keeps SQLite's own error.
            _writeConnection.Dispose();
            _factory.ClearPool();
            _factory.ReleaseRawKey();
            if (FileAccessFailure.ForOpen(ex, DataSource) is { } refused)
                throw refused;
            throw;
        }
        catch
        {
            _writeConnection.Dispose();
            _factory.ClearPool();
            _factory.ReleaseRawKey();
            throw;
        }
    }

    /// <summary>
    /// The guarded maintenance "door" (ADR-0007): payload rewrite (compaction), truncation (scavenge),
    /// cold-archive export, size introspection, and space reclaim. Deliberately separate from the everyday
    /// append/read surface so the rare, powerful operations cannot be reached by accident.
    /// </summary>
    public ICompactionMaintenance Maintenance { get; }

    // The data source as the caller spelled it: a path, a `file:` URI or an in-memory form.
    internal string DataSource { get; }

    // The database file SQLite opened for this store, as SQLite names it; null when the database has no file.
    internal string? DatabaseFile { get; }
}
