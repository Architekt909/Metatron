using Metatron.Serialization;

namespace Metatron.Diagnostics;

/// <summary>
/// A first-class record that a validation/check ran and its outcome (ADR-0002 #5), so robustness checks are
/// observable in the log/trace rather than silent.
/// Metatron publishes no <c>kind</c> for this record: a consumer that appends it registers a kind of its own
/// (e.g. with <see cref="Metatron.Serialization.EventKindRegistry"/>).
/// </summary>
/// <param name="Name">The validation's stable name.</param>
/// <param name="Passed">Whether it passed.</param>
public sealed record ValidationRan(string Name, bool Passed) : IEvent;
