namespace Metatron.Testing;

/// <summary>An in-memory <see cref="ILogSink"/> that captures entries for assertion. Thread-safe.</summary>
public sealed class InMemoryLogSink : ILogSink
{
    private readonly Lock _gate = new();
    private readonly List<LogEntry> _entries = [];

    /// <summary>The captured entries, in order.</summary>
    public IReadOnlyList<LogEntry> Entries
    {
        get
        {
            lock (_gate)
                return [.. _entries];
        }
    }

    /// <inheritdoc/>
    public void Log(LogLevel level, string message, Exception? exception = null)
    {
        lock (_gate)
            _entries.Add(new LogEntry(level, message, exception));
    }

    /// <summary>A captured log entry.</summary>
    public sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);
}
