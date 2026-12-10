using Metatron;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

/// <summary>
/// Configuration for opening a Metatron SQLite database (Metatron ADR-0001).
/// </summary>
public sealed class SqliteDatabaseOptions
{
    /// <summary>The database file path (or <c>:memory:</c>).</summary>
    public required string DataSource { get; init; }

    /// <summary>
    /// The encryption passphrase. When set, it is supplied via the <c>Password</c> connection keyword so the
    /// bundle encrypts the file at rest. <c>null</c>/empty opens an unencrypted database
    /// (refused for a file-backed store unless <see cref="AllowUnencryptedAtRest"/> is set — ADR-0035).
    /// </summary>
    public string? Password { get; init; }

    /// <summary>
    /// The file's encryption key as a raw 256-bit value, used directly as the ChaCha20 cipher key with no key derivation
    /// (Metatron ADR-0102). Use it only when the key is already uniformly random, for example 32 bytes from an
    /// <see cref="IKeyProvider"/>; a passphrase needs the derivation <see cref="Password"/> performs. It skips the PBKDF2
    /// cost of every connection open.
    /// <para>
    /// Must be exactly 32 bytes and cannot be combined with a non-empty <see cref="Password"/>: either is refused with an
    /// <see cref="ArgumentException"/> before any file is touched. The value is copied into the factory and passed to
    /// SQLite only through its native keying call, so it never reaches a connection string, a <c>PRAGMA</c> or a trace.
    /// The factory's copy is zeroed when the last store built on it closes or fails to open (ADR-0038), so that factory
    /// cannot open again: build a new one. A factory used directly, without a store, is zeroed by
    /// <see cref="SqliteConnectionFactory.ZeroRawKey"/>. This array stays the caller's to zero.
    /// </para>
    /// <para>
    /// A raw-key store never uses connection pooling, whatever <see cref="Pooling"/> says: the pool is keyed on the
    /// connection string, which never holds this key, so a pooled connection would serve another raw key's caller.
    /// A log created with a <see cref="Password"/> does not open with a raw key: migrate it first with
    /// <see cref="SqliteEventStore.MigrateToRawKeyAsync"/>.
    /// </para>
    /// </summary>
    public ReadOnlyMemory<byte>? RawKey { get; init; }

    /// <summary>
    /// Explicit opt-in to a plaintext file-backed ledger (ADR-0035). Metatron is headlined "encrypted at rest",
    /// so opening a real file (a <see cref="DataSource"/> path, not <c>:memory:</c>) with no <see cref="Password"/>
    /// or <see cref="RawKey"/>
    /// and this left <c>false</c> (the default) fails closed at construction rather than silently writing every
    /// event in the clear. Set it to <c>true</c> to acknowledge you want an unencrypted file on disk — appropriate
    /// only for non-sensitive, rebuildable, or throwaway data; anyone with read access to the file then sees every
    /// payload. An <c>:memory:</c> store is exempt (it never persists, so there is nothing at rest to expose).
    /// </summary>
    public bool AllowUnencryptedAtRest { get; init; }

    /// <summary>Whether to use Microsoft.Data.Sqlite connection pooling. Tests disable it to unlock temp files.</summary>
    public bool Pooling { get; init; } = true;

    /// <summary>
    /// The <c>PRAGMA synchronous</c> durability level applied to every opened connection. The audit-trail
    /// default is <see cref="SqliteSynchronous.Full"/>: an acknowledged <c>Append</c> is fsynced to the WAL
    /// before it returns, so it survives an OS crash or power loss. Metatron sets this explicitly rather than
    /// inheriting the native bundle's compile-time default (which varies by build/OS), so durability is
    /// pinned. Lower it to <see cref="SqliteSynchronous.Normal"/> only when you can tolerate losing the most
    /// recent commits on power loss in exchange for throughput (e.g. a rebuildable cache, not a system of record).
    /// </summary>
    public SqliteSynchronous Synchronous { get; init; } = SqliteSynchronous.Full;

    /// <summary>
    /// Whether to force a true physical flush at the durable <c>synchronous</c> levels via <c>PRAGMA
    /// fullfsync</c> (default <c>true</c>). This matters only on macOS: a plain <c>fsync()</c> there returns
    /// once data reaches the drive's write cache, not the platter — so without it an acknowledged <c>Append</c>
    /// at <see cref="SqliteSynchronous.Full"/> is not truly power-loss-durable on a Mac. It maps to Apple's
    /// <c>F_FULLFSYNC</c> — a no-op on Linux/Windows, whose <c>fsync</c> is already a real flush — and only
    /// bites at the fsyncing levels (<see cref="SqliteSynchronous.Full"/>/<see cref="SqliteSynchronous.Extra"/>).
    /// Turn it off only to trade macOS power-loss durability for append throughput on a rebuildable store.
    /// </summary>
    public bool FullFsync { get; init; } = true;

