# A guide to the samples

The repository holds 23 small sample programs, a Quickstart tour, an agent flight recorder and two games. Each sample is a real program that
uses Metatron through its public packages, and each one teaches one feature. This page says what each one teaches,
first in plain words and then technically, so that you can pick the one you need.

## What the samples are

- **They compile in every build.** The samples are part of the repository's solution, and the build treats every
  warning as an error. Code shown from them cannot quietly go out of date.
- **They check themselves.** Each numbered sample verifies its own result at the end. It prints `OK` and exits with
  code 0 when the library behaved as the sample says, and exits with a non-zero code when it did not.
- **They clean up.** A sample that needs a database creates it in a temporary folder and deletes the folder before
  it exits. The Quickstart and the agent flight recorder are the exceptions: they keep their database for you to
  inspect.

The samples live in the [`samples` folder](https://github.com/Architekt909/Metatron/tree/main/samples) of the
repository, not in the NuGet packages. Clone the repository and you need only the .NET 10 SDK. Run one sample from
the repository's root folder:

```sh
dotnet run --project samples/04-time-travel
```

Run every numbered sample, then the Quickstart, with one script. It builds each one in Release, reports each result,
and fails if any sample fails:

```sh
bash scripts/run-samples.sh        # or, in PowerShell 7: pwsh -File scripts/run-samples.ps1
```

## A suggested path

1. **Sample 00, with [Getting started](getting-started.md).** The tutorial builds this program step by step.
2. **The Quickstart.** One program that tours six ideas against a real encrypted database and explains each step as it
   prints.
3. **Samples 01 to 16, in order.** The core ladder. Each one builds on the ones before it, and sample 16 puts them
   together.
4. **Samples 17 to 22, in any order.** Focused extras, each showing one more advanced feature on its own.
5. **The games.** DragonSlime and Ink & Echo show the features working together in a program with real state.

Each entry below links the sample's code and, where a reader wants the deeper why, the architecture decision record
(ADR) behind the feature.

## Start here

### 00: Getting started

**In plain words.** A bank account whose balance is never written down: you add lines to a statement, and the
balance is what the lines add up to.

**Technically.** Gets its keys from `KeyProviderSelector`, opens an encrypted store with a `RawKey`, appends three
events, folds them into a balance with `Replayer.Rebuild` and `RebuildEphemeral`, closes the store, then opens the
file again with a new factory and reads the stream back with `ReadStream`. It checks that the balance is 120 now and
100 after the first event, that the reopened file returns the three events in order, and that an event of a kind the
projection does not know leaves the balance at 120 and still moves `Position` past it.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/00-getting-started/Program.cs)

### The Quickstart

**In plain words.** A guided tour that narrates as it runs: two accounts, their balances, the balances in the past,
a saved state, a view that updates itself, and a recording of the run.

**Technically.** One program in
[`samples/Quickstart`](https://github.com/Architekt909/Metatron/blob/main/samples/Quickstart/Program.cs). It
appends four events (one with an expected version), folds them, rebuilds the state as of sequence 2, saves and
restores a snapshot, keeps a view current with an `EventNotifier` and a `CatchUpPump`, and writes the log as an NDJSON
(newline-delimited JSON) trace that it reads back line for line. It checks each step and exits with 1 if one fails,
or 2 if it cannot use the database path you gave. It keeps its database, trace and chain key on disk, and prints the
commands that open them with the `metatron` inspector. It replaces only a database it wrote itself.

## The basics

### 01: Append and read back

**In plain words.** A ledger with numbered lines: you can only write on the next empty line, and you read it from
the top.

**Technically.** Appends three events with `Append` and reads the whole log with `ReadFrom`. It checks that every
event came back and that the sequences are 1, 2, 3.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/01-append-read/Program.cs),
[ADR-0024](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0024-adapter-clock-id-generators.md)
(the shipped clock and id generator)

