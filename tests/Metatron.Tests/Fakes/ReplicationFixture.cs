using Metatron.Sqlite;
using Metatron.Testing;

namespace Metatron.Tests.Fakes;

/// <summary>
/// The shared setup of the durable-replication tests (ADR-0029): the options of an encrypted, replicating store, the
/// store itself, the verify-only reopen after a restore, the "wiped local disk", a frozen copy of what a sink held at
/// one instant, and an out-of-band WAL checkpoint. Every store it builds uses the same password, clock origin and
/// key provider for the chain and the payloads, so a restored file reopens under the keys that wrote it.
/// </summary>
internal static class ReplicationFixture
{
    /// <summary>The at-rest database password every replicated, restored and reopened store uses.</summary>
    internal const string Password = "replica-test-pw";

    /// <summary>The fixed instant the stores' clocks start at.</summary>
    internal static readonly DateTimeOffset Origin = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // A deadline that only stops a test whose store never puts its first base, and the pause between two listings.
    private static readonly TimeSpan FirstBaseDeadline = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan FirstBasePollInterval = TimeSpan.FromMilliseconds(25);

    // The adapter's own defaults, read from an options object that sets nothing else, so the fixture never restates
    // them. It is never opened; DataSource is only there because it is required.
    private static readonly SqliteDatabaseOptions Defaults = new() { DataSource = "defaults-only" };

    /// <summary>
    /// Options for an encrypted store at <paramref name="dbFile"/> that replicates to <paramref name="sink"/>. A
    /// <see langword="null"/> sink means no replication, which is also the shape a restore reads its target from. A
    /// <see langword="null"/> threshold or busy timeout keeps the adapter's default.
    /// </summary>
    internal static SqliteDatabaseOptions Options(
        string dbFile, IDurableReplicationSink? sink = null, long? checkpointThresholdBytes = null, int? busyTimeoutMs = null)
    {
        return new SqliteDatabaseOptions
        {
            DataSource = dbFile,
            Password = Password,
            Pooling = false,
            ReplicationSink = sink,
            ReplicationCheckpointThresholdBytes = checkpointThresholdBytes ?? Defaults.ReplicationCheckpointThresholdBytes,
            BusyTimeoutMs = busyTimeoutMs ?? Defaults.BusyTimeoutMs,
        };
    }

    /// <summary>An encrypted store over <paramref name="options"/> whose chain and payload keys both come from <paramref name="keys"/>.</summary>
    internal static SqliteEventStore Open(SqliteDatabaseOptions options, IKeyProvider keys, IEventNotifier? notifier) =>
        new(new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            notifier: notifier, chainKeyProvider: keys, payloadKeyProvider: keys);