    /// <summary>
    /// The <c>PRAGMA journal_mode</c> applied to every opened connection (default <see cref="SqliteJournalMode.Wal"/>).
    /// WAL is correct on a local disk; change it only where WAL is unsafe or unavailable — most importantly a
    /// network filesystem (see <see cref="AllowWalOnNetworkFilesystem"/>), where the recommended profile is a single
    /// long-lived writer with <see cref="LockingMode"/> = <see cref="SqliteLockingMode.Exclusive"/> and
    /// <see cref="SqliteJournalMode.Truncate"/>.
    /// </summary>
    public SqliteJournalMode JournalMode { get; init; } = SqliteJournalMode.Wal;

    /// <summary>
    /// The <c>PRAGMA locking_mode</c> applied to every opened connection (default <see cref="SqliteLockingMode.Normal"/>).
    /// See <see cref="SqliteLockingMode"/>; <see cref="SqliteLockingMode.Exclusive"/> suits a single long-lived
    /// writer on a network share.
    /// </summary>
    public SqliteLockingMode LockingMode { get; init; } = SqliteLockingMode.Normal;

    /// <summary>
    /// Optional <c>PRAGMA mmap_size</c> (bytes of the database to memory-map) applied to every opened connection.
    /// <c>null</c> (the default) leaves SQLite's own default in place; <c>0</c> disables memory-mapping; a positive
    /// value caps the mapped region. Memory-mapping can speed up read-heavy workloads; it has no benefit on a
    /// network filesystem and is best left unset there.
    /// </summary>
    public long? MmapSize { get; init; }

    /// <summary>
    /// The <c>PRAGMA busy_timeout</c> (milliseconds) applied to every opened connection — how long SQLite's native
    /// busy handler waits for a held lock before giving up under cross-process / cross-connection contention
    /// (default 30000 = 30 s, matching Microsoft.Data.Sqlite's own command-timeout retry budget, so the behavior
    /// is pinned explicitly rather than left to the driver's implicit retry). Lower it for an interactive consumer
    /// that prefers to fail fast under contention. Note that <c>0</c> only disables SQLite's native busy wait;
    /// Microsoft.Data.Sqlite also retries a busy command in managed code up to the connection's command timeout
    /// (30 s by default), so the effective total wait under contention is bounded by that, not by this alone.
    /// A terminal contention failure (the lock stays held past this budget) is translated to a typed,
    /// retryable <see cref="StoreBusyException"/> with an actionable message — distinct from a corruption
    /// error — rather than leaking SQLite's raw "database is locked" error (the elegant-error contract,
    /// ADR-0062). Must be non-negative.
    /// </summary>
    public int BusyTimeoutMs { get; init; } = DefaultBusyTimeoutMs;

    // The default contention budget for opening this database, in milliseconds (see BusyTimeoutMs). Also the budget
    // the offline re-key's own connections use, since they open the same database files.
    internal const int DefaultBusyTimeoutMs = 30000;

    /// <summary>
    /// When <c>false</c> (the default), opening with <see cref="JournalMode"/> = <see cref="SqliteJournalMode.Wal"/>
    /// on a path detected to be on a network filesystem (SMB/CIFS/NFS) is refused with a typed, actionable error —
    /// SQLite's WAL is unsafe there and can silently corrupt the log. Set <c>true</c> to opt out of the refusal and
    /// proceed anyway (a hard warning is emitted via <see cref="LogSink"/> if one is set). Prefer switching to
    /// <see cref="SqliteJournalMode.Truncate"/> + <see cref="SqliteLockingMode.Exclusive"/> over opting out.
    /// Detection is best-effort (managed <c>DriveInfo</c>) and fails open, so it never blocks a local store.
    /// </summary>
    public bool AllowWalOnNetworkFilesystem { get; init; }

