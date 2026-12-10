using System.Security.Cryptography;

namespace Metatron.Sqlite;

/// <summary>
/// A bounded, least-recently-used cache of unwrapped per-stream data keys (Metatron ADR-0067), so the hot
/// crypto-shredding read path does not unwrap a key per row while a store touching millions of distinct
/// scopes (stream ids, or labelled pairs: ADR-0103) stays memory-bounded instead of accumulating keys until it runs out of memory. On
/// eviction (and on overwrite and dispose) the evicted key bytes are zeroed with
/// <see cref="CryptographicOperations.ZeroMemory"/> — otherwise eviction would leak key material back into
/// the heap that ADR-0038 is careful to scrub.
/// </summary>
/// <remarks>
/// <para><b>Not internally synchronized.</b> Every method must be called under the owning store's key gate —
/// the single lock that also serializes the ADR-0044 shred/read ordering. Adding a second lock here would
/// reintroduce that ordering hazard, so the cache deliberately has none; it is an implementation detail of
/// <see cref="SqliteEventStore"/>.</para>
/// <para><b>Clone-on-handout (the eviction-safety invariant).</b> The stored array is the sole zeroable copy
/// and never escapes the cache: <see cref="TryGet"/> returns a clone, and <see cref="Set"/> takes ownership
/// of the array it is handed. So a reader that fetched a key, released the gate, and is mid-decrypt holds its
/// own clone — a concurrent eviction zeroing the cached array can never corrupt it. (The store decrypts
/// after releasing the key gate, so without this the naive design would have a use-after-zero race.)</para>
/// <para><b>Tombstones.</b> A <see langword="null"/> value is a shredded-scope tombstone (distinct from
/// absent); it counts against the bound and is evictable. Evicting a tombstone is safe because the database
/// null key row is the source of truth — a re-read still yields the shredded marker and still blocks appends
/// — so the cache is only an accelerator, never the authority. (Tombstones are not pinned: pinning them would
/// let a high-cardinality shred storm defeat the bound.)</para>
/// </remarks>
internal sealed class DataKeyCache
{
    // (scope, key) where key is the unwrapped data key, or null for a shredded tombstone. Stored in a
    // LinkedListNode so recency reordering is O(1) and an in-place overwrite reuses the node.
    private readonly record struct Entry(PayloadKeyScope Scope, byte[]? Key);

    private readonly int _capacity;
    private readonly Dictionary<PayloadKeyScope, LinkedListNode<Entry>> _index;
    // Most-recently-used at the head, least-recently-used at the tail — the tail is the eviction victim.
    private readonly LinkedList<Entry> _recency = new();

    public DataKeyCache(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
        _index = new Dictionary<PayloadKeyScope, LinkedListNode<Entry>>(); // a record struct compares its strings ordinally
    }

    /// <summary>The number of cached scopes (live keys + tombstones); never exceeds the configured capacity.</summary>
    internal int Count => _index.Count;

    /// <summary>
    /// Looks up <paramref name="scope"/>. On a hit, moves it to most-recently-used and sets
    /// <paramref name="key"/> to a clone of the cached key (or <see langword="null"/> for a shredded
    /// tombstone) so the caller can never hold the cache's own zeroable array; returns <see langword="true"/>.
    /// On a miss, sets <paramref name="key"/> to <see langword="null"/> and returns <see langword="false"/>.
    /// </summary>
    public bool TryGet(PayloadKeyScope scope, out byte[]? key)
    {
        if (_index.TryGetValue(scope, out var node))
        {
            _recency.Remove(node);
            _recency.AddFirst(node);
            key = node.Value.Key is { } cached ? (byte[])cached.Clone() : null;
            return true;
        }

        key = null;
        return false;
    }

    /// <summary>
    /// Inserts or updates <paramref name="scope"/> at most-recently-used, taking ownership of
    /// <paramref name="key"/> — the caller must not retain, mutate, or zero it afterwards
    /// (<see langword="null"/> records a shredded tombstone). Any prior key bytes for the scope are zeroed,
    /// and while over capacity the least-recently-used entries are evicted, each evicted key zeroed.
    /// </summary>
    public void Set(PayloadKeyScope scope, byte[]? key)
    {
        if (_index.TryGetValue(scope, out var existing))
        {
            // Overwrite (a re-wrap/re-mint, or a shred poison): zero the OLD key bytes before replacing them —
            // the cache owns that array and no reader holds it (clone-on-handout), so it is safe to scrub now.
            if (existing.Value.Key is { } old)
                CryptographicOperations.ZeroMemory(old);
            existing.Value = new Entry(scope, key);
            _recency.Remove(existing);
            _recency.AddFirst(existing);
            return;
        }

        var node = new LinkedListNode<Entry>(new Entry(scope, key));
        _index[scope] = node;
        _recency.AddFirst(node);

        // Evict from the LRU tail until within capacity, zeroing each evicted key (ADR-0038 hygiene on
        // eviction). The just-added MRU head is never the victim while capacity >= 1.
        while (_index.Count > _capacity)
        {
            var victim = _recency.Last!;
            if (victim.Value.Key is { } evicted)
                CryptographicOperations.ZeroMemory(evicted);
            _index.Remove(victim.Value.Scope);
            _recency.RemoveLast();
        }
    }

    /// <summary>
    /// Drops <paramref name="scope"/> from the cache (a no-op when absent), zeroing its key bytes. Used when a
    /// transaction that may have minted the scope's key rolled back: the key row is gone from the database, so
    /// the cached copy must not outlive it — the next use re-reads the key table (the source of truth) and mints
    /// afresh if needed. Safe for readers: every handout is a clone.
    /// </summary>
    public void Remove(PayloadKeyScope scope)
    {
        if (!_index.Remove(scope, out var node))
            return;

        if (node.Value.Key is { } key)
            CryptographicOperations.ZeroMemory(key);
        _recency.Remove(node);
    }

    /// <summary>
    /// Drops every labelled scope of <paramref name="streamId"/>, zeroing their keys. A whole-stream shred calls this:
    /// a label's key is wrapped under the stream's key (ADR-0103), so destroying the stream's key must also retire every
    /// cached child, and the next use re-reads the key table and finds the stream's tombstone. Costs one pass over the
    /// bounded cache, on a path as rare as a shred. Safe for readers: every handout is a clone.
    /// </summary>
    public void RemoveLabelsOf(string streamId)
    {
        List<PayloadKeyScope>? labelled = null;
        foreach (var scope in _index.Keys)
        {
            if (scope.IsLabelled && scope.StreamId == streamId)
                (labelled ??= []).Add(scope);
        }

        if (labelled is null)
            return;
        foreach (var scope in labelled)
            Remove(scope);
    }

    /// <summary>
    /// Zeros every cached key and clears the cache — the dispose path (Metatron ADR-0038). Afterwards the
    /// cache holds nothing and every key byte it owned is scrubbed.
    /// </summary>
    public void ClearAndZero()
    {
        foreach (var node in _index.Values)
        {
            if (node.Value.Key is { } key)
                CryptographicOperations.ZeroMemory(key);
        }

        _index.Clear();
        _recency.Clear();
    }
}
