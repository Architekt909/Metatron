using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using Metatron.Diagnostics;

namespace Metatron;

/// <summary>
/// The non-blocking event sink (ADR-0002 #3): <see cref="Append"/> enqueues to a <b>bounded</b> channel and
/// returns immediately without throwing, so the hot path (e.g. a Claude Code capture hook) never blocks or
/// fails on a write. A single background writer drains the channel in order to the durable
/// <see cref="IEventWriter"/>.
/// <para>
/// <b>This sink is capture-only / best-effort, NOT lossless.</b> Two backpressure paths drop an event rather
/// than block the producer or grow without bound — each surfaced through the <see cref="DegradationOccurred"/>
/// callback so the loss is observable, never silent: (1) the channel is bounded (<see cref="DefaultCapacity"/>
/// by default), so when the durable writer cannot keep up and the queue is full, a further <see cref="Append"/>
/// is dropped (the never-throws, never-blocks contract wins over retention); (2) a writer failure on drain is
/// reported and skipped, and the sink keeps running — it degrades, it does not crash. For a guaranteed-durable
/// write, append through the synchronous <see cref="IEventWriter"/> directly; use this sink only where dropping
/// under sustained overload is acceptable in exchange for a producer that never blocks. An
/// <see cref="Append"/> after disposal is dropped and reported the same way.
/// </para>
/// </summary>
public sealed class ChannelEventSink : IEventSink, IAsyncDisposable
{
    /// <summary>
    /// The default bounded-channel capacity when none is supplied: the maximum number of un-drained events
    /// buffered before <see cref="Append"/> starts dropping (and reporting) under sustained backpressure.
    /// Sized so a transient durable-write stall is absorbed without dropping, while a runaway producer cannot
    /// exhaust memory (ADR-0041).
    /// </summary>
    public const int DefaultCapacity = 65_536;

    private readonly IEventWriter _writer;
    private readonly Action<DegradationOccurred>? _onDegradation;
    private readonly IEventNotifier? _notifier;
    private readonly Channel<EventData> _channel;
    private readonly Task _drain;
    private readonly int _capacity;
    // Raised by DisposeAsync before it completes the channel, so a rejected Append can tell a disposed sink from a
    // full queue and report the true cause.
    private volatile bool _disposed;

    /// <summary>
    /// Creates a sink that drains to <paramref name="writer"/>, reporting both drop paths (a full queue, and a
    /// writer failure on drain) to <paramref name="onDegradation"/>. When a <paramref name="notifier"/> is
    /// supplied, it is signalled after each successfully drained append (ADR-0015) — don't also wire one into
    /// the inner writer, or every append notifies twice. <paramref name="capacity"/> bounds the in-flight queue
    /// (default <see cref="DefaultCapacity"/>); once full, further appends are dropped-and-reported rather than
    /// buffered without bound or blocking the producer.
    /// </summary>
    public ChannelEventSink(
        IEventWriter writer,
        Action<DegradationOccurred>? onDegradation = null,
        IEventNotifier? notifier = null,
        int capacity = DefaultCapacity)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _writer = writer;
        _onDegradation = onDegradation;
        _notifier = notifier;
        _capacity = capacity;
        // Bounded, so a producer that outruns the durable writer cannot grow memory without limit (ADR-0041).
        // FullMode = Wait makes TryWrite return false (it does not block) when the queue is full, so the producer
        // stays non-blocking and the drop can be observed and reported. SingleReader: exactly one background drainer.
        _channel = Channel.CreateBounded<EventData>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        _drain = Task.Run(DrainAsync);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Non-blocking: it never blocks the producer and never throws for a valid event — a <see langword="null"/>
    /// <paramref name="data"/> is a caller contract violation and throws <see cref="ArgumentNullException"/>. If
    /// the bounded queue is full (the durable writer is not keeping up), the event is <b>dropped</b> and a
    /// <see cref="DegradationOccurred"/> is reported — the producer is never blocked and memory is never grown
    /// without bound (ADR-0041). An append after disposal is dropped and reported the same way. This is the
    /// documented best-effort contract, not lossless.
    /// </remarks>
    public void Append(EventData data)
    {
        // The contract is never-block / never-drop-silently, not accept-null. A null is a caller contract
        // violation, so fail closed here rather than enqueue a null (which would fault the drainer) or NRE while
        // building the drop-report below (dereferencing data.Kind / data.StreamId on the drop path).
        ArgumentNullException.ThrowIfNull(data);

        if (!_channel.Writer.TryWrite(data))
        {
            // Rejected: the sink is disposed, or the bounded queue is full. Drop-and-report rather than block the
            // hot path or grow memory; the drop is surfaced (never silent) so a consumer can see sustained overload
            // or a use-after-dispose and react.
            var message = _disposed
                ? FormattableString.Invariant(
                    $"event sink is disposed; dropped a '{data.Kind}' event on stream '{data.StreamId}'. Append only while the sink is open.")
                : FormattableString.Invariant(
                    $"event sink queue is full (capacity {_capacity}); dropped a '{data.Kind}' event on stream ")
                  + FormattableString.Invariant($"'{data.StreamId}': the durable writer is not keeping up. ")
                  + FormattableString.Invariant(
                    $"This sink is best-effort; for a guaranteed-durable write, append through the synchronous writer.");
            ReportDegradation(message);
        }
    }

    [SuppressMessage("Design", "CA1031",
        Justification = "The sink must degrade, not crash, on any writer failure (ADR-0002 sink discipline).")]
    private async Task DrainAsync()
    {
        await foreach (var data in _channel.Reader.ReadAllAsync())
        {
            try
            {
                var envelope = _writer.Append(data);
                // Only a successful durable append advances the head (ADR-0015); a degraded write must not.
                _notifier?.NotifyAppended(envelope.Sequence);
            }
            catch (Exception ex)
            {
                // A failed durable write degrades, never crashes the drainer (ADR-0002). Reported through the
                // guarded helper so a throwing degradation callback cannot escape and kill this loop either —
                // which would silently stop draining every later append.
                ReportDegradation(ex.Message);
            }
        }
    }

    [SuppressMessage("Design", "CA1031",
        Justification = "A hostile/buggy degradation callback must not escape: it is the consumer's only observability hook, "
            + "so a throw from it has nowhere else to report and must crash neither the producer nor the drainer "
            + "(ADR-0002 sink discipline, applied to the hook itself).")]
    [SuppressMessage("Roslynator", "RCS1075:Avoid empty catch clause that catches System.Exception",
        Justification = "Swallowing is the point here; see the CA1031 justification.")]
    private void ReportDegradation(string reason)
    {
        if (_onDegradation is null)
            return;

        try
        {
            _onDegradation(new DegradationOccurred(nameof(ChannelEventSink), reason));
        }
        catch (Exception)
        {
            // Ignored on purpose; see the attributes.
        }
    }

    /// <summary>
    /// Completes the channel and awaits the background writer, so all enqueued events are flushed. A second call
    /// is a no-op.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        // TryComplete, not Complete: a second dispose (an explicit call plus `await using`) finds the writer
        // already completed and must not throw.
        _channel.Writer.TryComplete();
        await _drain;
    }
}
