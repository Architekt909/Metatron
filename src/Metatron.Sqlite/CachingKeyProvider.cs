using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace Metatron.Sqlite;

/// <summary>
/// An <see cref="IKeyProvider"/> decorator that memoizes each key by name, so the OS keystore (DPAPI /
/// Keychain / Secret Service) is unlocked once per key name for the life of this instance instead of on every
/// store-open (Metatron ADR-0085). A process that opens many stores sharing a key — or reopens one repeatedly —
/// pays the keystore round-trip once, not per open.
/// </summary>
/// <remarks>
/// <para>
/// <b>Additive and opt-in.</b> A provider you do NOT wrap is byte-for-byte unchanged; this decorator caches
/// only where a consumer deliberately constructs it, and it wraps the OS provider a consumer already builds
/// (typically <see cref="KeyProviderSelector.Select"/>). It changes no existing provider's default.
/// </para>
/// <para>
/// <b>Clone-on-handout (the zeroing-safety invariant).</b> The cached array is the sole zeroable copy and never
/// escapes: the inner provider's bytes are cloned into the cache, and every <see cref="GetOrCreateKey"/> returns
/// a fresh clone. So a caller that zeros the key it received can never corrupt the cache, and
/// <see cref="Dispose"/> can scrub the cached masters with
/// <see cref="CryptographicOperations.ZeroMemory(System.Span{byte})"/> (Metatron ADR-0038) without racing a
/// live reader's copy. A cache miss serializes on a single gate so a name unlocks the keystore exactly once even
/// under concurrent opens; a failed unlock is not cached, so a transient keystore error (locked/unreachable) is
/// retried on the next call rather than poisoned permanently.
/// </para>
/// <para>
/// <b>Lookup (Metatron ADR-0100).</b> <see cref="TryGetKey"/> shares this one cache and its gate with
/// <see cref="GetOrCreateKey"/> and <see cref="RevokeKey"/>, so a revoked key cannot be served to a lookup, and a
/// lookup cannot race a revoke. Only a validated hit is cached: an absent key or a failed lookup caches nothing, so a key
/// restored later is found on the next call. <see cref="CanLookUp"/> reports the inner provider's real capability, and a
/// warm cache does not change that answer.
/// </para>
/// <para>
/// <b>Full-surface forwarding.</b> The decorator is an <see cref="IRevocableKeyProvider"/> regardless of the
/// inner provider's type, so wrapping a revocable provider in a cache does not silently hide revocation from the
/// store's runtime gate (<c>provider as IRevocableKeyProvider is { CanRevoke: true }</c>). <see cref="CanRevoke"/>
/// reflects the inner provider's real capability; <see cref="RevokeKey"/> invalidates the cached copy (zeroing
/// it) before destroying the key in the inner provider, so a revoked key is never handed out again.
/// </para>
/// <para>
/// <b>Ownership.</b> This decorator takes ownership of the wrapped <c>inner</c> provider: <see cref="Dispose"/> disposes
/// the inner provider when it is <see cref="IDisposable"/> (e.g. the libsecret provider owns a native handle),
/// so a consumer can construct <c>new CachingKeyProvider(KeyProviderSelector.Select(...))</c>, hand it to the
/// store, and dispose one object. Do not also dispose the inner separately. Ownership transfer reaches only a
/// directly-wrapped <see cref="IDisposable"/> inner, and disposal does not chain through
/// <see cref="ScopedKeyProvider"/> (which is not <see cref="IDisposable"/>): keep a reference to this cache — it
/// is the disposable object in the chain — and dispose it, and wrap the disposable OS provider directly in the
/// cache (e.g. <c>new ScopedKeyProvider(new CachingKeyProvider(osProvider), scope)</c>) so that dispose reaches it.
/// </para>
/// </remarks>
public sealed class CachingKeyProvider : IRevocableKeyProvider, IKeyLookup, IDisposable
{
    private readonly IKeyProvider _inner;

    // The gate serializes a cache miss end-to-end (miss check → inner unlock → cache fill), so a given name
    // unlocks the keystore exactly once even under concurrent store-opens, and so Dispose's scrub never races a
    // fill. A single gate (not per-name) is deliberate: key resolution happens at store-open, not on a hot loop,
    // so global serialization of the rare miss is cheaper than the bookkeeping of per-name locks.
    private readonly Lock _gate = new();

