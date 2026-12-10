using System.Diagnostics.CodeAnalysis;
using Metatron.Security;

namespace Metatron.Sqlite;

/// <summary>
/// An <see cref="IKeyProvider"/> decorator that namespaces every key name by a caller-supplied scope
/// before delegating to an inner provider (Metatron ADR-0076), so stores under different scopes land on
/// disjoint OS-keystore entries and one scope's keys are unreachable from another. This is the
/// domain-agnostic mechanism for project isolation: the scope is an arbitrary string Metatron attaches
/// no meaning to; a consumer chooses the policy of what a scope is (a project identity).
/// </summary>
/// <remarks>
/// <para>
/// <b>Additive and opt-in.</b> A provider you do not wrap is byte-for-byte unchanged — this decorator
/// adds isolation only where a consumer deliberately constructs it. It never changes any existing
/// provider's default. The flip side is the headline footgun: wrapping the provider of a live,
/// previously-unscoped store makes that store unopenable, because its key names no longer resolve to the
/// keys they were minted under — which is correct fail-closed behavior, not a bug. A consumer migrating
/// an existing store under a scope must re-key it (ADR-0075) or start a fresh scoped store; it must never
/// silently swap a live ledger's provider for a scoped one and expect the old data back.
/// </para>
/// <para>
/// <b>The name scheme is frozen and collision-proof.</b> Every name flows through
/// <see cref="KeyNameScope.Resolve"/>, whose <c>(scope, name) → name</c> mapping is deterministic and
/// identical across processes, OSes, and architectures, length-framed so distinct inputs can never
/// collide, and shaped to be a valid keystore identifier on every supported platform. See that type
/// for the frozen layout and the known-answer golden that guards it.
/// </para>
/// <para>
/// <b>Full-surface forwarding, fail-loud.</b> The two name-bearing entry points —
/// <see cref="GetOrCreateKey"/>, <see cref="RevokeKey"/> and <see cref="TryGetKey"/> — all scope the name before
/// delegating; there is no path by which a name reaches the inner provider unscoped (a silent unscoped name is
/// exactly the cross-project leak this primitive closes). <see cref="CanRevoke"/> reflects the inner
/// provider's real capability, so the store's runtime revocation gate
/// (<c>provider as IRevocableKeyProvider is { CanRevoke: true }</c>) observes the truth through the
/// decorator. The two caller responsibilities of <see cref="IKeyProvider"/> are unchanged and ride on
/// the inner provider: determinism per name (the same name resolves to the same key for the life of
/// the log) and fail-closed (throw rather than substitute when a key is unavailable).
/// </para>
/// </remarks>
public sealed class ScopedKeyProvider : IRevocableKeyProvider, IKeyLookup
{
    private readonly IKeyProvider _inner;
    private readonly string _scope;

