namespace Metatron.Sqlite;

/// <summary>
/// The per-generation completeness watermark a durable replication sink records (Metatron ADR-0053, building on
/// ADR-0029): what a complete restore of that generation must reach. Restore fails closed when the database it
/// reconstructs falls short of it, the signal that a generation's WAL frames were lost or only its base was restored,
/// which would otherwise come up as an older but internally consistent state that
/// <see cref="SqliteEventStore.VerifyIntegrity(long, long)"/> accepts.
/// </summary>
public sealed record ReplicationManifest
{
    /// <summary>
    /// The highest event sequence the generation covers once its base and all its appended frames are applied.
    /// </summary>
    public required long HeadSequence { get; init; }

    /// <summary>
    /// The write-ahead log bytes the generation's frames held when the manifest was written: the length its frames file
    /// had then. <see langword="null"/> in a manifest an earlier version wrote.
    /// </summary>
    public long? CommittedWalBytes { get; init; }
}
