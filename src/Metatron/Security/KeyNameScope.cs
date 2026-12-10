using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Metatron.Security;

/// <summary>
/// The frozen, collision-proof mapping from a caller-supplied <c>scope</c> plus a logical key
/// <c>name</c> to a single namespaced key name (Metatron ADR-0076). This is the mechanism behind
/// project isolation: a consumer that wraps an <see cref="IKeyProvider"/> in a scope (e.g.
/// <c>Metatron.Sqlite.ScopedKeyProvider</c>) routes every name through <see cref="Resolve(string, string)"/>
/// first, so two scopes land on two disjoint sets of OS-keystore entries and one scope's keys are
/// unreachable from another — closing the cross-project key-name overlap that lets one project read
/// another's keys on a shared keystore.
/// </summary>
/// <remarks>
/// <para>
/// <b>The (scope, name) → name mapping is frozen forever.</b> A store whose keys were minted under a
/// scope can only be reopened if the same inputs resolve to the same keystore name on every process,
/// OS, and architecture — so the encoding is byte-stable by construction and pinned by a known-answer
/// golden test. A drift here would brick every scoped store, exactly as a chain-encoding drift would
/// brick every chain (<see cref="ChainHash"/>), so it gets the same golden treatment. The output
/// shape is <c>"mtks1-"</c> followed by 64 lowercase hex characters (the SHA-256 digest), a 70-char
/// string drawn only from <c>[a-z0-9-]</c>.
/// </para>
/// <para>
/// <b>Collision-proof.</b> The digest is taken over a leading domain-separation tag plus the scope
/// and the name, each written as a 4-byte big-endian length prefix followed by its UTF-8 bytes — the
/// same length-framing discipline as <see cref="ChainHash"/>. Length prefixes make adjacent fields
/// un-re-splittable, so scope <c>"a"</c> + name <c>"b-c"</c> can never collide with scope <c>"a-b"</c>
/// + name <c>"c"</c>: the <c>'-'</c> lives inside a length-framed field and is never a delimiter.
/// </para>
/// <para>
/// <b>Valid keystore identifier on every platform.</b> The hex output side-steps every platform
/// constraint at once: it is a valid Windows filename (the DPAPI provider stores a key as
/// <c>&lt;name&gt;.key</c> and rejects <c>Path.GetInvalidFileNameChars()</c> — the scope-KEK name
/// <c>"metatron-scope-kek:&lt;stream&gt;"</c> contains a <c>':'</c>, which is illegal in a Windows
/// filename yet is consumed harmlessly into the digest here), a valid macOS Keychain
/// <c>kSecAttrAccount</c>, and a valid Linux Secret Service attribute value — all within their length
/// limits. Lowercase-only output also avoids the case-folding collision a readable scheme would risk
/// on a case-insensitive filesystem (<c>"Chain"</c> vs <c>"chain"</c>).
/// </para>
/// <para>
/// <b>The scope must be ASCII; the name is byte-exact (Metatron ADR-0081, superseding ADR-0076's scope
/// normalization).</b> A scope decides which key protects a project, so it has to resolve byte-identically on
/// every OS, architecture, and build. A non-ASCII scope would need Unicode NFC normalization to stay stable
/// across encodings (macOS returns decomposed bytes, Windows/Linux composed), but that normalization needs ICU —
/// which trimmed / Native-AOT builds drop, so <c>string.Normalize</c> silently no-ops there and the same scope
/// would resolve to a different key and lock the store. ASCII scopes are already canonical (NFC is a no-op on
/// ASCII) and byte-stable everywhere, ICU or not — so the scope is required to be ASCII and a non-ASCII scope is
/// rejected loudly (<see cref="ArgumentException"/>) rather than risk a silent cross-build key divergence. The
/// ASCII encoding is byte-identical to the pre-ADR-0081 output (normalizing an ASCII scope changed nothing), so
/// <c>v1</c> and the golden are unchanged. The name is still byte-exact — never normalized, never ASCII-constrained
/// — since it carries no cross-encoding hazard the caller does not control.
/// </para>
/// <para>
/// Pure and deterministic (no time, I/O, or randomness), so it is golden-testable and safe in the
/// core. It never sees or touches key material — only the key name — so there is nothing secret to
/// zero here.
/// </para>
/// </remarks>
public static class KeyNameScope
{
    // The domain-separation tag binds this digest to the key-name-scoping protocol and its version, so a
    // scoped name can never coincide with another Metatron hash preimage (ChainHash uses "metatron:head\0"
    // for the same reason). The trailing NUL keeps the tag unambiguous. The "v1" is the versioning seam: a
    // future scheme gets a new tag and a new output prefix so the two can never be confused.
    private const string DomainTag = "metatron:keyscope:v1\0";

