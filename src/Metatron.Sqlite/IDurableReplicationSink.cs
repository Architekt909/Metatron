namespace Metatron.Sqlite;

/// <summary>
/// Durable destination for the encrypted store's physical bytes (Metatron ADR-0029) — the substrate-level port
/// the replication pump ships to and that <see cref="SqliteEventStore.RestoreFromArchiveAsync"/> reads back. It deals
/// in opaque byte segments, never <c>EventEnvelope</c>s: shipping the physical SQLite file/WAL bytes preserves
/// at-rest encryption (ADR-0018) and the tamper-evident chain (hashed over the stored ciphertext, ADR-0017)
/// byte-for-byte, whereas a logical event sink would re-chain on restore and leak plaintext. So this is a
/// substrate concern living in <c>Metatron.Sqlite</c>, and the pure core never sees these bytes.
/// </summary>
/// <remarks>
/// <para>
/// The unit is a <b>generation</b>: a base snapshot of the database file plus the run of write-ahead-log frame
/// bytes produced after it, until the next checkpoint resets the WAL and opens a new generation. A
/// <c>generation</c> id is an opaque string the pump mints to be <b>ordinal-sortable</b> (ascending
/// = oldest→newest) and <b>safe as a path segment</b> (a file-backed sink may use it as a directory name);
/// implementations must reject one that is not (fail closed, never traverse).
/// </para>
/// <para>
/// Restore reconstructs the database from the newest generation that has a base and is complete (a generation with no
/// manifest must reach the head the nearest older manifest records, see <see cref="ReadManifestAsync"/>): it stages the
/// base bytes as a
/// database file and the concatenated frame bytes as its <c>-wal</c>, lets SQLite apply them and folds them into that
/// one file, so frame bytes must be readable back concatenated in the exact order they were appended. Implementations
/// should make a put/append durable before the returned task completes.
/// </para>
/// </remarks>
public interface IDurableReplicationSink
{
    /// <summary>
    /// Stores (replacing any prior content for that generation) the base database snapshot that opens
    /// <paramref name="generation"/>, reading it from <paramref name="snapshot"/> until end-of-stream. Called
    /// once per generation, before any frames for it. The base is streamed rather than handed over as one
    /// array (Metatron ADR-0072): a full-sized database has no ~2 GB / Large-Object-Heap ceiling, and the
    /// source reads it off the write gate, so implementations should copy in bounded chunks (e.g.
    /// <see cref="Stream.CopyToAsync(Stream, CancellationToken)"/>) and never materialize the whole snapshot.
    /// The caller owns and disposes <paramref name="snapshot"/> after this returns.
    /// </summary>
    Task PutBaseAsync(string generation, Stream snapshot, CancellationToken cancellationToken = default);

    /// <summary>
    /// Appends a contiguous run of physical WAL bytes to <paramref name="generation"/>, in shipping order.
    /// Concatenating every appended run for a generation must reproduce its <c>-wal</c> bytes exactly. Frames
    /// stay an in-memory segment (not a <see cref="Stream"/> like the base): a run is bounded by the
    /// rotation threshold and is captured under the store's write gate before it ships, so there is no
    /// unbounded array to stream here (ADR-0072).
    /// </summary>
    Task AppendFramesAsync(string generation, ReadOnlyMemory<byte> frames, CancellationToken cancellationToken = default);

    /// <summary>
    /// The generations present, in ascending (oldest-first) order; the last is the newest. Empty when nothing
    /// has been replicated yet (a fresh restore target).
    /// </summary>
    Task<IReadOnlyList<string>> ListGenerationsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a readable stream over the base snapshot bytes for <paramref name="generation"/>, or
    /// <see langword="null"/> if it has none. Return a base only once its whole snapshot is stored: a first put that failed
    /// or was cut off before then must leave none. A put can still fail after it stored the whole snapshot (for example,
    /// when making it durable), and then this may return it. Streamed so restore copies a full-sized base in bounded
    /// chunks (no whole-file array, ADR-0072). The caller owns and disposes the returned stream.
    /// </summary>
    Task<Stream?> OpenBaseAsync(string generation, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every appended frame byte for <paramref name="generation"/>, concatenated in append order
    /// (an empty array when none were appended).
    /// </summary>
    Task<byte[]> ReadFramesAsync(string generation, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records the completeness watermark for <paramref name="generation"/>: the highest event sequence a full
    /// restore of it must reach, and the write-ahead log bytes shipped for it so far
    /// (<see cref="ReplicationManifest.CommittedWalBytes"/>) (Metatron ADR-0053). Persist every
    /// property of <paramref name="manifest"/>. Optional: the default is a no-op, but a sink that does not
    /// persist it forfeits the incomplete-restore fail-closed guard, and the floor that passes over a restarted
    /// generation's base taken before its frames: a base-only or frame-lost restore would not be detected and could come
    /// up at an older, internally-consistent state. Implement it (and
    /// <see cref="ReadManifestAsync"/>) to gain that protection. Persist it as durably as the base/frames.
    /// </summary>
    Task PutManifestAsync(string generation, ReplicationManifest manifest, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    /// <summary>
    /// The recorded <see cref="ReplicationManifest"/> for <paramref name="generation"/>, or <see langword="null"/>
    /// when the sink persists none. A null makes restore proceed without the manifest's checks, holding the generation
    /// only to the floor an older generation's manifest records; that is distinct from a manifest that is present and
    /// shows the restored head fell short, which fails closed (ADR-0053).
    /// </summary>
    Task<ReplicationManifest?> ReadManifestAsync(string generation, CancellationToken cancellationToken = default) =>
        Task.FromResult<ReplicationManifest?>(null);
}
