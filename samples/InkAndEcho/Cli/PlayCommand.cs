using System.Globalization;
using System.Security.Cryptography;
using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Rendering;
using Metatron;
using Metatron.Projections;
using Metatron.Snapshots;
using Metatron.Sqlite;
using MetatronGameKit.Cli;
using MetatronGameKit.Composition;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Cli;

/*
  `play [db]` — the interactive chase, and every mechanic in motion. The log IS the save: quit and relaunch the
  same book to resume the exact turn. On boot it (1) restores from the vault if the file is gone, (2) speaks the
  Oath (VerifyIntegrity + VerifyHead) and refuses a tampered save (fail-closed, exit 3), (3) folds the log back
  and completes any half-finished turn (crash recovery), then plays.

  Death is never a dead end: a book that is already finished when you open it (you relaunched a caught save),
  or one you play to its end this session, is followed by a "new book?" prompt — a fresh, randomly-seeded
  campaign at the same path.

  --auto drives the deterministic AutoScribe (the "watch it play" demo and the crash-resume test harness);
  --delay N slows each turn so an out-of-process kill can land mid-run; --quiet/--no-color degrade the render.
*/
internal static class PlayCommand
{
    // The largest --delay accepted, in milliseconds per turn; a larger value is a usage error.
    private const int MaxDelayMs = 5000;

    // How long a watched demo holds a beat line before it moves on by itself.
    private const int AutoDismissMs = 950;

    // The launch pulse's tick: the scribe's colour toggles every half second.
    private const int PulseTickMs = 500;

    internal static Task<int> RunAsync(CommandLine cmd) => RunAsync(cmd, db => KeystoreSelector.Select(db));

    // The keystore is chosen by the caller so a test can play on a keystore of a known kind. What the verb does on
    // a keystore that cannot destroy a key (no snapshots, no Rite, a warning) depends on the machine otherwise,
    // and a test that could only reach one branch per machine would leave the other untested everywhere.
    internal static async Task<int> RunAsync(CommandLine cmd, Func<string, KeystoreSelector.KeystoreChoice> selectKeystore)
    {
        ArgumentNullException.ThrowIfNull(cmd);
        ArgumentNullException.ThrowIfNull(selectKeystore);
        var db = cmd.Positionals.Count > 0 ? cmd.Positionals[0] : InkAndEchoCli.DefaultBookPath;
        var name = Ansi.Sanitize(cmd.Value("--name") ?? GameRules.DefaultScribeName, GameRules.MaxScribeNameLength);
        if (name.Length == 0)
            name = GameRules.DefaultScribeName;
        var auto = cmd.HasSwitch("--auto");
        // --rite makes the bot choose the Rite of Revocation at the final page instead of walking away. It is how
        // `demo --rite` shows the ending that destroys the keys without a human playing 720 turns to reach it, and
        // it only means anything with --auto: a human at the keyboard presses 'r'.
        var rite = cmd.HasSwitch("--rite");
        // A flag that does nothing is worse than a refused one - the same reasoning as the unknown-flag rule. The
        // Rite is a choice at the final page: with --auto the bot makes it, and without --auto the human makes it by
        // pressing 'r'. So `play --rite` on its own would read the flag, change nothing, and look like the game
        // ignoring an instruction. Refused rather than silently accepted, the way --force-color with --quiet is.
        if (rite && !auto)
        {
            throw new UsageException(
                "--rite tells the BOT which ending to take, so it needs --auto. Playing by hand, you choose the"
                + " ending yourself at the final page: r for the Rite, w to walk away.");
        }

        // --debug reaches the play loop as well as the CLI boundary: see the mechanism line in the beat block.
        var debug = cmd.HasSwitch("--debug");
        var delayMs = cmd.IntValue("--delay", fallback: 0, min: 0, max: MaxDelayMs);
        var profile = InkAndEchoCli.ResolveProfile(cmd);

        var keystore = selectKeystore(db);
        var vault = StoreComposition.VaultDirectory(db);
        var seed = cmd.Value("--seed") is not null ? cmd.UInt64Value("--seed", 0) : (ulong?)null;

        // The campaign-restart loop: after a book ends — whether it was already finished when we opened it, or
        // we just played it to its end — an interactive player is offered a new book, so death is never a dead
        // end. Each campaign owns its own store lifetime (opened/disposed inside PlayOneCampaignAsync).
        while (true)
        {
            var result = await PlayOneCampaignAsync(db, keystore.Provider, keystore.Revocable, vault, name, seed, auto, rite, delayMs, debug, profile, keyboard: null).ConfigureAwait(false);
            if (result.Exit != ExitCodes.Ok)
                return result.Exit; // a tampered save: never silently restart over it

            // Only an interactive human gets a restart prompt; auto / scripted / quiet runs just leave.
            if (auto || profile.Quiet || Console.IsInputRedirected)
                return ExitCodes.Ok;

            if (!StartsNewBook(result.BookEnded, OfferNewBook))
                return ExitCodes.Ok;

            // A fresh book at the same path: remove the finished save and its vault — otherwise restore-on-boot
            // would resurrect the very game you just finished. The keystore stays; a new book reuses its keys.
            StoreComposition.DeleteDatabaseFiles(db);
            StoreComposition.DeleteVault(db);
            seed = null; // a brand-new, randomly-seeded campaign
        }
    }

