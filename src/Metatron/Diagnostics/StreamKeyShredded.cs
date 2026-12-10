using Metatron.Serialization;

namespace Metatron.Diagnostics;

/// <summary>
/// First-class diagnostic record (Metatron ADR-0018): a stream scope's data key was destroyed —
/// crypto-shredding made its payloads permanently unreadable. The consumer appends this to its own log
/// so the forgetting is itself auditable, never silent (and, chained per ADR-0017, provable).
/// Metatron publishes no <c>kind</c> for this record: a consumer that appends it registers a kind of its own
/// (e.g. with <see cref="Metatron.Serialization.EventKindRegistry"/>).
/// </summary>
/// <param name="Scope">The shredded key scope (the stream id, in the default scope model).</param>
public sealed record StreamKeyShredded(string Scope) : IEvent;
