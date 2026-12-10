using System.Text.Json.Serialization;
using Metatron.Serialization;

namespace InkAndEcho.Events;

/*
  GameEvents — the whole vocabulary of the book: every kind string the game ever writes, the payload record
  behind each, and the source-generated JSON context that (de)serializes them trim/AOT-safely.

  Three things a game dev should take from this file:

  1. A `kind` is a forever contract. Every string in GameEventKind is permanent — once written to a log it can
     never be renamed (an old save would stop deserializing). When a shape must change you mint a NEW suffixed
     kind and keep the old one readable. We do exactly that once: the "Rebinding" evolves `scribe.moved` (v1)
     into `scribe.moved.v2` (adds `facing`); see EventRegistry + ScribeMovedV1/V2 below.

  2. Payloads carry semantic state and resolved outcomes only — never flavor text, never anything a fold can
     recompute. A move stores its delta (dx,dy), not a sentence about walking; the position is folded. (Flavor
     lives in Rendering/, never in a payload — that is the granularity law, and it is why replay is exact.)

  3. Movement is a delta, not an absolute tile, on purpose. The Echo — your own stream replayed 12 turns behind
     — re-executes each move-delta from ITS OWN trailing position ("it turns left where you turned left"), and
     the v1->v2 upcaster derives `facing` from that same delta as a pure function (no fold context needed). One
     modelling choice pays off in both the antagonist and the schema-evolution demo.

  Turns are global and monotonic across the whole run (turn 1, 2, 3, …), which is why the Echo can be replaying
  a chapter you have since shredded (its lagged turn falls on a tombstone → it goes blind and loses the thread for
  a lost spell). Every
  turn-scoped payload carries `turn`; lag is measured in turns via this field, never in raw sequence.
*/

// The permanent kind strings. Never rename one; add a suffixed kind instead (see scribe.moved.v2).
internal static class GameEventKind
{
    // Run spine (stream "run").
    internal const string RunStarted = "run.started";
    internal const string ChapterEntered = "chapter.entered";
    internal const string ChapterCompleted = "chapter.completed";
    internal const string ChapterShredded = "chapter.shredded";
    internal const string LensPurchased = "lens.purchased";
    internal const string EditionRebound = "edition.rebound";
    internal const string VaultRestored = "vault.restored";
    internal const string RunEnded = "run.ended";

    // Player actions on a chapter floor (stream "chNN").
    internal const string ChapterBound = "chapter.bound";
    internal const string ScribeMoved = "scribe.moved";          // v1 (pre-Rebinding)
    internal const string ScribeMovedV2 = "scribe.moved.v2";     // v2 (post-Rebinding, adds facing)
    internal const string ScribeUnlocked = "scribe.unlocked";
    internal const string ScribeTook = "scribe.took";
    internal const string ScribePressed = "scribe.pressed";
    internal const string ScribeDescended = "scribe.descended";

    // Object transitions (streams "chNN.door.<k>" / ".plate.<k>" / ".gate.<k>").
    internal const string DoorOpened = "door.opened";
    internal const string PlatePressed = "plate.pressed";
    internal const string GateMoved = "gate.moved";

    // The Echo (stream "echo").
    internal const string EchoActed = "echo.acted";
    internal const string EchoDrifted = "echo.drifted"; // legacy: read in older saves; the engine does not write it
    internal const string EchoStalled = "echo.stalled";
    internal const string EchoLost = "echo.lost";
    internal const string ParadoxBloomed = "paradox.bloomed";
}

// The outcome strings on run.ended. Kept as constants so the fold and the fiction agree on the spelling.
internal static class RunOutcome
{
    // Legacy: nothing writes it (a run ends caught, walked away or revoked), but an older save that ended this
    // way still folds and still prints its ending, so the value stays readable.
    internal const string Escaped = "escaped";
    internal const string Caught = "caught";
    internal const string Revoked = "revoked";
    internal const string WalkedAway = "walked-away";
}

// The lenses (see Projection/Lenses.cs). Constants so lens.purchased and the projections agree.
internal static class LensName
{
    internal const string Cartographer = "cartographer";
    internal const string Habit = "habit";
}

// The item kinds on scribe.took. Constants for the same reason: the writer and the fold agree on the spelling.
internal static class ItemKind
{
    internal const string Key = "key";
    internal const string Ink = "ink";
}

// A step direction, stored as a stable string in scribe.moved.v2's `facing`. Derived purely from the move
// delta (screen coordinates: y grows downward, so north is dy = -1). A zero delta (a Wait) has no facing.
internal static class Facing
{
    internal const string None = "none";
    internal const string North = "north";
    internal const string East = "east";
    internal const string South = "south";
    internal const string West = "west";

    internal static string FromDelta(int dx, int dy) => (dx, dy) switch
    {
        (0, -1) => North,
        (1, 0) => East,
        (0, 1) => South,
        (-1, 0) => West,
        _ => None,
    };
}

// ---- Run spine (stream "run") ---------------------------------------------------------------------------