    // Whether the player starts a new book: `offer` is called only after a book that ended, and only ENTER takes it.
    internal static bool StartsNewBook(bool bookEnded, Func<ConsoleKey> offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        return bookEnded && offer() == ConsoleKey.Enter;
    }

    // The new-book prompt: prints it and returns the key pressed.
    private static ConsoleKey OfferNewBook()
    {
        Console.WriteLine();
        Console.Write("  Press ENTER for a new book, or Q to quit.  ");
        return Console.ReadKey(intercept: true).Key;
    }

    // How one campaign closed: its exit code, and whether the book reached its end.
    internal readonly record struct CampaignEnd(int Exit, bool BookEnded);

    // Play (or resume, or just report-and-end) one campaign against a freshly-opened store. Returns the exit
    // code and whether the book ended. `keyboard` is the key source a player presses; null reads the console, a
    // keyboard when stdin is not redirected.
    internal static async Task<CampaignEnd> PlayOneCampaignAsync(
        string db, IKeyProvider keyProvider, bool revocable, string vault, string name, ulong? seed,
        bool auto, bool rite, int delayMs, bool debug, TerminalProfile profile, IInputSource? keyboard)
    {
        if (RiteWarning(rite, revocable, profile.Quiet) is { } warning)
        {
            Console.WriteLine(warning);
            Console.WriteLine();
        }

        // 1. Restore-on-boot: if the save is gone but the vault has a copy, the Archivist brings it back.
        if (!File.Exists(db) && await StoreComposition.RestoreFromVaultAsync(db, keyProvider, vault).ConfigureAwait(false) && !profile.Quiet)
            Console.WriteLine(FlavorBank.VaultRestored);

        // Real play uses wall-clock + GUID ids. The game is a pure function of the seed, so clock/ids never
        // affect it — and GUID ids are what make a resume safe (a MonotonicIdGenerator would restart at evt-1
        // and clash with ids the earlier session already wrote).
        var clock = new SystemClock();
        var ids = new GuidIdGenerator();

        await using var notifier = new EventNotifier();
        using var store = StoreComposition.Open(db, keyProvider, clock, ids, notifier, new FileSystemReplicationSink(vault));

        // 2. The Oath — fail closed on tamper.
        if (!OathSpeaker.Speak(store, profile).Intact)
            return new(ExitCodes.Divergence, BookEnded: false); // refuse the tail

        // 3. Fold — accelerated by a snapshot when there is a usable one (ADR-0090).
        //
        // Snapshots exist only where their key can be destroyed. The blob embeds the history of a floor the player may
        // later erase, so on a keystore that cannot revoke there is no honest way to keep one: a purge would clear the
        // live database and leave any vault replica readable forever. Fail loud and cache nothing, exactly as the Rite
        // refuses to pretend on the same keystore.
        var snapshots = revocable
            ? new EncryptedSnapshotStore(new SqliteSnapshotStore(store), keyProvider, StoreComposition.SnapshotKeyName)
            : null;
        var state = FoldBook(store, snapshots, profile);

        var runSeed = state.Position != 0 ? state.Seed : seed ?? NewSeed();
        var engine = new TurnEngine(
            store, store, EventRegistry.PreRebinding(), state, runSeed, DeterministicProfile.RunId(runSeed),
            store.Maintenance.ShredStreamKey,
            revocable ? store.Maintenance.RevokeScopeKey : null,
            // Erasure outranks the cache: a shred or the Rite purges every snapshot and destroys their key.
            snapshots is null ? null : () => PurgeSnapshots(snapshots, keyProvider, state.Name));

        // The Cartographer's Lens, built from the log the player already wrote: one Replayer.Rebuild answers a
        // question nobody asked while the history was being recorded. Built lazily on first look, then caught up
        // with only the events since (AtlasSource), so the drawn atlas cannot disagree with the log; lazily also
        // because engine.Resume() can itself append the lens.purchased the atlas waits for.
        CartographerLens? atlas = null;
        CartographerLens? AtlasNow() => atlas = AtlasSource.CatchUp(
            atlas, store, state.Scribe.LensesPurchased.Contains(LensName.Cartographer, StringComparer.Ordinal));

        // How a message is dismissed. A human presses a key (never a timer — a flashed line the player can't
        // read is worse than none), and we tell them so with "(press any key)". A watched demo self-advances on a
        // timer so it plays itself; a piped / CI run never blocks. `messageWaitsForKey` is the flag that both
        // shows the hint and picks the keypress path.
        var interactive = !auto && (keyboard is not null || !Console.IsInputRedirected);
        var messageWaitsForKey = interactive;
        var input = auto ? null : keyboard ?? InputSource.ForConsole();

        // Under --auto no play key acts, so the bar under the map names none: a key from a keyboard stops the bot, and
        // a redirected stdin is never read. The ending frame is drawn after the bot has stopped.
        var keyStopsBot = auto && !Console.IsInputRedirected;
        var watchBar = auto ? PageRenderer.WatchBar(keyStopsBot, profile.UseColor) : null;
        var endingBar = auto ? PageRenderer.WatchBar(keyStops: false, profile.UseColor) : null;
        Func<Task> awaitDismiss;
        if (interactive)
            awaitDismiss = () => { input!.Next(); return Task.CompletedTask; };
        else if (auto)
            awaitDismiss = () => Task.Delay(AutoDismissMs);
        else
            awaitDismiss = () => Task.CompletedTask;

        // Relaunching a finished book: the fold already shows the run is over. Show the ending (board + line) and
        // return — the caller offers a new book. (Playing it further would be a no-op.)
        if (state.RunEnded)
        {
            await RenderEndingAsync(engine, state, profile, awaitDismiss, messageWaitsForKey, endingBar).ConfigureAwait(false);

            // An interactive player is about to be offered a new book by the caller, so they are never stranded.
            // A scripted or piped run gets no prompt (the caller returns straight away) — and without a word
            // here the book looks alive rather than finished: the ending frame still carries the usual controls
            // bar, and every further key is silently swallowed, identically, forever. So say plainly that it is
            // over and how to begin again. Deliberately not in FlavorBank: that voice never names a mechanism, and
            // this line must name one to be useful.
            if (!profile.Quiet && !interactive)
                Console.WriteLine("  This book is finished. Open a new one with a different filename to begin again.");

            return new(ExitCodes.Ok, BookEnded: true);
        }

        if (state.Position == 0)
            engine.Start(name);
        else
            engine.Resume();

        // Interactive effects — render-only. The pulse needs colour; see Effects for what each one gates on.
        // The @ pulses so the eye finds you; each big beat pauses on a keypress (a demo self-advances).
        Func<Task> pulseTick = () => Task.Delay(PulseTickMs);
        Func<bool> keyInterrupt = () => !Console.IsInputRedirected && Console.KeyAvailable;
        await Effects.LaunchPulseAsync(Console.Out, engine.CurrentPage, state, profile, pulseTick, keyInterrupt, watchBar).ConfigureAwait(false);

        // 4. Play. A one-line bump hint is shown under the frame after a repeat bump into the same obstacle (the
        // first is silent — a repeat signals confusion); it persists across the blocked re-renders and clears on
        // the next real action.
        string? bumpHint = null;
        var pendingBump = BlockReason.None;
        while (!engine.IsOver)
        {
            if (!profile.Quiet)
            {
                PageRenderer.Render(Console.Out, engine.CurrentPage, state, profile, watchBar);
                if (bumpHint is not null)
                    Console.WriteLine(Ansi.Paint("  " + bumpHint, AnsiColor.BrightWhite, profile.UseColor));
            }

            PlayerAction? action;
            if (auto)
            {
                // A watched demo is skippable: any key ends it. Guarded so a redirected/CI --auto run never
                // touches the console.
                if (keyStopsBot && Console.KeyAvailable)
                {
                    Console.ReadKey(intercept: true);
                    break;
                }

                action = AutoScribe.Decide(state, engine.CurrentPage, chooseRite: rite);
            }
            else
            {
                var key = input!.Next();
                if (key is null)
                    break; // end of scripted input — the log already holds every turn

                // The help card and the atlas read their keys from this loop's source, and only on a keyboard.
                var overlay = PlayOverlays.Handle(key.Value.Char, Console.Out, interactive ? input : null, AtlasNow, state, profile);
                if (overlay != OverlayResult.NotAnOverlay)
                {
                    if (overlay == OverlayResult.AtlasNotLit)
                        bumpHint = FlavorBank.AtlasUnlit;
                    continue; // an overlay key spends no turn
                }

                var outcome = PlayerInput.Map(key.Value, state, engine.CurrentPage);
                if (outcome.Kind == InputOutcomeKind.Quit)
                    break; // 'q' — quit
                if (outcome.Kind == InputOutcomeKind.Blocked)
                {
                    // A deliberate shred with nothing to shred is explained on the first press (an intended key,
                    // not a wall-brush). A movement bump stays silent until the second time into the same
                    // obstacle — a single brush of a wall is not confusion.
                    if (outcome.Reason is BlockReason.NothingToShred or BlockReason.AlreadyShredded)
                    {
                        bumpHint = outcome.Reason == BlockReason.NothingToShred ? FlavorBank.NothingToShred : FlavorBank.AlreadyShredded;
                    }
                    else if (outcome.Reason != BlockReason.None)
                    {
                        if (outcome.Reason == pendingBump)
                            bumpHint = BumpHint(outcome.Reason);
                        pendingBump = outcome.Reason;
                    }

                    continue;
                }

                action = outcome.Action;
            }

            bumpHint = null; // a real action clears the hint and resets the bump streak
            pendingBump = BlockReason.None;

            // Record the facts a beat is detected from, then play the turn.
            var before = TurnFacts.Of(state);

            engine.PlayTurn(action.Value);

            if (!profile.Quiet)
            {
                if (NextBeat(before, state) is { } beat)
                    await Effects.RevealAsync(Console.Out, beat, profile, awaitDismiss, messageWaitsForKey).ConfigureAwait(false);

                // The mechanism, under --debug only: the stream and the two colliding versions behind a paradox,
                // which is the optimistic-concurrency conflict the README names. Printed with the beat rather than
                // through Effects.RevealAsync so a piped run gains no dismissal delay.
                if (debug && !before.Stalled && state.Echo.StallTurnsRemaining > 0)
                    Console.WriteLine(ParadoxDebugLine(state));
            }

            // A fresh floor is as disorienting as launch — re-pulse the scribe so the eye finds it on the new map
            // (same flash as startup; any key skips it). A no-op without colour.
            if (state.Scribe.Chapter > before.Chapter)
            {
                // The snapshot is taken here, in the play loop, never in TurnEngine: the replay oracle, `selfcheck`
                // and every committed fixture construct TurnEngine directly, so they can never see one.
                //
                // After the events it summarizes are committed, always - so a torn vault restore can only lose a
                // snapshot, never leave one claiming a sequence its log does not reach (UsableWatermark checks anyway).
                snapshots?.Save(new Snapshot
                {
                    ProjectionName = state.Name,
                    ThroughSequence = state.Position,
                    State = state.CaptureState(),
                    CreatedAt = clock.UtcNow,
                    StateVersion = state.StateVersion,
                });
                await Effects.LaunchPulseAsync(Console.Out, engine.CurrentPage, state, profile, pulseTick, keyInterrupt, watchBar).ConfigureAwait(false);
            }

            if (delayMs > 0)
                await Task.Delay(delayMs).ConfigureAwait(false);
        }

        await RenderEndingAsync(engine, state, profile, awaitDismiss, messageWaitsForKey, endingBar).ConfigureAwait(false);
        return new(ExitCodes.Ok, state.RunEnded);
    }

