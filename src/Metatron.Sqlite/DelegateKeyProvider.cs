using System.Diagnostics.CodeAnalysis;

namespace Metatron.Sqlite;

/// <summary>
/// An <see cref="IKeyProvider"/> that resolves key material through a caller-supplied function, so a consumer
/// can source keys from anywhere — a cloud secret manager (Azure Key Vault, AWS Secrets Manager), an injected
/// environment variable, a KMS, an HSM, or an already-loaded byte array — without authoring a whole provider
/// class (Metatron ADR-0031). This is the cross-platform escape hatch the OS-keystore providers
/// (<see cref="DpapiKeyProvider"/> is Windows-only; <see cref="MacKeychainKeyProvider"/> macOS-only;
/// <see cref="LibsecretKeyProvider"/> Linux-only) cannot be: it runs anywhere and defers where the bytes come
/// from entirely to the consumer.
/// </summary>
/// <remarks>
/// <para>
/// The function receives the key <c>name</c> and the requested <c>sizeInBytes</c> and must return exactly that
/// many bytes. Two responsibilities stay with the caller, because only the caller's backing store can honor
/// them (Metatron ADR-0001/ADR-0014):
/// </para>
/// <list type="bullet">
/// <item><b>Determinism per name.</b> The same <c>name</c> must resolve to the same key for the life of the
/// log — the encryption/HMAC keys are not rotated by re-fetching (a different key bricks decryption and breaks
/// the tamper-evident chain). Back the delegate with durable storage, not a freshly-minted random per call.</item>
/// <item><b>Fail closed.</b> If the key cannot be produced (vault unreachable, secret missing), the delegate
/// should throw — never return a fallback or a wrong key. That exception propagates unwrapped, because the
/// consumer's own error (e.g. an Azure SDK exception) is the most actionable message; Metatron does not
/// swallow or reinterpret it.</item>
/// </list>
/// <para>
/// What this type does guarantee: it validates its inputs, invokes the delegate, and validates the delegate's
/// output is non-null and exactly <c>sizeInBytes</c> long — turning a consumer mistake into a loud, actionable
/// exception rather than a silently mis-sized key. The returned array is handed back as-is (no extra copy), so
/// the secret is not duplicated in memory beyond what the delegate already holds. The key never enters the
/// event log or the diagnostic trace.
/// </para>
/// <para>
/// <b>Revocation (Metatron ADR-0061).</b> Supply a second <c>destroy</c> delegate to make this an
/// <see cref="IRevocableKeyProvider"/> that can destroy key material (e.g. disable or schedule-delete a KMS
/// key), enabling propagating crypto-erasure. Constructed without it, <see cref="CanRevoke"/> is
/// <see langword="false"/> and the provider is non-revocable — the existing single-argument constructor is
/// unchanged. Like <c>resolve</c>, the <c>destroy</c> delegate's own exception propagates unwrapped (fail
/// closed), and idempotence on an already-absent key is the delegate's responsibility.
/// </para>
/// <para>
/// <b>Lookup (Metatron ADR-0100).</b> Supply a third <c>lookup</c> delegate to answer "does this key exist?" without
/// creating one: it returns the stored bytes, or <see langword="null"/> for an absent key. Only the caller's backing
/// store knows the answer, so without this delegate <see cref="CanLookUp"/> is <see langword="false"/> and the capability
/// is not offered; it is never inferred from <c>resolve</c>, which may mint. Like <c>resolve</c>, a <c>lookup</c> that
/// cannot ask (vault unreachable) must throw, and its exception propagates unwrapped. Its result is validated for size.
/// </para>
/// </remarks>
public sealed class DelegateKeyProvider : IRevocableKeyProvider, IKeyLookup
{
    private readonly Func<string, int, byte[]> _resolve;
    private readonly Action<string>? _destroy;
    private readonly Func<string, int, byte[]?>? _lookup;

    /// <summary>
    /// Creates a provider that resolves each key via <paramref name="resolve"/>, a function of
    /// <c>(name, sizeInBytes)</c> returning exactly <c>sizeInBytes</c> bytes. See the type remarks for the
    /// determinism and fail-closed responsibilities the function must honor.
    /// </summary>
    /// <param name="resolve">The key-resolving function. Must not be <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="resolve"/> is <see langword="null"/>.</exception>
    public DelegateKeyProvider(Func<string, int, byte[]> resolve)
        : this(resolve, destroy: null)
    {
    }

    /// <summary>
    /// Creates a revocable provider that resolves keys via <paramref name="resolve"/> and destroys them via
    /// <paramref name="destroy"/> (Metatron ADR-0061). With a non-null <paramref name="destroy"/>,
    /// <see cref="CanRevoke"/> is <see langword="true"/> and <see cref="RevokeKey"/> invokes it (e.g. to
    /// disable or schedule-delete a KMS/vault key); pass <see langword="null"/> for a non-revocable provider.
    /// See the type remarks for the determinism and fail-closed responsibilities both delegates must honor.
    /// </summary>
    /// <param name="resolve">The key-resolving function. Must not be <see langword="null"/>.</param>
    /// <param name="destroy">
    /// An optional key-destroying action of <c>name</c>; <see langword="null"/> makes the provider
    /// non-revocable. It must be idempotent on an already-absent key and throw (fail closed) if the destroy
    /// genuinely fails.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="resolve"/> is <see langword="null"/>.</exception>
    public DelegateKeyProvider(Func<string, int, byte[]> resolve, Action<string>? destroy)
        : this(resolve, destroy, lookup: null)
    {
    }

