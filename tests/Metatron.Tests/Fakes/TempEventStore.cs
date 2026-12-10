using Metatron.Sqlite;

namespace Metatron.Tests.Fakes;

/// <summary>
/// A <see cref="SqliteEventStore"/> backed by a throwaway temp-file database (pooling disabled so the file
/// unlocks on dispose). Optionally encrypted with a passphrase and/or compressed with a payload codec.
/// </summary>
internal sealed class TempEventStore : IDisposable
{
    private readonly TempDbPath _path = new();

    public SqliteEventStore Store { get; }

    /// <summary>The temp database file path, for tests that inspect on-disk sidecars or archive segments.</summary>
    public string DbFile => _path.DbFile;

    public TempEventStore(
        IClock clock,
        IIdGenerator ids,
        string? password = null,
        IPayloadCodec? codec = null,
        int? compressionMinBytes = null,
        IEventNotifier? notifier = null,
        IKeyProvider? chainKeyProvider = null,
        IKeyProvider? payloadKeyProvider = null)
    {
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = _path.DbFile,
            Password = password,
            Pooling = false,
            // This is a throwaway temp-file store; when no passphrase is supplied the test is deliberately
            // exercising the unencrypted path, so opt in explicitly to the plaintext-at-rest guard (ADR-0035).
            AllowUnencryptedAtRest = password is null,
        });
        // Without an explicit threshold the store's own default applies, so the fixture runs the configuration a consumer
        // gets rather than a copy of that default that could drift from it.
        Store = compressionMinBytes is { } minBytes
            ? new SqliteEventStore(factory, clock, ids, codec, minBytes, notifier, chainKeyProvider, payloadKeyProvider)
            : new SqliteEventStore(factory, clock, ids, codec, notifier: notifier, chainKeyProvider: chainKeyProvider, payloadKeyProvider: payloadKeyProvider);
    }

    public void Dispose()
    {
        Store.Dispose();
        _path.Dispose();
    }
}
