using Metatron.Sqlite;

namespace Metatron.Tests.Fakes;

/// <summary>
/// A thread-safe in-memory <see cref="IDurableReplicationSink"/> double — the cross-implementation contract
/// partner to the shipped <see cref="FileSystemReplicationSink"/>, and the fast sink the replication/restore
/// tests ship to without touching disk. (Lives in the test project, not <c>Metatron.Testing</c>, because that
/// package is deliberately core-only — no <c>Metatron.Sqlite</c> dependency, where this adapter port lives.)
/// It refuses the same generation ids the file sink refuses (see <see cref="RequireSafeGeneration"/>), so a test that
/// passes against this double cannot rely on an id the shipped sink would reject.
/// </summary>
internal sealed class InMemoryReplicationSink : IDurableReplicationSink
{
    private readonly Lock _gate = new();
    private readonly SortedDictionary<string, Generation> _generations = new(StringComparer.Ordinal);

    public async Task PutBaseAsync(string generation, Stream snapshot, CancellationToken cancellationToken = default)
    {
        RequireSafeGeneration(generation);
        ArgumentNullException.ThrowIfNull(snapshot);
        // Drain the stream OUTSIDE the lock (a Lock cannot be held across await) into a buffer, then store it.
        using var buffer = new MemoryStream();
        await snapshot.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        var bytes = buffer.ToArray();
        lock (_gate)
        {
            GetOrAdd(generation).Base = bytes;
        }
    }

    public Task AppendFramesAsync(string generation, ReadOnlyMemory<byte> frames, CancellationToken cancellationToken = default)
    {
        RequireSafeGeneration(generation);
        lock (_gate)
        {
            GetOrAdd(generation).Frames.AddRange(frames.ToArray());
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> ListGenerationsAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<string>>([.. _generations.Keys]);
        }
    }

    public Task<Stream?> OpenBaseAsync(string generation, CancellationToken cancellationToken = default)
    {
        RequireSafeGeneration(generation);
        lock (_gate)
        {
            Stream? stream = _generations.TryGetValue(generation, out var g) && g.Base is { } b
                ? new MemoryStream(b, writable: false)
                : null;
            return Task.FromResult(stream);
        }
    }

    public Task<byte[]> ReadFramesAsync(string generation, CancellationToken cancellationToken = default)
    {
        RequireSafeGeneration(generation);
        lock (_gate)
        {
            return Task.FromResult(_generations.TryGetValue(generation, out var g) ? g.Frames.ToArray() : []);
        }
    }

    public Task PutManifestAsync(string generation, ReplicationManifest manifest, CancellationToken cancellationToken = default)
    {
        RequireSafeGeneration(generation);
        ArgumentNullException.ThrowIfNull(manifest);
        lock (_gate)
        {
            GetOrAdd(generation).Manifest = manifest;
        }

        return Task.CompletedTask;
    }

    public Task<ReplicationManifest?> ReadManifestAsync(string generation, CancellationToken cancellationToken = default)
    {
        RequireSafeGeneration(generation);
        lock (_gate)
        {
            return Task.FromResult(_generations.TryGetValue(generation, out var g) ? g.Manifest : null);
        }
    }

    // The same rule as FileSystemReplicationSink.GenerationDirectory, which the port asks of every implementation
    // (IDurableReplicationSink: an id must be safe as a path segment, and one that is not is refused): not null or
    // empty, not "." or "..", no character the host forbids in a file name, and no directory separator. It is copied,
    // not shared, because the real check is private to the adapter; ReplicationSinkContractTests holds the two equal.
    private static void RequireSafeGeneration(string generation)
    {
        ArgumentException.ThrowIfNullOrEmpty(generation);
        if (generation is "." or ".."
            || generation.AsSpan().IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || generation.Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || generation.Contains(Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Generation id '{generation}' is not a safe single path segment.", nameof(generation));
        }
    }

    private Generation GetOrAdd(string generation)
    {
        if (!_generations.TryGetValue(generation, out var g))
        {
            g = new Generation();
            _generations[generation] = g;
        }

        return g;
    }

    private sealed class Generation
    {
        public byte[]? Base { get; set; }

        public List<byte> Frames { get; } = [];

        public ReplicationManifest? Manifest { get; set; }
    }
}