### 02: Encrypted at rest

**In plain words.** A safe for the database file. The right combination opens it. A wrong one keeps it shut and
says so, instead of showing scrambled pages.

**Technically.** Writes two events under `SqliteDatabaseOptions.Password`, closes the store, and reopens it with the
right key and then a wrong one. It checks that the events come back under the right key, and that the wrong key
throws `StoreOpenException` with `Failure` set to `NotADatabaseOrWrongKey` and a message that names the password,
not SQLite's raw "file is not a database".
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/02-encrypted-at-rest/Program.cs)

### 03: State is a fold

**In plain words.** Your balance is the sum of your statement. Lose the summary and you can always add it up again.

**Technically.** Appends deposits and withdrawals for two accounts and folds them with `Replayer.Rebuild` into a
projection that implements `IProjection`. It checks the balances against the sums worked out by hand, and that the
projection's `Position` is the last sequence.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/03-projection-fold/Program.cs),
[ADR-0001](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0001-metatron-scope.md)

## State and time

### 04: Time travel

**In plain words.** Scroll a document's history back to any earlier save, and get exactly what it said then.

**Technically.** Appends five increments, then rebuilds a counter as of every sequence from 0 to 5 with
`RebuildEphemeral`, rewinds a long-lived counter with `RebuildTo`, and moves it back to the head with `Rebuild`. It
checks every state against the running totals worked out by hand.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/04-time-travel/Program.cs),
[ADR-0009](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0009-replay-to-sequence-time-travel.md)

### 06: Resume after a restart

**In plain words.** A bookmark: after a restart, the reader goes on from the marked page instead of reading the
whole book again.

**Technically.** A `CatchUpPump` folds a view to the head and saves its checkpoint in a `SqliteCheckpointStore`.
After a simulated restart, it rebuilds the empty view to the checkpoint with `RebuildTo`, appends two events, and
pumps again. It checks that the checkpoint survived the restart and that the second pump folded only the two new
events.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/06-catch-up-pump/Program.cs),
[ADR-0008](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0008-catch-up-pump-and-checkpoints.md)

### 07: Snapshots

**In plain words.** A save point in a game: load it and play only what came after, with the same result as playing
from the start.

**Technically.** Saves a projection's state at sequence 4 in a `SqliteSnapshotStore`, through the `ISnapshotable`
interface, then rebuilds a new projection with `RebuildFromSnapshot`. It checks that the result equals a full fold
and that only the two events after the snapshot were folded.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/07-snapshots/Program.cs),
[ADR-0007](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0007-substrate-lifecycle.md)

### 08: A view that updates itself

**In plain words.** A scoreboard that changes when a point is scored, instead of someone checking the score every
second.

**Technically.** Subscribes a `CatchUpPump` to an `EventNotifier`, appends five events, and shuts down in the safe
order: the notifier, then the store. It checks that the notifier delivered at least once and that the view reached
the head. The notifier may merge several appends into one delivery, so the check is on the view, not on a count.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/08-notifier/Program.cs),
[ADR-0015](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0015-in-process-event-notification.md)

## Change and safety

### 05: Two writers, one stream

**In plain words.** Two clerks fill in the same order form. The second to hand it in is told that the form changed
since they read it, instead of overwriting the first clerk's work.

**Technically.** Two writers read the stream version (0). The first appends with that expected version and wins;
the second gets a `ConcurrencyException`, reloads the version and retries. It checks that the exception reported
the actual version 1, and that the stream ends with both events in order.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/05-optimistic-concurrency/Program.cs),
[ADR-0013](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0013-expected-version-append.md)

### 09: An unknown kind is kept

**In plain words.** An older app opens a file from a newer version and keeps the parts it does not understand,
instead of throwing them away.

