using InkAndEcho.Cli;
using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Verification;
using Metatron.Projections;
using Metatron.Snapshots;
using Metatron.Sqlite;
using MetatronGameKit.Cli;
using MetatronGameKit.Composition;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Tests;

/*
  SNAPSHOT-ACCELERATED BOOT (ADR-0090).

  A snapshot on each descent, so a relaunch folds only the current chapter's tail instead of the whole book. The case
  for it is a measurement of cold folds of the longest pinned campaign on a real encrypted store, which ADR-0090
  records.

  WHAT MOST OF THESE TESTS ARE REALLY ABOUT is not the speed. A snapshot is a CACHE of erased-able content: the blob
  embeds the turn-by-turn history of a floor the player may later tear out, because the shred mechanic requires the
  fold to keep per-chapter provenance so that a shred can subtract it. Metatron's own crypto-shredding spec assigns
  that cleanup to the consumer. So the purge, the encryption and the refusals below are the substance; the speed is
  the reason anyone wanted it.

  EVERY MACHINE RUNS BOTH BRANCHES. What the game does depends on whether its keystore can destroy a key (snapshots
  only where it can), so the books here are recorded on a keystore the test hands to `play`: the revocable one for
  the snapshot path, the unprotected fallback for the path that keeps none. A test that asked the machine would run
  one branch per machine and leave the other untested wherever the suite runs.

  Outside the console collection: `play --quiet` on a handed-in keystore writes to no Console stream. The tests that
  read what the boot PRINTS are in SnapshotBootLineTests. The read-only tests share one recording of each seed.
*/
// NOT Stress-tagged, deliberately. BOTH gates filter the Stress category out - scripts/test-full.* and
// test-affected.* - so a tagged test here, the mandatory purge test included, would run at neither.
public sealed class SnapshotBootTests(SnapshotBooks books) : IClassFixture<SnapshotBooks>
{
    // The projection's own name, which is what keys a snapshot row.
    internal const string Projection = "ink-and-echo.campaign";

    [Fact]
    public void Capture_round_trips_and_is_byte_stable()
    {
        // Two captures of identical state must be byte-identical, or a snapshot cannot be compared or reasoned about.
        // This is why every collection in the codec is sorted explicitly: Dictionary and HashSet iteration order is an
        // implementation detail, and an unsorted write would make this fail for a state that never changed.
        var state = books.Fold(books.Seven);

        var first = state.CaptureState();
        var second = state.CaptureState();
        second.Should().Equal(first, "two captures of one state must produce the same bytes");

        var restored = new CampaignState(EventRegistry.PostRebinding());
        restored.RestoreState(first);
        restored.StateSnapshot().Should().Be(state.StateSnapshot(), "a restore must land on the state that was captured");
        restored.CaptureState().Should().Equal(first, "and re-capturing it must produce the same bytes again");
    }

    [Fact]
    public void A_run_continued_from_a_snapshot_writes_the_same_events()
    {
        // THE REAL ACCEPTANCE TEST, and it must drive turns. `--auto` plays until the run is over, so a state folded
        // from its save is already finished and both traces would be empty - the test could not fail, and it would
        // not catch a restored game that throws at its first descent (a campaign RNG never rebuilt).
        //
        // So it folds to a MID-CAMPAIGN sequence and drives both paths to the end of the run, through every later
        // descent. Four fields sit outside StateSnapshot() - the Echo's replay cursor, the position history, InkTakenAt
        // and ChapterEnteredTurn - and the bot reads every one of them, so identical decisions to the end is the
        // assertion that catches a blob which dropped any of them.
        using var store = books.Open(books.Seven);

        // A sequence shortly after the first descent: far enough in that the Echo is awake and history matters, early
        // enough that there is a chapter left to play.
        var all = store.ReadFrom(0);
        var firstDescent = all.FirstOrDefault(e => string.Equals(e.Kind, GameEventKind.ChapterEntered, StringComparison.Ordinal)
                                                   && e.Sequence > 3);
        firstDescent.Should().NotBeNull("seed 7 descends, which is the whole point of this fixture");
        var midpoint = Math.Min(firstDescent!.Sequence + 8, all[^1].Sequence);

        var cold = new Replayer(store).RebuildEphemeral(() => new CampaignState(EventRegistry.PostRebinding()), midpoint);
        var warm = new CampaignState(EventRegistry.PostRebinding());
        warm.RestoreState(cold.CaptureState());
        warm.StateSnapshot().Should().Be(cold.StateSnapshot(), "the restore lands on the captured state");

        var coldTrace = Trace(cold, SnapshotBooks.SeedSeven);
        var warmTrace = Trace(warm, SnapshotBooks.SeedSeven);
        coldTrace.Should().Contain(GameEventKind.ChapterEntered,
            "the continued run must cross a DESCENT, which is where a missing campaign RNG crashes");
        warmTrace.Should().Equal(coldTrace,
            "a campaign continued from a restored snapshot must write exactly the events it would have written from a"
            + " cold fold, descents included");
    }

