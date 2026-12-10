using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

/// <summary>
/// The background replication pump (Metatron ADR-0029): it ships the store's physical WAL bytes to an
/// <see cref="IDurableReplicationSink"/> so the encrypted ledger survives a wiped local disk. It owns
/// checkpointing (the store opens with <c>wal_autocheckpoint=0</c> when a sink is configured), subscribes to
/// the store's <see cref="IEventNotifier"/>, and on each notification reads the new committed <c>-wal</c> bytes
/// since the last shipped offset and ships them. The bytes are SQLite's own ciphertext frames, copied verbatim —
/// never decoded — so encryption (ADR-0018) and the tamper-evident chain (ADR-0017, hashed over stored bytes)
/// survive byte-for-byte; restore replays them with <see cref="SqliteEventStore.RestoreFromArchiveAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// A <b>generation</b> is a base snapshot of the <c>.db</c> plus the <c>-wal</c> bytes shipped after it. A
/// generation's base is taken right after a checkpoint that emptied the <c>-wal</c>, so the frames that follow it are
/// commits made after the base. When the shipped <c>-wal</c> crosses
/// <c>checkpointThresholdBytes</c> the pump rotates: it captures the final frames AND checkpoints(TRUNCATE) in
/// ONE write-gate hold — so no committed frame can slip in between the last read and the truncation and be lost.
/// Those final frames finish the old generation; the post-checkpoint <c>.db</c> already contains them, so the
/// next generation's base is the freshly-checkpointed <c>.db</c> — streamed off the write gate
/// (<see cref="SqliteEventStore.OpenBaseSnapshotStream"/>, ADR-0072) because it is stable once checkpointed (the
/// pump is the sole serial checkpointer). A crash mid-rotation can only lose unshipped lag, never
/// durably-recorded data.
/// </para>
/// <para>
/// The local append path stays synchronously durable; replication is asynchronous, so the durable copy lags the
/// local store by at most the unshipped tail (surfaced by ADR-0030). A replication failure is captured in
/// <see cref="Faulted"/> and never disturbs appends.
/// </para>
/// </remarks>
internal sealed class WalReplicationPump : IDisposable, IAsyncDisposable
{
    // Zero-padded, ordinal-sortable generation id format (20 digits fit long.MaxValue with room to spare).
    private const string GenerationFormat = "D20";

    // A transient sink/IO fault must not permanently stop the only checkpointer. A failed ship is retried with capped
    // exponential backoff; this many failed attempts in a row, with no pass between them whose frames and manifest the
    // sink acknowledged, declare the pump terminally faulted. A restart a reader kept from putting its base is not one.
    internal const int MaxShipAttempts = 6;
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(1);

    private readonly SqliteEventStore _store;
    private readonly IDurableReplicationSink _sink;
    private readonly long _checkpointThresholdBytes;
    // At most one pending wake: one ShipPending pass ships everything committed so far, so a burst of appends needs
    // one more pass, not one per append (each pass takes the store's write gate and would contend with appenders).
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly IDisposable _subscription;
    private readonly Task _loop;
    private volatile bool _stopping;
    private int _closed;   // 0=open, 1=closed; guards double-close so Dispose/DisposeAsync are mutually idempotent

    // The current generation's number: null until a listing of the sink succeeded (StartGenerationAsync).
    private long? _generationNumber;
    private string _generation = "";
    private long _shippedWalOffset;
    // The salts of the log the current generation's frames were read from: null until it ships its first frames.
    // Touched only by the serial pump loop.
    private WalSalts? _generationSalts;
    // The head sequence the current generation's latest manifest records: 0 when it has none. Touched only by the serial
    // pump loop.
    private long _recordedHead;
    // Failed ship attempts since the sink last acknowledged frames and their manifest. Only the serial pump loop touches
    // it, so it needs no lock.
    private int _failedShipAttempts;
    // Set when a restart put no base because its checkpoint could not empty the -wal; read and cleared by the retry
    // filter. Only the serial pump loop touches it.
    private bool _restartBaseRefused;
    // The current generation's base snapshot, held open until the generation's first frames are acknowledged. Its read
    // transaction keeps every other connection from resetting the -wal (a reset needs every reader gone), so the frames
    // the generation ships first are the run its base's checkpoint started. Without it, another connection's TRUNCATE
    // after a write and before the first capture leaves an empty or new run, and that write (a shred, an append) is in
    // neither the base nor any shipped frame. In the single-connection profile it holds no read transaction, and no
    // other connection can open the file. Touched only by the serial pump loop.
    private BaseSnapshotStream? _baseSnapshot;
    private long _durableSequence;
    private long _lastCapturedHead;
    private volatile bool _holdCatchUp;
    private volatile Exception? _faulted;