    /// <summary>
    /// Opens a replicating store over <paramref name="options"/> like <see cref="Open"/>, and returns once its pump has
    /// put the base of the generation it opens. A write made before that base is in it, not in the generation's frames.
    /// </summary>
    internal static async Task<SqliteEventStore> OpenAfterFirstBaseAsync(
        SqliteDatabaseOptions options, IKeyProvider keys, IEventNotifier? notifier)
    {
        var sink = options.ReplicationSink
            ?? throw new ArgumentException("A store puts a base only when it replicates to a sink.", nameof(options));
        var existing = (await sink.ListGenerationsAsync()).ToHashSet(StringComparer.Ordinal);
        var store = Open(options, keys, notifier);
        try
        {
            var deadline = Environment.TickCount64 + (long)FirstBaseDeadline.TotalMilliseconds;
            while (!await HoldsABaseOutsideAsync(sink, existing))
            {
                if (store.GetReplicationStatus() is { IsFaulted: true } status)
                    throw new InvalidOperationException($"The replication pump faulted before it put its first base: {status.FaultMessage}");
                if (Environment.TickCount64 > deadline)
                    throw new TimeoutException($"The replication pump put no base within {FirstBaseDeadline}.");
                await Task.Delay(FirstBasePollInterval);
            }

            return store;
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Appends one event, wakes the pump once through <paramref name="notifier"/>, and returns the status once that pass
    /// is over: the durable position reached the event, or the pump faulted. A second wake sent while a pass runs is
    /// lost when one is already pending, so a fact that counts passes waits for each one here.
    /// </summary>
    internal static async Task<ReplicationStatus> AppendAndShipOnePassAsync(
        SqliteEventStore store, ManualWakeNotifier notifier, TimeSpan idleTimeout)
    {
        var appended = store.Append(Event("""{"pass":true}""")).Sequence;
        notifier.Wake();
        return await ReplicationWait.UntilAsync(
            store, s => s.IsFaulted || s.DurableSequence == appended, idleTimeout, "the pass ships the event or faults the pump");
    }

    /// <summary>
    /// Reopens a restored database WITHOUT a sink (so no pump runs) purely to read and verify it, under the same
    /// password and keys, so both the page encryption and the keyed chain resolve.
    /// </summary>
    internal static SqliteEventStore Reopen(string dbFile, IKeyProvider keys) => Open(Options(dbFile), keys, notifier: null);

    /// <summary>A test event on stream <c>s</c> carrying <paramref name="payload"/>.</summary>
    internal static EventData Event(string payload) => new() { StreamId = "s", Kind = "k.v1", Payload = payload, SchemaVersion = 1 };

    /// <summary>Deletes the database and its WAL and shared-memory sidecars: the "ephemeral local disk was wiped" step.</summary>
    internal static void WipeLocalDatabase(string dbFile)
    {
        foreach (var path in new[] { dbFile, dbFile + "-wal", dbFile + "-shm" })
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    /// <summary>
    /// Deep-copies every generation of <paramref name="source"/> (base, frames and manifest) into a new in-memory sink
    /// THROUGH the public port, so the copy holds exactly what was durable at this instant and no later write leaks in.
    /// Tests restore from it to inspect the replica mid-flight, before the store's dispose-time clean checkpoint folds
    /// every frame into a fresh base and would hide a lost frame (ADR-0042).
    /// </summary>
    internal static async Task<InMemoryReplicationSink> SnapshotSinkAsync(IDurableReplicationSink source)
    {
        var copy = new InMemoryReplicationSink();
        foreach (var generation in await source.ListGenerationsAsync())
        {
            if (await source.OpenBaseAsync(generation) is { } baseStream)
            {
                await using (baseStream.ConfigureAwait(false))
                    await copy.PutBaseAsync(generation, baseStream);
            }

            var frames = await source.ReadFramesAsync(generation);
            if (frames.Length > 0)
                await copy.AppendFramesAsync(generation, frames);
            if (await source.ReadManifestAsync(generation) is { } manifest)
                await copy.PutManifestAsync(generation, manifest); // carry the completeness watermark too (ADR-0053)
        }

        return copy;
    }

    // Whether the sink holds a base for a generation outside `existing`.
    private static async Task<bool> HoldsABaseOutsideAsync(IDurableReplicationSink sink, IReadOnlySet<string> existing)
    {
        foreach (var generation in await sink.ListGenerationsAsync())
        {
            if (existing.Contains(generation) || await TryOpenBaseAsync(sink, generation) is not { } baseStream)
                continue;
            await baseStream.DisposeAsync();
            return true;
        }

        return false;
    }

    // On Windows the pump's write-through rename can hold base.db for a moment, and an open then fails with a sharing
    // violation: the base is not published yet, so the poll tries again.
    private static async Task<Stream?> TryOpenBaseAsync(IDurableReplicationSink sink, string generation)
    {
        try
        {
            return await sink.OpenBaseAsync(generation);
        }
        catch (IOException e) when (e.HResult == SharingViolation)
        {
            return null;
        }
    }

    // HRESULT_FROM_WIN32(ERROR_SHARING_VIOLATION).
    private const int SharingViolation = unchecked((int)0x80070020);

    /// <summary>
    /// Runs <c>PRAGMA wal_checkpoint(TRUNCATE)</c> on a SEPARATE connection to <paramref name="dbFile"/>: an
    /// out-of-band operator or a mis-wired second handle, never the store's own gated writer. Returns whether SQLite
    /// reported the checkpoint busy (a reader or writer stopped it, so the -wal was not reset).
    /// <paramref name="busyTimeoutMs"/> bounds how long SQLite retries before it answers busy; <see langword="null"/>
    /// keeps the adapter's default.
    /// </summary>
    internal static bool ExternalTruncateCheckpoint(string dbFile, int? busyTimeoutMs = null)
    {
        using var connection = new SqliteConnectionFactory(Options(dbFile, busyTimeoutMs: busyTimeoutMs)).Open();
        using var cmd = connection.CreateCommand();
        // wal_checkpoint returns one row (busy, log, checkpointed); busy is 1 when the checkpoint could not complete,
        // which for TRUNCATE means the -wal was not reset.
        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            throw new InvalidOperationException("PRAGMA wal_checkpoint returned no result row.");
        return reader.GetInt32(0) == 1;
    }
}
