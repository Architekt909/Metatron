namespace Metatron.Tests.Fakes;

/// <summary>
/// A <see cref="SynchronizationContext"/> whose thread never pumps: every posted continuation is queued and never
/// run. It models a UI thread (WinForms/WPF) that is blocked in sync-over-async — <c>task.Wait()</c> on the very
/// thread the continuation would need. Library code that awaits with <c>ConfigureAwait(false)</c> never posts to the
/// caller's context, so it completes anyway; an await that captures the context would deadlock that caller, which
/// this double turns into an observable "the task never completed".
/// </summary>
internal sealed class NonPumpingSynchronizationContext : SynchronizationContext
{
    private int _posted;

    /// <summary>How many continuations were posted to this context (and therefore stranded).</summary>
    public int Posted => Volatile.Read(ref _posted);

    public override void Post(SendOrPostCallback d, object? state) => Interlocked.Increment(ref _posted);

    public override void Send(SendOrPostCallback d, object? state) =>
        throw new NotSupportedException("A blocked UI thread cannot run a synchronous Send either.");

    /// <summary>Runs <paramref name="call"/> with this context installed as the current one, then restores the previous.</summary>
    public T RunInside<T>(Func<T> call)
    {
        var previous = Current;
        SetSynchronizationContext(this);
        try
        {
            return call();
        }
        finally
        {
            SetSynchronizationContext(previous);
        }
    }
}
