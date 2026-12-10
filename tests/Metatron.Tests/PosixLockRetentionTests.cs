using System.Runtime.InteropServices;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Microsoft.Win32.SafeHandles;

namespace Metatron.Tests;

/// <summary>
/// ADR-0096: on Linux and macOS, closing ANY descriptor a process has on a file releases every fcntl lock the process
/// holds on that file, SQLite's included (os_unix.c; sqlite.org/howtocorrupt.html section 2.2). A store whose SHARED lock
/// is gone can have its write-ahead log checkpointed and deleted by another process while it still writes to it. So
/// the store must never open and close its own database file while its connections hold locks: not in the check that
/// runs when an operation fails, not in the check that proves encryption engaged, and not in the replication base
/// snapshot (ADR-0097). Each test enters through the public surface (<see cref="SqliteEventStore"/>'s constructor,
/// <see cref="IEventLog.ReadFrom(long)"/> and <see cref="SqliteDatabaseOptions.ReplicationSink"/>).
/// <para>The lock is observed from inside the process with an open-file-description lock query (Linux F_OFD_GETLK):
/// fcntl(2) reports a conflicting traditional record lock to it even when this same process holds that lock, which an
/// ordinary F_GETLK never does. The observer's descriptor stays open until the store is disposed, because closing it
/// would itself release the store's lock; seeing the lock vanish once the store is disposed shows the observer tells
/// the two states apart.</para>
/// </summary>
public sealed partial class PosixLockRetentionTests
{
    private static readonly DateTimeOffset Origin = new(2026, 9, 28, 12, 0, 0, TimeSpan.Zero);

    private const string LinuxOnly =
        "Open-file-description locks (F_OFD_GETLK), the in-process observer, exist on Linux only; Windows releases only the closed handle's own locks.";

    // SQLite's SHARED lock in a database file: SHARED_FIRST (PENDING_BYTE 0x40000000 + 2) for SHARED_SIZE (510) bytes
    // (os.h). The unix VFS takes a read lock over that range for SHARED (os_unix.c, unixLock), and a WAL-mode connection
    // holds it for as long as it is open (pager.c, pager_unlock leaves the database lock alone in WAL mode).
    private const long SharedFirst = 0x40000000 + 2;
    private const long SharedSize = 510;

    // Linux fcntl(2) values (asm-generic/fcntl.h, the same on x86-64 and arm64): the F_OFD_GETLK command, the lock types
    // a query carries and returns, and SEEK_SET for an offset from the start of the file.
    private const int OfdGetLock = 36;
    private const short WriteLock = 1;
    private const short Unlocked = 2;
    private const short SeekSet = 0;

