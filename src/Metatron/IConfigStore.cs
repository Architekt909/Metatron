using System.Diagnostics.CodeAnalysis;

namespace Metatron;

/// <summary>
/// A small string keyed/valued configuration port (Metatron ADR-0001) for foundation-level settings (e.g.
/// the database path, key name). The composition root supplies a concrete store; the core stays unaware of
/// where configuration lives (file, environment, registry, …). Keys are compared ordinally and must be
/// non-empty; values must be non-null.
/// </summary>
public interface IConfigStore
{
    /// <summary>Gets the value for <paramref name="key"/>, returning <see langword="false"/> if unset.</summary>
    /// <exception cref="ArgumentException"><paramref name="key"/> is null or empty.</exception>
    bool TryGet(string key, [NotNullWhen(true)] out string? value);

    /// <summary>Sets the value for <paramref name="key"/>, replacing any earlier value.</summary>
    /// <exception cref="ArgumentException"><paramref name="key"/> is null or empty.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    void Set(string key, string value);
}
