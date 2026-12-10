using Metatron.Serialization;

namespace Metatron.Diagnostics;

/// <summary>
/// A first-class record that an event's stored payload was rewritten in place by compaction (Metatron
/// ADR-0007) — the deliberate, audited relaxation of append-only immutability. A consumer appends this to its
/// own log/trace so compaction is observable and the oracle stays honest about it.
/// Metatron publishes no <c>kind</c> for this record: a consumer that appends it registers a kind of its own
/// (e.g. with <see cref="Metatron.Serialization.EventKindRegistry"/>).
/// </summary>
/// <param name="Sequence">The sequence of the rewritten event.</param>
/// <param name="Reason">A human-diagnostic description of why it was rewritten.</param>
public sealed record PayloadRewritten(long Sequence, string Reason) : IEvent;