    // name -> the sole zeroable master copy of the key (ordinal: key names are exact identifiers, never
    // culture-compared). Handouts are clones; the master is scrubbed on revoke/dispose.
    private readonly Dictionary<string, byte[]> _cache = new(StringComparer.Ordinal);

    private bool _disposed;

    /// <summary>
    /// Wraps <paramref name="inner"/> with a per-name key cache. The decorator advertises
    /// <see cref="IRevocableKeyProvider"/> regardless of the inner provider's type; whether it can actually
    /// revoke is reported faithfully by <see cref="CanRevoke"/>.
    /// </summary>
    /// <param name="inner">
    /// The provider to memoize (typically an OS-native provider from <see cref="KeyProviderSelector.Select"/>).
    /// Ownership transfers to this instance — see the type remarks. Must not be <see langword="null"/>.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="inner"/> is <see langword="null"/>.</exception>
    public CachingKeyProvider(IKeyProvider inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Returns a clone of the cached key on a hit; on a miss, resolves it through the inner provider under the
    /// gate (so the keystore unlocks once for this name), clones the bytes into the cache, and returns another
    /// clone. The name is the cache identity: <paramref name="sizeInBytes"/> is honored by the inner provider on
    /// first mint and ignored on a hit, matching the <see cref="IKeyProvider"/> contract that one name resolves
    /// to one key for the life of the log.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">This provider has been disposed.</exception>
    public byte[] GetOrCreateKey(string name, int sizeInBytes = KeyMaterial.DefaultKeyBytes)
    {
        // The cache inspects and returns its own state on a hit, before the inner provider runs — so unlike
        // ScopedKeyProvider (which delegates to a single authoritative guard), it must OWN these validations, or a
        // cache hit would silently bypass the wrapped provider's fail-closed checks: a null/empty name would
        // surface a raw dictionary error, and a bad size would hand back a wrong-length key at reduced strength.
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sizeInBytes);
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_gate)
        {
            // Re-check disposed inside the gate: Dispose scrubs the masters under the same gate, so this closes
            // the window where a concurrent Dispose could zero a master we are about to clone out.
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_cache.TryGetValue(name, out var cached))
            {
                // A hit must fail closed exactly as the unwrapped provider would (KeyMaterial.RequireLength, the
                // shared ADR-0014 guard): refuse a cached key whose length does not match the requested size,
                // rather than silently hand back a differently-sized key.
                KeyMaterial.RequireLength(cached, sizeInBytes, "CachingKeyProvider (cached key)");
                return (byte[])cached.Clone();
            }

