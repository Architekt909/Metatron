using Metatron.Serialization;

namespace Metatron.Diagnostics;

/// <summary>
/// A first-class record that a projection snapshot was taken (Metatron ADR-0007), so the acceleration that
/// truncation depends on is observable in the trace.
/// Metatron publishes no <c>kind</c> for this record: a consumer that appends it registers a kind of its own
/// (e.g. with <see cref="Metatron.Serialization.EventKindRegistry"/>).
/// </summary>
/// <param name="ProjectionName">The projection the snapshot belongs to.</param>
/// <param name="ThroughSequence">The watermark the snapshot covers.</param>
public sealed record SnapshotTaken(string ProjectionName, long ThroughSequence) : IEvent;
