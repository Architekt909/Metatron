using System.Collections.Concurrent;

namespace Metatron.Tests.Fakes;

/// <summary>
/// Drives at-scale concurrency stress. Runs <paramref name="workers"/> real threads, each
/// invoking the body with its worker index, then JOINS them all before returning — so every assertion in a
/// stress test runs over a quiesced system, never against a race (the no-flaky discipline). A worker that
/// throws is captured and re-surfaced as an <see cref="AggregateException"/> after the join, never swallowed.
/// </summary>
internal static class Soak
{
    internal static void RunWorkers(int workers, Action<int> body)
    {
        var failures = new ConcurrentQueue<Exception>();
        var threads = Enumerable.Range(0, workers).Select(w => new Thread(() =>
        {
            try
            {
                body(w);
            }
            catch (Exception ex)
            {
                failures.Enqueue(ex);
            }
        })).ToArray();

        foreach (var t in threads)
            t.Start();
        foreach (var t in threads)
            t.Join();

        if (!failures.IsEmpty)
            throw new AggregateException("One or more concurrent workers threw.", failures);
    }
}