    /// <summary>
    /// When <c>false</c> (the default), an indeterminate network-filesystem probe — one that errored, so the
    /// filesystem could be neither confirmed nor denied (an exotic / locked mount where <c>DriveInfo</c> throws,
    /// a path under no recognizable mount) — is treated as local and WAL is allowed (fail-open: a detection
    /// hiccup never blocks a local store). Set <c>true</c> to fail closed on that uncertainty instead: opening
    /// with <see cref="JournalMode"/> = <see cref="SqliteJournalMode.Wal"/> on an unprobeable path is refused
    /// with a typed, actionable error (Metatron ADR-0045), unless <see cref="AllowWalOnNetworkFilesystem"/> also
    /// opts out. Use this on infrastructure where a path could plausibly be a network mount the managed probe
    /// can't classify (containers, exotic FUSE mounts) and a silently-corrupting WAL is unacceptable. A confirmed
    /// network filesystem is refused regardless of this flag; this only governs the uncertain case.
    /// </summary>
    public bool FailClosedOnNetworkProbeError { get; init; }

    /// <summary>
    /// The maximum number of unwrapped per-stream data keys held in memory (Metatron ADR-0067) — the bound on
    /// the LRU cache that keeps the crypto-shredding read path from unwrapping a key per row. A store touching
    /// more than this many distinct scopes (stream ids) evicts the least-recently-used key, zeroing its bytes
    /// (ADR-0038 hygiene), so a high-cardinality store stays memory-bounded instead of accumulating keys until
    /// it runs out of memory. Default 1024 (the unwrapped keys are ~32 bytes each, so the ceiling is tens of
    /// KB of key material); raise it for a larger hot working set of concurrent streams, lower it to cap memory
    /// harder. Ignored unless payload encryption (a <c>payloadKeyProvider</c>) is configured. Must be positive.
    /// </summary>
    public int DataKeyCacheCapacity { get; init; } = 1024;

    /// <summary>
    /// Optional diagnostic sink (Metatron's <see cref="ILogSink"/> port) for substrate-level warnings — currently
    /// the hard-warn emitted when <see cref="AllowWalOnNetworkFilesystem"/> opts out of the network-filesystem WAL
    /// guard. Never used for domain events; purely diagnostic. <c>null</c> silences these warnings.
    /// </summary>
    public ILogSink? LogSink { get; init; }

    /// <summary>
    /// Optional durable physical replication target (Metatron ADR-0029). When set, the store opens with
    /// <c>wal_autocheckpoint=0</c> and runs a background pump that ships the encrypted WAL bytes to this sink,
    /// so the ledger survives a wiped local disk; restore with <see cref="SqliteEventStore.RestoreFromArchiveAsync"/>.
    /// Requires <see cref="JournalMode"/> = <see cref="SqliteJournalMode.Wal"/>, a file-backed
    /// <see cref="DataSource"/> (not <c>:memory:</c>) given as a plain path, not a SQLite <c>file:</c> URI, and an
    /// <c>IEventNotifier</c> on the store (the pump's trigger). <c>null</c> (the default) disables replication. Local
    /// appends stay synchronously durable; replication is asynchronous, so the durable copy may lag the local store by
    /// the unshipped tail.
    /// </summary>
    public IDurableReplicationSink? ReplicationSink { get; init; }

    /// <summary>
    /// The shipped-WAL size (in bytes) at which the replication pump checkpoints and rotates to a new generation
    /// (default 4 MiB). Larger means fewer, bigger base snapshots and less frequent checkpointing; smaller keeps
    /// the WAL tighter with quicker generations. Ignored when <see cref="ReplicationSink"/> is <c>null</c>.
    /// </summary>
    public long ReplicationCheckpointThresholdBytes { get; init; } = 4L * 1024 * 1024;

    /// <summary>
    /// When <see langword="true"/>, a <see cref="SqliteEventStore"/> opened with these options never creates a key
    /// (Metatron ADR-0100). Every key the open and every later read or write needs (the chain key, the payload master
    /// key, each per-scope key-encryption key) must already exist, and is fetched with
    /// <see cref="IKeyLookup.TryGetKey"/>. A key that does not exist throws a <see cref="StoreKeyMissingException"/> naming
    /// it and the store, with nothing created. For a reader of another machine's or another user's log, so that opening it
    /// cannot leave a junk key behind.
    /// <para>
    /// A key provider that cannot look up a key (not an <see cref="IKeyLookup"/>, or <see cref="IKeyLookup.CanLookUp"/> is
    /// false) is refused at open with an <see cref="InvalidOperationException"/>, never silently downgraded to minting. The
    /// option does not cover <see cref="Password"/>: the database key is derived by the consumer before the store is
    /// built, so a store option cannot stop that mint. Use <see cref="SqliteDatabaseKey.GetExistingPassword"/> to derive it
    /// from an existing key instead. An offline re-key is not affected; it mints the new keys it was asked for.
    /// </para>
    /// </summary>
    public bool NeverMintKeys { get; init; }

