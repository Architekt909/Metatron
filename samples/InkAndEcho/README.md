# Ink & Echo (`ink-and-echo`)

A turn-based terminal chase-puzzle in which **the library is the antagonist**. You are a scribe fleeing through a
living book, and every move you make is an immutable event appended to an encrypted log. The thing hunting you, the
**Echo**, is not an AI. It is **your own event stream, replayed twelve turns behind you**. From the first page a
second, dimmer Echo walks with it: you from much further back, two turns closer for every chapter you descend.

> The Echo is a *fold* over your past. It turns left where you turned left, holds the plate you held twelve turns
> ago, and catches you when your trail crosses itself. Nothing about it is computed; it is *replayed*.

## To run

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Open a terminal in the folder you
cloned Metatron into, and type:

```bash
dotnet run --project samples/InkAndEcho
```

Press **ENTER** to play. Move with the **arrow keys**. Press **?** for help and **Q** to quit. Your book is saved as
you play: type the same line again to continue where you left off.

![Ink & Echo: the Echo follows the scribe's trail, the scribe shreds chapter 1, and metatron verify passes on the same book](../../docs/media/ink-and-echo.gif)

*The Echo walks your trail twelve turns behind. Shredding chapter 1 blinds it, and `metatron verify` still passes on
the same book.*

That one idea turns each hard promise of an event-sourcing library into something you can *feel*. Shredding a
finished chapter is real crypto-erasure: it blinds the Echo, and the chapter's gains un-happen. Tripping your past
self is an optimistic-concurrency conflict, shown as a paradox. A hash chain catches a tampered save, and the game
refuses to open it. Where DragonSlime teaches that *state is a fold*, Ink & Echo makes you **play the whole
feature list**.

It has no third-party dependencies. The terminal interface is hand-written ANSI escape codes (16 colours). It falls
back to plain text when output goes to a pipe, when `NO_COLOR` is set, or with `--no-color`. `--force-color` keeps
the colours through a pipe, for `play ... --force-color | less -R` or for any tool that captures frames and wants
what a player sees. It cannot be combined with `--no-color` or `--quiet`; either pair is a usage error, so neither
flag silently wins. Its terminal, wiring and self-check plumbing lives in a small shared library,
**`MetatronGameKit`**.

`replay` rebuilds each frame from the log alone, so the frames a player saw can be committed as a golden file and
compared character by character: a complete visual regression test that is just a text file.
[`docs/screen-transcript-goldens.md`](../../docs/screen-transcript-goldens.md) explains the idea and how to build
one.

## Build and run

You need the **.NET 10 SDK**. Run every command from the repository root. `dotnet run` compiles the sample for you;
to build it on its own first:

```bash
dotnet build samples/InkAndEcho
```

**No manual needed.** Double-click the built executable (or run it with no arguments in a terminal) and a
how-to-play card appears and waits for a key: play, watch a demo, or quit. In the game, a panel to the right of the
map always shows your current objective, what the Echo is doing, your ink, and a colour legend. Your recent
footsteps are drawn as a faint `.` trail, so you can watch the Echo retrace them; the floor itself is blank, so a
`.` is always your trail. **You never type a command; you just walk.** Step onto the key, a door you can open, a
plate or the stairs, and the action happens. Press `?` in play for the card; ESC or ENTER returns to the book.
Then:

```bash
# demo: the no-reading way to see the game: watch a full run play itself (a fixed seed). Press any key to skip.
dotnet run --project samples/InkAndEcho -- demo

# play: the chase (use a real terminal). Move with the arrow keys or hjkl. Stepping onto the key, a door (with the
# key), a plate or the stairs takes, opens, presses or descends it. Space waits a turn. Collecting ink lights a lens
# that shows the Echo's coming path. Press s to shred the chapter you just left: that tears out the Echo's trail,
# so it loses you and wanders your floor blind, at the cost of that chapter's ink. At the end, w walks away and r
# takes the Rite; ? shows help; a opens the atlas; q quits. The log is the save: quit, then run it
# again with the same database to resume the exact turn.
dotnet run --project samples/InkAndEcho -- play mybook.db

# ...or watch the deterministic bot play (add --delay MS to slow it down):
dotnet run --project samples/InkAndEcho -- play mybook.db --seed 3 --auto

# replay: watch a recorded session play back turn by turn, rebuilt from the log alone (any key steps, q quits)
dotnet run --project samples/InkAndEcho -- replay mybook.db

# inspect: time travel: show the book as it stood after any past event (the latest by default)
dotnet run --project samples/InkAndEcho -- inspect mybook.db 30

# selfcheck: a headless proof that a whole campaign is deterministic (no game window; exits non-zero on any bug).
# 200 seeds take several minutes (about six on a laptop); --count 20 is a quick look.
dotnet run --project samples/InkAndEcho -- selfcheck --count 200 --seed 1
```

`--help` lists every verb and option. `play` keeps the book's replicated copy in a `mybook.db.vault` folder beside
the database. On Windows, and on a system with no OS key store, it also keeps the book's keys beside it, in
`mybook.db.keys` (protected by DPAPI on Windows, plain files otherwise). A book moved without its keys cannot be
read.

## Every headline feature is a mechanic

This is the point of the sample. Each row is a Metatron capability that a game developer might never reach for,
until it is the thing that makes the game work.

| Metatron capability | …as a game mechanic | The call behind it |
| --- | --- | --- |
| **The fold** (state is replay) | the whole game state, the Echo included, is derived from the log, which is the only truth | `new Replayer(store).Rebuild(state)` |
| **Snapshot-accelerated boot** | a snapshot on each descent, so a relaunch folds one chapter's events instead of the whole book; a shred destroys every snapshot and its key, because a cache of erased history is still erased history | `RebuildFromSnapshot` + `EncryptedSnapshotStore` |
| **Atomic batch append** | one whole turn (your move and its effects) commits as a single all-or-nothing batch | `store.Append(batch)` |
| **Expected-version append** (optimistic concurrency) | **the snare**: the Echo's touch of an object is the game's *only* version-checked write. If you touched that object this turn, it conflicts and becomes a paradox, never an error | `store.Append(evt, expectedVersion)` → `ConcurrencyException` |
| **Crypto-shredding** | **shred a finished chapter** to destroy its keys. Its events become tombstones, and the Echo, replaying that far back, goes *blind* and wanders your floor, lost | `store.Maintenance.ShredStreamKey(scope)` |
| **Tamper-evident chain** | **the boot Oath**: a hash chain over the log. A doctored save is caught, the line where it diverges is named, and the game refuses to open it | `store.VerifyIntegrity()` / `VerifyHead()` |
| **Schema evolution** (upcasting) | **the Rebinding**: mid-campaign the move event changes shape. Chapters written the old way still fold, upcast when they are read | `RegisterRevision` + `RegisterUpcaster` |
| **Durable replication and restore on boot** | **the vault**: delete the save file, relaunch, and the Archivist rebuilds it from its replicated copy | `FileSystemReplicationSink` + `SqliteEventStore.RestoreFromArchiveAsync` |
| **Replay to a sequence** (time travel) | **`inspect` and `replay`**: rebuild any past turn exactly and watch it drawn from the log alone; the record is the debugger | `new Replayer(store).RebuildEphemeral(() => new CampaignState(...), sequence)` |

An automated test exercises each of these. The tour ([`TOUR.md`](TOUR.md)) points to the file where each one lives;
its comments explain how, why and when a game developer would use it.

## How it proves itself

A whole campaign is a pure function of one integer, the **seed**. A deterministic auto-scribe drives a single seeded
pseudo-random number generator, so the same seed always produces the same run, byte for byte. `selfcheck` uses that
to check, over many seeds:

- **P1, fold parity:** folding the logged events reproduces the live end state.
- **P2, seed determinism:** a second run from the seed alone produces a **byte-identical** event stream. It is
  compared with the events read back from a **real encrypted SQLite store**, with shredded payloads replaced by the
  tombstone marker, so a forgotten chapter matches on both paths.

On any difference it prints the seed, writes the NDJSON (newline-delimited JSON) trace to `--out DIR`, and shows the
first difference: everything needed to reproduce the bug, which you can then `replay`. The test suite runs the same
checks over seeds 1 to 200. It also compares committed golden traces that must match on every platform: runs that
end in a catch, a shred and the lost spell it causes, the Rebinding, and the held-cursor paradox. `EndingsTests`
covers the two final-page endings. A long soak runs with `scripts/inkandecho-soak.*`. The feature and the test are
one mechanism: when a run diverges, you replay it and watch it happen.

## Reading the code

- **[`TOUR.md`](TOUR.md)**: a guided, file-by-file path: where to start, how the data flows, and which file shows
  each library concept. Start here.
- The design is in [`docs/adr/0080-ink-and-echo-sample.md`](../../docs/adr/0080-ink-and-echo-sample.md). Two later
  decisions have their own records: the second, derived Echo
  ([`0089`](../../docs/adr/0089-ink-and-echo-second-echo-derived-shadow.md)) and snapshots on descent
  ([`0090`](../../docs/adr/0090-ink-and-echo-snapshot-on-descend.md)).

## Not affiliated

Ink & Echo is an original work built to demonstrate Metatron. It is not affiliated with any existing game.
