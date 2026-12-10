namespace Metatron.Sqlite;

// The offline operations on a whole database file: restore from a replication archive (ADR-0029, ADR-0053) and
// the faithful re-key (ADR-0075). Each public entry point forwards to its own pipeline type; BackupTo stays here
// because it copies through this store's writer connection under the write gate.
public sealed partial class SqliteEventStore
{
    /// <summary>
    /// Rebuilds the database at <paramref name="options"/>'s <c>DataSource</c> from the newest generation in its
    /// <see cref="SqliteDatabaseOptions.ReplicationSink"/> that has a base and is complete (Metatron ADR-0029): a
    /// generation whose staged copy's highest assigned sequence falls below the highest head a newer generation's manifest
    /// records, or, when it has no manifest, below the head the nearest older manifest records, is passed over. The
    /// restore stages the
    /// generation beside the target under a fresh name, checks it against the generation's manifest, folds its replicated
    /// WAL frames into that one file, and publishes it with one rename: the restored database carries no <c>-wal</c>.
    /// Returns <see langword="false"/> when the sink holds no generation with a base (nothing to restore: start fresh).
    /// <para>
    /// If it throws before that rename, the target's database file is as it was, or still absent if it was absent; when
    /// the target's file is not empty and its <c>-wal</c> or <c>-journal</c> holds writes, those writes are first folded
    /// into it, and the restore refuses if they cannot be. Beside an absent or empty database file, a <c>-wal</c> or
    /// <c>-journal</c> is deleted. If the folder sync after the rename throws, the restored file is in place but its
    /// entry may not survive a power loss. It replaces an existing database, so call it on a wiped or absent target.
    /// </para>
    /// <para>
    /// A restore killed before its cleanup runs can leave its staged copy beside the target:
    /// <c>{DataSource}.{8 characters}.{3 characters}.tmp</c>, and that name with <c>-wal</c> and <c>-shm</c>. The copy holds
    /// the archive's database under the same keys, so it still decrypts what a later shred erases from the live file, and a
    /// later restore picks a fresh name and leaves it. Delete it while no restore of this target runs.
    /// </para>
    /// <para>
    /// After it returns, open the store with the same options and key providers and call
    /// <see cref="VerifyIntegrity(long, long)"/>: a tampered committed row fails the chain there. An incomplete restore (a
    /// base whose WAL frames were lost) is physically consistent and would pass <see cref="VerifyIntegrity(long, long)"/>,
    /// so this method fails closed on it through the generation's completeness watermark (ADR-0053): when the sink
    /// recorded one and the staged copy falls short of its head or of the frames it records, it throws
    /// <see cref="IncompleteRestoreException"/> rather than coming up at an older state.
    /// </para>
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="InvalidOperationException">No <c>ReplicationSink</c> is set, or the data source is empty or an
    /// in-memory database; or the staged copy's frames could not be folded into one file because another connection was
    /// reading it; or the target's <c>-wal</c> or <c>-journal</c> holds writes that could not be folded into its file (the
    /// target is left holding them).</exception>
    /// <exception cref="ArgumentException">The data source is a SQLite <c>file:</c> URI: the restore writes the database's
    /// files by their plain path, so give that path. Nothing is written.</exception>
    /// <exception cref="StoreReadOnlyException"><paramref name="options"/> has <see cref="SqliteDatabaseOptions.ReadOnly"/> set; nothing is read or written.</exception>
    /// <exception cref="IncompleteRestoreException">The chosen generation's base is empty, or its staged copy falls short
    /// of the generation's recorded completeness watermark: a highest assigned sequence below its head, frames shorter
    /// than it records, or a frame SQLite could not apply before the frames' last commit (ADR-0053); or a manifest records
    /// a head that no generation with a base reaches.</exception>
    /// <exception cref="InvalidDataException">The generation's manifest is damaged: the sink could not read its two fields,
    /// or its recorded write-ahead log bytes are a figure no log of the base's page size can hold.</exception>
    /// <exception cref="StoreOpenException">The staged base does not open: a wrong key, options the store cannot open with,
    /// or a base shorter than one database page.</exception>
    /// <exception cref="Microsoft.Data.Sqlite.SqliteException">SQLite found the staged base damaged.</exception>
    /// <exception cref="IOException">A file step failed; after the rename, the folder sync.</exception>
    /// <exception cref="UnauthorizedAccessException">The target's folder does not let this process create or replace a
    /// file there.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled while the archive was
    /// read or staged; nothing was written to the target.</exception>
    public static Task<bool> RestoreFromArchiveAsync(SqliteDatabaseOptions options, CancellationToken cancellationToken = default)
        => ReplicaRestore.RestoreFromArchiveAsync(options, cancellationToken);