            // Miss. Delegate to the inner provider (which mints/validates a key of the requested size and fails
            // closed), then take an independent clone as our master so the inner's array lifetime — it may hand
            // back its own cached reference — never entangles with our zeroing. An exception here is not cached:
            // we add nothing, so a transient keystore failure is retried on the next call.
            var master = (byte[])_inner.GetOrCreateKey(name, sizeInBytes).Clone();
            _cache[name] = master;
            return (byte[])master.Clone();
        }
    }

    /// <inheritdoc/>
    /// <remarks>True only when the inner provider is an <see cref="IKeyLookup"/> that can look up right now. A warm cache
    /// does not count: the cache can only answer for names it has already seen, not report that a key is absent.</remarks>
    public bool CanLookUp => _inner is IKeyLookup { CanLookUp: true };

    /// <inheritdoc/>
    /// <remarks>A hit comes from the cache as a clone, validated for size. A miss asks the inner provider under the gate,
    /// and caches a found key as a validated clone. An absent key and a failed lookup cache nothing (ADR-0100), so a key
    /// restored later is found on the next call and a keystore error is retried.</remarks>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null or empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sizeInBytes"/> is zero or negative.</exception>
    /// <exception cref="ObjectDisposedException">This provider has been disposed.</exception>
    /// <exception cref="InvalidOperationException">The inner provider cannot look up a key.</exception>
    public bool TryGetKey(string name, int sizeInBytes, [NotNullWhen(true)] out byte[]? key)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sizeInBytes);
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Checked before the cache, deliberately: an answer from a warm cache would claim a capability the inner
        // provider lacks, and that claim is exactly what a caller that must never mint depends on (ADR-0100).
        if (_inner is not IKeyLookup { CanLookUp: true } lookup)
            throw new InvalidOperationException(
                "This CachingKeyProvider wraps a key provider that cannot look up an existing key (CanLookUp is false). " +
                "Wrap a provider that implements IKeyLookup, or a DelegateKeyProvider with a lookup delegate (Metatron ADR-0100).");

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this); // Dispose scrubs the masters under this gate

            if (_cache.TryGetValue(name, out var cached))
            {
                KeyMaterial.RequireLength(cached, sizeInBytes, "CachingKeyProvider (cached key)");
                key = (byte[])cached.Clone();
                return true;
            }

            // Ask under the gate so a concurrent RevokeKey cannot run between this lookup and the cache fill below,
            // which would re-cache and serve a revoked key. A false result adds no cache entry: an absent key must be
            // found by the next call once it has been restored.
            if (!lookup.TryGetKey(name, sizeInBytes, out var found))
            {
                key = null;
                return false;
            }

            var master = (byte[])KeyMaterial.RequireLength(found, sizeInBytes, "CachingKeyProvider (looked-up key)").Clone();
            _cache[name] = master;
            key = (byte[])master.Clone();
            return true;
        }
    }

    /// <inheritdoc/>
    /// <remarks>True only when the inner provider is an <see cref="IRevocableKeyProvider"/> that can revoke right
    /// now — the cache advertises no capability the inner lacks (mirrors <see cref="ScopedKeyProvider"/>).</remarks>
    public bool CanRevoke => _inner is IRevocableKeyProvider revocable && revocable.CanRevoke;

    /// <inheritdoc/>
    /// <remarks>Drops and zeros this name's cached copy first, then forwards the destroy to the inner provider,
    /// so a key being revoked can never be handed out from the cache afterwards. If the inner destroy throws, the
    /// entry is already gone and the next <see cref="GetOrCreateKey"/> re-resolves through the inner.</remarks>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null or empty.</exception>
    /// <exception cref="ObjectDisposedException">This provider has been disposed.</exception>
    /// <exception cref="InvalidOperationException">The inner provider is not an <see cref="IRevocableKeyProvider"/>.</exception>
    public void RevokeKey(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Refuse only when the inner is structurally non-revocable — matching ScopedKeyProvider, so the error is
        // the same whether or not a cache sits in the path. When the inner is revocable but cannot revoke right
        // now, forward so its own authoritative ADR-0061 refusal surfaces.
        if (_inner is not IRevocableKeyProvider revocable)
            throw new InvalidOperationException(
                "This CachingKeyProvider wraps a non-revocable key provider (the inner provider is not an " +
                "IRevocableKeyProvider), so it cannot revoke (CanRevoke is false). Wrap a revocable provider, " +
                "an OS-keystore provider or a DelegateKeyProvider with a destroy delegate, to enable " +
                "propagating crypto-erasure (Metatron ADR-0061).");

        lock (_gate)
        {
            // Re-check disposed inside the gate (Dispose runs under the same gate), so a revoke racing a dispose
            // never forwards a destroy to an already-torn-down inner.
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Invalidate + zero our copy, then forward the destroy — all under the gate. Forwarding the destroy
            // outside the gate would let a concurrent GetOrCreateKey miss re-resolve the key from the inner before
            // the destroy lands and re-cache it, resurrecting a revoked key we would then serve indefinitely. The
            // gate is reentrant and the inner never calls back in, so holding it across the destroy is
            // deadlock-safe (same discipline as the miss path holding it across the inner unlock).
            if (_cache.Remove(name, out var master))
                CryptographicOperations.ZeroMemory(master);

            revocable.RevokeKey(name);
        }
    }

    /// <summary>
    /// Zeros every cached key (Metatron ADR-0038) and disposes the inner provider if it is
    /// <see cref="IDisposable"/> (ownership transfer — see the type remarks). Idempotent.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;

            foreach (var master in _cache.Values)
                CryptographicOperations.ZeroMemory(master);
            _cache.Clear();
        }

        // Dispose the inner outside the gate — the inner's teardown must not run while we hold the key gate, and
        // by here our own key material is already scrubbed.
        (_inner as IDisposable)?.Dispose();
    }
}
