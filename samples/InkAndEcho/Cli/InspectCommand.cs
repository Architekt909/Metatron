using System.Globalization;
using InkAndEcho.Composition;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Rendering;
using Metatron;
using Metatron.Projections;
using Metatron.Sqlite;
using MetatronGameKit.Cli;
using MetatronGameKit.Composition;

namespace InkAndEcho.Cli;

/*
  `inspect <db> [sequence]` — the forensic time-travel tool. Rebuild the campaign state as it stood after any
  past event and render that exact frame. This is the game-dev's answer to "what did the player see three turns
  before the bug?": with an event-sourced save you don't add logging and hope to reproduce — you RebuildEphemeral
  to the sequence in question and look. (Metatron capability: replay-to-sequence / time-travel. In a game you
  reach for it to reconstruct any historical state deterministically from the log alone — no snapshots, no save
  scumming, no "add a debug print and replay the whole session".)

  Unlike `play`/`replay`, inspect does not fail closed on a tamper divergence: it is the tool you reach for when
  a book is broken, so it reports the Oath as information and proceeds. With no sequence it inspects the head.
*/
internal static class InspectCommand
{
    internal static int Run(CommandLine cmd)
    {
        var db = cmd.Positionals.Count > 0 ? cmd.Positionals[0] : InkAndEchoCli.DefaultBookPath;
        var profile = InkAndEchoCli.ResolveProfile(cmd);

        // Optional positional target sequence; hostile input is a clean usage error, never a crash.
        long? requested = null;
        if (cmd.Positionals.Count > 1)
        {
            if (!long.TryParse(cmd.Positionals[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) || s < 0)
                throw new UsageException(string.Create(CultureInfo.InvariantCulture, $"the sequence to inspect must be a non-negative integer (got '{cmd.Positionals[1]}')."));
            requested = s;
        }

        if (!File.Exists(db))
            throw new UsageException($"no book at '{db}' to inspect. Play one first with: play {db}");

        var keystore = KeystoreSelector.Select(db);
        using var store = StoreComposition.Open(db, keystore.Provider, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());

        // The Oath is spoken first, before the log is read. A forged payload throws during the scan below, so an
        // Oath spoken later would never be heard: inspect, the verb whose job is to examine a broken book, would
        // die on it having reported nothing. Speaking first costs a chain walk on a path already doing a full fold,
        // and it is what lets everything below narrow its catch to `when (!oath.Intact)`: with an intact chain a
        // read that throws is a real tool failure and must still exit 2, never be dressed up as damage.
        var oath = OathSpeaker.Speak(store, profile); // information only — inspect proceeds even on divergence

        // The head is the last event's sequence (ReadFrom returns ascending). Zero ⇒ an empty book.
        //
        // This scan is where a forged book dies: a read decrypts every payload it returns, so one doctored blob
        // throws here, before any fold. The bulk read is all-or-nothing (ReadFrom materialises the whole list), so
        // the damage is located line by line below.
        var head = 0L;
        long? unreadableFrom = null;
        var damage = string.Empty;
        try
        {
            foreach (var e in store.ReadFrom(0))
                head = e.Sequence;
        }
        catch (Exception ex) when (!oath.Intact)
        {
            // So on a book already known to be damaged, find the edge of the readable part the only way an
            // all-or-nothing read allows: ask for one line at a time until one refuses. It costs a query per event
            // and runs only on this path, which is the right trade — a forensic tool that answers "readable to
            // line N" is worth far more than a fast one that answers "unreadable".
            damage = ex.Message;
            head = LastReadableSequence(store);
            unreadableFrom = head + 1;
        }

        if (head == 0)
        {
            if (unreadableFrom is null)
            {
                Console.WriteLine("This book has no events yet: nothing to inspect.");
                return ExitCodes.Ok;
            }

            // Damaged from its very first line: there is no readable prefix to render, so say so and stop.
            Console.Error.WriteLine($"This book is unreadable from its first line: {damage}");
            return ExitCodes.Divergence;
        }

        // A request past the damage is answered with what exists, not refused: the reader asked to see the book
        // and the honest reply is the furthest state that can be reconstructed, plus a line saying where it stops.
        // A request wholly below the damage is answered in full, so it is not a partial answer (see the exit codes
        // at the end); the damage is still reported, as information.
        var target = requested ?? head;
        var partialAnswer = false;
        if (unreadableFrom is { } bad)
        {
            Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"This book cannot be read past line {bad}: {damage}"));
            // With no line named, the reader asked for the book's last line, which lies past the damage.
            partialAnswer = requested is not { } asked || asked >= bad;
            if (partialAnswer)
            {
                Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  Lines 1–{head} are still readable, so this is the book as it stood at line {head}. Inspect any of them with: inspect {db} <line>"));
                target = head;
            }
            else
            {
                Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  Lines 1–{head} are still readable, and line {target} is one of them, so this answer is complete."));
            }
        }