    // Fold the book back into state: from the newest usable snapshot when there is one, else from sequence 0. Prints
    // what the fold cost unless --quiet. The head is read in O(1), so the timing measures the fold, not a decrypt.
    internal static CampaignState FoldBook(SqliteEventStore store, EncryptedSnapshotStore? snapshots, TerminalProfile profile)
    {
        var state = new CampaignState(EventRegistry.PostRebinding());
        var head = store.LastSequence;
        var resumedFrom = snapshots is null ? 0 : UsableWatermark(snapshots, state.Name, state.StateVersion, head);
        var boot = System.Diagnostics.Stopwatch.StartNew();
        if (resumedFrom > 0)
            // Bounded by the head: UsableWatermark chose a snapshot at or below it, and an unbounded call would let the
            // replayer pick a newer one past the head, the very snapshot that check excluded.
            new Replayer(store).RebuildFromSnapshot(state, snapshots!, head);
        else
            new Replayer(store).Rebuild(state);
        boot.Stop();

        if (!profile.Quiet && head > 0)
            Console.WriteLine(BootLine(resumedFrom, head, boot.Elapsed.TotalMilliseconds, snapshots is not null));
        return state;
    }

    // What a beat is detected from: the state's facts just before a turn is played.
    private readonly record struct TurnFacts(bool Appeared, int Chapter, int Shreds, bool Stalled, IReadOnlyCollection<string> Lenses)
    {
        internal static TurnFacts Of(CampaignState state) => new(
            state.Echo.HasAppeared,
            state.Scribe.Chapter,
            state.Scribe.ShreddedChapters.Count,
            state.Echo.StallTurnsRemaining > 0,
            state.Scribe.LensesPurchased.ToArray());
    }

