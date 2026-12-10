namespace Metatron.Projections;

/// <summary>
/// A persistent cursor per projection: the highest event sequence the projection has durably folded
/// (Metatron ADR-0008). The catch-up pump reads it on start and advances it page by page, so a
/// projection resumes after a restart instead of refolding the whole log. Names and positions are
/// opaque to Metatron beyond ordering; a position of 0 means "never checkpointed". A projection name must
/// be non-empty and is compared ordinally; a position is never negative.
/// </summary>
public interface ICheckpointStore
{
    /// <summary>The stored position for <paramref name="projectionName"/>, or 0 when none was ever stored.</summary>
    /// <exception cref="ArgumentException"><paramref name="projectionName"/> is null or empty.</exception>
    long GetPosition(string projectionName);

    /// <summary>
    /// Stores <paramref name="position"/> as the checkpoint for <paramref name="projectionName"/>,
    /// replacing any prior value (an upsert — the checkpoint is a replaceable cursor, not history).
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="projectionName"/> is null or empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="position"/> is negative.</exception>
    void SetPosition(string projectionName, long position);
}
