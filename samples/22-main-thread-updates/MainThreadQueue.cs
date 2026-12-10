using System.Collections.Concurrent;
using System.Diagnostics;

namespace Metatron.Samples.MainThreadUpdates;

// A stand-in for a UI toolkit's dispatcher, so the sample runs in a console. Post queues work from any thread, and
// RunUntil runs the queued work on the thread that calls it, one item at a time, as a UI thread's message loop does.
// A real app uses its toolkit's own SynchronizationContext or dispatcher instead.
internal sealed class MainThreadQueue : SynchronizationContext, IDisposable
{
    private readonly BlockingCollection<(SendOrPostCallback Work, object? State)> _work = [];

    public override void Post(SendOrPostCallback d, object? state) => _work.Add((d, state));

    // The base Send runs the work on the calling thread, which here would be the wrong one.
    public override void Send(SendOrPostCallback d, object? state) =>
        throw new NotSupportedException("This sample's main-thread queue supports Post only.");

    // Runs queued work on this thread until done() is true or the budget runs out. Returns done().
    public bool RunUntil(Func<bool> done, TimeSpan budget)
    {
        var elapsed = Stopwatch.StartNew();
        while (!done())
        {
            var left = budget - elapsed.Elapsed;
            if (left <= TimeSpan.Zero)
                return false;
            if (_work.TryTake(out var item, left))
                item.Work(item.State);
        }

        return true;
    }

    public void Dispose() => _work.Dispose();
}
