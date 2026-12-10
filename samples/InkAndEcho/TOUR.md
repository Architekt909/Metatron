# A guided tour of the code

This is the guided path through **Ink & Echo**. Where DragonSlime teaches that *state is a fold*, this sample
turns each of Metatron's harder promises into a **game mechanic** you can feel: crypto-shredding, a tamper-evident
chain, optimistic concurrency, schema evolution, durable replication, and replay to a sequence. Read the files in
the order below; each builds on the last.

The comments in each file explain the reasons behind the choices. The design is in
[`docs/adr/0080-ink-and-echo-sample.md`](../../docs/adr/0080-ink-and-echo-sample.md).

## The one big idea, in a picture

```
   you (keyboard) ──┐
                    │ a turn: a step (takes / opens / presses / descends what you walk onto), a shred, or an ending
   AutoScribe ──────┤  (selfcheck: derives the turn from the seed alone)
                    v
          ┌───────────────────┐  The one writer. The player's turn is an atomic batch. The Echo's
          │    TurnEngine     │  touch of an object is an expected-version append, the only one:
          └─────────┬─────────┘  if the player touched that object this turn, it throws. That is the snare.
                    │ store.Append(batch) / store.Append(evt, expectedVersion)
                    v
          ┌───────────────────┐  The encrypted SQLite log: the source of truth, a tamper-evident
          │ SqliteEventStore  │  hash chain, and the unit of forgetting (a shred destroys a key).
          └─────────┬─────────┘
                    │ store.ReadFrom(0), or a snapshot plus the events after it
                    v
          ┌───────────────────┐  CampaignState.Apply folds each event, after the tombstone law
          │   CampaignState   │  (a shredded payload is skipped before any typed read). This is
          └─────────┬─────────┘  the whole game state. The log is the only truth; the snapshot taken
                    │            on each descent is a cache of it, and a shred throws it away.
                    v
          ┌───────────────────┐  Draws the page. The Echo is state.Echo: your own stream replayed
          │   PageRenderer    │  twelve turns behind. Flavour text is chosen here and never logged.
          └───────────────────┘
```

The library is the antagonist. The Echo is not an AI: it is *your logged past*, folded back at you. Every headline
feature you would read in a bullet list is something the game makes you do instead.

## The reading path

1. **`Events/GameEvents.cs`: the vocabulary.** Every `kind` string (a permanent contract), the payload record
   behind each, and the source-generated JSON context. Notice two rules. Payloads carry *resolved outcomes* (a move
   is a change of position; the position itself is folded), and they *never* carry flavour text (the granularity
   law). Notice also the two editions of the move event, `scribe.moved` (v1) and `scribe.moved.v2`, which set up
   the Rebinding.

2. **`Projection/CampaignState.cs`: state is a fold, and the tombstone law.** The composite `IProjection` the whole
   game reads. The first line inside `Apply` is `if (ShreddedPayload.IsShredded(...)) return;`, *before any typed
   read*, because a shredded payload is a valid JSON marker that would otherwise fold into default-valued garbage.
   Then read its three sub-folds: `ScribeProjection` (which chapter each gain came from, which is what makes
   shredding honest), `EchoProjection` (the Echo's view, and its **held replay cursor**), and `ChapterBoard` (doors,
   plates and gates).

3. **`Engine/EchoMind.cs`: the antagonist as a pure function.** It maps `(fold, turn)` to an `EchoIntent`. The Echo
   does what you did `Lag` turns ago; its target tile is your own position then. If that turn is blind (its chapter
   was shredded), it loses the thread and wanders your floor for a while. If a snare holds its cursor, it stalls.
   There is no I/O and no randomness that does not come from the seed, which is *why* the replay oracle and the
   story always agree.

4. **`Engine/TurnEngine.cs`: the order of a turn, which everything depends on.** The one writer. Read the turn
   order at the top: read the Echo's intent first (capturing a fresh expected-version token), then write the
   player's atomic batch, then the Echo's single expected-version append, the *only* one in the game and the source
   of the snare. See how a `ConcurrencyException` becomes a `paradox.bloomed` event (never an error), how the held
   cursor re-reads the blotted line after the stall, and how crash recovery **detects which phase the fold reached**
   instead of retrying blindly.

5. **`Events/EventRegistry.cs`: the Rebinding (schema evolution).** Two frozen serializers built over one
   source-generated context. Before the Rebinding you *write* `scribe.moved` (v1). After `edition.rebound`, v1
   becomes a read-only revision and you write v2, while an **upcaster** converts old v1 events to v2 *as they are
   read* (never on disk). Reads always use the post-Rebinding serializer, so the fold only ever sees one shape.

6. **`Bookbinder/`: the page generator.** `Bindery.Bind(chapter, rng)` grows a chapter's page as a pure function of
   the seed: a maze carved by a recursive backtracker (`Braiding`), then feature placement that uses a
   bridge-finding search to *guarantee* the puzzle can be solved on every seed (`Placement`). A `ManifestHash` pins
   the map, so replay can prove that the floor you walked is the floor the seed produces. The map is never stored,
   only grown again.

