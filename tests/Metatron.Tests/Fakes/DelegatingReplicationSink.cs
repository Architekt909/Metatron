using Metatron.Sqlite;

namespace Metatron.Tests.Fakes;

/// <summary>
/// A replication sink double that forwards all seven <see cref="IDurableReplicationSink"/> members, the two manifest
/// members included, to a real inner sink. A test double derives from it and overrides only the member whose behaviour
/// it changes (calling the base to forward). No double can then fall back to an interface default by leaving a member
/// out: the manifest defaults swallow the completeness watermark, which silently switches off the restore's
/// incomplete-generation check (ADR-0053).
/// </summary>
internal abstract class DelegatingReplicationSink : IDurableReplicationSink
{
    private readonly IDurableReplicationSink _inner;

    /// <summary>Wraps <paramref name="inner"/>, the sink every call is forwarded to.</summary>
    protected DelegatingReplicationSink(IDurableReplicationSink inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
    }

    public virtual Task PutBaseAsync(string generation, Stream snapshot, CancellationToken cancellationToken = default) =>
        _inner.PutBaseAsync(generation, snapshot, cancellationToken);

    public virtual Task AppendFramesAsync(string generation, ReadOnlyMemory<byte> frames, CancellationToken cancellationToken = default) =>
        _inner.AppendFramesAsync(generation, frames, cancellationToken);

    public virtual Task<IReadOnlyList<string>> ListGenerationsAsync(CancellationToken cancellationToken = default) =>
        _inner.ListGenerationsAsync(cancellationToken);

    public virtual Task<Stream?> OpenBaseAsync(string generation, CancellationToken cancellationToken = default) =>
        _inner.OpenBaseAsync(generation, cancellationToken);

    public virtual Task<byte[]> ReadFramesAsync(string generation, CancellationToken cancellationToken = default) =>
        _inner.ReadFramesAsync(generation, cancellationToken);

    public virtual Task PutManifestAsync(string generation, ReplicationManifest manifest, CancellationToken cancellationToken = default) =>
        _inner.PutManifestAsync(generation, manifest, cancellationToken);

    public virtual Task<ReplicationManifest?> ReadManifestAsync(string generation, CancellationToken cancellationToken = default) =>
        _inner.ReadManifestAsync(generation, cancellationToken);
}