    public WalReplicationPump(
        SqliteEventStore store, IDurableReplicationSink sink, long checkpointThresholdBytes, IEventNotifier notifier)
    {
        _store = store;
        _sink = sink;
        _checkpointThresholdBytes = checkpointThresholdBytes;
        // Subscribe before the loop's first snapshot so an append that lands during startup still wakes us.
        _subscription = notifier.Subscribe(_ => Wake());
        _loop = Task.Run(RunAsync);
    }

    /// <summary>The last replication error, or null while healthy. The local store is never affected by it.</summary>
    public Exception? Faulted => _faulted;

    /// <summary>The highest event sequence whose WAL frames have been durably shipped (ADR-0030).</summary>
    public long DurableSequence => Interlocked.Read(ref _durableSequence);

    // The head sequence of the pump's latest capture under the write gate, written before any durable position taken
    // from it.
    internal long LastCapturedHead => Interlocked.Read(ref _lastCapturedHead);

    // Test-only seams, null or unread in production: BeforeShipPassForTests runs at the start of every catch-up ship
    // pass, so a test can hold one pass open while it raises wakes; PendingWakesForTests reports how many passes are
    // queued behind it, which must stay at most one however many wakes arrive.
    internal Action? BeforeShipPassForTests { get; set; }

    // Test-only seams, false or null in production. While HoldCatchUpForTests is true, a wake that is not the stop runs no
    // catch-up pass, so appends stay unshipped until the final flush. AfterRotationCaptureForTests is called with each
    // rotation capture's FullyCheckpointed, AfterRestartCheckpointForTests with whether each restart's checkpoint emptied
    // the -wal. BeforeFinalFlushForTests runs on the pump's loop just before the final flush.
    internal bool HoldCatchUpForTests
    {
        get => _holdCatchUp;
        set => _holdCatchUp = value;
    }

    internal Action<bool>? AfterRotationCaptureForTests { get; set; }

    internal Action<bool>? AfterRestartCheckpointForTests { get; set; }

    internal Action? BeforeFinalFlushForTests { get; set; }

    internal int PendingWakesForTests => _wake.CurrentCount;

