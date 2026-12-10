using CsCheck;
using Metatron.Security;

namespace Metatron.Tests;

/// <summary>
/// The frozen project-isolation key-name mapping (Metatron ADR-0076, scope constrained to ASCII by ADR-0081).
/// The known-answer constants below are GOLDEN: they pin the exact (scope, name) → name encoding, so ANY drift —
/// domain tag, length prefixes, field order, digest choice, or output prefix — fails here before it can silently
/// make every scoped Book unopenable. The scope must be ASCII (so it resolves to the same key on every OS and
/// build, ICU or not); the name stays byte-exact. Non-ASCII test inputs use explicit <c>\u</c> escapes so the
/// exact bytes are unambiguous in source.
/// </summary>
public sealed class KeyNameScopeTests
{
    // Composed (NFC) and decomposed (NFD) spellings of "café" — same logical text, different bytes. Used only as
    // NAMES here (the name is byte-exact); a non-ASCII SCOPE is rejected outright (ADR-0081).
    private const string CafeNfc = "caf\u00e9";   // composed: one code point (U+00E9)
    private const string CafeNfd = "cafe\u0301";  // decomposed: e + combining acute (U+0301)

    // ── Group A — golden known-answers (minted once from the implementation at 0.37.0 and FROZEN) ──

    [Fact]
    public void Resolve_pins_the_canonical_mapping_forever()
    {
        // A mismatch here means the encoding CHANGED, which breaks every existing scoped Book — that must never
        // happen silently. These ASCII-scope answers are byte-identical before and after ADR-0081 (normalizing an
        // ASCII scope was always a no-op). The ':' in the scope-KEK NAME is illegal in a Windows filename yet is
        // consumed harmlessly into the digest, which is exactly why the name is hashed rather than appended.
        KeyNameScope.Resolve("alpha", "metatron-chain")
            .Should().Be("mtks1-09b1bc9e9534c0d9e8d35a975ac3653af99297eb8089bf877f231338c423821c");
        KeyNameScope.Resolve("alpha", "metatron-payload-master")
            .Should().Be("mtks1-85a3014cb89d622581d41b4fac169288952bff717eaff7fa8c0f5b70474f4253");
        KeyNameScope.Resolve("alpha", "metatron-scope-kek:pii")
            .Should().Be("mtks1-38c8d7b3cd145659fe1b1d987b9c6a6a913a0c5b6e8e1c161e52252e31878cb3");
        KeyNameScope.Resolve("beta", "metatron-chain")
            .Should().Be("mtks1-a9eb2c41bd5bc99b16cf17424d3f24b7b2b81642293af2c54d3cebbbb953b6e8");
    }

    [Fact]
    public void Resolve_output_is_a_fixed_length_filename_safe_string()
    {
        // "mtks1-" + 64 lowercase hex = 70 chars drawn only from [a-z0-9-]: a valid Windows filename, a valid
        // macOS Keychain account, and a valid Linux Secret Service attribute, well within every length limit.
        var resolved = KeyNameScope.Resolve("any-scope", "metatron-chain");
        resolved.Should().MatchRegex("^mtks1-[0-9a-f]{64}$").And.HaveLength(70);
        resolved.IndexOfAny(Path.GetInvalidFileNameChars()).Should().BeLessThan(0, "the scoped name must be a valid filename");
    }

    [Fact]
    public void Resolve_collision_family_is_pinned()
    {
        // Length-prefixing each field makes the '-' a non-delimiter: scope "a"+name "b-c" can never collide
        // with scope "a-b"+name "c", nor scope "ab"+name "c" with scope "a"+name "bc" (ADR-0017 discipline).
        KeyNameScope.Resolve("a", "b-c").Should().NotBe(KeyNameScope.Resolve("a-b", "c"),
            "(\"a\",\"b-c\") and (\"a-b\",\"c\") must never collide");
        KeyNameScope.Resolve("ab", "c").Should().NotBe(KeyNameScope.Resolve("a", "bc"),
            "(\"ab\",\"c\") and (\"a\",\"bc\") must never collide");
    }

    [Fact]
    public void Resolve_binds_the_scope_and_name_in_order()
    {
        // Swapping the scope and the name must change the result — kills a field-swap mutation cheaply.
        KeyNameScope.Resolve("a", "b").Should().NotBe(KeyNameScope.Resolve("b", "a"));
    }

    [Fact]
    public void Resolve_is_domain_separated_from_unscoped_names()
    {
        // A scoped name can never equal an UNSCOPED name a store passes straight through, so a scoped and an
        // unscoped provider over the same backing store never share a keystore entry.
        foreach (var unscoped in new[] { "metatron-chain", "metatron-payload-master", "metatron-scope-kek:pii" })
        {
            var resolved = KeyNameScope.Resolve("alpha", unscoped);
            resolved.Should().StartWith("mtks1-").And.NotBe(unscoped);
        }
    }

    // ── Group B — ADR-0081: the scope is ASCII; the name is byte-exact ──

