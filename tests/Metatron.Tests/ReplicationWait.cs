using FluentAssertions.Execution;
using Metatron.Sqlite;

namespace Metatron.Tests;

/// <summary>
/// Non-spinning waits for the asynchronous replication pump (Metatron ADR-0029/0030). A
/// <see cref="System.Threading.SpinWait.SpinUntil(System.Func{bool}, System.TimeSpan)"/> pins a CPU core for the
/// whole wait; under a saturated parallel suite that stolen core is exactly what the background pump's
/// continuation needs, so the pump is ThreadPool-starved and even a generous wall clock can expire before its
/// bounded work runs — the ThreadPool-starvation family of intermittent timeouts, not real stalls. These helpers
/// yield the thread between polls and wait on PROGRESS, not a fixed wall clock.
/// </summary>
internal static class ReplicationWait
{
    // How long to yield between two status polls.
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(25);

    /// <summary>
    /// Polls <see cref="SqliteEventStore.GetReplicationStatus"/> WITHOUT busy-spinning until
    /// <paramref name="isDone"/> holds, and returns the status that satisfied it. It fails the test, with the last
    /// status it saw, when the store has no replication, when the pump faults before reaching the state, or when the
    /// pump makes NO durable progress for <paramref name="idleTimeout"/> (a genuine stall). <paramref name="isDone"/>
    /// is evaluated FIRST each poll, so a test whose target IS a fault (its predicate checks
    /// <see cref="ReplicationStatus.IsFaulted"/>) still succeeds. Because it waits on progress rather than a total
    /// wall clock, a slow-but-live pump under load can never race the timeout, while a real wedge still fails.
    /// </summary>
    /// <param name="store">The replicating store to watch.</param>
    /// <param name="isDone">The state the test waits for.</param>
    /// <param name="idleTimeout">How long the pump may make no durable progress before the wait fails.</param>
    /// <param name="because">What the test expects, completing the sentence "Expected replication to reach the awaited state because …".</param>
    public static async Task<ReplicationStatus> UntilAsync(
        SqliteEventStore store, Func<ReplicationStatus, bool> isDone, TimeSpan idleTimeout, string because)
    {
        store.GetReplicationStatus().Should().NotBeNull("a replication wait needs a store with a replication sink");

        var lastDurable = long.MinValue;
        var lastProgressMs = Environment.TickCount64;
        while (true)
        {
            // Never null once replication is configured: the status reports on the pump the store owns.
            var status = store.GetReplicationStatus()!;
            if (isDone(status))
                return status;

            if (status.IsFaulted)
            {
                Execute.Assertion.BecauseOf(because).FailWith(
                    "Expected replication to reach the awaited state{reason}, but the pump faulted first with {0} "
                    + "(durable sequence {1} of {2}).",
                    status.FaultMessage, status.DurableSequence, status.LastSequence);
            }

            if (status.DurableSequence != lastDurable)
            {
                lastDurable = status.DurableSequence;
                lastProgressMs = Environment.TickCount64;
            }
            else if (Environment.TickCount64 - lastProgressMs > idleTimeout.TotalMilliseconds)
            {
                // No durable progress for the whole idle window: a real stall, not just slowness.
                Execute.Assertion.BecauseOf(because).FailWith(
                    "Expected replication to reach the awaited state{reason}, but the pump made no durable progress for {0} "
                    + "(durable sequence {1} of {2}).",
                    idleTimeout, status.DurableSequence, status.LastSequence);
            }

            await Task.Delay(PollInterval).ConfigureAwait(false);
        }
    }
}