    /// <summary>
    /// Opens the store to read an existing log and change nothing (Metatron ADR-0101). Every connection is opened read-only
    /// (<c>SQLITE_OPEN_READONLY</c>), schema migrations and head-anchor adoption are skipped, checkpoints are off, a path
    /// that does not exist fails instead of being created, and <see cref="NeverMintKeys"/> is implied.
    /// <para>
    /// Every write throws <see cref="StoreReadOnlyException"/>: appends, the <see cref="SqliteEventStore.Maintenance"/> door
    /// (<c>ArchiveSegment</c> included, because it writes a file), snapshot and checkpoint writes,
    /// <see cref="SqliteTransactionalProjectionPump"/>, and <see cref="SqliteEventStore.RekeyAsync"/> and
    /// <see cref="SqliteEventStore.RestoreFromArchiveAsync"/> when these options are passed to them. A log whose schema
    /// is not exactly the one this release reads throws <see cref="StoreSchemaVersionException"/> and is not upgraded.
    /// </para>
    /// <para>
    /// What SQLite still does to the files, MEASURED on Windows against the pinned stack: on a write-ahead-log store it
    /// updates the <c>-shm</c> index, and when no <c>-wal</c> exists it creates an empty <c>-wal</c> and a <c>-shm</c> and
    /// leaves them. The database file and the bytes of an existing <c>-wal</c> are not changed. When the <c>-wal</c>
    /// or <c>-shm</c> is absent and the directory cannot be written, the open fails with a
    /// <see cref="StoreOpenException"/> (<see cref="StoreOpenFailure.CannotOpen"/>).
    /// </para>
    /// <para>
    /// Cannot be combined with an in-memory database, <see cref="SqliteLockingMode.Exclusive"/> or a
    /// <see cref="ReplicationSink"/>. <see cref="JournalMode"/>, <see cref="Synchronous"/> and <see cref="FullFsync"/> are
    /// ignored, because the connection reads the mode the file already has. The network-filesystem guard still applies,
    /// so a rollback-journal log on a network share needs <see cref="JournalMode"/> set to its real mode, or
    /// <see cref="AllowWalOnNetworkFilesystem"/>. <see cref="Password"/> is derived by the consumer, so use
    /// <see cref="SqliteDatabaseKey.GetExistingPassword"/> to avoid minting it.
    /// </para>
    /// </summary>
    public bool ReadOnly { get; init; }

    /// <summary>
    /// Test-only seam (ADR-0028, tri-state per ADR-0045): overrides network-filesystem detection for the
    /// WAL guard so its refuse / warn / fail-closed-on-uncertain / proceed branches are exercised
    /// deterministically and cross-platform without a real network mount. Returns
    /// <see cref="NetworkProbeResult.Network"/>, <see cref="NetworkProbeResult.Local"/>, or
    /// <see cref="NetworkProbeResult.Indeterminate"/>. <c>null</c> in production; <c>internal</c>, so it is not
    /// part of the public API surface.
    /// </summary>
    internal Func<string, NetworkProbeResult>? NetworkProbeForTests { get; init; }

    /// <summary>
    /// Test-only seam: invoked inside migration #8's transaction, after the <c>chain_head</c> table is created and
    /// before a non-empty log's first head-anchor row is seeded, so a test can throw there to prove the create and the
    /// seed are crash-atomic (the rule is at <c>SqliteEventStore.SeedHeadAnchorForMigration</c>). <c>null</c> in
    /// production; <c>internal</c>, so it is not part of the public API surface. Mirrors <see cref="NetworkProbeForTests"/>.
    /// </summary>
    internal Action? HeadAnchorSeedCrashForTests { get; init; }

    /// <summary>
    /// Test-only seam: invoked by the event store with the schema version it read each time that version passes its
    /// check: the factory's read at open, the migrator's unlocked read, then each read under the migrator's write lock.
    /// A test raises the version from another connection here to prove the check under the lock refuses it. <c>null</c>
    /// in production; <c>internal</c>, so it is not part of the public API surface. Mirrors
    /// <see cref="HeadAnchorSeedCrashForTests"/>.
    /// </summary>
    internal Action<int>? SchemaVersionCheckedForTests { get; init; }

