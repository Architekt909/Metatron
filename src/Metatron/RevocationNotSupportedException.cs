using System.Diagnostics.CodeAnalysis;

namespace Metatron;

/// <summary>
/// Why a propagating crypto-erasure request (Metatron ADR-0061) could not be honored, so a consumer can
/// branch on the cause without string-matching the message.
/// </summary>
public enum RevocationUnavailableReason
{
    /// <summary>
    /// The configured payload key provider is not an <see cref="IRevocableKeyProvider"/>, or its
    /// <see cref="IRevocableKeyProvider.CanRevoke"/> is <see langword="false"/> — it cannot destroy key
    /// material, so erasure cannot be propagated to copies. Use the local-only shred instead, or reconfigure
    /// the store with a revocable provider.
    /// </summary>
    ProviderNotRevocable,

    /// <summary>
    /// The scope has no externally-escrowed key-encryption key — it was minted under a non-revocable provider,
    /// or predates revocable configuration — so there is no external key to revoke. Its in-database key can
    /// still be destroyed locally with the local-only shred.
    /// </summary>
    ScopeNotEscrowed,
}

/// <summary>
/// Thrown by the explicit propagating-erasure path (Metatron ADR-0061: <c>RevokeScopeKey</c>) when the request
/// cannot be honored — the provider cannot revoke, or the scope has no escrowed external key-encryption key.
/// Fails loud by design: an explicit propagating erasure is never silently downgraded to a local-only shred
/// (the key-provider "fail closed, never silently weaker" rule). A dedicated type so a consumer can catch it
/// precisely and choose to fall back to the local <c>ShredStreamKey</c> deliberately; catching the broader
/// <see cref="InvalidOperationException"/> would also swallow unrelated maintenance-precondition failures.
/// Derives from <see cref="InvalidOperationException"/> so it groups with the other guarded-maintenance throws.
/// </summary>
[SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
    Justification = "Deliberate: this exception must always carry the scope and the structured reason: a bare "
        + "instance would defeat the precise catch/deliberate-fallback it exists to enable.")]
public sealed class RevocationNotSupportedException : InvalidOperationException
{
    /// <summary>Creates the failure for <paramref name="scope"/> with the structured <paramref name="reason"/>.</summary>
    public RevocationNotSupportedException(string scope, RevocationUnavailableReason reason, string message)
        : base(message)
    {
        Scope = scope;
        Reason = reason;
    }

    /// <summary>The scope whose propagating erasure was refused.</summary>
    public string Scope { get; }

    /// <summary>Why the request could not be honored (provider not revocable, or scope not escrowed).</summary>
    public RevocationUnavailableReason Reason { get; }
}