    /// <summary>
    /// Re-keys a ledger faithfully and identity-preservingly (Metatron ADR-0075): given the current key material to
    /// open and verify the source and the NEW key material to seal the target, it produces a re-keyed ledger that
    /// opens under the new keys, passes full <see cref="VerifyIntegrity(long, long)"/>, and <b>replays identically</b> — the same
    /// ordered events with the same id, sequence, timestamp, stream, correlation/causation, schema version and payload
    /// plaintext. Only the encryption changes: the whole-DB at-rest password (SQLite3MultipleCiphers <c>PRAGMA rekey</c>, keeping
    /// the pinned ChaCha20 cipher), the per-stream wrapped data keys (re-wrapped from the old payload master to the
    /// new — the data-key VALUES and thus every payload ciphertext byte are preserved), and the tamper-evident chain
    /// MACs (re-chained under the new chain key). <see cref="SqliteRekeyRequest.Target"/>'s <c>DataSource</c> may lead to
    /// the source's file for an in-place re-key (atomic swap), or name another file to write a new one.
    /// </summary>
    /// <remarks>
    /// <para>Fail-closed and build-then-swap. The source is verified first: a tampered or broken ledger (failed
    /// integrity check) aborts with <see cref="LedgerRekeyAbortedException"/> and produces NO target. The target is
    /// built in a sibling <c>.rekey.partial</c> file and is placed only after it re-verifies: a full integrity check, a
    /// full decode of every event under the new keys (which alone proves the re-wrap, since the integrity check hashes
    /// ciphertext), and an identity/replay equality check against the source. The partial is built beside the file the
    /// target leads to, and the swap renames it onto that file, so a symbolic link stays a link. On any failure before
    /// the swap the partial is discarded and the source is left intact. A wrong current password yields an actionable
    /// typed error, never a raw vendor "file is not a database".</para>
    /// <para>Idempotent (in-place): re-running a completed re-key — where the source no longer opens under the current
    /// keys but the file opens, verifies and decodes under the NEW keys — returns <see cref="SqliteRekeyResult.Performed"/>
    /// = <see langword="false"/> (a clean no-op). A no-op first syncs the target file's folder, so it makes durable a
    /// swap whose folder sync failed.</para>
    /// <para>Offline: the source must be quiesced. A source configured with a <c>ReplicationSink</c> is refused (re-key
    /// rebuilds the file; a running pump would ship frames for a file being replaced). A re-keyed file is a NEW
    /// replication generation — re-snapshot replication afterwards. Complexity is O(events) for the chain re-walk plus
    /// O(streams) for the key re-wrap, over a one-time physical copy of the database file.</para>
    /// </remarks>
    /// <param name="request">The current + new key material and the source/target options.</param>
    /// <param name="clock">Clock for the verify/re-chain stores (no wall-clock; ADR-0012).</param>
    /// <param name="ids">Id generator for the verify/re-chain stores.</param>
    /// <param name="cancellationToken">Cancels at stage boundaries.</param>
    /// <exception cref="ArgumentNullException"><paramref name="request"/>, its options, <paramref name="clock"/>, or
    /// <paramref name="ids"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="request"/>'s source or target options are missing, or either
    /// data source is a SQLite <c>file:</c> URI (re-key reaches the files by their plain path, so give that path).</exception>
    /// <exception cref="InvalidOperationException">A preflight refusal, such as an in-memory source/target, a data source
    /// that leads to no file, an unencrypted target without opt-in, a replication-configured source, a source or target
    /// that is the same file as one of the files the re-key deletes or creates beside the target (or whose file identity
    /// with one cannot be read), a distinct target that already exists and is not a completed re-key, or a non-empty
    /// <c>-wal</c> or <c>-journal</c> beside the ledger that the source open does not read (or whose file entry cannot
    /// be read); or a data source that led to another file just before the swap. Nothing is replaced.</exception>
    /// <exception cref="StoreOpenException">The target's real file is on a network filesystem; nothing is
    /// written.</exception>
    /// <exception cref="StoreReadOnlyException">The source or target options have <see cref="SqliteDatabaseOptions.ReadOnly"/> set; no key is asked for and no file is touched.</exception>
    /// <exception cref="LedgerRekeyAbortedException">The source could not be opened/verified, or the built
    /// target failed re-verification — fail-closed, source intact.</exception>
    /// <exception cref="IOException">The re-keyed ledger is in place, but the sync of its folder failed, so the swap is
    /// not proven to survive a power loss.</exception>
    public static Task<SqliteRekeyResult> RekeyAsync(
        SqliteRekeyRequest request, IClock clock, IIdGenerator ids, CancellationToken cancellationToken = default)
        => SqliteLedgerRekey.RekeyAsync(request, clock, ids, cancellationToken);

