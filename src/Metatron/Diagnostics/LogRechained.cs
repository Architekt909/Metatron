using Metatron.Serialization;

namespace Metatron.Diagnostics;

/// <summary>
/// First-class diagnostic record (Metatron ADR-0017): the whole retained log was re-chained under the
/// store's current chain configuration — the sanctioned path for adopting (or rotating) a chain key on
/// an existing database, or for folding a pre-chain prefix into the chain. The consumer appends this to
/// its own log so the re-anchor is auditable, never silent.
/// Metatron publishes no <c>kind</c> for this record: a consumer that appends it registers a kind of its own
/// (e.g. with <see cref="Metatron.Serialization.EventKindRegistry"/>).
/// </summary>
/// <param name="ThroughSequence">The head sequence at the time of the re-chain.</param>
/// <param name="Keyed">Whether the chain is keyed (HMAC) after the re-chain.</param>
public sealed record LogRechained(long ThroughSequence, bool Keyed) : IEvent;
