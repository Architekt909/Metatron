using InkAndEcho.Composition;
using Metatron.Sqlite;
using MetatronGameKit.Cli;
using MetatronGameKit.Composition;

namespace InkAndEcho.Tests;

/*
  What a boot SAYS about the snapshot it resumed from (ADR-0090): the one observable a player or a reader ever sees of
  the cache. Each test boots a finished book a second time and reads the boot line.

  Both keystore kinds are handed to `play`, so every machine checks both branches: resuming from a snapshot where a key
  can be destroyed, and saying there will never be one where it cannot.

  The second boot is a plain `play <book>`: a finished book prints its boot line and its ending and returns, and with
  the test host's stdin redirected nothing waits for a key. --auto would add a timed pause on the ending and nothing
  the boot line depends on.

  In the console collection: every test here captures stdout (see ConsoleCapture). The first boots are recorded side by
  side with every other book the console collection reads (ConsoleBooks), so the serialized chain waits only on the
  boots it reads. The
  snapshot mechanics themselves are SnapshotBootTests.
*/
[Collection(ConsoleCapture.Collection)]
public sealed class SnapshotBootLineTests(ConsoleBooks shelves)
{
    private readonly BootLineBooks _books = shelves.BootLine;

    [Fact]
    public async Task A_boot_after_a_descent_resumes_from_the_snapshot()
    {
        // The second boot's own report is asserted, not the snapshot table: a boot that ignored a perfectly good
        // snapshot would leave the table full and fold from zero.
        var (db, keys) = _books.Book("revocable");

        var (exit, output, _) = await ConsoleCapture.RunAsync(() => PlayVerb.RunAsync(keys, "play", db));

        exit.Should().Be(ExitCodes.Ok);
        output.Should().Contain("resumed at event",
            "the second boot must report resuming from a snapshot - if it says 'no snapshot yet', the Save on descend"
            + " never happened or the blob was refused");
    }

    [Fact]
    public async Task A_boot_on_a_keystore_that_cannot_destroy_a_key_says_there_will_be_no_snapshot()
    {
        // A keystore with no destroyable key keeps no snapshots, and the boot line has to SAY that rather than promise
        // one: on this keystore the answer is never, not 'not yet'.
        var (db, keys) = _books.Book("fallback");

        var (exit, output, _) = await ConsoleCapture.RunAsync(() => PlayVerb.RunAsync(keys, "play", db));

        exit.Should().Be(ExitCodes.Ok);
        output.Should().Contain("cannot destroy a key").And.NotContain("resumed at event");
    }

    [Fact]
    public async Task A_save_from_before_the_binding_boots_by_a_full_fold()
    {
        // The whole upgrade path, through `play`: a save whose snapshots an older build sealed (state version 2, no
        // associated data) must boot, must not resume from them, and must say so.
        const int versionBeforeTheBinding = 2;
        var (db, keystore) = _books.Book("to-age");

        using (var store = StoreComposition.Open(db, keystore.Provider, DeterministicProfile.NewClock(), DeterministicProfile.NewIds()))
        {
            var raw = new SqliteSnapshotStore(store);
            var current = new EncryptedSnapshotStore(raw, keystore.Provider, StoreComposition.SnapshotKeyName);
            var key = keystore.Provider.GetOrCreateKey(StoreComposition.SnapshotKeyName);
            var rewritten = 0;
            foreach (var info in raw.ListInfo(SnapshotBootTests.Projection))
            {
                var opened = current.TryLoad(SnapshotBootTests.Projection, info.ThroughSequence)
                    ?? throw new InvalidOperationException("a snapshot this build sealed did not open");
                raw.Save(opened with
                {
                    State = SnapshotBootTests.SealWithoutAssociatedData(opened.State, key),
                    StateVersion = versionBeforeTheBinding,
                });
                rewritten++;
            }

            rewritten.Should().BePositive("the book descends, so the save holds snapshots to age");
        }

        var (exit, output, _) = await ConsoleCapture.RunAsync(() => PlayVerb.RunAsync(keystore, "play", db));
        exit.Should().Be(ExitCodes.Ok, "an old save boots");
        output.Should().Contain("no snapshot yet", "it folds the whole log, and the boot line says so")
            .And.NotContain("resumed at event", "a blob from before the binding is never resumed from");
    }
}

// Seed 41 - a short campaign that descends once, so it takes a snapshot - recorded through `play --quiet`, side by
// side, three times: on a revocable keystore, on the unprotected
// fallback, and on a second revocable keystore for the test that ages its snapshots (each test that boots a book reads
// its own, and only the ageing test changes one).
public sealed class BootLineBooks : Bookshelf
{
    private readonly Dictionary<string, KeystoreSelector.KeystoreChoice> _keys = new(StringComparer.Ordinal);

    public BootLineBooks()
    {
        foreach (var name in new[] { "revocable", "fallback", "to-age" })
        {
            var keys = name == "fallback" ? TestKeys.FallbackChoice(PathOf(name) + ".fallback-keys") : TestKeys.RevocableChoice();
            _keys[name] = keys;
            Add(name, db => Played(args => PlayVerb.RunAsync(keys, args), db, 41));
        }
    }

    internal (string Db, KeystoreSelector.KeystoreChoice Keys) Book(string name) => (PathOf(name), _keys[name]);
}