    /// <summary>
    /// Wraps <paramref name="inner"/> so every key name is namespaced under <paramref name="scope"/>
    /// before being resolved. The decorator is an <see cref="IRevocableKeyProvider"/> regardless of the
    /// inner provider's type; whether it can actually revoke is reported faithfully by
    /// <see cref="CanRevoke"/> (true only when the inner is a revocable provider that can revoke now).
    /// </summary>
    /// <param name="inner">The provider to delegate to after scoping the name. Must not be <see langword="null"/>.</param>
    /// <param name="scope">
    /// The non-empty, non-whitespace scope to namespace under (an arbitrary caller-supplied string).
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="inner"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="scope"/> is null, empty, or all-whitespace — refused loudly at construction rather
    /// than degrading to a silent identity decorator (the footgun an empty scope would be).
    /// </exception>
    public ScopedKeyProvider(IKeyProvider inner, string scope)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        _inner = inner;
        _scope = scope;
    }

    /// <inheritdoc/>
    /// <remarks>Resolves <paramref name="name"/> to its scoped form, then delegates to the inner provider;
    /// the inner provider's key bytes are returned as-is (no extra copy of the secret).</remarks>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null or empty.</exception>
    public byte[] GetOrCreateKey(string name, int sizeInBytes = KeyMaterial.DefaultKeyBytes)
    {
        // KeyNameScope.Resolve validates the name (non-empty) before it can reach the inner provider, and
        // the inner provider validates the size — we don't pre-empt either here, so the failure surfaces
        // from the single authoritative guard rather than a duplicated one with a divergent message.
        // RevokeKey (below) pre-validates instead: a revoke must reject a bad name before it ever reaches
        // the non-revocable-inner check, so a null name can never masquerade as "this provider cannot revoke".
        return _inner.GetOrCreateKey(KeyNameScope.Resolve(_scope, name), sizeInBytes);
    }

    /// <inheritdoc/>
    /// <remarks>True only when the inner provider is an <see cref="IKeyLookup"/> that can look up right now.</remarks>
    public bool CanLookUp => _inner is IKeyLookup { CanLookUp: true };

    /// <inheritdoc/>
    /// <remarks>Resolves <paramref name="name"/> through the same <see cref="KeyNameScope.Resolve"/> as
    /// <see cref="GetOrCreateKey"/> and then asks the inner provider, so a lookup can only ever find this scope's key.
    /// The inner provider's array is returned as-is.</remarks>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null or empty.</exception>
    /// <exception cref="InvalidOperationException">The inner provider cannot look up a key.</exception>
    public bool TryGetKey(string name, int sizeInBytes, [NotNullWhen(true)] out byte[]? key)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        if (_inner is not IKeyLookup { CanLookUp: true } lookup)
            throw new InvalidOperationException(
                "This ScopedKeyProvider wraps a key provider that cannot look up an existing key (CanLookUp is false). " +
                "Wrap a provider that implements IKeyLookup, or a DelegateKeyProvider with a lookup delegate (Metatron ADR-0100).");

        return lookup.TryGetKey(KeyNameScope.Resolve(_scope, name), sizeInBytes, out key);
    }

    /// <inheritdoc/>
    /// <remarks>True only when the inner provider is an <see cref="IRevocableKeyProvider"/> that can revoke
    /// right now — the decorator advertises no capability the inner lacks.</remarks>
    public bool CanRevoke => _inner is IRevocableKeyProvider revocable && revocable.CanRevoke;

    /// <inheritdoc/>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null or empty.</exception>
    /// <exception cref="InvalidOperationException">
    /// The inner provider is not an <see cref="IRevocableKeyProvider"/> at all, so there is no revoke to
    /// forward to. (When the inner IS revocable but reports <see cref="CanRevoke"/> false, the call is
    /// forwarded and the inner provider raises its own authoritative refusal — never overridden here.)
    /// </exception>
    public void RevokeKey(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        // Single-branch forward (the DelegateKeyProvider shape): refuse only when the inner is structurally
        // non-revocable. When the inner is an IRevocableKeyProvider that merely cannot revoke right now
        // (e.g. a destroy-less DelegateKeyProvider, CanRevoke == false), forward so its own precise,
        // ADR-0061-worded message surfaces — emitting our own message for the same state would be a
        // contract divergence (a different error depending on whether a ScopedKeyProvider is in the path).
        // Either way the name is scoped: revocation under one scope can never touch another scope's key.
        if (_inner is not IRevocableKeyProvider revocable)
            throw new InvalidOperationException(
                "This ScopedKeyProvider wraps a non-revocable key provider (the inner provider is not an " +
                "IRevocableKeyProvider), so it cannot revoke (CanRevoke is false). Wrap a revocable provider, " +
                "such as a DelegateKeyProvider with a destroy delegate over a KMS/vault or an OS-keystore " +
                "provider, to enable propagating crypto-erasure (Metatron ADR-0061).");

        revocable.RevokeKey(KeyNameScope.Resolve(_scope, name));
    }
}
