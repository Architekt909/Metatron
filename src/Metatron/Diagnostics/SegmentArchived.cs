using Metatron.Serialization;

namespace Metatron.Diagnostics;

/// <summary>
/// A first-class record that a contiguous log range was exported to a cold archive (Metatron ADR-0007)
/// before truncation, so "archive then drop" leaves an auditable trail.
/// Metatron publishes no <c>kind</c> for this record: a consumer that appends it registers a kind of its own
/// (e.g. with <see cref="Metatron.Serialization.EventKindRegistry"/>).
/// </summary>
/// <param name="FromSequence">The lowest sequence archived (inclusive).</param>
/// <param name="ToSequence">The highest sequence archived (inclusive).</param>
/// <param name="Path">The archive file path.</param>
public sealed record SegmentArchived(long FromSequence, long ToSequence, string Path) : IEvent;