    private void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // A wake is already pending. The pass it triggers ships everything committed up to then, including the
            // append that raised this wake, so dropping this signal loses nothing.
        }
        catch (ObjectDisposedException)
        {
            // Notified after dispose — the advisory signal is simply lost.
        }
    }

    private async Task RunAsync()
    {
        try
        {
            // The first generation: a fresh base and the -wal already present, numbered past the sink's newest.
            await ShipWithRecoveryAsync(RestartGenerationAsync).ConfigureAwait(false);
            // Failures that only delayed the start (a listing, a busy checkpoint) say nothing of the frame path.
            _failedShipAttempts = 0;
            while (true)
            {
                await _wake.WaitAsync().ConfigureAwait(false);
                if (_stopping)
                {
                    // Disposal — the final flush. Force a checkpoint + clean-base snapshot (RotateAsync) rather than
                    // a plain WAL-byte ship: PRAGMA wal_checkpoint folds every committed frame into the .db using
                    // SQLite's own frame accounting (the wal-index mxFrame), so the final generation's base provably
                    // contains every appended event. The raw -wal byte tail read trusts a separate file handle's
                    // length, which can lag the last just-committed frame under load and silently drop it — the
                    // checkpoint base never depends on that (ADR-0029/0030; this is the litestream lesson).
                    BeforeFinalFlushForTests?.Invoke();
                    await ShipWithRecoveryAsync(RotateAsync).ConfigureAwait(false);
                    return;
                }

                if (HoldCatchUpForTests)
                    continue;

                await ShipWithRecoveryAsync(ShipPendingAsync).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // A fault that persisted across every retry attempt (or a non-recoverable error): stop pumping.
            // Appends are untouched (sync-durable); the fault surfaces via Faulted (ADR-0030) for a host probe.
            _faulted = ex;
        }
        finally
        {
            ReleaseBaseSnapshot();
        }
    }

    // A failed ship is retried by restarting the generation, never by re-appending onto a frame file the failed attempt
    // may have torn, with capped exponential backoff. The failed attempts count across passes: a restart that ships no
    // frames proves nothing of the frame path, so only acknowledged frames and manifest start the count again.
    private async Task ShipWithRecoveryAsync(Func<Task> primaryShip)
    {
        var delay = InitialRetryDelay;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await (attempt == 1 ? primaryShip() : RestartGenerationAsync()).ConfigureAwait(false);
                return;
            }
            catch (Exception) when (TakeUncountedRefusal() || ++_failedShipAttempts < MaxShipAttempts)
            {
                // Transient sink/IO fault: back off, then recover via a generation restart on the next attempt.
                await Task.Delay(delay).ConfigureAwait(false);
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, MaxRetryDelay.TotalMilliseconds));
            }
        }
    }

    // A restart a reader kept from putting its base touched no sink, so it does not spend the budget, which is for a
    // failing sink: the pump waits for the reader as a rotation does. Once the store is closing it counts, so the final
    // flush stays bounded.
    private bool TakeUncountedRefusal()
    {
        var refused = _restartBaseRefused;
        _restartBaseRefused = false;
        return refused && !_stopping;
    }

    // The recovery primitive: a retry abandons the current, possibly half-shipped, generation for a fresh one, so it
    // never appends onto a torn frame file.
    private async Task RestartGenerationAsync()
    {
        // The held base snapshot would keep this checkpoint from truncating.
        ReleaseBaseSnapshot();
        await StartGenerationAsync().ConfigureAwait(false);
        var truncated = _store.CheckpointUnderGate();
        AfterRestartCheckpointForTests?.Invoke(truncated);
        await ShipBaseAsync(truncated).ConfigureAwait(false);
        await ShipPendingAsync().ConfigureAwait(false);
    }

    // Moves to the next generation number with nothing shipped. Until a listing of the sink has succeeded, the number
    // comes from a listing (one past the highest the sink holds, continuing its numbering across restarts), so a failed
    // listing decides no number and the retry lists again: a number derived from no listing could be one the sink
    // already holds, and its base and frames would be overwritten.
    private async Task StartGenerationAsync()
    {
        var current = _generationNumber
            ?? HighestGenerationNumber(await _sink.ListGenerationsAsync().ConfigureAwait(false));
        _generationNumber = current + 1;
        _generation = FormatGeneration(current + 1);
        StartCursor();
    }

    // Restore can take a generation as soon as it has a base, so a base must hold every write the pump shipped before it,
    // a write that adds no event (a key shred, a payload rewrite) included, and no frame shipped after it may take it back
    // to an older state. Only a checkpoint that emptied the -wal gives both: every frame is in the .db, and the frames
    // that follow are commits made after it. A -wal left in place would be shipped again from its first frame, and a
    // prefix of it restores to before the base. The checkpoint must run before the read pin below, which would keep it
    // from truncating. The .db is read OFF the write gate under a read-transaction snapshot (ADR-0072), so appends keep
    // flowing; the raw bytes keep the ChaCha20 salt, so the -wal frames shipped after it decrypt on restore.
    private async Task ShipBaseAsync(bool truncated)
    {
        if (!truncated)
        {
            _restartBaseRefused = true;
            throw CheckpointKeptLogInPlace();
        }

        var baseSnapshot = _store.OpenBaseSnapshotStream();
        try
        {
            await _sink.PutBaseAsync(_generation, baseSnapshot.Stream).ConfigureAwait(false);
        }
        catch
        {
            baseSnapshot.Dispose();
            throw;
        }

        _baseSnapshot = baseSnapshot;
    }

    private void ReleaseBaseSnapshot()
    {
        _baseSnapshot?.Dispose();
        _baseSnapshot = null;
    }

    // StoreBusyException is the store's one type for contention a retry can clear; the SQLITE_BUSY inside stands for the
    // busy column the checkpoint reported. FileNamedDataSource.ForMessage keeps a URI query out of the message.
    private StoreBusyException CheckpointKeptLogInPlace() => new(
        $"The replication pump put no new base for '{FileNamedDataSource.ForMessage(_store.DataSource)}': "
        + "PRAGMA main.wal_checkpoint(TRUNCATE) could not empty the write-ahead log, because another connection was "
        + "reading the database or running its own checkpoint, and a base is put only over an empty log. Close the other "
        + "connections to this database while the store replicates.",
        new SqliteException("PRAGMA main.wal_checkpoint(TRUNCATE) reported the write-ahead log busy.", SqliteResultCodes.Busy));

    // Ship every committed -wal byte past the generation's cursor, then rotate if the WAL has grown past the threshold.
    // The head and the tail are read in one write-gate hold, the head first, so the tail covers every event up to it.
    private async Task ShipPendingAsync()
    {
        BeforeShipPassForTests?.Invoke();
        var capture = _store.ReadWalTailUnderGate(Cursor);
        var head = capture.HeadSequence;
        Interlocked.Exchange(ref _lastCapturedHead, head);

        // A Broken tail: the -wal is shorter than the shipped offset (something else checkpointed and truncated it), or
        // SQLite reset it and wrote it again from its first frame (new salts). Either way the offset no longer indexes the
        // bytes this generation shipped, and frames written since sit where an offset-relative read would skip them. So
        // the generation starts again. Reclaim is barred while replicating (ADR-0042); this covers every other checkpoint
        // of the same file.
        if (capture.Tail.Broken)
        {
            await RestartGenerationAsync().ConfigureAwait(false);
            return;
        }

        // A generation that has shipped no frames needs no manifest: its base already holds its head.
        if (capture.Tail.Bytes.Length > 0)
            await ShipFramesAsync(capture).ConfigureAwait(false);

        // The head this capture read before the bytes the sink has now acknowledged.
        await RecordHeadAsync(head).ConfigureAwait(false);
        Interlocked.Exchange(ref _durableSequence, head);

        if (Interlocked.Read(ref _shippedWalOffset) >= _checkpointThresholdBytes)
            await RotateAsync().ConfigureAwait(false);
    }

    // Rotate when the shipped WAL has grown past the threshold, and at the final flush. In ONE write-gate hold the store
    // reads the head, then the final frames past the cursor, then checkpoints(TRUNCATE), so no committed frame can slip in
    // between the read and the truncation. A new generation starts from the clean .db only after a checkpoint that also
    // truncated the -wal.
    private async Task RotateAsync()
    {
        // The held base snapshot would keep this checkpoint from truncating.
        ReleaseBaseSnapshot();
        var (capture, fullyCheckpointed) = _store.CaptureRotationUnderGate(Cursor);
        var head = capture.HeadSequence;
        Interlocked.Exchange(ref _lastCapturedHead, head);
        AfterRotationCaptureForTests?.Invoke(fullyCheckpointed);

        // A Broken tail: its bytes cannot be trusted to finish this generation, so a new one starts.
        if (capture.Tail.Broken)
        {
            await RestartGenerationAsync().ConfigureAwait(false);
            return;
        }

        // Finish the OLD generation: a NEW generation opened below from a truncated -wal has a base that already holds
        // `head`, so it gets no manifest until later frames extend it.
        if (capture.Tail.Bytes.Length > 0)
            await ShipFramesAsync(capture).ConfigureAwait(false);

        // A concurrent reader can hold the WAL open so the checkpoint can't truncate it (SQLite reports busy). Then stay
        // on this generation and keep shipping its growing -wal; the next rotation attempt retries.
        if (!fullyCheckpointed)
        {
            // The head this capture read before the frames the sink has now acknowledged.
            await RecordHeadAsync(head).ConfigureAwait(false);
            Interlocked.Exchange(ref _durableSequence, head);
            return;
        }

        await StartGenerationAsync().ConfigureAwait(false);
        // The .db was checkpointed under the gate above; stream its clean post-checkpoint image OFF the gate as
        // the new generation's base (ADR-0072). It is stable to read off-gate because the pump is the sole serial
        // checkpointer and appends touch only the (freshly truncated) -wal, so the base provably contains every
        // event up to `head`, and the new generation's -wal restarts from offset 0.
        await ShipBaseAsync(fullyCheckpointed).ConfigureAwait(false);
        // The head this capture read before the checkpoint whose base the sink has now acknowledged.
        Interlocked.Exchange(ref _durableSequence, head);
    }

    // The completeness watermark (ADR-0053) is put only once its frames are durable: it promises a restore of this
    // generation reaches the capture's head, so one that opens below it fails closed. CommittedWalBytes is the length the
    // generation's frames file now holds. Acknowledged frames and manifest prove the sink's write path, so the failed
    // attempts start again.
    private async Task ShipFramesAsync(WalCapture capture)
    {
        await _sink.AppendFramesAsync(_generation, capture.Tail.Bytes).ConfigureAwait(false);
        var committedWalBytes = Advance(capture.Tail);
        // The generation is bound to its -wal run's salts now, so a reset reads as a Broken tail.
        ReleaseBaseSnapshot();
        await _sink.PutManifestAsync(
            _generation,
            new ReplicationManifest { HeadSequence = capture.HeadSequence, CommittedWalBytes = committedWalBytes }).ConfigureAwait(false);
        _recordedHead = capture.HeadSequence;
        _failedShipAttempts = 0;
    }

    // The cursor of the current generation: its shipped offset and the salts its frames were read under.
    private WalCursor Cursor => new(Interlocked.Read(ref _shippedWalOffset), _generationSalts);

    // Moves the shipped offset past `tail`'s bytes, which the sink has acknowledged, and returns the new offset; the first
    // shipped bytes bind the generation to their log's salts. The one writer that moves the offset up.
    private long Advance(WalTail tail)
    {
        _generationSalts ??= tail.Salts;
        return Interlocked.Add(ref _shippedWalOffset, tail.Bytes.Length);
    }

    // A generation that has shipped nothing past its base: offset 0, no salts bound, no manifest recorded.
    private void StartCursor()
    {
        Interlocked.Exchange(ref _shippedWalOffset, 0);
        _generationSalts = null;
        _recordedHead = 0;
    }

    // Before a durable position moves to `head` on a generation that has shipped frames: when its latest manifest records
    // a lower head, record `head` first. The head of a capture is read before its tail, so a commit another store makes
    // between the two reads is shipped under an earlier head; a later pass with no new bytes then moves the durable
    // position to it, so a manifest records that head first. With one store on the file the heads match and this puts
    // nothing.
    private async Task RecordHeadAsync(long head)
    {
        if (_generationSalts is null || head <= _recordedHead)
            return;

        await _sink.PutManifestAsync(
            _generation,
            new ReplicationManifest { HeadSequence = head, CommittedWalBytes = Interlocked.Read(ref _shippedWalOffset) })
            .ConfigureAwait(false);
        _recordedHead = head;
    }

    private static long HighestGenerationNumber(IReadOnlyList<string> generations)
    {
        long highest = 0;
        foreach (var generation in generations)
        {
            if (long.TryParse(generation, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > highest)
                highest = n;
        }

        return highest;
    }

    private static string FormatGeneration(long number) =>
        number.ToString(GenerationFormat, CultureInfo.InvariantCulture);

    /// <summary>
    /// Synchronously stops the pump and blocks until its final flush completes, so replication is durable up to
    /// dispose (once the store is closing, <see cref="MaxShipAttempts"/> bounds the retries; a sink call that never
    /// completes is not bounded). For a
    /// filesystem sink this is fast; an async host should prefer <see cref="DisposeAsync"/> so it does not park a
    /// pool thread on the flush.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return; // already closed via Dispose or DisposeAsync — never double-flush or touch a disposed _wake
        SignalStop();
        try
        {
            // Block until the final flush completes so replication is durable up to dispose. For the filesystem
            // sink this is fast; an async sink (blob) flushes here too. A pump fault already returned the loop.
            _loop.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _faulted = ex;
        }

        _wake.Dispose();
    }

    /// <summary>
    /// Asynchronously stops the pump and awaits its final flush — the same "durable up to dispose" guarantee as
    /// <see cref="Dispose"/>, but without blocking the calling thread on the pump's async work. An
    /// <c>await using</c> host keeps its pool thread free instead of parking it on <c>GetResult()</c>, which under a
    /// saturated pool is the sync-over-async block that feeds ThreadPool starvation (ADR-0082).
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return; // already closed via Dispose or DisposeAsync
        SignalStop();
        try
        {
            // Await (never block) the final flush: identical completion semantics to Dispose's join, so replication
            // is equally durable up to dispose — the calling thread is simply freed while the flush runs.
            await _loop.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _faulted = ex;
        }

        _wake.Dispose();
    }

    // Stop new wakes and unblock the loop so it runs its final flush before exiting. Shared by both close paths.
    private void SignalStop()
    {
        _stopping = true;
        _subscription.Dispose();  // stop new wakes
        Wake();                   // unblock the loop so it runs the final flush (retried past a transient blip)
    }
}
