using System.Globalization;

namespace Metatron.Testing;

/// <summary>
/// A deterministic in-memory <see cref="IIdGenerator"/>: monotonically increasing prefixed ids. Thread-safe: concurrent
/// callers never receive the same id.
/// </summary>
public sealed class MonotonicIdGenerator(string prefix = "evt-") : IIdGenerator
{
    private long _n;

    /// <inheritdoc/>
    public string NewId() => prefix + Interlocked.Increment(ref _n).ToString(CultureInfo.InvariantCulture);
}
