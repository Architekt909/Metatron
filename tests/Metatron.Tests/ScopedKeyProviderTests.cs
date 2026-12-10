using System.Security.Cryptography;
using CsCheck;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// <see cref="ScopedKeyProvider"/> (Metatron ADR-0076): it namespaces every key name under a scope before
/// delegating, forwards the full <see cref="IRevocableKeyProvider"/> surface, reflects the inner provider's
/// revoke capability honestly, and fails loud rather than ever letting a name reach the inner unscoped. The
/// end-to-end project-isolation behavior over a real encrypted store is asserted in
/// <see cref="ProjectIsolationTests"/>.
/// </summary>
public sealed class ScopedKeyProviderTests
{
    [Fact]
    public void Rejects_a_null_inner_provider()
    {
        var act = () => new ScopedKeyProvider(null!, "alpha");
        act.Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("inner");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t")]
    public void Rejects_a_blank_scope_at_construction(string? scope)
    {
        // A blank scope would degrade to a silent identity decorator (no isolation) — refused loudly instead.
        var act = () => new ScopedKeyProvider(new RecordingKeyProvider(), scope!);
        act.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("scope");
    }

    [Fact]
    public void TryGetKey_resolves_exactly_the_name_creation_used()
    {
        // ADR-0100, case C2: a lookup scopes the name the way creation does, so it finds this project's key and only that,
        // including the ':'-bearing per-scope KEK name a file provider stores under a hashed file name.
        var vault = new LookupVault();
        var alpha = new ScopedKeyProvider(vault.Provider(), "alpha");
        var beta = new ScopedKeyProvider(vault.Provider(), "beta");
        var created = alpha.GetOrCreateKey("metatron-chain", 32);

        alpha.TryGetKey("metatron-chain", 32, out var found).Should().BeTrue();
        found.Should().Equal(created);
        beta.TryGetKey("metatron-chain", 32, out var other).Should().BeFalse("another project's key is not reachable");
        other.Should().BeNull();

        using var dir = new TempDirectory("metatron-keys-");
        var file = new UnprotectedFileKeyProvider(dir.Path);
        var scoped = new ScopedKeyProvider(file, "alpha");
        var kek = scoped.GetOrCreateKey("metatron-scope-kek:pii", 32);
        scoped.TryGetKey("metatron-scope-kek:pii", 32, out var foundKek).Should().BeTrue();
        foundKek.Should().Equal(kek);
        new ScopedKeyProvider(file, "beta").TryGetKey("metatron-scope-kek:pii", 32, out _).Should().BeFalse();
    }

    [Fact]
    public void A_non_ascii_scope_is_accepted_at_construction_and_refused_at_the_first_key_use()
    {
        // The constructor checks only for a blank scope; the ASCII rule (ADR-0081) is enforced by KeyNameScope when the
        // first key name is resolved. Pinned here so a change to where the refusal happens is a visible decision.
        var inner = new RecordingKeyProvider();
        var scoped = new ScopedKeyProvider(inner, "pröj");

        var use = () => scoped.GetOrCreateKey("metatron-chain");

        use.Should().Throw<ArgumentException>().WithMessage("*must be ASCII*").Which.ParamName.Should().Be("scope");
        inner.LastName.Should().BeNull("the refused name never reached the inner provider");
    }

    [Fact]
    public void GetOrCreateKey_forwards_the_scoped_name_and_size_and_returns_the_inner_array()
    {
        var inner = new RecordingKeyProvider();
        var scoped = new ScopedKeyProvider(inner, "alpha");

        var key = scoped.GetOrCreateKey("metatron-chain", 32);

        inner.LastName.Should().Be(KeyNameScope.Resolve("alpha", "metatron-chain"),
            "the inner provider must receive the SCOPED name, never the raw one (a raw name is the cross-project leak)");
        inner.LastSize.Should().Be(32);
        key.Should().BeSameAs(inner.LastReturned, "the inner provider's array is returned as-is (no extra copy of the secret)");
    }

    [Fact]
    public void GetOrCreateKey_defaults_the_size_to_32()
    {
        var inner = new RecordingKeyProvider();
        new ScopedKeyProvider(inner, "alpha").GetOrCreateKey("k");
        inner.LastSize.Should().Be(32);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void GetOrCreateKey_rejects_a_null_or_empty_name(string? name)
    {
        var scoped = new ScopedKeyProvider(new RecordingKeyProvider(), "alpha");
        var act = () => scoped.GetOrCreateKey(name!);
        act.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("name");
    }

    [Fact]
    public void GetOrCreateKey_propagates_the_inner_exception_unwrapped()
    {
        // Fail closed: if the inner provider's GetOrCreateKey throws (e.g. an OS keystore is locked/unreachable,
        // which the real providers surface as CryptographicException), the decorator must let that exception
        // propagate UNWRAPPED — never swallow it or substitute a key. (DelegateKeyProvider runs its resolver
        // after validating the already-scoped name, so the sentinel reaches the call site verbatim.)
        var boom = new CryptographicException("keystore unreachable");
        var scoped = new ScopedKeyProvider(new DelegateKeyProvider((_, _) => throw boom), "alpha");

        var act = () => scoped.GetOrCreateKey("metatron-chain");
        act.Should().Throw<CryptographicException>().Which.Should().BeSameAs(boom);
    }

    [Fact]
    public void CanRevoke_reflects_the_inner_provider()
    {
        new ScopedKeyProvider(new RecordingRevocableKeyProvider(canRevoke: true), "s").CanRevoke
            .Should().BeTrue("a revocable inner that can revoke now makes the decorator revocable");
        new ScopedKeyProvider(new RecordingRevocableKeyProvider(canRevoke: false), "s").CanRevoke
            .Should().BeFalse("a revocable inner that cannot revoke now is reported honestly");
        new ScopedKeyProvider(new RecordingKeyProvider(), "s").CanRevoke
            .Should().BeFalse("a non-revocable inner makes the decorator non-revocable");
    }

    [Fact]
    public void RevokeKey_forwards_the_scoped_name()
    {
        var inner = new RecordingRevocableKeyProvider();
        new ScopedKeyProvider(inner, "alpha").RevokeKey("metatron-scope-kek:pii");

        inner.LastRevokedName.Should().Be(KeyNameScope.Resolve("alpha", "metatron-scope-kek:pii"),
            "revocation must target the SCOPED name");
    }

    [Fact]
    public void RevokeKey_under_one_scope_never_targets_another_scope()
    {
        var inner = new RecordingRevocableKeyProvider();
        new ScopedKeyProvider(inner, "A").RevokeKey("k");

        inner.LastRevokedName.Should()
            .Be(KeyNameScope.Resolve("A", "k"))
            .And.NotBe(KeyNameScope.Resolve("B", "k"), "a revoke under scope A can never destroy scope B's key");
    }

    [Fact]
    public void RevokeKey_on_a_structurally_non_revocable_inner_fails_loud()
    {
        var scoped = new ScopedKeyProvider(new RecordingKeyProvider(), "A");
        scoped.CanRevoke.Should().BeFalse();

        var act = () => scoped.RevokeKey("k");
        act.Should().Throw<InvalidOperationException>().WithMessage("*non-revocable*CanRevoke is false*");
    }

    [Fact]
    public void RevokeKey_on_a_revocable_but_disabled_inner_surfaces_the_inners_own_message()
    {
        // The contract: when the inner IS an IRevocableKeyProvider but cannot revoke right now (a
        // destroy-less DelegateKeyProvider), the decorator forwards so the inner's authoritative ADR-0061
        // message surfaces — it does NOT pre-empt with its own, which would be a contract divergence.
        var inner = new DelegateKeyProvider((_, size) => new byte[size]); // CanRevoke == false
        var scoped = new ScopedKeyProvider(inner, "A");
        scoped.CanRevoke.Should().BeFalse();

        var act = () => scoped.RevokeKey("k");
        act.Should().Throw<InvalidOperationException>().WithMessage("*without a destroy delegate*CanRevoke is false*");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void RevokeKey_rejects_a_null_or_empty_name(string? name)
    {
        var scoped = new ScopedKeyProvider(new RecordingRevocableKeyProvider(), "A");
        var act = () => scoped.RevokeKey(name!);
        act.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("name");
    }

    [Fact]
    public void RevokeKey_propagates_the_inner_exception_unwrapped()
    {
        // Fail closed: a destroy that genuinely fails must surface the inner provider's own exception
        // unwrapped (the most actionable message), never be swallowed or reinterpreted (ADR-0031/0061).
        var boom = new InvalidOperationException("KMS unreachable");
        var inner = new RecordingRevocableKeyProvider(canRevoke: true, revokeThrows: boom);
        var scoped = new ScopedKeyProvider(inner, "A");

        var act = () => scoped.RevokeKey("k");
        act.Should().Throw<InvalidOperationException>().Which.Should().BeSameAs(boom);
        inner.LastRevokedName.Should().Be(KeyNameScope.Resolve("A", "k"), "the name was scoped before the inner failed");
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Property_scoped_over_inner_equals_inner_over_a_pre_scoped_name()
    {
        // Cross-implementation contract: wrapping a provider in a scope is exactly equivalent to calling that
        // provider with the pre-resolved name. InMemoryKeyProvider derives a key deterministically per name,
        // so two instances agree — the decorator adds isolation and nothing else.
        var gen =
            // Scope must be ASCII (ADR-0081); the name may be non-ASCII (byte-exact).
            from scope in Gen.Int[0, AsciiAlphabet.Length - 1].Array[1, 8].Select(a => new string(a.Select(i => AsciiAlphabet[i]).ToArray()))
            from name in Gen.Int[0, Alphabet.Length - 1].Array[1, 8].Select(a => new string(a.Select(i => Alphabet[i]).ToArray()))
            select (scope, name);

        gen.Sample(t =>
        {
            var viaScope = new ScopedKeyProvider(new InMemoryKeyProvider(), t.scope).GetOrCreateKey(t.name);
            var direct = new InMemoryKeyProvider().GetOrCreateKey(KeyNameScope.Resolve(t.scope, t.name));
            return viaScope.SequenceEqual(direct);
        });
    }

    private static readonly char[] Alphabet = "abcAB01-é".ToCharArray();       // names may be non-ASCII (byte-exact)
    private static readonly char[] AsciiAlphabet = "abcAB01-".ToCharArray();   // scopes must be ASCII (ADR-0081)
}