// Opens the run. Seed regrows the entire campaign (maps, echo, everything); ScribeName is player-chosen and is
// sanitized before it is ever logged or drawn (Ansi.Sanitize) — a payload never holds hostile control bytes.
internal sealed record RunStarted(
    [property: JsonPropertyName("seed")] ulong Seed,
    [property: JsonPropertyName("scribeName")] string ScribeName) : IEvent;

internal sealed record ChapterEntered(
    [property: JsonPropertyName("chapter")] int Chapter,
    [property: JsonPropertyName("turn")] int Turn) : IEvent;

internal sealed record ChapterCompleted(
    [property: JsonPropertyName("chapter")] int Chapter,
    [property: JsonPropertyName("turn")] int Turn) : IEvent;

// Records a shred: the chapter erased, when, and how much ink its gains forfeited (for the fold's un-happen).
internal sealed record ChapterShredded(
    [property: JsonPropertyName("chapter")] int Chapter,
    [property: JsonPropertyName("turn")] int Turn,
    [property: JsonPropertyName("inkForfeited")] int InkForfeited) : IEvent;

internal sealed record LensPurchased(
    [property: JsonPropertyName("lens")] string Lens,
    [property: JsonPropertyName("turn")] int Turn,
    [property: JsonPropertyName("inkSpent")] int InkSpent) : IEvent;

// The Rebinding beat: from here on the written move shape is scribe.moved.v2. Folded to know the write edition.
internal sealed record EditionRebound(
    [property: JsonPropertyName("turn")] int Turn) : IEvent;

// Appended after a boot that restored the save from the vault, so the resurrection is itself on the record.
internal sealed record VaultRestored(
    [property: JsonPropertyName("turn")] int Turn) : IEvent;

// Ends the run. Outcome is one of RunOutcome.* (caught | walked-away | revoked; escaped only in older saves).
internal sealed record RunEnded(
    [property: JsonPropertyName("turn")] int Turn,
    [property: JsonPropertyName("outcome")] string Outcome) : IEvent;

// ---- Player actions on a chapter floor (stream "chNN") --------------------------------------------------

// The first event on a chapter stream: pins the generated map by a manifest hash, so replay/verify can prove
// the floor the player walked is the floor the seed produces (the map is never stored, only regenerated).
internal sealed record ChapterBound(
    [property: JsonPropertyName("chapter")] int Chapter,
    [property: JsonPropertyName("mapManifestHash")] string MapManifestHash) : IEvent;

// A step, as a delta. v1 (pre-Rebinding). One of the four cardinal steps, or (0,0) for a Wait.
internal sealed record ScribeMovedV1(
    [property: JsonPropertyName("turn")] int Turn,
    [property: JsonPropertyName("dx")] int Dx,
    [property: JsonPropertyName("dy")] int Dy) : IEvent;

// The evolved step (post-Rebinding): the same delta plus a resolved `facing` (Facing.*), which the upcaster
// backfills for old v1 events from their delta alone.
internal sealed record ScribeMovedV2(
    [property: JsonPropertyName("turn")] int Turn,
    [property: JsonPropertyName("dx")] int Dx,
    [property: JsonPropertyName("dy")] int Dy,
    [property: JsonPropertyName("facing")] string Facing) : IEvent;

// Opened an adjacent locked door with a held key. DoorKey names the door's object stream suffix.
internal sealed record ScribeUnlocked(
    [property: JsonPropertyName("turn")] int Turn,
    [property: JsonPropertyName("doorKey")] string DoorKey) : IEvent;

// Picked up a thing on the current tile. ItemKind is one of ItemKind.* (key | ink); ItemId names the key; Ink is
// the ink gained (0 for a key, a positive amount for ink).
internal sealed record ScribeTook(
    [property: JsonPropertyName("turn")] int Turn,
    [property: JsonPropertyName("itemKind")] string ItemKind,
    [property: JsonPropertyName("itemId")] string ItemId,
    [property: JsonPropertyName("ink")] int Ink) : IEvent;

// Stepped onto a pressure plate. PlateKey names the plate's object stream suffix.
internal sealed record ScribePressed(
    [property: JsonPropertyName("turn")] int Turn,
    [property: JsonPropertyName("plateKey")] string PlateKey) : IEvent;

// Took the stairs down, sealing the chapter. Chapter is the one just left.
internal sealed record ScribeDescended(
    [property: JsonPropertyName("turn")] int Turn,
    [property: JsonPropertyName("chapter")] int Chapter) : IEvent;

// ---- Object transitions (streams "chNN.door.<k>" / ".plate.<k>" / ".gate.<k>") --------------------------

// A door became open. ByEcho distinguishes the player's in-batch open from the Echo's expected-version open
// (the writer-role split is the concurrency lesson; the fold treats "open" as "open" either way).
internal sealed record DoorOpened(
    [property: JsonPropertyName("turn")] int Turn,
    [property: JsonPropertyName("doorKey")] string DoorKey,
    [property: JsonPropertyName("byEcho")] bool ByEcho) : IEvent;

internal sealed record PlatePressed(
    [property: JsonPropertyName("turn")] int Turn,
    [property: JsonPropertyName("plateKey")] string PlateKey,
    [property: JsonPropertyName("byEcho")] bool ByEcho) : IEvent;

