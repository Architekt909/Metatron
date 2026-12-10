using Metatron.Sqlite;

namespace Metatron.Tests.Fakes;

/// <summary>
/// A sink double that, once armed, refuses the next frame append and copies the archive right after the next base put
/// returns. A refused frame append fails the pump's pass, and the pump retries it by restarting its generation; the
/// copy is then the archive a pump that stops between that base put and the frames after it leaves behind.
/// </summary>
internal sealed class RestartCopyingSink(IDurableReplicationSink inner) : DelegatingReplicationSink(inner)
{
    private int _refuseNextFramePut;
    private TaskCompletionSource<InMemoryReplicationSink>? _copyAfterNextBasePut;

    /// <summary>Refuses the next frame append once, with a faulted task as a real sink's failed I/O surfaces.</summary>
    public void RefuseNextFramePut() => Volatile.Write(ref _refuseNextFramePut, 1);

    /// <summary>
    /// Arms the copy and returns it: a deep copy of the archive (<see cref="ReplicationFixture.SnapshotSinkAsync"/>) taken
    /// after the next base put returns and before that put's task completes, so nothing the pump ships after the base is in it.
    /// </summary>
    public Task<InMemoryReplicationSink> CopyAfterNextBasePut()
    {
        var copy = new TaskCompletionSource<InMemoryReplicationSink>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _copyAfterNextBasePut, copy);
        return copy.Task;
    }

    public override Task AppendFramesAsync(string generation, ReadOnlyMemory<byte> frames, CancellationToken cancellationToken = default) =>
        Interlocked.Exchange(ref _refuseNextFramePut, 0) == 0
            ? base.AppendFramesAsync(generation, frames, cancellationToken)
            : Task.FromException(new IOException("the sink refuses this frame append"));

    public override async Task PutBaseAsync(string generation, Stream snapshot, CancellationToken cancellationToken = default)
    {
        await base.PutBaseAsync(generation, snapshot, cancellationToken);
        if (Interlocked.Exchange(ref _copyAfterNextBasePut, null) is not { } copy)
            return;

        try
        {
            copy.SetResult(await ReplicationFixture.SnapshotSinkAsync(this));
        }
        catch (Exception ex)
        {
            // The test that awaits the copy sees why it failed; the base put itself succeeded.
            copy.SetException(ex);
        }
    }
}