7. **`Composition/`: wiring the ports.** Metatron has no dependency-injection container and no built-in clock; the
   application wires them. `StoreComposition` builds the encrypted `SqliteEventStore` (key bytes become the SQLite
   password, and a replication sink feeds the vault). `DeterministicProfile` is its reproducible twin (a frozen
   clock and sequential ids), used by the self-check and the golden tests.

8. **`Verification/ReplayParity.cs`: the proof.** The one check that both the `selfcheck` verb and the tests call:
   P1 (a fresh fold equals the live state), P2 (a second run on the same seed is byte-identical), and a read-back
   from a real encrypted store. A *tombstone transform* closes the one gap: the in-memory log has no encryption, so
   shredded payloads are replaced by the marker the real store returns. Any difference becomes a seed, a trace and
   a first-difference report.

9. **`Cli/` and `Rendering/`: the surface.** `InkAndEchoCli` dispatches the verbs and catches every error at the top:
   every failure is a clean message and an exit code, never a stack trace. A launch with no arguments (a
   double-click) shows the `HowToPlay` card and waits, and `DemoCommand` plays a fixed seed by itself.
   `PlayCommand` restores from the vault, speaks the boot Oath (and *refuses* a tampered save), folds, resumes and
   then plays. `PlayerInput` turns a keystroke into a step, which takes, opens, presses or descends whatever it
   lands on, and filters out illegal moves; the engine itself accepts any move. `ReplayCommand` and `InspectCommand`
   are the record-and-replay debugger. `PageRenderer` draws the map with the `Hud` side panel (objective, Echo
   state, colour legend) and the fading trail; `Effects` adds animation that is only drawn, never logged;
   `FlavorBank` holds the game's voice. Flavour text is chosen here and never enters a payload.

   The reusable presentation code lives in the kit, in `MetatronGameKit/Terminal/`: `SidePanel` (the bordered
   panel), `FrameAnimator` (the one animation primitive) and `CoverCard` (the launch card that waits for a key
   instead of flashing and vanishing). The next game gets a readable panel and a working double-click for free.

## Where each library concept lives

The reading path above is the order; this is the index. Each row is one Metatron idea and the file (and the member,
where one is the heart of it) that shows it in the game.

| Library concept | Where Ink & Echo shows it |
|---|---|
| Atomic batch append | `Engine/TurnEngine.cs`: `PlayTurn` step 2, built by `BuildStep` |
| Expected-version append (optimistic concurrency) | `Engine/TurnEngine.cs`: `RunEchoInteract`, the game's only one; crash recovery's counterpart is `PlayerTouchedThisTurn` |
| Fold and projection | `Projection/CampaignState.cs`: `Apply`, over `ScribeProjection`, `EchoProjection` and `ChapterBoard` |
| Replay and replay to a sequence | `Cli/ReplayCommand.cs` and `Cli/InspectCommand.cs` (`RebuildEphemeral`); which sequences are frames: `Verification/FrameBoundaries.cs` |
| Snapshots (saved on each descent) | `Cli/PlayCommand.cs` (the save, `FoldBook`, `UsableWatermark`); `CampaignState.CaptureState` and `RestoreState`; `Projection/SnapshotCodec.cs`; `Composition/EncryptedSnapshotStore.cs` ([ADR-0090](../../docs/adr/0090-ink-and-echo-snapshot-on-descend.md)) |
| Crypto-shredding | `Engine/TurnEngine.cs`: `PerformShred`; the tombstone law at the top of `CampaignState.Apply`; eviction in `ScribeProjection` and `EchoProjection` |
| Upcasting (schema evolution) | `Events/EventRegistry.cs`: `PostRebinding` |
| Tamper-evident chain | `Cli/OathSpeaker.cs` (over the kit's `BootOath`), spoken by `play`, `replay` and `inspect` |
| Durable replication and restore on boot | `Composition/StoreComposition.cs`: `RestoreFromVaultAsync` |
| Crash recovery | `Engine/TurnEngine.cs`: `Resume` |
| A projection added later (a new question asked of an old log) | `Projection/Lenses.cs`: `CartographerLens`, caught up by `Projection/AtlasSource.cs`, drawn by `Rendering/AtlasOverlay.cs` |
| Derived state (stored nowhere) | `Projection/ScribeProjection.cs`: `ShadowAt`, the second Echo ([ADR-0089](../../docs/adr/0089-ink-and-echo-second-echo-derived-shadow.md)) |
| Determinism oracle | `Verification/ReplayParity.cs` and `Composition/DeterministicProfile.cs` |

## If you read only three files

`Projection/CampaignState.cs` (state is a fold, with the tombstone law), `Engine/TurnEngine.cs` (one writer: the
atomic batch and the single expected-version append), and `Verification/ReplayParity.cs` (why it is provably
correct). That is Metatron, as a game.
