namespace Metatron.Sqlite;

/// <summary>
/// The production <see cref="IClock"/>: returns the real wall-clock UTC instant. It lives in the adapter —
/// NOT the pure <c>Metatron</c> core, where wall-clock APIs are banned so replay stays deterministic — so a
/// consumer does not have to hand-write one to append a single event (ADR-0024, superseding ADR-0006's
/// "don't ship these"). For replay and tests, inject a fixed/scripted clock instead (e.g. Metatron.Testing's
/// <c>ManualClock</c>).
/// </summary>
public sealed class SystemClock : IClock
{
    /// <inheritdoc/>
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
