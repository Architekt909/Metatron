namespace Metatron.Projections;

/// <summary>
/// Holds the set of projections to (re)build from the log. Iteration is in <b>registration order</b> — a
/// deterministic, non-hash-ordered sequence — so replay and the oracle are reproducible.
/// </summary>
public sealed class ProjectionRegistry
{
    private readonly List<IProjection> _projections = [];
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);

    /// <summary>Registers <paramref name="projection"/>.</summary>
    /// <returns>This registry, for chaining.</returns>
    /// <exception cref="ArgumentException">A projection with the same <see cref="IProjection.Name"/> exists.</exception>
    public ProjectionRegistry Register(IProjection projection)
    {
        ArgumentNullException.ThrowIfNull(projection);
        if (!_names.Add(projection.Name))
            throw new ArgumentException($"A projection named '{projection.Name}' is already registered.", nameof(projection));
        _projections.Add(projection);
        return this;
    }

    /// <summary>The registered projections, in registration order.</summary>
    public IReadOnlyList<IProjection> Projections => _projections;
}
