using System.Security.Cryptography;
using Metatron;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The project-isolation acceptance (Metatron ADR-0076), proven by execution over a REAL encrypted store: a
/// Book whose keys were minted under one scope opens ONLY under that scope, an unscoped Book is completely
/// unaffected, and propagating erasure under one scope cannot touch another's keys. The backing keystore is
/// SHARED across scopes (one directory / one in-memory KMS), so the <see cref="ScopedKeyProvider"/>'s scope is
/// the ONLY isolator — not two unrelated key stores. The frozen name mapping and the decorator's forwarding
/// are unit-pinned in <see cref="KeyNameScopeTests"/> and <see cref="ScopedKeyProviderTests"/>.
/// </summary>
public sealed class ProjectIsolationTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 21, 0, 0, 0, TimeSpan.Zero);
    private const string Stream = "s";
    private const string Secret = """{"ssn":"123-45-6789"}""";

    // Openable file (NO page password): isolation comes only from the scoped key providers — the chain HMAC
    // key and the per-payload master — never from a whole-file password. Mirrors EncryptedVerifiableTests so
    // the demonstration is unambiguously about key-NAME scoping, not page encryption.
    private static SqliteConnectionFactory OpenableFactory(string dbFile) =>
        new(new SqliteDatabaseOptions { DataSource = dbFile, Pooling = false, AllowUnencryptedAtRest = true });

    private static SqliteEventStore NewStore(string dbFile, IKeyProvider chain, IKeyProvider payload) =>
        new(OpenableFactory(dbFile), new ManualClock(Origin), new MonotonicIdGenerator(),
            chainKeyProvider: chain, payloadKeyProvider: payload);

    // A payload-only store (default chain key), for the revocation path that mirrors RevokeScopeKeyTests.
    private static SqliteEventStore OpenPayload(string dbFile, IKeyProvider payload) =>
        new(OpenableFactory(dbFile), new ManualClock(Origin), new MonotonicIdGenerator(), payloadKeyProvider: payload);

    // A fresh provider instance over the SAME shared backing keystore directory: only the decorator's scope
    // distinguishes A from B, so any isolation observed is caused by the scope, not by separate key stores.
    private static IKeyProvider Backing(string keyDir) => new UnprotectedFileKeyProvider(keyDir);

    private static EventData Note(string stream, string payload) =>
        new() { StreamId = stream, Kind = "secret.note", Payload = payload, SchemaVersion = 1 };

    // What a reopen with a given pair of providers can do: verify the chain, and read the one event back as Secret.
    private readonly record struct Reopened(bool ChainVerifies, bool SecretReadsBack);

    // Reopens the Book and reports each isolation mechanism separately. The chain key and the payload master fail
    // closed by different observable paths: the wrong CHAIN key makes VerifyIntegrity().IsValid false (the mismatch
    // is reported, not raised), and the wrong PAYLOAD master makes ReadStream throw a CryptographicException (an
    // AuthenticationTagMismatchException: the per-stream data key cannot be unwrapped). Only that exception is
    // caught; any other propagates and fails the test. Reporting both results, rather than one combined bool, lets
    // each test scope ONE provider and prove that provider's scoping isolates on its own.
    private static Reopened Reopen(string dbFile, IKeyProvider chain, IKeyProvider payload)
    {
        using var store = NewStore(dbFile, chain, payload);
        var chainVerifies = store.VerifyIntegrity().IsValid;
        try
        {
            var events = store.ReadStream(Stream);
            return new(chainVerifies, events.Count == 1 && string.Equals(events[0].Payload, Secret, StringComparison.Ordinal));
        }
        catch (CryptographicException)
        {
            return new(chainVerifies, SecretReadsBack: false);
        }
    }

    [Fact]
    [Trait("Category", "Release")] // 13 s on the Mac, suite of 2026-11-09
    public void A_book_created_under_one_scope_opens_only_under_that_scope()
    {
        using var db = new TempDbPath();
        using var keys = new TempDirectory("metatron-iso-keys-");
        IKeyProvider Scoped(string scope) => new ScopedKeyProvider(Backing(keys.Path), scope);

        // Written under scope "projectA": BOTH the chain key and the payload master are namespaced under it.
        using (var writer = NewStore(db.DbFile, Scoped("projectA"), Scoped("projectA")))
            writer.Append(Note(Stream, Secret));

        // Positive control: the SAME scope reopens, verifies, and reads, so the negatives below cannot pass
        // vacuously (a decorator that bricked everything would fail HERE).
        Reopen(db.DbFile, Scoped("projectA"), Scoped("projectA"))
            .Should().Be(new Reopened(ChainVerifies: true, SecretReadsBack: true), "a Book created under scope A reopens under scope A");

        // Each provider is moved to another scope on its own, over the SAME backing keystore, so the key-NAME
        // namespacing of that one provider is the only thing that changed.
        Reopen(db.DbFile, Scoped("projectB"), Scoped("projectA"))
            .Should().Be(new Reopened(ChainVerifies: false, SecretReadsBack: true), "the chain key of scope B cannot verify scope A's chain");
        Reopen(db.DbFile, Scoped("projectA"), Scoped("projectB"))
            .Should().Be(new Reopened(ChainVerifies: true, SecretReadsBack: false), "the payload master of scope B cannot unwrap scope A's data key");

        // An UNSCOPED provider (the construction without ADR-0076) is refused the same way, one mechanism at a time.
        Reopen(db.DbFile, Backing(keys.Path), Scoped("projectA"))
            .Should().Be(new Reopened(ChainVerifies: false, SecretReadsBack: true), "an unscoped chain key cannot verify a scoped chain");
        Reopen(db.DbFile, Scoped("projectA"), Backing(keys.Path))
            .Should().Be(new Reopened(ChainVerifies: true, SecretReadsBack: false), "an unscoped payload master cannot unwrap a scoped data key");
    }

    [Fact]
    public void An_unscoped_book_is_unaffected_and_a_scope_cannot_open_it()
    {
        using var db = new TempDbPath();
        using var keys = new TempDirectory("metatron-iso-keys-");
        IKeyProvider Scoped(string scope) => new ScopedKeyProvider(Backing(keys.Path), scope);

        // The unscoped path: a Book written with bare providers.
        using (var writer = NewStore(db.DbFile, Backing(keys.Path), Backing(keys.Path)))
            writer.Append(Note(Stream, Secret));

        // It reopens unchanged under the unscoped provider: ADR-0076 is purely additive for existing Books.
        Reopen(db.DbFile, Backing(keys.Path), Backing(keys.Path))
            .Should().Be(new Reopened(ChainVerifies: true, SecretReadsBack: true), "an unscoped Book is completely unaffected");

        // And a scoped provider cannot open it (scoped names never collide with unscoped ones), per mechanism.
        Reopen(db.DbFile, Scoped("projectA"), Backing(keys.Path))
            .Should().Be(new Reopened(ChainVerifies: false, SecretReadsBack: true), "a scoped chain key cannot verify an unscoped chain");
        Reopen(db.DbFile, Backing(keys.Path), Scoped("projectA"))
            .Should().Be(new Reopened(ChainVerifies: true, SecretReadsBack: false), "a scoped payload master cannot unwrap an unscoped data key");
    }

    [Fact]
    [Trait("Category", "Release")] // 16 s on the Mac, suite of 2026-11-09
    public void Propagating_erasure_under_one_scope_does_not_touch_another_scope()
    {
        using var dbA = new TempDbPath();
        using var dbB = new TempDbPath();
        var vault = new SharedVault(); // ONE shared keystore both projects mint their scope KEKs into
        const string secret = """{"card":"4111-1111-1111-1111"}""";

        // Two projects, two Books, the SAME backing KMS — the scope is the only difference. Each project's
        // stream "pii" is KEK-double-wrapped under its OWN scoped external KEK (ADR-0061).
        using (var a = OpenPayload(dbA.DbFile, new ScopedKeyProvider(vault.Provider(), "projectA")))
            a.Append(Note("pii", secret));
        using (var b = OpenPayload(dbB.DbFile, new ScopedKeyProvider(vault.Provider(), "projectB")))
            b.Append(Note("pii", secret));

        vault.Has(KeyNameScope.Resolve("projectA", "metatron-scope-kek:pii")).Should().BeTrue("project A escrowed its scoped KEK");
        vault.Has(KeyNameScope.Resolve("projectB", "metatron-scope-kek:pii")).Should().BeTrue("project B escrowed its own scoped KEK");

        // Project A propagating-erases its "pii" scope.
        using (var a = OpenPayload(dbA.DbFile, new ScopedKeyProvider(vault.Provider(), "projectA")))
            a.Maintenance.RevokeScopeKey("pii");

        // A's scoped KEK is destroyed; B's identical stream scope is untouched — revocation is isolated.
        vault.Has(KeyNameScope.Resolve("projectA", "metatron-scope-kek:pii")).Should().BeFalse("project A revoked its OWN scope KEK");
        vault.Has(KeyNameScope.Resolve("projectB", "metatron-scope-kek:pii")).Should().BeTrue("project B's same stream scope is unaffected");

        // Behaviorally: project B still reads its secret; project A's payload is now the shredded marker.
        using (var b = OpenPayload(dbB.DbFile, new ScopedKeyProvider(vault.Provider(), "projectB")))
            b.ReadFrom(0).Single().Payload.Should().Be(secret, "project B's data survives project A's erasure");
        using (var a = OpenPayload(dbA.DbFile, new ScopedKeyProvider(vault.Provider(), "projectA")))
            a.ReadFrom(0).Single().Payload.Should().Be(ShreddedPayload.Json, "project A's data is gone after its own erasure");
    }

    // A portable in-memory KMS double: a shared dictionary-backed vault behind a revocable DelegateKeyProvider,
    // so the propagating-erasure path runs on every OS without a real KMS (same shape as RevokeScopeKeyTests).
    private sealed class SharedVault
    {
        private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);

        public bool Has(string name) => _keys.ContainsKey(name);

        public DelegateKeyProvider Provider() => new(Resolve, Destroy);

        private byte[] Resolve(string name, int size)
        {
            if (!_keys.TryGetValue(name, out var key))
            {
                key = RandomNumberGenerator.GetBytes(size); // determinism per name is honored by caching here
                _keys[name] = key;
            }

            return key;
        }

        private void Destroy(string name) => _keys.Remove(name);
    }
}