**Technically.** Registers one kind in an `EventKindRegistry`, then reads a payload of a kind it never registered
through an `EventSerializer`. It checks that the known kind comes back as its record type, and that the unknown one
comes back as a `RawUnknownEvent` with the kind and the exact JSON kept.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/09-unknown-kind/Program.cs),
[ADR-0002](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0002-flight-recorder.md)

### 10: Changing an event's shape

**In plain words.** A form gains a new field. Old forms are still accepted, and the new field gets a sensible value
when you read one.

**Technically.** Registers the new shape with `RegisterCurrent`, the old one with `RegisterRevision`, and a
converter with `RegisterUpcaster`. It reads an old payload and gets the new shape, then runs a committed set of old
payloads through `UpcastingFixture.AssertAll` from `Metatron.Testing`. It checks both.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/10-upcasting/Program.cs),
[ADR-0010](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0010-upcasting-event-revisions.md)

### 11: Record a run, replay it as a test

**In plain words.** A recording of a test run. Play it back after a code change; if the result differs, the test
fails. The parts that may differ honestly, such as an AI model's wording, are marked and left out of the
comparison.

**Technically.** Writes two events as an NDJSON trace with `ReplayOracle.ToTrace`, reads it back with `FromTrace`,
and compares runs with `AssertEquivalent`. A `TraceMask` marks one kind's payload as varying. It checks that the
trace reads back exactly, that a run with a different model reply passes with the mask, and that the same run fails
without it.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/11-replay-oracle/Program.cs),
[ADR-0019](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0019-public-replay-oracle-api.md)

### 12: Catch an edit made behind the store's back

**In plain words.** A seal across every page of a ledger. Change one page with a pen and the seal breaks from that
page on.

**Technically.** Appends four events with a keyed hash chain (`chainKeyProvider`) and copies the file after the
second. It records the head from `VerifyHead` as a watermark and checks the live file and the older copy against it.
Then it edits one row with a raw SQL `UPDATE` that goes around the store, and runs `VerifyIntegrity` before and
after. It checks that the log verifies clean first, that `VerifyHead` alone passes on the older copy but the watermark
check refuses it, and that after the edit the report names sequence 3, the row that was edited.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/12-hash-chain-verify/Program.cs),
[ADR-0017](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0017-tamper-evident-hash-chain.md)

## Data over time

### 13: Forget one stream

**In plain words.** Each customer's records sit in their own locked box. Destroy the key to one box and its
contents can never be read again, while the list of boxes stays complete.

**Technically.** Encrypts payloads per stream (`payloadKeyProvider`) and destroys one stream's key with
`Maintenance.ShredStreamKey`. It checks that the stream's payloads now read as a fixed "shredded" marker, that
another stream is untouched, that a new append to the shredded stream is refused, and that `VerifyIntegrity` still
passes. This is a cryptographic mechanism, not a legal guarantee of erasure.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/13-crypto-shredding/Program.cs),
[ADR-0018](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0018-crypto-shredding-per-stream-keys.md)

### 14: Compression

**In plain words.** Large records are vacuum-packed on the shelf, and come out the same when you open them.

**Technically.** Stores with a `ZstdPayloadCodec` and a 256-byte threshold, appends one large payload, and reads it
back. It checks that the payload comes back byte for byte, and that the stored size that `GetStreamSizes` reports
is less than half the raw size.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/14-compression/Program.cs),
[ADR-0007](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0007-substrate-lifecycle.md)

### 15: Keep the log bounded

**In plain words.** Clearing an old binder: record where things stand, box up the old pages, take them out of the
binder, and still be able to rebuild everything exactly.

**Technically.** Runs the maintenance recipe: snapshot at sequence 5, `ArchiveSegment` for events 1 to 5,
`TruncateBelow` to remove them, and `Reclaim` to give the space back. It checks that five events were removed, that
a rebuild through the snapshot still reaches the full total, and that `SegmentArchive.Read` reads the five archived
events back.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/15-maintenance/Program.cs),
[ADR-0007](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0007-substrate-lifecycle.md)

