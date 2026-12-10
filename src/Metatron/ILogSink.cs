namespace Metatron;

/// <summary>Severity of an <see cref="ILogSink"/> entry.</summary>
public enum LogLevel
{
    /// <summary>Verbose diagnostic detail.</summary>
    Debug,

    /// <summary>Normal operational information.</summary>
    Info,

    /// <summary>A recoverable concern worth surfacing.</summary>
    Warning,

    /// <summary>A failure.</summary>
    Error,
}

/// <summary>
/// The foundation's structured diagnostic-logging port (Metatron ADR-0001). The core writes operational
/// diagnostics here instead of touching <c>Console</c> (banned); the composition root supplies a concrete
/// sink. Distinct from the event log (system of record) and the NDJSON trace (event projection).
/// </summary>
public interface ILogSink
{
    /// <summary>Records a diagnostic entry, optionally with an associated <paramref name="exception"/>.</summary>
    void Log(LogLevel level, string message, Exception? exception = null);
}
