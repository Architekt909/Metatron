# Slime & Sequence (`dragon-slime`)

A small, endless text-mode battler that teaches **event sourcing** with Metatron, and proves itself correct as it
goes. You fight a parade of slimes that ramps from storybook-easy to mathematically unwinnable. Behind the cartoon,
every turn is an immutable event in an encrypted log, and the whole game rests on one idea:

> **The current state of the game is a *fold* over its events.** Nothing is saved; everything is *replayed*.

It has no third-party dependencies. The terminal interface is hand-written ANSI escape codes (16 colours), and it
falls back to plain text.

## To run

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Open a terminal in the folder you
cloned Metatron into, and type:

```bash
dotnet run --project samples/DragonSlime
```

Press **A** to attack, **C** for a critical strike, **P** for a potion, **Q** to quit. A critical strike is a gamble:
it lands for about twice a normal hit (1.8x to 2.2x), and when it fails you still land a weak hit for half. Its chance
starts at 30% and grows 1% with each level, up to 50% at level 21; the footer shows your current chance. Your game is
saved as you play: type the same line again to continue where you left off. When your hero falls, press **N** to start a
new game in a new save beside the old one (`dragonslime-2.db`, then `dragonslime-3.db`), or **Q** to quit. To continue
that game later, put the file name play printed when you quit after `play`, as in
`dotnet run --project samples/DragonSlime -- play dragonslime-2.db`.

![Slime & Sequence: a replay of a saved fight, with a kill screen for each slime felled, to the hero's death, then a rewind to the turn the hero had 1 HP left](../../docs/media/slime-and-sequence.gif)

*A saved fight replayed from its log, with a kill screen for each slime felled, then rewound turn by turn to the moment the hero had 1 HP left.*

## Build and run

You need the **.NET 10 SDK**. Run every command from the repository root. `dotnet run` compiles the sample for you;
to build it on its own first:

```bash
dotnet build samples/DragonSlime
```

Then:

```bash
# play: interactive (use a real terminal): [A]ttack [C]rit [P]otion [Q]uit.
# Quit at any time; run it again with the same database to resume exactly where you left off.
dotnet run --project samples/DragonSlime -- play mygame.db

# replay: watch a saved session play back from its log (Space pause, <-/-> step, Up/Dn speed, Q quit)
dotnet run --project samples/DragonSlime -- replay mygame.db

# selfcheck: a headless proof that the log is deterministic (no game window; exits non-zero on any bug)
dotnet run --project samples/DragonSlime -- selfcheck --count 200 --seed 1

# inspect: time travel: print the exact game state as of a past event (here, sequence number 12)
dotnet run --project samples/DragonSlime -- inspect mygame.db 12
```

`--help` lists every verb and option.

The save is an encrypted Metatron database. Its key is a 32-byte file, `.dragonslime-keys/dragonslime.key`, in the
same folder as the save; the game uses the key's upper-case hex as the database password. To open a save with the
`metatron` inspector, pass that hex string as `--password` (or put it in an environment variable and pass
`--password-env`).

## Three uses of the log, and the Metatron call behind each

**1. The event log is a state machine.** The game state is not stored. It is computed by folding the events
through an `IProjection`:

```csharp
var state = new GameProjection();
new Replayer(store).Rebuild(state);   // fold every event into the live game state
```

See `Projection/GameProjection.cs`, a pure reducer, and `Cli/PlayCommand.cs`.

**2. The event log is the save system.** There is no save file. Each turn is appended, and a relaunch folds the log
back to the exact earlier state:

```csharp
var envelopes = store.Append(turnEvents);        // a turn's events, in one batch: that is the save
// ...on the next launch:
new Replayer(store).Rebuild(state);              // resuming is folding the log
```

See `Engine/GameEngine.cs` for the append and `Cli/PlayCommand.cs` for the resume. Quit mid-game and relaunch, and
the level, HP, score and current slime are exactly as you left them.

**3. The event log is a replay and time-travel debugger.** Any past state is one call away:

```csharp
var asOfTurn = new Replayer(store).RebuildEphemeral(() => new GameProjection(), sequence);
```

See `Cli/InspectCommand.cs` for `inspect`, `Cli/ReplayCommand.cs` for scrubbing back and forth, and the death recap
in `Cli/PlayCommand.cs`: "the turn before you died" is a fold to `sequence - 1`.

## How it proves itself

A session is a pure function of one integer, the **seed**. A deterministic auto-player drives a single seeded
pseudo-random number generator, so the same seed always produces the same game. `selfcheck` uses that to check two
properties over many seeds:

- **P1, fold parity:** folding the logged events reproduces the live end state.
- **P2, seed determinism:** replaying from the seed alone produces a **byte-identical** event stream.

It also checks that the events survive a round trip through a real encrypted store. On any difference it prints
the seed, writes the NDJSON (newline-delimited JSON) trace to `--out DIR`, and shows Metatron's first-difference
report: everything needed to reproduce the bug. The same checks run in the test suite as a CsCheck property test,
as committed golden traces that must match on every platform, and as a long soak (`scripts/dragonslime-soak.*`).

## Reading the code

- **[`TOUR.md`](TOUR.md)**: a guided, file-by-file tour: where to start and how data flows. Start here to
  understand the sample.
- **[`WALKTHROUGH.md`](WALKTHROUGH.md)**: the story, in character. Read it for fun.
- **[`DEVLOG.md`](DEVLOG.md)**: behind the scenes: the design reasoning, the trade-offs, and the bugs.

## Why this sample does not use `MetatronGameKit`

DragonSlime is self-contained on purpose: one folder with no shared code, so you can copy it and go, and the tour
covers exactly these files. The `samples/MetatronGameKit` library, which the later game `samples/InkAndEcho` uses,
copied some of DragonSlime's building blocks for its terminal and wiring code, with comments saying where they came
from. The copying went that way, not the other.

## Not "Dragon Quest"

"Slime & Sequence" (`dragon-slime`) is an original homage. It is **not** affiliated with Dragon Quest or Dragon
Warrior; that name appears nowhere in the game.
