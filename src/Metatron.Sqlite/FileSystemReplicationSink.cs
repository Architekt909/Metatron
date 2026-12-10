using System.Globalization;
using System.Text;

namespace Metatron.Sqlite;

/// <summary>
/// The reference <see cref="IDurableReplicationSink"/>: durable physical replication to a local (or mounted)
/// directory tree (Metatron ADR-0029). Each generation is a subdirectory holding the base snapshot
/// (<c>base.db</c>), the appended WAL bytes (<c>frames.wal</c>), and a completeness
/// watermark (<c>manifest</c>, ADR-0053); it can also hold a temp file that a put cut off by a crash left. It is the
/// simplest durable target (a mounted network share, an attached volume) and the worked example a cloud sink (Azure
/// Blob, S3) follows: put the base object, append the frame runs, record the manifest, list and read them back for
/// restore.
/// </summary>
public sealed class FileSystemReplicationSink : IDurableReplicationSink
{
    private const string BaseFileName = "base.db";
    private const string FramesFileName = "frames.wal";
    private const string ManifestFileName = "manifest";

    // The read buffer for handing base.db back to a restore: large enough that the chunked copy makes few read
    // calls, small enough to stay off the Large Object Heap (ADR-0072).
    private const int BaseCopyBufferBytes = 64 * 1024;
    private readonly string _root;

    /// <summary>Creates a sink rooted at <paramref name="root"/> (created on first write).</summary>
    /// <exception cref="ArgumentException"><paramref name="root"/> is null or empty.</exception>
    public FileSystemReplicationSink(string root)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        _root = root;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The snapshot is written to a temp file in the generation's folder and renamed to <c>base.db</c> after a flush to
    /// disk, so this put names <c>base.db</c> only after the whole snapshot is written. A put that fails tries to remove
    /// its temp file; one cut off by a crash can leave it.
    /// </remarks>
    public async Task PutBaseAsync(string generation, Stream snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var directory = GenerationDirectory(generation);

        // A root this put creates gets its own entry, and those of any parents it creates, synced into their parents, so
        // the archive's path survives a power loss after the ack (POSIX; Windows journals them).
        if (!Directory.Exists(_root))
            DurableFileSystem.CreateDirectoryDurably(_root);

        var generationDirIsNew = !Directory.Exists(directory);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, BaseFileName);
        var temp = DurableFileSystem.TempSiblingPath(path);
        try
        {
            var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await using (stream.ConfigureAwait(false))
            {
                // Copy the snapshot stream in bounded chunks (ADR-0072), never the whole base at once, so a full-sized
                // database has no ~2 GB / Large-Object-Heap ceiling here.
                await snapshot.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
                // The bytes reach stable storage before the rename names them base.db. Flush(flushToDisk: true) issues
                // FlushFileBuffers (Windows) / fsync (Unix); there is no flush-to-disk async overload (FlushAsync
                // flushes only the managed buffer to the OS).
                stream.Flush(flushToDisk: true);
            }

            // The publish: one rename in one folder, replacing an earlier base of this generation, as the port asks. On
            // Windows it is written through to disk before it returns, as the folder syncs below are no-ops there.
            DurableFileSystem.ReplaceDurably(temp, path);
        }
        catch
        {
            // Only the temp name is removed: an earlier whole base.db stays, and no later put reuses a random name.
            FileCleanup.TryDelete(temp);
            throw;
        }

