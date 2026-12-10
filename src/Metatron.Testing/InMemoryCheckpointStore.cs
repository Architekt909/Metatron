using Metatron.Projections;

namespace Metatron.Testing;

/// <summary>
/// A dictionary-backed in-memory <see cref="ICheckpointStore"/> (Metatron ADR-0008). Thread-safe and
/// deterministic, mirroring <c>SqliteCheckpointStore</c> semantics (0 when never stored; set is an upsert)
/// so the catch-up pump can be exercised from the ports alone.
/// </summary>
public sealed class InMemoryCheckpointStore : ICheckpointStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, long> _positions = new(StringComparer.Ordinal);

    /// <inheritdoc/>
    public long GetPosition(string projectionName)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);
        lock (_gate)
            return _positions.TryGetValue(projectionName, out var position) ? position : 0L;
    }

    /// <inheritdoc/>
    public void SetPosition(string projectionName, long position)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        lock (_gate)
            _positions[projectionName] = position;
    }
}
