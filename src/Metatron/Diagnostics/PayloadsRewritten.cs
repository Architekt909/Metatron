using Metatron.Serialization;

namespace Metatron.Diagnostics;

/// <summary>
/// A first-class record that a batch of stored payloads was rewritten in place by batched compaction (Metatron
/// ADR-0086) — the one-record companion to <see cref="PayloadRewritten"/> for a rewrite of many rows, so auditing
/// a large compaction does not append one diagnostic per row. A consumer appends this to its own log so the
/// compaction is observable, never silent.
/// Metatron publishes no <c>kind</c> for this record: a consumer that appends it registers a kind of its own
/// (e.g. with <see cref="Metatron.Serialization.EventKindRegistry"/>).
/// </summary>
/// <param name="FromSequence">The lowest rewritten sequence.</param>
/// <param name="ThroughSequence">The highest rewritten sequence.</param>
/// <param name="Count">How many payloads were rewritten (the rows in the range that were not rewritten are untouched).</param>
/// <param name="Reason">A human-diagnostic description of why they were rewritten.</param>
public sealed record PayloadsRewritten(long FromSequence, long ThroughSequence, long Count, string Reason) : IEvent;