    // The whole refusal, word for word. It is the only documentation a consumer sees at the moment it matters, so
    // it must carry the whole remedy: why an ASCII scope is required, what goes wrong otherwise, and how to fix it.
    private const string NonAsciiScopeRefusal =
        "A Metatron key scope must be ASCII. The scope decides which key protects a project, so it must resolve to the "
        + "same key on every OS and build, including trimmed / Native-AOT builds that ship without ICU, where Unicode "
        + "normalization silently no-ops and a non-ASCII scope would resolve to a different key and lock the store. Use "
        + "an ASCII scope (e.g. an ASCII project identifier); if you genuinely need a non-ASCII identity, encode it to "
        + "ASCII yourself (punycode, hex, base32url, ...) before scoping. (Parameter 'scope')";

    [Theory]
    [InlineData(CafeNfc)]
    [InlineData(CafeNfd)]
    [InlineData("pröj")]
    [InlineData("中文")]
    public void A_non_ascii_scope_is_refused_with_the_full_explanation_and_remedy(string nonAscii)
    {
        // The scope must be ASCII (ADR-0081) so it resolves to the SAME key on every OS and build — a
        // trimmed / Native-AOT build without ICU cannot normalize, so a non-ASCII scope would silently mint a
        // divergent key and lock the store. Rejected LOUDLY rather than silently mis-keyed.
        var act = () => KeyNameScope.Resolve(nonAscii, "metatron-chain");

        var refusal = act.Should().Throw<ArgumentException>().Which;
        refusal.Message.Should().Be(NonAsciiScopeRefusal);
        refusal.ParamName.Should().Be("scope");
    }

    [Fact]
    public void The_name_is_byte_exact_and_not_ascii_constrained()
    {
        // The name carries no cross-encoding hazard the caller does not control, so it is NOT normalized and NOT
        // ASCII-restricted: a non-ASCII name is accepted, and a composed (NFC) vs decomposed (NFD) spelling stay
        // DISTINCT — byte-exact, never merged.
        KeyNameScope.Resolve("s", CafeNfc).Should().MatchRegex("^mtks1-[0-9a-f]{64}$");
        KeyNameScope.Resolve("s", CafeNfc).Should().NotBe(KeyNameScope.Resolve("s", CafeNfd),
            "the name is byte-exact — a composed and a decomposed spelling are distinct logical keys");
    }

    [Fact]
    public void Resolve_frames_a_non_ascii_name_by_its_utf8_byte_count()
    {
        // Known answers for a non-ASCII name, minted once from the implementation and cross-checked against an
        // independent re-implementation of the layout. Each length prefix is the UTF-8 BYTE count, which equals the
        // character count only for ASCII: the ASCII goldens above cannot tell the two apart, and framing by the
        // character count would silently re-key every Book whose key name is non-ASCII.
        KeyNameScope.Resolve("alpha", CafeNfc)
            .Should().Be("mtks1-84df7d599886445fb91b29aad39b50c073195269f1c04ebd9f301aa644110385");
        KeyNameScope.Resolve("alpha", CafeNfd)
            .Should().Be("mtks1-181c72e0bd34f7ebb9afecdbbbbfc0b453159354fb909dc842fa047eb6d4ae29");
    }

    // ── Group C — property tests (CsCheck) ──