        // Durability ack (ADR-0029): the pump advances DurableSequence once this returns. On POSIX a rename reaches stable
        // storage only with an fsync of the folder that holds it, and a new generation folder's own entry only with an
        // fsync of the root, so both run before this returns.
        DurableFileSystem.SyncDirectoryEntry(directory);
        if (generationDirIsNew)
            DurableFileSystem.SyncDirectoryEntry(_root);
    }

    /// <inheritdoc/>
    public async Task AppendFramesAsync(string generation, ReadOnlyMemory<byte> frames, CancellationToken cancellationToken = default)
    {
        var directory = GenerationDirectory(generation);
        Directory.CreateDirectory(directory);
        var framesPath = Path.Combine(directory, FramesFileName);
        var framesFileIsNew = !File.Exists(framesPath);
        var stream = new FileStream(framesPath, FileMode.Append, FileAccess.Write, FileShare.None);
        await using (stream.ConfigureAwait(false))
        {
            await stream.WriteAsync(frames, cancellationToken).ConfigureAwait(false);
            // Durability ack (ADR-0029) — same contract as PutBaseAsync: fsync the appended frame run before
            // returning so DurableSequence never gets ahead of what survives a power loss.
            stream.Flush(flushToDisk: true);
        }

        // Only the first append creates frames.wal (a new directory entry); later appends extend the file and
        // leave the entry unchanged. So the directory fsync that makes that entry crash-durable is needed
        // once, not per run — the steady state stays at one file fsync per append. Same before-the-watermark
        // ordering as PutBaseAsync.
        if (framesFileIsNew)
            DurableFileSystem.SyncDirectoryEntry(directory);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<string>> ListGenerationsAsync(CancellationToken cancellationToken = default)
    {
        // Enumerate the root itself: only a root that is genuinely absent is an empty archive. Directory.Exists answers
        // false for any failure too (an unreachable share, no permission), and an empty listing over an archive that
        // exists would let the pump number its first generation 1 and overwrite the base and frames stored there. Every
        // other failure throws, so the caller's retry lists again.
        string[] directories;
        try
        {
            directories = Directory.GetDirectories(_root);
        }
        catch (DirectoryNotFoundException)
        {
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        // Ordinal sort = oldest→newest because the pump mints generation ids to be ordinal-sortable.
        var generations = directories
            .Select(Path.GetFileName)
            .OfType<string>()
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        return Task.FromResult<IReadOnlyList<string>>(generations);
    }

    /// <inheritdoc/>
    public Task<Stream?> OpenBaseAsync(string generation, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(GenerationDirectory(generation), BaseFileName);
        // Hand back a readable stream over base.db (the caller copies it chunked and disposes it, ADR-0072);
        // FileOptions.Asynchronous so the restore copy uses real async I/O. Null when this generation has no base.
        Stream? stream = File.Exists(path)
            ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BaseCopyBufferBytes, FileOptions.Asynchronous)
            : null;
        return Task.FromResult(stream);
    }

    /// <inheritdoc/>
    public async Task<byte[]> ReadFramesAsync(string generation, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(GenerationDirectory(generation), FramesFileName);
        return File.Exists(path) ? await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false) : [];
    }

    /// <inheritdoc/>
    public async Task PutManifestAsync(string generation, ReplicationManifest manifest, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var directory = GenerationDirectory(generation);
        Directory.CreateDirectory(directory);

        // The text format (ADR-0053): the head sequence as an invariant decimal string, then, when the manifest records
        // it, one space and the committed write-ahead log bytes ("5" or "5 4152"). Staged to a temp sibling, fsync'd,
        // atomically renamed, and the directory entry fsync'd: the same durability as base.db/frames.wal. A manifest
        // that survived a base it outran is the safe direction (restore fails closed), so its durability is
        // load-bearing.
        var path = Path.Combine(directory, ManifestFileName);
        var temp = DurableFileSystem.TempSiblingPath(path);
        var text = manifest.CommittedWalBytes is { } committed
            ? string.Create(CultureInfo.InvariantCulture, $"{manifest.HeadSequence} {committed}")
            : manifest.HeadSequence.ToString(CultureInfo.InvariantCulture);
        var bytes = Encoding.UTF8.GetBytes(text);
        try
        {
            var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None);
            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            // Written through to disk on Windows, where the folder sync below is a no-op.
            DurableFileSystem.ReplaceDurably(temp, path);
        }
        catch
        {
            // Never leave the random-named temp behind: unlike the canonical manifest, no later write reuses its name.
            FileCleanup.TryDelete(temp);
            throw;
        }

        DurableFileSystem.SyncDirectoryEntry(directory);
    }

    /// <inheritdoc/>
    public async Task<ReplicationManifest?> ReadManifestAsync(string generation, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(GenerationDirectory(generation), ManifestFileName);
        if (!File.Exists(path))
            return null; // no manifest recorded for this generation: restore holds it only to an older manifest's floor

        var text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        return ParseManifest(text, path);
    }

    // Reads the manifest text PutManifestAsync writes: "{head}" (also what an earlier version wrote) or
    // "{head} {committed}", each field plain decimal digits (NumberStyles.None: no sign, no whitespace). One field that is
    // not a head reads as absent (no manifest), as an earlier version read it. A text with a space is the two-field form
    // only this version writes, so either field that is not plain digits (cut off, empty, a doubled space, a damaged
    // digit) makes it a damaged manifest, and it throws: reading it as absent would drop the checks its other field
    // still carries.
    private static ReplicationManifest? ParseManifest(string text, string path)
    {
        var separator = text.IndexOf(' ', StringComparison.Ordinal);
        if (separator < 0)
        {
            return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var onlyHead)
                ? new ReplicationManifest { HeadSequence = onlyHead }
                : null;
        }

        var headText = text[..separator];
        var committedText = text[(separator + 1)..];
        if (!long.TryParse(headText, NumberStyles.None, CultureInfo.InvariantCulture, out var head)
            || !long.TryParse(committedText, NumberStyles.None, CultureInfo.InvariantCulture, out var committed))
        {
            throw new InvalidDataException(
                $"The replication manifest '{path}' is damaged: its fields '{headText}' and '{committedText}' are not a head "
                + "sequence and a whole number of write-ahead log bytes. Nothing was restored from it. Check the "
                + "generation's files before you restore from it again.");
        }

        return new ReplicationManifest { HeadSequence = head, CommittedWalBytes = committed };
    }

    // Resolve a generation to its directory, refusing any id that is not a single safe path segment (invalid
    // file-name chars, a separator, or "."/"..") — fail closed rather than ever write outside the sink root.
    private string GenerationDirectory(string generation)
    {
        ArgumentException.ThrowIfNullOrEmpty(generation);
        if (generation is "." or ".."
            || generation.AsSpan().IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || generation.Contains(Path.DirectorySeparatorChar)
            || generation.Contains(Path.AltDirectorySeparatorChar))
        {
            throw new ArgumentException(
                $"Generation id '{generation}' is not a safe single path segment.", nameof(generation));
        }

        return Path.Combine(_root, generation);
    }
}
