using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

// The offline re-key pipeline behind SqliteEventStore.RekeyAsync (ADR-0075): verify the source, copy it, re-key the
// whole-file password, re-wrap the per-stream data keys, re-chain, re-verify, and swap the result into place.
internal static class SqliteLedgerRekey
{
    // The files a re-key keeps beside its target: the working copy it builds and re-verifies before the swap, and the
    // single-flight lock held for the whole run. The third is the name an earlier release gave its pre-swap backup:
    // the current pipeline never writes one, and sweeps any it finds on start (see RekeyCore).
    private const string PartialSuffix = ".rekey.partial";
    private const string LockSuffix = ".rekey.lock";
    private const string StaleBackupSuffix = ".rekey.bak";

    // The operation the path refusals name.
    private const string Operation = nameof(SqliteEventStore.RekeyAsync);

    /// <summary>The steps at which <see cref="SqliteDatabaseOptions.RekeyStepForTests"/> is called.</summary>
    internal static class RekeyStep
    {
        /// <summary>The partial is built and consolidated; nothing is replaced yet.</summary>
        internal const string Built = "built";

        /// <summary>The partial was renamed onto the real target file; its stale sidecars are not cleared yet.</summary>
        internal const string Placed = "placed";

        /// <summary>The real target file's folder was synced.</summary>
        internal const string Synced = "synced";
    }

    // The names one re-key works with, resolved once from the request (DatabaseFileLocation.Locate): the name SQLite
    // opens each side by, the real file each side is, and the working files, which sit beside the real target file so
    // the swap is a rename within one folder.
    private sealed record RekeyPaths(string SourceName, string SourceFile, string TargetName, string TargetFile, string SpelledTarget)
    {
        internal static RekeyPaths Resolve(SqliteRekeyRequest request)
        {
            var source = DatabaseFileLocation.Locate(request.Source.DataSource, Operation);
            var target = DatabaseFileLocation.Locate(request.Target.DataSource, Operation);
            return new(source.SqliteName, source.RealFile, target.SqliteName, target.RealFile, Path.GetFullPath(request.Target.DataSource));
        }

        internal string Partial => TargetFile + PartialSuffix;

        internal string Lock => TargetFile + LockSuffix;

        // A full file path always has a folder.
        internal string TargetFolder => Path.GetDirectoryName(TargetFile)!;

        // Where a crashed run left a partial or a stale backup: beside the real target file, and beside the target as
        // spelled, where a release that did not resolve links built them.
        internal IEnumerable<string> LeftoverBases => new[] { TargetFile, SpelledTarget }.Distinct(StringComparer.Ordinal);

        // The leftovers a crashed run can leave: beside each leftover base, a partial with its sidecars, then a stale backup.
        internal IEnumerable<string> Leftovers => LeftoverBases.SelectMany(
            leftoverBase => DatabaseFiles(leftoverBase + PartialSuffix).Append(leftoverBase + StaleBackupSuffix));

        // Every name the run deletes or creates beside the target: the leftovers, the target's own sidecars (named after
        // the spelling SQLite opens it by), then the lock, whose create truncates the file at its name.
        internal IEnumerable<string> WorkingFiles => Leftovers.Concat(DatabaseFiles(TargetName).Skip(1)).Append(Lock);
    }

