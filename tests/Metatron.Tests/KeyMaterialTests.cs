using System.Security.Cryptography;
using Metatron.Sqlite;

namespace Metatron.Tests;

/// <summary>
/// The shared fail-closed key-length guard (Metatron ADR-0014). Every key provider (DPAPI, the unprotected key file,
/// the macOS Keychain and Linux libsecret) and the caching decorator route key read-back through
/// <see cref="KeyMaterial.RequireLength"/>, so a corrupt or replaced entry is refused instead of silently weakening
/// HMAC/AES strength. The Keychain and libsecret providers only construct on their own OS, so this exercises the
/// guard directly — the cross-platform-runnable proxy for "a wrong-length stored key is refused, not used at
/// reduced strength."
/// </summary>
public sealed class KeyMaterialTests
{
    [Fact]
    public void RequireLength_returns_the_key_unchanged_when_the_length_matches()
    {
        var key = RandomNumberGenerator.GetBytes(32);

        var result = KeyMaterial.RequireLength(key, 32, "test keystore");

        result.Should().BeSameAs(key, "a correctly-sized key passes through untouched");
    }

    [Theory]
    [InlineData(16)] // truncated — the dangerous downgrade case
    [InlineData(31)] // off by one
    [InlineData(64)] // too long
    public void RequireLength_fails_closed_on_a_wrong_length_key(int actualBytes)
    {
        var key = RandomNumberGenerator.GetBytes(actualBytes);

        var act = () => KeyMaterial.RequireLength(key, 32, "macOS Keychain item");

        act.Should().Throw<CryptographicException>("a wrong-length stored key must be refused, never used at reduced strength")
            .WithMessage("*macOS Keychain item*", "the message names the keystore the corrupt key came from")
            .WithMessage($"*{actualBytes} bytes but 32 were expected*", "the message states the actual and expected sizes")
            .WithMessage("*Restore the key from a backup*", "the message gives an actionable recovery step");
    }

    [Fact]
    public void RequireLength_rejects_a_null_key()
    {
        var act = () => KeyMaterial.RequireLength(null!, 32, "test keystore");

        act.Should().Throw<ArgumentNullException>();
    }
}