    [Fact]
    public void A_shred_leaves_no_snapshot_behind()
    {
        // THE MANDATORY ONE, and a safety gate. A pre-shred snapshot is an un-chained, un-shreddable
        // copy of the content the shred exists to destroy, on the COMMON path: the bot tears out chapter 1 on entering
        // chapter 3, by which time snapshots exist at two earlier boundaries.
        using var store = books.Open(books.Six);
        var raw = new SqliteSnapshotStore(store);

        var state = new CampaignState(EventRegistry.PostRebinding());
        new Replayer(store).Rebuild(state);
        state.Scribe.ShreddedChapters.Should().NotBeEmpty("seed 6 tears out a chapter, which is why it is the witness");

        // WHAT "PURGED" ACTUALLY MEANS: not that no snapshot exists at the end of the run, because the campaign keeps
        // DESCENDING after the shred and every later descent legitimately takes a new one. What must be true is that
        // nothing taken BEFORE the shred survived it - those are the blobs carrying the torn-out chapter's own history.
        var shredAt = store.ReadFrom(0)
            .First(e => string.Equals(e.Kind, GameEventKind.ChapterShredded, StringComparison.Ordinal))
            .Sequence;
        var surviving = raw.ListInfo(Projection);

        // NotBeEmpty closes the hole where OnlyContain passes on an empty list.
        surviving.Should().NotBeEmpty("seed 6 descends again after the shred, so later snapshots must exist");
        surviving.Should().OnlyContain(info => info.ThroughSequence > shredAt,
            "no snapshot taken before the shred (sequence {0}) may survive it - a surviving one carries the erased"
            + " chapter's own turn-by-turn history, which is exactly what the shred destroyed", shredAt);
    }

