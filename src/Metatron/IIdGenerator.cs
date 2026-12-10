namespace Metatron;

/// <summary>
/// Mints opaque, unique event identifiers. Ids enter the core only through this port so the foundation
/// never calls a non-deterministic factory (<c>Guid.NewGuid</c> is banned in <c>Metatron</c>); a
/// deterministic generator is injected for replay and tests. Metatron ADR-0001.
/// </summary>
public interface IIdGenerator
{
    /// <summary>Returns a new identifier, unique within the lifetime of the log it feeds.</summary>
    string NewId();
}
