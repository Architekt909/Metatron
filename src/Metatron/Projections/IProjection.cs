namespace Metatron.Projections;

/// <summary>
/// A read model folded deterministically from the event stream. Stateful: it owns its derived state
/// (in-memory or external, e.g. a SQLite table) and is fully rebuildable by <see cref="Reset"/> followed by
/// replaying events in ascending sequence order through <see cref="Apply"/>. Rebuildability is what makes
/// the log the single source of truth and powers replay-to-sequence and the replay oracle
/// (Metatron ADR-0001 / ADR-0002).
/// </summary>
public interface IProjection
{
    /// <summary>Stable identifier for registration and diagnostics.</summary>
    string Name { get; }

    /// <summary>The highest event sequence folded into the current state; 0 when empty.</summary>
    long Position { get; }

    /// <summary>Clears all derived state, returning the projection to its empty initial form.</summary>
    void Reset();

    /// <summary>
    /// Folds one event into the state. Must be deterministic and is always applied in ascending
    /// <see cref="EventEnvelope.Sequence"/> order; implementations advance <see cref="Position"/> to the
    /// applied event's sequence.
    /// </summary>
    void Apply(EventEnvelope @event);
}
