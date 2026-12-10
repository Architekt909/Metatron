namespace Metatron;

/// <summary>
/// Supplies the current instant to the deterministic core. Time enters the foundation only through this
/// port so that folds, scoring, and the replay oracle stay reproducible — never via wall-clock APIs,
/// which are banned in <c>Metatron</c>. A fixed or scripted clock is injected for replay and tests.
/// Metatron ADR-0001 / ADR-0002.
/// </summary>
public interface IClock
{
    /// <summary>The current UTC instant, as decided by the injected implementation.</summary>
    DateTimeOffset UtcNow { get; }
}
