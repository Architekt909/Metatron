using System.Diagnostics.CodeAnalysis;

namespace Metatron.Testing;

/// <summary>A dictionary-backed in-memory <see cref="IConfigStore"/>. Thread-safe.</summary>
public sealed class InMemoryConfigStore : IConfigStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

    /// <inheritdoc/>
    public bool TryGet(string key, [NotNullWhen(true)] out string? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        lock (_gate)
            return _values.TryGetValue(key, out value);
    }

    /// <inheritdoc/>
    public void Set(string key, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(value);
        lock (_gate)
            _values[key] = value;
    }
}