    // The beat line a turn earned, or null: the Echo waking, a descent, a shred, a paradox, or a lens lighting. At
    // most one per turn, in that order of precedence.
    private static string? NextBeat(TurnFacts before, CampaignState after) =>
        !before.Appeared && after.Echo.HasAppeared ? FlavorBank.EchoWakes
        : after.Scribe.Chapter > before.Chapter ? FlavorBank.Descend
        : after.Scribe.ShreddedChapters.Count > before.Shreds ? FlavorBank.ShredDone
        : !before.Stalled && after.Echo.StallTurnsRemaining > 0 ? FlavorBank.Paradox
        : after.Scribe.LensesPurchased.Count > before.Lenses.Count ? LensBeat(after.Scribe.LensesPurchased, before.Lenses)
        : null;

    // Every snapshot, then the key. In that order: a blob whose key is gone is already unreadable, but leaving the rows
    // behind would keep bytes in a file the operator believes was scrubbed.
    private static void PurgeSnapshots(EncryptedSnapshotStore snapshots, IKeyProvider keys, string projection)
    {
        foreach (var info in snapshots.ListInfo(projection))
            snapshots.Delete(projection, info.ThroughSequence);

        // A provider that cannot revoke never got snapshots (see the boot path), so it is always revocable here. If
        // the revoke fails anyway, nothing swallows it: the exception propagates to the engine, where a shred fails
        // the turn loudly and the Rite's own handling (TurnEngine.PerformEnding) decides its ending. The rows are
        // already gone by then; a key that survived would keep a vault replica's snapshots readable.
        if (keys is IRevocableKeyProvider revocable)
            revocable.RevokeKey(StoreComposition.SnapshotKeyName);
    }