        // A damaged log can also refuse to fold even when every payload decrypts — a rewritten-but-well-framed
        // payload is bytes the deserializer cannot read. Saying where reconstruction stopped beats a stack trace
        // or a pretended state. Exit 3 (divergence) is what `metatron verify` and play/replay already use for a
        // broken chain, so a script can tell "the book is damaged" (3) from "the tool failed" (2).
        // Cold on purpose, like `replay` and for the same reason: this is the forensic verb, and folding from the log
        // alone is the property it exists to demonstrate. It must not be handed the snapshot store (ADR-0090).
        CampaignState state;
        try
        {
            state = unreadableFrom is null
                // The clean path: time-travel through the Replayer, which folds by page. The tombstone law inside
                // the projection means a shredded past chapter reconstructs as its erased self here too — the
                // record is the only truth.
                ? new Replayer(store).RebuildEphemeral(() => new CampaignState(EventRegistry.PostRebinding()), target)
                : PrefixFold(store, target);
        }
        catch (Exception ex) when (!oath.Intact)
        {
            Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"This book cannot be rebuilt past the damage: {ex.Message}"));
            if (oath.DivergenceSequence is { } seq)
            {
                Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  The Oath named line {seq} as the first wrong stitch; every event before it is still readable with: inspect {db} {seq - 1}"));
            }

            return ExitCodes.Divergence;
        }

        if (profile.Quiet)
        {
            // Machine-readable: the canonical one-line snapshot (what the goldens/parity oracle compare on).
            Console.WriteLine(state.StateSnapshot());
            return partialAnswer ? ExitCodes.Divergence : ExitCodes.Ok;
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Here is the book as it stood after event {Math.Min(target, head)} of {head} (turn {state.Turn}, chapter {state.Scribe.Chapter}):"));

        PageRenderer.Render(Console.Out, new ReplayView().PageFor(state), state, profile);
        WriteStorageLine(store);
        // A broken Oath alone is still exit 0 — that is the documented contract, and the Oath line already told the
        // reader. Exit 3 is reserved for "part of what you asked for could not be read", which a script must not
        // mistake for a complete answer. A line below the damage was read in full, so it is exit 0 too.
        return partialAnswer ? ExitCodes.Divergence : ExitCodes.Ok;
    }


    // A paged fold cannot deliver a damaged book's readable prefix, which is why this exists beside the Replayer.
    // Replayer folds a page at a time, and the page holding the forged event throws while it is read, before any of
    // its rows is applied. Reading one line per query folds exactly as far as the book can be read.
    private static CampaignState PrefixFold(SqliteEventStore store, long target)
    {
        var state = new CampaignState(EventRegistry.PostRebinding());
        var cursor = 0L;
        while (cursor < target)
        {
            var one = store.ReadFrom(cursor, 1);
            if (one.Count == 0)
                break;
            state.Apply(one[0]);
            cursor = one[0].Sequence;
        }

        return state;
    }

    // How far the log can be read at all, on a book whose chain is already known broken. One line per query,
    // stopping at the first that will not decode — the cursor is the last line that DID. A read that throws is the
    // answer here, not a failure, which is why the catch is broad and does nothing with the exception: the caller
    // already holds the message from the bulk read and reports it.
    private static long LastReadableSequence(SqliteEventStore store)
    {
        var last = 0L;
        while (true)
        {
            IReadOnlyList<EventEnvelope> one;
            try
            {
                one = store.ReadFrom(last, 1);
            }
            catch (Exception)
            {
                return last;
            }

            if (one.Count == 0)
                return last;
            last = one[0].Sequence;
        }
    }

    // What the log costs on disk, from the same ICompactionMaintenance the game already injects for shredding —
    // no new API and no new dependency. Non-quiet only, for the reason in ReplayCommand.
    //
    // It degrades to silence rather than failing the verb. `inspect` is the one verb documented to report and
    // proceed on a damaged book, and the stats read is not free of failure modes: the WAL size is a filesystem
    // call whose sidecar can vanish between the existence check and the length read. A cosmetic line must never
    // turn a forensic tool into exit 2. An empty log is also reachable here on paper, so the division is guarded.
    private static void WriteStorageLine(SqliteEventStore store)
    {
        try
        {
            var stats = store.Maintenance.GetStorageStats();
            var bytesPerEvent = stats.EventCount > 0
                ? string.Create(CultureInfo.InvariantCulture, $", {(stats.DatabaseFileBytes + stats.WalFileBytes) / stats.EventCount} bytes/event")
                : string.Empty;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{stats.EventCount} events, {stats.DatabaseFileBytes / 1024} KB book + {stats.WalFileBytes / 1024} KB journal{bytesPerEvent}."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Deliberately silent: the book has already been rendered, which is what the reader asked for.
        }
    }
}
