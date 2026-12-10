using System.Security.Cryptography;
using System.Text;
using Metatron.Maintenance;
using Metatron.Projections;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Crypto-shredding a subset of one stream by key-scope label (Metatron ADR-0103), over a real database. Events
/// appended under a label are encrypted under a (stream, label) data key; a shred of the pair makes exactly those
/// events unreadable, reported like any shredded event, and leaves the rest of the stream, the chain and
/// replay-to-sequence exact. Each test names the unhappy case of <c>docs/cases/key-scope-shred.md</c> it answers.
/// </summary>
public sealed class KeyScopeShredTests
{
    private static readonly DateTimeOffset Origin = new(2026, 11, 9, 0, 0, 0, TimeSpan.Zero);

    private static EventData Note(string stream, string payload, string? keyScope = null) =>
        new() { StreamId = stream, Kind = "secret.note", Payload = payload, SchemaVersion = 1, KeyScope = keyScope };

    private static SqliteDatabaseOptions Options(string dbFile, int? keyCacheCapacity = null, bool readOnly = false)
    {
        var options = new SqliteDatabaseOptions { DataSource = dbFile, Pooling = false, AllowUnencryptedAtRest = true, ReadOnly = readOnly };
        return keyCacheCapacity is { } capacity ? new SqliteDatabaseOptions
        {
            DataSource = dbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            ReadOnly = readOnly,
            DataKeyCacheCapacity = capacity,
        } : options;
    }

    private static SqliteEventStore Open(SqliteDatabaseOptions options, IKeyProvider? payloadProvider, IPayloadCodec? codec = null, int minBytes = 256) =>
        new(new SqliteConnectionFactory(options), new ManualClock(Origin), new GuidIdGenerator(),
            payloadCodec: codec, compressionMinBytes: minBytes, payloadKeyProvider: payloadProvider);

    private static SqliteEventStore Open(string dbFile, IKeyProvider? payloadProvider) => Open(Options(dbFile), payloadProvider);

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static byte[] MasterKey() => new InMemoryKeyProvider().GetOrCreateKey(SqliteEventStore.PayloadMasterKeyName);

    private static byte[] ReadPairWrappedKey(SqliteConnectionFactory factory, PayloadKeyScope scope)
    {
        using var connection = factory.Open();
        using var cmd = connection.CreateCommand();
        // The wrapped key of one labelled pair; its key-table row is addressed by the BLOB form of the scope.
        cmd.CommandText = "SELECT wrapped_key FROM stream_keys WHERE scope = $scope;";
        cmd.Parameters.AddWithValue("$scope", scope.StoredKey);
        return (byte[])cmd.ExecuteScalar()!;
    }

    private static void WritePairWrappedKey(SqliteConnectionFactory factory, PayloadKeyScope scope, byte[] wrapped)
    {
        using var connection = factory.Open();
        using var cmd = connection.CreateCommand();
        // Replaces one pair's wrapped key out of band, the "another tool edits the key table" attack.
        cmd.CommandText = "UPDATE stream_keys SET wrapped_key = $wrapped WHERE scope = $scope;";
        cmd.Parameters.AddWithValue("$wrapped", wrapped);
        cmd.Parameters.AddWithValue("$scope", scope.StoredKey);
        cmd.ExecuteNonQuery();
    }

    private static long Count(SqliteConnectionFactory factory, string table)
    {
        using var connection = factory.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {table};"; // table names are constants in these tests
        return (long)cmd.ExecuteScalar()!;
    }

    // C1
    [Fact]
    public void Shredding_one_label_forgets_only_that_pair_and_survives_a_reopen()
    {
        using var path = new TempDbPath();
        using (var store = Open(path.DbFile, new InMemoryKeyProvider()))
        {
            store.Append(Note("customer-1", """{"secret":"pii-1"}""", keyScope: "pii"));
            store.Append(Note("customer-1", """{"secret":"audit-1"}""", keyScope: "audit"));
            store.Append(Note("customer-1", """{"plain":1}"""));
            store.Append(Note("customer-2", """{"secret":"pii-2"}""", keyScope: "pii"));

            store.Maintenance.ShredKeyScope("customer-1", "pii");

            store.ReadFrom(0).Select(e => e.Payload).Should().Equal(
                ShreddedPayload.Json, """{"secret":"audit-1"}""", """{"plain":1}""", """{"secret":"pii-2"}""");
        }

        // Only the targeted pair stays forgotten after a reopen, reported as the ordinary shredded marker.
        using var reopened = Open(path.DbFile, new InMemoryKeyProvider());
        var read = reopened.ReadFrom(0);
        read[0].Payload.Should().Be(ShreddedPayload.Json);
        read[0].StreamId.Should().Be("customer-1");
        read.Skip(1).Select(e => e.Payload).Should().Equal(
            """{"secret":"audit-1"}""", """{"plain":1}""", """{"secret":"pii-2"}""");
    }

