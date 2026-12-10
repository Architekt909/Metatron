using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// ADR-0097: the replication base is read through SQLite's own file layer (<see cref="DatabaseFileStream"/>), not a
/// descriptor of the store's own. These pin the reader's contract on every operating system: it yields the file's
/// bytes exactly as they lie on disk (an encrypted store's ciphertext, salt included, never decrypted pages), and a
/// missing or shrinking file is a clear <see cref="IOException"/>, never a short or zero-filled base. That closing the
/// reader leaves the store's locks in force is proved through the replication surface in
/// <see cref="PosixLockRetentionTests"/>.
/// </summary>
public sealed class DatabaseFileStreamTests
{
    private static readonly DateTimeOffset Origin = new(2026, 9, 28, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task It_reads_the_file_byte_for_byte_as_it_lies_on_disk(bool encrypted)
    {
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Password = encrypted ? "raw-read-pw" : null,
            AllowUnencryptedAtRest = !encrypted,
            Pooling = false,
        });
        using (var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator()))
        {
            for (var n = 0; n < 50; n++)
                store.Append(new EventData { StreamId = "s", Kind = "raw.read.v1", Payload = $$"""{"n":{{n}}}""", SchemaVersion = 1 });
            store.Maintenance.Reclaim(); // checkpoint every page into the database file itself
        }

        var onDisk = await File.ReadAllBytesAsync(path.DbFile);
        using var reader = DatabaseFileStream.Open(path.DbFile);
        using var copy = new MemoryStream();
        await reader.CopyToAsync(copy);

        reader.Length.Should().Be(onDisk.Length);
        copy.ToArray().Should().Equal(onDisk, "the base is the raw file: an encrypted store keeps its ChaCha20 salt and ciphertext");
        var header = "SQLite format 3\0"u8.ToArray();
        if (encrypted)
            onDisk.Take(header.Length).Should().NotEqual(header, "an encrypted file's first 16 bytes are its salt, so the reader saw ciphertext");
        else
            onDisk.Take(header.Length).Should().Equal(header);
    }

    [Fact]
    public void A_missing_file_is_an_io_error_that_names_it()
    {
        using var path = new TempDbPath();

        var open = () => DatabaseFileStream.Open(path.DbFile);

        open.Should().Throw<IOException>().WithMessage($"*{path.DbFile}*replication base*");
        File.Exists(path.DbFile).Should().BeFalse("a read-only open never creates the file");
    }

    [Fact]
    public void A_file_that_shrinks_during_the_read_is_an_error_not_a_short_base()
    {
        using var path = new TempDbPath();
        File.WriteAllBytes(path.DbFile, new byte[3 * 4096]);
        using var reader = DatabaseFileStream.Open(path.DbFile);

        using (var shrink = new FileStream(path.DbFile, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            shrink.SetLength(4096);

        var buffer = new byte[3 * 4096];
        var read = () => reader.ReadExactly(buffer);

        read.Should().Throw<IOException>().WithMessage($"*{path.DbFile}*became shorter*");
    }
}
