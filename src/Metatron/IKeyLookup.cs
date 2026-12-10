using System.Diagnostics.CodeAnalysis;

namespace Metatron;

/// <summary>
/// An <see cref="IKeyProvider"/> that can also report whether a key <b>already exists</b>, and return it, without ever
/// creating key material (Metatron ADR-0100). <see cref="IKeyProvider.GetOrCreateKey"/> mints on first use, so a reader
/// that opens another machine's or another user's log through it would quietly leave a junk key behind under that
/// log's name and break determinism for every later reader. This capability is the read-only way to ask.
/// </summary>
/// <remarks>
/// <para>
/// Pure core, no vendor dependency (ADR-0001). Like <see cref="IRevocableKeyProvider"/>, the capability is advertised
/// at run time through <see cref="CanLookUp"/>: a provider may implement this interface yet sit in front of something
/// that cannot answer the question (a <c>DelegateKeyProvider</c> built without a lookup delegate, or a decorator
/// wrapping a provider without this capability).
/// </para>
/// <para>
/// The two obligations of <see cref="IKeyProvider"/> hold unchanged: the same name returns the same key, and a keystore
/// that cannot answer fails closed. <b>Absent is not the same as unavailable.</b> <see cref="TryGetKey"/> returns
/// <see langword="false"/> only when the keystore positively reports that the key does not exist. A keystore that is
/// locked, unreachable or refuses the call throws, so a caller can never take "could not ask" for "does not exist".
/// </para>
/// <para>
/// <b>Buffer ownership</b> is the rule of <see cref="IKeyProvider"/>: the returned array may be the provider's own
/// cached buffer, shared with every other caller of the name. A caller that needs to zero or change key bytes copies
/// them first and works on its copy.
/// </para>
/// </remarks>
public interface IKeyLookup : IKeyProvider
{
    /// <summary>
    /// Whether this provider can answer <see cref="TryGetKey"/> right now. Verified at run time, because a decorator
    /// implements this interface whatever it wraps. A caller that must not mint checks this first and fails loud when
    /// it is <see langword="false"/>; it never falls back to <see cref="IKeyProvider.GetOrCreateKey"/>.
    /// </summary>
    bool CanLookUp { get; }

    /// <summary>
    /// Gets the key already stored under <paramref name="name"/> without creating, or modifying, anything.
    /// </summary>
    /// <param name="name">The key name, in the same name space as <see cref="IKeyProvider.GetOrCreateKey"/>.</param>
    /// <param name="sizeInBytes">The size the key must have. A stored key of another size is refused as corrupt;
    /// it is neither returned nor reported as absent.</param>
    /// <param name="key">The stored key on <see langword="true"/>; <see langword="null"/> on <see langword="false"/>.
    /// May be the provider's own cached buffer (see the remarks).</param>
    /// <returns><see langword="true"/> when the key exists; <see langword="false"/> when the keystore reports it does
    /// not. Nothing is created in either case: no key, no directory, no lock file.</returns>
    /// <exception cref="System.Security.Cryptography.CryptographicException">The shipped OS-keystore and key-file
    /// providers throw this when the keystore is locked or unreachable, when access to the key is denied or fails, and
    /// when the stored key is damaged or has the wrong size. A <c>DelegateKeyProvider</c> lets its delegate's own
    /// exception propagate unwrapped (ADR-0031).</exception>
    /// <exception cref="InvalidOperationException"><see cref="CanLookUp"/> is <see langword="false"/>.</exception>
    bool TryGetKey(string name, int sizeInBytes, [NotNullWhen(true)] out byte[]? key);
}