    // The newest snapshot that is safe to restore from, or 0 for none. Two refusals, both checked here on metadata
    // alone, before the Replayer is asked:
    //  * a blob past the head. The library's gap guard cannot fire on this path, so a snapshot claiming sequence 500
    //    over a head of 400 would restore, fold an empty tail and report a position that never happened. A torn vault
    //    restore, or an older database dropped beside a newer vault, can produce one.
    //  * a blob of another StateVersion. RebuildFromSnapshot throws on a version mismatch rather than falling back,
    //    so without this check every save would refuse to boot after a StateVersion bump.
    // Either way the caller folds the log from zero, which is always correct.
    private static long UsableWatermark(EncryptedSnapshotStore snapshots, string projection, int stateVersion, long head)
    {
        var newest = snapshots.ListInfo(projection)
            .Where(info => info.ThroughSequence <= head && info.StateVersion == stateVersion)
            .OrderByDescending(info => info.ThroughSequence)
            .FirstOrDefault();
        return newest?.ThroughSequence ?? 0;
    }

    // One number, and it has to be honest: what the boot fold cost and how much of the log it read, so a reader can
    // see the snapshot working. `resumedFrom` is the snapshot's watermark (0 = none). Three states: no snapshots on
    // this keystore, none yet, or resumed. Suppressed under --quiet, where a wall-clock figure would be a flake.
    internal static string BootLine(long resumedFrom, long head, double milliseconds, bool snapshotsAvailable) =>
        !snapshotsAvailable
            ? string.Create(CultureInfo.InvariantCulture,
                $"folded {head} events in {milliseconds:F0} ms - no snapshots here (this keystore cannot destroy a key)")
            : resumedFrom <= 0
                ? string.Create(CultureInfo.InvariantCulture,
                    $"folded {head} events in {milliseconds:F0} ms - no snapshot yet")
                : string.Create(CultureInfo.InvariantCulture,
                    $"resumed at event {resumedFrom} of {head} in {milliseconds:F0} ms - the rest came from a snapshot");

