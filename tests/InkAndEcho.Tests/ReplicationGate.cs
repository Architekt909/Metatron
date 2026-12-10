using Metatron.Sqlite;

namespace InkAndEcho.Tests;

/*
  ReplicationGate — a non-spinning wait for the durable vault to catch up, so a test can gate its quit-and-delete
  step on "the vault has every event" rather than on a sleep. Same idiom as tests/Metatron.Tests/ReplicationWait.cs:
  a busy SpinWait pins a CPU core that the background replication pump's own continuation needs, so under load the
  pump is ThreadPool-starved and a generous wall clock can expire before its bounded work runs — an intermittent
  false timeout, not a real stall. So it yields between polls and times out only when durable progress stops, never
  on a fixed wall clock.
*/
internal static class ReplicationGate
{
    // How long to yield between status polls: short, so the gate opens promptly once the vault is current, but
    // a real wait rather than a spin, so the loop leaves the thread pool free for the pump's own work.
    private const int PollIntervalMs = 25;

    // Polls the store's replication status without busy-spinning until it is caught up, the pump faults, or no
    // durable progress is made for `idleTimeout` (a real wedge). Returns true only when the vault is current.
    internal static async Task<bool> UntilCaughtUpAsync(SqliteEventStore store, TimeSpan idleTimeout)
    {
        ArgumentNullException.ThrowIfNull(store);

        var lastDurable = long.MinValue;
        var lastProgressMs = Environment.TickCount64;
        while (true)
        {
            if (store.GetReplicationStatus() is { } status)
            {
                if (status.IsCaughtUp)
                    return true;
                if (status.IsFaulted)
                    return false;
                if (status.DurableSequence != lastDurable)
                {
                    lastDurable = status.DurableSequence;
                    lastProgressMs = Environment.TickCount64;
                }
            }

            if (Environment.TickCount64 - lastProgressMs > idleTimeout.TotalMilliseconds)
                return false; // no durable progress for the whole idle window — a real stall, not just slowness

            await Task.Delay(PollIntervalMs).ConfigureAwait(false);
        }
    }
}