    [Fact]
    [Trait("Category", "Release")] // 75 s on the Mac, suite of 2026-11-09
    public async Task A_keystore_that_cannot_destroy_a_key_keeps_no_snapshots()
    {
        // The other branch of the same rule: there is no honest way to cache erase-able history where the cache cannot
        // be erased, so on the unprotected fallback the game writes no snapshot at all, even through descents.
        using var temp = new TempDir();
        var db = temp.PathTo("book.db");
        var fallback = TestKeys.FallbackChoice(temp.PathTo("keys"));
        (await PlayVerb.RunAsync(fallback, "play", db, "--auto", "--seed", "7", "--quiet")).Should().Be(ExitCodes.Ok);

        using var store = StoreComposition.Open(db, fallback.Provider, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        var state = new CampaignState(EventRegistry.PostRebinding());
        new Replayer(store).Rebuild(state);
        state.Scribe.Chapter.Should().BeGreaterThan(1, "the premise: seed 7 descends, which is where a snapshot would be taken");
        new SqliteSnapshotStore(store).ListInfo(Projection).Should().BeEmpty(
            "a keystore that cannot destroy a key keeps no snapshots at all, and the game says so at boot");
    }

    [Fact]
    public void A_snapshot_boot_after_a_shred_cannot_resurrect_the_chapter()
    {
        // Boots THROUGH the snapshot store and asserts the erased chapter's history is absent from the restored state,
        // which is the thing the purge and the eviction exist for. (`inspect` folds cold by design and never opens a
        // snapshot, so a check through it could not fail on a snapshot that resurrected the chapter.)
        using var store = books.Open(books.Six);
        var snapshots = books.Snapshots(books.Six, store);
        snapshots.TryLoadLatest(Projection).Should().NotBeNull(
            "the premise: the boot below must really start from a snapshot, or it is only a cold fold");

        var booted = new CampaignState(EventRegistry.PostRebinding());
        new Replayer(store).RebuildFromSnapshot(booted, snapshots);

        booted.Scribe.ShreddedChapters.Should().Contain(1, "seed 6 tears out chapter 1");
        booted.Scribe.InkGrantedBy(1).Should().Be(0, "an erased chapter granted nothing");

        // AND ITS POSITIONS ARE GONE, not merely unreachable - a blob that still held them would be the erased floor one
        // key away. Bounded to CHAPTER ONE's own turns: every turn before the CURRENT chapter's entry would include four
        // chapters nobody shredded, whose positions are legitimately kept.
        var chapterTwoEntry = store.ReadFrom(0)
            .Where(e => string.Equals(e.Kind, GameEventKind.ChapterEntered, StringComparison.Ordinal))
            .Select(e => e.Sequence)
            .Skip(1)
            .First();
        var shredEnd = new Replayer(store)
            .RebuildEphemeral(() => new CampaignState(EventRegistry.PostRebinding()), chapterTwoEntry)
            .Scribe.ChapterEnteredTurn;
        shredEnd.Should().BeGreaterThan(0, "chapter 2 was entered on some turn, which bounds chapter 1");
        Enumerable.Range(1, shredEnd)
            .Count(t => booted.Scribe.PositionAt(t) is not null)
            .Should().Be(0, "the torn-out chapter's turn-by-turn history must not survive in the restored state");
    }

    [Fact]
    [Trait("Category", "Release")] // 19 s on the Mac, suite of 2026-11-09
    public async Task A_corrupt_blob_does_not_take_the_game_down()
    {
        // The library guards a snapshot's VERSION, not its BYTES, and the snapshots table is outside the tamper chain -
        // so the boot Oath cannot speak for a blob at all. The GCM tag is what refuses one, and this asserts the
        // refusal degrades to "no snapshot" rather than to an exception out of boot. Its own recording, because it
        // damages the book.
        using var temp = new TempDir();
        var db = temp.PathTo("book.db");
        var keys = TestKeys.RevocableChoice();
        (await PlayVerb.RunAsync(keys, "play", db, "--auto", "--seed", "7", "--quiet")).Should().Be(ExitCodes.Ok);

        using (var store = StoreComposition.Open(db, keys.Provider, DeterministicProfile.NewClock(), DeterministicProfile.NewIds()))
        {
            var raw = new SqliteSnapshotStore(store);
            var mangled = 0;
            foreach (var info in raw.ListInfo(Projection))
            {
                var original = raw.TryLoad(Projection, info.ThroughSequence)!;
                var bytes = original.State.ToArray();
                bytes[^1] ^= 0xFF; // break the tag
                raw.Save(original with { State = bytes });
                mangled++;
            }

            mangled.Should().BePositive("seed 7 descends, so there are snapshots to damage; an empty loop would prove nothing");
            var sealed_ = new EncryptedSnapshotStore(raw, keys.Provider, StoreComposition.SnapshotKeyName);
            sealed_.TryLoadLatest(Projection).Should().BeNull(
                "a blob whose tag does not verify is not a snapshot - it is an absent one, and the caller folds the log");

            // The boot's own fold - the path that READS snapshots - lands on the cold fold's state.
            var cold = new CampaignState(EventRegistry.PostRebinding());
            new Replayer(store).Rebuild(cold);
            var quiet = TerminalProfile.Resolve(noColorFlag: true, quietFlag: true, outputRedirected: true, noColorEnv: false);
            PlayCommand.FoldBook(store, sealed_, quiet).CaptureState().Should().Equal(cold.CaptureState(),
                "a boot over damaged snapshots folds the log instead, and lands on the same state");
        }

        // And the game itself still boots over it, through the verb that reads snapshots.
        (await PlayVerb.RunAsync(keys, "play", db, "--quiet")).Should().Be(ExitCodes.Ok);
    }

    [Fact]
    public void A_blob_from_an_older_shape_is_refused()
    {
        // ADR-0064's guard, from the consumer's side: a blob whose version does not match is refused rather than read
        // as fields, and the caller's answer is a cold fold, which is always correct.
        var state = new CampaignState(EventRegistry.PostRebinding());
        var blob = state.CaptureState();
        blob[4]++; // the version field, immediately after the magic

        var target = new CampaignState(EventRegistry.PostRebinding());
        var restore = () => target.RestoreState(blob);
        restore.Should().Throw<InvalidOperationException>().WithMessage("*version*");
    }

    [Fact]
    public void A_blob_from_somewhere_else_is_refused_before_it_is_read()
    {
        var state = new CampaignState(EventRegistry.PostRebinding());
        var blob = state.CaptureState();
        blob[0] ^= 0xFF; // the magic header

        var target = new CampaignState(EventRegistry.PostRebinding());
        var restore = () => target.RestoreState(blob);
        restore.Should().Throw<InvalidOperationException>().WithMessage("*not written by this game*");
    }

    [Fact]
    public void A_truncated_or_padded_blob_is_refused()
    {
        // Both ends of the same hazard. A short blob must not read past its end, and a blob whose fields all parse but
        // which has bytes LEFT OVER is not what this version writes - restoring from it would seed plausible-but-wrong
        // state, which is the failure the version check exists to prevent arriving by another door.
        var state = new CampaignState(EventRegistry.PostRebinding());
        var blob = state.CaptureState();

        var target = new CampaignState(EventRegistry.PostRebinding());
        var truncated = () => target.RestoreState(blob[..(blob.Length - 3)]);
        truncated.Should().Throw<InvalidOperationException>();

        var padded = () => target.RestoreState([.. blob, 0, 0]);
        padded.Should().Throw<InvalidOperationException>().WithMessage("*trailing bytes*");
    }

    [Fact]
    public void A_flag_byte_that_is_neither_true_nor_false_is_refused()
    {
        // A flag is written as 0 or 1. Any other byte is damage, and reading it as false would restore a
        // plausible-but-wrong state (an undone Rebinding writes with the wrong pen) - the failure the version and
        // trailing-bytes checks exist to prevent, arriving by a third door.
        var blob = new CampaignState(EventRegistry.PostRebinding()).CaptureState();

        // ReboundActive, the first flag CaptureState writes: after the magic, the version, the position, the seed,
        // the name, three turn counters and the outcome. Found by layout, then proved to be that flag below.
        var fresh = new CampaignState(EventRegistry.PostRebinding());
        var at = sizeof(uint) + sizeof(int) + sizeof(long) + sizeof(ulong)
                 + sizeof(int) + System.Text.Encoding.UTF8.GetByteCount(fresh.ScribeName)
                 + (3 * sizeof(int))
                 + sizeof(int) + System.Text.Encoding.UTF8.GetByteCount(fresh.Outcome);

        blob[at] = 1;
        var rebound = new CampaignState(EventRegistry.PostRebinding());
        rebound.RestoreState(blob);
        rebound.ReboundActive.Should().BeTrue("the offset must be the flag itself, or this test tampers with something else");

        blob[at] = 2;
        var target = new CampaignState(EventRegistry.PostRebinding());
        var restore = () => target.RestoreState(blob);
        restore.Should().Throw<InvalidOperationException>().WithMessage("*flag*");
    }

    [Fact]
    public void A_sealed_blob_opens_only_in_the_row_it_was_sealed_for()
    {
        // The sealing binds the projection name, the watermark and the state version as associated data, so a valid
        // blob copied into another snapshot row fails its tag instead of restoring one moment's state as another's.
        // Without the binding a blob moved to a later watermark would restore, and the fold would skip every event
        // between the two - a wrong state the tag was there to refuse.
        var inner = new Metatron.Testing.InMemorySnapshotStore();
        var sealed_ = new EncryptedSnapshotStore(inner, HeadlessKeystore.Revocable(), StoreComposition.SnapshotKeyName);
        var original = new Snapshot
        {
            ProjectionName = Projection,
            ThroughSequence = 10,
            State = [1, 2, 3],
            CreatedAt = DateTimeOffset.UnixEpoch,
            StateVersion = 3,
        };
        sealed_.Save(original);
        var stored = inner.TryLoad(Projection, 10)!;

        sealed_.TryLoad(Projection, 10)!.State.Should().Equal([1, 2, 3], "the row it was sealed for opens it");

        inner.Save(stored with { ThroughSequence = 20 });
        sealed_.TryLoad(Projection, 20).Should().BeNull("a blob moved to another watermark is not that watermark's state");

        inner.Save(stored with { ProjectionName = "another.projection" });
        sealed_.TryLoad("another.projection", 10).Should().BeNull("nor another projection's");

        inner.Delete(Projection, 10);
        inner.Save(stored with { StateVersion = 4 });
        sealed_.TryLoad(Projection, 10).Should().BeNull("nor a state version it was not written under");
    }

    [Fact]
    public void A_blob_sealed_by_an_older_build_falls_back_to_a_full_fold()
    {
        // Old saves hold blobs sealed with no associated data. They must not open, and they must not stop a boot:
        // the Replayer is handed "no snapshot" and folds the log from zero, which is always correct.
        var keys = HeadlessKeystore.Revocable();
        var log = new Metatron.Testing.InMemoryEventLog(DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        var played = ReplayParity.RunCampaign(7, "Auto", log, log, EventRegistry.PostRebinding(), EventRegistry.PreRebinding(), out _);

        var inner = new Metatron.Testing.InMemorySnapshotStore();
        inner.Save(new Snapshot
        {
            ProjectionName = Projection,
            ThroughSequence = played.Position,
            State = SealWithoutAssociatedData(played.CaptureState(), keys.GetOrCreateKey(StoreComposition.SnapshotKeyName)),
            CreatedAt = DateTimeOffset.UnixEpoch,
            StateVersion = played.StateVersion,
        });

        var snapshots = new EncryptedSnapshotStore(inner, keys, StoreComposition.SnapshotKeyName);
        snapshots.TryLoadLatest(Projection).Should().BeNull("a blob sealed without the binding is not opened");

        var booted = new CampaignState(EventRegistry.PostRebinding());
        new Metatron.Projections.Replayer(log).RebuildFromSnapshot(booted, snapshots);
        booted.StateSnapshot().Should().Be(played.StateSnapshot(), "the boot folds the whole log instead, and lands right");
    }

    [Fact]
    public void A_keystore_fault_is_not_mistaken_for_an_absent_snapshot()
    {
        // Only a tag that does not verify means "no snapshot". A keystore that cannot hand over the key is a fault
        // the player has to hear about: swallowed, every boot would fold from zero forever and nobody would know why.
        var inner = new Metatron.Testing.InMemorySnapshotStore();
        var good = new EncryptedSnapshotStore(inner, HeadlessKeystore.Revocable(), StoreComposition.SnapshotKeyName);
        good.Save(new Snapshot
        {
            ProjectionName = Projection,
            ThroughSequence = 10,
            State = [1, 2, 3],
            CreatedAt = DateTimeOffset.UnixEpoch,
        });

        var broken = new DelegateKeyProvider(
            (_, _) => throw new System.Security.Cryptography.CryptographicException("the keystore refused"));
        var load = () => new EncryptedSnapshotStore(inner, broken, StoreComposition.SnapshotKeyName).TryLoadLatest(Projection);
        load.Should().Throw<System.Security.Cryptography.CryptographicException>().WithMessage("the keystore refused");
    }

    [Fact]
    public void The_boot_line_names_each_of_its_three_states()
    {
        // What the boot says it did, in each state. A keystore that cannot revoke keeps no snapshots
        // (A_keystore_that_cannot_destroy_a_key_keeps_no_snapshots), and the line must say so.
        // THREE STATES, and the first is the one that matters here: a machine whose keystore cannot destroy a key keeps
        // NO snapshots, and the game has to say that rather than "not yet", which promises a cache that will never come.
        PlayCommand.BootLine(resumedFrom: 0, head: 100, milliseconds: 12, snapshotsAvailable: false)
            .Should().Contain("cannot destroy a key",
                "fail loud: this machine will never have a snapshot, and 'no snapshot yet' would be a promise");
        PlayCommand.BootLine(resumedFrom: 0, head: 100, milliseconds: 12, snapshotsAvailable: true)
            .Should().Contain("no snapshot yet", "a first boot with snapshots available says exactly that");
        PlayCommand.BootLine(resumedFrom: 80, head: 100, milliseconds: 3, snapshotsAvailable: true)
            .Should().Contain("resumed at event 80", "and a resumed boot names where it started");
    }

    // The framing an older build wrote: nonce || ciphertext || tag, with no associated data.
    internal static byte[] SealWithoutAssociatedData(byte[] plaintext, byte[] key)
    {
        const int nonceBytes = 12;
        const int tagBytes = 16;
        var blob = new byte[nonceBytes + plaintext.Length + tagBytes];
        System.Security.Cryptography.RandomNumberGenerator.Fill(blob.AsSpan(0, nonceBytes));
        using var gcm = new System.Security.Cryptography.AesGcm(key, tagBytes);
        gcm.Encrypt(
            blob.AsSpan(0, nonceBytes),
            plaintext,
            blob.AsSpan(nonceBytes, plaintext.Length),
            blob.AsSpan(nonceBytes + plaintext.Length, tagBytes));
        return blob;
    }

    // Drive a state forward with the bot to the end of the run and return the kinds it writes, in order.
    private static IReadOnlyList<string> Trace(CampaignState from, ulong seed)
    {
        var log = new Metatron.Testing.InMemoryEventLog(DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        var engine = new TurnEngine(log, log, EventRegistry.PreRebinding(), from, seed, DeterministicProfile.RunId(seed));
        var guard = 0;
        while (!engine.IsOver && guard++ < TestCampaign.TurnCeiling)
            engine.PlayTurn(AutoScribe.Decide(from, engine.CurrentPage));
        engine.IsOver.Should().BeTrue("a continued run must reach its end like any other");
        return [.. log.ReadFrom(0).Select(e => e.Kind)];
    }

    [Fact]
    [Trait("Category", "Release")] // 16 s on the Mac, suite of 2026-11-09
    public void A_boot_never_resumes_from_a_snapshot_past_the_head_even_beside_a_usable_one()
    {
        // A torn vault restore can leave an authentic snapshot whose watermark lies past the log's head, next to a
        // usable one at or below it. The boot chose the usable one but asked the replayer for "the newest", which
        // would restore the one past the head and fold nothing after it: a state the log never reached.
        using var temp = new TempDir();
        var keys = HeadlessKeystore.Revocable();
        using var store = StoreComposition.Open(temp.PathTo("book.db"), keys, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        var played = ReplayParity.RunCampaign(7, "Auto", store, store, EventRegistry.PostRebinding(), EventRegistry.PreRebinding(), out _);
        var head = store.LastSequence;

        var midway = new CampaignState(EventRegistry.PostRebinding());
        new Metatron.Projections.Replayer(store).RebuildTo(midway, head / 2);

        var snapshots = new EncryptedSnapshotStore(new Metatron.Testing.InMemorySnapshotStore(), keys, StoreComposition.SnapshotKeyName);
        Snapshot Sealed(CampaignState state, long through) => new()
        {
            ProjectionName = Projection,
            ThroughSequence = through,
            State = state.CaptureState(),
            CreatedAt = DateTimeOffset.UnixEpoch,
            StateVersion = state.StateVersion,
        };
        snapshots.Save(Sealed(played, head));
        snapshots.Save(Sealed(midway, head + 50)); // authentic for its own watermark, which the log never reached

        var quiet = TerminalProfile.Resolve(noColorFlag: true, quietFlag: true, outputRedirected: true, noColorEnv: false);
        var booted = PlayCommand.FoldBook(store, snapshots, quiet);

        booted.StateSnapshot().Should().Be(played.StateSnapshot(), "the boot resumes from the snapshot at the head, not past it");
    }
}

// Seeds 7 and 6 recorded once through `play --quiet`, side by side, each on its own revocable keystore, for the tests
// that only read them. Seed 7 descends through several chapters; seed 6 also tears out chapter 1 on the way. One
// keystore per book, as KeystoreSelector gives each database its own key space: keys are named per stream, so a
// keystore shared by the two would let seed 6's shred of chapter 1 destroy the key seed 7's chapter 1 is written under.
public sealed class SnapshotBooks : Bookshelf
{
    internal const ulong SeedSeven = 7;
    internal const ulong SeedSix = 6;

    private readonly Dictionary<string, KeystoreSelector.KeystoreChoice> _keys = new(StringComparer.Ordinal);

    public SnapshotBooks()
    {
        foreach (var (name, seed) in new[] { ("seven", SeedSeven), ("six", SeedSix) })
        {
            var keys = TestKeys.RevocableChoice();
            _keys[PathOf(name)] = keys;
            Add(name, db => Played(args => PlayVerb.RunAsync(keys, args), db, seed));
        }
    }

    internal string Seven => PathOf("seven");

    internal string Six => PathOf("six");

    internal SqliteEventStore Open(string db) =>
        StoreComposition.Open(db, _keys[db].Provider, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());

    internal EncryptedSnapshotStore Snapshots(string db, SqliteEventStore store) =>
        new(new SqliteSnapshotStore(store), _keys[db].Provider, StoreComposition.SnapshotKeyName);

    internal CampaignState Fold(string db)
    {
        using var store = Open(db);
        var state = new CampaignState(EventRegistry.PostRebinding());
        new Replayer(store).Rebuild(state);
        return state;
    }
}