### 16: An AI agent's run (the capstone)

**In plain words.** A flight recorder for an AI agent: every step it took, in order. Resume it after a crash, see
what it knew at step 3, and test that it still behaves the same.

**Technically.** Records a six-step agent run as one stream, with `CorrelationId` set to the run and `CausationId`
set to the step before. A second store reopens the file and folds the run back from `ReadStream`; the run's state at
step 3 comes from folding its first three events and from `RebuildEphemeral`; the run goes through the replay oracle
with the model's "thought" payloads masked. It checks every one of these.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/16-agent-run/Program.cs),
[ADR-0011](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0011-envelope-correlation-causation-metadata.md)

### The agent flight recorder (a companion to 16)

**In plain words.** A flight recorder for a coding agent you already use. Claude Code or Codex calls it at every step,
and it writes down what happened (which tool, in which session, how long it took), never what was said.

**Technically.** A hook program with three commands. `record` reads one hook JSON object from standard input and
appends one `agent.hook.v1` event, with the session id as its stream and correlation id and a payload of allow-listed
metadata; it prints nothing, and every failure is one line on standard error and exit code 1. `show` lists the
sessions or one session's events, and `verify` runs `VerifyIntegrity` over the whole log. Its keys come from
`KeyProviderSelector`; a log that already exists opens with `NeverMintKeys`, and `show` and `verify` open it with
`ReadOnly`. It does not check itself: [Record an AI agent's run](scenarios/record-an-agent-run.md) shows how to wire
it to each tool.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/AgentFlightRecorder/Program.cs)

## The extras

### 17: Verify without reading

**In plain words.** An auditor checks every seal in the ledger without being able to read a single entry.

**Technically.** The owner writes payloads encrypted under a content key, in a file that is not encrypted as a
whole. A verifier opens it with the chain key only. It checks that `VerifyIntegrity` passes for the verifier, that a
read without the content key throws instead of returning data, and that an edit made with raw SQL is still caught,
at the edited sequence. Stream ids, kinds and times stay readable to the verifier, so secrets belong in the payload.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/17-verify-without-reading/Program.cs),
[ADR-0026](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0026-verify-without-reading.md)

### 18: A database on a network share

**In plain words.** A shared network drive is not a safe place for SQLite's usual write-ahead log. This sample shows
the settings that are safe there, and the guard that refuses the unsafe one.

**Technically.** Opens a store with `JournalMode = Truncate` and `LockingMode = Exclusive`, appends, reads and
verifies. On Windows it also opens a factory with the write-ahead log on a UNC path and checks that it throws
`StoreOpenException` with `Failure` set to `NetworkFilesystem`. On other systems that part is skipped, because
detecting a network share there needs a real mount.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/18-network-filesystem/Program.cs),
[ADR-0028](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0028-configurable-journaling-network-fs-guard.md)

### 19: Bring your own keys

**In plain words.** The machine has no key store, but your deployment already holds a secret. A function you write
turns that one secret into every key the store asks for.

**Technically.** A `DelegateKeyProvider` wraps a function that reads one master secret from an environment variable
and derives a separate key per name with HKDF (an HMAC-based key derivation function). It throws when the secret
is missing, is not base64, or is shorter than 32 bytes. The same provider serves the chain key and the payload key.
It checks that the events read back, that `VerifyIntegrity` passes, and that a secret of only spaces and a 16-byte
secret are both refused.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/19-delegate-key-provider/Program.cs),
[ADR-0031](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0031-delegate-key-provider.md)

### 20: Replicate and restore

**In plain words.** An off-site copy that keeps itself current. When the local disk is wiped, the database comes
back from the copy.

