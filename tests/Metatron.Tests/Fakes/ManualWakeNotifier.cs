namespace Metatron.Tests.Fakes;

/// <summary>
/// A notifier that never wakes its subscribers at an append, only when the test calls <see cref="Wake"/>: each wake
/// starts one catch-up pass of a replication pump subscribed to it, and nothing else does. The shipped
/// <c>EventNotifier</c> wakes at every append and never without one.
/// </summary>
internal sealed class ManualWakeNotifier : IEventNotifier
{
    private readonly Lock _gate = new();
    private readonly List<Action<long>> _subscribers = [];
    private long _head;

    public void NotifyAppended(long headSequence) => Interlocked.Exchange(ref _head, headSequence);

    /// <summary>Wakes every subscriber once with the last head an append reported.</summary>
    public void Wake()
    {
        Action<long>[] subscribers;
        lock (_gate)
            subscribers = [.. _subscribers];
        var head = Interlocked.Read(ref _head);
        foreach (var subscriber in subscribers)
            subscriber(head);
    }

    public IDisposable Subscribe(Action<long> onAdvanced)
    {
        lock (_gate)
            _subscribers.Add(onAdvanced);
        return new Subscription(this, onAdvanced);
    }

    private sealed class Subscription(ManualWakeNotifier owner, Action<long> onAdvanced) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate)
                owner._subscribers.Remove(onAdvanced);
        }
    }
}
