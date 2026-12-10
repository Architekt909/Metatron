using System.Security.Cryptography;
using System.Text;
using Metatron.Sqlite;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The re-wrap primitive a ledger re-key (Metatron ADR-0075) applies to every stream's data key, in isolation: the
/// wrapped key keeps its data-key value across a master rotation, from every wrap codec it can be read in, and the old
/// keys can no longer unwrap it.
/// </summary>
public sealed class RewrapDataKeyTests
{
    [Theory]
    [InlineData(1L)]   // legacy empty-AAD master-wrap
    [InlineData(2L)]   // scope-AAD master-wrap
    public void RewrapDataKey_preserves_the_data_key_value_across_a_master_rotation(long oldCodec)
    {
        var oldMaster = RandomNumberGenerator.GetBytes(PayloadCrypto.KeyLength);
        var newMaster = RandomNumberGenerator.GetBytes(PayloadCrypto.KeyLength);
        var dataKey = RandomNumberGenerator.GetBytes(PayloadCrypto.KeyLength);
        const string scope = "alpha";
        var aad = Encoding.UTF8.GetBytes(scope);

        var wrapped = oldCodec == 1
            ? PayloadCrypto.Encrypt(oldMaster, dataKey, default)   // codec 1 = empty AAD
            : PayloadCrypto.Encrypt(oldMaster, dataKey, aad);      // codec 2 = scope AAD

        var (blob, newWrapCodec) = SqliteEventStore.RewrapDataKey(scope, wrapped, oldCodec, oldMaster, oldProvider: null, newMaster, newRevocable: null);

        newWrapCodec.Should().Be(2, "a non-revocable new provider always re-wraps to scope-AAD master-wrap");
        PayloadCrypto.Decrypt(newMaster, blob, aad).Should().Equal(dataKey, "the re-wrapped key unwraps to the SAME data-key value under the new master");
        var underOldMaster = () => PayloadCrypto.Decrypt(oldMaster, blob, aad);
        underOldMaster.Should().Throw<CryptographicException>("the old master can no longer unwrap the re-wrapped key");
    }

    [Fact]
    public void RewrapDataKey_round_trips_a_kek_double_wrapped_key_across_revocable_providers()
    {
        var oldVault = new TestKeyVault("old-rev");
        var newVault = new TestKeyVault("new-rev");
        const string scope = "pii";
        // The per-scope KEK name is platform-conditional (ADR-0076): ':' is illegal in a Windows
        // filename, so on Windows the name is a filename-safe hash. Use the store's own helper rather than hardcode
        // it, so this white-box round-trip matches RewrapDataKey on every platform.
        var kekName = SqliteEventStore.ScopeKekName(scope);
        var dataKey = RandomNumberGenerator.GetBytes(PayloadCrypto.KeyLength);
        var aad = Encoding.UTF8.GetBytes(scope);

        // Hand-build a wrap_codec-3 input: outer per-scope KEK over the inner master-wrap, both scope-AAD (ADR-0061).
        var oldMaster = oldVault.Revocable().GetOrCreateKey(SqliteEventStore.PayloadMasterKeyName);
        var oldKek = oldVault.Revocable().GetOrCreateKey(kekName);
        var codec3 = PayloadCrypto.Encrypt(oldKek, PayloadCrypto.Encrypt(oldMaster, dataKey, aad), aad);

        var newMaster = newVault.Revocable().GetOrCreateKey(SqliteEventStore.PayloadMasterKeyName);
        var (blob, newWrapCodec) = SqliteEventStore.RewrapDataKey(
            scope, codec3, 3, oldMaster, oldVault.Revocable(), newMaster, (IRevocableKeyProvider)newVault.Revocable());

        newWrapCodec.Should().Be(3, "a revocable new provider re-wraps to KEK-then-master double-wrap");
        var newKek = newVault.Revocable().GetOrCreateKey(kekName);
        var inner = PayloadCrypto.Decrypt(newKek, blob, aad);
        PayloadCrypto.Decrypt(newMaster, inner, aad).Should().Equal(dataKey, "the double-unwrap under the new KEK + master yields the original data-key value");
    }
}
