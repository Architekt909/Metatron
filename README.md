# Metatron

*Project: Metatron. Zero server. Exact replay. Forgetting by crypto-shredding.*

**An embedded, encrypted event-sourcing library for .NET. It needs no server. Replay is exact, so a recorded run
works as a regression test and as a flight recorder for AI agents.**

Most apps store only where things stand now: a balance, a game board, an agent's memory. Metatron stores what
*happened*: every change is an event added to the end of a log, and the current state is computed from those events.
You keep the whole history, so you can see how any state came about, rebuild it as it was at any earlier moment, and
check that nobody changed the record. The log is one encrypted SQLite file inside your own process: no database
server, no daemon, no network.

Metatron is open source under the [MIT License](LICENSE.txt).

## Who it is for

.NET developers who want a trustworthy history of what their app did, kept on the machine where the app runs:

- **AI agent and tool builders:** record every step an agent takes, rebuild what it knew at step N, and fail a test
  the moment a change makes a recorded run replay differently.
- **Game developers:** the log is the save file, and it is also a recording of every move made in the game. When a
  player or a QA tester reports a bug you cannot reproduce, have them send you the save. Replay it in your debugger,
  one event at a time, and stop at the exact move where it went wrong, with the same game state they had. As long as
  your game logic is deterministic, a bug in it happens again on every replay. (The save is encrypted, so you also
  need its key: plan where your game keeps it, because a key in the player's own OS key store stays on their
  machine.) The same log gives you undo, kill cams and "show me the board at turn 30". Two playable sample games show
  it at work, each with its own guide and code tour: [Slime & Sequence](samples/DragonSlime/README.md)
  ([tour](samples/DragonSlime/TOUR.md)) and [Ink & Echo](samples/InkAndEcho/README.md)
  ([tour](samples/InkAndEcho/TOUR.md)).
- **Desktop and GUI apps:** record each user action (a click, a keystroke, a command) as an event, and compute the
  app's state from those events. When someone hits a bug, replay their session to the exact action where it went wrong. A developer, or a coding agent, can then
  reproduce it on demand and track it down without guessing at the steps. You also get an audit trail, undo and
  time travel, with the data encrypted on disk and the key in the operating system's key store.

Metatron is a library inside one app, not a server. If many machines must write to one shared log over a network,
a server-based event store suits that better.

## What it gives you

