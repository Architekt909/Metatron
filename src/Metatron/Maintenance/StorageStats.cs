namespace Metatron.Maintenance;

/// <summary>
/// A point-in-time on-disk size + count report for an event store (Metatron ADR-0007), so a consumer can
/// drive size-based retention without reaching into storage. Byte figures reflect what is actually stored
/// (post-compression).
/// </summary>
public sealed record StorageStats
{
    /// <summary>The main database file size in bytes (<c>page_count * page_size</c>).</summary>
    public required long DatabaseFileBytes { get; init; }

    /// <summary>The write-ahead-log sidecar size in bytes, or 0 if absent.</summary>
    public required long WalFileBytes { get; init; }

    /// <summary>The number of events currently retained in the log.</summary>
    public required long EventCount { get; init; }

    /// <summary>The lowest retained <see cref="EventEnvelope.Sequence"/>, or 0 when empty (rises after truncation).</summary>
    public required long LowestSequence { get; init; }

    /// <summary>The highest assigned <see cref="EventEnvelope.Sequence"/>, or 0 when empty.</summary>
    public required long HighestSequence { get; init; }
}
