namespace Metatron.Sqlite;

/// <summary>
/// The production <see cref="IIdGenerator"/>: mints a UUIDv7 (<see cref="System.Guid.CreateVersion7()"/>) per
/// event — globally unique AND time-ordered, so ids sort by creation order. It lives in the adapter — NOT the
/// pure <c>Metatron</c> core, where <c>Guid.NewGuid</c> is banned so replay stays deterministic — so a
/// consumer does not have to hand-write one to append a single event (ADR-0024, superseding ADR-0006's
/// "don't ship these"). For replay and tests, inject a deterministic generator instead (e.g.
/// Metatron.Testing's <c>MonotonicIdGenerator</c>).
/// </summary>
public sealed class GuidIdGenerator : IIdGenerator
{
    /// <inheritdoc/>
    public string NewId() => Guid.CreateVersion7().ToString();
}
