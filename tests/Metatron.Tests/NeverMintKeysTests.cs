using System.Security.Cryptography;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// <see cref="SqliteDatabaseOptions.NeverMintKeys"/> (Metatron ADR-0100): a store opened with the option reads only the
/// keys that already exist and never creates one, at the open and at every later key the log needs. A missing key is a
/// typed error that names it and the store; a provider that cannot look up a key is refused at open. Provider-level
/// lookup is asserted in <see cref="KeyProviderContractTests"/>.
/// </summary>
public sealed class NeverMintKeysTests
{
    private const string ChainKey = SqliteEventStore.ChainKeyName;
    private const string MasterKey = SqliteEventStore.PayloadMasterKeyName;
    private const string PiiKek = "metatron-scope-kek:pii";

    private static readonly DateTimeOffset Origin = new(2026, 11, 9, 0, 0, 0, TimeSpan.Zero);

    private static EventData Note(string stream, string payload) =>
        new() { StreamId = stream, Kind = "secret.note", Payload = payload, SchemaVersion = 1 };

    private static SqliteEventStore Open(string dbFile, IKeyProvider? chain, IKeyProvider? payload, bool neverMint) =>
        new(new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = dbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            NeverMintKeys = neverMint,
        }),
            new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: chain, payloadKeyProvider: payload);

    private static LookupVault VaultWithLog(string dbFile)
    {
        var vault = new LookupVault();
        using var writer = Open(dbFile, vault.Provider(), vault.Provider(), neverMint: false);
        writer.Append(Note("pii", """{"ssn":"123-45-6789"}"""));
        return vault;
    }

    [Theory]
    [InlineData(ChainKey)]
    [InlineData(MasterKey)]
    public void An_absent_master_key_is_a_typed_error_that_creates_nothing_and_releases_the_file(string missing)
    {
        using var path = new TempDbPath();
        var vault = VaultWithLog(path.DbFile);
        vault.Remove(missing);
        var namesBefore = vault.Names.ToArray();
        var mintsBefore = vault.Mints;

        var open = () => Open(path.DbFile, vault.Provider(), vault.Provider(), neverMint: true);

        var error = open.Should().Throw<StoreKeyMissingException>().Which;
        error.KeyName.Should().Be(missing);
        error.StorePath.Should().Be(path.DbFile);
        error.Message.Should().Contain(missing).And.Contain(path.DbFile, "the message must say what to restore and for which log");
        vault.Names.Should().BeEquivalentTo(namesBefore, "the keystore is unchanged");
        vault.Mints.Should().Be(mintsBefore, "no key was created");
        var delete = () => File.Delete(path.DbFile);
        delete.Should().NotThrow("the store released the connection it opened");
    }

    [Fact]
    public void A_log_whose_keys_all_exist_reads_and_verifies_under_the_option()
    {
        using var path = new TempDbPath();
        var vault = VaultWithLog(path.DbFile);
        var mintsBefore = vault.Mints;

        using var store = Open(path.DbFile, vault.Provider(), vault.Provider(), neverMint: true);

        store.ReadFrom(0).Single().Payload.Should().Contain("123-45-6789");
        store.VerifyIntegrity(1, long.MaxValue).IsValid.Should().BeTrue();
        vault.Mints.Should().Be(mintsBefore);
    }

    [Fact]
    public void The_database_password_comes_from_an_existing_key_or_is_reported_missing_without_minting()
    {
        // Case C6: the composition derives the database password before the store exists, so the store flag cannot stop
        // that mint. GetExistingPassword is the existing-only way, with the established password encoding.
        using var dir = new TempDirectory("metatron-keys-");
        var keyDirectory = Path.Combine(dir.Path, "keys");
        var dbFile = Path.Combine(dir.Path, "encrypted.db");
        var provider = new UnprotectedFileKeyProvider(keyDirectory);
        var password = Convert.ToHexString(provider.GetOrCreateKey("db-at-rest"));
        using (var writer = new SqliteEventStore(
            new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbFile, Password = password, Pooling = false }),
            new ManualClock(Origin), new MonotonicIdGenerator()))
        {
            writer.Append(Note("s", "{}"));
        }

        var resolved = SqliteDatabaseKey.GetExistingPassword(provider, "db-at-rest", dbFile);
        resolved.Should().Be(password, "the same encoding the composition used, or the file would not open");

        using (var reader = new SqliteEventStore(
            new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbFile, Password = resolved, Pooling = false, NeverMintKeys = true }),
            new ManualClock(Origin), new MonotonicIdGenerator()))
        {
            reader.ReadFrom(0).Should().ContainSingle();
        }

        var absent = () => SqliteDatabaseKey.GetExistingPassword(provider, "not-provisioned", dbFile);
        var error = absent.Should().Throw<StoreKeyMissingException>().Which;
        error.KeyName.Should().Be("not-provisioned");
        error.StorePath.Should().Be(dbFile);
        error.Message.Should().NotContain(password, "the password never appears in an error");
        Directory.GetFiles(keyDirectory).Should().ContainSingle("the probe created no key file");
    }

    [Fact]
    public void A_missing_scope_kek_is_reported_on_read_and_write_and_no_replacement_is_minted()
    {
        // Case C7: chain and master are present, so the open succeeds; the first read of a wrap_codec 3 row needs the
        // scope KEK. The old path minted a replacement here and then failed authentication.
        using var path = new TempDbPath();
        var vault = VaultWithLog(path.DbFile);
        vault.Remove(PiiKek);
        var mintsBefore = vault.Mints;

        using var store = Open(path.DbFile, vault.Provider(), vault.Provider(), neverMint: true);

        var read = () => store.ReadFrom(0);
        var readError = read.Should().Throw<StoreKeyMissingException>().Which;
        readError.KeyName.Should().Be(PiiKek);
        readError.StorePath.Should().Be(path.DbFile);

        var append = () => store.Append(Note("fresh", "{}"));
        append.Should().Throw<StoreKeyMissingException>().Which.KeyName.Should().Be("metatron-scope-kek:fresh",
            "the wrap path of a new scope is existing-only too");

        vault.Has(PiiKek).Should().BeFalse();
        vault.Has("metatron-scope-kek:fresh").Should().BeFalse();
        vault.Mints.Should().Be(mintsBefore);
    }

    [Fact]
    public void Scopes_that_never_had_a_kek_and_shredded_scopes_need_none_under_the_option()
    {
        // Case C7, the other half: a wrap_codec 2 row needs no scope KEK, and a tombstone (NULL wrapped key) unwraps nothing,
        // so neither may demand a key that was never there.
        using var path = new TempDbPath();
        var vault = new LookupVault();
        using (var writer = Open(path.DbFile, chain: null, vault.ProviderWithoutDestroy(), neverMint: false))
        {
            writer.Append(Note("plain", """{"ok":true}"""));
        }

        using (var reader = Open(path.DbFile, chain: null, vault.ProviderWithoutDestroy(), neverMint: true))
        {
            reader.ReadFrom(0).Single().Payload.Should().Contain("ok");
            vault.Has("metatron-scope-kek:plain").Should().BeFalse();
        }

        using var shredded = new TempDbPath();
        var shredVault = VaultWithLog(shredded.DbFile);
        using (var writer = Open(shredded.DbFile, shredVault.Provider(), shredVault.Provider(), neverMint: false))
        {
            writer.Maintenance.ShredStreamKey("pii"); // tombstones the row and revokes the scope KEK
        }

        shredVault.Has(PiiKek).Should().BeFalse("the shred destroyed the scope KEK");
        using var tombstoneReader = Open(shredded.DbFile, shredVault.Provider(), shredVault.Provider(), neverMint: true);
        var readTombstone = () => tombstoneReader.ReadFrom(0);
        readTombstone.Should().NotThrow("a tombstone unwraps nothing, so it needs no KEK");
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("delegate without lookup")]
    [InlineData("scoped over plain")]
    [InlineData("caching over plain, warm")]
    public void A_provider_that_cannot_look_up_is_refused_at_open_and_never_mints(string shape)
    {
        using var path = new TempDbPath();
        var plain = new CountingPlainProvider();
        var vault = new LookupVault();
        using var cache = new CachingKeyProvider(plain);
        IKeyProvider provider = shape switch
        {
            "plain" => plain,
            "delegate without lookup" => vault.ProviderWithoutLookup(),
            "scoped over plain" => new ScopedKeyProvider(plain, "alpha"),
            _ => cache,
        };
        if (shape.Contains("warm", StringComparison.Ordinal))
            cache.GetOrCreateKey(ChainKey, ChainHash.Length); // a warm cache must not change the answer
        var mintsBefore = plain.Mints;

        (provider as IKeyLookup)?.CanLookUp.Should().BeFalse("the decorator reports what it wraps, not what it is");

        var open = () => Open(path.DbFile, provider, provider, neverMint: true);
        open.Should().Throw<InvalidOperationException>().WithMessage("*NeverMintKeys*IKeyLookup*");
        plain.Mints.Should().Be(mintsBefore, "the refused open called no minting path");
        vault.Mints.Should().Be(0);
        File.Exists(path.DbFile).Should().BeFalse("the refusal comes before the file is opened");

        using var ordinary = Open(path.DbFile, provider, provider, neverMint: false);
        ordinary.Append(Note("s", "{}")).Should().NotBeNull("without the option the same provider still works");
    }

    [Fact]
    public void Disposing_a_store_opened_by_lookup_leaves_the_keys_it_was_handed_intact()
    {
        // Case C1: a lookup may hand back the provider's own cached array (this provider does). The store must work on
        // copies, or disposing it would wipe the key a second store is using.
        using var path = new TempDbPath();
        var provider = new InMemoryKeyProvider();
        var chain = provider.GetOrCreateKey(ChainKey, ChainHash.Length);
        var master = provider.GetOrCreateKey(MasterKey, 32);
        var chainBefore = (byte[])chain.Clone();
        var masterBefore = (byte[])master.Clone();

        var store = Open(path.DbFile, provider, provider, neverMint: true);
        store.Append(Note("s", """{"x":1}"""));
        store.Dispose();

        chain.Should().Equal(chainBefore, "the provider's array must survive the store's dispose");
        master.Should().Equal(masterBefore);
        provider.TryGetKey(ChainKey, ChainHash.Length, out var again).Should().BeTrue();
        again.Should().Equal(chainBefore);

        // The per-scope KEK path: a lookup that returns its own array, unwrapped and zeroed straight after use.
        using var scopedPath = new TempDbPath();
        var vault = VaultWithLog(scopedPath.DbFile);
        var kek = vault.Array(PiiKek);
        var kekBefore = (byte[])kek.Clone();
        using (var reader = Open(scopedPath.DbFile, vault.Provider(), vault.Provider(), neverMint: true))
        {
            reader.ReadFrom(0).Should().ContainSingle();
        }

        kek.Should().Equal(kekBefore, "zeroing the store's KEK copy must not wipe the vault's array");
    }

    // An IKeyProvider with no lookup capability, the shape of every consumer provider written before ADR-0100.
    private sealed class CountingPlainProvider : IKeyProvider
    {
        public int Mints { get; private set; }

        public byte[] GetOrCreateKey(string name, int sizeInBytes = 32)
        {
            Mints++;
            return RecordingKeyProvider.DeterministicKey(name, sizeInBytes);
        }
    }
}