    // C2
    [Fact]
    public void Colliding_names_stay_distinct_pairs_and_distinct_from_unlabelled_streams()
    {
        using var path = new TempDbPath();
        var kms = new LookupVault();
        using var store = Open(path.DbFile, kms.Provider());

        // Two pairs whose naive concatenation is identical.
        store.Append(Note("a:b", "1", keyScope: "c"));
        store.Append(Note("a", "2", keyScope: "b:c"));

        // Unlabelled streams imitating every plausible flat encoding of those pairs that a stream id can hold,
        // including the external key name. A NUL-separated encoding is not among them: an append refuses a stream id
        // that holds U+0000.
        string[] imitators = ["a:b:c", "3:a:b:c", "metatron-label-kek:3:a:b:c", "metatron-scope-kek:a:b"];
        foreach (var name in imitators)
            store.Append(Note(name, "\"plain:" + name + "\""));

        // Every pair has its own external key-encryption key, and none is shared with any stream.
        var labelKeks = kms.Names.Where(n => n.StartsWith("metatron-label-kek:", StringComparison.Ordinal)).ToList();
        labelKeks.Should().HaveCount(2);
        labelKeks.Distinct().Should().HaveCount(2);

        store.Maintenance.ShredKeyScope("a:b", "c");

        // The shred reached exactly one pair: the other pair and every imitating stream still read exactly.
        store.ReadBySequence(1)!.Payload.Should().Be(ShreddedPayload.Json);
        store.ReadBySequence(2)!.Payload.Should().Be("2");
        foreach (var (name, i) in imitators.Select((n, i) => (n, i)))
            store.ReadBySequence(3 + i)!.Payload.Should().Be("\"plain:" + name + "\"");
        kms.Names.Count(n => n.StartsWith("metatron-label-kek:", StringComparison.Ordinal)).Should().Be(1, "only that pair's external key was revoked");
        store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    // C3
    [Fact]
    public void A_label_needs_payload_encryption_and_never_creates_an_unshreddable_secret()
    {
        using var noProvider = new TempDbPath();
        using var keyed = new TempDbPath();
        var fileKey = RandomNumberGenerator.GetBytes(32);

        // A store with no payload key (plain file or file key alone) refuses before anything is written: the event
        // could never be erased by a shred.
        using (var plain = Open(noProvider.DbFile, payloadProvider: null))
        {
            var single = () => plain.Append(Note("s", "1", keyScope: "pii"));
            single.Should().Throw<InvalidOperationException>().WithMessage("*payload encryption*payloadKeyProvider*KeyScope*");
            var batch = () => plain.Append([Note("s", "1"), Note("s", "2", keyScope: "pii")]);
            batch.Should().Throw<InvalidOperationException>();
            plain.LastSequence.Should().Be(0, "a refused labelled append commits nothing");
            plain.Append(Note("s", "1")).Sequence.Should().Be(1, "an unlabelled append on the same store still works");
        }

        using (var fileKeyOnly = Open(new SqliteDatabaseOptions { DataSource = keyed.DbFile, RawKey = fileKey, Pooling = false }, payloadProvider: null))
        {
            var refused = () => fileKeyOnly.Append(Note("s", "1", keyScope: "pii"));
            refused.Should().Throw<InvalidOperationException>().WithMessage("*payloadKeyProvider*");
            fileKeyOnly.LastSequence.Should().Be(0);
        }

        // With both a file key and a payload key the pair survives a reopen and shreds independently.
        using (var both = Open(new SqliteDatabaseOptions { DataSource = keyed.DbFile, RawKey = fileKey, Pooling = false }, new InMemoryKeyProvider()))
        {
            both.Append(Note("s", "1", keyScope: "pii"));
            both.Append(Note("s", "2", keyScope: "audit"));
        }

        using var reopened = Open(new SqliteDatabaseOptions { DataSource = keyed.DbFile, RawKey = fileKey, Pooling = false }, new InMemoryKeyProvider());
        reopened.ReadFrom(0).Select(e => e.Payload).Should().Equal("1", "2");
        reopened.Maintenance.ShredKeyScope("s", "pii");
        reopened.ReadFrom(0).Select(e => e.Payload).Should().Equal(ShreddedPayload.Json, "2");
    }

    // C4
    [Fact]
    public void A_shredded_label_stays_shredded_after_cache_eviction_and_refuses_new_writes_atomically()
    {
        using var path = new TempDbPath();
        using var store = Open(Options(path.DbFile, keyCacheCapacity: 1), new InMemoryKeyProvider());
        store.Append(Note("s", "\"a\"", keyScope: "pii"));
        store.Append(Note("s", "\"b\"", keyScope: "audit"));

        // Prime the bounded cache with both labels (capacity 1 evicts as it goes).
        store.ReadFrom(0).Select(e => e.Payload).Should().Equal("\"a\"", "\"b\"");

        store.Maintenance.ShredKeyScope("s", "pii");
        store.ReadBySequence(1)!.Payload.Should().Be(ShreddedPayload.Json, "a read after the shred sees the marker, never a cached key");
        store.ReadBySequence(2)!.Payload.Should().Be("\"b\"", "the other label's read also evicts pii's tombstone from the capacity-1 cache");
        store.ReadBySequence(1)!.Payload.Should().Be(ShreddedPayload.Json, "eviction can never resurrect the key: the tombstone row is the authority");

        var single = () => store.Append(Note("s", "\"c\"", keyScope: "pii"));
        single.Should().Throw<InvalidOperationException>().WithMessage("*crypto-shredded*");
        var batch = () => store.Append([Note("s", "\"d\"", keyScope: "audit"), Note("s", "\"e\"", keyScope: "pii")]);
        batch.Should().Throw<InvalidOperationException>();
        store.LastSequence.Should().Be(2, "a batch holding a destroyed label commits nothing");
        store.Append(Note("s", "\"f\"", keyScope: "audit")).Sequence.Should().Be(3);
    }

    // C5
    [Fact]
    public void A_ciphertext_or_wrapped_key_moved_between_labels_fails_loud()
    {
        var pii = new PayloadKeyScope("s", "pii");
        var audit = new PayloadKeyScope("s", "audit");

        // Attack 1: neutralize the difference in data keys (the audit row is re-wrapped to hold pii's key), then present
        // pii's ciphertext under audit's label. Only the (stream, label) AAD can refuse it.
        using (var path = new TempDbPath())
        {
            var options = Options(path.DbFile);
            using (var store = Open(options, new InMemoryKeyProvider()))
            {
                store.Append(Note("s", """{"secret":"pii"}""", keyScope: "pii"));
                store.Append(Note("s", """{"secret":"audit"}""", keyScope: "audit"));
            }

            var factory = new SqliteConnectionFactory(options);
            var streamKey = PayloadCrypto.Decrypt(MasterKey(), SqliteRaw.ReadWrappedKey(factory, "s"), Utf8("s"));
            var piiKey = PayloadCrypto.Decrypt(streamKey, ReadPairWrappedKey(factory, pii), pii.Aad);
            WritePairWrappedKey(factory, audit, PayloadCrypto.Encrypt(streamKey, piiKey, audit.Aad));

            var piiStored = SqliteRaw.ReadPayloadBlob(factory, 1);
            var (_, sealedOffset) = LabelledPayloadBlob.Parse(piiStored, 1);
            SqliteRaw.WritePayloadBlob(factory, 2, LabelledPayloadBlob.Frame("audit", piiStored[sealedOffset..]));

            using var reopened = Open(options, new InMemoryKeyProvider());
            var read = () => reopened.ReadBySequence(2);
            read.Should().Throw<AuthenticationTagMismatchException>("a label's ciphertext never decrypts under another label");
        }

        // Attack 2: copy one pair's wrapped key into another's row. The wrap is bound to the pair, so the unwrap fails.
        using (var path = new TempDbPath())
        {
            var options = Options(path.DbFile);
            using (var store = Open(options, new InMemoryKeyProvider()))
            {
                store.Append(Note("s", """{"secret":"pii"}""", keyScope: "pii"));
                store.Append(Note("s", """{"secret":"audit"}""", keyScope: "audit"));
            }

            var factory = new SqliteConnectionFactory(options);
            WritePairWrappedKey(factory, audit, ReadPairWrappedKey(factory, pii));

            using var reopened = Open(options, new InMemoryKeyProvider());
            var read = () => reopened.ReadBySequence(2);
            read.Should().Throw<AuthenticationTagMismatchException>("a wrapped key cannot be transplanted between label rows");
        }
    }

    // C6
    [Fact]
    public void A_failed_revocation_is_surfaced_leaves_a_verifying_log_and_retries_to_completion()
    {
        using var source = new TempDbPath();
        using var backup = new TempDbPath();
        var kms = new LookupVault();
        var failing = true;
        var provider = new DelegateKeyProvider(
            (name, size) => kms.Provider().GetOrCreateKey(name, size),
            name =>
            {
                if (failing)
                    throw new CryptographicException("the key service is unreachable");
                kms.Remove(name);
            },
            (name, size) => kms.Has(name) ? kms.Array(name) : null);

        long doomed, kept;
        using (var store = Open(source.DbFile, provider))
        {
            doomed = store.Append(Note("s", """{"secret":1}""", keyScope: "pii")).Sequence;
            kept = store.Append(Note("s", """{"secret":2}""", keyScope: "audit")).Sequence;
        }

        // A backup taken before the erasure still holds the wrapped key of the pair.
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            if (File.Exists(source.DbFile + suffix))
                File.Copy(source.DbFile + suffix, backup.DbFile + suffix);
        }

        // The external revoke fails after the local tombstone commits: the failure surfaces, the local shred holds, and
        // the log still verifies.
        using (var store = Open(source.DbFile, provider))
        {
            var shred = () => store.Maintenance.ShredKeyScope("s", "pii");
            shred.Should().Throw<CryptographicException>("a half-done propagating erasure is never hidden");
            store.ReadBySequence(doomed)!.Payload.Should().Be(ShreddedPayload.Json);
            store.VerifyIntegrity().IsValid.Should().BeTrue();
        }

        kms.Names.Should().Contain(n => n.StartsWith("metatron-label-kek:", StringComparison.Ordinal),
            "the failed revocation left the external key in place, so the retry can still reach it");

        // After a reopen, repeating the shred reaches the same pair's key and finishes the erasure.
        failing = false;
        using (var store = Open(source.DbFile, provider))
        {
            store.Maintenance.ShredKeyScope("s", "pii");
            store.ReadBySequence(kept)!.Payload.Should().Be("""{"secret":2}""", "the retry revoked only that pair");
        }

        // The pair's key is gone from the provider, so the pre-erasure backup cannot be read for that pair, while the
        // other pair still reads from the same backup.
        using var openedBackup = Open(backup.DbFile, provider);
        var unrecoverable = () => openedBackup.ReadBySequence(doomed);
        unrecoverable.Should().Throw<CryptographicException>("the revoke made this pair unrecoverable in every copy");
        openedBackup.ReadBySequence(kept)!.Payload.Should().Be("""{"secret":2}""");
    }