    internal static async Task<SqliteRekeyResult> RekeyAsync(
        SqliteRekeyRequest request, IClock clock, IIdGenerator ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(ids);
        if (request.Source is null)
            throw new ArgumentException("SqliteRekeyRequest.Source options are required.", nameof(request));
        if (request.Target is null)
            throw new ArgumentException("SqliteRekeyRequest.Target options are required.", nameof(request));
        // A re-key replaces or creates a whole database file, and OpenOptions below rebuilds options without the flag, so
        // read-only options are refused here, before a key is asked for or any file is touched (ADR-0101).
        if (request.Source.ReadOnly)
            throw new StoreReadOnlyException(request.Source.DataSource);
        if (request.Target.ReadOnly)
            throw new StoreReadOnlyException(request.Target.DataSource);
        // The all-layer re-key builds a copy with passphrase keying throughout (OpenOptions, BackupTo, PRAGMA rekey), so a
        // raw key on either side would be dropped into a passphrase-free open. It is refused before a key is asked for or
        // a file is touched. A raw key is rotated in place by MigrateToRawKeyAsync (ADR-0102), which accepts a raw source.
        if (request.Source.RawKey is not null || request.Target.RawKey is not null)
        {
            throw new ArgumentException(
                "RekeyAsync does not accept a RawKey on either side: it rewrites a passphrase-keyed ledger under new keys. "
                + "To change the file key to or from a raw key, use SqliteEventStore.MigrateToRawKeyAsync, which also rotates "
                + "an existing raw key.",
                nameof(request));
        }
        // Re-key checks the source and builds, swaps and cleans up the target by path, sidecars included, so a `file:` URI
        // on either side would name files SQLite never opens (FileNamedDataSource). Refused before any file is touched.
        FileNamedDataSource.RefuseUri(request.Source.DataSource, "RekeyAsync", "SqliteRekeyRequest.Source.DataSource", nameof(request));
        FileNamedDataSource.RefuseUri(request.Target.DataSource, "RekeyAsync", "SqliteRekeyRequest.Target.DataSource", nameof(request));

        // The re-key is a self-contained pipeline of synchronous, blocking SQLite + file operations (open, verify,
        // online-backup, PRAGMA rekey, re-wrap, re-chain, re-verify, atomic swap). Offload it so an async caller's
        // thread is never blocked on the blocking work; cancellation is honored at each stage boundary inside.
        try
        {
            return await Task.Run(() => RekeyCore(request, clock, ids, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (StoreSchemaVersionException newer) when (FileIdentity.Compare(
            Path.GetFullPath(newer.StorePath), Path.GetFullPath(request.Source.DataSource), FileIdentity.Read) == FileSameness.Same)
        {
            // Every road that opens the source (the verify, the probe of an existing target, the in-place probe under
            // the new keys) meets a schema this release does not read here, so its cause is the version, never a wrong
            // key or a target that differs. A distinct target with a newer schema, or a file whose identity cannot be
            // read, keeps the store's own refusal, which names it.
            throw new LedgerRekeyAbortedException(
                RekeyAbortReason.SourceUnopenable,
                $"Could not open the source ledger at '{request.Source.DataSource}': {newer.Message}",
                innerException: newer);
        }
    }

    private static SqliteRekeyResult RekeyCore(
        SqliteRekeyRequest request, IClock clock, IIdGenerator ids, CancellationToken cancellationToken)
    {
        // ---- Preflight (cheap refusals before any work) ------------------------------------------------------
        if (SqliteConnectionFactory.IsInMemory(request.Source.DataSource) || SqliteConnectionFactory.IsInMemory(request.Target.DataSource))
            throw new InvalidOperationException("RekeyAsync requires file-backed source and target databases (not :memory:).");
        var paths = RekeyPaths.Resolve(request);
        // Decide in-place by real file identity, not a string compare. OrdinalIgnoreCase would fold "…/Log.db" and
        // "…/log.db" onto one file, so on a case-sensitive filesystem a distinct-target re-key would be misclassified
        // as in-place — skipping the anti-clobber guard below and File.Replace-ing (destroying) an unrelated target.
        // Plain Ordinal would over-break a legitimate in-place re-key on a case-insensitive filesystem where the
        // caller varies the path's case. The identity is exact on both, and where it cannot be read (a FAT or exFAT
        // volume, a share that reports none) the re-key cannot tell the two roads apart, so it refuses rather than
        // guess either way.
        var readEntry = request.Target.FileIdentityForTests ?? FileIdentity.Read;
        var inPlace = FileIdentity.Compare(paths.SourceFile, paths.TargetFile, readEntry) switch
        {
            FileSameness.Same => true,
            FileSameness.Different => false,
            FileSameness.Unknown => throw new InvalidOperationException(
                $"RekeyAsync cannot tell whether the target '{request.Target.DataSource}' is the source "
                + $"'{request.Source.DataSource}' or another file: the file identity of one of them cannot be read here. "
                + "Nothing was changed. For an in-place re-key, give the target exactly as the source is spelled; for a new "
                + "ledger, choose a target path that does not exist."),
            _ => throw new InvalidOperationException("FileIdentity.Compare returned a value this switch does not name."),
        };
        // Fail closed on a missing source: re-key rotates the keys of an existing encrypted
        // ledger, but the source connection factory opens ReadWriteCreate — so without this guard a mistyped source
        // path silently creates a fresh 0-event ledger, verifies it (an empty log is valid), and returns
        // Performed=true. That reports a green "re-key succeeded" during a breach response while the real, leaked
        // ledger is untouched — the worst possible false success. A missing source is always a caller error here.
        if (!File.Exists(paths.SourceFile))
            throw new InvalidOperationException(
                $"RekeyAsync source '{request.Source.DataSource}' does not exist: re-key rotates the keys of an " +
                "existing encrypted ledger, so there is nothing to re-key at that path. Check the source path: a " +
                "mistyped path must fail here, not silently create a fresh empty ledger and report success.");
        if (string.IsNullOrEmpty(request.Target.Password) && !request.Target.AllowUnencryptedAtRest)
            throw new InvalidOperationException(
                "RekeyAsync target has no Password: re-keying to an UNENCRYPTED ledger would write payloads in plaintext " +
                "while Metatron is documented as encrypted at rest. Supply Target.Password, or set " +
                "Target.AllowUnencryptedAtRest = true to explicitly accept a plaintext file.");
        if (string.IsNullOrEmpty(request.Source.Password) && !string.IsNullOrEmpty(request.Target.Password))
            throw new InvalidOperationException(
                "RekeyAsync cannot ENCRYPT a currently-unencrypted ledger: re-key ROTATES the secret of an already-encrypted " +
                "ledger, and the ADR-0063 at-rest cipher cannot be pinned through the URI on a first-time encryption of a " +
                "plaintext file (it would fall to the bundle default). To encrypt a plaintext ledger, create a new encrypted " +
                "store and copy events into it; re-key the encrypted ledger thereafter.");
        // Both-or-neither payload providers: re-keying the payload layer needs the OLD provider to unwrap each
        // per-stream key and the NEW provider to re-wrap it. Supplying exactly one is a misconfiguration that would
        // otherwise surface late (after the backup + password rekey) as a raw error — refuse it up front.
        if ((request.CurrentPayloadKeyProvider is null) != (request.NewPayloadKeyProvider is null))
            throw new InvalidOperationException(
                "RekeyAsync needs BOTH CurrentPayloadKeyProvider and NewPayloadKeyProvider, or NEITHER: re-keying an " +
                "encrypted-payload ledger unwraps each per-stream key under the current payload master and re-wraps it under " +
                "the new one, so exactly one provider cannot re-wrap. Supply both to rotate the payload master, or neither " +
                "if payloads are stored unencrypted.");
        // Refuse a silent keyed->unkeyed chain downgrade: a keyed source (CurrentChainKeyProvider supplied) with a null
        // NewChainKeyProvider would re-chain under the unkeyed SHA-256 chain, which a row-editing writer can recompute
        // — weakening tamper-evidence during what is usually a breach response. Like the two sibling downgrades
        // (unencrypted-at-rest, payload both-or-neither), it proceeds only on explicit opt-in.
        if (request.CurrentChainKeyProvider is not null && request.NewChainKeyProvider is null && !request.AllowUnkeyedChain)
            throw new InvalidOperationException(
                "RekeyAsync would DOWNGRADE a keyed (HMAC) tamper-evident chain to the unkeyed SHA-256 chain: the source " +
                "was given a CurrentChainKeyProvider but NewChainKeyProvider is null, which re-chains unkeyed: a writer who " +
                "can edit rows could then recompute it, silently weakening the tamper-evidence a re-key is meant to protect. " +
                "Supply NewChainKeyProvider to keep the chain keyed, or set AllowUnkeyedChain = true to deliberately accept an " +
                "unkeyed chain.");
        if (request.Source.ReplicationSink is not null)
            throw new InvalidOperationException(
                "RekeyAsync refuses a source configured with a ReplicationSink: re-key is an OFFLINE operation that " +
                "rebuilds the encrypted file under new keys, and a running replication pump would ship frames for a file " +
                "being replaced. Quiesce replication (open the source without a ReplicationSink) and re-key offline; the " +
                "pump re-snapshots a fresh generation on the re-keyed file afterwards.");

        RefuseNetworkTarget(paths, request);

        // On Windows SQLite names the -wal and -journal after the spelling it opened, so a store opened through another
        // spelling (a link, or the real file) leaves its writes in a sidecar the source open never reads, and the re-key
        // would build or compare without them. The real file's sidecars are checked on every road, before an existing
        // target is compared; in place, also the target spelling's.
        DatabaseFileLocation.RefuseUnreadWrites(
            paths.SourceName, paths.SourceFile, paths.SourceFile, request.Source.DataSource, Operation, readEntry);
        if (inPlace)
        {
            DatabaseFileLocation.RefuseUnreadWrites(
                paths.SourceName, paths.TargetName, request.Target.DataSource, request.Source.DataSource, Operation, readEntry);
        }

        // The last check before the first write, and after the unread-writes check on purpose: in place the target's
        // sidecars are the source's, and a sidecar entry that cannot be read is refused there, in words that name it.
        RefuseWorkingFileClash(paths, request, readEntry);

        // Ensure the real target's folder exists, so creating the working partial and the lock there cannot fail with
        // a raw SQLITE_CANTOPEN or DirectoryNotFoundException.
        Directory.CreateDirectory(paths.TargetFolder);

        // Distinct target that already exists: a clean idempotent no-op only if it is already a completed re-key of
        // this source. It must open, verify and decode under the NEW keys, and DifferencesFrom must find nothing between
        // it and the source. Merely opening under the new keys is not enough: a mistyped target onto an empty or
        // unrelated ledger sealed under the same new password would otherwise be blessed as "already re-keyed"
        // (Performed=false). When it does not match, refuse rather than clobber an unrelated database.
        if (!inPlace && File.Exists(paths.TargetFile))
        {
            if (!TryDescribeUnderKeys(OpenOptions(paths.TargetName, request.Target), request.NewChainKeyProvider,
                    request.NewPayloadKeyProvider, request.PayloadCodec, clock, ids, cancellationToken, out var existing))
            {
                throw new InvalidOperationException(
                    $"RekeyAsync target '{request.Target.DataSource}' already exists and is not a completed re-key of THIS " +
                    "source under the new keys: its contents differ from the source. Refusing to overwrite it: it may hold " +
                    "events the source lacks, or the new keys may not open it. Choose a fresh target path.");
            }

            // The target opened, so a failure here is the source's: its keys, its file, or a row it cannot decode.
            if (!TryDescribeUnderKeys(OpenOptions(paths.SourceName, request.Source), request.CurrentChainKeyProvider,
                    request.CurrentPayloadKeyProvider, request.PayloadCodec, clock, ids, cancellationToken, out var current))
            {
                throw new InvalidOperationException(
                    $"RekeyAsync target '{request.Target.DataSource}' already exists and opens under the new keys, but the " +
                    $"source '{request.Source.DataSource}' could not be opened, verified or fully read under the supplied " +
                    "current keys, so the two cannot be compared. Neither file was replaced. Check the source's Password, " +
                    "CurrentChainKeyProvider and CurrentPayloadKeyProvider (and PayloadCodec if the source compresses " +
                    "payloads), then run RekeyAsync again.");
            }

            var differences = existing.DifferencesFrom(current);
            if (differences.Count == 0)
                return NoOp(existing, request, paths);
            throw new InvalidOperationException(
                $"RekeyAsync target '{request.Target.DataSource}' already exists and is not a completed re-key of THIS " +
                $"source under the new keys: it differs from the source in {string.Join(", ", differences)}. Refusing to " +
                "overwrite it. Choose a fresh target path.");
        }

        // Single-flight: a re-key is an offline rebuild of the file. Hold an exclusive, delete-on-close lock beside
        // the real target file for the whole pipeline so a second concurrent re-key on the same ledger, through any
        // spelling, fails fast with an actionable message instead of racing on the shared ".rekey.partial" (it could
        // never corrupt the source, because the build-then-swap fails closed, but the race is a robustness and
        // error-surface defect). A stale lock from a crashed run carries no holder, so a fresh run re-creates it cleanly.
        using var rekeyLock = AcquireRekeyLock(paths, request.Target.DataSource);

        // Clear the leftovers of a crashed earlier run, beside the real file and beside the target's spelling: a partial
        // with its sidecars, and a stale `.rekey.bak`. Swap never writes a `.rekey.bak`, so one can only be residue of an
        // earlier version's interrupted swap, and it holds the ledger under the old password, the secret a re-key
        // retires.
        foreach (var leftover in paths.Leftovers)
            FileCleanup.TryDelete(leftover);

        var oldPayloadProvider = request.CurrentPayloadKeyProvider;
        var newPayloadProvider = request.NewPayloadKeyProvider;
        var newRevocable = newPayloadProvider as IRevocableKeyProvider is { CanRevoke: true } r ? r : null;
        // Defensive clones of the payload masters (ADR-0038): the provider may hand back its own cached array by
        // reference, so the store owns a copy it can zero. Declared here but cloned inside the try, so the finally
        // zeroes oldMaster even if minting newMaster throws (a provider fault between the two clones must not leak
        // the old master into the managed heap).
        byte[]? oldMaster = null;
        byte[]? newMaster = null;
        SqliteRekeyResult rekeyed;
        // Step 1 sets exactly one: what the source holds, or, on an in-place re-run, what the already re-keyed file holds.
        LedgerContents? sourceContents = null;
        LedgerContents? alreadyRekeyed = null;

        // ---- Step 1: verify the source under current keys, snapshot its identity, back it up ------------------
        try
        {
            try
            {
                using var source = new SqliteEventStore(
                    new SqliteConnectionFactory(OpenOptions(paths.SourceName, request.Source)), clock, ids,
                    payloadCodec: request.PayloadCodec,
                    chainKeyProvider: request.CurrentChainKeyProvider, payloadKeyProvider: oldPayloadProvider);

                var report = source.VerifyIntegrity(1, long.MaxValue, cancellationToken);
                if (!report.IsValid)
                    throw new LedgerRekeyAbortedException(RekeyAbortReason.SourceIntegrityFailed,
                        $"Refusing to re-key: the source ledger at '{request.Source.DataSource}' FAILED integrity " +
                        $"verification ({report.Failure}). Re-keying signs every event under the new key, so it would " +
                        "vouch for what this check could not. No target was produced and the re-key changed no event " +
                        "of the source; opening it as a store brought its schema up to this release's, as any " +
                        "writable open does.",
                        report.FirstDivergenceSequence);

                // Full decode of every event under the current keys: proves the source is readable AND captures the
                // contents the target must reproduce exactly.
                sourceContents = ReadContents(source, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                // Online backup through the source's OWN writer connection (no second source connection, no
                // read-only-WAL hazard) into the partial, still under the OLD password. This never writes the source.
                BackUpSource(source, paths, request);
            }
            catch (InvalidOperationException passThrough) when (passThrough is LedgerRekeyAbortedException or StoreSchemaVersionException)
            {
                // Load-bearing: both derive from InvalidOperationException, so without this clause the translation
                // below would rewrap a SourceIntegrityFailed abort as SourceUnopenable and lose its
                // FirstDivergenceSequence, and would call a schema this release does not read a key problem (RekeyAsync
                // translates that one).
                throw;
            }
            catch (Exception ex) when (IsWrongDbKey(ex))
            {
                // The source did not open under the current password. For an in-place re-key this may mean it was
                // already re-keyed (idempotent re-run): if the file opens, verifies AND decodes under the NEW keys,
                // report a clean no-op; otherwise it is a genuine wrong-key failure.
                // In-place: source==target, so "already re-keyed" needs no source comparison — the file opening under
                // the NEW keys IS the evidence it was re-keyed in place. The identity digest is not used here.
                if (!inPlace || !TryDescribeUnderKeys(OpenOptions(paths.TargetName, request.Target),
                        request.NewChainKeyProvider, request.NewPayloadKeyProvider, request.PayloadCodec, clock,
                        ids, cancellationToken, out var already))
                {
                    throw new LedgerRekeyAbortedException(RekeyAbortReason.SourceUnopenable,
                        $"Could not open the source ledger at '{request.Source.DataSource}' under the supplied CURRENT " +
                        "password (it is wrong, or the file is not a Metatron database)" +
                        (inPlace ? ", and it does not already open under the new keys." : "."),
                        innerException: ex);
                }

                alreadyRekeyed = already;
            }
            catch (Exception ex) when (ex is InvalidOperationException or CryptographicException or SqliteException)
            {
                // Opened, but could not be read/decoded under the supplied current keys (a wrong/absent payload key
                // provider surfaces as a decode failure; a compressed-then-encrypted payload needs the PayloadCodec to
                // decompress; a storage-level fault surfaces as a SqliteException). Fail closed without leaking a raw
                // vendor error.
                throw new LedgerRekeyAbortedException(RekeyAbortReason.SourceUnopenable,
                    $"Could not read the source ledger at '{request.Source.DataSource}' under the supplied current keys " +
                    "(check CurrentPayloadKeyProvider / CurrentChainKeyProvider, and PayloadCodec if the source uses payload compression).",
                    innerException: ex);
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            // A storage-level fault step 1's own catches do not translate, such as a source file the OS refuses.
            DeleteDatabaseFiles(paths.Partial);
            throw StorageFault(request, ex);
        }
        catch
        {
            DeleteDatabaseFiles(paths.Partial);
            throw;
        }

        // The in-place re-run's no-op runs outside the build's try, so a failure of its folder sync is never an abort.
        if (alreadyRekeyed is { } completed)
            return NoOp(completed, request, paths);

        // Step 1 returned normally, so it read the source.
        var verifiedSource = sourceContents!;

        try
        {
            oldMaster = (byte[]?)oldPayloadProvider?.GetOrCreateKey(SqliteEventStore.PayloadMasterKeyName, PayloadCrypto.KeyLength)?.Clone();
            newMaster = (byte[]?)newPayloadProvider?.GetOrCreateKey(SqliteEventStore.PayloadMasterKeyName, PayloadCrypto.KeyLength)?.Clone();

            // Release any pooled handle on the source before we touch/swap the file. ClearAllPools is process-global
            // (Microsoft.Data.Sqlite pools per connection string and exposes no per-string clear without an instance):
            // the re-key's own connections are non-pooled, so this is the intentional collateral that evicts a foreign
            // pooled reader a consumer may hold on the source — required so the in-place File.Replace can rename it.
            SqliteConnection.ClearAllPools();

            // ---- Step 2: re-key the whole-DB password on the partial (OLD -> NEW), keeping the cipher pin ------
            RekeyPassword(paths.Partial, request.Source.Password, request.Target.Password);
            cancellationToken.ThrowIfCancellationRequested();

            // ---- Step 3: re-wrap every per-stream data key from the OLD payload master to the NEW one -----------
            var rewrapped = RewrapStreamKeys(paths.Partial, request.Target.Password, oldMaster, oldPayloadProvider, newMaster, newRevocable);
            cancellationToken.ThrowIfCancellationRequested();

            // ---- Step 4: re-chain under the NEW chain key, then re-verify the target fail-closed ----------------
            using (var target = new SqliteEventStore(
                new SqliteConnectionFactory(OpenOptions(paths.Partial, request.Target)), clock, ids,
                payloadCodec: request.PayloadCodec,
                chainKeyProvider: request.NewChainKeyProvider, payloadKeyProvider: newPayloadProvider))
            {
                target.Maintenance.RechainLog();

                var report = target.VerifyIntegrity(1, long.MaxValue, cancellationToken);
                if (!report.IsValid)
                    throw new LedgerRekeyAbortedException(RekeyAbortReason.TargetVerificationFailed,
                        $"The re-keyed target failed integrity verification after re-chaining ({report.Failure}). The " +
                        "half-built target was discarded; the source is untouched.", report.FirstDivergenceSequence);

                // Mandatory decode gate: VerifyIntegrity hashes stored ciphertext and so passes even if the key
                // re-wrap was wrong — only a full decode under the new master proves every payload is recoverable.
                // The target must decode every row it stores and differ from the source in nothing DifferencesFrom
                // compares.
                var targetContents = ReadContents(target, cancellationToken);
                var differences = targetContents.IsWhole
                    ? targetContents.DifferencesFrom(verifiedSource)
                    : [.. targetContents.DifferencesFrom(verifiedSource), "decoded event count"];
                if (differences.Count > 0)
                    throw new LedgerRekeyAbortedException(RekeyAbortReason.TargetVerificationFailed,
                        $"The re-keyed target differs from the source in {string.Join(", ", differences)}. The half-built " +
                        "target was discarded; the source is untouched.");
            }

            // ---- Step 5: consolidate the WAL into the .db and swap it onto the real target file ----------------
            ConsolidatePartial(paths.Partial, request.Target.Password);
            request.Target.RekeyStepForTests?.Invoke(RekeyStep.Built);
            RefuseChangedLinks(paths, request);
            Swap(paths, inPlace);

            rekeyed = new SqliteRekeyResult
            {
                Performed = true,
                HeadSequence = verifiedSource.Facts.MaxSequence,
                EventCount = verifiedSource.DecodedCount,
                StreamKeysRewrapped = rewrapped,
                PriorKeyVersion = request.PriorKeyVersion,
                NewKeyVersion = request.NewKeyVersion,
            };
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            // A storage-level fault from step 2-5 (PRAGMA rekey, the key re-wrap, re-chain, consolidation, or the
            // atomic placement) — translate the raw vendor/IO error into an actionable typed abort rather than leaking
            // it. Step 1 self-translates its own faults, so only the rebuild/placement reaches here. The half-built
            // partial is discarded; the source is untouched (the swap is the last step and either fully ran or did not).
            DeleteDatabaseFiles(paths.Partial);
            throw StorageFault(request, ex);
        }
        catch
        {
            DeleteDatabaseFiles(paths.Partial);   // never leave a half-built target behind
            throw;
        }
        finally
        {
            if (oldMaster is not null)
                CryptographicOperations.ZeroMemory(oldMaster);
            if (newMaster is not null)
                CryptographicOperations.ZeroMemory(newMaster);
        }

        // The swap ran, so the re-keyed ledger is in place: a failure from here on is never an abort.
        CompleteSwap(paths, request);
        return rekeyed;
    }

    private static LedgerRekeyAbortedException StorageFault(SqliteRekeyRequest request, Exception cause) =>
        new(RekeyAbortReason.TargetVerificationFailed,
            $"The re-key could not complete while building or placing the re-keyed target for '{request.Target.DataSource}' " +
            "(a storage-level error occurred). The half-built target was discarded; the source is untouched.",
            innerException: cause);

    // Open options for a re-key store: the given path under the template's password/at-rest flag, pooling OFF (the
    // pipeline reopens and then renames the file) and with NO replication sink (a re-key store never runs a pump). The
    // test-only network probe is carried over.
    private static SqliteDatabaseOptions OpenOptions(string dataSource, SqliteDatabaseOptions template) => new()
    {
        DataSource = dataSource,
        Password = template.Password,
        AllowUnencryptedAtRest = template.AllowUnencryptedAtRest,
        Pooling = false,
        NetworkProbeForTests = template.NetworkProbeForTests,
    };

    // Refuses a re-key whose working files would sit on a network filesystem, before any of them is made. The partial is
    // built beside the real target file, so that is the path the WAL guard checks.
    private static void RefuseNetworkTarget(RekeyPaths paths, SqliteRekeyRequest request)
    {
        try
        {
            NetworkFilesystem.EnforceWalGuard(OpenOptions(paths.TargetFile, request.Target));
        }
        catch (StoreOpenException ex)
        {
            throw new StoreOpenException(
                ex.Failure,
                $"RekeyAsync cannot build the re-keyed ledger for '{request.Target.DataSource}' beside its real file "
                + $"'{paths.TargetFile}': the network-filesystem check refused that folder, because SQLite's write-ahead log "
                + "is unsafe on a network filesystem. Nothing was changed. Re-key the ledger on a local disk; the inner "
                + "exception holds the check's finding.",
                ex);
        }
    }

    // Refuses a name of RekeyPaths.WorkingFiles that is the source's or the target's own file under any spelling.
    // Sameness is file identity, read with readEntry, so a case variant, a link or a hard link is caught where the
    // filesystem makes it one file; where the source shows an identity but another entry's cannot be read, it cannot
    // tell, so it refuses too. Where the source's own file shows no identity (it cannot be read, or the volume reports
    // none), no entry has one to compare, and refusing would stop every re-key there: names are then compared by full
    // path with case folded, which is all such a platform offers. The partial and the lock are also refused when they
    // are symbolic links. It writes nothing.
    private static void RefuseWorkingFileClash(RekeyPaths paths, SqliteRekeyRequest request, Func<string, FileEntry> readEntry)
    {
        foreach (var created in new[] { paths.Partial, paths.Lock })
        {
            if (DatabaseFileLocation.IsLink(created, request.Target.DataSource, Operation))
            {
                throw new InvalidOperationException(
                    $"RekeyAsync cannot use '{created}' as a working file: it is a symbolic link. Nothing was changed. "
                    + "Rename or move it, then run RekeyAsync again.");
            }
        }

        var sides = new[] { ("source", request.Source.DataSource, paths.SourceFile), ("target", request.Target.DataSource, paths.TargetFile) };
        var identified = readEntry(paths.SourceFile) is { State: FileEntryState.Present, Id: not null };
        // The target's own sidecars hold the target ledger's writes (in place, the source's), so moving one away could
        // lose committed events: an identity that cannot be read there is cured by a clean close of that ledger.
        var targetSidecars = DatabaseFiles(paths.TargetName).Skip(1).ToHashSet(StringComparer.Ordinal);
        foreach (var working in paths.WorkingFiles)
        {
            var unreadRemedy = targetSidecars.Contains(working)
                ? $"'{working}' is a file SQLite keeps beside '{request.Target.DataSource}' and may hold its committed writes, "
                    + "so do not move or delete it: open that ledger once under its current keys and dispose the store, so "
                    + "SQLite folds those writes into the database and removes the file, then run RekeyAsync again."
                : $"Move '{working}' out of that folder, or let this account read it, then run RekeyAsync again.";
            foreach (var (role, spelling, file) in sides)
            {
                var sameness = identified
                    ? FileIdentity.Compare(file, working, readEntry)
                    : SameSpelling(working, file, Path.GetFullPath(spelling));
                var refusal = sameness switch
                {
                    FileSameness.Different => null,
                    FileSameness.Same =>
                        $"RekeyAsync cannot use the {role} '{spelling}': it is the same file as '{working}', a file the re-key "
                        + $"of '{request.Target.DataSource}' deletes or creates. Nothing was changed. Rename or move the ledger "
                        + "to a name that is none of the target's working files, then run RekeyAsync again.",
                    FileSameness.Unknown =>
                        $"RekeyAsync cannot tell whether '{working}' is the same file as the {role} '{spelling}': the file "
                        + $"identity of one of them cannot be read here. Nothing was changed. {unreadRemedy}",
                    _ => throw new InvalidOperationException("FileIdentity.Compare returned a value this switch does not name."),
                };
                if (refusal is not null)
                    throw new InvalidOperationException(refusal);
            }
        }
    }

    // Same when `working` names either spelling of a file, with case folded; otherwise Different. Reads no disk.
    private static FileSameness SameSpelling(string working, string realFile, string fullSpelling) =>
        string.Equals(working, realFile, StringComparison.OrdinalIgnoreCase)
        || string.Equals(working, fullSpelling, StringComparison.OrdinalIgnoreCase)
            ? FileSameness.Same
            : FileSameness.Different;

    // Copies the verified source into the partial. A failure here is about the partial's folder or disk, not the keys,
    // so its message names that folder rather than giving step 1's key advice.
    private static void BackUpSource(SqliteEventStore source, RekeyPaths paths, SqliteRekeyRequest request)
    {
        try
        {
            source.BackupTo(paths.Partial, request.Source.Password);
        }
        catch (Exception ex) when (ex is SqliteException or StoreOpenException)
        {
            throw new LedgerRekeyAbortedException(RekeyAbortReason.SourceUnopenable,
                $"Could not copy the source ledger '{request.Source.DataSource}' to the working file in "
                + $"'{paths.TargetFolder}' (a storage-level error occurred; the inner exception holds it). The source is untouched.",
                innerException: ex);
        }
    }

    // Stops before the swap when a spelling now leads to another file than when the re-key resolved it: the partial was
    // built from the file then resolved, and the swap must replace that same file.
    private static void RefuseChangedLinks(RekeyPaths paths, SqliteRekeyRequest request)
    {
        foreach (var (spelling, resolved) in new[] { (request.Source.DataSource, paths.SourceFile), (request.Target.DataSource, paths.TargetFile) })
        {
            var now = DatabaseFileLocation.RealFile(spelling, Operation);
            if (!string.Equals(now, resolved, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"RekeyAsync stopped before the swap: '{spelling}' now resolves to '{now}', not to '{resolved}' as when "
                    + "it started. Nothing was replaced. Run RekeyAsync again.");
            }
        }
    }

    // Re-encrypts the whole partial database from the old password to the new, in place, via SQLite3MultipleCiphers PRAGMA rekey.
    private static void RekeyPassword(string partialPath, string? oldPassword, string? newPassword)
    {
        // A plaintext source (no old password) gains its key here, which only SQLite3MultipleCiphers' VFS can do.
        using var connection = SqliteConnectionFactory.OpenRekeyConnection(partialPath, oldPassword, addsKey: true);
        using var cmd = connection.CreateCommand();
        // PRAGMA rekey re-encrypts every page in place under the new passphrase, keeping the ChaCha20 cipher the
        // connection URI already selected (SqliteCipherPin) — so the ADR-0063 cipher pin is preserved. PRAGMA takes
        // no bound parameters, so the passphrase is inlined with single quotes doubled to escape; it is the only
        // value interpolated and it is the caller's own new password. An empty new password decrypts the file
        // (reachable only when the target opted into AllowUnencryptedAtRest, checked in RekeyCore preflight).
        cmd.CommandText = $"PRAGMA rekey='{(newPassword ?? string.Empty).Replace("'", "''", StringComparison.Ordinal)}';";
        cmd.ExecuteNonQuery();
    }

    // Re-wraps every per-stream wrapped data key in the partial from the OLD payload master to the NEW one, in one
    // IMMEDIATE transaction. NULL (shredded) rows are skipped, so a crypto-shredded stream stays shredded across a
    // re-key. Returns the number of keys re-wrapped (0 when payloads are unencrypted).
    private static long RewrapStreamKeys(string partialPath, string? newPassword,
        byte[]? oldMaster, IKeyProvider? oldProvider, byte[]? newMaster, IRevocableKeyProvider? newRevocable)
    {
        using var connection = SqliteConnectionFactory.OpenRekeyConnection(partialPath, newPassword);

        // Read every live wrapped key first (a NULL wrapped_key is a shredded tombstone — there is no data key to
        // re-wrap, and reads of that scope keep returning the shred marker). A stream's row has a TEXT scope and a labelled
        // pair's a BLOB scope (ADR-0103); GetValue returns the stored class, which FromStoredKey reads back.
        var rows = new List<(PayloadKeyScope Scope, byte[] Wrapped, long Codec)>();
        using (var read = connection.CreateCommand())
        {
            read.CommandText = "SELECT scope, wrapped_key, wrap_codec FROM stream_keys WHERE wrapped_key IS NOT NULL;";
            using var reader = read.ExecuteReader();
            while (reader.Read())
                rows.Add((PayloadKeyScope.FromStoredKey(reader.GetValue(0)), reader.GetFieldValue<byte[]>(1), reader.GetInt64(2)));
        }

        if (rows.Count == 0)
            return 0;

        if (oldMaster is null || newMaster is null)
            throw new InvalidOperationException(
                "The source has encrypted per-stream keys to re-wrap, but a payload key provider was not supplied for " +
                "BOTH the current and new keys (CurrentPayloadKeyProvider / NewPayloadKeyProvider). Re-key cannot " +
                "preserve the encrypted payloads without both payload masters.");

        // `IMMEDIATE` (deferred:false): hold SQLite's write lock from `BEGIN`, the same discipline every store mutation
        // uses (see RechainLog). This rekey connection does not set secure_delete, so the old wrapped blob may survive
        // in freed pages or in the deleted rollback journal; but it is wrapped under the old payload master, which the
        // re-key retires, so the master change is what makes the old wrap unrecoverable.
        using var tx = connection.BeginTransaction(deferred: false);

        // A labelled pair is wrapped under its stream's data key (ADR-0103), so the master change does not touch it: its row
        // is re-wrapped only to move a KEK layer, under the stream key unwrapped here with the OLD master. Each stream key is
        // unwrapped once and zeroed when the walk ends. Stream rows are read from the snapshot above, so their old wrap is
        // still the one that opens the parent even after this loop updates them.
        var streamRows = rows.Where(r => !r.Scope.IsLabelled).ToDictionary(r => r.Scope.StreamId, StringComparer.Ordinal);
        var parentKeys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        long rewrapped = 0;
        try
        {
            foreach (var (scope, wrapped, codec) in rows)
            {
                (byte[] Blob, long WrapCodec) result;
                if (scope.IsLabelled)
                {
                    // The stream row is a tombstone (excluded above), so this label's key is already dead under it.
                    if (!streamRows.TryGetValue(scope.StreamId, out var parent))
                        continue;

                    if (!parentKeys.TryGetValue(scope.StreamId, out var parentKey))
                    {
                        parentKey = SqliteEventStore.UnwrapDataKeyWith(
                            parent.Scope, parent.Wrapped, parent.Codec, oldMaster, oldProvider, StoreKeyPolicy.MintOnFirstUse);
                        parentKeys[scope.StreamId] = parentKey;
                    }

                    result = SqliteEventStore.RewrapDataKey(scope, wrapped, codec, parentKey, oldProvider, parentKey, newRevocable);
                }
                else
                {
                    result = SqliteEventStore.RewrapDataKey(scope, wrapped, codec, oldMaster, oldProvider, newMaster, newRevocable);
                }

                using var update = connection.CreateCommand();
                update.Transaction = tx;
                // Replaces one row's wrapped key and its marker, by the row's stored scope (TEXT or BLOB).
                update.CommandText = "UPDATE stream_keys SET wrapped_key = $w, wrap_codec = $c WHERE scope = $s;";
                update.Parameters.AddWithValue("$w", result.Blob);
                update.Parameters.AddWithValue("$c", result.WrapCodec);
                update.Parameters.AddWithValue("$s", scope.StoredKey);
                update.ExecuteNonQuery();
                rewrapped++;
            }
        }
        finally
        {
            foreach (var key in parentKeys.Values)
                CryptographicOperations.ZeroMemory(key);
        }

        tx.Commit();
        return rewrapped;
    }

    // Opening the partial in rollback-journal mode (OpenRekeyConnection forces journal_mode=DELETE) checkpoints any
    // -wal the re-chain store left into the .db and removes the -wal/-shm sidecars, so the atomic swap publishes a
    // single self-contained file.
    private static void ConsolidatePartial(string partialPath, string? password)
    {
        using (SqliteConnectionFactory.OpenRekeyConnection(partialPath, password))
        {
            // The open + DELETE-journal switch is the consolidation; nothing else to do.
        }

        SqliteConnection.ClearAllPools();   // release the handle so the file can be renamed
    }

    // Publishes the re-keyed partial atomically onto the real target file: in place, File.Replace over the source (an
    // atomic rename, with no backup file); a distinct target, a plain rename onto a name we already proved has no file.
    // The rename's destination is the real file, never a link: a rename onto a link replaces the link itself.
    private static void Swap(RekeyPaths paths, bool inPlace)
    {
        SqliteConnection.ClearAllPools();
        if (inPlace)
        {
            // Atomic on NTFS/POSIX: a crash leaves either the intact source or the fully re-keyed file, never a mix.
            // No backup file: a backup would be a byte-complete copy of the original ledger under the OLD
            // (presumed-leaked) password, the exact secret this re-key exists to retire, and a best-effort delete
            // cannot guarantee its removal (a crash in the delete window, or a locked file, routine on Windows, would
            // leave it on disk with no signal to the caller). File.Replace is atomic without one, so the old-key copy
            // is never created; any stale `.rekey.bak` is swept at re-key start (see the preflight cleanup).
            File.Replace(paths.Partial, paths.TargetFile, destinationBackupFileName: null);
        }
        else
        {
            File.Move(paths.Partial, paths.TargetFile);
        }
    }

    // After the swap: clears the sidecars SQLite named after the replaced file, which describe the file before the
    // re-key, and syncs the real file's folder so the rename survives a power loss. The ledger is in place either way,
    // so a failure here says so.
    private static void CompleteSwap(RekeyPaths paths, SqliteRekeyRequest request)
    {
        try
        {
            request.Target.RekeyStepForTests?.Invoke(RekeyStep.Placed);
            FileCleanup.TryDelete(SqliteSidecar.WalPath(paths.TargetName));
            FileCleanup.TryDelete(SqliteSidecar.SharedMemoryPath(paths.TargetName));
            FileCleanup.TryDelete(SqliteSidecar.RollbackJournalPath(paths.TargetName));
            SyncTargetFolder(paths, request);
        }
        catch (IOException ex)
        {
            throw NotProvenOnDisk(request, ex);
        }
    }

    private static void SyncTargetFolder(RekeyPaths paths, SqliteRekeyRequest request)
    {
        DurableFileSystem.SyncDirectoryEntry(paths.TargetFolder);
        request.Target.RekeyStepForTests?.Invoke(RekeyStep.Synced);
    }

    // The error for a failure after the swap, when the re-keyed ledger is already at the target.
    private static IOException NotProvenOnDisk(SqliteRekeyRequest request, IOException cause) =>
        new($"RekeyAsync placed the re-keyed ledger at '{request.Target.DataSource}', but the sync of its folder failed "
            + "(the inner exception holds why), so the swap is not proven to survive a power loss. Keep the old keys and "
            + "any backup. Restart the machine, then open the ledger with the new keys: an open after a restart reads what "
            + "is on disk, so only that open proves the swap.",
            cause);

    // The result for a target that already holds this re-key. It syncs the real target's folder first, so a run that
    // follows a swap whose sync failed leaves that swap durable.
    private static SqliteRekeyResult NoOp(LedgerContents target, SqliteRekeyRequest request, RekeyPaths paths)
    {
        try
        {
            SyncTargetFolder(paths, request);
        }
        catch (IOException ex)
        {
            throw NotProvenOnDisk(request, ex);
        }

        return new SqliteRekeyResult
        {
            Performed = false,
            HeadSequence = target.Facts.MaxSequence,
            EventCount = target.DecodedCount,
            StreamKeysRewrapped = 0,
            PriorKeyVersion = request.PriorKeyVersion,
            NewKeyVersion = request.NewKeyVersion,
        };
    }

    // True when an exception is the translated "wrong DB password / not a database" open failure (SQLITE_NOTADB).
    private static bool IsWrongDbKey(Exception ex) =>
        ex is InvalidOperationException { InnerException: SqliteException { SqliteErrorCode: SqliteResultCodes.NotADatabase } };

    // Opens a store under the given keys and reports what it holds IFF it verifies AND decodes every row it stores;
    // returns false on any open/verify/decode failure.
    private static bool TryDescribeUnderKeys(
        SqliteDatabaseOptions options, IKeyProvider? chain, IKeyProvider? payload, IPayloadCodec? codec,
        IClock clock, IIdGenerator ids, CancellationToken cancellationToken, [NotNullWhen(true)] out LedgerContents? contents)
    {
        contents = null;
        try
        {
            LedgerContents read;
            using (var store = new SqliteEventStore(new SqliteConnectionFactory(options), clock, ids,
                payloadCodec: codec, chainKeyProvider: chain, payloadKeyProvider: payload))
            {
                if (!store.VerifyIntegrity().IsValid)
                    return false;
                read = ReadContents(store, cancellationToken);   // forces a full decode under these keys
            }

            SqliteConnection.ClearAllPools();
            if (!read.IsWhole)
                return false;
            contents = read;
            return true;
        }
        catch (Exception ex) when (ex is (InvalidOperationException and not StoreSchemaVersionException) or SqliteException or CryptographicException)
        {
            // A schema this release does not read is not "no match": it propagates, and RekeyAsync names it.
            SqliteConnection.ClearAllPools();
            return false;
        }
    }

    // What a store holds, read on its own connections under its own keys: the replay digest with the count of events it
    // decoded, the stream versions, and the fidelity facts.
    private static LedgerContents ReadContents(SqliteEventStore store, CancellationToken cancellationToken)
    {
        var (decodedCount, digest) = ReplayDigest(store, cancellationToken);
        return new LedgerContents(ReadFidelityFacts(store), decodedCount, digest, ReadStreamVersions(store, cancellationToken));
    }

    // A SHA-256 over every event's identity in sequence order: sequence, id, occurred-at, stream, kind, decoded
    // payload, schema version, and the three nullable causality fields — length-prefixed and null-marked so distinct
    // logical states never collide. The source and target digests must match exactly for the re-key to be faithful;
    // computed by paging (bounded memory) so an arbitrarily large ledger never materializes whole.
    private static (long Count, byte[] Digest) ReplayDigest(SqliteEventStore store, CancellationToken cancellationToken)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        const int pageSize = SqliteEventStore.StreamingReadPageSize;
        long count = 0;
        // Unbounded above, so the digest covers the whole log. Cancellation is checked before each page read.
        // ReadRangePage decodes payloads.
        var pages = SqliteEventStore.KeysetPages(0, () => long.MaxValue, pageSize, (cursor, upper) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return store.ReadRangePage(cursor, upper, pageSize);
        });
        foreach (var page in pages)
        {
            foreach (var e in page)
            {
                count++;
                AppendInt64(sha, e.Sequence);
                AppendString(sha, e.Id);
                AppendString(sha, SqliteEventStore.FormatStoredInstant(e.OccurredAt));
                AppendString(sha, e.StreamId);
                AppendString(sha, e.Kind);
                AppendString(sha, e.Payload);
                AppendInt64(sha, e.SchemaVersion);
                AppendString(sha, e.CorrelationId);
                AppendString(sha, e.CausationId);
                AppendString(sha, e.Metadata);
            }
        }

        return (count, sha.GetHashAndReset());
    }

    // A SHA-256 over every stream's version in stream-id order: each id that has an event or a floor row, then its version
    // as the append path reads it (ReadStreamVersion: the larger of its last event's sequence and its floor). Framed as
    // ReplayDigest frames its fields, so two different lists never hash alike. A stream whose every event was truncated
    // keeps its version only in its floor row (ADR-0120), which the replay digest does not cover.
    private static byte[] ReadStreamVersions(SqliteEventStore store, CancellationToken cancellationToken) => store.ExecuteRead(connection =>
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var streams = connection.CreateCommand();
        // Every stream id the log knows, once each, in BINARY order: those with an event (an index-only scan of
        // ix_events_stream) and those with only a floor row. UNION removes the ids both tables hold.
        streams.CommandText = "SELECT stream_id FROM events UNION SELECT stream_id FROM stream_floors ORDER BY stream_id;";
        using var reader = streams.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var streamId = reader.GetString(0);
            AppendString(sha, streamId);
            AppendInt64(sha, SqliteEventStore.ReadStreamVersion(connection, null, streamId));
        }

        return sha.GetHashAndReset();
    });

    private static void AppendInt64(IncrementalHash sha, long value)
    {
        var buffer = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buffer, value);
        sha.AppendData(buffer);
    }

