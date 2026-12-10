using System.Diagnostics;
using System.Globalization;
using System.Text;
using Metatron;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Microsoft.Data.Sqlite;

namespace Metatron.Tests;

/// <summary>
/// The in-place migration of an encrypted event store to a raw file key (Metatron ADR-0102): it changes only the file
/// layer, preserves every stored byte of the log, excludes every other connection for its whole length, and survives
/// being killed at any point without losing a committed event.
/// </summary>
public sealed class RawKeyMigrationTests
{
    private static readonly DateTimeOffset Origin = new(2026, 11, 9, 0, 0, 0, TimeSpan.Zero);
    private const string Password = "old-ledger-passphrase";
    private static readonly byte[] NewKey = Enumerable.Range(0, 32).Select(i => (byte)(255 - (i * 5))).ToArray();
    private static readonly byte[] OtherKey = Enumerable.Range(0, 32).Select(i => (byte)(i * 3 + 1)).ToArray();

    // The killed log is large enough that each step of its migration outlasts the kill: about 20 MB.
    private const int KilledLogEvents = 20_000;
    private const int KilledLogPadBytes = 1000;

    // More than the one-page journal the switch out of WAL writes, so a journal this long is the re-encryption's.
    private const long RekeyJournalBytes = 64 * 1024;

    // The steps of the migration a kill is aimed at, each read from the files on disk.
    private enum KillPoint
    {
        BeforeTheRewrite,
        WhileHashingTheLog,
        AsTheJournalAppears,
        InsideTheReEncryption,
        AtTheEndOfTheReEncryption,
        AfterTheRekeyCommitted,
    }

    private static EventData Ev(string stream, string payload, string? idempotencyKey = null) =>
        new() { StreamId = stream, Kind = "ledger.entry.v1", Payload = payload, SchemaVersion = 3, IdempotencyKey = idempotencyKey };

    private static SqliteDatabaseOptions PasswordOptions(string path, string password = Password) =>
        new() { DataSource = path, Password = password, Pooling = false };

    private static SqliteDatabaseOptions RawOptions(string path, byte[]? key = null) =>
        new() { DataSource = path, RawKey = key ?? NewKey, Pooling = false };

    private static SqliteEventStore Store(SqliteDatabaseOptions options, TestKeyVault? vault = null, IPayloadCodec? codec = null) =>
        new(new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadCodec: codec, compressionMinBytes: 64,
            chainKeyProvider: vault?.NonRevocable(), payloadKeyProvider: vault?.NonRevocable());

    [Fact]
    public async Task Migration_preserves_every_event_the_chain_and_a_byte_identical_replay()
    {
        // Cases C1/C5: a real ledger with every kind of state a rewrite could disturb.
        using var path = new TempDbPath();
        var vault = new TestKeyVault("v1");
        var codec = new ZstdPayloadCodec();
        var big = $$"""{"blob":"{{new string('b', 300)}}"}""";

        IReadOnlyList<EventEnvelope> before;
        string rawRowsBefore;
        using (var store = Store(PasswordOptions(path.DbFile), vault, codec))
        {
            store.Append(Ev("alpha", """{"n":1}"""));
            store.Append(Ev("beta", """{"n":2}""", idempotencyKey: "pay-1"));
            store.Append(Ev("alpha", big));
            store.Append(Ev("gamma", """{"n":4}"""));
            store.Append(Ev("to-shred", """{"pii":"secret"}"""));
            store.Append(Ev("alpha", """{"n":6}"""));
            store.Maintenance.ShredStreamKey("to-shred");
            store.Maintenance.TruncateBelow(keepFromSequence: 2, coveredThroughSequence: 1);
            before = store.ReadFrom(0);
        }

        rawRowsBefore = RawRowDump(new SqliteConnectionFactory(PasswordOptions(path.DbFile)));

        var result = await SqliteEventStore.MigrateToRawKeyAsync(PasswordOptions(path.DbFile), NewKey);

        result.Performed.Should().BeTrue();
        result.HeadSequence.Should().Be(6);
        result.EventCount.Should().Be(5, "the truncated prefix stays gone and nothing else moves");
        result.StreamKeysRewrapped.Should().Be(0, "a file-key migration never touches the per-stream wrapped keys");

        // Every stored byte is unchanged: chain hashes, wrapped keys, the idempotency keys, sequences.
        RawRowDump(new SqliteConnectionFactory(RawOptions(path.DbFile))).Should().Be(rawRowsBefore);

        using (var reopened = Store(RawOptions(path.DbFile), vault, codec))
        {
            reopened.VerifyIntegrity().IsValid.Should().BeTrue("the chain must verify untouched under the raw key");
            reopened.ReadFrom(0).Should().Equal(before, "replay is byte-identical across the migration");

            // A retried idempotent append still resolves to the original event, not a new sequence.
            var retried = reopened.Append(Ev("beta", """{"n":2}""", idempotencyKey: "pay-1"));
            retried.Sequence.Should().Be(2, "the idempotency key survived the migration");
        }

        // The log is back in the journal mode it had, and the old passphrase no longer opens it.
        File.Exists(path.DbFile + "-journal").Should().BeFalse();
        var openOld = () => Store(PasswordOptions(path.DbFile));
        openOld.Should().Throw<StoreOpenException>().Which.Failure.Should().Be(StoreOpenFailure.NotADatabaseOrWrongKey);
    }

