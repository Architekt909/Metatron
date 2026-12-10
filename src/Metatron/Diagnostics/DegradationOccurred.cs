using Metatron.Serialization;

namespace Metatron.Diagnostics;

/// <summary>
/// A first-class record that the system <b>degraded rather than crashed</b> — e.g. the event sink failed to
/// write an event (ADR-0002 #5). Recorded and observable so robustness is testable, never silent.
/// Metatron publishes no <c>kind</c> for this record: a consumer that appends it registers a kind of its own
/// (e.g. with <see cref="Metatron.Serialization.EventKindRegistry"/>).
/// </summary>
/// <param name="Component">The component that degraded (e.g. the sink type name).</param>
/// <param name="Reason">A human-diagnostic description of what went wrong.</param>
public sealed record DegradationOccurred(string Component, string Reason) : IEvent;
