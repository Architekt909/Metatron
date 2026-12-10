using System.Diagnostics.CodeAnalysis;

namespace Metatron;

/// <summary>
/// Thrown by <see cref="IEventWriter.Append(EventData, long)"/> when the stream's actual version no
/// longer matches the caller's expectation — another writer appended first (Metatron ADR-0013).
/// Carries the stream and both versions so the caller can reload fresh state and retry; retry policy
/// is deliberately the consumer's: Metatron has no built-in retry.
/// </summary>
[SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
    Justification = "Deliberate: this exception must always carry (StreamId, expected, actual): a parameterless "
        + "or message-only instance would be meaningless and un-actionable for retry logic.")]
public sealed class ConcurrencyException : InvalidOperationException
{
    /// <summary>Creates the mismatch error for <paramref name="streamId"/>.</summary>
    public ConcurrencyException(string streamId, long expectedStreamVersion, long actualStreamVersion)
        : base($"Stream '{streamId}' is at version {actualStreamVersion}, not the expected {expectedStreamVersion}: another writer appended first.")
    {
        StreamId = streamId;
        ExpectedStreamVersion = expectedStreamVersion;
        ActualStreamVersion = actualStreamVersion;
    }

    /// <summary>The stream whose version check failed.</summary>
    public string StreamId { get; }

    /// <summary>The version — the global sequence of the stream's last event, not a count (ADR-0033) — the caller expected.</summary>
    public long ExpectedStreamVersion { get; }

    /// <summary>The version — the global sequence of the stream's last event, not a count (ADR-0033) — the stream was actually at.</summary>
    public long ActualStreamVersion { get; }
}
