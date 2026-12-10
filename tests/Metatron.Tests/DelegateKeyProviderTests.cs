using System.Security.Cryptography;
using CsCheck;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// <see cref="DelegateKeyProvider"/> (ADR-0031): it validates its inputs and the delegate's output, passes
/// <c>(name, sizeInBytes)</c> through verbatim, and serves as a working key source for a real encrypted store.
/// The cross-implementation key contract (mint-once / isolated / sized / durable) is asserted for it in
/// <see cref="KeyProviderContractTests"/>, where it wraps a file-backed provider.
/// </summary>
public sealed class DelegateKeyProviderTests
{
    private static readonly DateTimeOffset Origin = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Rejects_a_null_delegate()
    {
        var act = () => new DelegateKeyProvider(null!);
        act.Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("resolve");
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void Rejects_a_null_or_empty_name(string? name)
    {
        var provider = new DelegateKeyProvider((_, size) => new byte[size]);
        var act = () => provider.GetOrCreateKey(name!);
        act.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("name");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Rejects_a_nonpositive_size(int size)
    {
        // The size guard throws before the delegate is ever invoked, so its body is irrelevant.
        var provider = new DelegateKeyProvider((_, _) => []);
        var act = () => provider.GetOrCreateKey("k", size);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Fails_loud_when_the_delegate_returns_null()
    {
        var provider = new DelegateKeyProvider((_, _) => null!);
        var act = () => provider.GetOrCreateKey("k");
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*returned null for key 'k'*32 bytes*");
    }

    [Fact]
    public void Fails_loud_when_the_delegate_returns_the_wrong_size()
    {
        var provider = new DelegateKeyProvider((_, _) => new byte[8]); // asked for 32, hands back 8
        var act = () => provider.GetOrCreateKey("k");
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*returned 8 bytes for key 'k'*32 were requested*");
    }

    [Fact]
    public void Passes_the_name_and_size_through_and_returns_the_delegate_bytes()
    {
        string? seenName = null;
        var seenSize = 0;
        var bytes = RandomNumberGenerator.GetBytes(16);
        var provider = new DelegateKeyProvider((name, size) =>
        {
            seenName = name;
            seenSize = size;
            return bytes;
        });

        var result = provider.GetOrCreateKey("chain", 16);

        seenName.Should().Be("chain");
        seenSize.Should().Be(16);
        result.Should().BeSameAs(bytes, "the provider returns the delegate's array as-is (no extra copy of the secret)");
    }

    [Fact]
    public void Defaults_the_requested_size_to_32_bytes()
    {
        var seenSize = 0;
        var provider = new DelegateKeyProvider((_, size) => { seenSize = size; return new byte[size]; });
        provider.GetOrCreateKey("k");
        seenSize.Should().Be(32);
    }

    [Fact]
    public void Backs_an_encrypted_store_end_to_end()
    {
        // A deterministic in-memory key source (a dict) — exactly how a consumer wraps Key Vault or an injected
        // env secret behind a Func<string,int,byte[]>. Determinism per name is the caller's job, so the dict
        // caches the first-minted key and returns it forever (a fresh random per call would brick decryption).
        // The store is written, closed, and reopened by a NEW provider over the same vault: the payloads decrypt and
        // the chain verifies only if the keys the delegate served are the ones the store used. A second reopen over
        // an empty vault must fail to decrypt, so the payload key really came from the delegate.
        var vault = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var db = new TempDbPath();
        string[] payloads = ["""{"n":1}""", """{"n":2}"""];

        using (var writer = OpenEncryptedStore(db.DbFile, new DelegateKeyProvider(VaultResolver(vault))))
        {
            foreach (var payload in payloads)
                writer.Append(new EventData { StreamId = "s", Kind = "k.v1", Payload = payload, SchemaVersion = 1 });
        }

        using (var reader = OpenEncryptedStore(db.DbFile, new DelegateKeyProvider(VaultResolver(vault))))
        {
            reader.VerifyIntegrity().IsValid.Should()
                .BeTrue("DelegateKeyProvider must supply a working tamper-evident chain key and payload key");
            reader.ReadFrom(0).Select(e => e.Payload).Should().Equal(payloads, "the payloads decrypt with the delegate's key");
        }

        using var stranger = OpenEncryptedStore(
            db.DbFile, new DelegateKeyProvider(VaultResolver(new Dictionary<string, byte[]>(StringComparer.Ordinal))));
        stranger.Invoking(s => s.ReadFrom(0)).Should().Throw<CryptographicException>(
            "payloads encrypted under the delegate's key cannot be read with another key");
    }

    // A resolver over a dictionary vault that mints a key per name on first use and returns it forever after.
    private static Func<string, int, byte[]> VaultResolver(Dictionary<string, byte[]> vault) => (name, size) =>
    {
        if (!vault.TryGetValue(name, out var key))
        {
            key = RandomNumberGenerator.GetBytes(size);
            vault[name] = key;
        }

        return key;
    };

    private static SqliteEventStore OpenEncryptedStore(string dbFile, IKeyProvider keys) => new(
        new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbFile, Password = "delegate-key-pw", Pooling = false }),
        new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: keys, payloadKeyProvider: keys);

    [Fact]
    public void Is_not_revocable_without_a_destroy_delegate()
    {
        // The single-argument constructor (the ADR-0031 shape) is unchanged: such a provider IS an
        // IRevocableKeyProvider by type, but reports CanRevoke == false and refuses to revoke (ADR-0061).
        var provider = new DelegateKeyProvider((_, size) => new byte[size]);
        provider.CanRevoke.Should().BeFalse();

        var revoke = () => provider.RevokeKey("k");
        revoke.Should().Throw<InvalidOperationException>().WithMessage("*without a destroy delegate*CanRevoke is false*");
    }

    [Fact]
    public void Is_revocable_with_a_destroy_delegate_and_invokes_it_with_the_key_name()
    {
        string? destroyed = null;
        var provider = new DelegateKeyProvider((_, size) => new byte[size], name => destroyed = name);

        provider.CanRevoke.Should().BeTrue();
        provider.RevokeKey("metatron-scope-kek:pii");
        destroyed.Should().Be("metatron-scope-kek:pii", "RevokeKey forwards the key name to the destroy delegate verbatim");
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void RevokeKey_rejects_a_null_or_empty_name(string? name)
    {
        var provider = new DelegateKeyProvider((_, size) => new byte[size], _ => { });
        var act = () => provider.RevokeKey(name!);
        act.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("name");
    }

    [Fact]
    public void RevokeKey_propagates_the_destroy_delegates_exception_unwrapped()
    {
        // Fail closed: a destroy that genuinely fails (vault unreachable) must surface the consumer's own
        // exception unwrapped — the most actionable message — never be swallowed or reinterpreted (ADR-0031/0061).
        var boom = new InvalidOperationException("KMS unreachable");
        var provider = new DelegateKeyProvider((_, size) => new byte[size], _ => throw boom);
        var act = () => provider.RevokeKey("k");
        act.Should().Throw<InvalidOperationException>().Which.Should().BeSameAs(boom);
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Property_any_wrong_size_return_fails_loud()
    {
        // Invariant: for ANY requested size, a delegate that returns a DIFFERENT number of bytes always throws
        // InvalidOperationException — the length guard holds across every mismatch, not just the one example
        // above (kills an off-by-one or a wrong-operator mutation of the `!=` check).
        var gen =
            from requested in Gen.Int[1, 256]
            from actual in Gen.Int[0, 256]
            where actual != requested
            select (requested, actual);

        gen.Sample(t =>
        {
            var (requested, actual) = t;
            var provider = new DelegateKeyProvider((_, _) => new byte[actual]);
            try
            {
                provider.GetOrCreateKey("k", requested);
                return false; // a wrong-sized key must never be accepted
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        });
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Property_exact_size_returns_the_delegate_bytes_verbatim()
    {
        // Invariant: for any non-empty name and positive size, a delegate returning exactly `size` bytes has
        // those exact bytes returned, and the delegate is invoked with the requested name and size unchanged.
        var gen =
            from name in Gen.String
            from size in Gen.Int[1, 256]
            where name.Length > 0
            select (name, size);

        gen.Sample(t =>
        {
            var (name, size) = t;
            var bytes = new byte[size];
            string? seenName = null;
            var seenSize = -1;
            var provider = new DelegateKeyProvider((n, s) => { seenName = n; seenSize = s; return bytes; });

            var result = provider.GetOrCreateKey(name, size);
            return string.Equals(seenName, name, StringComparison.Ordinal) && seenSize == size && ReferenceEquals(result, bytes);
        });
    }
}
