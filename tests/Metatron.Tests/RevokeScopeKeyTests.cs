using System.Security.Cryptography;
using Metatron;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Propagating crypto-erasure (Metatron ADR-0061): when the payload key provider can revoke
/// (<see cref="IRevocableKeyProvider"/>), each new scope's data key is double-wrapped under a per-scope
/// external key-encryption key (KEK), and <c>RevokeScopeKey</c> revokes that external KEK so the scope's
/// payloads become unrecoverable in EVERY copy of the database — not just the local one a plain shred reaches.
/// These tests use a portable in-memory KMS double (a <see cref="DelegateKeyProvider"/> with a destroy
/// delegate over a shared vault), so the propagating path runs on every OS without a real KMS.
/// </summary>
public sealed class RevokeScopeKeyTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 18, 0, 0, 0, TimeSpan.Zero);

    private static EventData Note(string stream, string payload) =>
        new() { StreamId = stream, Kind = "secret.note", Payload = payload, SchemaVersion = 1 };

    private static SqliteDatabaseOptions Options(string dbFile) =>
        new() { DataSource = dbFile, Pooling = false, AllowUnencryptedAtRest = true };

    private static SqliteEventStore Open(string dbFile, IKeyProvider payloadProvider) =>
        new(new SqliteConnectionFactory(Options(dbFile)), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: payloadProvider);

    [Fact]
    public void New_scopes_under_a_revocable_provider_are_kek_double_wrapped_and_round_trip()
    {
        using var path = new TempDbPath();
        var kms = new KmsVault();
        const string payload = """{"card":"4111-1111-1111-1111"}""";

        using var store = Open(path.DbFile, kms.Provider());
        var appended = store.Append(Note("pii", payload));

        // The scope is KEK-double-wrapped (wrap_codec 3) and an external scope KEK is escrowed in the vault.
        SqliteRaw.ReadWrapCodec(new SqliteConnectionFactory(Options(path.DbFile)), "pii").Should().Be(3);
        kms.Has("metatron-scope-kek:pii").Should().BeTrue();

        // It still reads back to the exact original (double-unwrap: outer KEK, then inner master).
        store.ReadFrom(0).Single().Payload.Should().Be(appended.Payload);
    }

    [Fact]
    public void RevokeScopeKey_revokes_the_external_kek_locally_shreds_and_keeps_the_chain_valid()
    {
        using var path = new TempDbPath();
        var kms = new KmsVault();

        using var store = Open(path.DbFile, kms.Provider());
        store.Append(Note("pii", """{"ssn":"123-45-6789"}"""));
        store.Append(Note("kept", """{"ok":true}"""));

        store.Maintenance.RevokeScopeKey("pii");

        // The external KEK is gone from the vault, the scope reads the defined marker locally, the kept stream
        // is untouched, and the tamper-evident chain still verifies (a shred hashes stored ciphertext).
        kms.Has("metatron-scope-kek:pii").Should().BeFalse("RevokeScopeKey must destroy the external scope KEK");
        var read = store.ReadFrom(0);
        read[0].Payload.Should().Be(ShreddedPayload.Json);
        read[1].Payload.Should().Be("""{"ok":true}""");
        store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    public void Revoking_the_external_kek_makes_a_backup_copy_unrecoverable()
    {
        // THE PROPAGATING PROPERTY (ADR-0061). A backup taken BEFORE the erasure still holds the live
        // double-wrapped key, but once the external KEK is revoked it can never be unwrapped — the backup is
        // cryptographically dead, not just the local database. This is the whole point of the strong mode.
        using var origPath = new TempDbPath();
        using var copyPath = new TempDbPath();
        var kms = new KmsVault(); // the shared external KMS both the original and the backup resolve keys from

        // 1) Write a secret under the revocable provider, then close (so the file is consistent on disk).
        using (var store = Open(origPath.DbFile, kms.Provider()))
            store.Append(Note("pii", """{"ssn":"123-45-6789"}"""));

        // 2) Take a BACKUP COPY of the database (the copy still has the live, double-wrapped key row).
        CopyDatabaseFiles(origPath.DbFile, copyPath.DbFile);

        // Sanity: the untouched backup reads the secret back fine (the KEK still exists).
        using (var backup = Open(copyPath.DbFile, kms.Provider()))
            backup.ReadFrom(0).Single().Payload.Should().Be("""{"ssn":"123-45-6789"}""");

        // 3) Propagating erasure on the ORIGINAL revokes the external KEK in the shared KMS.
        using (var store = Open(origPath.DbFile, kms.Provider()))
            store.Maintenance.RevokeScopeKey("pii");

        // 4) The backup — which never received the local tombstone — can no longer decrypt: the outer KEK
        //    unwrap fails because the KEK it needs was destroyed. Erasure propagated to the copy.
        using var deadBackup = Open(copyPath.DbFile, kms.Provider());
        var read = () => deadBackup.ReadFrom(0);
        read.Should().Throw<CryptographicException>(
            "revoking the external KEK must render every copy of the data cryptographically unrecoverable");
    }

    [Fact]
    public void RevokeScopeKey_against_a_non_revocable_provider_throws_and_shreds_nothing()
    {
        // Fail loud, never a silent local-only downgrade (ADR-0061 guardrail). A non-revocable provider
        // (InMemoryKeyProvider) cannot propagate; RevokeScopeKey must throw the typed exception AND leave the
        // scope intact (so the caller can deliberately fall back to ShredStreamKey).
        using var path = new TempDbPath();
        using var store = Open(path.DbFile, new InMemoryKeyProvider());
        store.Append(Note("pii", """{"live":true}"""));

        var revoke = () => store.Maintenance.RevokeScopeKey("pii");
        revoke.Should().Throw<RevocationNotSupportedException>()
            .Which.Reason.Should().Be(RevocationUnavailableReason.ProviderNotRevocable);

        // Nothing was shredded: the scope still reads its live payload.
        store.ReadFrom(0).Single().Payload.Should().Be("""{"live":true}""");
    }

    [Fact]
    public void RevokeScopeKey_on_a_scope_with_no_escrowed_kek_throws_and_shreds_nothing()
    {
        // A scope written under a NON-revocable provider has no external KEK (wrap_codec 2). Re-opening with a
        // revocable provider does not retroactively escrow one, so RevokeScopeKey on that legacy scope must
        // fail loud (ScopeNotEscrowed) and shred nothing — never a silent local-only downgrade.
        using var path = new TempDbPath();
        var kms = new KmsVault();

        // The master key must be the SAME across the two opens or the reopen couldn't read at all; back both
        // providers with one vault so only the per-scope KEK escrow differs. First open is NON-revocable.
        using (var store = Open(path.DbFile, kms.NonRevocableProvider()))
            store.Append(Note("legacy", """{"v":1}"""));
        SqliteRaw.ReadWrapCodec(new SqliteConnectionFactory(Options(path.DbFile)), "legacy").Should().Be(2);

        using var revocableStore = Open(path.DbFile, kms.Provider());
        var revoke = () => revocableStore.Maintenance.RevokeScopeKey("legacy");
        revoke.Should().Throw<RevocationNotSupportedException>()
            .Which.Reason.Should().Be(RevocationUnavailableReason.ScopeNotEscrowed);

        // Untouched: the legacy scope still reads its live payload (it was never escrowed, never shredded).
        revocableStore.ReadFrom(0).Single().Payload.Should().Be("""{"v":1}""");
    }

    [Fact]
    public void ShredStreamKey_on_an_escrowed_scope_also_revokes_the_external_kek()
    {
        // The owner's "route" semantics (ADR-0061): plain ShredStreamKey does the local shred AND, when the
        // scope is escrowed under a revocable provider, ALSO revokes the external KEK (best-available erasure).
        using var path = new TempDbPath();
        var kms = new KmsVault();

        using var store = Open(path.DbFile, kms.Provider());
        store.Append(Note("pii", """{"ssn":"123-45-6789"}"""));
        kms.Has("metatron-scope-kek:pii").Should().BeTrue();

        store.Maintenance.ShredStreamKey("pii");

        kms.Has("metatron-scope-kek:pii").Should().BeFalse("ShredStreamKey routes to propagating when the scope is escrowed");
        store.ReadFrom(0).Single().Payload.Should().Be(ShreddedPayload.Json);
        store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    public void ShredStreamKey_on_a_non_revocable_store_is_local_only_and_never_throws()
    {
        // With a non-revocable provider there is no external KEK to revoke: ShredStreamKey is a local-only
        // shred and must NOT throw on the missing capability (that is exactly the difference from RevokeScopeKey).
        using var path = new TempDbPath();
        using var store = Open(path.DbFile, new InMemoryKeyProvider());
        store.Append(Note("pii", """{"ssn":"123-45-6789"}"""));

        var shred = () => store.Maintenance.ShredStreamKey("pii");
        shred.Should().NotThrow();
        store.ReadFrom(0).Single().Payload.Should().Be(ShreddedPayload.Json);
    }

    // Copies a Metatron SQLite database and any WAL/SHM sidecars to a new path — a faithful "backup copy" of
    // the encrypted store as it exists on disk (the store is closed first, so the files are consistent).
    private static void CopyDatabaseFiles(string source, string destination)
    {
        File.Copy(source, destination, overwrite: true);
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            if (File.Exists(source + suffix))
                File.Copy(source + suffix, destination + suffix, overwrite: true);
        }
    }

    /// <summary>
    /// A portable in-memory stand-in for a KMS/vault: resolves each key deterministically (minting a fresh
    /// random key on first request per name, returning the same array thereafter — by reference, like the real
    /// providers) and can DESTROY a key by name. <see cref="Provider"/> hands out a revocable
    /// <see cref="DelegateKeyProvider"/> over the shared store; <see cref="NonRevocableProvider"/> hands out one
    /// with NO destroy delegate (same key material, but it cannot revoke).
    /// </summary>
    private sealed class KmsVault
    {
        private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);
        private readonly Lock _gate = new();

        public DelegateKeyProvider Provider() => new(Resolve, Destroy);

        public DelegateKeyProvider NonRevocableProvider() => new(Resolve);

        public bool Has(string name)
        {
            lock (_gate)
                return _keys.ContainsKey(name);
        }

        private byte[] Resolve(string name, int sizeInBytes)
        {
            lock (_gate)
            {
                if (!_keys.TryGetValue(name, out var key))
                {
                    key = RandomNumberGenerator.GetBytes(sizeInBytes);
                    _keys[name] = key;
                }

                return key;
            }
        }

        private void Destroy(string name)
        {
            lock (_gate)
                _keys.Remove(name); // schedule-delete: the key is gone, so the data it wrapped is unrecoverable
        }
    }
}
