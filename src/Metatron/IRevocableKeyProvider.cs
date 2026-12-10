namespace Metatron;

/// <summary>
/// An <see cref="IKeyProvider"/> that can also <b>destroy</b> key material, enabling <em>propagating</em>
/// crypto-erasure (Metatron ADR-0061): destroying an external key-encryption key renders every copy of the
/// data it wrapped — live database, WAL, replicas, backups, pre-erasure snapshots — cryptographically
/// unrecoverable, not just the in-database copy a local shred reaches. Pure core, no vendor dependency
/// (ADR-0001); a backing store advertises the capability at run time via <see cref="CanRevoke"/>, and the
/// store checks it before attempting propagation and fails loud when it is unavailable — never a silent
/// downgrade to a local-only shred (the key-provider "fail closed, never silently weaker" rule).
/// </summary>
/// <remarks>
/// <para>
/// The two obligations of <see cref="IKeyProvider"/> (see its remarks) are unchanged and are NOT relaxed by revoke:
/// determinism per name (the same name resolves to the same key for the life of the log) and fail-closed
/// (throw rather than substitute when a key is unavailable). Revocation is the deliberate, explicit exception
/// to determinism: a revoked key is gone, and a later <see cref="IKeyProvider.GetOrCreateKey"/> for that name
/// mints a fresh, unrelated key — which is exactly the point, the old key can never be produced again, so the
/// data it wrapped can never be decrypted again.
/// </para>
/// <para>
/// Which key is destroyed is the caller's (the store's) choice of name; the provider only destroys what it
/// is told to. The store uses this to revoke a per-scope key-encryption key, leaving the rest of its keys
/// untouched.
/// </para>
/// </remarks>
public interface IRevocableKeyProvider : IKeyProvider
{
    /// <summary>
    /// Whether this provider can actually revoke right now: the backing store supports destroy/disable AND
    /// this instance is configured to use it. Verified at run time, because a provider may implement this
    /// interface yet sit behind a deployment that cannot destroy keys — for example a
    /// <c>DelegateKeyProvider</c> constructed without a destroy delegate reports <see langword="false"/>. The
    /// propagating-erasure path checks this and fails loud when it is <see langword="false"/>, never silently
    /// downgrading to a local-only shred (Metatron ADR-0061 guardrail).
    /// </summary>
    bool CanRevoke { get; }

    /// <summary>
    /// Permanently destroys the key stored under <paramref name="name"/> — an OS keystore deletes the item or
    /// file; a KMS/vault disables or schedule-deletes it. Idempotent: revoking a key that is already absent
    /// returns normally (the post-condition "the key no longer exists" already holds), so an erasure retried
    /// after a partial failure converges rather than throwing "not found". A genuine backing-store failure
    /// (the store refused, or was unreachable) must surface so the caller can distinguish "revoked" from
    /// "could not revoke" and fail closed on the latter — never swallow it. The thrown type is
    /// implementation-specific: the OS-keystore providers translate native failures to a typed
    /// <see cref="System.Security.Cryptography.CryptographicException"/> (never a raw platform error), while
    /// <c>DelegateKeyProvider</c> lets the destroy delegate's own exception propagate unwrapped (the
    /// consumer's error is the most actionable, per ADR-0031).
    /// </summary>
    /// <param name="name">The key name to destroy, in the same name space as <see cref="IKeyProvider.GetOrCreateKey"/>.</param>
    void RevokeKey(string name);
}