    /// <summary>
    /// Changes the key of an existing encrypted event store, in place, to the raw 256-bit <paramref name="rawKey"/> (Metatron
    /// ADR-0102). Use it once to move a passphrase-keyed log to <see cref="SqliteDatabaseOptions.RawKey"/>, and again to
    /// rotate a raw key (set <see cref="SqliteDatabaseOptions.RawKey"/> on <paramref name="source"/>). Only the file
    /// encryption changes: no row, chain hash, wrapped key or idempotency key is rewritten, so the chain and a replay are
    /// byte-identical before and after, and no payload or chain key provider is needed.
    /// </summary>
    /// <remarks>
    /// <para>The migration runs under SQLite's exclusive lock on the file, so another writer's commit is never lost: one
    /// that arrives first is included, and one that arrives later fails to open the re-keyed file. If another connection
    /// holds the log, this fails with <see cref="StoreBusyException"/> within the source's
    /// <see cref="SqliteDatabaseOptions.BusyTimeoutMs"/> (plus up to a second of driver retry) and changes nothing. Every step is crash-safe: an interrupted
    /// migration leaves a complete log that opens under exactly one of the two keys, and SQLite's rollback journal, or a
    /// re-run of this method, completes or undoes it. A re-run on a finished migration returns
    /// <see cref="SqliteRekeyResult.Performed"/> = <see langword="false"/>. So does a re-run with the same arguments on a
    /// store that an interrupted migration under Metatron 0.53.0 to 0.54.1 left under neither key: it proves the store
    /// under the new key on a copy, then removes the leftover rollback journal (ADR-0104).</para>
    /// <para>Close every store on the log first, including this process's other stores and any replication sink, and
    /// keep a backup: after this returns the old key no longer opens the file, and a log that only opens under a key you
    /// have lost cannot be read by anyone.</para>
    /// </remarks>
    /// <param name="source">How to open the log today: its data source and its current <see cref="SqliteDatabaseOptions.Password"/>
    /// (or <see cref="SqliteDatabaseOptions.RawKey"/>). Its other settings are not used, except <see cref="SqliteDatabaseOptions.BusyTimeoutMs"/>,
    /// the longest this waits for exclusive access.</param>
    /// <param name="rawKey">The new 256-bit key, exactly 32 bytes. Copied and zeroed by this call; it stays the caller's.</param>
    /// <param name="cancellationToken">Cancels before the re-encryption starts; once it starts it cannot be cancelled.</param>
    /// <returns>The result: <see cref="SqliteRekeyResult.Performed"/> with the head and event count, which the
    /// migration does not change. <see cref="SqliteRekeyResult.StreamKeysRewrapped"/> is always 0.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="rawKey"/> is not exactly 32 bytes, <paramref name="source"/> carries both
    /// a Password and a RawKey, or its data source is a SQLite <c>file:</c> URI. Nothing is touched.</exception>
    /// <exception cref="InvalidOperationException">The file does not exist or its path does not resolve to a file, the source
    /// is in memory or has no current key, a <see cref="SqliteDatabaseOptions.ReplicationSink"/> is configured, or a non-empty
    /// <c>-wal</c> or <c>-journal</c> named after the real file holds writes this open does not read (or its file entry
    /// cannot be read). Nothing is touched.</exception>
    /// <exception cref="StoreReadOnlyException"><paramref name="source"/> has <see cref="SqliteDatabaseOptions.ReadOnly"/> set.</exception>
    /// <exception cref="StoreBusyException">Another connection holds the log; nothing was changed. Close it and retry.</exception>
    /// <exception cref="LedgerRekeyAbortedException">The current key does not open the file and the new one does not either, or a
    /// storage error or the post-migration check failed; the message states what the file's state is.</exception>
    public static Task<SqliteRekeyResult> MigrateToRawKeyAsync(
        SqliteDatabaseOptions source, ReadOnlyMemory<byte> rawKey, CancellationToken cancellationToken = default)
        => SqliteRawKeyMigration.MigrateAsync(source, rawKey, cancellationToken);

    // Streams an exact physical copy of this store's committed state into a fresh database file at
    // <paramref name="destPath"/> (the re-key's working copy, ADR-0075), encrypted under <paramref name="destPassword"/>
    // (the source's current password — the password change happens separately via PRAGMA rekey). Uses SQLite's online
    // backup through the store's own writer connection under the write gate, so it reads a consistent snapshot and
    // never opens a second connection on the source; the source's logical content is untouched.
    internal void BackupTo(string destPath, string? destPassword)
    {
        using var dest = SqliteConnectionFactory.OpenRekeyConnection(destPath, destPassword);
        lock (_writeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _writeConnection.BackupDatabase(dest);
        }
    }
}
