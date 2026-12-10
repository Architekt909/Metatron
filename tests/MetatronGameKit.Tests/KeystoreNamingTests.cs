using MetatronGameKit.Composition;

namespace MetatronGameKit.Tests;

/*
  A campaign's keys are found by name: the sidecar key directory, the macOS Keychain service and the Linux
  Secret Service schema are all derived from the save's full path. An existing save opens only while those
  names stay byte-identical, so these tests pin them to literal values. The path token is the first 16
  uppercase hex characters of SHA-256 over the path's UTF-8 bytes, computed outside the kit. The derivation is
  pure string work, so these tests run on every OS.
*/
public sealed class KeystoreNamingTests
{
    [Theory]
    [InlineData(@"C:\saves\book.db", @"C:\saves\book.db.keys", "MetatronGameKit.F1AAB55688CF6ED9", "org.metatron.gamekit.F1AAB55688CF6ED9")]
    [InlineData("/home/player/saves/book.db", "/home/player/saves/book.db.keys", "MetatronGameKit.6EC1D3846E0F6ECE", "org.metatron.gamekit.6EC1D3846E0F6ECE")]
    public void The_key_store_names_for_a_save_never_change(string fullPath, string keyDirectory, string keychainService, string secretSchema)
    {
        var options = KeystoreSelector.KeystoreOptionsFor(fullPath);

        options.KeyDirectory.Should().Be(keyDirectory);
        options.MacKeychainService.Should().Be(keychainService);
        options.LinuxSecretSchema.Should().Be(secretSchema);
        options.Posture.Should().BeNull("the kit always asks for the OS key store and makes its own fallback");
    }

    // A game deletes a throwaway save's keys through KeyDirectory; it must name the folder the keystore uses, or
    // the delete silently misses it.
    [Fact]
    public void The_key_directory_a_game_deletes_is_the_one_the_keystore_uses()
    {
        using var temp = new TempDir();
        var db = temp.PathTo("book.db");

        KeystoreSelector.KeyDirectory(db).Should().Be(KeystoreSelector.KeystoreOptionsFor(Path.GetFullPath(db)).KeyDirectory);
    }
}
