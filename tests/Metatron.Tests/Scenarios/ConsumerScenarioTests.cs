using Metatron.Projections;
using Metatron.Security;
using Metatron.Serialization;
using Metatron.Snapshots;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests.Scenarios;

/// <summary>
/// End-to-end consumer scenarios: the public API driven exactly as a production consumer drives it — wiring,
/// the command-handler optimistic-
/// concurrency loop, projections + catch-up, snapshot-accelerated startup, time-travel, schema evolution,
/// forward-compatibility, restart durability, right-to-be-forgotten, and the full encrypted+compressed+keyed
/// stack. Built on a SYNTHETIC "account" domain — never a real consumer's types — so the foundation stays
/// domain-agnostic (ADR-0001) while the patterns are real.
/// </summary>
public sealed class ConsumerScenarioTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    // ── A synthetic consumer domain ─────────────────────────────────────────────────────────────────────
    private sealed record AccountOpened(string Owner) : IEvent;
    private sealed record Deposited(long Amount) : IEvent;
    private sealed record Withdrew(long Amount) : IEvent;
    private sealed record AccountClosed : IEvent;

    // The current registry a consumer ships.
    private static EventKindRegistry Registry() => new EventKindRegistry()
        .Register<AccountOpened>("account.opened.v1")
        .Register<Deposited>("account.deposited.v1")
        .Register<Withdrew>("account.withdrew.v1");

    private static EventSerializer Serializer() => new(Registry());

    private static InMemoryEventLog NewInMemory() => new(new ManualClock(Origin), new MonotonicIdGenerator());

    // How a consumer appends a typed event: serialize → stamp kind → Append (optionally optimistic).
    private static EventEnvelope Append(IEventWriter writer, EventSerializer ser, string stream, IEvent @event, long? expectedVersion = null)
    {
        var data = new EventData
        {
            StreamId = stream,
            Kind = ser.KindOf(@event),
            Payload = ser.SerializePayload(@event),
            SchemaVersion = 1,
        };
        return expectedVersion is { } v ? writer.Append(data, v) : writer.Append(data);
    }

    // ── Scenarios ───────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Typed_append_read_deserialize_is_the_everyday_loop()
    {
        var log = NewInMemory();
        var ser = Serializer();
        Append(log, ser, "acct-1", new AccountOpened("alice"));
        Append(log, ser, "acct-1", new Deposited(100));
        Append(log, ser, "acct-1", new Withdrew(30));

        var events = log.ReadStream("acct-1").Select(e => ser.DeserializePayload(e.Kind, e.Payload)).ToList();

        events.Should().Equal(new AccountOpened("alice"), new Deposited(100), new Withdrew(30));
    }

    [Fact]
    public void A_projection_folds_the_stream_into_a_read_model()
    {
        var log = NewInMemory();
        var ser = Serializer();
        Append(log, ser, "acct-1", new AccountOpened("alice"));
        Append(log, ser, "acct-1", new Deposited(100));
        Append(log, ser, "acct-1", new Withdrew(40));

        var balance = new BalanceProjection(ser);
        new Replayer(log).Rebuild(balance);

        balance.Balance.Should().Be(60);
        balance.Position.Should().Be(3);
    }

    [Fact]
    public void The_command_handler_optimistic_concurrency_loop_reloads_and_retries_on_conflict()
    {
        var log = NewInMemory();
        var ser = Serializer();
        Append(log, ser, "acct-1", new AccountOpened("alice"), expectedVersion: 0); // create-once

        // Two handlers both read version 1 and decide to deposit; only one can win at that version.
        var seen = log.StreamVersion("acct-1");
        Append(log, ser, "acct-1", new Deposited(100), expectedVersion: seen); // winner → version 2

        var loser = () => Append(log, ser, "acct-1", new Deposited(50), expectedVersion: seen); // stale
        loser.Should().Throw<ConcurrencyException>().Which.ActualStreamVersion.Should().Be(2);

        // The retry: reload the fresh version and re-apply — the canonical aggregate write path.
        Append(log, ser, "acct-1", new Deposited(50), expectedVersion: log.StreamVersion("acct-1")); // version 3

        var balance = new BalanceProjection(ser);
        new Replayer(log).Rebuild(balance);
        balance.Balance.Should().Be(150);
    }

    [Fact]
    public void A_catch_up_subscription_keeps_a_projection_current()
    {
        var log = NewInMemory();
        var ser = Serializer();
        var checkpoints = new InMemoryCheckpointStore();
        var balance = new BalanceProjection(ser);
        var pump = new CatchUpPump(log, checkpoints, pageSize: 2);

        Append(log, ser, "acct-1", new AccountOpened("alice"));
        Append(log, ser, "acct-1", new Deposited(100));
        pump.RunToHead(balance);
        balance.Balance.Should().Be(100);

        Append(log, ser, "acct-1", new Deposited(25)); // more events after the first catch-up
        pump.RunToHead(balance);

        balance.Balance.Should().Be(125);
        checkpoints.GetPosition(balance.Name).Should().Be(3);
    }

    [Fact]
    public void Snapshot_accelerated_startup_resumes_without_refolding_the_prefix()
    {
        var log = NewInMemory();
        var ser = Serializer();
        Append(log, ser, "acct-1", new AccountOpened("alice"));
        Append(log, ser, "acct-1", new Deposited(100));
        Append(log, ser, "acct-1", new Deposited(50)); // balance 150 @ seq 3

        var snapshots = new InMemorySnapshotStore();
        var live = new BalanceProjection(ser);
        new Replayer(log).Rebuild(live);
        snapshots.Save(new Snapshot { ProjectionName = live.Name, ThroughSequence = live.Position, State = live.CaptureState(), CreatedAt = Origin });

        Append(log, ser, "acct-1", new Withdrew(30)); // balance 120 @ seq 4

        // A "restart": a fresh projection resumes from the snapshot and folds only the tail (seq 4).
        var restarted = new BalanceProjection(ser);
        new Replayer(log).RebuildFromSnapshot(restarted, snapshots);

        restarted.Balance.Should().Be(120);
        restarted.Position.Should().Be(4);
        // A rebuild that ignored the snapshot and folded 1..4 would reach the same balance; only the applied
        // sequences tell a resume from a full refold.
        restarted.AppliedSequences.Should().Equal(4L);
    }

    [Fact]
    public void Time_travel_reconstructs_the_balance_as_of_a_past_point()
    {
        var log = NewInMemory();
        var ser = Serializer();
        Append(log, ser, "acct-1", new AccountOpened("alice"));
        Append(log, ser, "acct-1", new Deposited(100)); // seq 2: balance 100
        Append(log, ser, "acct-1", new Withdrew(40));   // seq 3: balance 60

        var asOf2 = new Replayer(log).RebuildEphemeral(() => new BalanceProjection(ser), throughSequence: 2);
        asOf2.Balance.Should().Be(100, "the state as of sequence 2, before the withdrawal");
    }

    [Fact]
    public void Schema_evolution_reads_a_pre_upgrade_event_as_the_current_shape()
    {
        var log = NewInMemory();

        // The v1 era: a registry where the old shape is the current kind, writes an event.
        var v1Ser = new EventSerializer(new EventKindRegistry().Register<AccountOpenedV1>("account.profile.v1"));
        Append(log, v1Ser, "acct-1", new AccountOpenedV1("alice"));

        // The v2 era: the upgraded registry keeps the old kind reading (revision) and upcasts to the new shape.
        var v2Ser = new EventSerializer(new EventKindRegistry()
            .RegisterCurrent<AccountOpenedV2>("account.profile.v2")
            .RegisterRevision<AccountOpenedV1>("account.profile.v1")
            .RegisterUpcaster<AccountOpenedV1, AccountOpenedV2>(v1 => new AccountOpenedV2(v1.Owner, "USD")));

        var env = log.ReadStream("acct-1").Single();
        v2Ser.DeserializePayload(env.Kind, env.Payload).Should().Be(new AccountOpenedV2("alice", "USD"));
    }

    [Fact]
    public void A_newer_producers_unknown_kind_is_read_forward_compatibly_never_breaking_the_fold()
    {
        var log = NewInMemory();

        // A newer producer writes a kind an older consumer has never seen.
        var newer = new EventSerializer(new EventKindRegistry().Register<AccountClosed>("account.closed.v2"));
        var current = Serializer();
        Append(log, current, "acct-1", new AccountOpened("alice"));
        Append(log, current, "acct-1", new Deposited(100));
        Append(log, newer, "acct-1", new AccountClosed());

        // The older consumer (no "account.closed.v2") reads it as RawUnknownEvent and its balance fold tolerates it.
        var balance = new BalanceProjection(current);
        new Replayer(log).Rebuild(balance);

        current.DeserializePayload(log.ReadStream("acct-1")[^1].Kind, log.ReadStream("acct-1")[^1].Payload)
            .Should().BeOfType<RawUnknownEvent>();
        balance.Balance.Should().Be(100, "the unknown event changed no balance and broke nothing");
        balance.Position.Should().Be(3, "the unknown event still advanced the fold position, so checkpoints progress");
    }

    [Fact]
    public void State_survives_a_restart_of_an_encrypted_store()
    {
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions { DataSource = path.DbFile, Password = "correct horse battery staple", Pooling = false };
        var ser = Serializer();

        using (var store = new SqliteEventStore(new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(), payloadKeyProvider: new InMemoryKeyProvider()))
        {
            Append(store, ser, "acct-1", new AccountOpened("alice"));
            Append(store, ser, "acct-1", new Deposited(250));
        }

        using var reopened = new SqliteEventStore(new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(), payloadKeyProvider: new InMemoryKeyProvider());
        var balance = new BalanceProjection(ser);
        new Replayer(reopened).Rebuild(balance);
        balance.Balance.Should().Be(250);
        reopened.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    public void Right_to_be_forgotten_shreds_one_account_and_the_read_model_tolerates_it()
    {
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator(), payloadKeyProvider: new InMemoryKeyProvider());
        var ser = Serializer();
        Append(temp.Store, ser, "alice", new AccountOpened("alice"));
        Append(temp.Store, ser, "alice", new Deposited(100));
        Append(temp.Store, ser, "bob", new AccountOpened("bob"));
        Append(temp.Store, ser, "bob", new Deposited(40));

        temp.Store.Maintenance.ShredStreamKey("alice"); // GDPR erase: destroy alice's data key

        // Alice's payloads are the marker; bob's are intact; the chain still verifies.
        var balance = new BalanceProjection(ser);
        new Replayer(temp.Store).Rebuild(balance);
        balance.Balance.Should().Be(40, "only bob's deposit still has readable meaning");
        temp.Store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    public void The_full_production_stack_supports_the_whole_workflow()
    {
        using var path = new TempDbPath();
        // File-backed + DB-encrypted + payload-encrypted + compressed + keyed tamper-evident chain — at once.
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Password = "pw", Pooling = false });
        using var store = new SqliteEventStore(
            factory, new ManualClock(Origin), new MonotonicIdGenerator(),
            new ZstdPayloadCodec(), compressionMinBytes: 64,
            chainKeyProvider: new InMemoryKeyProvider(), payloadKeyProvider: new InMemoryKeyProvider());
        var ser = Serializer();

        // The account events are 14-17 bytes, under the 64-byte threshold, so they are stored uncompressed. The
        // owner name makes the opening event several times the threshold and highly compressible, so the codec
        // runs on it and the whole pipeline (compress, then encrypt the payload) is exercised.
        var longOwner = new string('a', 200);
        Append(store, ser, "acct-1", new AccountOpened(longOwner));
        Append(store, ser, "acct-1", new Deposited(100));
        Append(store, ser, "acct-1", new Withdrew(40));

        var balance = new BalanceProjection(ser);
        new Replayer(store).Rebuild(balance);
        balance.Balance.Should().Be(60);
        store.VerifyIntegrity().IsValid.Should().BeTrue();
        ser.DeserializePayload(store.ReadBySequence(1)!.Kind, store.ReadBySequence(1)!.Payload)
            .Should().Be(new AccountOpened(longOwner));

        // The stored blob is the AES-GCM ciphertext of the codec output. Encryption only adds its nonce and tag, so
        // a blob shorter than the plaintext proves compression ran before encryption.
        var plaintextLength = System.Text.Encoding.UTF8.GetByteCount(ser.SerializePayload(new AccountOpened(longOwner)));
        SqliteRaw.ReadPayloadBlob(factory, 1).Length.Should().BeLessThan(plaintextLength);
    }

    // ── Domain support ──────────────────────────────────────────────────────────────────────────────────
    private sealed record AccountOpenedV1(string Owner) : IEvent;
    private sealed record AccountOpenedV2(string Owner, string Currency) : IEvent;

    /// <summary>A consumer read model: folds the account stream into a balance, deserializing via the serializer
    /// and tolerating the shredded marker (the contract ADR-0018 asks of consumers). Snapshotable for fast startup.</summary>
    private sealed class BalanceProjection(EventSerializer serializer) : IProjection, ISnapshotable
    {
        private readonly List<long> _applied = [];

        public string Name => "account.balance";
        public long Position { get; private set; }
        public long Balance { get; private set; }

        /// <summary>The sequences this instance folded, in order: a restore from a snapshot adds none.</summary>
        public IReadOnlyList<long> AppliedSequences => _applied;

        public void Reset()
        {
            Position = 0;
            Balance = 0;
            _applied.Clear();
        }

        public void Apply(EventEnvelope @event)
        {
            _applied.Add(@event.Sequence);
            Position = @event.Sequence;
            if (ShreddedPayload.IsShredded(@event.Payload))
                return; // the meaning was deliberately forgotten — skip, deterministically

            switch (serializer.DeserializePayload(@event.Kind, @event.Payload))
            {
                case Deposited d: Balance += d.Amount; break;
                case Withdrew w: Balance -= w.Amount; break;
                default: break; // AccountOpened / unknown kinds: no balance effect
            }
        }

        public byte[] CaptureState()
        {
            var state = new byte[16];
            BitConverter.TryWriteBytes(state.AsSpan(0, 8), Balance);
            BitConverter.TryWriteBytes(state.AsSpan(8, 8), Position);
            return state;
        }

        public void RestoreState(byte[] state)
        {
            Balance = BitConverter.ToInt64(state, 0);
            Position = BitConverter.ToInt64(state, 8);
        }
    }
}