    /// <summary>
    /// Creates a provider that also answers read-only lookups via <paramref name="lookup"/> (Metatron ADR-0100). See the
    /// type remarks for the responsibilities every delegate must honor.
    /// </summary>
    /// <param name="resolve">The key-resolving function. Must not be <see langword="null"/>.</param>
    /// <param name="destroy">An optional key-destroying action; <see langword="null"/> makes the provider non-revocable.</param>
    /// <param name="lookup">
    /// An optional function of <c>(name, sizeInBytes)</c> that returns the stored key, or <see langword="null"/> when no key
    /// exists under that name, and creates nothing. <see langword="null"/> means this provider does not offer lookup.
    /// It must throw (fail closed) when it cannot ask; a keystore that is merely unreachable is not an absent key.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="resolve"/> is <see langword="null"/>.</exception>
    public DelegateKeyProvider(Func<string, int, byte[]> resolve, Action<string>? destroy, Func<string, int, byte[]?>? lookup)
    {
        ArgumentNullException.ThrowIfNull(resolve);
        _resolve = resolve;
        _destroy = destroy;
        _lookup = lookup;
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null or empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sizeInBytes"/> is zero or negative.</exception>
    /// <exception cref="InvalidOperationException">
    /// The delegate returned <see langword="null"/> or an array whose length is not <paramref name="sizeInBytes"/>.
    /// </exception>
    public byte[] GetOrCreateKey(string name, int sizeInBytes = KeyMaterial.DefaultKeyBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sizeInBytes);

        // The delegate is consumer code; if it throws (e.g. vault unreachable) we let that propagate unwrapped
        // — the consumer's own exception is more actionable than anything we could substitute (fail closed).
        var key = _resolve(name, sizeInBytes)
            ?? throw new InvalidOperationException(
                $"The key-resolver delegate returned null for key '{name}'. It must return exactly {sizeInBytes} bytes " +
                "of key material (and never null: to fail closed, throw from the delegate instead).");

        if (key.Length != sizeInBytes)
            throw new InvalidOperationException(
                $"The key-resolver delegate returned {key.Length} bytes for key '{name}', but {sizeInBytes} were requested. " +
                "It must return exactly the requested number of bytes.");

        return key;
    }

    /// <inheritdoc/>
    public bool CanLookUp => _lookup is not null;

    /// <inheritdoc/>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null or empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sizeInBytes"/> is zero or negative.</exception>
    /// <exception cref="InvalidOperationException">This provider was built without a lookup delegate, or the delegate
    /// returned an array whose length is not <paramref name="sizeInBytes"/>.</exception>
    public bool TryGetKey(string name, int sizeInBytes, [NotNullWhen(true)] out byte[]? key)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sizeInBytes);
        if (_lookup is null)
            throw new InvalidOperationException(
                "This DelegateKeyProvider was constructed without a lookup delegate, so it cannot look up an existing key " +
                "(CanLookUp is false). Use the (resolve, destroy, lookup) constructor to offer it (Metatron ADR-0100).");

        // A null result is the delegate's signal for "no such key". The delegate is consumer code: its own exception
        // (vault unreachable) propagates unwrapped, so an unavailable store can never read as an absent key.
        var found = _lookup(name, sizeInBytes);
        if (found is null)
        {
            key = null;
            return false;
        }

        if (found.Length != sizeInBytes)
            throw new InvalidOperationException(
                $"The key-lookup delegate returned {found.Length} bytes for key '{name}', but {sizeInBytes} were requested. " +
                "It must return exactly the requested number of bytes, or null when the key is absent.");

        key = found;
        return true;
    }

    /// <inheritdoc/>
    public bool CanRevoke => _destroy is not null;

    /// <inheritdoc/>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null or empty.</exception>
    /// <exception cref="InvalidOperationException">
    /// This provider was constructed without a destroy delegate (<see cref="CanRevoke"/> is
    /// <see langword="false"/>): it cannot revoke. Construct it with the <c>(resolve, destroy)</c> overload.
    /// </exception>
    public void RevokeKey(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (_destroy is null)
            throw new InvalidOperationException(
                "This DelegateKeyProvider was constructed without a destroy delegate, so it cannot revoke (CanRevoke is false). " +
                "Use the (resolve, destroy) constructor overload to enable propagating crypto-erasure (Metatron ADR-0061).");

        // The destroy delegate is consumer code; if it throws (vault unreachable, permission denied) we let
        // that propagate unwrapped — the consumer's own exception is the most actionable, and a failed revoke
        // must surface (fail closed), never be swallowed. Idempotence on an already-absent key is the
        // delegate's responsibility (the same division of labor as the resolve delegate, ADR-0031).
        _destroy(name);
    }
}
