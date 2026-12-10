namespace Metatron.Maintenance;

/// <summary>
/// The guarded maintenance "door" for an event store (Metatron ADR-0007): the deliberately-separate surface
/// for the rare, powerful operations the everyday append/read ports must never expose — payload rewrite
/// (compaction), log truncation (scavenge), cold-archive export, size introspection, and space reclaim.
/// These relax strict append-only immutability on purpose and only here, in service of bounding an unbounded
/// log (cf. Kafka log compaction, EventStoreDB scavenge). The consumer owns the policy (when/what); Metatron
/// owns the mechanism and the safety guards.
/// </summary>
public interface ICompactionMaintenance
{
    /// <summary>
    /// Replaces the stored payload of the event at <paramref name="sequence"/> in place, preserving its id,
    /// sequence, occurred-at, kind, and schema version. This is the compaction primitive — NOT an append path.
    /// </summary>
    /// <exception cref="InvalidOperationException">No event exists at <paramref name="sequence"/>, or the event is
    /// encrypted and the store has no payload encryption; or a stored chain link from this event (or from a re-chain in
    /// progress below it) to the head does not verify, which the store checks before it signs those events again, and
    /// nothing is written.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="newPayload"/> is null.</exception>
    void RewritePayload(long sequence, string newPayload);

