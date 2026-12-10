using Metatron.Maintenance;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The shared arrangement for the bounded rolling rewrite tests (Metatron ADR-0086): seeding, the full verification a
/// finished or stopped walk must pass, reading the re-chain marker's break out of band, and stopping a walk between two
/// committed transactions so a re-chain is left in progress.
/// </summary>
internal static class RollingRewrite
{
    internal static readonly DateTimeOffset Origin = new(2026, 9, 13, 12, 0, 0, TimeSpan.Zero);

    internal static EventData Data(string stream, int n) => new()
    {
        StreamId = stream,
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 3,
    };

    internal static PayloadRewriteOptions Rows(int maxRows) => new() { MaxRowsPerTransaction = maxRows, MaxTransactionDuration = Timeout.InfiniteTimeSpan };

    internal static string Shaped(long sequence) => $$"""{"shaped":{{sequence}},"pad":"{{new string('x', (int)(sequence % 9) * 11)}}"}""";

    internal static void Seed(SqliteEventStore store, int count)
    {
        for (var i = 1; i <= count; i++)
            store.Append(Data($"s{i % 3}", i));
    }

    internal static void ShouldVerify(SqliteEventStore store, string because)
    {
        var report = store.VerifyIntegrity();
        report.IsValid.Should().BeTrue($"{because} (failure: {report.Failure})");
        store.VerifyHead().IsIntact.Should().BeTrue(because);
    }

    internal static long? BreakSequence(SqliteConnectionFactory factory)
    {
        using var connection = factory.Open();
        using var cmd = connection.CreateCommand();
        // The single-row re-chain marker table; no row means no re-chain is in progress.
        cmd.CommandText = "SELECT break_sequence FROM chain_rechain WHERE id = 1;";
        return cmd.ExecuteScalar() is long sequence ? sequence : null;
    }

    // Runs RewritePayloads and stops it (via a simulated failure) after `windows` committed transactions, leaving a
    // re-chain in progress. Returns the progress committed before the stop.
    internal static PayloadRewriteProgress StopAfter(SqliteEventStore store, IEnumerable<PayloadRewrite> rewrites, PayloadRewriteOptions options, int windows)
    {
        PayloadRewriteProgress? last = null;
        var act = () => store.Maintenance.RewritePayloads(rewrites, options, new SyncProgress(p =>
        {
            last = p;
            if (p.CommittedTransactions == windows)
                throw new StopHereException();
        }));
        act.Should().Throw<StopHereException>();
        return last!;
    }

    // IProgress that reports synchronously on the calling thread (Progress<T> posts to a context asynchronously, which
    // would let assertions race the walk).
    internal sealed class SyncProgress(Action<PayloadRewriteProgress> onReport) : IProgress<PayloadRewriteProgress>
    {
        public void Report(PayloadRewriteProgress value) => onReport(value);
    }

    private sealed class StopHereException : Exception
    {
        public StopHereException()
            : base("Test stop: simulates a failure between two committed transactions.")
        {
        }

        public StopHereException(string message)
            : base(message)
        {
        }

        public StopHereException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }
}

/// <summary>A store on its own temp file, exposing the factory for raw out-of-band SQL and opening further instances on it.</summary>
internal sealed class RollingRewriteDb : IDisposable
{
    private readonly TempDbPath _path = new();
    private readonly IKeyProvider? _chainKey;
    private readonly IKeyProvider? _payloadKey;
    private readonly IPayloadCodec? _codec;
    private int _opens;

    public RollingRewriteDb(IKeyProvider? chainKey = null, IKeyProvider? payloadKey = null, IPayloadCodec? codec = null, string? password = null)
    {
        _chainKey = chainKey;
        _payloadKey = payloadKey;
        _codec = codec;
        Factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = _path.DbFile,
            Password = password,
            Pooling = false,
            AllowUnencryptedAtRest = password is null,
        });
        Store = Open();
    }

    public SqliteConnectionFactory Factory { get; }

    public SqliteEventStore Store { get; private set; }

    public string DbFile => _path.DbFile;

    // A fresh instance on the same file (distinct id prefix, so its appends never collide with the first's ids).
    public SqliteEventStore Open() => new(
        Factory, new ManualClock(RollingRewrite.Origin), new MonotonicIdGenerator($"i{++_opens}-"), _codec, compressionMinBytes: 64,
        chainKeyProvider: _chainKey, payloadKeyProvider: _payloadKey);

    public void Reopen()
    {
        Store.Dispose();
        Store = Open();
    }

    public void Dispose()
    {
        Store.Dispose();
        _path.Dispose();
    }
}