    // PR #120 review: with no provider the rewrite has no data key, so it would store the secret in the clear and drop the
    // label, where a later shred of the pair cannot reach it.
    [Fact]
    public void Rewriting_a_labelled_event_without_a_payload_provider_is_refused_and_changes_nothing()
    {
        using var path = new TempDbPath();
        var options = Options(path.DbFile);
        var factory = new SqliteConnectionFactory(options);
        var provider = new InMemoryKeyProvider();
        using (var writer = Open(options, provider))
            writer.Append(Note("s", "\"secret\"", keyScope: "pii"));

        using (var noProvider = Open(options, payloadProvider: null))
        {
            var single = () => noProvider.Maintenance.RewritePayload(1, "\"replacement\"");
            single.Should().Throw<InvalidOperationException>().WithMessage("*key scope 'pii'*payloadKeyProvider*");

            var bounded = () => noProvider.Maintenance.RewritePayloads([new PayloadRewrite(1, "\"replacement\"")]);
            bounded.Should().Throw<InvalidOperationException>().WithMessage("*key scope 'pii'*payloadKeyProvider*");
        }

        SqliteRaw.ReadPayloadCodec(factory, 1).Should().Be(256, "the refused rewrites must leave the labelled row as it was");
        using var reopened = Open(options, provider);
        reopened.ReadFrom(0).Select(e => e.Payload).Should().Equal("\"secret\"");
        reopened.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    // C7
    [Fact]
    public void Rewriting_a_labelled_event_keeps_it_under_its_label_so_the_shred_still_reaches_it()
    {
        using var path = new TempDbPath();
        var options = Options(path.DbFile);
        var factory = new SqliteConnectionFactory(options);
        using var store = Open(options, new InMemoryKeyProvider());

        store.Append(Note("s", "\"one\"", keyScope: "pii"));
        store.Append(Note("s", "\"two\"", keyScope: "pii"));
        store.Append(Note("s", "\"three\"", keyScope: "audit"));
        store.Append(Note("s", "\"plain\""));

        // Rewrite one row through each rewrite path.
        store.Maintenance.RewritePayload(1, "\"rewritten-one\"");
        store.Maintenance.RewritePayloads([new PayloadRewrite(2, "\"rewritten-two\"")]);

        // The new content is stored under the pair's framing, not the stream's own key.
        SqliteRaw.ReadPayloadCodec(factory, 1).Should().Be(256);
        SqliteRaw.ReadPayloadCodec(factory, 2).Should().Be(256);
        store.ReadFrom(0).Select(e => e.Payload).Should().Equal("\"rewritten-one\"", "\"rewritten-two\"", "\"three\"", "\"plain\"");
        store.VerifyIntegrity().IsValid.Should().BeTrue();

        // So the shred of the pair reaches the rewritten rows, and nothing else.
        store.Maintenance.ShredKeyScope("s", "pii");
        store.ReadFrom(0).Select(e => e.Payload).Should().Equal(ShreddedPayload.Json, ShreddedPayload.Json, "\"three\"", "\"plain\"");

        // A rewrite of an already-shredded labelled event is the hard-delete companion: plaintext, and only that row.
        store.Maintenance.RewritePayload(1, """{"redacted":true}""");
        SqliteRaw.ReadPayloadCodec(factory, 1).Should().Be(0);
        store.ReadFrom(0).Select(e => e.Payload).Should().Equal("""{"redacted":true}""", ShreddedPayload.Json, "\"three\"", "\"plain\"");
        store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    // C8
    [Fact]
    public void Concurrent_first_appends_to_a_new_pair_converge_on_one_key()
    {
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            JournalMode = SqliteJournalMode.Wal,
            Synchronous = SqliteSynchronous.Normal,
        };

        // Create the file single-store first: the race under test is the key mint, not the file creation.
        using (var seed = new SqliteEventStore(new SqliteConnectionFactory(options), new ManualClock(Origin), new GuidIdGenerator(), payloadKeyProvider: new InMemoryKeyProvider()))
            _ = seed.ReadFrom(0);

        var pairs = Enumerable.Range(0, 20).Select(i => ("stream-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), "pii")).ToList();
        using var gate = new Barrier(2);
        using var a = new SqliteEventStore(new SqliteConnectionFactory(options), new ManualClock(Origin), new GuidIdGenerator(), payloadKeyProvider: new InMemoryKeyProvider());
        using var b = new SqliteEventStore(new SqliteConnectionFactory(options), new ManualClock(Origin), new GuidIdGenerator(), payloadKeyProvider: new InMemoryKeyProvider());

        Soak.RunWorkers(2, worker =>
        {
            var store = worker == 0 ? a : b;
            foreach (var (stream, label) in pairs)
            {
                if (!gate.SignalAndWait(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException($"worker {worker} timed out aligning on '{stream}': the other writer likely threw.");
                store.Append(Note(stream, $$"""{"w":{{worker}}}""", label));
            }
        });

        // Both writers converged on one persisted key per pair: a fresh reader decrypts every row, and the chain holds.
        using var verify = new SqliteEventStore(new SqliteConnectionFactory(options), new ManualClock(Origin), new GuidIdGenerator(), payloadKeyProvider: new InMemoryKeyProvider());
        verify.ReadFrom(0).Should().HaveCount(2 * pairs.Count);
        verify.ReadFrom(0).Select(e => e.Payload).Should().OnlyContain(p => p == """{"w":0}""" || p == """{"w":1}""");
        verify.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    // C9
    [Fact]
    public void A_log_with_legacy_rows_keeps_reading_and_verifying_alongside_new_labelled_events()
    {
        using var path = new TempDbPath();
        var options = Options(path.DbFile);
        var codec = new ZstdPayloadCodec();
        var compressible = $$"""{"legacy":"{{new string('z', 400)}}"}""";

        // A log as an older release left it: plain encrypted rows, a compressed encrypted row, a no-AAD legacy row.
        using (var store = Open(options, new InMemoryKeyProvider(), codec, minBytes: 64))
        {
            store.Append(Note("old", """{"legacy":1}"""));
            store.Append(Note("old", compressible));
            store.Append(Note("wrap1", """{"old":"row"}"""));
        }

        var factory = new SqliteConnectionFactory(options);
        var master = MasterKey();
        var oldKey = PayloadCrypto.Decrypt(master, SqliteRaw.ReadWrappedKey(factory, "old"), Utf8("old"));
        SqliteRaw.WritePayloadBlob(factory, 1, PayloadCrypto.Encrypt(oldKey, Utf8("""{"legacy":1}"""), PayloadCrypto.NoAssociatedData));
        SqliteRaw.SetPayloadCodec(factory, 1, 2); // payload codec 2 = legacy, no AAD
        SqliteRaw.WritePayloadBlob(factory, 2, PayloadCrypto.Encrypt(oldKey, codec.Encode(Utf8(compressible)), PayloadCrypto.NoAssociatedData));
        SqliteRaw.SetPayloadCodec(factory, 2, 3); // payload codec 3 = legacy compressed, no AAD
        var wrapKey = PayloadCrypto.Decrypt(master, SqliteRaw.ReadWrappedKey(factory, "wrap1"), Utf8("wrap1"));
        SqliteRaw.WriteWrappedKey(factory, "wrap1", PayloadCrypto.Encrypt(master, wrapKey, PayloadCrypto.NoAssociatedData));
        SqliteRaw.SetWrapCodec(factory, "wrap1", 1); // wrap codec 1 = legacy empty-AAD wrap

        // The edits above change stored bytes, which is exactly a log the old release would have chained: re-chain so the
        // legacy rows verify as an old log did, then append under the new release.
        using var upgraded = Open(options, new InMemoryKeyProvider(), codec, minBytes: 64);
        upgraded.Maintenance.RechainLog();

        var labelled = upgraded.Append(Note("old", """{"new":"labelled"}""", keyScope: "pii"));
        upgraded.Append(Note("wrap1", """{"new":"plain"}"""));

        // Old rows decode exactly as before, the new labelled rows coexist, and the chain holds.
        SqliteRaw.ReadPayloadCodec(factory, 1).Should().Be(2);
        SqliteRaw.ReadPayloadCodec(factory, 2).Should().Be(3);
        SqliteRaw.ReadWrapCodec(factory, "wrap1").Should().Be(1, "the old key row is read, never re-wrapped");
        SqliteRaw.ReadPayloadCodec(factory, labelled.Sequence).Should().Be(256);

        upgraded.ReadFrom(0).Select(e => e.Payload).Should().Equal(
            """{"legacy":1}""", compressible, """{"old":"row"}""", """{"new":"labelled"}""", """{"new":"plain"}""");
        upgraded.VerifyIntegrity().IsValid.Should().BeTrue();

        // A shred of the new label reaches only that label; the older stream key still reads.
        upgraded.Maintenance.ShredKeyScope("old", "pii");
        upgraded.ReadFrom(0).Select(e => e.Payload).Should().Equal(
            """{"legacy":1}""", compressible, """{"old":"row"}""", ShreddedPayload.Json, """{"new":"plain"}""");
    }

    // C10
    [Fact]
    public void Replay_to_sequence_and_verification_stay_exact_across_a_shredded_label()
    {
        using var path = new TempDbPath();
        using var store = Open(path.DbFile, new InMemoryKeyProvider());

        // 1..6 interleave two labels and unlabelled events; every event holds {"n":<sequence>}.
        store.Append(Note("s", """{"n":1}"""));
        store.Append(Note("s", """{"n":2}""", keyScope: "pii"));
        store.Append(Note("s", """{"n":3}""", keyScope: "audit"));
        store.Append(Note("s", """{"n":4}""", keyScope: "pii"));
        store.Append(Note("s", """{"n":5}"""));
        store.Append(Note("s", """{"n":6}""", keyScope: "audit"));

        store.Maintenance.ShredKeyScope("s", "pii");

        store.VerifyIntegrity().IsValid.Should().BeTrue("the chain hashes stored ciphertext, so destroying a key never breaks it");

        // Envelopes keep identity and position, and the surviving prefix folds exactly, immediately before, at, and after
        // a shredded event.
        var read = store.ReadFrom(0);
        read.Select(e => e.Sequence).Should().Equal(1, 2, 3, 4, 5, 6);
        read[1].Payload.Should().Be(ShreddedPayload.Json);
        read[1].Kind.Should().Be("secret.note");

        Fold(throughSequence: 1).Should().Be(1);
        Fold(throughSequence: 2).Should().Be(1, "sequence 2 is shredded: nothing to add");
        Fold(throughSequence: 3).Should().Be(4);
        Fold(throughSequence: 4).Should().Be(4, "sequence 4 is shredded too");
        Fold(throughSequence: 5).Should().Be(9);
        Fold(throughSequence: 6).Should().Be(15);
        Fold(throughSequence: 6).Should().Be(15, "replay over a shredded label is deterministic");

        long Fold(long throughSequence) =>
            new Replayer(store).RebuildEphemeral(() => new ShredTolerantSum(), throughSequence).Sum;
    }

    // C11
    [Fact]
    public void A_read_only_open_reads_labels_refuses_shred_and_revoke_and_keeps_keys_untouched()
    {
        using var path = new TempDbPath();
        var kms = new LookupVault();
        using (var store = Open(path.DbFile, kms.Provider()))
        {
            store.Append(Note("s", "\"live\"", keyScope: "audit"));
            store.Append(Note("s", "\"doomed\"", keyScope: "pii"));
            store.Maintenance.ShredKeyScope("s", "pii");
        }

        var keksBefore = kms.Names.ToHashSet(StringComparer.Ordinal);
        var mintsBefore = kms.Mints;

        using (var readOnly = Open(Options(path.DbFile, readOnly: true), kms.Provider()))
        {
            // A read-only open reads live and shredded labels without minting anything.
            readOnly.ReadFrom(0).Select(e => e.Payload).Should().Equal("\"live\"", ShreddedPayload.Json);
            kms.Mints.Should().Be(mintsBefore, "a read-only open never mints a key");

            var shred = () => readOnly.Maintenance.ShredKeyScope("s", "audit");
            shred.Should().Throw<StoreReadOnlyException>();
            var revoke = () => readOnly.Maintenance.RevokeKeyScope("s", "audit");
            revoke.Should().Throw<StoreReadOnlyException>();
        }

        // Neither refused call reached the provider or the database.
        kms.Names.ToHashSet(StringComparer.Ordinal).SetEquals(keksBefore).Should().BeTrue();
        using (var store = Open(path.DbFile, kms.Provider()))
            store.ReadBySequence(1)!.Payload.Should().Be("\"live\"");

        // An older schema is a typed refusal, not a raw missing-column error, and is left unchanged.
        var factory = new SqliteConnectionFactory(Options(path.DbFile));
        SqliteRaw.Exec(factory, "PRAGMA user_version = 12;");
        var openOlder = () => Open(Options(path.DbFile, readOnly: true), kms.Provider());
        openOlder.Should().Throw<StoreSchemaVersionException>();
    }

    // C12
    [Fact]
    public void Invalid_and_unknown_labels_are_handled_and_confined_to_the_pair()
    {
        using var path = new TempDbPath();
        var kms = new LookupVault();
        using var store = Open(path.DbFile, kms.Provider());
        store.Append(Note("s", "\"keep\"", keyScope: "audit"));
        store.Append(Note("s", "\"plain\""));

        string[] invalid = ["", " ", "\t", "a b", "bad\0label", "é", "\ud800", new string('x', EventData.MaxKeyScopeLength + 1)];
        var namesBefore = kms.Names.ToList();
        foreach (var label in invalid)
        {
            var append = () => store.Append(Note("s", "\"x\"", keyScope: label));
            append.Should().Throw<ArgumentException>("the invalid label {0} must be refused before any write", label);
            var shred = () => store.Maintenance.ShredKeyScope("s", label);
            shred.Should().Throw<ArgumentException>("a shred applies the same rule to label {0}", label);
        }

        kms.Names.Should().BeEquivalentTo(namesBefore, "an invalid label must not reach the key provider");
        store.LastSequence.Should().Be(2);

        var noStream = () => store.Maintenance.ShredKeyScope("  ", "pii");
        noStream.Should().Throw<ArgumentException>();
        var nullLabel = () => store.Maintenance.ShredKeyScope("s", null!);
        nullLabel.Should().Throw<ArgumentException>();

        // The boundary: a label of exactly the limit is accepted and round-trips.
        var longest = new string('x', EventData.MaxKeyScopeLength);
        store.Append(Note("s", "\"longest\"", keyScope: longest));
        store.ReadBySequence(3)!.Payload.Should().Be("\"longest\"");

        // Shredding a valid label never appended to is a defined no-op seal: confined to that pair, safely repeatable.
        store.Maintenance.ShredKeyScope("s", "never-used");
        store.Maintenance.ShredKeyScope("s", "never-used");
        store.ReadFrom(0).Select(e => e.Payload).Should().Equal("\"keep\"", "\"plain\"", "\"longest\"");
        var appendSealed = () => store.Append(Note("s", "\"late\"", keyScope: "never-used"));
        appendSealed.Should().Throw<InvalidOperationException>();

        // A shred of an unknown label with no store payload key is the existing configuration error, not a raw fault.
        using var plainPath = new TempDbPath();
        using var plain = Open(plainPath.DbFile, payloadProvider: null);
        var noEncryption = () => plain.Maintenance.ShredKeyScope("s", "pii");
        noEncryption.Should().Throw<InvalidOperationException>().WithMessage("*payload encryption*");
    }

    [Fact]
    public void Shredding_the_whole_stream_also_forgets_every_label_of_it_and_refuses_new_labels()
    {
        // A label's key is wrapped under the stream's key (ADR-0103), so a whole-stream shred reaches every label of that
        // stream by construction, including one held in the live cache.
        using var path = new TempDbPath();
        using var store = Open(path.DbFile, new InMemoryKeyProvider());
        store.Append(Note("s", "\"plain\""));
        store.Append(Note("s", "\"labelled\"", keyScope: "pii"));
        store.Append(Note("other", "\"other\"", keyScope: "pii"));
        store.ReadFrom(0).Select(e => e.Payload).Should().Equal("\"plain\"", "\"labelled\"", "\"other\"");

        store.Maintenance.ShredStreamKey("s");

        store.ReadFrom(0).Select(e => e.Payload).Should().Equal(ShreddedPayload.Json, ShreddedPayload.Json, "\"other\"");
        var newLabel = () => store.Append(Note("s", "\"late\"", keyScope: "new-label"));
        newLabel.Should().Throw<InvalidOperationException>().WithMessage("*crypto-shredded*");
        store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task A_re_key_rewraps_a_labelled_pair_and_keeps_a_shredded_label_dead()
    {
        // The offline re-key walks every key row, and a labelled row is addressed by a BLOB and wrapped under its stream's
        // key (ADR-0103): both must survive the master change.
        using var path = new TempDbPath();
        var oldVault = new TestKeyVault("old");
        var newVault = new TestKeyVault("new");
        const string oldPw = "old-password";
        const string newPw = "new-password";

        using (var store = new SqliteEventStore(
            new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Password = oldPw, Pooling = false }),
            new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: oldVault.NonRevocable(), payloadKeyProvider: oldVault.Revocable()))
        {
            store.Append(Note("s", "\"plain\""));
            store.Append(Note("s", "\"keep\"", keyScope: "audit"));
            store.Append(Note("s", "\"gone\"", keyScope: "pii"));
            store.Maintenance.ShredKeyScope("s", "pii");
        }

        var result = await SqliteEventStore.RekeyAsync(new SqliteRekeyRequest
        {
            Source = new SqliteDatabaseOptions { DataSource = path.DbFile, Password = oldPw },
            CurrentChainKeyProvider = oldVault.NonRevocable(),
            CurrentPayloadKeyProvider = oldVault.Revocable(),
            Target = new SqliteDatabaseOptions { DataSource = path.DbFile, Password = newPw },
            NewChainKeyProvider = newVault.NonRevocable(),
            NewPayloadKeyProvider = newVault.Revocable(),
            PriorKeyVersion = "v1",
            NewKeyVersion = "v2",
        }, new ManualClock(Origin), new MonotonicIdGenerator());

        result.Performed.Should().BeTrue();
        result.StreamKeysRewrapped.Should().Be(2, "the stream row and the live label row are re-wrapped; a shredded label has no key to re-wrap");

        using var reopened = new SqliteEventStore(
            new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Password = newPw, Pooling = false }),
            new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: newVault.NonRevocable(), payloadKeyProvider: newVault.Revocable());
        reopened.ReadFrom(0).Select(e => e.Payload).Should().Equal("\"plain\"", "\"keep\"", ShreddedPayload.Json);
        reopened.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    private sealed class ShredTolerantSum : IProjection
    {
        public string Name => "test.key-scope-sum";

        public long Position { get; private set; }

        public long Sum { get; private set; }

        public void Reset()
        {
            Position = 0;
            Sum = 0;
        }

        public void Apply(EventEnvelope @event)
        {
            Position = @event.Sequence;
            if (ShreddedPayload.IsShredded(@event.Payload))
                return;

            using var document = System.Text.Json.JsonDocument.Parse(@event.Payload);
            Sum += document.RootElement.GetProperty("n").GetInt64();
        }
    }
}
