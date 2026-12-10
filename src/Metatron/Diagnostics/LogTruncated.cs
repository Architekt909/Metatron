using Metatron.Serialization;

namespace Metatron.Diagnostics;

/// <summary>
/// A first-class record that events below a watermark were physically removed by scavenge (Metatron
/// ADR-0007). A consumer appends this so truncation is observable and auditable, never silent.
/// Metatron publishes no <c>kind</c> for this record: a consumer that appends it registers a kind of its own
/// (e.g. with <see cref="Metatron.Serialization.EventKindRegistry"/>).
/// </summary>
/// <param name="KeepFromSequence">The lowest sequence retained; everything below it was removed.</param>
/// <param name="RemovedCount">How many events were removed.</param>
public sealed record LogTruncated(long KeepFromSequence, long RemovedCount) : IEvent;