    [Fact]
    public async Task Migration_keeps_the_write_ahead_log_mode_the_log_had()
    {
        using var path = new TempDbPath();
        using (var store = Store(PasswordOptions(path.DbFile)))
            store.Append(Ev("s", """{"n":1}"""));

        await SqliteEventStore.MigrateToRawKeyAsync(PasswordOptions(path.DbFile), NewKey);

        using var connection = new SqliteConnectionFactory(RawOptions(path.DbFile)).Open();
        using var mode = connection.CreateCommand();
        // PRAGMA journal_mode with no value returns the file's current journal mode.
        mode.CommandText = "PRAGMA journal_mode;";
        ((string)mode.ExecuteScalar()!).Should().Be("wal");
    }

    [Fact]
    public async Task Migration_refuses_a_log_another_connection_still_holds_and_loses_no_later_append()
    {
        // Case C2: an appender in this process stands in for one in any other; SQLite's lock is what excludes it.
        using var path = new TempDbPath();
        using var store = Store(PasswordOptions(path.DbFile));
        store.Append(Ev("s", """{"n":1}"""));

        var source = new SqliteDatabaseOptions { DataSource = path.DbFile, Password = Password, Pooling = false, BusyTimeoutMs = 200 };
        var clock = Stopwatch.StartNew();
        var act = () => SqliteEventStore.MigrateToRawKeyAsync(source, NewKey);

        var error = (await act.Should().ThrowAsync<StoreBusyException>()).Which;
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20), "the wait is bounded by the source's busy timeout");
        error.Message.Should().Contain("exclusive access");

        // Nothing changed: the writer keeps appending, and the file still opens under the password.
        store.Append(Ev("s", """{"n":2}""")).Sequence.Should().Be(2);
        store.ReadFrom(0).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_migration_of_a_log_whose_newest_events_are_only_in_the_wal_loses_none_of_them()
    {
        // Case C1: the crash image of a live writer holds the newest commits only in its -wal.
        using var copy = new TempDbPath();
        var expected = WriteCrashImage(copy.DbFile);
        new FileInfo(copy.DbFile + "-wal").Length.Should().BeGreaterThan(0, "the newest commits live only in the WAL");

        await SqliteEventStore.MigrateToRawKeyAsync(PasswordOptions(copy.DbFile), NewKey);

        using var reopened = Store(RawOptions(copy.DbFile));
        reopened.VerifyIntegrity().IsValid.Should().BeTrue();
        reopened.ReadFrom(0).Select(e => e.Id).Should().Equal(expected);
    }

    [Fact]
    [Trait("Category", "CrossProcess")] // Builds the ForkRepro worker and kills it mid-migration.
    public async Task A_migration_killed_at_any_point_leaves_every_event_under_exactly_one_key()
    {
        // Case C1: kill a real process at each step of the migration and check the invariant there: complete under one
        // key, nothing lost, the chain intact, and finishable by running the migration again. The kill point is read
        // from the files the migration itself leaves on disk, so no test hook enters the product, and each kill is
        // proven to have landed before the migration finished.
        var workerDll = CrossProcessChainTests.WorkerDllPath;
        using var image = new TempDbPath();
        var vault = new TestKeyVault("v1");
        var expected = WriteCrashImage(image.DbFile, vault, bulkEvents: KilledLogEvents, padBytes: KilledLogPadBytes);

        // The end of the re-encryption has its own test: a kill aimed there can land just after the commit.
        foreach (var killPoint in Enum.GetValues<KillPoint>().Where(p => p != KillPoint.AtTheEndOfTheReEncryption))
        {
            using var path = new TempDbPath();
            CopySnapshot(image.DbFile, path.DbFile);

            await KillMigrationAt(workerDll, path.DbFile, killPoint);
            AssertFilesShowTheKillPoint(path.DbFile, killPoint);

            var committed = killPoint == KillPoint.AfterTheRekeyCommitted;
            AssertCompleteUnderExactlyOneKey(path.DbFile, expected, vault)
                .Should().Be(committed, $"a kill at {killPoint} leaves the file under the {(committed ? "new" : "old")} key");

            // Finishing the interrupted migration is safe from whichever state the kill left behind.
            var finished = await SqliteEventStore.MigrateToRawKeyAsync(PasswordOptions(path.DbFile), NewKey);
            finished.Performed.Should().Be(!committed);
            finished.HeadSequence.Should().Be(expected.Count);
            using var migrated = Store(RawOptions(path.DbFile), vault);
            migrated.ReadFrom(0).Select(e => e.Id).Should().Equal(expected);
            migrated.VerifyIntegrity().IsValid.Should().BeTrue();
        }
    }

    [Fact]
    [Trait("Category", "CrossProcess")] // Builds the ForkRepro worker and kills it at the end of the re-encryption.
    public async Task A_migration_killed_at_the_end_of_its_re_encryption_leaves_every_event_under_exactly_one_key()
    {
        // ADR-0104: the window where the new page 1 is on disk and the journal is not yet deleted. It is aimed at by the
        // files themselves, because its timing moves with disk speed: page 1 goes out only at the commit. See
        // WaitForKillPoint. A kill can land just past the commit, which is a valid outcome, so the test repeats until some
        // kills have landed before it.
        var workerDll = CrossProcessChainTests.WorkerDllPath;
        using var image = new TempDbPath();
        var vault = new TestKeyVault("v1");
        var expected = WriteCrashImage(image.DbFile, vault, bulkEvents: KilledLogEvents, padBytes: KilledLogPadBytes);

        var landedBeforeTheCommit = 0;
        for (var attempt = 0; attempt < 12 && landedBeforeTheCommit < 3; attempt++)
        {
            using var path = new TempDbPath();
            CopySnapshot(image.DbFile, path.DbFile);

            await KillMigrationAt(workerDll, path.DbFile, KillPoint.AtTheEndOfTheReEncryption);
            if (JournalIsValid(path.DbFile))
                landedBeforeTheCommit++;

            var committed = AssertCompleteUnderExactlyOneKey(path.DbFile, expected, vault);

            var finished = await SqliteEventStore.MigrateToRawKeyAsync(PasswordOptions(path.DbFile), NewKey);
            finished.Performed.Should().Be(!committed);
            using var migrated = Store(RawOptions(path.DbFile), vault);
            migrated.ReadFrom(0).Select(e => e.Id).Should().Equal(expected);
            migrated.VerifyIntegrity().IsValid.Should().BeTrue();
        }

        landedBeforeTheCommit.Should().BeGreaterThan(0, "the test proves nothing unless a kill landed before the commit");
    }

    [Fact]
    [Trait("Category", "CrossProcess")] // Builds the ForkRepro worker for a real hot journal.
    public async Task Re_running_the_migration_repairs_a_store_a_released_version_left_under_neither_key()
    {
        // ADR-0104: the state Metatron 0.53.0 to 0.54.1 could leave. A partial copy from an earlier killed repair must not
        // be read as proof.
        var vault = new TestKeyVault("v1");
        using var damaged = new TempDbPath();
        var expected = await WriteReleasedVersionDamage(damaged.DbFile, vault);
        var orphan = damaged.DbFile + ".raw-key-repair";
        await File.WriteAllBytesAsync(orphan, [1, 2, 3]);

        var repaired = await SqliteEventStore.MigrateToRawKeyAsync(PasswordOptions(damaged.DbFile), NewKey);

        repaired.Performed.Should().BeFalse("the re-encryption had already finished; only its journal was left");
        repaired.EventCount.Should().Be(expected.Count);
        File.Exists(damaged.DbFile + "-journal").Should().BeFalse();
        File.Exists(orphan).Should().BeFalse();
        using (var migrated = Store(RawOptions(damaged.DbFile), vault))
        {
            migrated.ReadFrom(0).Select(e => e.Id).Should().Equal(expected);
            migrated.VerifyIntegrity().IsValid.Should().BeTrue();
        }

        (await SqliteEventStore.MigrateToRawKeyAsync(PasswordOptions(damaged.DbFile), NewKey))
            .Performed.Should().BeFalse("a repaired store is an ordinary migrated store");
    }

    [Fact]
    [Trait("Category", "CrossProcess")] // Builds the ForkRepro worker for a real hot journal.
    public async Task A_repair_whose_proof_fails_leaves_the_store_and_its_journal_byte_for_byte_as_they_were()
    {
        // The journal is the only way back for a file that is not whole under the new key, so it survives every doubt: a
        // wrong key, and a page that does not authenticate.
        var vault = new TestKeyVault("v1");
        using var damaged = new TempDbPath();
        await WriteReleasedVersionDamage(damaged.DbFile, vault);

        await AssertRepairRefusedAndNothingChanged(damaged.DbFile, OtherKey, "*rollback journal*did not prove complete*");

        await using (var file = new FileStream(damaged.DbFile, FileMode.Open, FileAccess.ReadWrite))
        {
            file.Position = file.Length / 2;
            var page = new byte[64];
            await file.ReadExactlyAsync(page);
            for (var i = 0; i < page.Length; i++)
                page[i] ^= 0xA5;
            file.Position = file.Length / 2;
            await file.WriteAsync(page);
        }

        await AssertRepairRefusedAndNothingChanged(damaged.DbFile, NewKey, "*rollback journal*did not prove complete*");
    }

    [Fact]
    [Trait("Category", "CrossProcess")] // Builds the ForkRepro worker for a real hot journal.
    public async Task A_repair_that_cannot_write_its_temporary_copy_says_so_and_can_be_retried()
    {
        var vault = new TestKeyVault("v1");
        using var damaged = new TempDbPath();
        var expected = await WriteReleasedVersionDamage(damaged.DbFile, vault);
        var blocked = damaged.DbFile + ".raw-key-repair";
        Directory.CreateDirectory(blocked); // a folder of that name makes the copy fail, on every platform

        await AssertRepairRefusedAndNothingChanged(damaged.DbFile, NewKey, "*Could not repair the interrupted migration*");

        Directory.Delete(blocked);
        (await SqliteEventStore.MigrateToRawKeyAsync(PasswordOptions(damaged.DbFile), NewKey)).EventCount.Should().Be(expected.Count);
    }

    [SkippableFact]
    [Trait("Category", "CrossProcess")] // Builds the ForkRepro worker for a real hot journal.
    public async Task A_repair_through_a_symbolic_link_finds_the_journal_beside_the_real_file()
    {
        Skip.If(OperatingSystem.IsWindows(), "Only SQLite's Unix layer names the journal after the link's target.");
        var vault = new TestKeyVault("v1");
        using var damaged = new TempDbPath();
        var expected = await WriteReleasedVersionDamage(damaged.DbFile, vault);
        var root = Directory.CreateTempSubdirectory("metatron-link-").FullName;
        try
        {
            var link = Path.Combine(root, "current.db");
            File.CreateSymbolicLink(link, damaged.DbFile);

            var repaired = await SqliteEventStore.MigrateToRawKeyAsync(PasswordOptions(link), NewKey);

            repaired.EventCount.Should().Be(expected.Count);
            File.Exists(damaged.DbFile + "-journal").Should().BeFalse("the journal lives beside the file the link points at");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [SkippableFact]
    public async Task A_verbatim_path_sqlite_would_open_as_another_file_is_refused_and_the_neighbouring_log_is_not_migrated()
    {
        // The \\?\ path names the dotted folder; SQLite drops the dot and would open the neighbour. Migrating that path
        // would re-key a log the caller never named and report success.
        Skip.IfNot(OperatingSystem.IsWindows(), @"The \\?\ prefix exists only on Windows.");
        var root = Directory.CreateTempSubdirectory("metatron-verbatim-").FullName;
        var neighbourFolder = Path.Combine(root, "folder");
        var dottedFolder = @"\\?\" + neighbourFolder + ".";
        var neighbour = Path.Combine(neighbourFolder, "events.db");
        var named = dottedFolder + @"\events.db";
        try
        {
            Directory.CreateDirectory(neighbourFolder);
            Directory.CreateDirectory(dottedFolder);
            using (var store = Store(PasswordOptions(neighbour)))
                store.Append(Ev("s", """{"n":1}"""));
            File.Copy(neighbour, named);

            var act = () => SqliteEventStore.MigrateToRawKeyAsync(PasswordOptions(named), NewKey);

            await act.Should().ThrowAsync<ArgumentException>().WithMessage("*different file*");
            using var untouched = Store(PasswordOptions(neighbour));
            untouched.ReadFrom(0).Should().ContainSingle("the neighbouring log still opens under its password");
        }
        finally
        {
            Directory.Delete(dottedFolder, recursive: true);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task A_re_run_on_a_migrated_log_is_a_no_op_and_a_wrong_key_changes_nothing()
    {
        // Case C10: the migration is safely repeatable, and a key that opens nothing is refused and leaves the file alone.
        using var path = new TempDbPath();
        using (var store = Store(PasswordOptions(path.DbFile)))
            store.Append(Ev("s", """{"n":1}"""));

        (await SqliteEventStore.MigrateToRawKeyAsync(PasswordOptions(path.DbFile), NewKey)).Performed.Should().BeTrue();
        var fileAfterFirst = File.ReadAllBytes(path.DbFile);

        var rerun = await SqliteEventStore.MigrateToRawKeyAsync(PasswordOptions(path.DbFile), NewKey);
        rerun.Performed.Should().BeFalse("the file is already keyed by the new raw key");
        rerun.EventCount.Should().Be(1);
        File.ReadAllBytes(path.DbFile).Should().Equal(fileAfterFirst);

        var wrongEverything = () => SqliteEventStore.MigrateToRawKeyAsync(
            PasswordOptions(path.DbFile, "not-the-password"), OtherKey);

        var abort = (await wrongEverything.Should().ThrowAsync<LedgerRekeyAbortedException>()).Which;
        abort.Reason.Should().Be(RekeyAbortReason.SourceUnopenable);
        File.ReadAllBytes(path.DbFile).Should().Equal(fileAfterFirst);
        var surfaces = abort + "\n" + abort.InnerException;
        foreach (var form in new[] { Convert.ToHexString(OtherKey), Convert.ToBase64String(OtherKey), "not-the-password" })
            surfaces.Should().NotContain(form, "no key may appear in a migration failure");
    }

    [Fact]
    public async Task A_raw_key_can_be_rotated_with_the_same_migration()
    {
        using var path = new TempDbPath();
        using (var store = Store(RawOptions(path.DbFile)))
            store.Append(Ev("s", """{"n":1}"""));

        var result = await SqliteEventStore.MigrateToRawKeyAsync(RawOptions(path.DbFile), OtherKey);

        result.Performed.Should().BeTrue();
        using var reopened = Store(RawOptions(path.DbFile, OtherKey));
        reopened.ReadFrom(0).Should().ContainSingle();
        var openOld = () => Store(RawOptions(path.DbFile));
        openOld.Should().Throw<StoreOpenException>().Which.Failure.Should().Be(StoreOpenFailure.NotADatabaseOrWrongKey);
    }

    [Fact]
    public async Task An_invalid_migration_request_is_refused_before_any_file_is_touched()
    {
        // Case C7.
        using var directory = new TempDirectory("raw-migrate-", create: true);
        var missing = Path.Combine(directory.Path, "subdir", "nope.db");

        var wrongLength = () => SqliteEventStore.MigrateToRawKeyAsync(PasswordOptions(missing), new byte[31]);
        await wrongLength.Should().ThrowAsync<ArgumentException>().WithMessage("*32 bytes*");

        var absent = () => SqliteEventStore.MigrateToRawKeyAsync(PasswordOptions(missing), NewKey);
        await absent.Should().ThrowAsync<InvalidOperationException>().WithMessage("*does not exist*");

        var noKey = () => SqliteEventStore.MigrateToRawKeyAsync(new SqliteDatabaseOptions { DataSource = missing, AllowUnencryptedAtRest = true }, NewKey);
        await noKey.Should().ThrowAsync<InvalidOperationException>().WithMessage("*current key*");

        var readOnly = () => SqliteEventStore.MigrateToRawKeyAsync(new SqliteDatabaseOptions { DataSource = missing, Password = "x", ReadOnly = true }, NewKey);
        await readOnly.Should().ThrowAsync<StoreReadOnlyException>();

        var replicating = () => SqliteEventStore.MigrateToRawKeyAsync(
            new SqliteDatabaseOptions { DataSource = missing, Password = "x", ReplicationSink = new InMemoryReplicationSink() }, NewKey);
        await replicating.Should().ThrowAsync<InvalidOperationException>().WithMessage("*ReplicationSink*");

        Directory.Exists(Path.GetDirectoryName(missing)).Should().BeFalse("a refused migration creates nothing");
    }

    // Every row of every table, in order, read straight from the file: the stored bytes the migration must not change.
    private static string RawRowDump(SqliteConnectionFactory factory)
    {
        using var connection = factory.Open();
        var dump = new StringBuilder();
        string[] queries =
        [
            "SELECT * FROM events ORDER BY sequence;",
            "SELECT * FROM stream_keys ORDER BY scope;",
            "SELECT * FROM chain_head;",
            "SELECT * FROM sqlite_sequence;",
        ];
        foreach (var query in queries)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = query;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    dump.Append(reader.IsDBNull(i)
                            ? "NULL"
                            : reader.GetFieldType(i) == typeof(byte[])
                                ? Convert.ToHexString(reader.GetFieldValue<byte[]>(i))
                                : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))
                        .Append('|');
                }

                dump.Append('\n');
            }
        }

        factory.ZeroRawKey();
        return dump.ToString();
    }

    // Writes the crash image of a live writer to path: a large log plus newest commits that sit only in the -wal. It
    // copies the .db and -wal of a store that has not closed, so no checkpoint moved those commits into the main file.
    private static List<string> WriteCrashImage(string path, TestKeyVault? vault = null, int bulkEvents = 2000, int padBytes = 120)
    {
        using var live = new TempDbPath();
        var options = new SqliteDatabaseOptions
        {
            DataSource = live.DbFile,
            Password = Password,
            Pooling = false,
            Synchronous = SqliteSynchronous.Off,     // a fast fixture; the copy below is what makes these commits reachable
        };
        using var store = Store(options, vault);
        var pad = new string('p', padBytes);
        store.Append(Enumerable.Range(0, bulkEvents)
            .Select(i => Ev("bulk", $$"""{"i":{{i}},"pad":"{{pad}}"}"""))
            .ToArray());
        for (var i = 0; i < 40; i++)
            store.Append(Ev("tail", $$"""{"tail":{{i}}}"""));

        LockFreeCopy.Copy(live.DbFile, path);
        LockFreeCopy.Copy(live.DbFile + "-wal", path + "-wal");
        return store.ReadFrom(0).Select(e => e.Id).ToList();
    }

    // Starts the worker, kills it at the given step of its migration, and proves the kill landed before the migration
    // finished: the point was reached while the worker ran, it died by the kill, and it never reported completion.
    private static async Task KillMigrationAt(string workerDll, string dbFile, KillPoint killPoint)
    {
        using var worker = StartMigrationWorker(workerDll, dbFile);
        try
        {
            // The worker prints this right before it starts the migration, so the wait below is not spent in dotnet startup.
            var ready = await worker.StandardOutput.ReadLineAsync();
            var failure = ready == "MIGRATING" ? string.Empty : await worker.StandardError.ReadToEndAsync();
            ready.Should().Be("MIGRATING", failure);

            var reached = WaitForKillPoint(worker, dbFile, killPoint);

            // The worker has no children, and walking a process tree is slow enough on macOS to miss the end of the re-key.
            worker.Kill();
            await worker.WaitForExitAsync();

            reached.Should().BeTrue($"the worker must still be running when the migration reaches {killPoint}");
            worker.ExitCode.Should().NotBe(0, "a worker that exited cleanly finished the migration, so the kill interrupted nothing");
            (await worker.StandardOutput.ReadToEndAsync()).Should().NotContain("MIGRATED", "the kill must land before the migration completes");
        }
        finally
        {
            if (!worker.HasExited)
                worker.Kill(entireProcessTree: true);
        }
    }

    // Spins (a sleep would step over the short windows) until the migration's files show the step. False when the worker
    // ended first or the step never came.
    private static bool WaitForKillPoint(Process worker, string dbFile, KillPoint killPoint)
    {
        var clock = Stopwatch.StartNew();
        var sawRekeyJournal = false;
        byte[]? pageOneBeforeTheCommit = null;
        while (clock.Elapsed < TimeSpan.FromSeconds(60))
        {
            sawRekeyJournal |= JournalBytes(dbFile) > RekeyJournalBytes;
            var reached = killPoint switch
            {
                KillPoint.BeforeTheRewrite => true,
                KillPoint.WhileHashingTheLog => !File.Exists(dbFile + "-wal"),
                KillPoint.AsTheJournalAppears => File.Exists(dbFile + "-journal"),
                KillPoint.InsideTheReEncryption => sawRekeyJournal,
                KillPoint.AtTheEndOfTheReEncryption => PageOneHasGoneOut(),
                KillPoint.AfterTheRekeyCommitted => sawRekeyJournal && !File.Exists(dbFile + "-journal"),
                _ => throw new ArgumentOutOfRangeException(nameof(killPoint)),
            };
            if (reached)
                return true;
            if (worker.HasExited)
                return false;
        }

        return false;

        // SQLite holds page 1 in memory for the whole transaction, so other pages can spill to the file early but page 1
        // goes out only at the commit. Its bytes past the salt change under any new key, so the same test aims at the end
        // of the re-key whether the migration keeps the salt or replaces it, with no delay to tune for a disk.
        bool PageOneHasGoneOut()
        {
            if (!sawRekeyJournal)
                return false;

            pageOneBeforeTheCommit ??= FirstFileBytes(dbFile);
            return !FirstFileBytes(dbFile).SequenceEqual(pageOneBeforeTheCommit);
        }
    }

    // What the dead worker left is the evidence that the kill landed at that step, read before any open recovers it.
    private static void AssertFilesShowTheKillPoint(string dbFile, KillPoint killPoint)
    {
        switch (killPoint)
        {
            case KillPoint.BeforeTheRewrite:
                new FileInfo(dbFile + "-wal").Length.Should().BeGreaterThan(0, "the newest commits had not left the WAL yet");
                JournalBytes(dbFile).Should().Be(0);
                break;
            case KillPoint.WhileHashingTheLog:
                File.Exists(dbFile + "-wal").Should().BeFalse("the WAL had been folded into the file");
                JournalBytes(dbFile).Should().BeLessThanOrEqualTo(RekeyJournalBytes, "the re-encryption had not started");
                break;
            case KillPoint.AsTheJournalAppears:
                break; // the journal may be a header SQLite ignores, or already gone; the old key must open either way
            case KillPoint.InsideTheReEncryption:
                JournalBytes(dbFile).Should().BeGreaterThan(RekeyJournalBytes, "a hot journal means the rekey had not committed");
                break;
            default:
                File.Exists(dbFile + "-journal").Should().BeFalse("the journal's deletion is the rekey's commit");
                var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbFile, RawKey = NewKey, ReadOnly = true, Pooling = false });
                using (var connection = factory.Open())
                using (var mode = connection.CreateCommand())
                {
                    // PRAGMA journal_mode with no value returns the file's current mode. Restoring WAL is the migration's
                    // last step, so "delete" proves the kill landed before the migration finished verifying.
                    mode.CommandText = "PRAGMA journal_mode;";
                    ((string)mode.ExecuteScalar()!).Should().Be("delete");
                }

                factory.ZeroRawKey();
                break;
        }
    }

    // Builds what a migration killed under Metatron 0.53.0 to 0.54.1 left: every page under the new key with a new salt,
    // beside a hot journal of old-key pages. The journal comes from a real kill. The file comes from the framing those
    // versions used, which replaces the salt. The first assertion proves the fixture is that state.
    private static async Task<List<string>> WriteReleasedVersionDamage(string dbFile, TestKeyVault vault)
    {
        var workerDll = CrossProcessChainTests.WorkerDllPath;
        using var image = new TempDbPath();
        var expected = WriteCrashImage(image.DbFile, vault, bulkEvents: KilledLogEvents, padBytes: KilledLogPadBytes);

        CopySnapshot(image.DbFile, dbFile);
        ReKeyReplacingTheSalt(dbFile);

        // The journal comes from a kill inside the re-key, then is marked valid. The state is reached only when neither key
        // opens the store, so each candidate is tried on throwaway copies.
        var reachedTheState = false;
        for (var attempt = 0; attempt < 6 && !reachedTheState; attempt++)
        {
            using var killed = new TempDbPath();
            CopySnapshot(image.DbFile, killed.DbFile);
            await KillMigrationAt(workerDll, killed.DbFile, KillPoint.InsideTheReEncryption);
            if (JournalBytes(killed.DbFile) <= RekeyJournalBytes)
                continue;

            LockFreeCopy.Copy(killed.DbFile + "-journal", dbFile + "-journal");
            MarkJournalValid(dbFile + "-journal");
            using var rawProbe = new TempDbPath();
            using var passwordProbe = new TempDbPath();
            CopySnapshot(dbFile, rawProbe.DbFile);
            CopySnapshot(dbFile, passwordProbe.DbFile);
            reachedTheState = !TryReadIds(RawOptions(rawProbe.DbFile), vault, out _)
                && !TryReadIds(PasswordOptions(passwordProbe.DbFile), vault, out _);
        }

        reachedTheState.Should().BeTrue("a valid journal of old-key pages means neither key opens the store");
        return expected;
    }

    // SQLite rolls back a journal only when its header holds the magic bytes and a record count, and until the journal's
    // first sync both may still be zero. All ones at byte 8 (the nRec field) tells SQLite to read records to the end of the
    // file. This makes the journal hot on every system, with no need to aim a kill at the short window after the real sync.
    private static void MarkJournalValid(string journal)
    {
        using var file = new FileStream(journal, FileMode.Open, FileAccess.Write);
        file.Write(JournalMagic);
        file.Write([0xFF, 0xFF, 0xFF, 0xFF]);
    }

    private static void ReKeyReplacingTheSalt(string dbFile)
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = $"file:{dbFile.Replace('\\', '/')}?cipher=chacha20", Password = Password, Pooling = false };
        using var connection = new SqliteConnection(builder.ConnectionString);
        connection.Open();
        using (var toRollback = connection.CreateCommand())
        {
            // PRAGMA journal_mode=DELETE folds the WAL into the file; a rekey refuses a WAL database.
            toRollback.CommandText = "PRAGMA journal_mode=DELETE;";
            toRollback.ExecuteNonQuery();
        }

        byte[] framed = [.. "raw:"u8, .. NewKey];
        SQLitePCL.raw.sqlite3_rekey_v2(connection.Handle!, SQLitePCL.utf8z.FromString("main"), framed).Should().Be(SQLitePCL.raw.SQLITE_OK);
    }

    private static async Task AssertRepairRefusedAndNothingChanged(string dbFile, byte[] rawKey, string message)
    {
        var databaseBefore = await File.ReadAllBytesAsync(dbFile);
        var journalBefore = await File.ReadAllBytesAsync(dbFile + "-journal");

        var act = () => SqliteEventStore.MigrateToRawKeyAsync(PasswordOptions(dbFile), rawKey);

        await act.Should().ThrowAsync<LedgerRekeyAbortedException>().WithMessage(message);
        (await File.ReadAllBytesAsync(dbFile)).SequenceEqual(databaseBefore).Should().BeTrue("the store is the only copy of the log");
        (await File.ReadAllBytesAsync(dbFile + "-journal")).SequenceEqual(journalBefore).Should().BeTrue("the journal is the way back");
    }

    // The start of page 1: the salt a keyed store holds in the clear, then the first encrypted bytes. Read without a flock,
    // which on macOS conflicts with the locks the migrating process holds on this file.
    private static byte[] FirstFileBytes(string dbFile)
    {
        using var file = Metatron.Sqlite.LockFreeRead.Open(dbFile, bufferSize: 4096, FileOptions.None);
        var head = new byte[64];
        return file.Read(head) == head.Length ? head : [];
    }

    // The eight bytes that open a journal SQLite will roll back.
    private static ReadOnlySpan<byte> JournalMagic => [0xD9, 0xD5, 0x05, 0xF9, 0x20, 0xA1, 0x63, 0xD7];

    private static bool JournalIsValid(string dbFile)
    {
        try
        {
            using var journal = new FileStream(dbFile + "-journal", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> head = stackalloc byte[8];
            return journal.Read(head) == head.Length && head.SequenceEqual(JournalMagic);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // the journal was just deleted or is being created, which is what the polling loop watches for
        }
    }

    private static long JournalBytes(string dbFile)
    {
        var journal = new FileInfo(dbFile + "-journal");
        return journal.Exists ? journal.Length : 0;
    }

    private static Process StartMigrationWorker(string workerDll, string dbPath)
    {
        var info = new ProcessStartInfo
        {
            FileName = "dotnet",
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        info.ArgumentList.Add(workerDll);
        info.ArgumentList.Add("migrate-raw-key");
        info.ArgumentList.Add(dbPath);
        info.ArgumentList.Add(Password);
        info.ArgumentList.Add(Convert.ToHexString(NewKey));
        return Process.Start(info) ?? throw new InvalidOperationException("Could not start the migration worker.");
    }

    // Exactly one of the two keys opens the file, with every committed event readable through it. (The other key is
    // tried first in each order on a separate copy of the state, because a successful open recovers a hot journal.)
    // Returns true when the raw key is the one that opens it.
    private static bool AssertCompleteUnderExactlyOneKey(string path, List<string> expected, TestKeyVault vault)
    {
        using var probeCopy = new TempDbPath();
        CopySnapshot(path, probeCopy.DbFile);
        var opensUnderRawFirst = TryReadIds(RawOptions(probeCopy.DbFile), vault, out var rawIds);
        var opensUnderPassword = TryReadIds(PasswordOptions(path), vault, out var passwordIds);

        (opensUnderRawFirst ^ opensUnderPassword).Should().BeTrue("the file must open under exactly one key after a kill");
        (opensUnderRawFirst ? rawIds : passwordIds).Should().Equal(expected, "no committed event may be lost");
        return opensUnderRawFirst;
    }

    private static void CopySnapshot(string from, string to)
    {
        foreach (var suffix in new[] { string.Empty, "-wal", "-journal" })
        {
            if (File.Exists(from + suffix))
                LockFreeCopy.Copy(from + suffix, to + suffix);
        }
    }

    private static bool TryReadIds(SqliteDatabaseOptions options, TestKeyVault vault, out List<string> ids)
    {
        ids = [];
        try
        {
            using var store = Store(options, vault);
            store.VerifyIntegrity().IsValid.Should().BeTrue("the chain must be intact under whichever key opens the file");
            ids = store.ReadFrom(0).Select(e => e.Id).ToList();
            return true;
        }
        catch (StoreOpenException)
        {
            return false;
        }
    }
}
