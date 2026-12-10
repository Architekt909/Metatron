namespace Metatron.Samples.MainThreadUpdates;

// The newest head sequence the notifier has announced. The notifier's background loop raises it; the game loop reads
// it once per frame. It only ever rises: a head lower than the one it holds is ignored, so heads that arrive out of
// order can never move it back.
internal sealed class HeadWatermark
{
    private long _head;

    public long Latest => Interlocked.Read(ref _head);

    // A compare-and-swap loop that sets the value to max(current, head) without a lock, so the notifier never waits
    // here.
    public void Raise(long head)
    {
        var current = Interlocked.Read(ref _head);
        while (head > current)
        {
            var seen = Interlocked.CompareExchange(ref _head, head, current);
            if (seen == current)
                return;
            current = seen;
        }
    }
}