    [SkippableFact]
    public void Opening_an_encrypted_store_leaves_its_lock_on_the_file_in_force()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), LinuxOnly);

        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Password = "posix-lock-pw",
            Pooling = false,
        });
        using (var seed = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator()))
            seed.Append(Event(1));

        using var observer = File.OpenHandle(path.DbFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        // The constructor proves encryption engaged by reading page 1 as it lies on disk, after the writer connection has
        // opened and taken its SHARED lock.
        var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        try
        {
            SharedLockHeld(observer).Should().BeTrue("the check that encryption engaged must not release the store's lock");
        }
        finally
        {
            store.Dispose();
        }

        SharedLockHeld(observer).Should().BeFalse("with the store closed, no connection holds the lock the observer saw");
    }

    [SkippableFact]
    public void A_read_that_fails_leaves_the_stores_lock_on_the_file_in_force()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), LinuxOnly);

        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            AllowUnencryptedAtRest = true,
            Pooling = false, // every read opens its own connection, which reads page 1 from the file
        });
        using (var seed = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator()))
            seed.Append(Event(1));

        using var observer = File.OpenHandle(path.DbFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        try
        {
            // VACUUM, then a checkpoint that empties the write-ahead log: page 1 now lies in the database file alone.
            store.Maintenance.Reclaim();
            SharedLockHeld(observer).Should().BeTrue("the writer connection holds its SHARED lock while the store is open");

            // Overwrite the "SQLite format 3" magic through the observer's descriptor, so the read's own connection fails
            // with SQLITE_NOTADB and the store's failure path runs. The writer keeps its cached copy of page 1.
            var magic = new byte[16];
            RandomAccess.Read(observer, magic, fileOffset: 0).Should().Be(magic.Length);
            RandomAccess.Write(observer, Enumerable.Repeat((byte)0xFF, magic.Length).ToArray(), fileOffset: 0);
            try
            {
                var read = () => store.ReadFrom(0);
                read.Should().Throw<StoreOpenException>("page 1 no longer starts with the SQLite magic")
                    .Which.Failure.Should().Be(StoreOpenFailure.NotADatabaseOrWrongKey);
            }
            finally
            {
                RandomAccess.Write(observer, magic, fileOffset: 0);
            }

            SharedLockHeld(observer).Should().BeTrue("the store's failure path must not release its lock on the file");
            store.ReadFrom(0).Select(e => e.Payload).Should().Equal(Event(1).Payload);
        }
        finally
        {
            store.Dispose();
        }

        SharedLockHeld(observer).Should().BeFalse("with the store closed, no connection holds the lock the observer saw");
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Shipping_a_replication_base_leaves_the_stores_lock_on_the_file_in_force(bool encrypted)
    {
        Skip.IfNot(OperatingSystem.IsLinux(), LinuxOnly);

        // ADR-0097. The durable-replication pump streams each generation's base from the raw database file, pinned by a
        // read transaction (ADR-0072). It used to read the file through a FileStream of its own and close it after the
        // ship, which released every lock the process held on the file: the pin's, the writer's and every other
        // connection's. Another process's connection could then close as the "last" one, checkpoint and delete the
        // -wal this store still writes to (os_unix.c; ADR-0096's measurement). The observer's query answers exactly
        // what that process would be told when it asks for the write lock its checkpointing close needs.
        using var path = new TempDbPath();
        var sink = new InMemoryReplicationSink();
        SqliteDatabaseOptions Options(IDurableReplicationSink? replicationSink) => new()
        {
            DataSource = path.DbFile,
            Password = encrypted ? "posix-lock-pw" : null,
            AllowUnencryptedAtRest = !encrypted,
            Pooling = false,
            ReplicationSink = replicationSink,
        };
        // One id generator for every store over this file, so no two of them mint the same event id.
        var ids = new MonotonicIdGenerator();
        SqliteEventStore OpenStore(IDurableReplicationSink? replicationSink, IEventNotifier? notifier) =>
            new(new SqliteConnectionFactory(Options(replicationSink)), new ManualClock(Origin), ids, notifier: notifier);

        // Create the file without a sink, so the observer holds its descriptor before the pump ships the first base.
        using (var seed = OpenStore(replicationSink: null, notifier: null))
            seed.Append(Event(1));

        const int count = 10;
        IReadOnlyList<EventEnvelope> source;
        using (var observer = File.OpenHandle(path.DbFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            await using var notifier = new EventNotifier();
            var store = OpenStore(sink, notifier);
            try
            {
                for (var n = 2; n <= count; n++)
                    store.Append(Event(n));

                // The first generation opens with a base; once every event is durable, that base has shipped and the
                // pump has disposed its snapshot, so whatever the snapshot's close did to the locks has happened.
                await ReplicationWait.UntilAsync(
                    store, s => s is { DurableSequence: count, IsFaulted: false }, TimeSpan.FromSeconds(15),
                    "the pump ships the base and every frame");

                SharedLockHeld(observer).Should().BeTrue(
                    "shipping the replication base must leave the store's SHARED lock in force, so no other process can "
                    + "checkpoint and delete the write-ahead log the store is still writing");
                new FileInfo(path.DbFile + "-wal").Length.Should().BeGreaterThan(0, "the store's write-ahead log is still in place");

                store.Append(Event(count + 1));
                source = store.ReadFrom(0);
            }
            finally
            {
                store.Dispose();
            }

            SharedLockHeld(observer).Should().BeFalse("with the store closed, no connection holds the lock the observer saw");
        }

        // The replica restores every event, the encrypted one through the base's own ChaCha20 salt (ADR-0072).
        foreach (var file in new[] { path.DbFile, path.DbFile + "-wal", path.DbFile + "-shm" })
            File.Delete(file);
        (await SqliteEventStore.RestoreFromArchiveAsync(Options(sink))).Should().BeTrue("the sink holds a complete generation");
        using var restored = OpenStore(replicationSink: null, notifier: null);
        restored.ReadFrom(0).Should().Equal(source, "the replica holds every event, unchanged");
    }

    private static EventData Event(int n) => new()
    {
        StreamId = "s",
        Kind = "posix.lock.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
    };

    // True when some lock, this process's included, would stop a write lock over SQLite's SHARED range: a SHARED
    // lock is held on the file.
    private static bool SharedLockHeld(SafeFileHandle observer)
    {
        var query = new FileLockDescription { Type = WriteLock, Whence = SeekSet, Start = SharedFirst, Length = SharedSize };
        var result = FcntlLock((int)observer.DangerousGetHandle(), OfdGetLock, ref query);
        result.Should().Be(0, "F_OFD_GETLK failed with errno {0}", Marshal.GetLastPInvokeError());
        return query.Type != Unlocked;
    }

    // struct flock (fcntl.h) on 64-bit Linux, x86-64 and arm64 alike: l_type and l_whence (shorts), then l_start and
    // l_len (off_t, 8 bytes, aligned to 8), then l_pid (pid_t), 32 bytes in all. Sequential layout reproduces that
    // padding.
    [StructLayout(LayoutKind.Sequential)]
    private struct FileLockDescription
    {
        public short Type;
        public short Whence;
        public long Start;
        public long Length;
        public int ProcessId;
    }

    // fcntl(2) with a struct flock argument. fcntl is variadic; on 64-bit Linux a pointer passed through the variadic
    // slot travels exactly as a named argument does, on x86-64 and on arm64.
    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int FcntlLock(int fileDescriptor, int command, ref FileLockDescription description);
}