- **An append-only log in one encrypted file.** Events are only ever added. The file is encrypted by default, and
  the key lives in the operating system's own key store on Windows, macOS and Linux.
  [More](#encrypted-at-rest)
- **Exact replay and time travel.** State is rebuilt from the events, the same way every time, to now or to any
  past point. [More](#deterministic-replay)
- **Views that keep themselves current.** A running total or a leaderboard updates the moment an event is added,
  and, once its state is restored, resumes where it stopped after a restart. [More](#projections-that-keep-themselves-current)
- **Tamper evidence.** A keyed hash chain links every event to the one before it, so an edited or removed event
  shows up. Someone can check a log without being able to read it.
  [More](#verify-integrity-without-read-access)
- **Safe concurrent writes.** When two writers change the same thing at once, exactly one wins and the other is told.
  [More](#optimistic-concurrency)
- **Old events keep loading.** When an event's shape changes, old events are converted as they are read.
  [More](#event-evolution)
- **A flight recorder.** Record a real run, commit it, and let a test fail if your code ever replays it differently.
  [More](#flight-recorder)
- **A command-line inspector** that opens a log read-only, and **test doubles** for unit tests with no database.
  [More](#the-metatron-inspector)

For rarer needs, it also has:

- **Forgetting one stream** (crypto-shredding): destroy a stream's key so its data can never be read again, while the
  log stays intact. [More](#forgetting-a-stream-crypto-shredding)
- **Cause and effect on every event:** follow one request through everything it set off.
  [More](#causality-on-the-envelope)
- **Housekeeping for a large log:** compression, snapshot then truncate, cold archive.
  [More](#substrate-lifecycle)
- **Separate keys per project** on a shared machine. [More](#encrypted-at-rest)
- **Trimmed and native AOT apps.** [More](#known-issues-and-limitations)

Two sample games show all of it at work: [Slime & Sequence](#sample-game-slime--sequence) and
[Ink & Echo](#sample-game-ink--echo).

Before you rely on the encryption, read [*What the cryptography does and does not give
you*](#what-the-cryptography-does-and-does-not-give-you). Nobody has audited it, and every guarantee depends on
where the key is kept. The design is documented in [`docs/`](docs/): the reason for each decision is an
architecture decision record (ADR) in [`docs/adr/`](docs/adr/), and how each system works now is in
[`docs/specs/`](docs/specs/).

Metatron is written by AI agents, directed by one human maintainer; see
[How Metatron is made](docs/how-metatron-is-made.md).

---

## Install

Metatron targets **.NET 10** only. You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
(`dotnet --version` shows `10.0` or later). With the .NET 8 or 9 SDK the build fails with a framework error. .NET 10
is the current long-term support (LTS) release; older LTS lines are not targeted (see
[`docs/roadmap.md`](docs/roadmap.md)). **Godot (C#) users:** set `<TargetFramework>net10.0</TargetFramework>` in
your `.csproj`, because the default is `net8.0`.

Add the engine and its encrypted storage:

```sh
dotnet add package Metatron
dotnet add package Metatron.Sqlite
```

Metatron ships as four NuGet packages. You need the first two. A package holds several namespaces; the last column
names the ones you put in `using` lines.

| Package | What it is | Its namespaces |
| --- | --- | --- |
| `Metatron` | The pure core: the ports, the event envelope, the serialization registry and upcasting, fold and replay, the catch-up pump, the notifier. No I/O and no vendor types. | `Metatron`, `Metatron.Projections`, `Metatron.Snapshots`, `Metatron.Serialization`, `Metatron.Maintenance`, `Metatron.Security`, `Metatron.Diagnostics`, `Metatron.Trace` |
| `Metatron.Sqlite` | The encrypted SQLite adapter (write-ahead log mode by default): the thread-safe store, migrations, snapshot and checkpoint stores, the maintenance door, the OS key providers, the zstd codec, and the hook for loading your own SQLite extension. | `Metatron.Sqlite` |
| `Metatron.Testing` | Optional. In-memory doubles for the main ports (clock, id generator, event log, key provider, config store, log sink, snapshot store, checkpoint store), the replay oracle, and the upcasting fixture verifier: an event-sourced store in a unit test, with no SQLite. | `Metatron.Testing` |
| `Metatron.Tool` | Optional. The read-only `metatron` command-line inspector. Install it with `dotnet tool install --global Metatron.Tool`. | (a tool, not a library) |

**Versions.** Metatron is at version 0.x. Before 1.0, Semantic Versioning lets a minor release (0.54 to 0.55) change
the public API, so read the [changelog](CHANGELOG.md) before you move to a new minor version. The four packages
always share one version number: use the same version for all the ones you reference.

---

## The words this README uses

Event sourcing has its own vocabulary. These are the terms the rest of this page uses.

- **Event:** a record that something happened, such as "100 deposited". Once written, it is never changed in
  everyday use.
- **Stream:** the events of one thing, such as one account, one game or one agent session, named by a stream id.
- **Log** (or **store**): every event of every stream, in the order they were written. In Metatron it is one SQLite
  file, and the store is the object that reads and writes it.
- **Sequence:** an event's place in the whole log: 1, 2, 3 and so on. The store assigns it; it only increases.
- **Kind:** the name of what happened, such as `demo.deposited.v1`. You choose it, and you keep it forever.
- **Payload:** the event's data, as JSON text. Metatron stores it without reading it.
- **Envelope:** a stored event: your kind and payload, plus what the store added (sequence, id, time).
- **State:** where things stand, such as a balance of 120. Metatron does not store state; it computes it from the
  events.
- **Projection:** the class you write that turns events into state. It reads each event and updates what it holds:
  a deposit adds to a balance, a withdrawal subtracts. One log can feed many projections, each computing a different
  view.
- **Fold:** feeding events through a projection one at a time, in order, to build up its state.
- **Replay** (or **rebuild**): emptying a projection and folding the log through it again. When the projection
  itself uses no clock, random numbers or network, the same events always give the same state.
- **Time travel:** replaying only up to a sequence, to see the state as it was at that point.
- **Snapshot:** a saved copy of a projection's state at one sequence, so a rebuild can start there instead of at
  event 1.
- **Checkpoint:** the sequence a projection has folded up to, saved so it can resume there after a restart.
- **Upcaster:** a function that converts an old event's payload to the current shape as it is read.
- **Hash chain:** a fingerprint of each event that covers the one before it, so a changed event breaks the chain.
- **Key provider:** where Metatron gets its encryption keys, such as the Windows, macOS or Linux key store.
- **Port:** an interface Metatron calls for anything from outside, such as the clock, so a test can swap in a fake.

---

## A first program

This program keeps the balance of one bank account. It writes three events (two deposits and a withdrawal) to an
encrypted database file, computes the balance from them, and then computes the balance as it was after the first
event. Each comment says what a line does and why.

Make a console project and add the two packages:

```sh
dotnet new console -n Ledger
cd Ledger
dotnet add package Metatron
dotnet add package Metatron.Sqlite
```

Replace `Program.cs` with this file:

```csharp
// Ledger: a first Metatron program. It writes three events for one bank account to an encrypted database file,
// computes the account's balance from them, and then computes the balance as it was after the first event.

using System.Text.Json;      // .NET's JSON reader: the projection below reads each event's payload with it
using Metatron;              // from the Metatron package: EventData, EventEnvelope
using Metatron.Projections;  // from the Metatron package: IProjection, Replayer
using Metatron.Sqlite;       // from the Metatron.Sqlite package: the store, the clock, the id generator, the key providers

// 1. Choose where the keys live.
// A key provider creates a random 32-byte key the first time a name is asked for, keeps it, and returns the same key
// every time after. KeyProviderSelector picks your operating system's own key store, so no key sits in a plain file:
// on Windows, DPAPI (key files in ./keys, encrypted to your Windows login); on macOS, the Keychain; on Linux, the
// Secret Service (GNOME Keyring, for example). The names keep this program's keys apart from other programs' keys.
var keys = KeyProviderSelector.Select(new KeyProviderSelectorOptions
{
    KeyDirectory = "./keys",                   // Windows only: where the encrypted key files go
    MacKeychainService = "Ledger",             // macOS only: the Keychain service name for this program's keys
    LinuxSecretSchema = "org.example.ledger",  // Linux only: the Secret Service schema for this program's keys
});
// Where there is no unlocked key store (a Linux container, WSL or server with no desktop keyring, or a Mac reached
// over SSH), the first key request fails rather than fall back silently. There you can add
// Posture = KeyProviderSelector.UnprotectedPosture to the options above: the keys then go in plain files in ./keys,
// and anyone who can read that folder can read the database. See "Encrypted at rest" in Metatron's README.

// 2. Describe the encrypted database file.
// "journal-db" is not a password and not an environment variable. It is the name this program gives its file key
// inside the key provider: the first run creates a random key under that name, and later runs get the same key back.
// RawKey hands those 32 random bytes straight to the cipher. (The other option, Password, takes a passphrase that a
// person types, and stretches it into a key first.)
var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
{
    DataSource = "journal.db",
    RawKey = keys.GetOrCreateKey("journal-db"),
});

// 3. Open the event store on that file.
// The store stamps every event it appends with the time and a unique id. It gets both from objects you pass in (an
// IClock and an IIdGenerator) instead of reading the system clock itself, so a test can pass a fake clock and fixed
// ids and get the same events on every run (Metatron.Testing has both). SystemClock and GuidIdGenerator are the real
// ones: the current UTC time, and a unique id that sorts by time.
// chainKeyProvider keys the tamper-evident hash chain with a second key from the same provider. Without that key,
// nobody can change an event and then repair the chain to hide it.
using var store = new SqliteEventStore(factory, new SystemClock(), new GuidIdGenerator(), chainKeyProvider: keys);

// 4. Append three events.
// EventData is what you hand the store. You fill in four fields:
//   StreamId       which thing the event belongs to: here, one account.
//   Kind           what happened, as a name you keep forever. To change a payload's shape later, add a kind with a
//                  new suffix (".v2") and an upcaster; never rename a kind that is already in a log.
//   Payload        the event's data, as JSON text. Metatron stores it and never reads it; your projection does.
//   SchemaVersion  the version of the payload's shape. Start at 1.
// Append returns the stored event, an EventEnvelope, which carries the sequence number the store gave it.
var first = store.Append(new EventData
{
    StreamId = "acct-1",
    Kind = "demo.deposited.v1",
    Payload = """{"amount":100}""",
    SchemaVersion = 1,
});
store.Append(new EventData { StreamId = "acct-1", Kind = "demo.deposited.v1", Payload = """{"amount":50}""", SchemaVersion = 1 });
store.Append(new EventData { StreamId = "acct-1", Kind = "demo.withdrawn.v1", Payload = """{"amount":30}""", SchemaVersion = 1 });

// 5. Compute the balance now.
// Nothing above stored a balance. A Replayer reads the log in sequence order and hands each event to a projection
// (BalanceProjection, at the end of this file), which updates its totals. Rebuild empties the projection, then folds
// every event in the log through it.
var replayer = new Replayer(store);
var now = new BalanceProjection();
replayer.Rebuild(now);
Console.WriteLine($"acct-1 now: {now.Balances["acct-1"]}");

// 6. Time travel: compute the balance as it was right after the first event.
// RebuildEphemeral makes a fresh projection with the function you pass, folds only the events up to throughSequence
// into it, and returns it. The log does not change, and the same call gives the same answer every time.
var then = replayer.RebuildEphemeral(() => new BalanceProjection(), throughSequence: first.Sequence);
Console.WriteLine($"acct-1 after event {first.Sequence}: {then.Balances["acct-1"]}");

// The projection: the one piece you write yourself. It turns events into state. The Replayer calls Reset once,
// then Apply once for each event, in sequence order. Metatron never reads a payload; this class does, and decides
// what each kind of event means.
sealed class BalanceProjection : IProjection
{
    readonly Dictionary<string, decimal> _balances = [];
    public IReadOnlyDictionary<string, decimal> Balances => _balances;   // the state: one balance per account

    public string Name => "demo.balances";       // a stable name; snapshots and checkpoints are saved under it
    public long Position { get; private set; }    // the sequence of the last event folded in, 0 when empty
    public void Reset() { _balances.Clear(); Position = 0; }   // back to empty, before a rebuild

    // An EventEnvelope is one stored event: the four fields you gave in EventData, plus what the store added when
    // it appended it: Sequence (its place in the log), Id (unique to it) and OccurredAt (when it was appended).
    // Apply must give the same result for the same events: no clock, no random numbers, no network call in here.
    public void Apply(EventEnvelope e)
    {
        using var payload = JsonDocument.Parse(e.Payload);
        var amount = payload.RootElement.GetProperty("amount").GetDecimal();
        var change = e.Kind switch { "demo.deposited.v1" => amount, "demo.withdrawn.v1" => -amount, _ => 0m };
        _balances[e.StreamId] = _balances.GetValueOrDefault(e.StreamId) + change;
        Position = e.Sequence;
    }
}
```

Run it with `dotnet run`. It prints:

```text
acct-1 now: 120
acct-1 after event 1: 100
```

Run it again and it prints `acct-1 now: 240` and `acct-1 after event 4: 220`. The log in `journal.db` keeps the first
run's events, and the second run appends three more. The keys stay in your key store under the names `journal-db`
and `metatron-chain`. If you delete `journal.db`, the next run starts a new log with the same keys.

### What to know next

Replay is exact only when your fold is deterministic: no clock, no random numbers, and no network or AI-model call
inside `Apply`. Metatron cannot enforce that inside your code. With a deterministic fold, you can commit a recorded
trace to your repository and have a test fail the moment replay behaviour drifts.

Any retained past state can be rebuilt. The everyday log never deletes. History leaves only through a guarded
maintenance step (snapshot, archive if you want to keep the events, then truncate). After a truncation, pass the
snapshot store to `RebuildTo` or `RebuildEphemeral`. A rebuild refuses with `TruncatedHistoryException` rather than
return a partial state when it finds events it needs missing from the log, before it begins or while it reads. Over a
log that truncation emptied, the newest snapshot in the store is the only evidence of the removed events: delete it,
and a rebuild to a target above the newest remaining snapshot returns that snapshot's state. Without the snapshot
store, a rebuild over such a log reads an empty log and returns the empty state. See *Substrate lifecycle*.

To snapshot a view as well, a projection also implements `ISnapshotable` from `Metatron.Snapshots`. The Quickstart
below shows it.

---

## See it run from a clone

### The Quickstart

```sh
dotnet run --project samples/Quickstart
```

The Quickstart is one runnable program. It tours six core ideas against a real encrypted SQLite database:
appending events, computing state from them, time travel, snapshots, a self-updating view, and the trace format.
It compiles on every build, so its code is always current. When it finishes, it leaves the database on disk and
prints the command that opens it.

After the Quickstart, [`samples/README.md`](samples/README.md) lists 22 small samples in reading order, each
showing one feature, plus the two sample games.

### Look inside the database

The Quickstart prints the exact command to open its database with the `metatron` inspector, run straight from the
repository:

```sh
dotnet run --project src/Metatron.Tool -- inspect "<the path the quickstart printed>" --password quickstart-demo-key
```

The Quickstart writes `metatron-quickstart.db` into the directory you ran it from; pass a path as its first argument
to put the database somewhere else. Beside it, it writes a trace named after the database
(`metatron-quickstart.local.ndjson` by default) and keeps its chain key in a folder named `metatron-quickstart.keys/`.
Each run replaces the database and the trace, and reuses the key in that folder. Before it replaces an existing
database, it checks that the file opens under the demo password and holds an `events` table. It replaces the trace
only when the trace's bytes match the SHA-256 the tour saved beside it (`.sha256`). It refuses (exit 2) and leaves
alone any file that fails these checks. Any database encrypted with the demo password passes, so give the tour a
new path, never one that holds data you want to keep.

The inspector shows the four events the tour appended. Timestamps are in your local time zone and date format, so
yours will differ:

```text
#1  6/14/2026 5:35:55 PM -04:00  [acct-1]  demo.deposited.v1 v1  {"amount":100}
#2  6/14/2026 5:35:55 PM -04:00  [acct-1]  demo.deposited.v1 v1  {"amount":50}
#3  6/14/2026 5:35:55 PM -04:00  [acct-2]  demo.deposited.v1 v1  {"amount":7}
#4  6/14/2026 5:35:55 PM -04:00  [acct-1]  demo.withdrawn.v1 v1  {"amount":30}
4 event(s) shown.
```

`quickstart-demo-key` is the demo's encryption key, hard-coded in the Quickstart. A key typed on the command line,
even in an `export`, lands in your shell history. For real data, read the key with a prompt that does not echo it
into an environment variable, and pass the variable's name with `--password-env`:

```sh
read -rs METATRON_DB_KEY && export METATRON_DB_KEY        # PowerShell 7: $env:METATRON_DB_KEY = Read-Host -MaskInput 'Key'
dotnet run --project src/Metatron.Tool -- inspect "<path>" --password-env METATRON_DB_KEY
```

The Quickstart also prints a `verify` command that checks its keyed hash chain.

### Sample game: Slime & Sequence

`samples/DragonSlime` ("Slime & Sequence") is an endless text-mode battler built on the event log. The log is the
**state machine** (state is a fold over events), the **save file** (quit, relaunch with the same database, and you
resume), and a **replay and time-travel debugger**. It plays seeded sessions and checks that each replays to a
byte-identical result. It has no third-party dependencies; the terminal interface is plain ANSI escape codes.

![Slime & Sequence: a replay of a saved fight, with a kill screen for each slime felled, to the hero's death, then a rewind to the turn the hero had 1 HP left](docs/media/slime-and-sequence.gif)

*A saved fight replayed from its log, with a kill screen for each slime felled, then rewound turn by turn to the moment the hero had 1 HP left.*

```sh
dotnet run --project samples/DragonSlime -- play mygame.db                  # interactive: [A]ttack [C]rit [P]otion [Q]uit
dotnet run --project samples/DragonSlime -- replay mygame.db               # watch it back from the log (Space pause, arrows step/speed, Q quit)
dotnet run --project samples/DragonSlime -- selfcheck --count 200 --seed 1 # headless determinism proof (no game window)
dotnet run --project samples/DragonSlime -- inspect mygame.db 12           # time travel: the state as of event 12
```

The guide is [`samples/DragonSlime/README.md`](samples/DragonSlime/README.md), and the code tour is
[`samples/DragonSlime/TOUR.md`](samples/DragonSlime/TOUR.md).

### Sample game: Ink & Echo

In `samples/InkAndEcho` you are a scribe fleeing through a six-chapter book. The Echo hunts you: it is your own
event stream, replayed twelve turns behind you. A second, dimmer Echo comes from much further back and closes in
each time you descend. To blind the Echo, you crypto-shred a chapter, and lose everything you recorded there.
Tripping your past self is an optimistic-concurrency conflict, shown as a paradox. The hash chain catches a
tampered save, and the game refuses to open it. The log is the save file, so quitting and relaunching resumes the
exact turn.

![Ink & Echo: the Echo follows the scribe's trail, the scribe shreds chapter 1, and metatron verify passes on the same book](docs/media/ink-and-echo.gif)

*The Echo walks your trail twelve turns behind. Shredding chapter 1 blinds it, and `metatron verify` still passes on
the same book.*

```sh
dotnet run --project samples/InkAndEcho                                     # a how-to-play card, then play or demo
dotnet run --project samples/InkAndEcho -- demo                             # watch the game play itself (a short chase)
dotnet run --project samples/InkAndEcho -- demo --rite                      # a whole book at full speed, ending in the Rite
dotnet run --project samples/InkAndEcho -- play mybook.db --seed 3          # arrows or hjkl; s shreds a chapter
dotnet run --project samples/InkAndEcho -- replay mybook.db                 # every frame you saw, back from the log
```

The guide is [`samples/InkAndEcho/README.md`](samples/InkAndEcho/README.md).

Ink & Echo renders the screen as a pure function of state, and state is a fold of the log, so the log can reproduce
every frame the player saw, except in a chapter the player shredded: replay reads those events as tombstones and
cannot recover their turns or boards. A visual regression is then a plain text diff: a one-character change to the
game's layout passes every data test and fails the committed screen transcript. See
[`docs/screen-transcript-goldens.md`](docs/screen-transcript-goldens.md).

---

## What's in the box

Each feature has a short explanation, an **ELI5** (explain it like I'm five), and one example each from games and
from AI.

### Append-only log
Every change is a new event added to the end. The everyday read and write ports have no update and no delete. You
read one stream (one entity's events) or the whole log. The store is thread-safe. In the default file-backed mode,
SQLite's write-ahead log (WAL), readers use their own connections and never block the writer. An in-memory
(`:memory:`) or exclusive-lock store has one connection, so its reads wait for the writer. Two operations change
what is already written: rewriting a payload in place and truncating old events. Both sit behind the guarded
maintenance door (see *Substrate lifecycle*). Both re-chain the tamper-evident hash, so `verify` passes after the
change, and the log keeps no copy of what was rewritten or dropped. If you need an audit trail, append an event that
records the maintenance.
- **ELI5:** a diary you can only add lines to. A separate, clearly marked archivist's desk can squash or box up old
  pages.
- **Game:** a match history, appended move by move, so the whole match can be rebuilt.
- **AI:** an agent's action log, one stream per session: every tool call and decision, in order.

### Deterministic replay
State is computed by folding events. `Rebuild` starts from scratch, `RebuildFromSnapshot` starts from a snapshot,
and `RebuildTo` travels to a sequence. `RebuildTo` refuses to cross a truncated gap rather than return a partial
state; when the whole log was truncated, pass the snapshot store, or it rebuilds to the empty state. The same events always replay to the same state, **given a pure fold**: Metatron guarantees its own replay
but cannot enforce purity inside your `Apply`.
- **ELI5:** rewinding a recording to any past moment, the same every time.
- **Game:** save and load, and kill cams: rebuild the exact board at turn 30.
- **AI:** rebuild what an agent knew at step N to debug a bad decision, or resume a crashed agent from its last
  consistent state.

### Projections that keep themselves current
A projection is a live view built from events, such as a running total or a leaderboard. Two pieces keep one
current without polling: a checkpointed catch-up pump and an in-process append notifier. You connect them once:
subscribe the pump to the notifier. Dispose the subscription and the notifier before the store, or let the store's
`Dispose` drain the notifier. The pump saves its checkpoint durably, so after a restart it resumes from there
without refolding the whole history, but only once the projection's own state is restored (for example from a
snapshot) or rebuilt. The pump refuses a projection that is behind its checkpoint rather than skip events. The
Quickstart and sample 08 show the wiring and check it.
- **ELI5:** a scoreboard that updates itself the instant something happens, and remembers where it stopped.
- **Game:** a live leaderboard or player-stats panel.
- **AI:** a live summary of what an agent has done, or a running token and cost total.

### Optimistic concurrency
When two writers change the same entity at once, `Append(data, expectedStreamVersion)` lets exactly one win. The
other gets a `ConcurrencyException` that names the conflict, and retries.
- **ELI5:** a shared document that stops you saving over an edit someone made since you last looked.
- **Game:** two actions spend the same gold at the same instant. One succeeds, so items cannot be duplicated.
- **AI:** two agents update the same record, and no update is lost.

### Event evolution
When an event's shape changes, old events still load. You register old `Kind`s as revisions, and chained upcasters
convert their payloads to the current shape when `DeserializePayload` reads them. A committed set of old payloads
tests this, so a change cannot break historical data unnoticed.
- **ELI5:** an app that still opens files saved by its old versions.
- **Game:** saves and replays from older patches still load after an update.
- **AI:** your agent's event schema changes as you iterate, and old logs still load.

### Causality on the envelope
Every event can carry a `CorrelationId` (the request, run or session it belongs to), a `CausationId` (the earlier
event that caused it), and opaque `Metadata`. The hash chain covers them: it detects an edit but cannot prevent one.
`ReadByCorrelation(id)` returns every event of one request, run or session through an index. `ReadById(id)` fetches
the event a `CausationId` points to, so you can follow a chain of causes link by link. These are read ports, not a
query language; a richer view is a projection you fold over the log.
- **ELI5:** each event wears a tag saying what caused it, so you can follow the dominoes.
- **Game:** this explosion came from that grenade, thrown by that player, in that match.
- **AI:** follow one user request through every tool call and effect it set off.

### Bounded, index-served reads
Reads stay cheap as the log grows. `ReadLatest(n)` and `ReadFrom(after, limit)` page through the whole log.
`ReadStreamLatest(streamId, n)` returns the newest *n* events of one stream and reads only those rows.
`ReadBySequence(seq)` fetches one event by its sequence with one primary-key lookup, O(log n). An existing index
serves each of them: no full table scan, no sort in memory.
- **ELI5:** asking for the last 50 messages in one chat reads 50 rows, not the whole chat.
- **Game:** an admin page shows a match's latest events without loading its whole timeline.
- **AI:** a dashboard lists each session's latest actions, even after millions of events.

### Encrypted at rest
Give the store a `Password` (a passphrase) or a `RawKey` (a random 32-byte key, used without key derivation), and
SQLite3MultipleCiphers encrypts the whole **live** database file. Encryption is the default for a file-backed store:
open one **without** either and it **fails closed**. To accept a plaintext file
on purpose, pass `AllowUnencryptedAtRest = true`.

There are two layers. The **`Password`** or **`RawKey`** keys the whole-file encryption. An optional
**`IKeyProvider`** supplies the other secrets: the per-stream payload keys (for crypto-shredding) and the key of the
HMAC chain. The password should also come from a key provider, so it never sits in your code. Windows DPAPI (the Data
Protection API), the macOS Keychain and Linux libsecret keep the key in the operating system's secure store. For
containers with no key store, `UnprotectedFileKeyProvider` keeps the key in a plain file, as its name says.

**Cold-archive exports are plaintext by design.** The `ArchiveSegment` maintenance call decodes events into a
portable file (newline-delimited JSON, NDJSON, compressed with zstd). The key stays in the key store and never
travels with the archive. When the store is encrypted (it has a `Password`, a payload key provider, or both), the
call refuses to run unless you pass `allowPlaintextExport: true`, which says you will protect the archive yourself
(for example with age, gpg or an encrypted volume). `metatron export` guards a password-protected database the same
way: it needs `--allow-plaintext-export`, plus `--force` to write the clear text to the terminal instead of to
`--output FILE`.
- **ELI5:** your data file is locked in a safe. With an OS key store, the operating system holds the key. The
  plain-file fallback tapes the key to the safe.

**Project isolation (opt-in).** On a shared machine the OS key store is global, so two stores that use the same
key *names* reach the same entries: one project could read another's keys. Wrap your key provider in
`ScopedKeyProvider(inner, scope)` to give each project its own key namespace. Every key name is rewritten to a
fixed, collision-free name that is valid in every key store (`KeyNameScope.Resolve`), so stores under different
scopes never share an entry. An unwrapped provider behaves exactly as before. The scope is any ASCII string that is
not blank; `KeyNameScope.Resolve` refuses any other. One sharp edge: wrapping renames every key, so a store made
before the wrap no longer finds its old keys in that provider: a moved file password stops the file opening, a moved
chain key fails verification and refuses the next append, and moved payload keys fail reads. Re-key it with `RekeyAsync`, or start a new scoped
store.

### Forgetting a stream (crypto-shredding)
An append-only log never deletes, but you can make one stream's payloads **unreadable** by destroying its key. Your
key provider decides how far that reaches; there is no flag:
- `Maintenance.ShredStreamKey(scope)` destroys the stream's key stored in the database. Reads of the stream through
  that store return the marker `{"metatron.shredded":true}` (another store already open on the file can still read
  through a key it has cached, ADR-0044; its appends read the key row and fail closed), the hash chain still
  verifies, and new appends to the stream fail closed.
  With a provider that cannot revoke, the shred is **local**: *copies* (replicas, backups, the WAL) keep their own
  key and stay readable, so you erase each copy yourself. In exchange, backups stay self-contained and portable.
- With a revocable key provider (a `DelegateKeyProvider` over a key management service or vault, or an OS key
  store), each stream's key is also wrapped under an external key for its scope. `ShredStreamKey` then also revokes
  that external key, and `Maintenance.RevokeScopeKey(scope)` does the same but fails loudly if the provider cannot
  revoke; it never falls back silently. The revoke makes the stream's payloads unreadable in the database, its WAL,
  its replicas and its backups at once. It does not reach a plaintext archive exported before it, or a snapshot of
  yours that holds the payload. The limits: backups are no longer self-contained, and a key revoked in one
  machine's OS key store does not follow the data to another machine.

Both are cryptographic mechanisms, not compliance guarantees; European data-protection regulators hold that
encrypted personal data is still personal data. The envelope (stream id, kind, timestamps, causality) stays in plain
text after either, so keep secrets in the `Payload`. The data-lifetime table in
[`docs/specs/metatron-crypto-shredding.md`](docs/specs/metatron-crypto-shredding.md) lists where each copy of the
data lives and how to erase it, with the hard-delete companion `RewritePayload`; see also [`SECURITY.md`](SECURITY.md).
- **ELI5:** every stream is in its own locked box. The local way throws away your copy of the box's key. The
  propagating way destroys the only key, kept off-site, so every backup's box is dead too.
- **Game:** keep local save data private. With an OS key store, a save copied from a stolen or shared machine cannot
  be read without the player's login. This is **not anti-cheat**: the player holds the key, so the player can
  decrypt a save, edit it, re-encrypt it and recompute the chain. Tamper evidence suits a server that checks a log
  a client submitted. See *Verify integrity without read access*.
- **AI:** agent logs often hold code, secrets or user data. With an OS key store, a copy of the file from a stolen
  laptop is unreadable without the user's login. With the plain-file fallback, the key usually sits on the same
  disk, and whoever has the disk can read the log.

### Verify integrity without read access
The hash chain covers each event's **stored** bytes, and `VerifyIntegrity()` re-hashes those bytes without decoding
them. So checking a log needs only the **chain key**, never the payload key. Encrypt the payloads with per-stream
keys, leave the file itself openable, and anyone you give the chain key can verify the log but not read it. An
attempt to read fails loudly. The limits:
- **Only the payload is encrypted.** `kind`, `stream_id`, timestamps, `metadata` and correlation ids are stored in
  plain text, and the verifier reads them. Keep secrets in the payload.
- **The chain is symmetric,** so a passing check shows integrity, not authorship. Anyone who holds the chain key,
  including the verifier, can re-chain a different log that also passes. Proving authorship to the public needs an
  outside anchor, such as committing the chain's head to git.

**Cheap checks on every tick.** `VerifyIntegrity()` reads the whole log, O(N): the right periodic backstop. For a
check on every agent step or refresh, pair two cheaper calls. `VerifyHead()` is O(1) and catches a truncated tail or
a head that moved backward. `VerifyIntegrity(watermark + 1)` is O(changes) and catches a rewrite of any row after
the last verified point. An edit to the row **at** the watermark or below it is caught only by the periodic full
`VerifyIntegrity()`. `metatron verify --head` runs the O(1) check from the terminal. See
[`docs/specs/metatron-hash-chain.md`](docs/specs/metatron-hash-chain.md).
- **ELI5:** you give someone a sealed diary and a "nobody changed this" checker, without the key to read it.
- **Game:** publish a match log that a tournament can check, while the players' private inputs stay encrypted.
- **AI:** let an auditor check that an agent's action log is intact without reading the prompts, tool inputs or
  outputs. This is a technical integrity check, not a compliance attestation.

### Substrate lifecycle
Tools that keep a growing log from bloating: transparent zstd payload compression, payload rewrite (compaction),
snapshot then truncate (drop old events safely), cold-archive export to a separate file, storage statistics, and
space reclaim.
- **ELI5:** housekeeping for the diary. Squash old pages, photograph where things stand so you can throw away the
  oldest pages, and box up old volumes.
- **Game:** a multiplayer server logs every player action, and after months the file is slow to load. Snapshot the
  world, archive the old events, then drop them and compress the rest.
- **AI:** a long-lived agent project's log gets large. Snapshot the state, archive old runs, and keep the working
  database lean.

### Flight recorder
Every event can be written to a byte-stable text trace in NDJSON, one JSON object per line. The **replay oracle**
is the known-correct answer you check against. Record a real run to a file, record the state it produced, and
commit both. A test replays the recorded file and checks that the result still matches. If a code change makes the
same events replay to a different result, the build fails.
- **ELI5:** a plane's black box, plus an alarm that goes off if your logic quietly changes.
- **Game:** commit a recorded match, and fail the build if the same inputs produce a different outcome.
- **AI:** pin an agent's expected behaviour on a recorded scenario, so a test fails the moment a change alters how
  it replays.

---

## What the cryptography does and does not give you

Metatron encrypts data at rest and makes changes to the log detectable. It is **not** a security product. Know its
limits before you rely on it:

- **No third-party audit.** Nobody outside the project has reviewed the code or the design.
- **No formal threat model.** [`SECURITY.md`](SECURITY.md) states, informally, what each layer protects.
- **No cryptographer on the project.** Metatron uses standard primitives from established libraries
  (ChaCha20-Poly1305 from SQLite3MultipleCiphers, and .NET's AES-256-GCM and HMAC-SHA256) and invents none of its
  own. Nobody with that expertise has reviewed how it combines them.
- **No claim of resistance to a determined attacker.** Anyone who can run code as your user, or read the process's
  memory, can get the keys.

**Every guarantee depends on where the key is kept.**

| Mechanism | What it gives you | What it depends on |
|---|---|---|
| Whole-file encryption (`Password`) | A copy of the database file is unreadable without the key. | The key provider. With an OS key store (Windows DPAPI, macOS Keychain, Linux libsecret), reading the key needs the user's login. With `UnprotectedFileKeyProvider`, the key is a plain file, normally on the same disk: whoever has the disk has both. |
| Hash chain (`VerifyIntegrity`) | An edited or deleted row is detected. A cut-off tail is detected in a store that carries the head-anchor row (see below). | A chain key. Keyed (HMAC-SHA256, recommended): only a key holder can change rows and recompute the chain so that the log still verifies. Unkeyed (plain SHA-256, the default): anyone who can edit rows can recompute it. |
| Crypto-shredding | A stream's payloads become unreadable once its key is destroyed. | The key provider and your copies. A local shred covers this file only. Revoking every copy at once needs a revocable provider. The envelope fields are never encrypted by this layer and survive a shred. |

**The head anchor.** A check of the whole log detects a cut-off tail only in a store that carries the head-anchor
row. A log gets it with its first append, and every write keeps it current. A store opened without a chain key adds
it to a non-empty log written before the anchor existed; a store with a chain key does not, and `VerifyHead`,
`VerifyIntegrity` and `metatron verify` report that log as missing its anchor until `Maintenance.RechainLog`
anchors it as it stands.

**Keyed and unkeyed chains.** With a keyed chain, someone without the key cannot edit, delete or cut off rows and
recompute the chain and anchor so that the log still verifies; a key holder can, so it shows integrity, not
authorship. An unkeyed chain needs no key to verify. It catches corruption and any edit made without recomputing
the chain.

None of these is a compliance guarantee: rigorous data-protection support is a goal, not a claim. To report a
vulnerability privately, see [`SECURITY.md`](SECURITY.md).

---

## The `metatron` inspector

`Metatron.Tool` is a small, **read-only** command-line inspector for Metatron databases. It issues only `SELECT`
and `PRAGMA` reads and always opens a database in SQLite's read-only mode. So it never recovers a write-ahead log or
rolls back a journal left by an interrupted write, because both of those write to the database; it refuses such a
database and says how to recover it. It is safe to point at a live database, with one caveat: when SQLite opens a
database in WAL mode, even read-only, it may create the `-wal` and `-shm` files beside it. The database file itself
is never touched.

### Run it, or install it as `metatron`

Install it from NuGet:

```sh
dotnet tool install --global Metatron.Tool
metatron --help
```

From a clone, run it with nothing to install:

```sh
dotnet run --project src/Metatron.Tool -- inspect <db> --password-env VAR
```

Or build it from the clone and install it as `metatron`, offline: `sh scripts/install-tool.sh` (Windows:
`pwsh scripts\install-tool.ps1`). The script packs the tool into a temporary folder and installs it from that folder
only, so no other package feed can supply it.

If your shell cannot find `metatron` afterwards, the .NET global-tools folder is not on your `PATH`:

```sh
export PATH="$PATH:$HOME/.dotnet/tools"   # Linux/macOS: add to ~/.bashrc or ~/.profile to keep it
# Windows PowerShell:  $env:PATH += ";$HOME\.dotnet\tools"   (add to your profile to keep it)
```

To remove it, run `dotnet tool uninstall --global Metatron.Tool`.

### What it can open

It opens a Metatron database keyed with a `Password` or a `RawKey`, or an unencrypted one. Pass the key with
`--password` or `--password-env`. For a `Password`, give the same value your code passes; it is compared exactly, so a
key your code turns into upper-case hex must be given in upper case. For a `RawKey` (or a database migrated with
`MigrateToRawKeyAsync`), give the text `raw:` followed by the key's 64 hex digits, in upper or lower case. The inspector
holds no payload keys, so a payload encrypted with a per-stream key (the crypto-shredding layer) shows as the
placeholder `{"metatron.encrypted":true}`, while the event's structure and the hash chain still verify. It holds no
codec but zstd either, so a payload your own `IPayloadCodec` stored (a codec id from 6 to 255) shows as
`{"metatron.custom-codec":ID}`. When `export --output` wrote any rows with a placeholder, its summary ends with how many.

The first program above keeps both of its keys in your operating system's key store, so you get them from code.
Add these lines to its `Program.cs`, just before step 2. They print the database key as `raw:` and its hex, then the
chain key as hex, and stop:

```csharp
if (args is ["--print-keys"])
{
    Console.WriteLine($"raw:{Convert.ToHexString(keys.GetOrCreateKey("journal-db"))}");
    Console.WriteLine(Convert.ToHexString(keys.GetOrCreateKey("metatron-chain")));
    return;
}
```

Both lines are secrets: put them straight into environment variables, and never into a file you commit.

```sh
# bash or zsh, in the Ledger folder:
export LEDGER_DB_KEY=$(dotnet run -- --print-keys | sed -n 1p)
export LEDGER_CHAIN_KEY=$(dotnet run -- --print-keys | sed -n 2p)
# Windows PowerShell:  $k = dotnet run -- --print-keys; $env:LEDGER_DB_KEY = $k[0]; $env:LEDGER_CHAIN_KEY = $k[1]

metatron verify journal.db --password-env LEDGER_DB_KEY --chain-key-env LEDGER_CHAIN_KEY
metatron inspect journal.db --password-env LEDGER_DB_KEY --stream acct-1
```

### The verbs

| Verb | What it does |
| --- | --- |
| `inspect` | List events. Narrow with `--last N` (the newest N; of one stream with `--stream`), `--from SEQ`, `--limit N`, or `--stream ID`. Timestamps print in your local time zone and format. |
| `stats` | Database size, event count, sequence range, and the stored bytes of each stream. |
| `export` | Write the whole log as NDJSON (one JSON object per line, ISO 8601 timestamps) to the terminal, or to a file with `--output FILE`. |
| `verify` | Check the database's structure, walk the hash chain (`--chain-key-env VAR` for a keyed chain), and check the head anchor, which catches a truncated tail. A failure names the first sequence where the log stops matching. |

Every verb takes `--password PW` or, better, `--password-env VAR`, which keeps the key out of your shell history.
Every other option applies only to the verb the table names it with; given to another verb, it is refused as a
usage error. `metatron --version` prints the version.

`export --output FILE` writes a new or ordinary file to `FILE.partial`, flushes it to disk, and renames it to `FILE`
only when it is complete, so a failed export never leaves a half-written `FILE`. A failed export deletes
`FILE.partial`; when another program has it open and the delete fails, the export names it on stderr and says to
delete it. A replaced file keeps its permissions. If anything is already at `FILE.partial`, such an export refuses
with exit 1, names it, and leaves it as it is: it creates `FILE.partial` only when nothing is at that name. An
existing `FILE` this process cannot write is refused before that check, with exit 2. A killed
export leaves `FILE.partial`, which holds decoded plaintext when the store is encrypted. A symbolic link, a device
(`/dev/null`, `/dev/stdout`, `NUL`) or a pipe is written directly: the link stays a link, and a failure or a kill
leaves what was already written where it was written, for a link in the file it leads to.

### Exit codes

Every outcome has its own exit code, and `metatron --help` lists them. No input ends in a stack trace.

| Code | Meaning |
| --- | --- |
| 0 | OK. |
| 1 | Usage error: a bad verb or option, an `--output` that is a folder, the database, or one of its files, an `--output` the tool cannot tell from the database, or a new or ordinary `--output` whose `FILE.partial` already exists. |
| 2 | Failure: a file that is locked or cannot be read or written, a refused plaintext export, or an unexpected error. |
| 3 | `verify` found an integrity problem: a damaged row or chain link (named by its sequence), a chained log with no head anchor, or a damaged page. |
| 4 | The database file was not found. |
| 5 | The file looks encrypted and the key is missing or wrong. This is the fallback: any file SQLite cannot read that none of the checks for 6 catches gives 5, such as a binary file of another format or UTF-16 text. |
| 6 | Not a Metatron database: a folder, an empty file, a file under 100 bytes, an unencrypted SQLite file that will not open, a UTF-8 text file, or a SQLite database without Metatron's `events` table. |
| 7 | `verify` cannot run: the log has no hash chain. `--allow-legacy` inspects it anyway. |
| 8 | The database is corrupt: a stored page or an event row is damaged. |
| 9 | `verify` cannot run: the chain looks keyed and no chain key was given. It is not reported as tampering. |

A damaged row (a value the store never writes, or a payload that does not decode) is reported at its sequence.
`verify` exits 3 for it, whether or not the log has a hash chain, and `--allow-legacy` does not hide it. `inspect`
and `export` exit 8 for it, and so does `stats` when the damage is in a column it reads. With `--chain-key-env`,
every chain mismatch is 3: the log was changed, or the key is not the writer's.

### What you would use it for

- **Debug a wrong value.** `metatron inspect <db> --stream acct-1` shows the exact events behind a projection's
  number, in order.
- **Check whether the log was altered.** `metatron verify <db>` recomputes the hash chain and checks the head
  anchor. An altered row, a row deleted mid-log, or a truncated tail makes it fail, unless whoever made the change
  also recomputed the chain and the anchor (see *Keyed and unkeyed chains*). Either way, the head anchor catches
  a tail deleted without a new anchor. It cannot see a commit that a power cut loses whole, because each commit writes
  its events and the anchor together; the default `synchronous=FULL` keeps every acknowledged append through a power
  cut.
- **See size and growth.** `metatron stats <db>` shows how big a log is and which streams dominate.
- **Share or archive a log.** `metatron export <db> --output run.ndjson` writes a portable dump that diffs well.
  Attach it to a bug report, or commit it as a golden trace for the replay oracle. An encrypted database also needs
  `--allow-plaintext-export`, because the dump is plain text.
- **Inspect an agent run.** Open an agent's run log to see what it did, step by step: after a crash, a surprising
  decision, or to audit a session.

---

## Known issues and limitations

- **Encryption stack.** Encrypted storage uses `SQLite3MC.PCLRaw.bundle` **2.3.3** (SQLite3MultipleCiphers 2.3.3 on
  SQLite **3.53.0**), the maintained, free, MIT-licensed binding from the SQLite3MultipleCiphers project. It replaces
  the deprecated `SQLitePCLRaw.bundle_e_sqlite3mc` 2.1.11. The cipher is **pinned to ChaCha20-Poly1305** rather than
  left to the bundle's default, and a test checks it. Keep exactly one SQLitePCLRaw bundle in your dependency graph:
  reference `Microsoft.Data.Sqlite.Core` (as Metatron does), **not** the full `Microsoft.Data.Sqlite`, and do not
  also reference `bundle_e_sqlite3mc`.
- **A native crash under heavy encrypted-connection churn: keep pooling on.** Crash dumps confirm an intermittent
  access violation inside the native SQLite3MultipleCiphers code (`sqlite3_step`). It happens when many threads
  rapidly open, migrate, use and close their own encrypted connections at once on a heavily loaded machine. It
  matches known upstream reports (Microsoft.Data.Sqlite issue 480, SQLitePCLRaw issue 588). Normal concurrent reads
  and appends on an open store do not trigger it. **Keep connection pooling on (the default):** pooling reuses
  connections, which avoids the churn, and Metatron's per-operation read connections rely on it. Turn pooling off
  only in throwaway or test code that must release temporary files.
- **Platforms, including musl (Alpine).** `SQLite3MC.PCLRaw.bundle` ships native builds for Windows (x64, arm64,
  x86), glibc Linux (x64, arm64, arm), **musl Linux (x64, arm64, arm)**, macOS (x64, arm64), Android, iOS and browser
  WebAssembly, so an Alpine base image works. On a platform with no native build, the first open fails with a clear
  native-load error.
- **Trimmed and native AOT (ahead-of-time compiled) apps: use source-generated serialization.** Payload
  serialization over your event types uses reflection by default, so it is marked `RequiresUnreferencedCode` and
  `RequiresDynamicCode`. Build the serializer with `EventSerializer.SourceGenerated(registry,
  MyJsonContext.Default)` (or `registry.Freeze(MyJsonContext.Default)`), passing a source-generated
  `JsonSerializerContext` that covers every event type: each current kind **and** every registered revision type.
  The serializer checks the context at startup, so a missing kind fails there with a clear error, not at the first
  read in a trimmed binary. The context must use default options: no naming policy, key policy, number handling,
  reference handling, converters, string enums or other setting that reaches the bytes. Name a property with
  `[JsonPropertyName]` and put `[JsonConverter]` on a type or property instead. `Freeze` refuses any other context, and
  a context that generates a type in serialization-only mode. A trimmed, native AOT publish is tested end to end; see
  [`docs/specs/metatron-upcasting.md`](docs/specs/metatron-upcasting.md) and `tests/Metatron.TrimConsumer`.

  If your context sets a camelCase naming policy, keep camelCase bytes by naming each property: remove the policy and
  put `[property: JsonPropertyName]` on every payload property, nested types included, with the name the policy
  wrote. Payloads already stored then read back as before. The `DragonSlime` and `InkAndEcho` samples do this.

  ```csharp
  internal sealed record GameStarted(
      [property: JsonPropertyName("seed")] ulong Seed,
      [property: JsonPropertyName("heroName")] string HeroName) : IEvent;
  ```

---

## Building from source

You need only the .NET 10 SDK (see *Install*). One command checks a change:

```sh
bash scripts/check.sh          # macOS / Linux (or Git Bash on Windows)
pwsh scripts/check.ps1         # PowerShell 7 (Windows)
```

It runs three steps in order and stops at the first failure, naming it:

1. format verify;
2. the build (warnings are errors in every project except the trim test harness, `Metatron.TrimConsumer`);
3. the full suite (`scripts/test-full.*`): unit, property (CsCheck), SQLite integration, architecture
   (NetArchTest), and the golden replay oracle.

The full suite leaves out three groups on purpose: the slow tests (`Category=Release`), the long soak tests
(`Category=Stress`, run with `scripts/soak.*`) and one Linux key-store test (`Category=FailClosed`) that must run in
a process of its own. Do not run a bare `dotnet test Metatron.slnx`: it runs all three in the same pass as
everything else. [`CONTRIBUTING.md`](CONTRIBUTING.md) says how to run each group, and what the git hooks in
`.githooks/` do (turn them on once per clone with `git config core.hooksPath .githooks`).

Each script in `scripts/` is one C# job: `scripts/<job>.cs` does the work, and `scripts/<job>.sh` (macOS, Linux) and
`scripts/<job>.ps1` (Windows) only pass their arguments to it.

---

## How Metatron is made

Metatron is written 100% by AI agents: Claude models from Anthropic, in Claude Code, write its code, tests and
documents. Jeff Weinstein (Architekt909), the maintainer, directs the work, makes the decisions and reviews the
results. In a larger change, a separate agent writes failing tests before the code exists. A model from a second
vendor (OpenAI's `gpt-6.2-astra`, through Codex) reviews the pull requests that change code outside the tests. Before
a change to code reaches `main`, the full suite runs on the maintainer's own Windows PC and Mac.
[How Metatron is made](docs/how-metatron-is-made.md) describes the whole process, the machines, and what the tests do
not catch.

## Why "Metatron"

In Jewish mystical tradition, Metatron is the scribe of heaven: the angel who writes down what happens. That is close
to a plain description of this library: it writes down every event, keeps the record intact, and can show you exactly
what was written at any point. Some names are picked because they fit; this one just happened to fit almost perfectly.

The maintainer had another reason to like it: Metatron is one of his favorite demons to fuse in the *Shin Megami
Tensei* games. And yes, it sounds like a Transformer. The name is one letter away from one.

## Documentation

- [`docs/adr/`](docs/adr/): every design decision, as a numbered architecture decision record (ADR). A record is
  never edited; a changed decision gets a new one.
- [`docs/specs/`](docs/specs/): how each system works now.
- [`docs/chronicles.md`](docs/chronicles.md): what shipped and why, in plain language.
- [`docs/roadmap.md`](docs/roadmap.md): what is next, and what is deliberately left out (no server, no Postgres, no
  domain-driven design framework, no message bus).
- [`CHANGELOG.md`](CHANGELOG.md): the changes in each version.
- [`CONTRIBUTING.md`](CONTRIBUTING.md) and [`SECURITY.md`](SECURITY.md).

## License

Metatron is released under the [MIT License](LICENSE.txt).