    [Trait("Category", "Property")]
    [Fact]
    public void Property_resolve_is_deterministic()
    {
        // Invariant: the same (scope, name) always resolves to the same name — the foundation of "a scoped
        // Book reopens" (kills any non-deterministic / per-process-state mutant).
        var gen =
            from scope in AsciiScope
            from name in AnyName
            select (scope, name);

        gen.Sample(t => KeyNameScope.Resolve(t.scope, t.name) == KeyNameScope.Resolve(t.scope, t.name));
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Property_distinct_inputs_map_to_distinct_outputs()
    {
        // Injective (metamorphic): two inputs resolve equal IFF their identity is equal. With an ASCII scope
        // (no normalization) and a byte-exact name, identity is ordinal equality of both fields — nothing
        // collapses, everything else stays distinct.
        var gen =
            from s1 in AsciiScope
            from n1 in AnyName
            from s2 in AsciiScope
            from n2 in AnyName
            select (s1, n1, s2, n2);

        gen.Sample(t =>
        {
            var sameIdentity =
                string.Equals(t.s1, t.s2, StringComparison.Ordinal) && string.Equals(t.n1, t.n2, StringComparison.Ordinal);
            var sameOutput = KeyNameScope.Resolve(t.s1, t.n1) == KeyNameScope.Resolve(t.s2, t.n2);
            return sameIdentity == sameOutput;
        });
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Property_output_is_always_a_valid_keystore_identifier_even_for_adversarial_inputs()
    {
        // Any ASCII scope / any name — including ones full of characters illegal in a Windows filename
        // (`: / \ < > | ? * "` and a space) — launders to a clean, fixed-length [a-z0-9-] identifier. This is the
        // property that lets the scope-KEK name (with its ':') and an arbitrary scope reach every keystore.
        var gen =
            from s in AsciiScope
            from n in AnyName
            select (s, n);

        gen.Sample(t =>
        {
            var scope = "x" + t.s + ":/\\<>|?*\" ";   // still ASCII: the special chars are all ASCII
            var name = "y" + t.n + ":/\\<>|?*\" ";
            var r = KeyNameScope.Resolve(scope, name);
            return r.Length == 70
                && r.StartsWith("mtks1-", StringComparison.Ordinal)
                && r.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
        });
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Property_scope_and_name_each_bind_the_output()
    {
        // Changing only the scope, or only the name, changes the output — so neither field is ignored.
        var gen =
            from scope in AsciiScope
            from name in AnyName
            from otherName in AnyName
            where !string.Equals(name, otherName, StringComparison.Ordinal)
            select (scope, name, otherName);

        gen.Sample(t =>
        {
            var varyName = KeyNameScope.Resolve(t.scope, t.name) != KeyNameScope.Resolve(t.scope, t.otherName);
            var varyScope = KeyNameScope.Resolve(t.scope, t.name) != KeyNameScope.Resolve(t.scope + "Z", t.name);
            return varyName && varyScope;
        });
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Property_nesting_is_deterministic_and_non_commutative()
    {
        // Composing two scopes is well-defined (deterministic) and order-sensitive: Resolve(a, Resolve(b, n))
        // differs from Resolve(b, Resolve(a, n)) for distinct a, b. The inner result ("mtks1-…") is ASCII, so it
        // is a valid outer scope. Nesting is rarely intended but never silent.
        var gen =
            from a in AsciiScope
            from b in AsciiScope
            from name in AnyName
            where !string.Equals(a, b, StringComparison.Ordinal)
            select (a, b, name);

        gen.Sample(t =>
        {
            var ab = KeyNameScope.Resolve(t.a, KeyNameScope.Resolve(t.b, t.name));
            var abAgain = KeyNameScope.Resolve(t.a, KeyNameScope.Resolve(t.b, t.name));
            var ba = KeyNameScope.Resolve(t.b, KeyNameScope.Resolve(t.a, t.name));
            return ab == abAgain && ab != ba;
        });
    }

    // ── Group D — guards ──

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t")]
    public void Resolve_rejects_a_blank_scope(string? scope)
    {
        // A blank scope is a footgun (it would silently produce a single shared namespace), refused loudly.
        var act = () => KeyNameScope.Resolve(scope!, "metatron-chain");
        act.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("scope");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Resolve_rejects_a_null_or_empty_name(string? name)
    {
        var act = () => KeyNameScope.Resolve("alpha", name!);
        act.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("name");
    }

    [Fact]
    public void Resolve_rejects_a_non_ascii_or_malformed_unicode_scope()
    {
        // A lone surrogate is not valid Unicode and is non-ASCII — the ASCII guard (ADR-0081) rejects it, exactly
        // as it rejects any non-ASCII scope. Failing loud is correct — never a silent fallback that could merge or
        // mis-key a scope.
        var act = () => KeyNameScope.Resolve("\uD800", "metatron-chain");
        act.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("scope");
    }

    [Fact]
    public void Resolve_accepts_a_whitespace_only_name()
    {
        // Deliberate asymmetry with the scope guard, pinned here: the NAME is byte-exact (never normalized or
        // trimmed), so a whitespace-only name is a valid, distinct logical key. The SCOPE, by contrast, rejects
        // whitespace because a blank scope would be a silent no-isolation footgun (Resolve_rejects_a_blank_scope).
        KeyNameScope.Resolve("alpha", " ").Should().MatchRegex("^mtks1-[0-9a-f]{64}$");
        KeyNameScope.Resolve("alpha", " ").Should().NotBe(KeyNameScope.Resolve("alpha", "\t"),
            "a whitespace name is byte-exact, so a space and a tab are distinct logical keys");
    }

    // Generators. SCOPES must be ASCII (ADR-0081): letters/digits + the collision-critical '-'. NAMES are
    // byte-exact and may be non-ASCII, so their alphabet adds U+00E9. Length 1..8, no whitespace or surrogates,
    // so every token is a valid non-blank scope / non-empty name. Built from Gen.Int + .Array.
    private static readonly char[] AsciiAlphabet = "abcAB01-".ToCharArray();
    private static readonly char[] NameAlphabet = "abcAB01-é".ToCharArray();

    private static readonly Gen<string> AsciiScope =
        from indices in Gen.Int[0, AsciiAlphabet.Length - 1].Array[1, 8]
        select new string(indices.Select(i => AsciiAlphabet[i]).ToArray());

    private static readonly Gen<string> AnyName =
        from indices in Gen.Int[0, NameAlphabet.Length - 1].Array[1, 8]
        select new string(indices.Select(i => NameAlphabet[i]).ToArray());
}