    // The output prefix (outside the digest) guarantees a resolved name can never equal an unscoped name a
    // store passes straight through ("metatron-chain", "metatron-payload-master", "metatron-scope-kek:..."),
    // and makes a scoped entry self-describing in a keystore dump. "mtks1" = Metatron key-scope, scheme 1.
    private const string SchemePrefix = "mtks1-";

    /// <summary>
    /// Resolves the frozen scoped key name for <paramref name="scope"/> and <paramref name="name"/>:
    /// <c>"mtks1-"</c> followed by the lowercase-hex SHA-256 digest of a length-framed, domain-tagged
    /// encoding of the ASCII scope and the byte-exact name. Deterministic and identical across
    /// processes, OSes, and architectures for the same inputs (see the type remarks for the frozen
    /// layout and the collision/validity guarantees).
    /// </summary>
    /// <param name="scope">
    /// The non-empty, non-whitespace caller-supplied scope (an arbitrary string — Metatron attaches no
    /// meaning to it; a consumer chooses e.g. a project identity). Must be ASCII; it is framed byte-exact.
    /// </param>
    /// <param name="name">The non-empty logical key name to namespace under <paramref name="scope"/>.</param>
    /// <returns>The scoped key name — a 70-character string matching <c>^mtks1-[0-9a-f]{64}$</c>.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="scope"/> is null, empty, or all-whitespace (a blank scope is a footgun, refused
    /// loudly rather than silently producing an identity mapping) or contains a non-ASCII character, or
    /// <paramref name="name"/> is null or empty.
    /// </exception>
    public static string Resolve(string scope, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentException.ThrowIfNullOrEmpty(name);

        // The scope must be ASCII; see the type remarks (ADR-0081).
        if (!Ascii.IsValid(scope))
            throw new ArgumentException(
                "A Metatron key scope must be ASCII. The scope decides which key protects a project, so it must " +
                "resolve to the same key on every OS and build, including trimmed / Native-AOT builds that ship " +
                "without ICU, where Unicode normalization silently no-ops and a non-ASCII scope would resolve to " +
                "a different key and lock the store. Use an ASCII scope (e.g. an ASCII project identifier); if you " +
                "genuinely need a non-ASCII identity, encode it to ASCII yourself (punycode, hex, base32url, ...) " +
                "before scoping.",
                nameof(scope));

        var digest = SHA256.HashData(Encode(scope, name));
        return string.Concat(SchemePrefix, Convert.ToHexStringLower(digest));
    }

    // Canonical key-name-scope layout (frozen — the known-answer golden pins these exact bytes; a drift
    // here would make every scoped store unopenable). Mirrors ChainHash's discipline: every field is a
    // 4-byte big-endian length prefix followed by its UTF-8 bytes, so adjacent fields can never be
    // re-split into a colliding encoding ("a","b-c" != "a-b","c"). Field order:
    //   domain tag "metatron:keyscope:v1\0" (len + UTF-8)
    //   scope (ASCII, byte-exact)           (len + UTF-8)
    //   name (byte-exact)                   (len + UTF-8)
    private static byte[] Encode(string scope, string name)
    {
        using var buffer = new MemoryStream(64);
        WriteString(buffer, DomainTag);
        WriteString(buffer, scope);
        WriteString(buffer, name);
        return buffer.ToArray();
    }

    private static void WriteString(MemoryStream buffer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        buffer.Write(length);
        buffer.Write(bytes);
    }
}