**Technically.** Runs an encrypted store with a `FileSystemReplicationSink`, appends 100 events, and closes it. It
checks with `GetReplicationStatus` on the closed store that the pump has no fault and that every event is in the sink.
Then it deletes the database and its `-wal` and `-shm` files, and calls `RestoreFromArchiveAsync`. It checks that all
100 events come back, that `VerifyIntegrity` passes, and that an encrypted payload decrypts.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/20-durable-replication/Program.cs),
[ADR-0029](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0029-durable-physical-replication.md)

### 21: Exactly once, even through a crash

**In plain words.** You update the summary and the "processed up to here" bookmark in one move, so a crash can never
leave one done without the other.

**Technically.** A `SqliteTransactionalProjectionPump` writes an account-balance table in the same database and
advances the checkpoint in the same transaction. A simulated crash throws halfway through a page. It checks that
the table and the checkpoint both rolled back, and that the next run applied each event exactly once.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/21-transactional-checkpoint/Program.cs),
[ADR-0065](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0065-transactional-checkpoint.md)

### 22: Updates on your main thread

**In plain words.** A bell rings in the kitchen when new orders arrive. Only the cook goes to the order board and
cooks them, a few at a time, so nobody else ever touches the stove.

**Technically.** An `EventNotifier` callback only raises a `HeadWatermark`, and a game loop folds at most one bounded
page per frame with `ReadFrom`, on the main thread. Then a UI-style callback posts a catch-up request to a stand-in
dispatcher; the request folds one page and posts itself again while the view is below the watermark. A second
subscriber throws on every delivery. It checks that the frame-loop view reached the head, that one batch of 40 events
was folded to its end with no frame loop, that no fold ran off the main thread, and that each throw was reported as a
`DegradationOccurred`.
[Program.cs](https://github.com/Architekt909/Metatron/blob/main/samples/22-main-thread-updates/Program.cs),
[ADR-0015](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0015-in-process-event-notification.md),
[ADR-0049](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0049-store-drains-notifier-on-dispose.md)

## The games

### DragonSlime ("Slime & Sequence")

**In plain words.** A text-mode battle game in which the save file is also a recording of every move, so a fight can
be replayed, stepped through and rewound.

**Technically.** The log is the game's state machine and its save file: every turn is an event in an encrypted
store, and the game state is a fold over those events. It has commands to play, to replay a saved game, to show the state as of any event,
and a `selfcheck` that plays seeded games and checks that each one replays to the same result. It keeps its own
copies of the plumbing, so the folder can be read and copied on its own.
[README](https://github.com/Architekt909/Metatron/blob/main/samples/DragonSlime/README.md),
[code tour](https://github.com/Architekt909/Metatron/blob/main/samples/DragonSlime/TOUR.md),
[ADR-0023](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0023-dragon-slime-sample.md)

### Ink & Echo

**In plain words.** A chase through a book in which the pursuer is your own past: your moves, replayed twelve
turns behind you.

**Technically.** The pursuer is a fold of your own event stream, run behind the present. The game turns library
features into rules: a concurrency conflict is a paradox, crypto-shredding a chapter blinds the pursuer, the hash
chain refuses a tampered save, and replication keeps a copy of the book. Quitting and starting again resumes the
exact turn, because the log is the save file.
[README](https://github.com/Architekt909/Metatron/blob/main/samples/InkAndEcho/README.md),
[code tour](https://github.com/Architekt909/Metatron/blob/main/samples/InkAndEcho/TOUR.md),
[ADR-0080](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0080-ink-and-echo-sample.md)

### MetatronGameKit (a library, not a program)

**In plain words.** The shared toolbox behind Ink & Echo: the parts any game built on Metatron needs, whatever the
game is about.

**Technically.** A class library with no entry point. It opens an encrypted save, chooses where its keys live,
checks a save before the game trusts it, provides a seeded random generator, and draws to the terminal. Read it
from Ink & Echo, which uses every folder of it. DragonSlime does not use it.
[README](https://github.com/Architekt909/Metatron/blob/main/samples/MetatronGameKit/README.md)