// A gate moved. Open=true it rose (passable), false it fell. Driven by its plate's pressed state.
internal sealed record GateMoved(
    [property: JsonPropertyName("turn")] int Turn,
    [property: JsonPropertyName("gateKey")] string GateKey,
    [property: JsonPropertyName("open")] bool Open,
    [property: JsonPropertyName("byEcho")] bool ByEcho) : IEvent;

// ---- The Echo (stream "echo") ---------------------------------------------------------------------------

// The Echo performed the player's turn-(N−12) action. ReplayOfTurn is that lagged turn; X,Y is the Echo's
// resolved position after acting (logged so replay/resume never re-simulates the rule).
internal sealed record EchoActed(
    [property: JsonPropertyName("turn")] int Turn,
    [property: JsonPropertyName("replayOfTurn")] int ReplayOfTurn,
    [property: JsonPropertyName("x")] int X,
    [property: JsonPropertyName("y")] int Y) : IEvent;

// Legacy: the shape a blind lagged turn had before echo.lost replaced it. Older saves still carry it, so it stays
// registered and folds (the Echo wandered one step off-screen and its cursor advanced). Nothing appends it now; the
// registry cannot refuse it (see EventRegistry.RegisterCommon for why).
internal sealed record EchoDrifted(
    [property: JsonPropertyName("turn")] int Turn,
    [property: JsonPropertyName("x")] int X,
    [property: JsonPropertyName("y")] int Y) : IEvent;

// The Echo lost the thread: you shredded the chapter it was mid-way through replaying, so it can no longer read
// its own next step. It stumbles onto your current floor (Chapter) and wanders there, blind, for a bounded
// spell — the cursor does NOT advance, so it falls behind — until it re-locks onto your trail (an echo.acted).
// X,Y is the resolved wander position on that floor (logged, so replay/resume never re-simulate the rule).
internal sealed record EchoLost(
    [property: JsonPropertyName("turn")] int Turn,
    [property: JsonPropertyName("chapter")] int Chapter,
    [property: JsonPropertyName("x")] int X,
    [property: JsonPropertyName("y")] int Y) : IEvent;

// The Echo stalled: a snare fired (see ParadoxBloomed) and the paradox cursor is held. The Echo freezes in the
// ink-blot for one turn (position unchanged, so it is not logged) and its replay cursor does NOT advance — so
// after SnareStallTurns of these it re-reads the very line it was snared on. This is what makes a snare "buy
// time, never delete history": the stalled action replays later, nothing is skipped. It is a distinct close
// event (not echo.acted) so every turn still has exactly one Echo close — the crash-recovery and
// one-close-per-turn invariants hold through a stall.
internal sealed record EchoStalled(
    [property: JsonPropertyName("turn")] int Turn) : IEvent;

// A snare fired: the Echo's expected-version object append conflicted because the player moved that same
// object stream this turn. We log the exception's own numbers (expected vs actual) — teach by logging.
internal sealed record ParadoxBloomed(
    [property: JsonPropertyName("turn")] int Turn,
    [property: JsonPropertyName("streamId")] string StreamId,
    [property: JsonPropertyName("expectedVersion")] long ExpectedVersion,
    [property: JsonPropertyName("actualVersion")] long ActualVersion) : IEvent;

/*
  The source-generated JSON context. It keeps default options, as Freeze(context) requires; the camelCase property
  names come from [JsonPropertyName] on each payload property and give stable, readable payload JSON. Source
  generation (ADR-0055) makes (de)serialization trim/AOT-safe — no runtime reflection over these types. It
  must list every payload type, current and historical revision (both ScribeMovedV1 and V2): registry.Freeze
  validates that coverage up front and throws if one is missing, so a forgotten type fails the build, not a
  player's save.
*/
[JsonSerializable(typeof(RunStarted))]
[JsonSerializable(typeof(ChapterEntered))]
[JsonSerializable(typeof(ChapterCompleted))]
[JsonSerializable(typeof(ChapterShredded))]
[JsonSerializable(typeof(LensPurchased))]
[JsonSerializable(typeof(EditionRebound))]
[JsonSerializable(typeof(VaultRestored))]
[JsonSerializable(typeof(RunEnded))]
[JsonSerializable(typeof(ChapterBound))]
[JsonSerializable(typeof(ScribeMovedV1))]
[JsonSerializable(typeof(ScribeMovedV2))]
[JsonSerializable(typeof(ScribeUnlocked))]
[JsonSerializable(typeof(ScribeTook))]
[JsonSerializable(typeof(ScribePressed))]
[JsonSerializable(typeof(ScribeDescended))]
[JsonSerializable(typeof(DoorOpened))]
[JsonSerializable(typeof(PlatePressed))]
[JsonSerializable(typeof(GateMoved))]
[JsonSerializable(typeof(EchoActed))]
[JsonSerializable(typeof(EchoDrifted))]
[JsonSerializable(typeof(EchoStalled))]
[JsonSerializable(typeof(EchoLost))]
[JsonSerializable(typeof(ParadoxBloomed))]
internal sealed partial class GameJsonContext : JsonSerializerContext;
