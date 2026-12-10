namespace Metatron.Testing;

/// <summary>
/// A deterministic in-memory <see cref="IClock"/>: starts at a fixed instant and only moves when told. Thread-safe.
/// </summary>
public sealed class ManualClock(DateTimeOffset start) : IClock
{
    // A DateTimeOffset is wider than one atomic write, so an unguarded read racing Advance could see half of each
    // value; the gate makes every read and advance whole.
    private readonly Lock _gate = new();
    private DateTimeOffset _now = start;

    /// <inheritdoc/>
    public DateTimeOffset UtcNow
    {
        get
        {
            lock (_gate)
                return _now;
        }
    }

    /// <summary>Advances the clock by <paramref name="by"/>.</summary>
    public void Advance(TimeSpan by)
    {
        lock (_gate)
            _now = _now.Add(by);
    }
}
