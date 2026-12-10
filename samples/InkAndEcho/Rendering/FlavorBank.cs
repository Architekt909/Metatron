using System.Globalization;
using InkAndEcho.Engine;
using MetatronGameKit.Composition;

namespace InkAndEcho.Rendering;

/*
  FlavorBank — the book's voice. The copy register is load-bearing (a version conflict that prints like an
  error is a bug; one that prints like a haunting is the feature), so the house anchors from
  `docs/plans/ink-and-echo/DESIGN.md` live here as one source of truth. Melancholy-wry gothic; short lines; the book is the narrator. Mechanism words
  (ConcurrencyException, stream, SQLite) never appear in fiction — they live only in the tutorial comments and
  the README lesson table, where they are the point.

  Nothing in this file ever enters a payload. Flavor is render-time only — that is the granularity law, and it
  is why replay is exact regardless of how the book chooses to speak.
*/
internal static class FlavorBank
{
    // House anchors (`docs/plans/ink-and-echo/DESIGN.md`) — keep the register consistent around these.
    internal const string Paradox = "The Echo reaches for a key that is no longer written. The ink blots.";
    internal const string VaultRestored = "She always keeps a copy.";
    internal const string TamperRefusal = "This is not the book you wrote.";
    internal const string Catch = "Your past catches up. It always knew the way.";

    // The ending of an older save whose run.ended says RunOutcome.Escaped. Nothing writes that outcome, but such
    // a save still opens and still prints its ending.
    internal const string Escaped = "The last page. You close the book, and it lets you.";
    internal const string Revoked = "Every page still bound goes dark at once. There was a book here. There is not.";
    internal const string WalkedAway = "You leave the book on its shelf, still legible, still true.";
    internal const string RiteUnavailable = "In this realm the keys live under the doormat; true forgetting is not hers to give.";

    // The beat lines the effects speak once, so a cold-open player notices each mechanic the moment it happens.
    internal const string EchoWakes = "Twelve turns behind you, the ink begins to move. The Echo wakes.";
    internal const string Descend = "You take the stairs down. The page turns behind you.";
    internal const string ShredDone = "You tear the finished chapter from the book. Its trail comes away with the page: when the Echo reaches the tear, it loses the thread and stumbles onto THIS floor, searching. Watch it wander while you run. (The ink you gathered there is gone with it.)";
    internal const string LensLit = "The margin fills in. The faint : marks ahead now trace where your Echo is about to step. Its future is the trail you already left.";

    // The Cartographer's own words, distinct from the Habit lens's line above, which describes a forecast the
    // Cartographer does not draw. PlayCommand.LensBeat picks the line by which lens became owned.
    internal const string CartographerLit = "The lens drinks every chapter behind you in a blink, and the atlas is yours.";

    // The atlas key pressed before the Cartographer's Lens is owned. Its number is the lens's ink threshold.
    internal static string AtlasUnlit { get; } = string.Create(
        CultureInfo.InvariantCulture,
        $"The atlas is still dark. It lights at {GameRules.CartographerLensThreshold} ink.");

    // Bump hints — spoken only after a second bump into the same obstacle (the first is silent; a repeat means
    // confusion). They name what blocks the way and how it opens, so a shut door never reads as a bug.
    internal const string BumpLockedDoor = "A locked door. Find its key, the k, and walk in; it opens for you.";
    internal const string BumpSealedGate = "A sealed gate. Step onto its plate, the _, to raise it.";
    internal const string BumpWall = "Only ink seeps through these walls. There is no way through here.";

    // Pressed shred on the first page: there is no finished chapter to tear out yet. Spoken on the first press
    // (a deliberate key, not a wall-brush), so "s did nothing" never reads as a broken key.
    internal const string NothingToShred = "There is nothing to tear out yet: you can only shred a chapter you have finished and left behind. Descend first.";

    // Pressed shred when the last finished chapter is already gone. Spoken on the first press for the same reason:
    // this is the panic button, and silence at the moment a player reaches for it reads as a broken key.
    internal const string AlreadyShredded = "That page is already torn out. There is nothing left behind you to lose.";

    // The boot Oath, spoken as the book verifying its own stitches (the integrity check made diegetic).
    internal static string OathLine(BootOath.OathResult oath) =>
        oath.Intact
            ? string.Create(CultureInfo.InvariantCulture, $"The binding is intact. {oath.CheckedCount} stitches hold.")
            : oath.DivergenceSequence is { } seq
                ? string.Create(CultureInfo.InvariantCulture, $"{TamperRefusal} A stitch is wrong at line {seq}.")
                : TamperRefusal;
}
