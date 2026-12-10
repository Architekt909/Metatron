namespace Metatron.Projections;

/// <summary>
/// The deterministic functional fold over an event stream — the in-memory primitive behind replay. Useful
/// for projections whose state is a value (as opposed to external/stateful ones built via
/// <see cref="IProjection"/> + <see cref="Replayer"/>).
/// </summary>
public static class Fold
{
    /// <summary>Folds <paramref name="events"/> into a final state, starting from <paramref name="initial"/>.</summary>
    public static TState Replay<TState>(TState initial, IEnumerable<EventEnvelope> events, Func<TState, EventEnvelope, TState> apply)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(apply);

        var state = initial;
        foreach (var @event in events)
            state = apply(state, @event);
        return state;
    }
}