    /// <summary>
    /// Batched compaction with a <b>bounded</b> write-lock hold (Metatron ADR-0086): rewrites many stored payloads with the
    /// same guarantees as <see cref="RewritePayload"/> — each payload re-encoded under its row's stream key and the
    /// configured codec; id, sequence, occurred-at, kind, and schema version preserved (only the payload bytes and
    /// their codec marker change); the chain re-anchored and the head anchor re-committed.
    /// <para>
    /// <b>How it works.</b> A rolling cursor walks the log upward from the lowest rewritten sequence (or from a re-chain
    /// already in progress) to the head, in short transactions sized by <paramref name="options"/>. Each transaction
    /// applies the rewrites its rows reach and recomputes those rows' chain hashes. When a transaction ends below the
    /// head, it also commits an authenticated re-chain marker recording the single point where the updated prefix meets
    /// the not-yet-updated suffix, and <c>VerifyIntegrity</c> steps across exactly that point. The last transaction
    /// reaches the head, re-commits the head anchor, and removes the marker. The whole call therefore re-chains the
    /// suffix once — O(head − lowest rewritten sequence + rewrites) — however many rows it rewrites.
    /// </para>
    /// <para>
    /// <b>Between transactions</b> the write lock is free: appenders proceed, their rows extend the suffix, and the
    /// walk carries them along. A log that verified before the call verifies after every commit. The call as a whole is
    /// NOT atomic: a crash, cancellation, or failure keeps every committed transaction (and any marker it left, which
    /// still verifies) and writes nothing from the one in flight. Call again with the rewrites above
    /// <see cref="PayloadRewriteProgress.LastRewrittenSequence"/> to resume, or with an empty sequence just to finish a
    /// re-chain left in progress. <see cref="RewritePayload"/>, <see cref="RechainLog"/>, and truncation also finish a
    /// pending re-chain as part of their own single transaction.
    /// </para>
    /// <para>
    /// <b>Validation.</b> Sequences must be strictly ascending (which also rules out duplicates) and must name existing
    /// events; no entry or payload may be null. The input is streamed and enumerated only between transactions, never
    /// under the write lock, so a lazy sequence that computes each payload cannot stretch the hold (it must still not
    /// write to this store). An invalid entry, or an exception from the caller's own enumerator, fails the transaction
    /// that reaches it, while earlier transactions stay committed. Memory stays bounded by an internal prefetch of at
    /// most 4,096 rewrites plus one page of rows. A log still carrying rows written before the hash chain existed must be
    /// adopted with <see cref="RechainLog"/> first. A log carries at most one re-chain in progress: a call that finds
    /// its break moved by another store instance or process stops with an <see cref="InvalidOperationException"/>, and
    /// the other walk continues; the log stays consistent either way.
    /// </para>
    /// <para>
    /// Append a <c>Diagnostics.PayloadsRewritten</c> record (or one <c>PayloadRewritten</c> per row) to your log so the
    /// compaction is auditable, never silent.
    /// </para>
    /// </summary>
    /// <param name="rewrites">The (sequence, new payload) pairs, in strictly ascending sequence order. Empty finishes a
    /// pending re-chain, if any, and otherwise does nothing.</param>
    /// <param name="options">The per-transaction row and time budget; <see langword="null"/> uses the defaults.</param>
    /// <param name="progress">Told after each committed transaction, outside the write lock (so it may append).</param>
    /// <param name="cancellationToken">Checked before each transaction begins — never mid-transaction.</param>
    /// <returns>The committed totals for the whole call.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="rewrites"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> has fewer than 1 row per transaction, or
    /// a negative duration other than <see cref="Timeout.InfiniteTimeSpan"/>.</exception>
    /// <exception cref="ArgumentException">An entry or its payload is null, or sequences are not strictly ascending.</exception>
    /// <exception cref="InvalidOperationException">A sequence names no event; the log has pre-chain rows; another bounded
    /// re-chain is in progress; a rewritten event is encrypted and the store has no payload encryption; or the stored
    /// chain link of an event the transaction would sign again, or the re-chain marker, does not verify.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled between transactions.</exception>
    PayloadRewriteProgress RewritePayloads(
        IEnumerable<PayloadRewrite> rewrites,
        PayloadRewriteOptions? options = null,
        IProgress<PayloadRewriteProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Physically removes every event with <c>sequence &lt; <paramref name="keepFromSequence"/></c>. Refuses
    /// unless <paramref name="coveredThroughSequence"/> — the lowest snapshot watermark across the consumer's
    /// projections — proves the removed range is recoverable from a snapshot, i.e.
    /// <c><paramref name="coveredThroughSequence"/> &gt;= <paramref name="keepFromSequence"/> - 1</c>.
    /// <para>
    /// <b>This overload is consumer-asserted (Metatron ADR-0070):</b> Metatron checks only the numeric
    /// inequality — it trusts that <paramref name="coveredThroughSequence"/> reflects snapshots that actually
    /// exist. An inflated value bypasses the guard and irreversibly deletes uncovered history. Use it only when
    /// you have already proven coverage yourself; otherwise prefer the snapshot-verified overload
    /// <see cref="TruncateBelow(long, IReadOnlyCollection{string})"/>, which reads the
    /// snapshot rows before deleting.
    /// </para>
    /// </summary>
    /// <returns>The number of events removed.</returns>
    /// <exception cref="InvalidOperationException">The covering-snapshot guard is not satisfied; or, when an event lies
    /// below <paramref name="keepFromSequence"/>, the stored chain link of an event it keeps does not verify, which the
    /// store checks before it signs the kept events again, and nothing is removed.</exception>
    long TruncateBelow(long keepFromSequence, long coveredThroughSequence);

    /// <summary>
    /// The snapshot-verified truncation (Metatron ADR-0070): physically removes every event with
    /// <c>sequence &lt; <paramref name="keepFromSequence"/></c>, but only after confirming that each projection in
    /// <paramref name="coveredProjections"/> actually has a snapshot covering through at least
    /// <c><paramref name="keepFromSequence"/> - 1</c> — reading the snapshot rows, never trusting a caller-asserted
    /// number. The irreversible delete is the highest-stakes maintenance op, so this proves the dropped prefix is
    /// reconstructable before destroying it (mirrors ADR-0048 on the read side). Name every projection that must
    /// survive the truncation; if any is missing or under-covered, nothing is deleted and it refuses, naming the
    /// offending projection. When the truncation drops nothing (<paramref name="keepFromSequence"/> &lt;= 1), no
    /// coverage is required.
    /// </summary>
    /// <returns>The number of events removed.</returns>
    /// <exception cref="System.ArgumentNullException"><paramref name="coveredProjections"/> is null.</exception>
    /// <exception cref="System.ArgumentException"><paramref name="coveredProjections"/> is empty (no coverage to
    /// verify), or contains a null or empty projection name.</exception>
    /// <exception cref="InvalidOperationException">A named projection is not snapshot-covered through
    /// <c><paramref name="keepFromSequence"/> - 1</c>; nothing was deleted.</exception>
    long TruncateBelow(long keepFromSequence, IReadOnlyCollection<string> coveredProjections);

    /// <summary>
    /// Exports events with <c><paramref name="fromSequence"/> &lt;= sequence &lt;= <paramref name="toSequence"/></c>
    /// to a portable, compressed NDJSON archive file beside the database, so a range can be boxed up before it
    /// is truncated ("archive then drop"). The archive is read-only history (sequences are immutable global
    /// positions, never re-appended) and is re-readable via the adapter's segment reader.
    /// <para>
    /// The archive is <b>plaintext</b> (NDJSON+zstd of the decoded events) by design (ADR-0018):
    /// payload-encryption keys live in the machine's OS keystore and never travel with an archive,
    /// so a self-encrypting archive would be unreadable the moment it moves. Therefore, when the store is encrypted
    /// at rest (the database file is encrypted, or payload encryption is enabled, or both), exporting would silently
    /// turn encrypted-at-rest data into a readable file, so it is refused unless
    /// <paramref name="allowPlaintextExport"/> is set, an explicit acknowledgement that
    /// the caller will protect the archive itself (e.g. age, gpg, an encrypted volume). On an unencrypted store
    /// the flag is irrelevant. (Already-shredded rows export as the shredded marker regardless.)
    /// </para>
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The store is encrypted at rest (its file, its payloads, or both) and <paramref name="allowPlaintextExport"/> is
    /// <c>false</c>; the store was opened read-only; or the range's NDJSON would be longer than the largest segment the
    /// adapter's segment reader restores.
    /// </exception>
    /// <exception cref="System.ArgumentException">The store's data source is not a plain file path the archive can be
    /// named from (the SQLite adapter refuses a <c>file:</c> URI other than an in-memory one); no file was created.
    /// </exception>
    /// <exception cref="System.IO.IOException">A file at the archive's name does not hold exactly the events this call
    /// exported, or cannot be read as an archive (the file is left unchanged); the staging file cannot be created or
    /// read back; the archive cannot be published or its folder entry synced; an archive already at the name that holds
    /// exactly these events cannot be flushed to stable storage; or the operating system refused access to the database
    /// file.
    /// </exception>
    /// <exception cref="System.IO.InvalidDataException">A stored payload of the range cannot be decoded.</exception>
    /// <exception cref="StoreBusyException">Another connection held a lock that reading the range needed.</exception>
    /// <exception cref="ObjectDisposedException">The store was disposed.</exception>
    /// <exception cref="System.Data.Common.DbException">The database reported an error that none of the entries above
    /// translates, such as a damaged file.</exception>
    /// <exception cref="Exception">Any other exception from reading the range's events, such as one the payload key
    /// provider throws, propagates unchanged.</exception>
    ArchiveResult ArchiveSegment(long fromSequence, long toSequence, bool allowPlaintextExport = false);

    /// <summary>Reports on-disk size and event-count totals, to drive a size-based retention trigger.</summary>
    StorageStats GetStorageStats();

    /// <summary>Reports per-stream event counts and stored payload bytes, to drive per-stream retention.</summary>
    IReadOnlyList<StreamSize> GetStreamSizes();

    /// <summary>
    /// Returns freed pages to the OS after truncation — compacts the database file and checkpoints the WAL.
    /// Run this after <see cref="TruncateBelow(long, long)"/> to actually reclaim disk; truncation alone only frees pages
    /// for reuse within the file.
    /// </summary>
    /// <exception cref="StoreBusyException">A truncating checkpoint reported the write-ahead log busy, because another
    /// connection was reading it or running its own checkpoint, so it was not truncated; or another connection held the
    /// write lock the compaction needed.</exception>
    /// <exception cref="InvalidOperationException">The store was opened read-only, or durable replication is running.
    /// </exception>
    /// <exception cref="System.IO.IOException">The operating system refused access to the database file.</exception>
    /// <exception cref="ObjectDisposedException">The store was disposed.</exception>
    /// <exception cref="System.Data.Common.DbException">The database reported an error that none of the entries above
    /// translates, such as a full disk.</exception>
    void Reclaim();

    /// <summary>
    /// Crypto-shredding (Metatron ADR-0018): destroys the wrapped data key for <paramref name="scope"/>
    /// (the stream id, in the default scope model), leaving a tombstone. The encrypted payload bytes stay
    /// in the log — append-only and the ADR-0017 chain remain intact — but their meaning is gone forever:
    /// reads return the defined shredded marker, and NEW appends to the scope fail closed (a forgotten
    /// stream must not quietly accumulate new secrets — use a new stream). Append the
    /// <c>Diagnostics.StreamKeyShredded</c> record to your log so the forgetting is itself auditable.
    /// <para>
    /// <b>Erasure scope (Metatron ADR-0061).</b> This always destroys the local in-database key. It routes to
    /// the best available erasure: when the scope was wrapped under an external, revocable key-encryption key
    /// (the payload key provider is an <c>IRevocableKeyProvider</c> that can revoke), it also revokes that
    /// external key, so the erasure propagates to every copy (WAL, replicas, backups). When the provider
    /// cannot revoke, or the scope has no escrowed external key, this is a local-only shred — deliberately not
    /// an error: copies keep their own wrapped key and stay decryptable. To require propagation and fail loud
    /// when it is unavailable (never a silent local-only downgrade), call <see cref="RevokeScopeKey"/>.
    /// </para>
    /// Honest positioning, as the ADR states it: the European Data Protection Board's 2025 guidance says
    /// encrypted personal data is still personal data — key destruction alone may not fully satisfy erasure
    /// under the EU General Data Protection Regulation. Crypto-shredding is defense-in-depth;
    /// <see cref="RewritePayload"/> remains the hard-delete companion. Metatron provides mechanism, never
    /// compliance claims.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="scope"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="scope"/> fails <see cref="EventData.ValidateStreamId"/>.
    /// Nothing is changed.</exception>
    /// <exception cref="InvalidOperationException">The store has no payload encryption configured.</exception>
    void ShredStreamKey(string scope);

    /// <summary>
    /// Propagating crypto-erasure (Metatron ADR-0061): destroys the local in-database key for
    /// <paramref name="scope"/> AND revokes its external key-encryption key, so the scope's payloads become
    /// cryptographically unrecoverable in every copy of the data — the live database, the WAL, replicas, and
    /// any backup or pre-erasure snapshot — not just the local database a <see cref="ShredStreamKey"/> reaches.
    /// This is the explicit, fail-loud companion to <see cref="ShredStreamKey"/>: it is named for the mechanism
    /// (revoking a key), never a regulation, and it makes NO compliance claim (the same honest positioning as
    /// <see cref="ShredStreamKey"/>). Reads of the scope return the defined shredded marker and new appends
    /// fail closed, exactly as for a local shred. The external revoke is idempotent, so a call retried after a
    /// transient backing-store failure converges.
    /// <para>
    /// Requires the configured payload key provider to be a revocable <c>IRevocableKeyProvider</c> (e.g. a
    /// <c>DelegateKeyProvider</c> wired to a KMS/vault with a destroy delegate, or an OS-keystore provider) AND
    /// the scope to have been written under that revocable configuration (so an external key is escrowed for
    /// it). When either is not true the call fails loud with a <see cref="RevocationNotSupportedException"/>,
    /// without shredding anything — it never silently downgrades to a local-only shred. Use
    /// <see cref="ShredStreamKey"/> for local self-contained shredding.
    /// </para>
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="scope"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="scope"/> fails <see cref="EventData.ValidateStreamId"/>.
    /// Nothing is changed.</exception>
    /// <exception cref="InvalidOperationException">The store has no payload encryption configured.</exception>
    /// <exception cref="RevocationNotSupportedException">
    /// The payload key provider cannot revoke, or the scope has no escrowed external key — so propagating
    /// erasure is unavailable. Nothing was shredded; fall back to <see cref="ShredStreamKey"/> deliberately if
    /// a local-only shred is acceptable.
    /// </exception>
    void RevokeScopeKey(string scope);

    /// <summary>
    /// Crypto-shredding of a subset of one stream (Metatron ADR-0103): destroys the data key of the pair
    /// (<paramref name="streamId"/>, <paramref name="keyScope"/>), leaving a tombstone. Exactly the events appended
    /// with that <see cref="EventData.KeyScope"/> in that stream become unreadable: reads return the defined shredded
    /// marker, the rest of the stream and every other label stay readable, and new appends under the pair fail
    /// closed. The events table is not touched, so the chain still verifies and replay-to-sequence stays exact.
    /// Shredding the whole stream with <see cref="ShredStreamKey"/> also forgets every label of that stream, because
    /// each label's key is wrapped under the stream's key; the reverse is not true.
    /// <para>
    /// A pair that holds no events is still sealed against future appends, and that seal is confined to the pair; a
    /// repeated shred is safe. As for <see cref="ShredStreamKey"/>, when the pair was wrapped under an external revocable
    /// key-encryption key this also revokes that key, so the erasure reaches every copy of the data, and a failed
    /// revocation throws after the local shred is durable: run the call again to finish it.
    /// </para>
    /// Append the <c>Diagnostics.StreamKeyShredded</c> record to your log so the forgetting is auditable.
    /// </summary>
    /// <param name="streamId">The stream that holds the events.</param>
    /// <param name="keyScope">The label the events were appended under (see <see cref="EventData.ValidateKeyScope"/>).</param>
    /// <exception cref="ArgumentException"><paramref name="streamId"/> is null, empty or whitespace, or fails
    /// <see cref="EventData.ValidateStreamId"/>, or <paramref name="keyScope"/> is not a valid label. Nothing is
    /// changed.</exception>
    /// <exception cref="InvalidOperationException">The store has no payload encryption configured.</exception>
    void ShredKeyScope(string streamId, string keyScope);

    /// <summary>
    /// Propagating erasure of a subset of one stream (Metatron ADR-0061, ADR-0103): destroys the local data key of
    /// the pair (<paramref name="streamId"/>, <paramref name="keyScope"/>) AND revokes its external key-encryption key,
    /// so those events are unrecoverable in every copy of the data, including a backup taken before the erasure. The
    /// explicit, fail-loud companion to <see cref="ShredKeyScope"/>: when the provider cannot revoke, or the pair has no
    /// escrowed external key, it throws without shredding anything. A call retried after a revocation failure converges.
    /// </summary>
    /// <param name="streamId">The stream that holds the events.</param>
    /// <param name="keyScope">The label the events were appended under (see <see cref="EventData.ValidateKeyScope"/>).</param>
    /// <exception cref="ArgumentException"><paramref name="streamId"/> is null, empty or whitespace, or fails
    /// <see cref="EventData.ValidateStreamId"/>, or <paramref name="keyScope"/> is not a valid label. Nothing is
    /// changed.</exception>
    /// <exception cref="InvalidOperationException">The store has no payload encryption configured.</exception>
    /// <exception cref="RevocationNotSupportedException">The provider cannot revoke, or the pair has no escrowed external
    /// key. Nothing was shredded.</exception>
    void RevokeKeyScope(string streamId, string keyScope);

    /// <summary>
    /// Re-chains the entire retained log from genesis under the store's current chain configuration
    /// (Metatron ADR-0017), in one transaction. This is the sanctioned adoption/rotation path: a
    /// database whose rows were chained unkeyed (or written before the chain existed) cannot otherwise
    /// be verified under a newly-supplied chain key — the chain stores no per-row mode marker, so
    /// verification recomputes every row with one configuration. Run once after constructing the store
    /// with the new <c>chainKeyProvider</c>; afterwards full-log <c>VerifyIntegrity()</c> passes under
    /// that key and any pre-chain prefix becomes chained. Append the <c>Diagnostics.LogRechained</c>
    /// record to your log so the re-anchor is auditable, never silent. O(retained log).
    /// </summary>
    void RechainLog();
}
