using Metatron;
using Metatron.Testing;
using MetatronGameKit.Composition;

namespace MetatronGameKit.Tests;

/*
  The encrypted-store builder is where a game opens its save. These are the only tests in the kit that touch
  real disk (a temp SQLite file). The load-bearing one is the HANDLE-HYGIENE cycle: open -> verify -> dispose
  -> delete, where the delete MUST succeed. On Windows a leaked/pooled connection handle would keep a lock on
  the file and make the delete throw — which is exactly the failure the "delete the save" tour beat can't have.
  Pooling=false + disposing the store before touching files is what keeps it clean.
*/
public sealed class EncryptedStoreBuilderTests
{
    private static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static EventData Note(string stream, string json) =>
        new() { StreamId = stream, Kind = "note", Payload = json, SchemaVersion = 1 };

    // Windows-tagged: only there does deleting a file that is still open fail, so only there can this catch a leaked
    // handle. `scripts/test-full.cs --windows-only` runs it on Windows, where that claim has teeth.
    [Fact]
    [Trait("Platform", "Windows")]
    public void Open_verify_dispose_delete_cycle_leaves_no_locked_handles()
    {
        using var temp = new TempDir();
        var db = temp.PathTo("book.db");
        var keys = TestKeyProviders.Revocable();

        using (var store = EncryptedStoreBuilder.Open(db, keys, "inkandecho-atrest", new ManualClock(Epoch), new MonotonicIdGenerator()))
        {
            store.Append(Note("s", "{}"));
            store.Append(Note("s", "{\"n\":1}"));

            // Chain + payload providers are wired, so the boot Oath can verify the keyed HMAC chain end to end.
            BootOath.Verify(store).Intact.Should().BeTrue();
        }

        // The store is disposed (final flush + notifier drain happened while the connection was open). Deleting
        // the three SQLite files must now succeed — a leaked handle would make File.Delete throw.
        var deleteAll = () => EncryptedStoreBuilder.DeleteDatabaseFiles(db);
        deleteAll.Should().NotThrow();
        File.Exists(db).Should().BeFalse();
        File.Exists(db + "-wal").Should().BeFalse();
        File.Exists(db + "-shm").Should().BeFalse();
    }

    [Fact]
    public void A_store_reopens_and_reads_back_its_encrypted_events()
    {
        using var temp = new TempDir();
        var db = temp.PathTo("book.db");
        // One provider instance for the whole test — a real process holds its keystore across open/reopen.
        var keys = TestKeyProviders.Revocable();

        using (var store = EncryptedStoreBuilder.Open(db, keys, "inkandecho-atrest", new ManualClock(Epoch), new MonotonicIdGenerator()))
            store.Append(Note("s", "{\"n\":7}"));

        using (var reopened = EncryptedStoreBuilder.Open(db, keys, "inkandecho-atrest", new ManualClock(Epoch), new MonotonicIdGenerator()))
        {
            var events = reopened.ReadFrom(0);
            events.Should().ContainSingle();
            // The payload was encrypted at rest and transparently decrypted on read — the round trip is lossless.
            events[0].Payload.Should().Be("{\"n\":7}");
        }
    }

    [Fact]
    public void Delete_is_safe_to_call_when_files_are_already_absent()
    {
        using var temp = new TempDir();
        var db = temp.PathTo("never-created.db");
        var deleteAll = () => EncryptedStoreBuilder.DeleteDatabaseFiles(db);
        deleteAll.Should().NotThrow();
    }
}