    // The Rite needs a key that can be destroyed. On the unprotected-file fallback the engine's revoke branch is never
    // wired, so a requested Rite appends a plain walk-away; this says so up front instead of showing a different ending.
    internal static string? RiteWarning(bool rite, bool revocable, bool quiet) =>
        rite && !revocable && !quiet ? FlavorBank.RiteUnavailable : null;

    // The mechanism line for a snare, built from the fold. Extracted so a test can assert its content against a
    // real snared state: no deterministic seed reaches a snare (the bot never contests a plate the Echo is about
    // to press), so the printing path cannot be driven through the play verb by any fixture. The engineered
    // scenario in ParadoxCursorTests can produce the state, so the assertion is made where it is honest.
    internal static string ParadoxDebugLine(CampaignState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return string.Create(CultureInfo.InvariantCulture,
            $"  [debug] optimistic concurrency on '{state.Echo.LastParadoxStream}': expected version {state.Echo.LastParadoxExpectedVersion}, found {state.Echo.LastParadoxActualVersion}: the Echo lost the write.");
    }

    // Show the ending so it is seen: draw the final board (on a catch the Echo is drawn on your tile — it
    // overtook you, which is the whole "why did I die?" answer, made visual), then the outcome line, and wait
    // for a keypress so it never just flashes past. A demo self-advances; --quiet skips it entirely.
    private static async Task RenderEndingAsync(TurnEngine engine, CampaignState state, TerminalProfile profile, Func<Task> awaitDismiss, bool waitForKey, string? bar)
    {
        if (profile.Quiet)
            return;

        if (profile.ClearScreen)
            Console.Write(Ansi.ClearScreen);
        Console.Write(PageRenderer.Compose(engine.CurrentPage, state, profile, bar: bar));

        var line = state.Outcome switch
        {
            RunOutcome.Caught => FlavorBank.Catch,
            RunOutcome.Revoked => FlavorBank.Revoked,
            RunOutcome.WalkedAway => FlavorBank.WalkedAway,
            RunOutcome.Escaped => FlavorBank.Escaped,
            _ => "The book waits, unfinished, for your return.",
        };
        await Effects.RevealAsync(Console.Out, line, profile, awaitDismiss, waitForKey).ConfigureAwait(false);
    }

    // Which lens lit, by naming the one that was added — not by inferring it from the count, which cannot tell the
    // two lenses apart once both are owned. Internal so a test can drive the selection.
    internal static string LensBeat(IReadOnlyCollection<string> ownedNow, IReadOnlyCollection<string> ownedBefore)
    {
        ArgumentNullException.ThrowIfNull(ownedNow);
        ArgumentNullException.ThrowIfNull(ownedBefore);
        var lit = ownedNow.FirstOrDefault(l => !ownedBefore.Contains(l, StringComparer.Ordinal));
        return string.Equals(lit, LensName.Cartographer, StringComparison.Ordinal)
            ? FlavorBank.CartographerLit
            : FlavorBank.LensLit;
    }

    // The one-line explanation for a repeated bump — names what blocks the way and how it opens. In the book's
    // voice (FlavorBank), never a mechanism word.
    private static string BumpHint(BlockReason reason) => reason switch
    {
        BlockReason.LockedDoor => FlavorBank.BumpLockedDoor,
        BlockReason.SealedGate => FlavorBank.BumpSealedGate,
        _ => FlavorBank.BumpWall,
    };

    // A one-off, non-reproducible seed for a fresh interactive game (crypto RNG, not System.Random).
    private static ulong NewSeed() => BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(sizeof(ulong)));
}
