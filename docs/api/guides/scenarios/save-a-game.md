# Save a game (or any app state)

You want the player's progress to survive a quit, a crash or a power cut, and you want to load it back exactly. With
Metatron there is no separate save file and no "save" button to forget. Every move is an event in the log, and
loading a save means folding the log back into the game state.

The code on this page comes from **Slime & Sequence**, the sample game in
[samples/DragonSlime](https://github.com/Architekt909/Metatron/tree/main/samples/DragonSlime), from the game kit
that **Ink & Echo** uses, and from [sample 07](https://github.com/Architekt909/Metatron/tree/main/samples/07-snapshots).

## Steps

### 1. Open the save

A save is one encrypted SQLite file. The store opens it, creates it if it is new, and brings its tables up to date.
The sample asks a key provider for a 32-byte key under a fixed name, then turns the key into the file's password:

[!code-csharp[](../../../../samples/DragonSlime/Composition/StoreComposition.cs#scenario-open-save)]

The first run creates a random key and keeps it. Every later run gets the same key back, so the same file opens.

The game passes its key as a password, which works. A new program should pass the 32 bytes as `RawKey` instead: it
skips the key derivation a password costs on every connection ([Keys](../essentials/keys.md) explains both). A save
made with a password opens only with that password, so a game that has shipped converts its saves once with
<xref:Metatron.Sqlite.SqliteEventStore.MigrateToRawKeyAsync*>.

`UnprotectedFileKeyProvider` keeps the key in a plain file beside the save, which suits a sample. A shipped game
should keep the key in the operating system's key store: <xref:Metatron.Sqlite.KeyProviderSelector> picks the one
for the machine it runs on.

### 2. Load the save: fold the log

The game state is a projection: a class that implements <xref:Metatron.Projections.IProjection> and folds each
event into its fields. To load, the game makes an empty state and rebuilds it from the log:

[!code-csharp[](../../../../samples/DragonSlime/Cli/PlayCommand.cs#scenario-load-save)]

A new game finds an empty log and gets the starting state. A resumed game gets exactly the state it had when it
stopped.

### 3. Play a turn: append, then apply

The engine collects one turn's events, appends them as one batch, and applies the stored events to the live state:

[!code-csharp[](../../../../samples/DragonSlime/Engine/GameEngine.cs#scenario-commit-turn)]

A batch append is all or nothing. A crash in the middle of a turn leaves either the whole turn in the log or none of
it, never half. The batch also costs one flush to disk, not one per event.

The live state applies the envelopes the store returned, the same events a later load folds. So the state on screen
and the state after a reload cannot disagree.

### 4. Check the save before you trust it

Every event is linked into a hash chain, and with a chain key only a key holder can recompute it. Ink & Echo opens
its saves with a chain key. Before the player continues, it checks the chain and the head anchor, which catches a
log cut short at the end:

[!code-csharp[](../../../../samples/MetatronGameKit/Composition/BootOath.cs#scenario-check-save)]

Its `play` and `replay` commands refuse a save that fails either check. [An audit log someone can trust](audit-log.md) explains the
chain.

### 5. Load long saves faster with a snapshot

Folding the whole log at load is fine while the log is short, but a save that grows for years can make load slow. A snapshot stores a
projection's state at one sequence, so a load folds only the events after it.

The projection also implements <xref:Metatron.Snapshots.ISnapshotable>. You choose the byte format of the state:

[!code-csharp[](../../../../samples/07-snapshots/SnapshotableCounter.cs#scenario-capture-restore)]

Save a snapshot now and then, for example when the player reaches a checkpoint:

[!code-csharp[](../../../../samples/07-snapshots/Program.cs#scenario-save-snapshot)]

At load, restore the newest snapshot and fold only the events after it:

[!code-csharp[](../../../../samples/07-snapshots/Program.cs#scenario-load-snapshot)]

The result equals a full fold. A snapshot is a shortcut, never a second copy of the truth: the log stays the
source.

## Pitfalls

- **Randomness inside the fold.** A load must give the same state every time, so `Apply` must not roll dice, read
  the clock or call a network. Roll in the engine, and put the result in the event: Slime & Sequence logs the damage
  that happened, not only the button pressed.
- **Display text in events.** Keep flavour text out of the payload and choose it when you draw. Then you can change
  the text later without changing saves.
- **A lost key is a lost save.** The save is encrypted. If your game keeps its key in the player's operating system
  key store, the key stays on that machine. A save copied to another machine, or to a cloud save, opens only if the
  key goes with it. Plan where the key lives before you ship.
- **It is not anti-cheat.** The player holds the key, so the player can decrypt the save, change it, and recompute
  the chain. The chain catches disk damage and edits made without the key. Tamper evidence suits a server that
  checks a log a client sent it.
- **Changing an event's shape.** A save from last month's version must still load. Never rename a kind; add a new
  one and convert the old one as it is read. See [Change an event's shape later](change-an-event-shape.md).
- **Connection pooling.** The game samples turn pooling off, so the file is released as soon as the store is
  disposed. The repository's README, under known issues, advises keeping pooling on in general.

## Read next

- [Look at the past](time-travel.md): undo, kill cams and "the board at turn 30".
- [React to new events](react-to-new-events.md): update panels on the main thread as events land.
- [Test code that uses Metatron](test-your-code.md): check that every seed replays the same way.
- The game guides: [Slime & Sequence](https://github.com/Architekt909/Metatron/blob/main/samples/DragonSlime/README.md)
  and [Ink & Echo](https://github.com/Architekt909/Metatron/blob/main/samples/InkAndEcho/README.md), each with a code
  tour.
