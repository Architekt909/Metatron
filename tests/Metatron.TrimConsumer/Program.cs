using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Metatron;
using Metatron.Security;
using Metatron.Serialization;
using Metatron.Sqlite;

namespace Metatron.TrimConsumer;

// --- Consumer event types: opaque to Metatron, implement the IEvent marker (ADR-0001). ---
internal sealed record AccountOpened(string Owner) : IEvent;
internal sealed record MoneyDeposited(decimal Amount) : IEvent;
internal sealed record MoneyWithdrawn(decimal Amount) : IEvent;

// --- The trim-safe consumer pattern: a SOURCE-GENERATED context for the consumer's OWN payload types.
// At runtime the EventSerializer resolves these via this context (no reflection), so a trimmed binary keeps
// the metadata it needs. This is exactly what Metatron's [RequiresUnreferencedCode] guidance asks for. ---
[JsonSerializable(typeof(AccountOpened))]
[JsonSerializable(typeof(MoneyDeposited))]
[JsonSerializable(typeof(MoneyWithdrawn))]
internal sealed partial class ConsumerJsonContext : JsonSerializerContext;

// --- Two contexts Freeze(context) refuses by the generation attributes on their own types: a setting, and a
// serialization-only root. The trimmed and NativeAOT binaries must refuse them as the unit suite does. ---
[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
[JsonSerializable(typeof(AccountOpened))]
internal sealed partial class EnumNamesJsonContext : JsonSerializerContext;

[JsonSerializable(typeof(AccountOpened), GenerationMode = JsonSourceGenerationMode.Serialization)]
internal sealed partial class WriteOnlyJsonContext : JsonSerializerContext;

// --- Tiny real ports a shipped consumer supplies (the core bans wall-clock/Guid; a consumer app may use them). ---
internal sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

internal sealed class GuidIdGenerator : IIdGenerator
{
    public string NewId() => Guid.NewGuid().ToString("N");
}

internal static class Program
{
    private static int Main()
    {
        var dir = Path.Combine(Path.GetTempPath(), "metatron-trim-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbFile = Path.Combine(dir, "store.db");
        try
        {
            Run(dbFile, dir);
            Console.WriteLine("TRIM-CONSUMER OK");
            return 0;
        }
        catch (Exception ex)
        {
            // Loud, typed failure including any runtime "type not found" the trimmer might have caused.
            Console.Error.WriteLine("TRIM-CONSUMER FAIL: " + ex);
            return 1;
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort cleanup */ }
        }
    }

    private static void Run(string dbFile, string keyDir)
    {
        // Encrypted at rest on every axis a real consumer cares about: DB-file password (e_sqlite3mc),
        // per-stream payload encryption, and a keyed (HMAC) tamper-evident chain. UnprotectedFileKeyProvider
        // is cross-platform and needs no OS keystore, so the harness runs identically on every CI box.
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = dbFile,
            Password = "trim-consumer-passphrase",
            Pooling = false,
        });
        var keys = new UnprotectedFileKeyProvider(keyDir);

        // The first-class trim/AOT-safe serializer (ADR-0055): SourceGenerated wires the SOURCE-GENERATED context
        // as the resolver and VALIDATES up front that it covers every registered kind, so payloads resolve via
        // generated metadata (no reflection) and a missing kind fails at startup, not as a runtime trim failure.
        var serializer = EventSerializer.SourceGenerated(
            new EventKindRegistry()
                .Register<AccountOpened>("trim.account.opened.v1")
                .Register<MoneyDeposited>("trim.money.deposited.v1")
                .Register<MoneyWithdrawn>("trim.money.withdrawn.v1"),
            ConsumerJsonContext.Default);

        CheckRefused(EnumNamesJsonContext.Default);
        CheckRefused(WriteOnlyJsonContext.Default);

        const string stream = "acct-1";
        const decimal expectedBalance = 120m; // 100 + 50 - 30

        using (var store = new SqliteEventStore(factory, new SystemClock(), new GuidIdGenerator(),
                   chainKeyProvider: keys, payloadKeyProvider: keys))
        {
            Append(store, serializer, stream, new AccountOpened("alice"));
            Append(store, serializer, stream, new MoneyDeposited(100m));
            Append(store, serializer, stream, new MoneyDeposited(50m));
            Append(store, serializer, stream, new MoneyWithdrawn(30m));

            // Replay/fold from the encrypted store, deserializing each payload back to the typed event —
            // this is the path the trimmer is most likely to break if reflection metadata were stripped.
            decimal balance = 0m;
            var opened = 0;
            foreach (var env in store.ReadFrom(0))
            {
                switch (Deserialize(serializer, env.Kind, env.Payload))
                {
                    case AccountOpened: opened++; break;
                    case MoneyDeposited d: balance += d.Amount; break;
                    case MoneyWithdrawn w: balance -= w.Amount; break;
                    default: throw new InvalidOperationException("unexpected kind on replay: " + env.Kind);
                }
            }

            Check(opened == 1, "expected exactly one AccountOpened, got " + opened);
            Check(balance == expectedBalance, $"replay balance {balance} != {expectedBalance}");

            var report = store.VerifyIntegrity();
            Check(report.IsValid, "hash chain invalid: " + report.Failure);
            Check(report.CheckedCount == 4, "VerifyIntegrity checked " + report.CheckedCount + " != 4");
        }

        // Reopen the encrypted DB fresh: proves the trimmed binary can decrypt + re-verify after a restart.
        using (var reopened = new SqliteEventStore(factory, new SystemClock(), new GuidIdGenerator(),
                   chainKeyProvider: keys, payloadKeyProvider: keys))
        {
            Check(reopened.VerifyIntegrity().IsValid, "post-restart integrity verification failed");
            Check(reopened.ReadFrom(0).Count == 4, "post-restart read count != 4");
        }

        // Forward-compat under trimming/AOT (ADR-0001/0002): an UNREGISTERED kind must deserialize to
        // RawUnknownEvent with its JSON preserved verbatim. This drives the deserialize path for a kind the
        // source-gen context does NOT cover, proving the trimmed/AOT binary still round-trips unknowns losslessly.
        var unknown = Deserialize(serializer, "trim.future.telemetry.v9", """{"cpu":0.87,"tags":["hot"]}""");
        Check(unknown is RawUnknownEvent { RawJson: """{"cpu":0.87,"tags":["hot"]}""" },
            "an unknown kind did not round-trip to RawUnknownEvent with verbatim JSON under trimming/AOT");

        // Crypto-shredding under trimming/AOT (ADR-0018): destroy a stream's per-stream data key, then prove
        // its payloads read back as the DEFINED shredded marker, a fresh append to the shredded scope is refused,
        // and the tamper-evident chain still verifies (it hashes the stored ciphertext, which shred never touches).
        // This exercises AES-GCM per-stream key-wrap + the maintenance door through the trimmed/AOT binary.
        using (var forget = new SqliteEventStore(factory, new SystemClock(), new GuidIdGenerator(),
                   chainKeyProvider: keys, payloadKeyProvider: keys))
        {
            const string secret = "secret-1";
            Append(forget, serializer, secret, new AccountOpened("to-be-forgotten"));
            forget.Maintenance.ShredStreamKey(secret);

            var shredded = forget.ReadStream(secret);
            Check(shredded.Count == 1 && shredded.All(e => ShreddedPayload.IsShredded(e.Payload)),
                "crypto-shred did not produce the defined shredded marker for the forgotten stream");

            var appendRefused = false;
            try { Append(forget, serializer, secret, new MoneyDeposited(1m)); }
            // The refusal names the shred: an unrelated InvalidOperationException (a closed store, a bad kind) is not it.
            catch (InvalidOperationException ex) when (ex.Message.Contains("crypto-shredded", StringComparison.Ordinal)) { appendRefused = true; }
            Check(appendRefused, "a fresh append to a crypto-shredded stream was not refused as one");

            Check(forget.VerifyIntegrity().IsValid, "the chain failed to verify after crypto-shred");
        }
    }

    // The open-payload seam is reflective BY DESIGN (consumer types are runtime-open, ADR-0001). It is
    // trim-SAFE here because ConsumerJsonContext (source-gen) covers every kind registered above, so no
    // runtime reflection metadata is needed. The justified suppression IS the documented consumer pattern.
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "EventSerializer.SourceGenerated validated that ConsumerJsonContext covers every registered kind; resolution is via that context, not reflection.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "EventSerializer.SourceGenerated validated that ConsumerJsonContext covers every registered kind; resolution is via that context, not reflection.")]
    private static void Append(SqliteEventStore store, IEventSerializer serializer, string stream, IEvent ev) =>
        store.Append(new EventData
        {
            StreamId = stream,
            Kind = serializer.KindOf(ev),
            Payload = serializer.SerializePayload(ev),
            SchemaVersion = 1,
        });

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "EventSerializer.SourceGenerated validated that ConsumerJsonContext covers every registered kind; resolution is via that context, not reflection.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "EventSerializer.SourceGenerated validated that ConsumerJsonContext covers every registered kind; resolution is via that context, not reflection.")]
    private static IEvent Deserialize(IEventSerializer serializer, string kind, string payload) =>
        serializer.DeserializePayload(kind, payload);

    // Freeze(context) reads the refusal from the context type's generation attributes, so this binary must still hold them.
    private static void CheckRefused(JsonSerializerContext context)
    {
        var refused = false;
        try { EventSerializer.SourceGenerated(new EventKindRegistry().Register<AccountOpened>("trim.account.opened.v1"), context); }
        catch (ArgumentException ex) when (ex.ParamName == "context") { refused = true; }
        Check(refused, $"Freeze(context) did not refuse {context.GetType().Name} under trimming/AOT");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
