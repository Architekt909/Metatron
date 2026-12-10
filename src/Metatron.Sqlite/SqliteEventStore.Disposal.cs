using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

// Teardown: the close order that keeps replication durable to the last append (ADR-0029), drains readers and
// notifier callbacks, and zeroes key material (ADR-0038).
public sealed partial class SqliteEventStore
{
    /// <summary>
    /// Closes the writer connection and releases this store's idle pooled read connections, so the database
    /// file unlocks deterministically on dispose.
    /// </summary>
    public void Dispose()
    {
        if (!TryBeginClose())
            return; // a Dispose is already in progress / done — never double-flush the pump or double-close

        // Stop and final-flush the replication pump before closing the connection: its final flush ships the last
        // -wal frames through the still-open writer gate (ADR-0029), so replication is durable up to dispose. No
        // append can land between the flush and the close now — _closing already bars them (ADR-0043). The pump's
        // own gated reads do NOT check _closing, so the final flush still runs.
        _replicationPump?.Dispose();

        CompleteClose();
    }

    /// <summary>
    /// Asynchronously closes the store (the async twin of <see cref="Dispose"/>): it awaits the replication pump's
    /// final flush instead of blocking on it, so an <c>await using</c> host does not park a pool thread on the
    /// flush — the sync-over-async block that, under a saturated pool, feeds ThreadPool starvation. The teardown
    /// ORDER and every guarantee are identical to <see cref="Dispose"/> (stop appends, final-flush replication
    /// durably, drain the notifier, close the connection, zero key material); see there for the rationale. ADR-0082.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (!TryBeginClose())
            return; // a close is already in progress / done — never double-flush the pump or double-close

        // Await the pump's final flush (durable up to dispose, ADR-0029) instead of blocking a pool thread on it.
        // This is the only step that differs from Dispose.
        if (_replicationPump is not null)
            await _replicationPump.DisposeAsync().ConfigureAwait(false);

        // Drain the notifier without parking a pool thread on a slow subscriber, then finish exactly as Dispose does.
        if (_notifier is EventNotifier notifier)
            await notifier.QuiesceAsync().ConfigureAwait(false);

        FinishClose();
    }

    // Stop new appends first (ADR-0043): set _closing under the write gate before the pump's final flush. Both
    // append paths re-check _closing after acquiring the gate, so an append that passed the pre-gate
    // _disposed check can no longer win the gate and commit a row after the pump already shipped its final
    // tail — which would be local-durable but never replicated. It is set under the gate (not just volatile)
    // so it is ordered against an in-flight append that already holds the gate: that append finishes, then the
    // next contender sees _closing. Returns false when a close already began, which makes disposal idempotent.
    // A replicating store first reads its head, in the same gate hold, while the writer connection is open: the
    // replication status answers from it before _closing is set, so from then on it reads no connection. A failed read
    // is kept for the status to report, never thrown, so a close goes on.
    private bool TryBeginClose()
    {
        lock (_writeGate)
        {
            if (_closing)
                return false;
            if (_replicationPump is not null)
            {
                try
                {
                    _headAtClose = new HeadAtClose((HeadReadAtCloseForTests ?? ReadHeadSequence)(_writeConnection), null);
                }
                catch (SqliteException ex)
                {
                    _headAtClose = new HeadAtClose(null, ex);
                }
            }

            _closing = true;

            return true;
        }
    }

    // Everything after the replication pump's final flush, for Dispose: drain the notifier, then FinishClose.
    private void CompleteClose()
    {
        // Drain the notifier before closing (ADR-0049): a subscriber callback can read this store (the
        // notifier+pump "live view" composition is the canonical example), and it runs on the notifier's
        // background drainer. _closing is already set, so no NEW append can announce a head; quiescing here waits
        // for any in-flight / pending delivery to finish while the connection is still open — so a late callback
        // can never touch a disposed store (an ObjectDisposedException swallowed as a degradation, the silent
        // "live view stops updating" footgun). This makes teardown order-robust: disposing the store before the
        // (caller-owned) notifier is safe, not just the documented notifier-first order. The store does NOT
        // dispose the notifier — the caller owns its lifetime; it only drains it. Only the shipped EventNotifier
        // exposes the drain; a custom IEventNotifier keeps best-effort behavior (its callbacks must already
        // tolerate a closing store, the IEventNotifier contract).
        (_notifier as EventNotifier)?.Quiesce();
        FinishClose();
    }

    // Everything after the notifier is drained, shared by Dispose and DisposeAsync so the order is written once: close
    // the writer connection, wait for in-flight reads, release the pool, and zero the key material.
    private void FinishClose()
    {
        lock (_writeGate)
        {
            if (_disposed)
                return; // idempotent: a second close is a no-op, never a double-close of the connection
            _disposed = true;
            _writeConnection.Dispose();
        }

        // Let every off-gate read that started before _disposed was set finish before its connection's pool is
        // cleared and the keys it may still be using are zeroed (see _activeReads).
        WaitForInFlightReads();

        _factory.ClearPool();

        // Zero the plaintext key material now that the store is closed (ADR-0038): the chain HMAC key, the payload
        // master key, and every cached unwrapped per-stream data key are CSPRNG secrets that otherwise sit in the GC
        // heap (recoverable from a process dump / page file) for the process lifetime. Safe here because no read can
        // still be using these arrays: gated reads finished before the close took the gate, and WaitForInFlightReads
        // above drained every off-gate read after _disposed barred new ones. A raw database key is zeroed the same way
        // when this was its last store (ADR-0102). A database password is the one secret this cannot wipe: it stays in
        // the factory's immutable connection string for the store's lifetime.
        ZeroKeyMaterial();
        _factory.ReleaseRawKey();
    }

    // Overwrites all in-memory key material with zeros (ADR-0038). Called from FinishClose, after the writer
    // connection is closed. Idempotent and null-safe. CryptographicOperations.ZeroMemory overwrites the array
    // contents in place (the readonly reference is untouched), so it works on the readonly key fields.
    private void ZeroKeyMaterial()
    {
        if (_chainKey is not null)
            CryptographicOperations.ZeroMemory(_chainKey);
        if (_payloadMasterKey is not null)
            CryptographicOperations.ZeroMemory(_payloadMasterKey);

        // Zero every cached unwrapped data key and clear the bounded cache (ADR-0038/ADR-0067), under _keyGate
        // — matching every other access to it. The cache owns the only zeroable copy of each key (clone-on-
        // handout), and the close drains every in-flight read before calling this (WaitForInFlightReads), so no
        // live decrypt holds one of these arrays.
        lock (_keyGate)
            _dataKeys.ClearAndZero();
    }
}