    private static void AppendString(IncrementalHash sha, string? value)
    {
        if (value is null)
        {
            sha.AppendData([0]);   // null marker (distinct from an empty string, which is [1, 0,0,0,0])
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        var prefix = new byte[5];
        prefix[0] = 1;   // present marker
        BinaryPrimitives.WriteInt32BigEndian(prefix.AsSpan(1), bytes.Length);
        sha.AppendData(prefix);
        sha.AppendData(bytes);
    }

    // The facts a re-key must preserve exactly, beside the replay digest: the migrator's schema cursor, the events
    // `AUTOINCREMENT` high-water (sqlite_sequence, -1 when no row exists yet), the head sequence (MAX), and the count.
    private static FidelityFacts ReadFidelityFacts(SqliteEventStore store) => store.ExecuteRead(connection =>
    {
        long seqHigh, maxSequence, eventCount;
        long userVersion = SqliteMigrator.GetUserVersion(connection);

        using (var c = connection.CreateCommand())
        {
            c.CommandText = "SELECT COALESCE((SELECT seq FROM sqlite_sequence WHERE name = 'events'), -1);";
            seqHigh = Convert.ToInt64(c.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        using (var c = connection.CreateCommand())
        {
            c.CommandText = "SELECT COUNT(*), COALESCE(MAX(sequence), 0) FROM events;";
            using var reader = c.ExecuteReader();
            reader.Read();
            eventCount = reader.GetInt64(0);
            maxSequence = reader.GetInt64(1);
        }

        return new FidelityFacts(userVersion, seqHigh, maxSequence, eventCount);
    });

    // Acquires the single-flight re-key lock beside the real target file: an exclusive (FileShare.None), delete-on-close
    // handle held for the whole pipeline. A held lock file (IOException) means another re-key of this ledger is running;
    // a folder that refuses the file (UnauthorizedAccessException) means this account may not write where the working
    // files go. A crashed run leaves no holder, so the next run re-creates the lock file.
    private static FileStream AcquireRekeyLock(RekeyPaths paths, string targetDataSource)
    {
        try
        {
            return new FileStream(paths.Lock, FileMode.Create, FileAccess.ReadWrite, FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new InvalidOperationException(
                $"RekeyAsync cannot create its working files in '{paths.TargetFolder}', the folder of '{targetDataSource}': "
                + "permission denied. Nothing was changed. Give this account write access to that folder.", ex);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException(
                $"A re-key is already in progress for '{targetDataSource}' (its '{Path.GetFileName(paths.Lock)}' is held). " +
                "Re-key is single-flight and offline. Wait for the running re-key to finish before starting another.", ex);
        }
    }

    // A database file, then its SQLite sidecars: -wal, -shm, -journal.
    private static IEnumerable<string> DatabaseFiles(string path) =>
        [path, SqliteSidecar.WalPath(path), SqliteSidecar.SharedMemoryPath(path), SqliteSidecar.RollbackJournalPath(path)];

    // Removes a database file and its SQLite sidecars, best-effort. Used only on the working partial: a leftover is
    // never placed and is cleared again at the start of the next re-key.
    private static void DeleteDatabaseFiles(string path)
    {
        foreach (var file in DatabaseFiles(path))
            FileCleanup.TryDelete(file);
    }

    private readonly record struct FidelityFacts(long UserVersion, long SeqHigh, long MaxSequence, long EventCount);

    // What one store holds, read under its own keys: the replay digest, the count of events it decoded, the stream
    // versions and the fidelity facts.
    private sealed record LedgerContents(FidelityFacts Facts, long DecodedCount, byte[] Digest, byte[] StreamVersions)
    {
        // The facts DifferencesFrom compares, each by the name a refusal gives it, with its test of equality. They leave
        // out the tombstones of shredded streams (stream_keys rows with no wrapped key) and the idempotency keys. The two
        // hashes are compared in fixed time.
        private static readonly (string Name, Func<LedgerContents, LedgerContents, bool> Equal)[] KeptFacts =
        [
            ("events", (a, b) => CryptographicOperations.FixedTimeEquals(a.Digest, b.Digest)),
            ("stream versions", (a, b) => CryptographicOperations.FixedTimeEquals(a.StreamVersions, b.StreamVersions)),
            ("schema version", (a, b) => a.Facts.UserVersion == b.Facts.UserVersion),
            ("sequence high-water", (a, b) => a.Facts.SeqHigh == b.Facts.SeqHigh),
            ("head sequence", (a, b) => a.Facts.MaxSequence == b.Facts.MaxSequence),
            ("event count", (a, b) => a.Facts.EventCount == b.Facts.EventCount),
        ];

        // Whether the store decoded every row it stores.
        internal bool IsWhole => DecodedCount == Facts.EventCount;

        // The names of the facts in KeptFacts in which this store differs from `source`, in that order; empty when none.
        internal IReadOnlyList<string> DifferencesFrom(LedgerContents source) =>
            [.. KeptFacts.Where(fact => !fact.Equal(this, source)).Select(fact => fact.Name)];
    }
}
