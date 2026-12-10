using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Configurable journaling + the network-filesystem WAL guard (ADR-0028). The journal/locking/mmap pragmas flow
/// through to every opened connection; a rollback-mode + Exclusive store round-trips and verifies; the
/// tamper-evident chain is byte-identical across every journal mode (it hashes the STORED bytes, which the
/// journal mode does not change); and the WAL-on-network guard refuses by default, warns on opt-out, and never
/// fires for a non-WAL mode or a local path. The network branches use the internal NetworkProbeForTests seam so
/// they are deterministic and cross-platform without a real network mount.
/// </summary>
public sealed class JournalModeAndGuardTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int i) => new()
    {
        StreamId = "s",
        Kind = "k.v1",
        Payload = $$"""{"i":{{i}}}""",
        SchemaVersion = 1,
    };

    private static long PragmaLong(SqliteDatabaseOptions options, string pragma) =>
        SqliteRaw.PragmaInt64(new SqliteConnectionFactory(options), pragma);

    private static string PragmaText(SqliteDatabaseOptions options, string pragma) =>
        SqliteRaw.PragmaText(new SqliteConnectionFactory(options), pragma);

    // --- the journal / locking / mmap pragmas flow through to the connection ---

    [Theory]
    [InlineData(SqliteJournalMode.Wal, "wal")]
    [InlineData(SqliteJournalMode.Delete, "delete")]
    [InlineData(SqliteJournalMode.Truncate, "truncate")]
    [InlineData(SqliteJournalMode.Memory, "memory")]
    public void JournalMode_flows_through_to_the_pragma(SqliteJournalMode mode, string expected)
    {
        using var path = new TempDbPath();
        PragmaText(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true, JournalMode = mode }, "PRAGMA journal_mode;")
            .Should().Be(expected);
    }

    [Theory]
    [InlineData(SqliteLockingMode.Normal, "normal")]
    [InlineData(SqliteLockingMode.Exclusive, "exclusive")]
    public void LockingMode_flows_through_to_the_pragma(SqliteLockingMode mode, string expected)
    {
        using var path = new TempDbPath();
        // A rollback journal so Exclusive locking is observed cleanly (WAL + Exclusive has special no-shm behavior).
        PragmaText(
            new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true, JournalMode = SqliteJournalMode.Truncate, LockingMode = mode },
            "PRAGMA locking_mode;").Should().Be(expected);
    }

    [Fact]
    public void MmapSize_flows_through_when_set_and_disables_at_zero()
    {
        using var path1 = new TempDbPath();
        const long requested = 4 * 1024 * 1024;
        PragmaLong(new SqliteDatabaseOptions { DataSource = path1.DbFile, Pooling = false, AllowUnencryptedAtRest = true, MmapSize = requested }, "PRAGMA mmap_size;")
            .Should().Be(requested, "an explicit MmapSize must reach PRAGMA mmap_size");

        using var path2 = new TempDbPath();
        PragmaLong(new SqliteDatabaseOptions { DataSource = path2.DbFile, Pooling = false, AllowUnencryptedAtRest = true, MmapSize = 0 }, "PRAGMA mmap_size;")
            .Should().Be(0, "MmapSize = 0 disables memory-mapping");
    }

    [Fact]
    public void BusyTimeout_default_and_explicit_value_reach_the_connection()
    {
        // The contention budget is pinned EXPLICITLY on every connection (not left to the
        // driver's implicit command-timeout retry) and is consumer-tunable. The terminal-busy -> typed
        // StoreBusyException translation (ADR-0062) is proven deterministically in StoreBusyExceptionTests
        // (busy_timeout = 0 so a contended write fails fast); this verifies the PRAGMA value is applied.
        using var pathDefault = new TempDbPath();
        PragmaLong(new SqliteDatabaseOptions { DataSource = pathDefault.DbFile, Pooling = false, AllowUnencryptedAtRest = true }, "PRAGMA busy_timeout;")
            .Should().Be(30000, "the default BusyTimeoutMs is pinned on the connection");

        using var pathExplicit = new TempDbPath();
        PragmaLong(new SqliteDatabaseOptions { DataSource = pathExplicit.DbFile, Pooling = false, AllowUnencryptedAtRest = true, BusyTimeoutMs = 1234 }, "PRAGMA busy_timeout;")
            .Should().Be(1234, "an explicit BusyTimeoutMs must reach PRAGMA busy_timeout");
    }

    [Fact]
    public void A_negative_BusyTimeoutMs_is_refused()
    {
        var act = () => new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = ":memory:",
            BusyTimeoutMs = -1,
        });
        act.Should().Throw<ArgumentException>("a negative busy-timeout is nonsensical and must fail loud at construction")
            .WithMessage("BusyTimeoutMs must be non-negative (milliseconds).*")
            .WithParameterName("options");
    }

    [Theory]
    [InlineData("synchronous 9", "Synchronous must be a defined SqliteSynchronous value; 9 is not one.*")]
    [InlineData("journal mode 7", "JournalMode must be a defined SqliteJournalMode value; 7 is not one.*")]
    [InlineData("locking mode 5", "LockingMode must be a defined SqliteLockingMode value; 5 is not one.*")]
    [InlineData("data key cache capacity 0", "DataKeyCacheCapacity must be positive*")]
    [InlineData("data key cache capacity -1", "DataKeyCacheCapacity must be positive*")]
    public void An_undefined_enum_value_or_a_non_positive_key_cache_capacity_is_refused_naming_the_option(string invalid, string message)
    {
        // A cast integer outside an enum would otherwise map silently to a default pragma (and an undefined journal
        // mode would skip the WAL network guard), and a key cache with no room cannot hold the key it just unwrapped.
        var options = invalid switch
        {
            "synchronous 9" => new SqliteDatabaseOptions { DataSource = ":memory:", Synchronous = (SqliteSynchronous)9 },
            "journal mode 7" => new SqliteDatabaseOptions { DataSource = ":memory:", JournalMode = (SqliteJournalMode)7 },
            "locking mode 5" => new SqliteDatabaseOptions { DataSource = ":memory:", LockingMode = (SqliteLockingMode)5 },
            "data key cache capacity 0" => new SqliteDatabaseOptions { DataSource = ":memory:", DataKeyCacheCapacity = 0 },
            "data key cache capacity -1" => new SqliteDatabaseOptions { DataSource = ":memory:", DataKeyCacheCapacity = -1 },
            _ => throw new ArgumentOutOfRangeException(nameof(invalid), invalid, "Unknown invalid-option case."),
        };

        var act = () => new SqliteConnectionFactory(options);

        act.Should().Throw<ArgumentException>().WithMessage(message).WithParameterName("options");
    }

    // --- a rollback-mode + Exclusive store round-trips and verifies (the network-share profile) ---

    [Fact]
    public void Truncate_journal_with_exclusive_locking_round_trips_and_verifies()
    {
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            JournalMode = SqliteJournalMode.Truncate,
            LockingMode = SqliteLockingMode.Exclusive,
        });
        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: new InMemoryKeyProvider());

        store.Append(Data(1));
        store.Append(Data(2));
        store.Append(Data(3));

        store.ReadFrom(0).Select(e => e.Payload).Should().Equal(Data(1).Payload, Data(2).Payload, Data(3).Payload);
        var report = store.VerifyIntegrity();
        report.IsValid.Should().BeTrue(report.Failure);
        report.CheckedCount.Should().Be(3);
    }

    // --- the chain is byte-identical across every journal mode (metamorphic) ---

    [Fact]
    [Trait("Category", "Release")] // 11 s on the Mac, suite of 2026-11-09
    public void The_hash_chain_is_byte_identical_across_journal_modes()
    {
        // Same events + same chain key under each journal mode must yield the SAME head chain hash and a valid
        // chain — the chain is computed over the STORED bytes, which the journal mode does not change.
        var keys = new InMemoryKeyProvider();
        var modes = new[] { SqliteJournalMode.Wal, SqliteJournalMode.Delete, SqliteJournalMode.Truncate, SqliteJournalMode.Memory };
        var headHashes = new List<byte[]>();

        foreach (var mode in modes)
        {
            using var path = new TempDbPath();
            var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true, JournalMode = mode });
            using (var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: keys))
            {
                for (var i = 1; i <= 5; i++)
                    store.Append(Data(i));
                store.VerifyIntegrity().IsValid.Should().BeTrue($"the chain must verify under {mode}");
            }

            using var connection = factory.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT chain_hash FROM events ORDER BY sequence DESC LIMIT 1;";
            headHashes.Add((byte[])cmd.ExecuteScalar()!);
        }

        foreach (var hash in headHashes)
            hash.Should().Equal(headHashes[0], "the head chain hash must be identical regardless of journal mode");
    }

    // --- the network-filesystem WAL guard (deterministic via the internal NetworkProbeForTests seam) ---

    [Fact]
    public void Wal_on_a_network_filesystem_is_refused_with_an_actionable_error()
    {
        using var path = new TempDbPath();
        var act = () => new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            JournalMode = SqliteJournalMode.Wal,
            NetworkProbeForTests = _ => NetworkProbeResult.Network,
        });
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*network filesystem*")
            .WithMessage("*Truncate*")
            .WithMessage("*Exclusive*")
            .WithMessage("*AllowWalOnNetworkFilesystem*");
    }

    [Fact]
    public void A_read_only_open_on_a_network_filesystem_is_refused_whatever_journal_mode_it_names()
    {
        // A read-only connection uses the mode the file has, so naming a rollback mode must not get past the guard.
        using var path = new TempDbPath();
        var act = () => new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            ReadOnly = true,
            JournalMode = SqliteJournalMode.Delete,
            NetworkProbeForTests = _ => NetworkProbeResult.Network,
        });
        act.Should().Throw<StoreOpenException>().Which.Failure.Should().Be(StoreOpenFailure.NetworkFilesystem);
    }

    [Fact]
    public void Wal_on_a_network_filesystem_can_be_opted_into_with_a_hard_warning()
    {
        using var path = new TempDbPath();
        var sink = new InMemoryLogSink();

        // Opt out of the refusal: construction must NOT throw, and a Warning must be emitted via the sink.
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            JournalMode = SqliteJournalMode.Wal,
            AllowWalOnNetworkFilesystem = true,
            LogSink = sink,
            NetworkProbeForTests = _ => NetworkProbeResult.Network,
        });
        using var connection = factory.Open(); // proves it really opens (the local temp path is fine)

        sink.Entries.Should().ContainSingle(e =>
            e.Level == LogLevel.Warning && e.Message.Contains("network filesystem", StringComparison.Ordinal));
    }

    [Fact]
    public void The_guard_does_not_fire_for_a_non_wal_journal_mode_on_a_network_path()
    {
        using var path = new TempDbPath();
        // Truncate is safe on a network filesystem, so a "network" path must NOT be refused.
        var act = () => new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            JournalMode = SqliteJournalMode.Truncate,
            NetworkProbeForTests = _ => NetworkProbeResult.Network,
        });
        act.Should().NotThrow();
    }

    [Fact]
    public void The_guard_does_not_fire_for_a_local_path()
    {
        using var path = new TempDbPath();
        var act = () => new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            JournalMode = SqliteJournalMode.Wal,
            NetworkProbeForTests = _ => NetworkProbeResult.Local,
        });
        act.Should().NotThrow();
    }

    // --- ADR-0045: an INDETERMINATE probe (the detector errored) fails OPEN by default, CLOSED on opt-in ---

    [Fact]
    public void An_indeterminate_probe_proceeds_by_default_so_a_detection_hiccup_never_blocks_a_local_store()
    {
        using var path = new TempDbPath();
        var sink = new InMemoryLogSink();

        // Default (FailClosedOnNetworkProbeError = false): an unprobeable path is treated as local and WAL opens,
        // but the uncertainty is surfaced as a Warning so an operator can notice and opt into strict mode.
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            JournalMode = SqliteJournalMode.Wal,
            LogSink = sink,
            NetworkProbeForTests = _ => NetworkProbeResult.Indeterminate,
        });
        using var connection = factory.Open(); // really opens — fail-open

        sink.Entries.Should().ContainSingle(e =>
            e.Level == LogLevel.Warning && e.Message.Contains("could not", StringComparison.Ordinal));
    }

    [Fact]
    public void An_indeterminate_probe_is_refused_when_fail_closed_on_probe_error_is_opted_in()
    {
        using var path = new TempDbPath();

        // ADR-0045 strict mode: WAL on an unprobeable path is REFUSED with an actionable error (it could be a hidden
        // network mount the managed probe can't classify, and a silently-corrupting WAL is unacceptable).
        var act = () => new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            JournalMode = SqliteJournalMode.Wal,
            FailClosedOnNetworkProbeError = true,
            NetworkProbeForTests = _ => NetworkProbeResult.Indeterminate,
        });
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*could not determine*")
            .WithMessage("*FailClosedOnNetworkProbeError*")
            .WithMessage("*Truncate*")
            .WithMessage("*AllowWalOnNetworkFilesystem*");
    }

    [Fact]
    public void An_indeterminate_probe_in_strict_mode_can_still_be_opted_through_with_allow_wal()
    {
        using var path = new TempDbPath();

        // Strict mode AND AllowWalOnNetworkFilesystem: the explicit at-your-own-risk override wins over the
        // fail-closed-on-uncertainty default, so construction proceeds.
        var act = () => new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            JournalMode = SqliteJournalMode.Wal,
            FailClosedOnNetworkProbeError = true,
            AllowWalOnNetworkFilesystem = true,
            NetworkProbeForTests = _ => NetworkProbeResult.Indeterminate,
        });
        act.Should().NotThrow();
    }

    [Fact]
    public void An_indeterminate_probe_does_not_fire_for_a_non_wal_journal_mode()
    {
        using var path = new TempDbPath();
        // Truncate is safe on a network share, so even strict mode + an indeterminate probe must NOT refuse it.
        var act = () => new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            JournalMode = SqliteJournalMode.Truncate,
            FailClosedOnNetworkProbeError = true,
            NetworkProbeForTests = _ => NetworkProbeResult.Indeterminate,
        });
        act.Should().NotThrow();
    }

    [Fact]
    public void A_memory_database_classifies_as_local_never_indeterminate()
    {
        // The real classifier (no test seam) on the detectable cases: :memory: is definitively local — it must
        // never be Indeterminate (which would make strict mode refuse an in-memory store).
        NetworkFilesystem.IsLikelyNetwork(":memory:", out _).Should().Be(NetworkProbeResult.Local);
        NetworkFilesystem.IsLikelyNetwork("", out _).Should().Be(NetworkProbeResult.Local);
    }

    [Fact]
    public void A_local_temp_path_classifies_as_local_under_the_real_probe()
    {
        // The real classifier on a genuine local temp file must return Local (the detectable-local case), so a
        // normal local store is never refused even in strict mode.
        using var path = new TempDbPath();
        NetworkFilesystem.IsLikelyNetwork(path.DbFile, out _).Should().Be(NetworkProbeResult.Local);
    }

    // --- the network-format classification (pure, cross-platform) ---

    [Theory]
    [InlineData("nfs")]
    [InlineData("nfs4")]
    [InlineData("cifs")]
    [InlineData("smb")]
    [InlineData("smbfs")]
    [InlineData("SMBFS")] // case-insensitive
    [InlineData("smb2")]
    [InlineData("smb3")]
    [InlineData("afpfs")]
    [InlineData("9p")]
    [InlineData("ncpfs")]
    [InlineData("glusterfs")]
    [InlineData("ceph")]
    [InlineData("davfs")]
    [InlineData("fuse.sshfs")]
    [InlineData("fuse.cifs")]
    [InlineData("fuse.smbnetfs")]
    public void Known_network_formats_are_classified_as_network(string format) =>
        NetworkFilesystem.IsNetworkFormat(format).Should().BeTrue();

    [Theory]
    [InlineData("ext4")]
    [InlineData("xfs")]
    [InlineData("btrfs")]
    [InlineData("apfs")]
    [InlineData("ntfs")]
    [InlineData("tmpfs")]
    [InlineData("")]
    [InlineData(null)]
    public void Local_formats_are_not_classified_as_network(string? format) =>
        NetworkFilesystem.IsNetworkFormat(format).Should().BeFalse();
}
