using MetatronGameKit.Composition;

namespace MetatronGameKit.Tests;

/*
  The headless key store stands in for an OS keystore in the selfcheck and the tests, so it must keep the two
  promises a real one keeps: a key survives until it is revoked, and a revoked key is gone for good (a new request
  mints a different one). A shred is only a shred if the second promise holds.
*/
public sealed class HeadlessKeystoreTests
{
    [Fact]
    public void A_key_is_minted_once_and_returned_again_for_the_same_name()
    {
        var keys = HeadlessKeystore.Revocable();

        var first = keys.GetOrCreateKey("scope-a");

        keys.GetOrCreateKey("scope-a").Should().Equal(first);
        keys.GetOrCreateKey("scope-b").Should().NotEqual(first, "each name has its own key");
    }

    [Fact]
    public void A_revoked_key_is_replaced_by_an_unrelated_one_and_other_keys_are_untouched()
    {
        var keys = HeadlessKeystore.Revocable();
        var revoked = keys.GetOrCreateKey("scope-a");
        var kept = keys.GetOrCreateKey("scope-b");

        keys.CanRevoke.Should().BeTrue();
        keys.RevokeKey("scope-a");

        keys.GetOrCreateKey("scope-a").Should().NotEqual(revoked, "revocation destroys the key; it is never re-derived");
        keys.GetOrCreateKey("scope-b").Should().Equal(kept);
    }

    [Fact]
    public void Revoking_a_key_that_was_never_minted_is_harmless()
    {
        var keys = HeadlessKeystore.Revocable();

        var revoke = () => keys.RevokeKey("never-minted");

        revoke.Should().NotThrow("a destroy must be idempotent on an absent key");
    }
}