    /// <summary>
    /// Test-only seam: when these options are a re-key's <see cref="SqliteRekeyRequest.Target"/>, called with each step
    /// of <c>SqliteLedgerRekey.RekeyStep</c> the re-key reaches, so a test can change a link or throw at that step.
    /// <c>null</c> in production; <c>internal</c>, so it is not part of the public API surface.
    /// </summary>
    internal Action<string>? RekeyStepForTests { get; init; }

    /// <summary>
    /// Test-only seam: when these options are a re-key's <see cref="SqliteRekeyRequest.Target"/>, read in place of
    /// <c>FileIdentity.Read</c> for every file identity the re-key compares (its in-place decision and its check for
    /// writes in a sidecar the source does not read), so a test can stand in for a file system that reports no identity.
    /// <c>null</c> in production; <c>internal</c>, so it is not part of the public API surface.
    /// </summary>
    internal Func<string, FileEntry>? FileIdentityForTests { get; init; }

    /// <summary>
    /// Test-only seam: when these options are given to <see cref="SqliteEventStore.RestoreFromArchiveAsync"/>, called with
    /// each step of <c>ReplicaRestore.RestoreStep</c> the restore reaches, so a test can throw at that step to stand in for
    /// a process that dies there. <c>null</c> in production; <c>internal</c>, so it is not part of the public API surface.
    /// </summary>
    internal Action<string>? RestoreStepForTests { get; init; }

    /// <summary>
    /// The extension-load hook (Metatron ADR-0001): invoked on every connection the factory opens, after the
    /// configured pragmas are applied, whatever the journal mode and whether or not the database is keyed — pooled
    /// re-opens included, so it must be idempotent per connection. A consumer uses it to <c>EnableExtensions</c> +
    /// <c>LoadExtension</c> any SQLite extension it needs, or to run any other per-connection setup. The extension
    /// itself is not Metatron's concern. A store without a <see cref="Password"/> or <see cref="RawKey"/> opens its connections through
    /// SQLite's own file layer, which has no encryption (ADR-0096): on such a connection <c>PRAGMA key</c> fails, and a
    /// database the hook <c>ATTACH</c>es cannot be keyed unless its URI names SQLite3MultipleCiphers' layer
    /// (<c>vfs=multipleciphers-win32</c>, or <c>-unix</c>). The hook must not write to the database or checkpoint it: a
    /// write or checkpoint on a connection <see cref="SqliteEventStore.RestoreFromArchiveAsync"/> opens can make that
    /// restore's check of the replicated frames wrong.
    /// </summary>
    public Action<SqliteConnection>? OnConnectionOpened { get; init; }

    // These options for another file a job opens and later renames or deletes: every setting is carried over, so the file
    // opens exactly as the caller's own database would (the same key, cipher, journal mode, hook and seams), except
    // DataSource, and Pooling, which is off: a pooled connection would keep the file's handle after it is disposed, and on
    // Windows that handle blocks the rename (SQLite opens without FILE_SHARE_DELETE). A property added to this class is
    // added here too.
    internal SqliteDatabaseOptions ForWorkingFile(string dataSource) => new()
    {
        DataSource = dataSource,
        Password = Password,
        RawKey = RawKey,
        AllowUnencryptedAtRest = AllowUnencryptedAtRest,
        Pooling = false,
        Synchronous = Synchronous,
        FullFsync = FullFsync,
        JournalMode = JournalMode,
        LockingMode = LockingMode,
        MmapSize = MmapSize,
        BusyTimeoutMs = BusyTimeoutMs,
        AllowWalOnNetworkFilesystem = AllowWalOnNetworkFilesystem,
        FailClosedOnNetworkProbeError = FailClosedOnNetworkProbeError,
        DataKeyCacheCapacity = DataKeyCacheCapacity,
        LogSink = LogSink,
        ReplicationSink = ReplicationSink,
        ReplicationCheckpointThresholdBytes = ReplicationCheckpointThresholdBytes,
        NeverMintKeys = NeverMintKeys,
        ReadOnly = ReadOnly,
        NetworkProbeForTests = NetworkProbeForTests,
        HeadAnchorSeedCrashForTests = HeadAnchorSeedCrashForTests,
        SchemaVersionCheckedForTests = SchemaVersionCheckedForTests,
        RekeyStepForTests = RekeyStepForTests,
        FileIdentityForTests = FileIdentityForTests,
        RestoreStepForTests = RestoreStepForTests,
        OnConnectionOpened = OnConnectionOpened,
    };
}
