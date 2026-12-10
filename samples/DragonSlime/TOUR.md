# A guided tour of the code

This is the guided path through DragonSlime. To learn event sourcing from a real example, read the files in the
order below. Each builds on the last, and together they show how Metatron is used in a real program. The comments
in each file explain the reasons behind the choices, and `DEVLOG.md` goes deeper still.

## The one big idea, in a picture

```
   you (keyboard)  ──┐
                     │ a decision: Attack / Crit / Potion
   auto-player ──────┤  (selfcheck: derives the decision from the seed)
                     v
            ┌──────────────────┐   resolves the turn with a seeded random generator,
            │    GameEngine     │   and writes the resolved outcome into events
            └────────┬─────────┘
                     │ store.Append(turn's events)    (one batch per turn)
                     v
            ┌──────────────────┐   the encrypted SQLite log: the source of truth,
            │  SqliteEventStore │   and the only thing that is saved
            └────────┬─────────┘
                     │ store.ReadFrom(0)
                     v
            ┌──────────────────┐   Apply(event) folds each event into state.
            │  GameProjection   │   This is the game state. It is never saved;
            └────────┬─────────┘   it is recomputed from the log every time.
                     │
                     v
            ┌──────────────────┐   draws the status bar, the slime, the battle log.
            │     TurnView      │   Flavour text is chosen here and never logged.
            └──────────────────┘
```

The engine writes events, and the projection folds them back. The log in the middle is the point: it is the state
machine's memory, the save file and the replay tape at once.

## Start here

`Program.cs`, then `Cli/DragonSlimeCli.cs` (it dispatches the verbs and catches every error at the top), then the
file for the verb you ran: `Cli/PlayCommand.cs`, `Cli/ReplayCommand.cs`, `Cli/SelfCheckCommand.cs` or
`Cli/InspectCommand.cs`. That is the entry point; everything below is what the verbs call.

## Metatron concept to file

Where each library API this sample uses appears:

| Metatron concept | Where it is used |
|---|---|
| `IProjection` (state is a fold) | `Projection/GameProjection.cs` |
| `IEventWriter.Append` of a batch, with correlation and causation ids | `Engine/GameEngine.cs`, `Engine/TurnDraft.cs` |
| `Replayer.Rebuild` and `RebuildEphemeral` (time travel) | `Cli/PlayCommand.cs`, `Cli/InspectCommand.cs` |
| `SqliteEventStore`, and turning a key provider's key into the SQLite password | `Composition/StoreComposition.cs` |
| `ManualClock` and `MonotonicIdGenerator` (a reproducible clock and ids) | `Composition/DeterministicProfile.cs` |
| `InMemoryEventLog`, and `ReplayOracle.Fold`, `ToTrace` and `AssertEquivalent` | `Verification/ReplayParity.cs` |

## The reading path

1. **`Events/GameEvents.cs`: the vocabulary.** The event *kinds* (`game.started`, `slime.spawned.v2`, `hero.acted`,
   and so on) and the JSON payload of each. Notice two rules. Payloads carry *resolved outcomes*: the damage that
   happened, not only the button pressed. And they carry *no display text* (the code calls this the granularity
   law). Everything else follows from these.

2. **`Projection/GameProjection.cs`: state is a fold.** The most important file. It implements Metatron's
   `IProjection`: `Reset()` empties it, and `Apply(event)` folds one event in. It is a *pure reducer*: it reads the
   resolved outcomes and does deterministic bookkeeping, and it never rolls a die. That purity is why replay
   cannot drift. Read this and you understand the sample.

3. **`Engine/DeterministicRng.cs` and `Engine/GameRules.cs`: the maths.** The sample owns its random generator
   (SplitMix64), so the same seed gives the same game on every operating system and .NET version; `System.Random`
   does not promise that. The named curves are here too: XP to reach level L is L³, the dodge chance surges and
   decays, and slime damage is tuned to the HP a hero of your level is *expected* to have, so the difficulty climbs
   to unwinnable. There is no `Math.Pow` in the file; the comments say why.

4. **`Engine/GameEngine.cs`: the turn loop.** The one authority on what happens in a turn. It draws from the random
   generator in a fixed order, computes the resolved outcomes, **appends** all of a turn's events in one batch,
   and **applies** the stored events to its live projection. Live play and replay fold the same events, so they
   cannot disagree.

5. **`Engine/AutoPlayer.cs`: play with no human.** A fixed policy that turns state into a move, using a *separate*
   seeded generator, so a whole session can be reproduced from one number. This makes the self-check possible.

6. **`Composition/StoreComposition.cs`: the wiring.** Metatron has no dependency-injection container and no built-in
   clock; the application wires the ports. Here the encrypted `SqliteEventStore` is built, and a key provider's key
   bytes become the SQLite password. `DeterministicProfile.cs` is its reproducible twin (a frozen clock and
   sequential ids), used by the self-check and the golden tests.

7. **`Verification/ReplayParity.cs`: the proof.** P1 (fold parity), P2 (a byte-identical event stream from the
   same seed), and a check that the events survive a real encrypted store. This is the payoff: the sample
   demonstrates Metatron's determinism guarantee mechanically, and turns any bug into a seed, a trace and a diff.

8. **`Cli/` and `Rendering/`: the surface.** `DragonSlimeCli.cs` dispatches the four verbs and catches every error
   at the top. `ReplayController.cs` is the playback state machine: pure, bounded, and fuzz-tested.
   `TurnView.cs`, `SlimeArt.cs` and `FlavorBank.cs` draw the screen with ANSI escape codes.

## If you read only three files

`GameProjection.cs` (state is a fold), `GameEngine.cs` (append, then apply), and `ReplayParity.cs` (why it is
provably correct). That is event sourcing, end to end.
