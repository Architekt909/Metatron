namespace Metatron;

/// <summary>
/// The minimal in-process "the log advanced" signal (Metatron ADR-0015): write paths call
/// <see cref="NotifyAppended"/> after each successful durable append, carrying the new head sequence
/// only — subscribers fetch events themselves via <see cref="IEventLog.ReadFrom(long, int)"/>, so there
/// is no second delivery path to keep consistent. In-process only: no cross-process signaling, no
/// network, no durable subscriptions — this is the smallest primitive that removes polling, not a message
/// bus.
/// </summary>
/// <remarks>
/// Sink discipline (ADR-0002): implementations must return quickly and never throw — a notification is
/// advisory and must never block or fail the append that raised it. <see cref="EventNotifier"/> is the
/// shipped implementation that guarantees this regardless of how its subscribers behave.
/// </remarks>
public interface IEventNotifier
{
    /// <summary>
    /// Announces that the log's head reached <paramref name="headSequence"/>. Called after the append is
    /// durable; may arrive out of order under concurrency (treat heads as a monotonic watermark).
    /// </summary>
    void NotifyAppended(long headSequence);

    /// <summary>
    /// Registers <paramref name="onAdvanced"/> to be called with each new high-water head sequence, and
    /// returns a subscription whose disposal stops further delivery. This is the pull-trigger side of the
    /// port: a subscriber is woken with a head watermark and reads the events itself
    /// (<see cref="IEventLog.ReadFrom(long, int)"/>) — there is no second delivery path to keep consistent.
    /// </summary>
    /// <remarks>
    /// Contract every implementation must honor (Metatron ADR-0068 — durable replication and the catch-up
    /// pump drive off this port, so a consumer's own notifier is substitutable):
    /// <list type="bullet">
    /// <item><description>The head is a <b>monotonic watermark</b>: intermediate values may be coalesced away
    /// and callbacks may arrive out of order under concurrency, so a subscriber must treat the value as
    /// "the log has reached at least here" and read from its own cursor — never assume it sees every head.</description></item>
    /// <item><description>Delivery is <b>decoupled from the append</b>: a callback never runs on, blocks, or
    /// can fail the append that raised it (the <see cref="NotifyAppended"/> sink discipline). A misbehaving
    /// subscriber must degrade delivery, not the log.</description></item>
    /// <item><description>Disposing the returned subscription unregisters it; no callback is delivered after
    /// disposal completes.</description></item>
    /// </list>
    /// <see cref="EventNotifier"/> is the shipped implementation that guarantees all of the above.
    /// </remarks>
    IDisposable Subscribe(Action<long> onAdvanced);
}
