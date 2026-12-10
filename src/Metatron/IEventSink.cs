namespace Metatron;

/// <summary>
/// The hot-path capture port (ADR-0002 sink discipline): <see cref="Append"/> is <b>non-blocking and never
/// throws</b> for a non-null event, so a recorder/trace failure degrades rather than taking down the caller
/// (e.g. a Claude Code hook). Implementations enqueue and return immediately; a single background writer drains
/// in order to the durable <see cref="IEventWriter"/>. This is <b>best-effort / capture-only, not lossless</b> —
/// under sustained backpressure (a full bounded queue) or on a drain-time writer failure an event is dropped, and
/// the drop is surfaced rather than silent (ADR-0041). For a guaranteed-durable write, append through the
/// synchronous <see cref="IEventWriter"/> directly.
/// </summary>
public interface IEventSink
{
    /// <summary>
    /// Enqueues <paramref name="data"/> for durable append. Returns immediately; never throws for a non-null
    /// event. May drop the event under sustained backpressure (best-effort — see the type remarks); a drop is
    /// reported, not silent.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="data"/> is null — a caller error, not a drop.</exception>
    void Append(EventData data);
}
