using System.Diagnostics.CodeAnalysis;

namespace Metatron.Projections;

/// <summary>
/// A refused rebuild, carrying the projection, the requested sequence and the lowest retained sequence (Metatron
/// ADR-0009). A dedicated type so consumers can map "beyond retained history" to a structured response (an MCP
/// marker, a not-available result) by catching precisely: catching the broader
/// <see cref="InvalidOperationException"/> would also swallow unrelated failures such as codec
/// misconfiguration. Derives from <see cref="InvalidOperationException"/>, so an existing <c>catch</c> of the
/// base type still catches it. The <see cref="Replayer"/> members that throw it name their conditions.
/// </summary>
[SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
    Justification = "Deliberate: this exception must always carry (projection, requested sequence, retention floor): "
        + "a bare instance would defeat the structured-response mapping it exists to enable.")]
public sealed class TruncatedHistoryException : InvalidOperationException
{
    /// <summary>Creates the guard failure for <paramref name="projectionName"/>.</summary>
    public TruncatedHistoryException(string projectionName, long requestedSequence, long firstRetainedSequence, string message)
        : base(message)
    {
        ProjectionName = projectionName;
        RequestedSequence = requestedSequence;
        FirstRetainedSequence = firstRetainedSequence;
    }

    /// <summary>The projection whose rebuild was refused.</summary>
    public string ProjectionName { get; }

    /// <summary>The sequence the caller asked to rebuild to.</summary>
    public long RequestedSequence { get; }

    /// <summary>The lowest sequence still retained in the log (0 when the log holds no events).</summary>
    public long FirstRetainedSequence { get; }
}
