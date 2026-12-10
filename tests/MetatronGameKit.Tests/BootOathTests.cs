using System.Globalization;
using Metatron;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using MetatronGameKit.Composition;

namespace MetatronGameKit.Tests;

/*
  BootOath verifies a save's integrity before the game trusts it: the full chain walk, and the head anchor that sees a
  lopped-off tail a walk over what remains would accept. A clean store is intact; a store whose newest event was
  deleted behind the store's back is not, and the Oath names the first line that is missing. (A forged payload - the
  chain walk's case - is exercised through the game in Ink & Echo's TamperTests.)
*/
public sealed class BootOathTests
{
    private const string AtRestKeyName = "inkandecho-atrest";

    private static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Verify_of_a_clean_store_is_intact_and_names_no_divergence()
    {
        using var temp = new TempDir();
        var keys = TestKeyProviders.Revocable();

        using var store = EncryptedStoreBuilder.Open(temp.PathTo("book.db"), keys, AtRestKeyName, new ManualClock(Epoch), new MonotonicIdGenerator());
        store.Append(Note());

        var result = BootOath.Verify(store);

        result.Intact.Should().BeTrue();
        result.DivergenceSequence.Should().BeNull();
        result.HeadStatus.Should().Be(HeadIntegrityStatus.Intact);
        result.CheckedCount.Should().Be(1, "one event was written, and the walk checks every stitch");
        result.Failure.Should().BeNull();
    }

    [Fact]
    public void A_lopped_off_tail_breaks_the_oath_and_names_the_first_missing_line()
    {
        // The attack the head anchor exists for: delete the newest events and what remains is a perfectly valid chain,
        // so a walk over it alone would call the save intact. The Oath must not, and it names the first line the
        // anchor says was written and the book no longer holds.
        using var temp = new TempDir();
        var db = temp.PathTo("book.db");
        var keys = TestKeyProviders.Revocable();
        using (var store = EncryptedStoreBuilder.Open(db, keys, AtRestKeyName, new ManualClock(Epoch), new MonotonicIdGenerator()))
        {
            for (var i = 0; i < 3; i++)
                store.Append(Note());
        }

        DeleteNewestEvent(db, keys);

        using var reopened = EncryptedStoreBuilder.Open(db, keys, AtRestKeyName, new ManualClock(Epoch), new MonotonicIdGenerator());
        var result = BootOath.Verify(reopened);

        result.Intact.Should().BeFalse("a book missing its newest event is not the book that was written");
        result.HeadStatus.Should().Be(HeadIntegrityStatus.TailTruncated);
        result.CheckedCount.Should().Be(2, "the chain walk itself still passes over the two events that remain");
        result.DivergenceSequence.Should().Be(3, "line 3 was written, the anchor remembers it, and the book no longer has it");
        result.Failure.Should().NotBeNullOrWhiteSpace("the Oath says why, not only where");
    }

    // Delete the newest row through a second connection holding the at-rest password - bypassing the store, which has
    // no delete path at all. The head anchor still records the old head, which is what the Oath must notice.
    private static void DeleteNewestEvent(string db, IKeyProvider keys)
    {
        var password = Convert.ToHexString(keys.GetOrCreateKey(AtRestKeyName));
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = db, Password = password, Pooling = false });
        using var conn = factory.Open();
        using var cmd = conn.CreateCommand();
        // Removes exactly one row: the one with the highest sequence.
        cmd.CommandText = string.Create(CultureInfo.InvariantCulture,
            $"DELETE FROM events WHERE sequence = (SELECT MAX(sequence) FROM events);");
        cmd.ExecuteNonQuery().Should().Be(1, "exactly the newest event is removed");
    }

    private static EventData Note() => new() { StreamId = "s", Kind = "note", Payload = "{}", SchemaVersion = 1 };
}
